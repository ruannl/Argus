using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.Data;

namespace argus.Server.OperationalHealth;

internal sealed class InvalidHealthQueryException : Exception;

internal sealed record HealthQuery(string Window, string Service, string Operation, string Category)
{
    internal TimeSpan Width => Window switch
    {
        "15m" => TimeSpan.FromMinutes(15),
        "1h" => TimeSpan.FromHours(1),
        "24h" => TimeSpan.FromDays(1),
        "7d" => OperationalHealthNames.Retention,
        _ => throw new InvalidHealthQueryException(),
    };

    internal static bool KnownCategory(string value) => value is "probe_failed" or "runtime" or "parser_internal" or "provider_internal" or "post_commit_response" or "transport" or "invalid_response" or "upstream";

    internal static bool KnownOperation(string value) =>
        value is "health.database" or "health.http" or "billing.webhook" ||
        OperationalHealthOperations.FrontendAccepts("frontend_call", value) ||
        OperationalHealthOperations.FrontendAccepts("frontend_operation", value) ||
        OperationalHealthOperations.FrontendAccepts("frontend_diagnostic", value);

    internal static HealthQuery Parse(IQueryCollection values)
    {
        if (values.Any(pair => pair.Key is not ("window" or "service" or "operation" or "category" or "cursor") ||
                               pair.Value.Count != 1 || pair.Value[0] is not { Length: > 0 and <= 128 }))
        {
            throw new InvalidHealthQueryException();
        }

        HealthQuery query = new(values["window"].FirstOrDefault() ?? "1h", values["service"].ToString(), values["operation"].ToString(), values["category"].ToString());
        _ = query.Width;
        if (query.Service is not ("" or "backend" or "frontend") ||
            query.Operation != "" && !KnownOperation(query.Operation) ||
            query.Category != "" && !KnownCategory(query.Category))
        {
            throw new InvalidHealthQueryException();
        }

        return query;
    }

