using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

#pragma warning disable EF1002, EF1003 // Schema identifiers are validated by OperationalHealthNames.

namespace argus.Server.OperationalHealth;

public sealed record LaunchGrant(string Proof,
                                 long Generation,
                                 Guid Epoch,
                                 long? PredecessorGeneration,
                                 Guid? PredecessorEpoch,
                                 DateTimeOffset ExpiresAt);

public sealed record ActivationOutcome(string Status, string? Reason, long? Generation, Guid? Epoch);

public sealed record BatchOutcome(string Status, string? Reason, int Accepted, Guid? SliceId);

public sealed record ReapOutcome(string Status, string? Reason, int Observations, int Slices);

public sealed record ClockOutcome(bool Allowed,
                                  string Reason,
                                  DateTimeOffset? Fence,
                                  DateTimeOffset? Cutoff,
                                  DateTimeOffset? DatabaseUtc);

public sealed record InventoryOutcome(string Status, string? Reason);

public sealed record ClockResumeOutcome(string Status, string? Reason);

/// <summary>
/// Telemetry persistence through the repository's EF Core connection boundary.
/// Runtime callers reach only proof-checked functions and verifier-free views;
/// maintenance callers use the existing migrator login acting as owner.
/// </summary>
public sealed partial class OperationalHealthStore
{
    private readonly string _databaseUrl;
    private readonly string _schema;
    private readonly string? _deploymentReference;
    private readonly SemaphoreSlim _gate = new(4, 4);
    private readonly SemaphoreSlim _readGate = new(2, 2);
    internal IOperationalHealthClock Clock { get; init; } = new OperationalHealthProcessClock();
    internal Func<Task>? BeforeFinalReadCheck { get; init; }

    public OperationalHealthStore(string databaseUrl, string schema, string? deploymentReference = null)
    {
        _databaseUrl = databaseUrl;
        _schema = OperationalHealthNames.ValidateIdentifier(schema, "telemetry schema");
        _deploymentReference = deploymentReference;
    }

