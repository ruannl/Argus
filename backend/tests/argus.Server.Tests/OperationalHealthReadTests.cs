using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.OperationalHealth;

namespace argus.Server.Tests;

public sealed class OperationalHealthReadTests : OperationalHealthTestBase
{
    [Fact]
    public async Task RosterDistinguishesExpectedMissingAndExtraSources()
    {
        await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            """{"frontend":["frontend-1","frontend-2"],"backend":["backend-1"]}""");

        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        await AppendWindowAsync(grant, 1, OperationalHealthNames.DispositionComplete, 1);

        (LaunchGrant extraGrant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-3");
        await AppendWindowAsync(extraGrant, 1, OperationalHealthNames.DispositionComplete, 1, "frontend-3");

        RosterReport report = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);

        Assert.Equal("known", report.Membership);
        Assert.Equal("expected", Entry(report, "frontend", "frontend-1").Status);
        Assert.Equal("missing", Entry(report, "frontend", "frontend-2").Status);
        Assert.Equal("missing", Entry(report, "backend", "backend-1").Status);
        Assert.Equal("extra", Entry(report, "frontend", "frontend-3").Status);
    }

    [Fact]
    public async Task RosterReportsOverlappingAndExpiredInventoryWithoutInferringFromSenders()
    {
        await QualifyClockAsync();
        await ExecuteOwnerSqlAsync($$"""
            INSERT INTO {{Schema}}.inventory (generation, effective_from, effective_to, expected)
            VALUES
                (1, clock_timestamp() - interval '2 hours', clock_timestamp() + interval '2 hours',
                 '{"frontend":["frontend-1"]}'::jsonb),
                (2, clock_timestamp() - interval '1 hour', clock_timestamp() + interval '1 hour',
                 '{"frontend":["frontend-2"]}'::jsonb);
            """);

        RosterReport overlapping = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);
        Assert.Equal("overlapping", overlapping.Membership);

        await ExecuteOwnerSqlAsync($"DELETE FROM {Schema}.inventory");
        await ExecuteOwnerSqlAsync($$"""
            INSERT INTO {{Schema}}.inventory (generation, effective_from, effective_to, expected)
            VALUES (1, clock_timestamp() - interval '2 hours', clock_timestamp() - interval '1 hour',
                    '{"frontend":["frontend-1"]}'::jsonb);
            """);

        RosterReport expired = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);
        Assert.Equal("expired", expired.Membership);
        Assert.Empty(expired.Entries);
    }

    [Fact]
    public async Task InventoryRejectsNonStringInstanceValues()
    {
        InventoryOutcome outcome = await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            """{"frontend":[123]}""");

        Assert.Equal("rejected", outcome.Status);
        Assert.Equal("invalid_instance", outcome.Reason);
    }

    [Fact]
    public async Task RosterUsesObservationTimeForHistoricalReads()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await MaintenanceStore.ApplyInventoryAsync(
            1,
            now.AddHours(-2),
            now.AddHours(1),
            """{"frontend":["frontend-1"]}""");
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);

        RosterReport historical = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start.AddTicks(-1));
        Assert.Equal("missing", Entry(historical, "frontend", "frontend-1").Status);

        RosterReport current = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            end.AddMilliseconds(1));
        Assert.Equal("expected", Entry(current, "frontend", "frontend-1").Status);
    }

    [Fact]
    public async Task CoverageDistinguishesZeroTrafficGapsPartialsAndEpochChanges()
    {
        (LaunchGrant first, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset firstStart, DateTimeOffset firstEnd) = await AppendWindowAsync(
            first,
            1,
            OperationalHealthNames.DispositionComplete,
            0);
        (DateTimeOffset secondStart, DateTimeOffset secondEnd) = await AppendWindowAsync(
            first,
            2,
            OperationalHealthNames.DispositionPartial,
            0,
            after: firstEnd.AddMilliseconds(1));

        await MaintenanceStore.ApplyInventoryAsync(
            1,
            firstStart,
            secondStart,
            """{"frontend":["frontend-1"]}""");
        (LaunchGrant second, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset thirdStart, DateTimeOffset thirdEnd) = await AppendWindowAsync(
            second,
            1,
            OperationalHealthNames.DispositionComplete,
            1,
            after: secondEnd.AddMilliseconds(1));
        await MaintenanceStore.ApplyInventoryAsync(
            2,
            secondStart,
            thirdEnd.AddHours(1),
            """{"frontend":["frontend-1"]}""");

        CoverageReadOutcome outcome = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            firstStart,
            thirdEnd);

        Assert.Equal("ok", outcome.Status);
        Assert.NotNull(outcome.Coverage);
        string[] kinds = outcome.Coverage!.Intervals.Select(interval => interval.Kind).ToArray();
        Assert.Contains("zero_traffic", kinds);
        Assert.Contains("partial", kinds);
        Assert.Contains("gap", kinds);
        Assert.Contains("epoch_change_gap", kinds);
        Assert.Contains("covered", kinds);
        Assert.Contains("roster_change", kinds);
        Assert.Contains(outcome.Coverage.Intervals, interval => interval.Roster == "expected");
        Assert.Equal("reported", outcome.Coverage.EpochStatus);
    }

    [Fact]
    public async Task CoverageReportsAPendingHandoffWithoutPromotingIt()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);
        _ = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            OperationalHealthNames.LaunchGrantLifetime);

        CoverageReadOutcome coverage = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);

        Assert.Equal("pending_handoff", coverage.Coverage!.EpochStatus);
    }

    [Fact]
    public async Task ProducerRegressionMarksTheNewSlicePartialWithoutExtendingHistory()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);

        string payload = ObservationJson(1, Midpoint(start, end));
        BatchOutcome regression = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            grant.Epoch,
            grant.Proof,
            2,
            start,
            end,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);

        Assert.Equal("accepted", regression.Status);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.coverage_status WHERE sequence = 2 AND disposition = 'partial'"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.producer_status WHERE interrupted"));

        await MaintenanceStore.ApplyInventoryAsync(
            1,
            start,
            end.AddHours(1),
            """{"frontend":["frontend-1"]}""");
        CoverageReadOutcome coverage = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal("interrupted", coverage.Coverage!.EpochStatus);
        Assert.Contains(coverage.Coverage.Intervals, interval => interval.Kind == "partial");
    }

    [Fact]
    public async Task SummaryUsesNearestRankP95AndNullForAnEmptySample()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(instance: "frontend-1");
        TimeSpan span = end - start;
        object[] observations =
        [
            Observation("success", 100, start + TimeSpan.FromTicks(span.Ticks * 1 / 11)),
            Observation("success", 200, start + TimeSpan.FromTicks(span.Ticks * 2 / 11)),
            Observation("success", 300, start + TimeSpan.FromTicks(span.Ticks * 3 / 11)),
            Observation("success", 400, start + TimeSpan.FromTicks(span.Ticks * 4 / 11)),
            Observation("success", 500, start + TimeSpan.FromTicks(span.Ticks * 5 / 11)),
            Observation("system_failure", 600, start + TimeSpan.FromTicks(span.Ticks * 6 / 11)),
            Observation("system_failure", 700, start + TimeSpan.FromTicks(span.Ticks * 7 / 11)),
            Observation("expected_refusal", 800, start + TimeSpan.FromTicks(span.Ticks * 8 / 11)),
            Observation("cancelled", 900, start + TimeSpan.FromTicks(span.Ticks * 9 / 11)),
            Observation("unknown_completion", 1000, start + TimeSpan.FromTicks(span.Ticks * 10 / 11)),
        ];
        string payload = JsonSerializer.Serialize(observations);
        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            end,
            10,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", accepted.Status);

        SummaryReadOutcome summary = await RuntimeStore.ReadSummaryAsync(
            OperationalHealthNames.ServiceFrontend,
            "test.operation",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal("ok", summary.Status);
        Assert.NotNull(summary.Summary);
        Assert.Equal(8, summary.Summary!.Completed);
        Assert.Equal(2, summary.Summary.Failures);
        Assert.Equal(2d / 8d, summary.Summary.FailureRate);
        Assert.Equal(800, summary.Summary.P95DurationMs);
        Assert.Equal(1, summary.Summary.Cancelled);
        Assert.Equal(1, summary.Summary.Unknown);

        SummaryReadOutcome empty = await RuntimeStore.ReadSummaryAsync(
            OperationalHealthNames.ServiceFrontend,
            "not.observed",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal(0, empty.Summary!.Completed);
        Assert.Null(empty.Summary.P95DurationMs);
        Assert.Null(empty.Summary.FailureRate);
    }

    private async Task<(DateTimeOffset Start, DateTimeOffset End)> AppendWindowAsync(
        LaunchGrant grant,
        long sequence,
        string disposition,
        int count,
        string instance = "frontend-1",
        DateTimeOffset? after = null)
    {
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(
            OperationalHealthNames.ServiceFrontend,
            instance,
            after: after);
        string payload = ObservationJson(count, Midpoint(start, end));
        BatchOutcome outcome = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            instance,
            grant.Epoch,
            grant.Proof,
            sequence,
            start,
            end,
            count,
            disposition,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", outcome.Status);

        return (start, end);
    }

    private static object Observation(string outcome, int durationMs, DateTimeOffset observedAt) => new
    {
        boundary = OperationalHealthNames.BoundaryFrontendOperation,
        operation = "test.operation",
        outcome,
        status = 200,
        duration_ms = durationMs,
        failure_category = (string?)null,
        correlation_ref = (string?)null,
        observed_at = observedAt,
    };

    private static RosterEntry Entry(RosterReport report, string service, string instance) =>
        report.Entries.Single(entry =>
            entry.Service == service &&
            entry.Instance == instance);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
