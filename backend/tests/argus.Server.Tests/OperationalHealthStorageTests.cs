using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using Npgsql;

namespace argus.Server.Tests;

public sealed class OperationalHealthStorageTests : OperationalHealthTestBase
{
    [Fact]
    public async Task InstallRequiresThePreProvisionedOwnedSchema()
    {
        string maintenanceUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(DatabaseUrl),
            DatabaseIsolationContract.OwnerRole);
        string missing = "oh_missing_" + Guid.NewGuid().ToString("N");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OperationalHealthStore.InstallAsync(maintenanceUrl, missing, Deployment));

        string wrongOwner = "oh_wrong_" + Guid.NewGuid().ToString("N");
        await ExecuteAdminSqlAsync($"CREATE SCHEMA {wrongOwner}");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OperationalHealthStore.InstallAsync(maintenanceUrl, wrongOwner, Deployment));
        }
        finally
        {
            await ExecuteAdminSqlAsync($"DROP SCHEMA IF EXISTS {wrongOwner} CASCADE");
        }
    }

    [Fact]
    public async Task RuntimeCannotChangeOwnershipInventoryOrReadVerifiers()
    {
        await ActivateNewAsync(OperationalHealthNames.ServiceFrontend, "instance-1");

        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"UPDATE {Schema}.source_state SET active_generation = 999"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"INSERT INTO {Schema}.inventory (generation, effective_from, expected) VALUES (1, clock_timestamp(), '{{}}'::jsonb)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.launch_reservation"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.clock_guard"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.source_state"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.coverage_slice"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"UPDATE {Schema}.clock_state SET incident = false"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"CREATE SCHEMA oh_runtime_should_not_create"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"CREATE TABLE {Schema}.runtime_probe (id integer)"));

        long observations = await ScalarAsync($"SELECT count(*) FROM {Schema}.observation");
        Assert.Equal(0L, observations);
    }

    [Fact]
    public async Task DelayedSupersededFirstStartCannotDisplaceTheActiveReplacement()
    {
        await QualifyClockAsync();
        LaunchGrant old = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        LaunchGrant replacement = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);

        ActivationOutcome replacementOutcome = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            replacement.Generation,
            replacement.Epoch,
            replacement.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("active", replacementOutcome.Status);

        ActivationOutcome delayedOld = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            old.Generation,
            old.Epoch,
            old.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", delayedOld.Status);
        Assert.Equal("superseded_reservation", delayedOld.Reason);

        long activeGeneration = await ScalarAsync(
            $"SELECT active_generation FROM {Schema}.source_status WHERE service = 'frontend' AND instance_ref = 'instance-1'");
        Assert.Equal(replacement.Generation, activeGeneration);

        ActivationOutcome idempotentRetry = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            replacement.Generation,
            replacement.Epoch,
            replacement.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("active", idempotentRetry.Status);
        Assert.Equal(replacement.Generation, await ScalarAsync(
            $"SELECT active_generation FROM {Schema}.source_status WHERE service = 'frontend' AND instance_ref = 'instance-1'"));

        string payload = ObservationJson(1, DateTimeOffset.UtcNow.AddSeconds(-5));
        BatchOutcome wrongProof = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            replacement.Epoch,
            "wrong-proof",
            1,
            DateTimeOffset.UtcNow.AddSeconds(-10),
            DateTimeOffset.UtcNow,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", wrongProof.Status);
        Assert.Equal("not_active", wrongProof.Reason);

        LaunchGrant left = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        LaunchGrant right = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        Task<ActivationOutcome> leftActivation = RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            left.Generation,
            left.Epoch,
            left.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Task<ActivationOutcome> rightActivation = RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            right.Generation,
            right.Epoch,
            right.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        ActivationOutcome[] outcomes = await Task.WhenAll(leftActivation, rightActivation);
        Assert.Single(outcomes, outcome => outcome.Status == "active");

        await ExecuteOwnerSqlAsync(
            $"UPDATE {Schema}.launch_reservation SET expires_at = clock_timestamp() - interval '1 second' " +
            $"WHERE service = 'frontend' AND instance_ref = 'instance-1' AND generation = {replacement.Generation}");
        ActivationOutcome expiredRetry = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            replacement.Generation,
            replacement.Epoch,
            replacement.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.NotEqual("active", expiredRetry.Status);
    }

    [Fact]
    public async Task SliceReplayIsIdempotentAndAConflictingRetryWritesNothing()
    {
        (LaunchGrant grant, ActivationOutcome outcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", outcome.Status);

        DateTimeOffset start = DateTimeOffset.UtcNow.AddSeconds(-10);
        string payload = ObservationJson(2, start.AddSeconds(1));
        string payloadHash = Hash(payload);

        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            start.AddSeconds(10),
            2,
            OperationalHealthNames.DispositionComplete,
            payloadHash,
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", accepted.Status);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status"));

        string partialPayload = "[]";
        BatchOutcome partial = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            start.AddSeconds(10),
            start.AddSeconds(20),
            0,
            OperationalHealthNames.DispositionPartial,
            Hash(partialPayload),
            partialPayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", partial.Status);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.coverage_status WHERE disposition = 'partial' AND event_count = 0"));

        BatchOutcome duplicate = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            start.AddSeconds(10),
            2,
            OperationalHealthNames.DispositionComplete,
            payloadHash,
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("duplicate", duplicate.Status);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        BatchOutcome conflict = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            start.AddSeconds(10),
            2,
            OperationalHealthNames.DispositionComplete,
            Hash("different"),
            ObservationJson(2, start.AddSeconds(2)),
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", conflict.Status);
        Assert.Equal("conflict", conflict.Reason);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        BatchOutcome mismatch = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            start,
            start.AddSeconds(10),
            3,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", mismatch.Status);
        Assert.Equal("count_mismatch", mismatch.Reason);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        BatchOutcome overflow = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            3,
            start.AddSeconds(20),
            start.AddSeconds(30),
            OperationalHealthNames.MaxObservationsPerSlice + 1,
            OperationalHealthNames.DispositionComplete,
            Hash("[]"),
            "[]",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", overflow.Status);
        Assert.Equal("invalid", overflow.Reason);
    }

    [Fact]
    public async Task ClockGuardLatchesBackwardAndForwardDiscontinuities()
    {
        await QualifyClockAsync();

        await ExecuteOwnerSqlAsync(
            $"UPDATE {Schema}.clock_state SET fence = clock_timestamp() + interval '1 hour', " +
            $"incident = false, last_validated_at = clock_timestamp(), " +
            $"last_monotonic_ms = {Clock.MonotonicMs}, last_guard_id = '{Clock.GuardId}'");
        Clock.OffsetMs += 2000;
        ClockOutcome backward = await RuntimeStore.CheckClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.False(backward.Allowed);
        Assert.Equal("backward", backward.Reason);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
        ClockResumeOutcome behindFence = await MaintenanceStore.ResumeClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", behindFence.Status);
        Assert.Equal("behind_fence", behindFence.Reason);

        await ExecuteOwnerSqlAsync(
            $"UPDATE {Schema}.clock_state SET incident = false, fence = clock_timestamp(), " +
            $"last_validated_at = clock_timestamp() - interval '1 hour', " +
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, last_guard_id = '{Clock.GuardId}'");
        Clock.OffsetMs += 1000;
        ClockOutcome forward = await RuntimeStore.CheckClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.False(forward.Allowed);
        Assert.Equal("forward", forward.Reason);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
    }

    [Fact]
    public async Task RetentionPredicateUsesTheExactSevenDayBoundary()
    {
        ClockOutcome qualified = await QualifyClockAsync();
        Assert.True(qualified.Allowed);
        DateTimeOffset fence = qualified.Fence!.Value;
        DateTimeOffset exact = fence.AddDays(-7);
        DateTimeOffset earlier = exact.AddTicks(-10);
        Guid slice = Guid.NewGuid();

        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.coverage_slice
                (slice_id, service, instance_ref, epoch, sequence, slice_start, slice_end,
                 event_count, disposition, payload_hash)
            VALUES
                ('{slice}', 'frontend', 'instance-1', gen_random_uuid(), 99,
                 '{Format(exact.AddSeconds(-1))}', '{Format(exact)}', 2, 'complete', 'test');
            INSERT INTO {Schema}.observation
                (slice_id, service, instance_ref, boundary, operation, outcome, observed_at)
            VALUES
                ('{slice}', 'frontend', 'instance-1', 'frontend_operation', 'test.operation',
                 'success', '{Format(earlier)}'),
                ('{slice}', 'frontend', 'instance-1', 'frontend_operation', 'test.operation',
                 'success', '{Format(exact)}');
            """);

        long expired = await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation " +
            $"WHERE observed_at < (SELECT fence - interval '7 days' FROM {Schema}.clock_state)");
        long eligible = await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation " +
            $"WHERE observed_at >= (SELECT fence - interval '7 days' FROM {Schema}.clock_state)");
        Assert.Equal(1L, expired);
        Assert.Equal(1L, eligible);

        long expiredOneMicrosecondLater = await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation " +
            $"WHERE observed_at < (SELECT (fence + interval '1 microsecond') - interval '7 days' FROM {Schema}.clock_state)");
        Assert.Equal(2L, expiredOneMicrosecondLater);

        Guid reapSlice = Guid.NewGuid();
        DateTimeOffset oldObservation = DateTimeOffset.UtcNow.AddDays(-8);
        DateTimeOffset recentObservation = DateTimeOffset.UtcNow.AddDays(-6);
        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.coverage_slice
                (slice_id, service, instance_ref, epoch, sequence, slice_start, slice_end,
                 event_count, disposition, payload_hash)
            VALUES
                ('{reapSlice}', 'frontend', 'instance-1', gen_random_uuid(), 100,
                 '{Format(oldObservation.AddSeconds(-1))}', '{Format(recentObservation.AddSeconds(1))}', 2, 'complete', 'test');
            INSERT INTO {Schema}.observation
                (slice_id, service, instance_ref, boundary, operation, outcome, observed_at)
            VALUES
                ('{reapSlice}', 'frontend', 'instance-1', 'frontend_operation', 'test.operation',
                 'success', '{Format(oldObservation)}'),
                ('{reapSlice}', 'frontend', 'instance-1', 'frontend_operation', 'test.operation',
                 'success', '{Format(recentObservation)}');
            """);
        ReapOutcome reap = await RuntimeStore.ReapAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            100);
        Assert.Equal("ok", reap.Status);
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE observed_at = '{Format(oldObservation)}'"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE observed_at = '{Format(recentObservation)}'"));

        var restarted = new OperationalHealthStore(MaintenanceDatabaseUrl, Schema);
        Assert.Equal(Deployment, await restarted.ReadDeploymentAsync());
    }

    [Fact]
    public async Task EpochRestartKeepsCommittedHistoryAndRejectsTheRetiredOwner()
    {
        (LaunchGrant first, ActivationOutcome firstOutcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", firstOutcome.Status);

        DateTimeOffset start = DateTimeOffset.UtcNow.AddSeconds(-10);
        string payload = ObservationJson(2, start.AddSeconds(1));
        BatchOutcome firstBatch = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Epoch,
            first.Proof,
            1,
            start,
            start.AddSeconds(10),
            2,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", firstBatch.Status);

        (LaunchGrant second, ActivationOutcome secondOutcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", secondOutcome.Status);

        BatchOutcome oldOwner = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Epoch,
            first.Proof,
            2,
            start.AddSeconds(10),
            start.AddSeconds(20),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(ObservationJson(1, start.AddSeconds(15))),
            ObservationJson(1, start.AddSeconds(15)),
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", oldOwner.Status);

        BatchOutcome retryCommitted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Epoch,
            first.Proof,
            1,
            start,
            start.AddSeconds(10),
            2,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", retryCommitted.Status);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status"));
    }

    [Fact]
    public async Task InventoryGenerationIsAuthoritativeAndIndependentOfSenderActivity()
    {
        InventoryOutcome first = await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            null,
            """{"frontend":["instance-1"],"backend":["backend-1"]}""");
        Assert.Equal("applied", first.Status);

        InventoryOutcome stale = await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow,
            null,
            """{"frontend":[],"backend":[]}""");
        Assert.Equal("rejected", stale.Status);
        Assert.Equal("stale_generation", stale.Reason);

        await ActivateNewAsync(OperationalHealthNames.ServiceFrontend, "unexpected-instance");

        long generations = await ScalarAsync($"SELECT count(*) FROM {Schema}.inventory");
        long expectedFrontend = await ScalarAsync(
            $"SELECT jsonb_array_length(expected -> 'frontend') FROM {Schema}.inventory WHERE generation = 1");
        Assert.Equal(1L, generations);
        Assert.Equal(1L, expectedFrontend);
    }

    [Fact]
    public async Task ClockIncidentBlocksActivationAndCleanupUntilRestrictedRecovery()
    {
        (LaunchGrant grant, ActivationOutcome active) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", active.Status);

        DateTimeOffset start = DateTimeOffset.UtcNow.AddSeconds(-10);
        string payload = ObservationJson(1, start.AddSeconds(5));
        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            start.AddSeconds(10),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", accepted.Status);

        await ExecuteOwnerSqlAsync(
            $"UPDATE {Schema}.clock_state SET incident = false, fence = clock_timestamp(), " +
            $"last_validated_at = clock_timestamp() - interval '1 hour', " +
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, last_guard_id = '{Clock.GuardId}'");
        Clock.OffsetMs += 1000;
        ClockOutcome forward = await RuntimeStore.CheckClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("forward", forward.Reason);

        LaunchGrant blocked = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        ActivationOutcome blockedActivation = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            blocked.Generation,
            blocked.Epoch,
            blocked.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("unavailable", blockedActivation.Status);

        BatchOutcome blockedBatch = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            start.AddSeconds(10),
            start.AddSeconds(20),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("unavailable", blockedBatch.Status);

        ReapOutcome blockedReap = await RuntimeStore.ReapAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            100);
        Assert.Equal("unavailable", blockedReap.Status);
        ReapOutcome maintenanceBlockedReap = await MaintenanceStore.ReapAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            100);
        Assert.Equal("unavailable", maintenanceBlockedReap.Status);
        ClockOutcome blockedRead = await RuntimeStore.AdmitReadAsync(
            "saved-anchor",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.False(blockedRead.Allowed);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        ClockResumeOutcome resumed = await MaintenanceStore.ResumeClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("resumed", resumed.Status);

        ClockOutcome resumedRead = await RuntimeStore.AdmitReadAsync(
            "saved-anchor",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.True(resumedRead.Allowed);

        var restartedRuntime = new OperationalHealthStore(RuntimeDatabaseUrl, Schema);
        ClockOutcome restartedRead = await restartedRuntime.AdmitReadAsync(
            "saved-anchor",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.True(restartedRead.Allowed);

        DateTimeOffset postRecoveryStart = DateTimeOffset.UtcNow;
        BatchOutcome afterRecovery = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            postRecoveryStart,
            postRecoveryStart.AddSeconds(1),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", afterRecovery.Status);

        BatchOutcome staleBuffered = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            3,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddSeconds(-30),
            1,
            OperationalHealthNames.DispositionPartial,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", staleBuffered.Status);
        Assert.Equal("stale_slice", staleBuffered.Reason);
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Format(DateTimeOffset value) =>
        value.ToString("O", CultureInfo.InvariantCulture);
}