    public static async Task InstallAsync(string maintenanceDatabaseUrl,
                                          string schema,
                                          string deploymentReference,
                                          CancellationToken cancellationToken = default)
    {
        string identifier = OperationalHealthNames.ValidateIdentifier(schema, "telemetry schema");
        if (string.IsNullOrWhiteSpace(deploymentReference) || deploymentReference.Length > 128)
        {
            throw new InvalidOperationException("deployment reference is missing or invalid");
        }

        await using ArgusDbContext context = new(PersistenceOptions.Build(maintenanceDatabaseUrl));
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        await context.Database.ExecuteSqlRawAsync("SET LOCAL search_path = pg_catalog, pg_temp; SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", [identifier], cancellationToken);
        bool installed = await OperationalHealthCatalog.InspectAsync(context, identifier, cancellationToken, preflight: true);
        if (installed)
        {
            bool matches = await context.Database.SqlQueryRaw<bool>(
                $"SELECT (SELECT count(*) = 1 AND min(version) = 1 FROM {identifier}.schema_version) AND " +
                $"EXISTS (SELECT FROM {identifier}.deployment WHERE singleton AND deployment_ref = {{0}}) AS \"Value\"",
                deploymentReference.Trim()).SingleAsync(cancellationToken);
            if (!matches)
            {
                throw new InvalidOperationException("incompatible telemetry version or deployment");
            }
        }

        string installSql = OperationalHealthSchema.InstallScript(identifier)
            .Replace("{", "{{", StringComparison.Ordinal)
            .Replace("}", "}}", StringComparison.Ordinal);
        await context.Database.ExecuteSqlRawAsync(installSql, cancellationToken);

        if (!installed)
        {
            await context.Database.ExecuteSqlRawAsync(
                $"INSERT INTO {identifier}.schema_version (version) VALUES (1)");
        }

        await context.Database.ExecuteSqlRawAsync(
            $"INSERT INTO {identifier}.deployment (singleton, deployment_ref) VALUES (true, {{0}}) " +
            "ON CONFLICT (singleton) DO NOTHING",
            deploymentReference.Trim());
        string? storedDeployment = await context.Database
            .SqlQueryRaw<string>($"SELECT deployment_ref AS \"Value\" FROM {identifier}.deployment WHERE singleton = true")
            .SingleAsync(cancellationToken);
        if (!string.Equals(storedDeployment, deploymentReference.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} is bound to a different deployment reference");
        }

        await OperationalHealthCatalog.InspectAsync(context, identifier, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<InventoryOutcome> ApplyInventoryAsync(long generation,
                                                            DateTimeOffset effectiveFrom,
                                                            DateTimeOffset? effectiveTo,
                                                            string expectedJson,
                                                            CancellationToken cancellationToken = default)
    {
        await EnsureRuntimeBindingAsync(cancellationToken);
        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_apply_inventory({{0}}, {{1}}, {{2}}, {{3}}, {{4}}::jsonb)::text",
            [
                _deploymentReference!,
                generation,
                effectiveFrom,
                effectiveTo is { } value ? value : DBNull.Value,
                expectedJson,
            ],
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new InventoryOutcome(RequiredString(root, "status"),
                                    OptionalString(root, "reason"));
    }

    public async Task<LaunchGrant> ReserveLaunchAsync(string service,
                                                      string instance,
                                                      TimeSpan lifetime,
                                                      CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        Guid epoch = Guid.NewGuid();
        string proof = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        string proofHash = HashProof(proof);
        int lifetimeSeconds = (int)Math.Ceiling(lifetime.TotalSeconds);

        // Only the maintenance launcher waits for a second cold-clock sample.
        // The first transaction releases both locks before the delay. Never
        // retry a reservation with an ambiguous commit or a different proof.
        for (int attempt = 0; ; attempt++)
        {
            string json = await ExecuteGuardedAsync(
                $"SELECT {_schema}.oh_reserve_launch({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, {{8}})::text",
                [_deploymentReference!, service, instance, epoch, proofHash, lifetimeSeconds],
                Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, cancellationToken, service, instance);
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            string status = RequiredString(root, "status");
            if (status == "unavailable")
            {
                string reason = OptionalString(root, "reason") ?? "clock";
                if (reason == "qualifying" && attempt == 0)
                {
                    await Task.Delay(OperationalHealthNames.ClockQualification, cancellationToken);
                    continue;
                }

                throw new OperationalHealthUnavailableException(reason);
            }

            if (status != "reserved")
            {
                throw new InvalidOperationException($"telemetry launch reservation failed: {status} ({OptionalString(root, "reason")})");
            }

            return new LaunchGrant(proof, root.GetProperty("generation").GetInt64(), epoch,
                                   OptionalInt64(root, "predecessor_generation"), OptionalGuid(root, "predecessor_epoch"),
                                   root.GetProperty("expires_at").GetDateTimeOffset());
        }
    }

    public async Task<ActivationOutcome> ActivateAsync(string service,
                                                       string instance,
                                                       long generation,
                                                       Guid epoch,
                                                       string proof,
                                                       string guardId,
                                                       DateTimeOffset hostUtc,
                                                       long monotonicMs,
                                                       CancellationToken cancellationToken = default)
    {
        string json = await ExecuteGuardedAsync(
            $"SELECT {_schema}.oh_activate({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, {{8}})::text",
            [_deploymentReference!, service, instance, generation, epoch, HashProof(proof)],
            guardId, hostUtc, monotonicMs, cancellationToken, service, instance);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ActivationOutcome(RequiredString(root, "status"),
                                     OptionalString(root, "reason"),
                                     OptionalInt64(root, "generation"),
                                     OptionalGuid(root, "epoch"));
    }

    public async Task<BatchOutcome> AppendBatchAsync(string service,
                                                     string instance,
                                                     Guid epoch,
                                                     string proof,
                                                     long sequence,
                                                     DateTimeOffset sliceStart,
                                                     DateTimeOffset sliceEnd,
                                                     int count,
                                                     string disposition,
                                                     string payloadHash,
                                                     string observationsJson,
                                                     string guardId,
                                                     DateTimeOffset hostUtc,
                                                     long monotonicMs,
                                                     CancellationToken cancellationToken = default)
    {
        string json = await ExecuteGuardedAsync(
            $"SELECT {_schema}.oh_append_batch({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, " +
            "{8}, {9}, {10}, {11}::jsonb, {12}, {13}, {14})::text",
            [
                _deploymentReference!,
                service,
                instance,
                epoch,
                HashProof(proof),
                sequence,
                sliceStart,
                sliceEnd,
                count,
                disposition,
                payloadHash,
                observationsJson,
            ],
            guardId, hostUtc, monotonicMs, cancellationToken, service, instance);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        Guid? sliceId = null;
        if (root.TryGetProperty("slice", out JsonElement slice) && slice.ValueKind == JsonValueKind.String)
        {
            sliceId = slice.GetGuid();
        }

        return new BatchOutcome(RequiredString(root, "status"),
                                OptionalString(root, "reason"),
                                OptionalInt32(root, "accepted") ?? 0,
                                sliceId);
    }

    public async Task<ReapOutcome> ReapAsync(string guardId,
                                             DateTimeOffset hostUtc,
                                             long monotonicMs,
                                             int limit,
                                             CancellationToken cancellationToken = default)
    {
        string json = await ExecuteGuardedAsync(
            $"SELECT {_schema}.oh_reap({{0}}, {{2}}, {{3}}, {{4}}, {{1}})::text",
            [_deploymentReference!, limit], guardId, hostUtc, monotonicMs, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ReapOutcome(RequiredString(root, "status"),
                               OptionalString(root, "reason"),
                               OptionalInt32(root, "observations") ?? 0,
                               OptionalInt32(root, "slices") ?? 0);
    }

    public async Task<ClockOutcome> CheckClockAsync(string guardId,
                                                    DateTimeOffset hostUtc,
                                                    long monotonicMs,
                                                    CancellationToken cancellationToken = default)
    {
        string json = await ExecuteGuardedAsync(
            $"SELECT {_schema}.oh_clock_check({{0}}, {{1}}, {{2}}, {{3}})::text",
            [_deploymentReference!], guardId, hostUtc, monotonicMs, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ClockOutcome(root.GetProperty("allowed").GetBoolean(),
                                RequiredString(root, "reason"),
                                OptionalDateTimeOffset(root, "fence"),
                                OptionalDateTimeOffset(root, "cutoff"),
                                OptionalDateTimeOffset(root, "db_utc"));
    }

    /// <summary>
    /// Phase 1 read admission seam. The opaque saved anchor is validated by
    /// the later read projection; the guarded clock cannot be bypassed by a
    /// saved cursor, and an incident returns no data-bearing admission.
    /// </summary>
    public Task<ClockOutcome> AdmitReadAsync(string? savedAnchor,
                                             string guardId,
                                             DateTimeOffset hostUtc,
                                             long monotonicMs,
                                             CancellationToken cancellationToken = default)
    {
        _ = savedAnchor;

        return CheckClockAsync(guardId, hostUtc, monotonicMs, cancellationToken);
    }

    public async Task<ClockResumeOutcome> ResumeClockAsync(string guardId,
                                                           DateTimeOffset hostUtc,
                                                           long monotonicMs,
                                                           CancellationToken cancellationToken = default)
    {
        string json = await ExecuteGuardedAsync(
            $"SELECT {_schema}.oh_resume_clock({{0}}, {{1}}, {{2}}, {{3}})::text",
            [_deploymentReference!], guardId, hostUtc, monotonicMs, cancellationToken, recovery: true);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        return new ClockResumeOutcome(RequiredString(root, "status"),
                                      OptionalString(root, "reason"));
    }

    public async Task<ClockResumeOutcome> ResumeClockAsync(IOperationalHealthClock clock,
                                                           CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            ClockResumeOutcome outcome = await ResumeClockAsync(
                clock.GuardId,
                clock.UtcNow,
                clock.MonotonicMs,
                cancellationToken);
            if (outcome.Status != "confirm")
            {
                return outcome;
            }

            await Task.Delay(1100, cancellationToken);
        }

        return new ClockResumeOutcome("rejected", "unconfirmed");
    }

    public async Task<string> ReadDeploymentAsync(CancellationToken cancellationToken = default)
    {
        await using var context = CreateContext();
        string? deployment = await context.Database
            .SqlQueryRaw<string>($"SELECT deployment_ref AS \"Value\" FROM {_schema}.deployment WHERE singleton = true")
            .SingleAsync(cancellationToken);

        return deployment ?? throw new InvalidOperationException("telemetry deployment is not installed");
    }

    public async Task<DateTimeOffset> ReadActiveSinceAsync(string service,
                                                           string instance,
                                                           CancellationToken cancellationToken = default)
    {
        await EnsureRuntimeBindingAsync(cancellationToken);
        string? text = await ExecuteStringAsync(
            $"SELECT coalesce(active_since::text, '') FROM {_schema}.source_status " +
            $"WHERE service = {{0}} AND instance_ref = {{1}} AND EXISTS (SELECT FROM {_schema}.runtime_status r CROSS JOIN {_schema}.clock_state c " +
            "WHERE r.deployment_ref = {2} AND r.schema_version = 1 AND c.singleton AND NOT c.incident)",
            [service, instance, _deploymentReference!],
            cancellationToken) ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            throw new OperationalHealthUnavailableException("source_not_active");
        }

        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    }

    public Task<RosterReport> ReadRosterAsync(string guardId,
                                              DateTimeOffset hostUtc,
                                              long monotonicMs,
                                              DateTimeOffset at,
                                              CancellationToken cancellationToken = default) =>
        ReadSnapshotAsync(guardId, hostUtc, monotonicMs,
            (context, admission, token) => ProjectRosterAsync(context, admission, at, token),
            reason => new RosterReport("unavailable", reason, []), cancellationToken);

    private async Task<RosterReport> ProjectRosterAsync(ArgusDbContext context,
                                                         ClockOutcome admission,
                                                         DateTimeOffset at,
                                                         CancellationToken cancellationToken)
    {
        if (at < admission.Cutoff)
        {
            return new RosterReport("unknown", "outside_retention", []);
        }

        if (at > admission.DatabaseUtc)
        {
            at = admission.DatabaseUtc.Value;
        }

        string inventoryJson = await ReadValueAsync<string>(context,
            $$"""
            SELECT coalesce(
                jsonb_agg(jsonb_build_object('generation', generation, 'expected', expected,
                                             'effective_from', effective_from)
                          ORDER BY generation DESC),
                '[]'::jsonb)::text
              FROM {{_schema}}.inventory
             WHERE effective_from <= {0} AND (effective_to IS NULL OR effective_to > {0})
            """,
            [at],
            cancellationToken);
        using JsonDocument inventoryDocument = JsonDocument.Parse(inventoryJson);
        JsonElement inventoryRows = inventoryDocument.RootElement;
        DateTimeOffset? inventoryFrom = inventoryRows.GetArrayLength() > 0
            ? inventoryRows[0].GetProperty("effective_from").GetDateTimeOffset()
            : null;

        string membership;
        string? reason = null;
        string? expectedJson = null;
        if (inventoryRows.GetArrayLength() > 1)
        {
            membership = "overlapping";
            reason = "more than one inventory generation is effective at this time";
            expectedJson = inventoryRows[0].GetProperty("expected").GetRawText();
        }
        else if (inventoryRows.GetArrayLength() == 1)
        {
            membership = "known";
            expectedJson = inventoryRows[0].GetProperty("expected").GetRawText();
        }
        else
        {
            long count = await ReadValueAsync<long>(context,
                $"SELECT count(*)::bigint FROM {_schema}.inventory",
                [],
                cancellationToken);
            membership = count > 0 ? "expired" : "unknown";
            reason = count > 0 ? "no inventory generation is effective at this time" : "no inventory was declared";
        }

        var expected = new HashSet<(string Service, string Instance)>();
        if (expectedJson is not null)
        {
            try
            {
                using JsonDocument expectedDocument = JsonDocument.Parse(expectedJson);
                if (expectedDocument.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty service in expectedDocument.RootElement.EnumerateObject())
                    {
                        if (service.Value.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }

                        foreach (JsonElement instance in service.Value.EnumerateArray())
                        {
                            if (instance.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(instance.GetString()))
                            {
                                expected.Add((service.Name, instance.GetString()!));
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                membership = "unknown";
                reason = "inventory is not valid JSON";
                expected.Clear();
            }
        }

        var observed = new HashSet<(string Service, string Instance)>();
        if (inventoryFrom is not null)
        {
            string sourcesJson = await ReadValueAsync<string>(context,
                $$"""
                SELECT coalesce(
                    jsonb_agg(DISTINCT jsonb_build_object('service', service, 'instance', instance_ref)),
                    '[]'::jsonb)::text
                  FROM {{_schema}}.coverage_status
                 WHERE slice_end <= {0} AND slice_end > {1}
                   AND slice_end > {2}
                """,
                [at, inventoryFrom.Value, admission.Cutoff!.Value],
                cancellationToken);
            using JsonDocument sourcesDocument = JsonDocument.Parse(sourcesJson);
            foreach (JsonElement source in sourcesDocument.RootElement.EnumerateArray())
            {
                observed.Add((source.GetProperty("service").GetString()!, source.GetProperty("instance").GetString()!));
            }
        }

        var entries = new List<RosterEntry>();
        foreach (var key in expected)
        {
            entries.Add(new RosterEntry(
                key.Service,
                key.Instance,
                observed.Contains(key) ? "expected" : "missing"));
        }

        foreach (var key in observed)
        {
            if (!expected.Contains(key))
            {
                entries.Add(new RosterEntry(key.Service, key.Instance, "extra"));
            }
        }

        entries.Sort((left, right) =>
        {
            int service = string.CompareOrdinal(left.Service, right.Service);
            if (service != 0)
            {
                return service;
            }

            int instance = string.CompareOrdinal(left.Instance, right.Instance);

            return instance != 0 ? instance : string.CompareOrdinal(left.Status, right.Status);
        });

        return new RosterReport(membership, reason, entries);
    }

    public Task<CoverageReadOutcome> ReadCoverageAsync(string service,
                                                       string instance,
                                                       string guardId,
                                                       DateTimeOffset hostUtc,
                                                       long monotonicMs,
                                                       DateTimeOffset from,
                                                       DateTimeOffset to,
                                                       CancellationToken cancellationToken = default) =>
        ReadSnapshotAsync(guardId, hostUtc, monotonicMs,
            (context, admission, token) => ProjectCoverageAsync(context, admission, service, instance, from, to, token),
            reason => new CoverageReadOutcome("unavailable", reason, null), cancellationToken);

    private async Task<CoverageReadOutcome> ProjectCoverageAsync(ArgusDbContext context,
                                                                 ClockOutcome admission,
                                                                 string service,
                                                                 string instance,
                                                                 DateTimeOffset from,
                                                                 DateTimeOffset to,
                                                                 CancellationToken cancellationToken)
    {
        if (admission.Cutoff is { } cutoff && cutoff > from)
        {
            from = cutoff;
        }
        if (admission.DatabaseUtc is { } databaseUtc && to > databaseUtc)
        {
            to = databaseUtc;
        }
        if (to <= from)
        {
            return new CoverageReadOutcome("rejected", "invalid_window", null);
        }

        string slicesJson = await ReadValueAsync<string>(context,
            $$"""
            WITH traffic AS (
                SELECT DISTINCT o.slice_id
                  FROM {{_schema}}.observation o
                 WHERE o.service = {0} AND o.instance_ref = {1}
                   AND o.observed_at >= {2} AND o.observed_at < {3}
                   AND o.boundary IN ('frontend_operation', 'frontend_call', 'backend_rest')
            )
            SELECT coalesce(
                jsonb_agg(jsonb_build_object('epoch', epoch, 'sequence', sequence,
                                             'start', slice_start, 'end', slice_end,
                                             'traffic', traffic.slice_id IS NOT NULL, 'disposition', disposition)
                          ORDER BY slice_start, sequence),
                '[]'::jsonb)::text
              FROM {{_schema}}.coverage_status c
              LEFT JOIN traffic ON traffic.slice_id = c.slice_id
             WHERE c.service = {0} AND c.instance_ref = {1}
               AND slice_start < {3} AND slice_end > {2}
            """,
            [service, instance, from, to],
            cancellationToken);
        using JsonDocument slicesDocument = JsonDocument.Parse(slicesJson);
        var slices = new List<(Guid Epoch, long Sequence, DateTimeOffset Start, DateTimeOffset End, bool Traffic, string Disposition)>();
        foreach (JsonElement slice in slicesDocument.RootElement.EnumerateArray())
        {
            slices.Add((
                slice.GetProperty("epoch").GetGuid(),
                slice.GetProperty("sequence").GetInt64(),
                slice.GetProperty("start").GetDateTimeOffset(),
                slice.GetProperty("end").GetDateTimeOffset(),
                slice.GetProperty("traffic").GetBoolean(),
                slice.GetProperty("disposition").GetString()!));
        }

        DateTimeOffset? lastObserved = await ReadValueAsync<DateTimeOffset?>(context,
            $$"""
            SELECT max(c.slice_end) FROM {{_schema}}.coverage_status c JOIN {{_schema}}.source_status s USING (service, instance_ref)
             WHERE c.service = {0} AND c.instance_ref = {1} AND c.slice_end > {2}
               AND c.slice_end <= {3} AND c.slice_end <= s.last_observed_at
            """,
            [service, instance, admission.Cutoff!.Value, to], cancellationToken);

        long interrupted = await ReadValueAsync<long>(context,
            $"SELECT count(*)::bigint FROM {_schema}.producer_status p JOIN {_schema}.source_status s USING (service, instance_ref) " +
            "WHERE service = {0} AND instance_ref = {1} AND interrupted AND p.epoch = s.active_epoch",
            [service, instance],
            cancellationToken);

        var intervals = new List<CoverageInterval>();
        if (slices.Count == 0)
        {
            string kind = lastObserved is null
                ? "no_history"
                : lastObserved < from ? "gap" : "unsealed";
            intervals.Add(new CoverageInterval(kind, from, to, null));
        }
        else
        {
            if (slices[0].Start > from)
            {
                bool earlier = await ReadValueAsync<bool>(context,
                    $"SELECT EXISTS (SELECT FROM {_schema}.coverage_status WHERE service = {{0}} AND instance_ref = {{1}} AND slice_end <= {{2}} AND slice_end > {{3}})",
                    [service, instance, from, admission.Cutoff.Value], cancellationToken);
                string kind = earlier ? "gap" : "unknown";
                intervals.Add(new CoverageInterval(kind, from, slices[0].Start, null));
            }

            for (int index = 0; index < slices.Count; index++)
            {
                var slice = slices[index];
                DateTimeOffset start = slice.Start < from ? from : slice.Start;
                DateTimeOffset end = slice.End > to ? to : slice.End;
                if (end > start)
                {
                    string kind = slice.Disposition == OperationalHealthNames.DispositionPartial
                        ? "partial"
                        : slice.Traffic ? "covered" : "zero_traffic";
                    intervals.Add(new CoverageInterval(kind, start, end, slice.Epoch));
                }

                if (index + 1 >= slices.Count)
                {
                    continue;
                }

                var next = slices[index + 1];
                if (next.Start < slice.End)
                {
                    DateTimeOffset overlapStart = next.Start < from ? from : next.Start;
                    DateTimeOffset overlapEnd = slice.End > to ? to : slice.End;
                    if (overlapEnd > overlapStart)
                    {
                        intervals.Add(new CoverageInterval("overlapping", overlapStart, overlapEnd, next.Epoch));
                    }
                }
                else if (next.Start > slice.End)
                {
                    string kind = next.Epoch != slice.Epoch ? "epoch_change_gap" : "gap";
                    DateTimeOffset gapStart = slice.End < from ? from : slice.End;
                    DateTimeOffset gapEnd = next.Start > to ? to : next.Start;
                    if (gapEnd > gapStart)
                    {
                        intervals.Add(new CoverageInterval(kind, gapStart, gapEnd, next.Epoch));
                    }
                }
            }

            var last = slices[^1];
            if (last.End < to)
            {
                intervals.Add(new CoverageInterval("unsealed", last.End, to, last.Epoch));
            }
        }

        string transitionsJson = await ReadValueAsync<string>(context,
            $$"""
            SELECT coalesce(jsonb_agg(boundary ORDER BY boundary), '[]'::jsonb)::text
              FROM (
                  SELECT effective_from AS boundary FROM {{_schema}}.inventory
                   WHERE effective_from >= {0} AND effective_from < {1}
                  UNION
                  SELECT effective_to AS boundary FROM {{_schema}}.inventory
                   WHERE effective_to IS NOT NULL AND effective_to >= {0} AND effective_to < {1}
              ) AS boundaries
            """,
            [from, to],
            cancellationToken);
        using JsonDocument transitionsDocument = JsonDocument.Parse(transitionsJson);
        foreach (JsonElement transition in transitionsDocument.RootElement.EnumerateArray())
        {
            DateTimeOffset changedAt = transition.GetDateTimeOffset();
            if (changedAt <= from || changedAt >= to)
            {
                continue;
            }

            var crossing = intervals
                .Where(interval => interval.Kind != "roster_change"
                                   && interval.Start < changedAt
                                   && interval.End > changedAt)
                .ToList();
            foreach (CoverageInterval interval in crossing)
            {
                intervals.Remove(interval);
                intervals.Add(new CoverageInterval(interval.Kind, interval.Start, changedAt, interval.Epoch));
                intervals.Add(new CoverageInterval(interval.Kind, changedAt, interval.End, interval.Epoch));
            }

            intervals.Add(new CoverageInterval("roster_change", changedAt, changedAt, null));
        }

        RosterReport roster = await ProjectRosterAsync(context, admission, to, cancellationToken);
        if (roster.Membership == "unavailable")
        {
            return new CoverageReadOutcome("unavailable", roster.Reason, null);
        }

        string rosterStatus = roster.Entries
            .FirstOrDefault(entry => entry.Service == service && entry.Instance == instance)
            ?.Status ?? "unknown";

        string activeEpochText = await ReadValueAsync<string?>(context,
            $"SELECT coalesce(active_epoch::text, '') FROM {_schema}.source_status " +
            "WHERE service = {0} AND instance_ref = {1}",
            [service, instance],
            cancellationToken) ?? string.Empty;
        bool pending = !string.IsNullOrEmpty(activeEpochText)
                       && slices.All(slice => !string.Equals(slice.Epoch.ToString("D"), activeEpochText, StringComparison.Ordinal));

        long pendingHandoff = await ReadValueAsync<long>(context,
            $"SELECT count(*)::bigint FROM {_schema}.pending_status " +
            "WHERE service = {0} AND instance_ref = {1} AND issued_at <= {2} AND expires_at > {2}",
            [service, instance, admission.DatabaseUtc!.Value],
            cancellationToken);

        // A live predecessor can still flush. Its observations remain useful,
        // but only the portion outside a handoff can prove quiet/full coverage.
        // Keep these bounds independently of the short-lived launch verifier.
        string handoffsJson = await ReadValueAsync<string>(context,
            $$"""
            SELECT coalesce(jsonb_agg(jsonb_build_array(starts_at, ends_at) ORDER BY starts_at), '[]'::jsonb)::text
              FROM {{_schema}}.handoff WHERE service = {0} AND instance_ref = {1}
               AND starts_at < {3} AND ends_at > {2} AND starts_at < ends_at
            """, [service, instance, from, to], cancellationToken);
        using JsonDocument handoffDocument = JsonDocument.Parse(handoffsJson);
        intervals = MarkHandoffs(intervals, handoffDocument.RootElement);

        string epochStatus = interrupted > 0
            ? "interrupted"
            : pendingHandoff > 0 ? "pending_handoff"
            : pending ? "pending" : slices.Count > 0 ? "reported" : "unknown";
        string rosterIntervalsJson = await ReadValueAsync<string>(context,
            $$"""
            SELECT coalesce(
                jsonb_agg(jsonb_build_object('from', effective_from, 'to', effective_to, 'expected', expected)),
                '[]'::jsonb)::text
              FROM {{_schema}}.inventory
             WHERE effective_from < {1} AND (effective_to IS NULL OR effective_to > {0})
            """,
            [from, to],
            cancellationToken);
        using JsonDocument rosterIntervalsDocument = JsonDocument.Parse(rosterIntervalsJson);
        var rosterIntervals = new List<(DateTimeOffset From, DateTimeOffset? To, HashSet<(string Service, string Instance)> Expected)>();
        foreach (JsonElement row in rosterIntervalsDocument.RootElement.EnumerateArray())
        {
            var expected = new HashSet<(string Service, string Instance)>();
            using JsonDocument expectedDocument = JsonDocument.Parse(row.GetProperty("expected").GetRawText());
            if (expectedDocument.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty serviceProperty in expectedDocument.RootElement.EnumerateObject())
                {
                    if (serviceProperty.Value.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (JsonElement instanceElement in serviceProperty.Value.EnumerateArray())
                    {
                        if (instanceElement.ValueKind == JsonValueKind.String)
                        {
                            expected.Add((serviceProperty.Name, instanceElement.GetString()!));
                        }
                    }
                }
            }

            rosterIntervals.Add((
                row.GetProperty("from").GetDateTimeOffset(),
                row.GetProperty("to").ValueKind == JsonValueKind.Null
                    ? null
                    : row.GetProperty("to").GetDateTimeOffset(),
                expected));
        }

        var classified = new List<CoverageInterval>(intervals.Count);
        foreach (CoverageInterval interval in intervals)
        {
            if (interval.Kind == "roster_change")
            {
                classified.Add(interval);
                continue;
            }

            var covering = rosterIntervals
                .Where(row => row.From <= interval.Start && (row.To is null || row.To > interval.Start))
                .ToList();
            string rosterState = covering.Count switch
            {
                0 => "expired",
                1 => covering[0].Expected.Contains((service, instance)) ? "expected" : "extra",
                _ => "overlapping",
            };
            string kind = rosterState switch
            {
                "expected" => interval.Kind,
                "extra" => "extra_" + interval.Kind,
                _ => "unknown",
            };
            classified.Add(new CoverageInterval(kind, interval.Start, interval.End, interval.Epoch, rosterState));
        }
        intervals = classified;

        var coverage = new SourceCoverage(
            service,
            instance,
            rosterStatus,
            epochStatus,
            lastObserved,
            intervals);

        return new CoverageReadOutcome("ok", null, coverage);
    }

    private static List<CoverageInterval> MarkHandoffs(List<CoverageInterval> intervals, JsonElement handoffs)
    {
        List<CoverageInterval> result = new();
        int index = 0;
        foreach (CoverageInterval interval in intervals.OrderBy(i => i.Start))
        {
            if (interval.Kind is not ("covered" or "zero_traffic"))
            {
                result.Add(interval);
                continue;
            }

            while (index < handoffs.GetArrayLength() && handoffs[index][1].GetDateTimeOffset() <= interval.Start)
            {
                index++;
            }

            DateTimeOffset cursor = interval.Start;
            for (int i = index; i < handoffs.GetArrayLength() && cursor < interval.End; i++)
            {
                DateTimeOffset start = handoffs[i][0].GetDateTimeOffset();
                DateTimeOffset end = handoffs[i][1].GetDateTimeOffset();
                if (start >= interval.End)
                {
                    break;
                }
                if (end <= cursor)
                {
                    continue;
                }

                if (start > cursor)
                {
                    result.Add(interval with { Start = cursor, End = start });
                    cursor = start;
                }

                DateTimeOffset until = end < interval.End ? end : interval.End;
                result.Add(interval with { Start = cursor, End = until, Kind = "partial" });
                cursor = until;
            }

            if (cursor < interval.End)
            {
                result.Add(interval with { Start = cursor });
            }
        }

        return result;
    }

    public Task<SummaryReadOutcome> ReadSummaryAsync(string service,
                                                     string? operation,
                                                     string guardId,
                                                     DateTimeOffset hostUtc,
                                                     long monotonicMs,
                                                     DateTimeOffset from,
                                                     DateTimeOffset to,
                                                     CancellationToken cancellationToken = default) =>
        ReadSnapshotAsync(guardId, hostUtc, monotonicMs,
            (context, admission, token) => ProjectSummaryAsync(context, admission, service, operation, from, to, token),
            reason => new SummaryReadOutcome("unavailable", reason, null), cancellationToken);

    private async Task<SummaryReadOutcome> ProjectSummaryAsync(ArgusDbContext context,
                                                               ClockOutcome admission,
                                                               string service,
                                                               string? operation,
                                                               DateTimeOffset from,
                                                               DateTimeOffset to,
                                                               CancellationToken cancellationToken)
    {
        DateTimeOffset effectiveFrom = admission.Cutoff is { } cutoff && cutoff > from ? cutoff : from;
        if (admission.DatabaseUtc is { } databaseUtc && to > databaseUtc)
        {
            to = databaseUtc;
        }
        if (to <= effectiveFrom)
        {
            return new SummaryReadOutcome("ok", null, new OperationSummary(
                service, operation, effectiveFrom, to, 0, 0, 0, 0, 0, 0, null, null, null, null));
        }

        object[] parameters = [effectiveFrom, to, service, operation is null ? DBNull.Value : operation];
        string json = await ReadValueAsync<string>(context,
            $$"""
            SELECT jsonb_build_object(
                'completed', count(*) FILTER (WHERE outcome NOT IN ('cancelled', 'unknown_completion')),
                'failures', count(*) FILTER (WHERE outcome = 'system_failure'),
                'successes', count(*) FILTER (WHERE outcome = 'success'),
                'refusals', count(*) FILTER (WHERE outcome = 'expected_refusal'),
                'cancelled', count(*) FILTER (WHERE outcome = 'cancelled'),
                'unknown', count(*) FILTER (WHERE outcome = 'unknown_completion'),
                'first', min(observed_at),
                'last', max(observed_at),
                'p95', percentile_disc(0.95) WITHIN GROUP (ORDER BY duration_ms)
                    FILTER (WHERE outcome NOT IN ('cancelled', 'unknown_completion') AND duration_ms IS NOT NULL)
            )::text
              FROM {{_schema}}.observation
             WHERE observed_at >= {0} AND observed_at < {1} AND service = {2}
               AND boundary IN ('frontend_operation', 'frontend_call', 'backend_rest')
               AND ({3}::text IS NULL OR operation = {3})
            """,
            parameters,
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        int completed = OptionalInt32(root, "completed") ?? 0;
        int failures = OptionalInt32(root, "failures") ?? 0;
        double? failureRate = completed > 0 ? failures / (double)completed : null;

        return new SummaryReadOutcome("ok", null, new OperationSummary(
            service,
            operation,
            effectiveFrom,
            to,
            completed,
            failures,
            OptionalInt32(root, "successes") ?? 0,
            OptionalInt32(root, "refusals") ?? 0,
            OptionalInt32(root, "cancelled") ?? 0,
            OptionalInt32(root, "unknown") ?? 0,
            failureRate,
            OptionalInt32(root, "p95"),
            OptionalDateTimeOffset(root, "first"),
            OptionalDateTimeOffset(root, "last")));
    }

    private async Task EnsureRuntimeBindingAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_deploymentReference))
        {
            throw new OperationalHealthUnavailableException("deployment_unconfigured");
        }

        string json;
        try
        {
            json = await ExecuteStringAsync(
                $"SELECT jsonb_build_object('deployment', deployment_ref, 'version', schema_version)::text " +
                $"FROM {_schema}.runtime_status",
                [],
                cancellationToken) ?? string.Empty;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new OperationalHealthUnavailableException("binding_check_failed");
        }

        if (string.IsNullOrEmpty(json))
        {
            throw new OperationalHealthUnavailableException("binding_missing");
        }

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string? deployment = OptionalString(root, "deployment");
        int? version = OptionalInt32(root, "version");
        if (!string.Equals(deployment, _deploymentReference, StringComparison.Ordinal))
        {
            throw new OperationalHealthUnavailableException("deployment_mismatch");
        }
        if (version != 1)
        {
            throw new OperationalHealthUnavailableException("schema_incompatible");
        }
    }

    public static string HashProof(string proof)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(proof));
        return Convert.ToHexStringLower(hash);
    }

    private ArgusDbContext CreateContext(bool read = false)
    {
        var builder = new NpgsqlConnectionStringBuilder(PersistenceOptions.BuildConnectionString(_databaseUrl))
        {
            MaxPoolSize = 2,
            Timeout = 5,
            CommandTimeout = 5,
            ApplicationName = read ? "operational_health_read" : "operational_health_write",
        };
        var options = new DbContextOptionsBuilder<ArgusDbContext>();
        PersistenceOptions.Configure(options, builder.ConnectionString);

        return new ArgusDbContext(options.Options);
    }

    private async Task<string> ExecuteGuardedAsync(string sql,
                                                   object[] parameters,
                                                   string guardId,
                                                   DateTimeOffset hostUtc,
                                                   long monotonicMs,
                                                   CancellationToken cancellationToken,
                                                   string? service = null,
                                                   string? instance = null,
                                                   bool recovery = false)
    {
        // Existing callers without a process clock supply the origin of the
        // monotonic reference. Measure actual elapsed time across any wait.
        long started = Stopwatch.GetTimestamp();
        IOperationalHealthClock? clock = Clock.GuardId == guardId ? Clock : null;
        long Monotonic() => clock?.MonotonicMs ?? monotonicMs + (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        DateTimeOffset Utc() => clock?.UtcNow ?? DateTimeOffset.UtcNow;

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        CancellationToken token = deadline.Token;
        await EnsureRuntimeBindingAsync(token);
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), token))
        {
            throw new OperationalHealthUnavailableException("busy");
        }

