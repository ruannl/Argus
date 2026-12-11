using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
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
public sealed class OperationalHealthStore
{
    private readonly string _databaseUrl;
    private readonly string _schema;
    private readonly string? _deploymentReference;
    private readonly SemaphoreSlim _gate = new(4, 4);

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

        await using var context = new ArgusDbContext(PersistenceOptions.Build(maintenanceDatabaseUrl));
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        string? owner = await context.Database
            .SqlQueryRaw<string>(
                "SELECT coalesce(pg_get_userbyid(n.nspowner), '') AS \"Value\" FROM pg_namespace n WHERE n.nspname = {0}",
                identifier)
            .SingleAsync(cancellationToken);
        if (string.IsNullOrEmpty(owner))
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} does not exist; run the database-administrator provisioner first");
        }
        if (!string.Equals(owner, DatabaseIsolationContract.OwnerRole, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} is owned by {owner}, expected {DatabaseIsolationContract.OwnerRole}");
        }

        bool hasVersionTable = await context.Database
            .SqlQueryRaw<bool>($"SELECT (to_regclass('{identifier}.schema_version') IS NOT NULL) AS \"Value\"")
            .SingleAsync(cancellationToken);
        long version = 0;
        if (hasVersionTable)
        {
            version = await context.Database
                .SqlQueryRaw<long>($"SELECT coalesce(max(version), 0)::bigint AS \"Value\" FROM {identifier}.schema_version")
                .SingleAsync(cancellationToken);
            if (version > 1)
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} has unsupported version {version}");
            }
        }

        bool hasDeploymentTable = await context.Database
            .SqlQueryRaw<bool>($"SELECT (to_regclass('{identifier}.deployment') IS NOT NULL) AS \"Value\"")
            .SingleAsync(cancellationToken);
        if (hasDeploymentTable)
        {
            string? stored = await context.Database
                .SqlQueryRaw<string>($"SELECT deployment_ref AS \"Value\" FROM {identifier}.deployment WHERE singleton = true")
                .SingleOrDefaultAsync(cancellationToken);
            if (stored is not null && !string.Equals(stored, deploymentReference.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"telemetry schema {identifier} is bound to a different deployment reference");
            }
        }

        long unexpected = await context.Database
            .SqlQueryRaw<long>("""
                SELECT count(*)::bigint AS "Value"
                  FROM (
                      SELECT c.relname AS name
                        FROM pg_class c
                        JOIN pg_namespace n ON n.oid = c.relnamespace
                       WHERE n.nspname = {0}
                         AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
                         AND c.relname NOT IN (
                             'schema_version', 'deployment', 'inventory', 'source_state',
                             'launch_reservation', 'clock_state', 'clock_guard', 'coverage_slice',
                             'observation', 'producer_clock', 'clock_resume', 'observation_observation_id_seq', 'source_status',
                             'coverage_status', 'producer_status', 'pending_status', 'runtime_status')
                      UNION ALL
                      SELECT p.proname AS name
                        FROM pg_proc p
                        JOIN pg_namespace n ON n.oid = p.pronamespace
                       WHERE n.nspname = {0}
                         AND (p.proname || '(' || oidvectortypes(p.proargtypes) || ')') NOT IN (
                             'oh_clock_check(text, text, timestamp with time zone, bigint, timestamp with time zone)',
                             'oh_activate(text, text, text, bigint, uuid, text, text, timestamp with time zone, bigint)',
                             'oh_append_batch(text, text, text, uuid, text, bigint, timestamp with time zone, timestamp with time zone, integer, text, text, jsonb, text, timestamp with time zone, bigint)',
                             'oh_reap(text, text, timestamp with time zone, bigint, integer)',
                             'oh_apply_inventory(text, bigint, timestamp with time zone, timestamp with time zone, jsonb)',
                             'oh_reserve_launch(text, text, text, uuid, text, integer)',
                             'oh_resume_clock(text, text, timestamp with time zone, bigint)')
                  ) AS unexpected
                """,
                identifier)
            .SingleAsync(cancellationToken);
        if (unexpected > 0)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} contains objects outside the operational-health inventory");
        }

        bool runtimeCanCreate = await context.Database
            .SqlQueryRaw<bool>(
                $"SELECT has_schema_privilege({{0}}, {{1}}, 'CREATE') AS \"Value\"",
                DatabaseIsolationContract.RuntimeRole,
                identifier)
            .SingleAsync(cancellationToken);
        if (runtimeCanCreate)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} grants runtime schema CREATE");
        }

        long runtimeWrites = await context.Database
            .SqlQueryRaw<long>(
                $$"""
                SELECT count(*)::bigint AS "Value"
                  FROM (VALUES
                      ('{{identifier}}.source_state'),
                      ('{{identifier}}.launch_reservation'),
                      ('{{identifier}}.clock_state'),
                      ('{{identifier}}.clock_guard'),
                      ('{{identifier}}.clock_resume'),
                      ('{{identifier}}.inventory'),
                      ('{{identifier}}.coverage_slice'),
                      ('{{identifier}}.producer_clock'),
                      ('{{identifier}}.schema_version'),
                      ('{{identifier}}.deployment')
                  ) AS tables(name)
                 WHERE to_regclass(tables.name) IS NOT NULL
                   AND has_table_privilege({0}, tables.name, 'INSERT,UPDATE,DELETE')
                """,
                DatabaseIsolationContract.RuntimeRole)
            .SingleAsync(cancellationToken);
        if (runtimeWrites > 0)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} grants runtime writes on protected telemetry tables");
        }

        long verifierReads = await context.Database
            .SqlQueryRaw<long>(
                $$"""
                SELECT count(*)::bigint AS "Value"
                  FROM (VALUES
                      ('{{identifier}}.launch_reservation'),
                      ('{{identifier}}.clock_guard'),
                      ('{{identifier}}.clock_resume'),
                      ('{{identifier}}.source_state'),
                      ('{{identifier}}.coverage_slice'),
                      ('{{identifier}}.producer_clock')
                  ) AS tables(name)
                 WHERE to_regclass(tables.name) IS NOT NULL
                   AND has_table_privilege({0}, tables.name, 'SELECT')
                """,
                DatabaseIsolationContract.RuntimeRole)
            .SingleAsync(cancellationToken);
        if (verifierReads > 0)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} grants runtime reads on protected verifier tables");
        }

        long maintenanceExecute = await context.Database
            .SqlQueryRaw<long>(
                $$"""
                SELECT count(*)::bigint AS "Value"
                  FROM (VALUES
                      ('{{identifier}}.oh_apply_inventory(text, bigint, timestamp with time zone, timestamp with time zone, jsonb)'),
                      ('{{identifier}}.oh_reserve_launch(text, text, text, uuid, text, integer)'),
                      ('{{identifier}}.oh_resume_clock(text, text, timestamp with time zone, bigint)')
                  ) AS functions(signature)
                 WHERE to_regprocedure(functions.signature) IS NOT NULL
                   AND has_function_privilege({0}, functions.signature, 'EXECUTE')
                """,
                DatabaseIsolationContract.RuntimeRole)
            .SingleAsync(cancellationToken);
        if (maintenanceExecute > 0)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} grants runtime execution of maintenance functions");
        }

        long wrongOwners = await context.Database
            .SqlQueryRaw<long>(
                $$"""
                SELECT count(*)::bigint AS "Value"
                  FROM (
                      SELECT c.relowner AS owner FROM pg_class c
                        JOIN pg_namespace n ON n.oid = c.relnamespace
                       WHERE n.nspname = {0} AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
                      UNION ALL
                      SELECT p.proowner FROM pg_proc p
                        JOIN pg_namespace n ON n.oid = p.pronamespace
                       WHERE n.nspname = {0}
                  ) AS objects
                 WHERE owner <> (SELECT oid FROM pg_roles WHERE rolname = {1})
                """,
                identifier,
                DatabaseIsolationContract.OwnerRole)
            .SingleAsync(cancellationToken);
        if (wrongOwners > 0)
        {
            throw new InvalidOperationException(
                $"telemetry schema {identifier} contains objects not owned by {DatabaseIsolationContract.OwnerRole}");
        }

        string installSql = OperationalHealthSchema.InstallScript(identifier)
            .Replace("{", "{{", StringComparison.Ordinal)
            .Replace("}", "}}", StringComparison.Ordinal);
        await context.Database.ExecuteSqlRawAsync(installSql);

        if (!hasVersionTable)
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
        await EnsureRuntimeBindingAsync(cancellationToken);
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }

        Guid epoch = Guid.NewGuid();
        string proof = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        string proofHash = HashProof(proof);
        int lifetimeSeconds = (int)Math.Ceiling(lifetime.TotalSeconds);

        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_reserve_launch({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}})::text",
            [_deploymentReference!, service, instance, epoch, proofHash, lifetimeSeconds],
            cancellationToken);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string status = RequiredString(root, "status");
        if (status != "reserved")
        {
            throw new InvalidOperationException(
                $"telemetry launch reservation failed: {status} ({OptionalString(root, "reason")})");
        }

        return new LaunchGrant(
            proof,
            root.GetProperty("generation").GetInt64(),
            epoch,
            OptionalInt64(root, "predecessor_generation"),
            OptionalGuid(root, "predecessor_epoch"),
            root.GetProperty("expires_at").GetDateTimeOffset());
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
        await EnsureRuntimeBindingAsync(cancellationToken);
        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_activate({{0}}, {{1}}, {{2}}, {{3}}, {{4}}, {{5}}, {{6}}, {{7}}, {{8}})::text",
            [
                _deploymentReference!,
                service,
                instance,
                generation,
                epoch,
                HashProof(proof),
                guardId,
                hostUtc,
                monotonicMs,
            ],
            cancellationToken);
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
        await EnsureRuntimeBindingAsync(cancellationToken);
        string json = await ExecuteJsonAsync(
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
                guardId,
                hostUtc,
                monotonicMs,
            ],
            cancellationToken);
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
        await EnsureRuntimeBindingAsync(cancellationToken);
        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_reap({{0}}, {{1}}, {{2}}, {{3}}, {{4}})::text",
            [_deploymentReference!, guardId, hostUtc, monotonicMs, limit],
            cancellationToken);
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
        await EnsureRuntimeBindingAsync(cancellationToken);

        ClockOutcome outcome = await CheckClockOnceAsync(guardId, hostUtc, monotonicMs, cancellationToken);
        if (outcome.Reason == "disagreement")
        {
            outcome = await CheckClockOnceAsync(guardId, hostUtc, monotonicMs, cancellationToken);
        }

        return outcome;
    }

    private async Task<ClockOutcome> CheckClockOnceAsync(string guardId,
                                                         DateTimeOffset hostUtc,
                                                         long monotonicMs,
                                                         CancellationToken cancellationToken)
    {
        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_clock_check({{0}}, {{1}}, {{2}}, {{3}})::text",
            [_deploymentReference!, guardId, hostUtc, monotonicMs],
            cancellationToken);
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
        await EnsureRuntimeBindingAsync(cancellationToken);
        string json = await ExecuteJsonAsync(
            $"SELECT {_schema}.oh_resume_clock({{0}}, {{1}}, {{2}}, {{3}})::text",
            [_deploymentReference!, guardId, hostUtc, monotonicMs],
            cancellationToken);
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
            "WHERE service = {0} AND instance_ref = {1}",
            [service, instance],
            cancellationToken) ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            throw new OperationalHealthUnavailableException("source_not_active");
        }

        return DateTimeOffset.Parse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
    }

    public async Task<RosterReport> ReadRosterAsync(string guardId,
                                                    DateTimeOffset hostUtc,
                                                    long monotonicMs,
                                                    DateTimeOffset at,
                                                    CancellationToken cancellationToken = default)
    {
        ClockOutcome admission = await AdmitReadAsync(null, guardId, hostUtc, monotonicMs, cancellationToken);
        if (!admission.Allowed)
        {
            return new RosterReport("unavailable", admission.Reason, []);
        }

        string inventoryJson = await ExecuteJsonAsync(
            $$"""
            SELECT coalesce(
                jsonb_agg(jsonb_build_object('generation', generation, 'expected', expected,
                                             'effective_from', effective_from)
                          ORDER BY generation DESC),
                '[]'::jsonb)::text
              FROM {{_schema}}.inventory
             WHERE effective_from <= {0} AND (effective_to IS NULL OR effective_to > {0})
               AND EXISTS (SELECT 1 FROM {{_schema}}.runtime_status r
                            WHERE r.deployment_ref = {1} AND r.schema_version = 1)
            """,
            [at, _deploymentReference!],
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
            long count = await ExecuteLongAsync(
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
            string sourcesJson = await ExecuteJsonAsync(
                $$"""
                SELECT coalesce(
                    jsonb_agg(DISTINCT jsonb_build_object('service', service, 'instance', instance_ref)),
                    '[]'::jsonb)::text
                  FROM {{_schema}}.coverage_status
                 WHERE slice_end <= {0} AND slice_end > {1}
                   AND EXISTS (SELECT 1 FROM {{_schema}}.runtime_status r
                                WHERE r.deployment_ref = {2} AND r.schema_version = 1)
                """,
                [at, inventoryFrom.Value, _deploymentReference!],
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

        long incident = await ExecuteLongAsync(
            $"SELECT count(*)::bigint FROM {_schema}.clock_state WHERE incident",
            [],
            cancellationToken);
        if (incident > 0)
        {
            return new RosterReport("unavailable", "clock_incident", []);
        }

        return new RosterReport(membership, reason, entries);
    }

    public async Task<CoverageReadOutcome> ReadCoverageAsync(string service,
                                                             string instance,
                                                             string guardId,
                                                             DateTimeOffset hostUtc,
                                                             long monotonicMs,
                                                             DateTimeOffset from,
                                                             DateTimeOffset to,
                                                             CancellationToken cancellationToken = default)
    {
        ClockOutcome admission = await AdmitReadAsync(null, guardId, hostUtc, monotonicMs, cancellationToken);
        if (!admission.Allowed)
        {
            return new CoverageReadOutcome("unavailable", admission.Reason, null);
        }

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

        string slicesJson = await ExecuteJsonAsync(
            $$"""
            SELECT coalesce(
                jsonb_agg(jsonb_build_object('epoch', epoch, 'sequence', sequence,
                                             'start', slice_start, 'end', slice_end,
                                             'count', event_count, 'disposition', disposition)
                          ORDER BY slice_start, sequence),
                '[]'::jsonb)::text
              FROM {{_schema}}.coverage_status
             WHERE service = {0} AND instance_ref = {1}
               AND slice_start < {3} AND slice_end > {2}
               AND EXISTS (SELECT 1 FROM {{_schema}}.runtime_status r
                            WHERE r.deployment_ref = {4} AND r.schema_version = 1)
            """,
            [service, instance, from, to, _deploymentReference!],
            cancellationToken);
        using JsonDocument slicesDocument = JsonDocument.Parse(slicesJson);
        var slices = new List<(Guid Epoch, long Sequence, DateTimeOffset Start, DateTimeOffset End, int Count, string Disposition)>();
        foreach (JsonElement slice in slicesDocument.RootElement.EnumerateArray())
        {
            slices.Add((
                slice.GetProperty("epoch").GetGuid(),
                slice.GetProperty("sequence").GetInt64(),
                slice.GetProperty("start").GetDateTimeOffset(),
                slice.GetProperty("end").GetDateTimeOffset(),
                slice.GetProperty("count").GetInt32(),
                slice.GetProperty("disposition").GetString()!));
        }

        string lastObservedText = await ExecuteStringAsync(
            $"SELECT coalesce(last_observed_at::text, '') FROM {_schema}.source_status " +
            "WHERE service = {0} AND instance_ref = {1}",
            [service, instance],
            cancellationToken) ?? string.Empty;
        DateTimeOffset? lastObserved = string.IsNullOrEmpty(lastObservedText)
            ? null
            : DateTimeOffset.Parse(
                lastObservedText,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        long interrupted = await ExecuteLongAsync(
            $"SELECT count(*)::bigint FROM {_schema}.producer_status " +
            "WHERE service = {0} AND instance_ref = {1} AND interrupted",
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
                string kind = lastObserved is null ? "unknown" : "gap";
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
                        : slice.Count == 0 ? "zero_traffic" : "covered";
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

        string transitionsJson = await ExecuteJsonAsync(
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

        RosterReport roster = await ReadRosterAsync(guardId, hostUtc, monotonicMs, to, cancellationToken);
        if (roster.Membership == "unavailable")
        {
            return new CoverageReadOutcome("unavailable", roster.Reason, null);
        }

        string rosterStatus = roster.Entries
            .FirstOrDefault(entry => entry.Service == service && entry.Instance == instance)
            ?.Status ?? "unknown";

        string activeEpochText = await ExecuteStringAsync(
            $"SELECT coalesce(active_epoch::text, '') FROM {_schema}.source_status " +
            "WHERE service = {0} AND instance_ref = {1}",
            [service, instance],
            cancellationToken) ?? string.Empty;
        bool pending = !string.IsNullOrEmpty(activeEpochText)
                       && slices.All(slice => !string.Equals(slice.Epoch.ToString("D"), activeEpochText, StringComparison.Ordinal));

        long pendingHandoff = await ExecuteLongAsync(
            $"SELECT count(*)::bigint FROM {_schema}.pending_status " +
            "WHERE service = {0} AND instance_ref = {1}",
            [service, instance],
            cancellationToken);

        string epochStatus = interrupted > 0
            ? "interrupted"
            : pendingHandoff > 0 ? "pending_handoff"
            : pending ? "pending" : slices.Count > 0 ? "reported" : "unknown";
        long incident = await ExecuteLongAsync(
            $"SELECT count(*)::bigint FROM {_schema}.clock_state WHERE incident",
            [],
            cancellationToken);
        if (incident > 0)
        {
            return new CoverageReadOutcome("unavailable", "clock_incident", null);
        }

        string rosterIntervalsJson = await ExecuteJsonAsync(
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

    public async Task<SummaryReadOutcome> ReadSummaryAsync(string service,
                                                           string? operation,
                                                           string guardId,
                                                           DateTimeOffset hostUtc,
                                                           long monotonicMs,
                                                           DateTimeOffset from,
                                                           DateTimeOffset to,
                                                           CancellationToken cancellationToken = default)
    {
        ClockOutcome admission = await AdmitReadAsync(null, guardId, hostUtc, monotonicMs, cancellationToken);
        if (!admission.Allowed)
        {
            return new SummaryReadOutcome("unavailable", admission.Reason, null);
        }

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
        string json = await ExecuteJsonAsync(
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
                'p95', (
                    SELECT duration_ms
                      FROM (
                          SELECT duration_ms,
                                 row_number() OVER (ORDER BY duration_ms) AS rn,
                                 count(*) OVER () AS n
                            FROM {{_schema}}.observation
                           WHERE observed_at >= {0} AND observed_at < {1} AND service = {2}
                             AND ({3} IS NULL OR operation = {3})
                             AND outcome NOT IN ('cancelled', 'unknown_completion')
                             AND duration_ms IS NOT NULL
                      ) AS ranked
                     WHERE ranked.rn = ceil(0.95 * ranked.n)
                     LIMIT 1)
            )::text
              FROM {{_schema}}.observation
             WHERE observed_at >= {0} AND observed_at < {1} AND service = {2}
               AND ({3} IS NULL OR operation = {3})
               AND EXISTS (SELECT 1 FROM {{_schema}}.runtime_status r
                            WHERE r.deployment_ref = {4} AND r.schema_version = 1)
            """,
            [.. parameters, _deploymentReference!],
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

    private ArgusDbContext CreateContext()
    {
        var builder = new NpgsqlConnectionStringBuilder(PersistenceOptions.BuildConnectionString(_databaseUrl))
        {
            MaxPoolSize = 2,
            Timeout = 5,
            CommandTimeout = 5,
        };
        var options = new DbContextOptionsBuilder<ArgusDbContext>();
        PersistenceOptions.Configure(options, builder.ConnectionString);

        return new ArgusDbContext(options.Options);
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

    private async Task<long> ExecuteLongAsync(string sql, object[] parameters, CancellationToken cancellationToken)
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken))
        {
            throw new OperationalHealthUnavailableException("busy");
        }

        try
        {
            await using var context = CreateContext();

            return await context.Database
                .SqlQueryRaw<long>($"SELECT ({sql}) AS \"Value\"", parameters)
                .SingleAsync(cancellationToken);
        }
        finally
        {
            _gate.Release();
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