    // Only fixed-width positions travel in the cursor. Bind the position to
    // the deployment and every filter, independently of session admission.
    private byte[] Tag(string deployment, string key, string position) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"health-page-v1:{deployment}:{Window}:{Service}:{Operation}:{Category}:{position}"));

    internal string Encode(string deployment,
                           string key,
                           DateTimeOffset anchor,
                           DateTimeOffset observed,
                           long id)
    {
        string position = $"{anchor.UtcTicks:x16}{observed.UtcTicks:x16}{id:x16}";

        return position + Convert.ToHexStringLower(Tag(deployment, key, position));
    }

    internal (DateTimeOffset Anchor, DateTimeOffset Observed, long Id)? Decode(string deployment, string key, string cursor)
    {
        if (cursor == "")
        {
            return null;
        }

        if (cursor.Length != 112 || !cursor.All(char.IsAsciiHexDigitLower) ||
            !CryptographicOperations.FixedTimeEquals(Tag(deployment, key, cursor[..48]), Convert.FromHexString(cursor[48..])))
        {
            throw new InvalidHealthQueryException();
        }

        long Part(int start) => long.Parse(cursor.AsSpan(start, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        return (new(Part(0), TimeSpan.Zero), new(Part(16), TimeSpan.Zero), Part(32));
    }
}

public sealed partial class OperationalHealthStore
{
    private const int PageSize = 25;
    private static readonly JsonSerializerOptions _projection = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, RespectRequiredConstructorParameters = true };

    internal Task<AdminSnapshotResult> ReadAdminSnapshotAsync(IQueryCollection values,
                                                               string key,
                                                               string tokenHash,
                                                               CancellationToken cancellationToken)
    {
        HealthQuery query = HealthQuery.Parse(values);
        string deployment = _deploymentReference ?? throw new InvalidOperationException();
        (DateTimeOffset Anchor, DateTimeOffset Observed, long Id)? cursor = query.Decode(deployment, key, values["cursor"].ToString());

        return ReadSnapshotAsync<AdminSnapshotResult>(Clock.GuardId,
                                Clock.UtcNow,
                                Clock.MonotonicMs,
                                async (context, admission, token) =>
                                {
                                    DateTimeOffset now = admission.DatabaseUtc!.Value;
                                    DateTimeOffset cutoff = admission.Cutoff!.Value;
                                    DateTimeOffset to = cursor?.Anchor ?? now;
                                    if (to <= cutoff || to > now)
                                    {
                                        throw new InvalidHealthQueryException();
                                    }

                                    DateTimeOffset from = to - query.Width < cutoff ? cutoff : to - query.Width;
                                    RosterReport roster = await ProjectRosterAsync(context, admission, to, token);
                                    List<HealthSource> sources = await SourcesAsync(context, admission, from, to, token);
                                    HealthMetric[] metrics = await MetricsAsync(context, from, to, token);
                                    ImportTotals imports = await ImportsAsync(context, from, to, token);
                                    FailurePosition[] rows = await FailuresAsync(context, from, to, query, cursor?.Observed ?? to, cursor?.Id ?? long.MaxValue, token);
                                    string? next = rows.Length > PageSize ? query.Encode(deployment, key, to, rows[PageSize - 1].Detail.ObservedAt, rows[PageSize - 1].Id) : null;

                                    return new("ok", new(1, deployment, now, query.Window, from, to, roster.Membership, sources, metrics, imports, rows.Take(PageSize).Select(row => row.Detail).ToArray(), next));
                                },
                                _ => new("unavailable", null),
                                cancellationToken,
                                async (context, admission, snapshot, token) =>
                                {
                                    string status = await FinalAdminAdmissionAsync(context, admission, tokenHash, token);

                                    return status == "allowed"
                                        ? snapshot
                                        : new(status, null);
                                });
    }

    private Task<string> FinalAdminAdmissionAsync(ArgusDbContext context,
                                                   ClockOutcome admission,
                                                   string tokenHash,
                                                   CancellationToken cancellationToken)
    {
        string liveSession = Store.LiveSession;

        return ReadValueAsync<string>(context, $$"""
            WITH live_session AS (
                SELECT customer_id FROM sessions WHERE {{liveSession}}
            )
            SELECT CASE
                WHEN NOT EXISTS (
                    SELECT FROM {{_schema}}.runtime_status r CROSS JOIN {{_schema}}.clock_state c
                     WHERE r.deployment_ref = {1} AND r.schema_version = 1 AND c.singleton AND NOT c.incident
                       AND c.fence >= {2} AND (c.coverage_floor IS NULL OR c.coverage_floor <= {2}))
                    THEN 'unavailable'
                WHEN NOT EXISTS (SELECT FROM live_session) THEN 'unauthorized'
                WHEN NOT EXISTS (
                    SELECT FROM customers c JOIN live_session s ON s.customer_id = c.id
                     WHERE c.is_admin)
                    THEN 'forbidden'
                ELSE 'allowed'
            END
            """, [tokenHash, _deploymentReference!, admission.DatabaseUtc!.Value], cancellationToken);
    }

    private static T Projection<T>(string json) => JsonSerializer.Deserialize<T>(json, _projection) ?? throw new InvalidOperationException();

    private static void CheckSource(string service, string instance)
    {
        if (service is not ("frontend" or "backend") || instance.Length is 0 or > 128 || instance.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
        {
            throw new InvalidOperationException();
        }
    }

    private async Task<List<HealthSource>> SourcesAsync(ArgusDbContext context,
                                                       ClockOutcome admission,
                                                       DateTimeOffset from,
                                                       DateTimeOffset to,
                                                       CancellationToken token)
    {
        // Include former members and unrostered reporters. An absent inventory
        // changes the coverage claim, not the visibility of observations.
        string json = await ReadValueAsync<string>(context, $$"""
            WITH sources AS (
                SELECT service, instance_ref FROM {{_schema}}.coverage_status
                 WHERE slice_end > {0} AND slice_start < {1}
                UNION
                SELECT key, jsonb_array_elements_text(value)
                  FROM {{_schema}}.inventory, LATERAL jsonb_each(expected)
                 WHERE effective_from <= {1} AND (effective_to IS NULL OR effective_to > {0})
            ), latest AS (
                SELECT DISTINCT ON (service, instance_ref, boundary) service, instance_ref, boundary,
                       jsonb_build_object('outcome', outcome, 'observed_at', observed_at, 'duration_ms', duration_ms) AS probe
                  FROM {{_schema}}.observation
                 WHERE observed_at >= {2} AND observed_at < {1} AND boundary IN ('http_probe', 'database_probe')
                 ORDER BY service, instance_ref, boundary, observed_at DESC, observation_id DESC
            )
            SELECT coalesce(jsonb_agg(jsonb_build_array(s.service, s.instance_ref, h.probe, d.probe) ORDER BY s.service, s.instance_ref), '[]')::text
              FROM sources s
              LEFT JOIN latest h ON h.service = s.service AND h.instance_ref = s.instance_ref AND h.boundary = 'http_probe'
              LEFT JOIN latest d ON d.service = s.service AND d.instance_ref = s.instance_ref AND d.boundary = 'database_probe'
            """, [from, to, admission.Cutoff!.Value], token);
        using JsonDocument document = JsonDocument.Parse(json);
        List<HealthSource> sources = [];
        foreach (JsonElement row in document.RootElement.EnumerateArray())
        {
            string service = row[0].GetString()!;
            string instance = row[1].GetString()!;
            CheckSource(service, instance);
            CoverageReadOutcome result = await ProjectCoverageAsync(context, admission, service, instance, from, to, token);
            SourceCoverage coverage = result.Coverage ?? throw new InvalidOperationException();
            List<HealthSpan> spans = [];
            foreach (CoverageInterval interval in coverage.Intervals)
            {
                if (spans.Count > 0 && spans[^1].Kind == interval.Kind && spans[^1].End == interval.Start)
                {
                    spans[^1] = spans[^1] with { End = interval.End };
                }
                else
                {
                    spans.Add(new(interval.Kind, interval.Start, interval.End));
                }
            }

            sources.Add(new(service, instance, coverage.Roster, coverage.EpochStatus, coverage.LastObserved, Probe(row[2]), Probe(row[3]), spans));
        }

        return sources;
    }

    private static HealthProbe? Probe(JsonElement value)
    {
        HealthProbe? probe = value.Deserialize<HealthProbe>(_projection);

        return probe is null or { Outcome: "success" or "system_failure", DurationMs: >= 0 and <= 86400000 } ? probe : throw new InvalidOperationException();
    }

    private async Task<HealthMetric[]> MetricsAsync(ArgusDbContext context,
                                                    DateTimeOffset from,
                                                    DateTimeOffset to,
                                                    CancellationToken token)
    {
        string json = await ReadValueAsync<string>(context, $$"""
            SELECT coalesce(jsonb_agg(m ORDER BY service, boundary, operation, instance NULLS FIRST), '[]')::text FROM (
                SELECT service, instance_ref AS instance, boundary, operation, count(*) AS total,
                       count(*) FILTER (WHERE completed) AS completed,
                       count(*) FILTER (WHERE outcome = 'system_failure') AS failures,
                       count(*) FILTER (WHERE refusal = 'validation') AS validation,
                       count(*) FILTER (WHERE refusal = 'access') AS access,
                       count(*) FILTER (WHERE refusal = 'lifecycle') AS lifecycle,
                       count(*) FILTER (WHERE refusal = 'rate_limit') AS rate_limit,
                       count(*) FILTER (WHERE outcome = 'cancelled') AS cancelled,
                       count(*) FILTER (WHERE outcome = 'unknown_completion') AS unknown,
                       count(duration_ms) FILTER (WHERE completed) AS samples,
                       percentile_disc(0.95) WITHIN GROUP (ORDER BY duration_ms) FILTER (WHERE completed) AS p95_ms,
                       min(observed_at) AS first_observed, max(observed_at) AS last_observed
                  FROM (
                    SELECT *, outcome NOT IN ('cancelled','unknown_completion') AS completed,
                           CASE WHEN outcome = 'expected_refusal' THEN failure_category END AS refusal
                      FROM {{_schema}}.observation WHERE observed_at >= {0} AND observed_at < {1}
                       AND boundary IN ('frontend_operation','frontend_call','backend_rest')
                  ) o
                 GROUP BY service, boundary, operation, ROLLUP(instance_ref)
            ) m
            """, [from, to], token);
        HealthMetric[] metrics = Projection<HealthMetric[]>(json);
        foreach (HealthMetric metric in metrics)
        {
            CheckSource(metric.Service, metric.Instance ?? "all");
            if (!HealthQuery.KnownOperation(metric.Operation))
            {
                throw new InvalidOperationException();
            }
        }

        return metrics;
    }

    private async Task<ImportTotals> ImportsAsync(ArgusDbContext context,
                                                 DateTimeOffset from,
                                                 DateTimeOffset to,
                                                 CancellationToken token) =>
        Projection<ImportTotals>(await ReadValueAsync<string>(context, $$"""
            SELECT jsonb_build_object(
                'inspected', count(*) FILTER (WHERE milestone = 'imports.inspected'),
                'prepared', count(*) FILTER (WHERE milestone = 'imports.prepared'),
                'first_commits', count(*) FILTER (WHERE milestone = 'imports.first_commit'),
                'replays', count(*) FILTER (WHERE milestone = 'imports.receipt_replay'),
                'rejections', count(*) FILTER (WHERE rest = 'expected_refusal'),
                'failures', count(*) FILTER (WHERE rest = 'system_failure' AND failure_category IS DISTINCT FROM 'post_commit_response'),
                'unconfirmed', count(*) FILTER (WHERE rest = 'unknown_completion')
            )::text FROM (
                SELECT CASE WHEN boundary = 'import_milestone' AND outcome = 'success' THEN operation END AS milestone,
                       CASE WHEN boundary = 'backend_rest' THEN outcome END AS rest, failure_category
                  FROM {{_schema}}.observation
                 WHERE observed_at >= {0} AND observed_at < {1} AND service = 'backend' AND operation LIKE 'imports.%'
            ) i
            """, [from, to], token));

    private sealed record FailurePosition(long Id, HealthFailure Detail);

    private async Task<FailurePosition[]> FailuresAsync(ArgusDbContext context,
                                                        DateTimeOffset from,
                                                        DateTimeOffset to,
                                                        HealthQuery query,
                                                        DateTimeOffset before,
                                                        long id,
                                                        CancellationToken token)
    {
        string json = await ReadValueAsync<string>(context, $$"""
            SELECT coalesce(jsonb_agg(jsonb_build_object('id', observation_id, 'detail', to_jsonb(f) - 'observation_id')
                                      ORDER BY observed_at DESC, observation_id DESC), '[]')::text
              FROM (
                SELECT observation_id, observed_at, service, instance_ref AS instance, boundary, operation,
                       outcome, status, duration_ms, failure_category AS category, correlation_ref, customer_ref
                  FROM {{_schema}}.observation
                 WHERE outcome = 'system_failure' AND observed_at >= {0} AND observed_at < {1}
                   AND ({2} = '' OR service = {2}) AND ({3} = '' OR operation = {3}) AND ({4} = '' OR failure_category = {4})
                   AND (observed_at, observation_id) < ({5}, {6})
                 ORDER BY observed_at DESC, observation_id DESC LIMIT {7}
              ) f
            """, [from, to, query.Service, query.Operation, query.Category, before, id, PageSize + 1], token);
        FailurePosition[] rows = Projection<FailurePosition[]>(json);
        foreach (FailurePosition row in rows)
        {
            HealthFailure item = row.Detail;
            CheckSource(item.Service, item.Instance);
            if (!HealthQuery.KnownOperation(item.Operation) || !HealthQuery.KnownCategory(item.Category) ||
                item.Status is < 100 or > 599 || item.DurationMs is < 0 or > 86400000 ||
                item.CorrelationRef is { } reference && (reference.Length != 32 || !reference.All(char.IsAsciiHexDigitLower)))
            {
                throw new InvalidOperationException();
            }
        }

        return rows;
    }
}