        try
        {
            await using ArgusDbContext context = CreateContext();
            await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(token);
            string sample = $"SELECT {_schema}.oh_sample_clock({{0}}, {{1}}::text, {{2}}::text, {{3}}::timestamptz, {{4}}::bigint)";
            object[] slot = [_deploymentReference!, (object?)service ?? DBNull.Value, (object?)instance ?? DBNull.Value];
            if (!await ReadValueAsync<bool>(context, sample, [.. slot, DBNull.Value, DBNull.Value], token))
            {
                throw new OperationalHealthUnavailableException("binding_changed");
            }

            long before = Monotonic();
            DateTimeOffset lower = Utc();
            bool sampled = await ReadValueAsync<bool>(context, sample, [.. slot, lower, before], token);
            DateTimeOffset upper = Utc();
            long after = Monotonic();
            if (!sampled || after < before || after - before > 2000 || upper < lower || Math.Abs((upper - lower).TotalMilliseconds - (after - before)) > 100 ||
                (clock is null && Math.Abs((lower - hostUtc).TotalMilliseconds - (before - monotonicMs)) > 2000))
            {
                return """{"allowed":false,"status":"unavailable","reason":"invalid_bracket"}""";
            }

            string json = await ReadValueAsync<string>(context, sql, [.. parameters, guardId, upper, after], token);
            using JsonDocument result = JsonDocument.Parse(json);
            string? status = OptionalString(result.RootElement, "status");
            string? reason = OptionalString(result.RootElement, "reason");
            // Rejected proofs, expired starts and exact replays leave no sample
            // or other writes. A genuine discontinuity must commit its latch.
            if (recovery || status is "active" or "accepted" or "ok" or "reserved" || reason is "ok" or "qualifying" or "backward" or "forward" or "disagreement")
            {
                await transaction.CommitAsync(token);
            }

            return json;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> ExecuteJsonAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
        {
            throw new OperationalHealthUnavailableException("busy");
        }

        try
        {
            await using var context = CreateContext();
            string? json = await context.Database
                .SqlQueryRaw<string>($"SELECT ({sql}) AS \"Value\"", parameters)
                .SingleOrDefaultAsync(cancellationToken);

            return json ?? throw new InvalidOperationException("telemetry result was empty");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> ExecuteStringAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
        {
            throw new OperationalHealthUnavailableException("busy");
        }

        try
        {
            await using var context = CreateContext();

            return await context.Database
                .SqlQueryRaw<string>($"SELECT ({sql}) AS \"Value\"", parameters)
                .SingleOrDefaultAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Task<T> ReadValueAsync<T>(ArgusDbContext context,
                                              string sql,
                                              object[] parameters,
                                              CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<T>($"SELECT ({sql}) AS \"Value\"", parameters).SingleAsync(cancellationToken);

    private Task<bool> SnapshotAllowedAsync(ArgusDbContext context, ClockOutcome admission, CancellationToken token) =>
        ReadValueAsync<bool>(context, $$"""
            SELECT EXISTS (
                SELECT FROM {{_schema}}.runtime_status r CROSS JOIN {{_schema}}.clock_state c
                 WHERE r.deployment_ref = {0} AND r.schema_version = 1 AND c.singleton AND NOT c.incident
                   AND c.fence >= {1} AND (c.coverage_floor IS NULL OR c.coverage_floor <= {1}))
            """, [_deploymentReference!, admission.DatabaseUtc!.Value], token);

    private async Task<T> ReadSnapshotAsync<T>(string guardId,
                                               DateTimeOffset hostUtc,
                                               long monotonicMs,
                                               Func<ArgusDbContext, ClockOutcome, CancellationToken, Task<T>> project,
                                               Func<string, T> unavailable,
                                               CancellationToken cancellationToken,
                                               Func<ArgusDbContext, ClockOutcome, T, CancellationToken, Task<T>>? finalAdmission = null)
    {
        if (!_readGate.Wait(0))
        {
            return unavailable("busy");
        }

        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            CancellationToken token = deadline.Token;
            ClockOutcome admission = await AdmitReadAsync(null, guardId, hostUtc, monotonicMs, token);
            if (!admission.Allowed)
            {
                return unavailable(admission.Reason);
            }

            // The clock and the report can use separate pools. Neither the
            // query parameters nor JSON timestamps should depend on the
            // PostgreSQL session's display time zone.
            admission = admission with { DatabaseUtc = admission.DatabaseUtc?.ToUniversalTime(), Cutoff = admission.Cutoff?.ToUniversalTime() };

            // Do not keep the clock row locked during aggregation. Every projection
            // (including nested roster reads) shares this one checked snapshot.
            await using ArgusDbContext context = CreateContext(read: true);
            T result;
            await using (IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
            {
                await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", token);
                await context.Database.ExecuteSqlRawAsync("SET LOCAL TIME ZONE 'UTC'", token);
                if (!await SnapshotAllowedAsync(context, admission, token))
                {
                    return unavailable("admission_changed");
                }

                result = await project(context, admission, token);
                await transaction.CommitAsync(token);
            }

            if (BeforeFinalReadCheck is not null)
            {
                await BeforeFinalReadCheck();
            }

            // A fresh statement, outside repeatable read, sees incidents or a
            // deployment change committed while the result was being built.
            if (finalAdmission is not null)
            {
                return await finalAdmission(context, admission, result, token);
            }

            return await SnapshotAllowedAsync(context, admission, token) ? result : unavailable("admission_changed");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return unavailable("read_failed");
        }
        finally
        {
            _readGate.Release();
        }
    }

    private static string RequiredString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new InvalidOperationException($"telemetry result is missing {name}");

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? OptionalInt64(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt64()
            : null;

    private static int? OptionalInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    private static Guid? OptionalGuid(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetGuid()
            : null;

    private static DateTimeOffset? OptionalDateTimeOffset(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetDateTimeOffset()
            : null;
}

#pragma warning restore EF1002, EF1003
