using System.Diagnostics;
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
    public async Task LiveProvisionerAndInstallerCreateOnlyTheEmptyOwnedSchema()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        string? container = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME");
        string? clusterId = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_ID");
        Assert.False(string.IsNullOrEmpty(container));

        string repoRoot = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(repoRoot, "scripts", "provision-operational-health-schema.mjs")))
        {
            DirectoryInfo? parent = Directory.GetParent(repoRoot);
            Assert.NotNull(parent);
            repoRoot = parent.FullName;
        }

        await PersistenceTestSupport.DropSchemaAsync(databaseUrl, OperationalHealthNames.Schema);
        try
        {
            var start = new ProcessStartInfo("node", "scripts/provision-operational-health-schema.mjs")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["ARGUS_ADMIN_DATABASE_URL"] = databaseUrl;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_DATABASE"] = "argus_test";
            start.Environment["ARGUS_DOCKER_CONTAINER"] = container;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_SCHEMA"] = OperationalHealthNames.Schema;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME"] = container;
            if (!string.IsNullOrEmpty(clusterId))
            {
                start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID"] = clusterId;
            }

            using var process = Process.Start(start);
            Assert.NotNull(process);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            string output = await stdout;
            string error = await stderr;
            Assert.True(process.ExitCode == 0, $"provisioner failed: {error} {output}");

            string maintenanceUrl = DatabaseRoleFixture.AppendRole(
                DatabaseRoleFixture.MigratorUrl(databaseUrl),
                DatabaseIsolationContract.OwnerRole);
            await OperationalHealthStore.InstallAsync(
                maintenanceUrl,
                OperationalHealthNames.Schema,
                Deployment);
            var live = new OperationalHealthStore(maintenanceUrl, OperationalHealthNames.Schema, Deployment);
            Assert.Equal(Deployment, await live.ReadDeploymentAsync());
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, OperationalHealthNames.Schema);
        }
    }

    [Fact]
    public async Task InstallRefusesRuntimeSchemaCreate()
    {
        await ExecuteOwnerSqlAsync($"GRANT CREATE ON SCHEMA {Schema} TO argus_runtime");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment));
        }
        finally
        {
            await ExecuteOwnerSqlAsync($"REVOKE CREATE ON SCHEMA {Schema} FROM argus_runtime");
        }
    }

    [Fact]
    public async Task RepeatInstallOfTheSameDeploymentSucceeds()
    {
        await OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment);

        Assert.Equal(Deployment, await MaintenanceStore.ReadDeploymentAsync());
        Assert.Equal(1L, await ScalarOwnerAsync(
            $"SELECT coalesce(max(version), 0)::bigint FROM {Schema}.schema_version"));
    }

    [Fact]
    public async Task MisboundRuntimeCannotAdmitOrReadTelemetry()
    {
        var misbound = new OperationalHealthStore(RuntimeDatabaseUrl, Schema, "other-deployment");

        await Assert.ThrowsAsync<OperationalHealthUnavailableException>(() =>
            misbound.CheckClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs));
        await Assert.ThrowsAsync<OperationalHealthUnavailableException>(() =>
            misbound.ReadRosterAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, DateTimeOffset.UtcNow));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
    }

    [Fact]
    public async Task InstallRefusesADifferentDeploymentBeforeChangingTheCatalog()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, "other-deployment"));

        Assert.Equal(Deployment, await MaintenanceStore.ReadDeploymentAsync());
        Assert.Equal(1L, await ScalarOwnerAsync(
            $"SELECT coalesce(max(version), 0)::bigint FROM {Schema}.schema_version"));
        Assert.Equal(1L, await ScalarOwnerAsync(
            $"SELECT count(*)::bigint FROM pg_namespace WHERE nspname = '{Schema}'"));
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

        ActivationOutcome wrongEpoch = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            replacement.Generation,
            Guid.NewGuid(),
            replacement.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", wrongEpoch.Status);
        Assert.Equal("epoch", wrongEpoch.Reason);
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
    public async Task ExpiredFirstStartWritesNothing()
    {
        await QualifyClockAsync();
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        await ExecuteOwnerSqlAsync(
            $"UPDATE {Schema}.launch_reservation SET expires_at = clock_timestamp() - interval '1 second' " +
            $"WHERE service = 'frontend' AND instance_ref = 'instance-1' AND generation = {grant.Generation}");
        long fenceBefore = await ScalarAsync(
            $"SELECT extract(epoch FROM fence)::bigint FROM {Schema}.clock_state");

        ActivationOutcome outcome = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Generation,
            grant.Epoch,
            grant.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);

        Assert.Equal("rejected", outcome.Status);
        Assert.Equal("expired", outcome.Reason);
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.source_status WHERE active_generation = {grant.Generation}"));
        Assert.Equal(fenceBefore, await ScalarAsync(
            $"SELECT extract(epoch FROM fence)::bigint FROM {Schema}.clock_state"));
    }

    [Fact]
    public async Task ReservationCleanupDoesNotReuseAnIssuedGeneration()
    {
        await QualifyClockAsync();
        LaunchGrant first = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);
        await ExecuteOwnerSqlAsync(
            $"DELETE FROM {Schema}.launch_reservation " +
            $"WHERE service = 'frontend' AND instance_ref = 'instance-1' AND generation = {first.Generation}");

        LaunchGrant second = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            OperationalHealthNames.LaunchGrantLifetime);

        Assert.Equal(first.Generation + 1, second.Generation);
        ActivationOutcome missing = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Generation,
            first.Epoch,
            first.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", missing.Status);
        ActivationOutcome active = await RuntimeStore.ActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            second.Generation,
            second.Epoch,
            second.Proof,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("active", active.Status);
    }

    [Fact]
    public async Task SliceReplayIsIdempotentAndAConflictingRetryWritesNothing()
    {
        (LaunchGrant grant, ActivationOutcome outcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", outcome.Status);

        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync();
        string payload = ObservationJson(2, Midpoint(start, end));
        string payloadHash = Hash(payload);

        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            end,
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

        (DateTimeOffset partialStart, DateTimeOffset partialEnd) = await LiveWindowAsync();
        string partialPayload = "[]";
        BatchOutcome partial = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            partialStart,
            partialEnd,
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
            end,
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
            start.AddSeconds(1),
            2,
            OperationalHealthNames.DispositionComplete,
            Hash("different"),
            ObservationJson(2, start.AddMilliseconds(500)),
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
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, last_guard_id = '{Clock.GuardId}'; " +
            $"UPDATE {Schema}.clock_guard SET qualified = true, " +
            $"last_validated_at = clock_timestamp() - interval '1 hour', " +
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, " +
            $"last_host_utc = clock_timestamp() - interval '1 hour' WHERE guard_id = '{Clock.GuardId}'");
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
    public async Task HeldClockLockDoesNotLatchAFalseIncident()
    {
        await QualifyClockAsync();
        string ownerUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(DatabaseUrl),
            DatabaseIsolationContract.OwnerRole);
        await using var owner = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(ownerUrl));
        await owner.OpenAsync();
        await using var transaction = await owner.BeginTransactionAsync();
        await using (var lockCommand = owner.CreateCommand())
        {
            lockCommand.Transaction = transaction;
            lockCommand.CommandText = $"SELECT 1 FROM {Schema}.clock_state WHERE singleton = true FOR UPDATE";
            await lockCommand.ExecuteNonQueryAsync();
        }

        Task<ClockOutcome> waiting = RuntimeStore.CheckClockAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        await Task.Delay(2500);
        await transaction.CommitAsync();
        ClockOutcome outcome = await waiting;

        Assert.False(outcome.Allowed);
        Assert.Equal("disagreement", outcome.Reason);
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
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
            $"WHERE observed_at < (SELECT fence - interval '168 hours' FROM {Schema}.clock_state)");
        long eligible = await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation " +
            $"WHERE observed_at >= (SELECT fence - interval '168 hours' FROM {Schema}.clock_state)");
        Assert.Equal(1L, expired);
        Assert.Equal(1L, eligible);

        long expiredOneMicrosecondLater = await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation " +
            $"WHERE observed_at < (SELECT (fence + interval '1 microsecond') - interval '168 hours' FROM {Schema}.clock_state)");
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
    public async Task SliceAdmissionRejectsExpiredFutureAndStaleSequences()
    {
        (LaunchGrant grant, ActivationOutcome outcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", outcome.Status);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        (DateTimeOffset validStart, DateTimeOffset validEnd) = await LiveWindowAsync();

        string futurePayload = ObservationJson(1, now.AddMinutes(9).AddSeconds(1));
        BatchOutcome future = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            now.AddMinutes(9),
            now.AddMinutes(10),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(futurePayload),
            futurePayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", future.Status);
        Assert.Equal("outside_retention", future.Reason);

        string expiredPayload = ObservationJson(1, now.AddDays(-8));
        BatchOutcome expired = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            now.AddDays(-8),
            now.AddDays(-8).AddMinutes(1),
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(expiredPayload),
            expiredPayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", expired.Status);
        Assert.Equal("outside_retention", expired.Reason);

        string validPayload = ObservationJson(1, Midpoint(validStart, validEnd));
        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            validStart,
            validEnd,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(validPayload),
            validPayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", accepted.Status);

        string stalePayload = ObservationJson(1, Midpoint(validStart, validEnd));
        BatchOutcome stale = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            0,
            validStart,
            validEnd,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(stalePayload),
            stalePayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", stale.Status);
        Assert.Equal("stale_sequence", stale.Reason);

        string outsidePayload = ObservationJson(1, validStart.AddMinutes(-1));
        BatchOutcome outside = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            validStart,
            validEnd,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(outsidePayload),
            outsidePayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("rejected", outside.Status);
        Assert.Equal("invalid_observation", outside.Reason);
    }

    [Fact]
    public async Task EpochRestartKeepsCommittedHistoryAndRejectsTheRetiredOwner()
    {
        (LaunchGrant first, ActivationOutcome firstOutcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", firstOutcome.Status);

        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync();
        string payload = ObservationJson(2, Midpoint(start, end));
        BatchOutcome firstBatch = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Epoch,
            first.Proof,
            1,
            start,
            end,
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
        (DateTimeOffset secondStart, DateTimeOffset secondEnd) = await LiveWindowAsync();

        BatchOutcome oldOwner = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            first.Epoch,
            first.Proof,
            2,
            secondStart,
            secondEnd,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(ObservationJson(1, Midpoint(secondStart, secondEnd))),
            ObservationJson(1, Midpoint(secondStart, secondEnd)),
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
            end,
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
            DateTimeOffset.UtcNow.AddDays(1),
            """{"frontend":["instance-1"],"backend":["backend-1"]}""");
        Assert.Equal("applied", first.Status);

        InventoryOutcome stale = await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(1),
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

        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync();
        string payload = ObservationJson(1, Midpoint(start, end));
        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            end,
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
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, last_guard_id = '{Clock.GuardId}'; " +
            $"UPDATE {Schema}.clock_guard SET qualified = true, " +
            $"last_validated_at = clock_timestamp() - interval '1 hour', " +
            $"last_monotonic_ms = {Clock.MonotonicMs - 1000}, " +
            $"last_host_utc = clock_timestamp() - interval '1 hour' WHERE guard_id = '{Clock.GuardId}'");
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

        string blockedPayload = ObservationJson(1, Midpoint(start, end));
        BatchOutcome blockedBatch = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            start,
            end,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(blockedPayload),
            blockedPayload,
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

        ClockResumeOutcome resumed = await MaintenanceStore.ResumeClockAsync(Clock);
        Assert.Equal("resumed", resumed.Status);

        ClockOutcome resumedRead = await RuntimeStore.AdmitReadAsync(
            "saved-anchor",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.True(resumedRead.Allowed);

        var restartedRuntime = new OperationalHealthStore(RuntimeDatabaseUrl, Schema, Deployment);
        ClockOutcome restartedRead = await restartedRuntime.AdmitReadAsync(
            "saved-anchor",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.True(restartedRead.Allowed);

        await Task.Delay(100);
        (DateTimeOffset postRecoveryStart, DateTimeOffset postRecoveryEnd) = await LiveWindowAsync(
            after: DateTimeOffset.UtcNow);
        string postRecoveryPayload = ObservationJson(1, Midpoint(postRecoveryStart, postRecoveryEnd));
        BatchOutcome afterRecovery = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            2,
            postRecoveryStart,
            postRecoveryEnd,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(postRecoveryPayload),
            postRecoveryPayload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", afterRecovery.Status);

        string stalePayload = ObservationJson(1, Midpoint(start, end));
        BatchOutcome staleBuffered = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "instance-1",
            grant.Epoch,
            grant.Proof,
            3,
            start,
            end,
            1,
            OperationalHealthNames.DispositionPartial,
            Hash(stalePayload),
            stalePayload,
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
