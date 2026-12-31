using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using Npgsql;

namespace argus.Server.Tests;

public sealed class OperationalHealthStorageTests : OperationalHealthTestBase
{
    [Fact]
    public async Task InboundForeignKeyBlocksInstallAndExpiryWithoutChangingEitherSchema()
    {
        await QualifyClockAsync();
        string outside = Schema + "_external";
        await ExecuteAdminSqlAsync($"CREATE SCHEMA {outside} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}");
        try
        {
            await ExecuteOwnerSqlAsync($"""
                INSERT INTO {Schema}.inventory (generation, effective_from, effective_to, expected)
                VALUES (1, now() - interval '9 days', now() - interval '8 days', jsonb_build_object()),
                       (2, now() - interval '1 day', now() + interval '1 day', jsonb_build_object());
                CREATE TABLE {outside}.dependent (id bigint PRIMARY KEY REFERENCES {Schema}.inventory(generation) ON DELETE CASCADE);
                INSERT INTO {outside}.dependent VALUES (1);
                """);
            string catalog = $"""
                SELECT hashtextextended(string_agg(oid::text || ':' || xmin::text, ',' ORDER BY oid), 0)
                  FROM pg_class WHERE relnamespace IN ('{Schema}'::regnamespace, '{outside}'::regnamespace)
                """;
            long before = await ScalarOwnerAsync(catalog);
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment));
            Assert.Equal(before, await ScalarOwnerAsync(catalog));
            foreach (OperationalHealthStore store in new[] { RuntimeStore, MaintenanceStore })
            {
                ReapOutcome result = await store.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 10);
                Assert.Equal("unavailable", result.Status);
                Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {outside}.dependent WHERE id = 1"));
                Assert.Equal(2, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.inventory"));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(DatabaseUrl, outside);
        }
    }

    [Fact]
    public async Task InstallerRefusesDisabledReferentialTriggers()
    {
        await ExecuteAdminSqlAsync($"ALTER TABLE {Schema}.coverage_slice DISABLE TRIGGER ALL");
        await Assert.ThrowsAsync<InvalidOperationException>(() => OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment));
        Assert.Equal(2, await ScalarOwnerAsync($"SELECT count(*) FROM pg_trigger WHERE tgrelid = '{Schema}.coverage_slice'::regclass AND tgisinternal AND tgenabled = 'D'"));
    }

    [Fact]
    public async Task SurvivingBackendRequalifiesAfterSeparateMaintainerCorrectsClock()
    {
        DateTimeOffset t = DateTimeOffset.FromUnixTimeSeconds(Clock.UtcNow.ToUnixTimeSeconds());
        Clock.FixedUtc = t;
        await SetDatabaseUtcAsync(t);
        Assert.Equal(t, (await QualifyClockAsync()).Fence);
        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.coverage_slice (service, instance_ref, epoch, sequence, slice_start, slice_end, event_count, disposition, payload_hash)
            VALUES ('frontend', 'instance-1', gen_random_uuid(), 1, '{Format(t.AddDays(-8))}', '{Format(t)}', 2, 'complete', 'test');
            INSERT INTO {Schema}.observation (slice_id, service, instance_ref, boundary, operation, outcome, observed_at)
            SELECT slice_id, service, instance_ref, 'frontend_operation', 'test.operation', 'success', slice_start FROM {Schema}.coverage_slice
            UNION ALL
            SELECT slice_id, service, instance_ref, 'frontend_operation', 'test.operation', 'success', slice_end - interval '1 second' FROM {Schema}.coverage_slice;
            """);
        Clock.FixedUtc = t.AddMinutes(10);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("forward", (await RuntimeStore.CheckClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Reason);
        TestOperationalHealthClock maintainer = new() { FixedUtc = Clock.UtcNow };
        OperationalHealthStore maintenance = new(MaintenanceDatabaseUrl, Schema, Deployment) { Clock = maintainer };
        Assert.Equal("confirm", (await maintenance.ResumeClockAsync(maintainer.GuardId, maintainer.UtcNow, maintainer.MonotonicMs)).Status);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident AND fence = '{Format(t)}'"));
        maintainer.OffsetMs += 1100;
        Clock.FixedUtc = maintainer.FixedUtc = maintainer.UtcNow.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("resumed", (await maintenance.ResumeClockAsync(maintainer.GuardId, maintainer.UtcNow, maintainer.MonotonicMs)).Status);
        ClockOutcome first = await RuntimeStore.AdmitReadAsync("saved", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("qualifying", first.Reason);
        Assert.False(first.Allowed);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE NOT incident AND fence = '{Format(Clock.UtcNow)}' AND coverage_floor = fence"));
        Clock.OffsetMs += 1100;
        Clock.FixedUtc = Clock.UtcNow.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        SummaryReadOutcome read = await RuntimeStore.ReadSummaryAsync("frontend", null, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, t.AddDays(-8), Clock.UtcNow);
        Assert.Equal(t.AddSeconds(-1), Assert.IsType<OperationSummary>(read.Summary).FirstObserved);
        Assert.Equal(1, (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 1)).Observations);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE observed_at = '{Format(t.AddSeconds(-1))}'"));
    }

    [Fact]
    public async Task ReservationRollbackPreservesPartialCoverageThroughRecoveryAndVerifierExpiry()
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["instance-1"]}""");
        (LaunchGrant active, _) = await ReserveAndActivateAsync("frontend", "instance-1");
        LaunchGrant pending = await MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime);
        DateTimeOffset issued = pending.ExpiresAt - OperationalHealthNames.LaunchGrantLifetime;
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(after: issued);
        end = end.AddTicks(-(end.Ticks % 10)); // Match PostgreSQL's microsecond precision.
        BatchOutcome batch = await RuntimeStore.AppendBatchAsync("frontend", "instance-1", active.Epoch, active.Proof, 1, start, end, 0, "complete", Hash("[]"), "[]", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", batch.Status);

        async Task CheckPartialAsync()
        {
            CoverageReadOutcome read = await RuntimeStore.ReadCoverageAsync("frontend", "instance-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
            Assert.NotNull(read.Coverage);
            Assert.Contains(read.Coverage.Intervals, i => i.Kind == "partial" && i.Start == start && i.End == end);
            Assert.DoesNotContain(read.Coverage.Intervals, i => i.Kind == "zero_traffic");
        }

        await CheckPartialAsync();
        long fence = await FenceMicrosecondsAsync();
        await SetDatabaseUtcAsync(issued.AddMinutes(-5));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAsync<OperationalHealthUnavailableException>(() => MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime));
            Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
            Assert.Equal(fence, await FenceMicrosecondsAsync());
            Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation WHERE generation = {pending.Generation} AND proof_hash = '{OperationalHealthStore.HashProof(pending.Proof)}'"));
            Assert.Equal(pending.Generation, await ScalarOwnerAsync($"SELECT last_issued_generation FROM {Schema}.source_state"));
            Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.handoff WHERE starts_at = '{Format(issued)}' AND ends_at = '{Format(pending.ExpiresAt)}'"));
        }

        Clock.FixedUtc = pending.ExpiresAt;
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("confirm", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Clock.OffsetMs += 1100;
        Clock.FixedUtc = Clock.UtcNow.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("resumed", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        await CheckPartialAsync();
        Assert.Equal("ok", (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 10)).Status);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation"));
        await CheckPartialAsync();
    }

    [Fact]
    public async Task GuardedSummaryExpiresAtOneMicrosecondAndRestartCannotResurrectIt()
    {
        DateTimeOffset t = DateTimeOffset.FromUnixTimeSeconds(Clock.UtcNow.ToUnixTimeSeconds());
        Clock.FixedUtc = t;
        await SetDatabaseUtcAsync(t);
        Assert.Equal(t, (await QualifyClockAsync()).Fence);
        DateTimeOffset boundary = t.AddDays(-7);
        Guid slice = Guid.NewGuid();
        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.coverage_slice
                (slice_id, service, instance_ref, epoch, sequence, slice_start, slice_end, event_count, disposition, payload_hash)
            VALUES ('{slice}', 'frontend', 'instance-1', gen_random_uuid(), 1, '{Format(boundary.AddSeconds(-1))}', '{Format(t.AddSeconds(1))}', 3, 'complete', 'test');
            INSERT INTO {Schema}.observation (slice_id, service, instance_ref, boundary, operation, outcome, duration_ms, observed_at)
            SELECT '{slice}', 'frontend', 'instance-1', 'frontend_operation', 'test.operation', 'success', duration, observed
              FROM (VALUES (1, '{Format(boundary.AddTicks(-10))}'::timestamptz),
                           (2, '{Format(boundary)}'::timestamptz), (3, '{Format(t)}'::timestamptz)) AS rows(duration, observed);
            """);

        Task<SummaryReadOutcome> ReadAsync(OperationalHealthStore store, TestOperationalHealthClock clock) =>
            store.ReadSummaryAsync("frontend", null, clock.GuardId, clock.UtcNow, clock.MonotonicMs, boundary.AddDays(-1), t.AddSeconds(1));

        OperationSummary initial = Assert.IsType<OperationSummary>((await ReadAsync(RuntimeStore, Clock)).Summary);
        Assert.Equal(1, initial.Completed);
        Assert.Equal(2, initial.P95DurationMs);
        Assert.Equal(boundary, initial.FirstObserved);
        DateTimeOffset advanced = t.AddTicks(10);
        await SetDatabaseUtcAsync(advanced);
        OperationSummary later = Assert.IsType<OperationSummary>((await ReadAsync(RuntimeStore, Clock)).Summary);
        Assert.Equal(1, later.Completed);
        Assert.Equal(3, later.P95DurationMs);
        Assert.Equal(t, later.FirstObserved);
        Assert.Equal(3, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        await SetDatabaseUtcAsync(t);
        TestOperationalHealthClock fresh = new() { FixedUtc = t };
        OperationalHealthStore restarted = new(RuntimeDatabaseUrl, Schema, Deployment) { Clock = fresh };
        Assert.Null((await ReadAsync(restarted, fresh)).Summary);
        Assert.False((await restarted.AdmitReadAsync("saved", fresh.GuardId, fresh.UtcNow, fresh.MonotonicMs)).Allowed);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident AND fence = '{Format(advanced)}'"));
        Assert.Equal("rejected", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        await SetDatabaseUtcAsync(advanced);
        Assert.Equal("confirm", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Clock.OffsetMs += 1100;
        Clock.FixedUtc = advanced.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("resumed", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Assert.Equal(t, (await ReadAsync(RuntimeStore, Clock)).Summary!.FirstObserved);
        Assert.Equal(1, (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 1)).Observations);
        Assert.Equal(1, (await MaintenanceStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 1)).Observations);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE observed_at = '{Format(t)}'"));
    }

    [Fact]
    public async Task ExpiredColdStartHasNoClockOrOwnershipSideEffects()
    {
        OperationalHealthStore launcher = new(MaintenanceDatabaseUrl, Schema, Deployment);
        LaunchGrant grant = await launcher.ReserveLaunchAsync("frontend", "instance-1", TimeSpan.FromSeconds(1));
        long fence = await FenceMicrosecondsAsync();
        Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_guard WHERE qualified"));
        Clock.FixedUtc = grant.ExpiresAt;
        await SetDatabaseUtcAsync(grant.ExpiresAt);
        Assert.Equal("expired", (await StartAsync(grant)).Reason);
        Assert.Equal(fence, await FenceMicrosecondsAsync());
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_sample"));
        Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_guard"));
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_guard WHERE guard_id = '{Clock.GuardId}'"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM {Schema}.source_status WHERE active_generation IS NOT NULL"));
    }

    [Fact]
    public async Task GuardDiscardsIncoherentHostBracketAndRequiresTwoStableRecoverySamples()
    {
        await QualifyClockAsync();
        long fence = await FenceMicrosecondsAsync();
        IncoherentClock broken = new();
        OperationalHealthStore reader = new(RuntimeDatabaseUrl, Schema, Deployment) { Clock = broken };
        ClockOutcome refused = await reader.CheckClockAsync(broken.GuardId, DateTimeOffset.UtcNow, 0);
        Assert.Equal("invalid_bracket", refused.Reason);
        Assert.Equal(fence, await FenceMicrosecondsAsync());
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.clock_state SET incident = true");
        OperationalHealthStore maintenance = new(MaintenanceDatabaseUrl, Schema, Deployment) { Clock = broken };
        Assert.NotEqual("resumed", (await maintenance.ResumeClockAsync(broken.GuardId, DateTimeOffset.UtcNow, 0)).Status);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_resume"));
        Assert.Equal("confirm", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Clock.OffsetMs += 1100;
        await SetDatabaseUtcAsync(Clock.UtcNow.AddDays(8));
        Assert.Equal("rejected", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Assert.Equal(fence, await FenceMicrosecondsAsync());
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_resume"));
    }

    private sealed class IncoherentClock : IOperationalHealthClock
    {
        private int _reads;
        public string GuardId { get; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow.AddSeconds(_reads++ * 10);
        public long MonotonicMs => 0;
    }

    [Fact]
    public async Task DatabaseJumpLatchesBeforeExpiryAndSurvivesReaderRestart()
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["instance-1"]}""");
        (LaunchGrant active, _) = await ReserveAndActivateAsync("frontend", "instance-1");
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync();
        string payload = ObservationJson(1, Midpoint(start, end));
        Task<BatchOutcome> AppendAsync(long sequence) =>
            RuntimeStore.AppendBatchAsync("frontend", "instance-1", active.Epoch, active.Proof, sequence, start, end, 1, "complete", Hash(payload), payload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", (await AppendAsync(1)).Status);
        LaunchGrant pending = await MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime);
        long before = await FenceMicrosecondsAsync();
        await SetDatabaseUtcAsync(Clock.UtcNow.AddDays(8));
        Assert.Equal("disagreement", (await StartAsync(pending)).Reason);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.clock_state WHERE incident"));
        // The database's diagnostic wall time would also have jumped. It is
        // not a safe lower bound on a later, independently verified recovery.
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.clock_state SET incident_at = {Schema}.test_utc()");
        Assert.Equal(before, await FenceMicrosecondsAsync());
        Assert.Equal("unavailable", (await StartAsync(active)).Status);
        Assert.Equal("unavailable", (await StartAsync(pending)).Status);
        Assert.Equal("unavailable", (await AppendAsync(2)).Status);
        Assert.Equal("unavailable", (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 10)).Status);
        Assert.Equal("unavailable", (await MaintenanceStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 10)).Status);
        Assert.Equal(2, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.inventory"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status"));
        await SetDatabaseUtcAsync(Clock.UtcNow);
        OperationalHealthStore restarted = new(RuntimeDatabaseUrl, Schema, Deployment);
        foreach (string? cursor in new[] { null, "saved" })
        {
            Assert.False((await restarted.AdmitReadAsync(cursor, Guid.NewGuid().ToString("N"), Clock.UtcNow, 0)).Allowed);
        }
        Assert.Equal(before, await FenceMicrosecondsAsync());
        Assert.Equal("confirm", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Clock.OffsetMs += 1100;
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("resumed", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Status);
        Assert.Equal("stale_slice", (await AppendAsync(2)).Reason);
        Assert.Equal("ok", (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 10)).Status);
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE observed_at >= '{Format(start)}' AND observed_at < '{Format(end)}'"));
    }

    [Fact]
    public async Task RecoveryWithoutAnIncidentDoesNotLeaveASample()
    {
        Assert.Equal("not_initialized", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Reason);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_sample"));
        await QualifyClockAsync();
        Assert.Equal("no_incident", (await MaintenanceStore.ResumeClockAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Reason);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_sample"));
    }

    [Fact]
    public async Task LostAcknowledgementMustUseGuardedTime()
    {
        (LaunchGrant active, _) = await ReserveAndActivateAsync("frontend", "instance-1");
        long fence = await FenceMicrosecondsAsync();
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.launch_reservation SET expires_at = clock_timestamp() + interval '1 second'");
        await using NpgsqlConnection owner = new(PersistenceOptions.BuildConnectionString(MaintenanceDatabaseUrl));
        await owner.OpenAsync();
        await using NpgsqlTransaction transaction = await owner.BeginTransactionAsync();
        await using NpgsqlCommand command = owner.CreateCommand();
        command.CommandText = $"SELECT FROM {Schema}.clock_state FOR UPDATE";
        await command.ExecuteNonQueryAsync();
        Task<ActivationOutcome> waiting = StartAsync(active);
        await Task.Delay(1100);
        await transaction.CommitAsync();
        Assert.Equal("expired", (await waiting).Reason);
        Assert.Equal(fence, await FenceMicrosecondsAsync());
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.clock_state SET incident = true");
        Assert.Equal("unavailable", (await StartAsync(active)).Status);
    }

    [Fact]
    public async Task SupersededAndRetiredVerifiersDoNotAccumulate()
    {
        (LaunchGrant active, _) = await ReserveAndActivateAsync("frontend", "instance-1");
        for (int i = 0; i < 5; i++)
        {
            await MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime);
        }
        LaunchGrant last = await MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime);
        Assert.Equal(2, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation"));
        Assert.Equal("active", (await StartAsync(active)).Status);
        Assert.Equal("active", (await StartAsync(last)).Status);
        Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation"));
        Assert.Equal("rejected", (await StartAsync(active)).Status);
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.launch_reservation SET expires_at = clock_timestamp() - interval '1 second'");
        Assert.Equal("ok", (await RuntimeStore.ReapAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, 1)).Status);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation"));
        Assert.Equal("rejected", (await StartAsync(last)).Status);
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync();
        BatchOutcome batch = await RuntimeStore.AppendBatchAsync("frontend", "instance-1", last.Epoch, last.Proof, 1, start, end, 0, "complete", Hash("[]"), "[]", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", batch.Status);
    }

    private Task<ActivationOutcome> StartAsync(LaunchGrant grant) =>
        RuntimeStore.ActivateAsync("frontend", "instance-1", grant.Generation, grant.Epoch, grant.Proof, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);

    private Task<long> FenceMicrosecondsAsync() =>
        ScalarAsync($"SELECT (extract(epoch FROM fence) * 1000000)::bigint FROM {Schema}.clock_state");

    // Only the disposable schema owner can substitute the database clock. No
    // runtime input, session setting or production code path selects test time.
    private Task SetDatabaseUtcAsync(DateTimeOffset utc) => ExecuteOwnerSqlAsync($"""
        CREATE OR REPLACE FUNCTION {Schema}.test_utc() RETURNS timestamptz LANGUAGE sql AS
            $$ SELECT '{Format(utc)}'::timestamptz $$;
        REVOKE ALL ON FUNCTION {Schema}.test_utc() FROM PUBLIC;
        DO $test$
        DECLARE definition text;
        BEGIN
            SELECT pg_get_functiondef(oid) INTO STRICT definition FROM pg_proc
             WHERE pronamespace = '{Schema}'::regnamespace AND proname = 'oh_sample_clock';
            EXECUTE replace(definition, 'v_db := clock_timestamp();', 'v_db := {Schema}.test_utc();');
        END;
        $test$;
        """);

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
        string clusterUrl = TestEnvironment.RequireTestDatabaseUrl();
        string database = "oh_provision_" + Guid.NewGuid().ToString("N");
        string databaseUrl = new UriBuilder(clusterUrl) { Path = database }.Uri.ToString();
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

        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(clusterUrl, database, usePublicSchema: true);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(databaseUrl);
            await using NpgsqlConnection admin = await PersistenceTestSupport.OpenSchemaConnectionAsync(databaseUrl);
            async Task<long> ReadAsync(string sql) => Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(admin, sql));

            ProcessStartInfo start = new("node", "scripts/provision-operational-health-schema.mjs")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["ARGUS_ADMIN_DATABASE_URL"] = databaseUrl;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_DATABASE"] = database;
            start.Environment["ARGUS_DOCKER_CONTAINER"] = container;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_SCHEMA"] = OperationalHealthNames.Schema;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME"] = container;
            if (!string.IsNullOrEmpty(clusterId))
            {
                start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID"] = clusterId;
            }

            async Task<bool> ProvisionAsync()
            {
                using Process process = Process.Start(start) ?? throw new InvalidOperationException("could not start provisioner");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);

                return process.ExitCode == 0;
            }

            const string grants = """
                SELECT hashtextextended(concat(d.datacl::text, n.nspacl::text), 0)
                  FROM pg_database d, pg_namespace n WHERE d.datname = current_database() AND n.nspname = 'public'
                """;
            long before = await ReadAsync(grants);
            string schema = OperationalHealthNames.Schema;
            start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID"] = "0";
            Assert.False(await ProvisionAsync());
            Assert.Equal(0, await ReadAsync($"SELECT count(*) FROM pg_namespace WHERE nspname = '{schema}'"));
            start.Environment["ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID"] = clusterId;
            await PersistenceTestSupport.ExecuteAsync(admin, $"CREATE SCHEMA {schema}");
            Assert.False(await ProvisionAsync());
            Assert.Equal(1, await ReadAsync($"SELECT count(*) FROM pg_namespace WHERE nspname = '{schema}' AND nspowner = current_user::regrole"));
            await PersistenceTestSupport.ExecuteAsync(admin, $"DROP SCHEMA {schema}");
            Assert.True(await ProvisionAsync());
            Assert.True(await ProvisionAsync());
            Assert.Equal(0, await ReadAsync($"SELECT count(*) FROM pg_class WHERE relnamespace = '{schema}'::regnamespace"));
            Assert.Equal(0, await ReadAsync($"SELECT count(*) FROM pg_proc WHERE pronamespace = '{schema}'::regnamespace"));
            Assert.Equal(before, await ReadAsync(grants));
            Assert.Equal(0, await ReadAsync("""
                SELECT count(*) FROM pg_roles WHERE rolname IN ('argus_owner','argus_migrator','argus_runtime')
                  AND has_database_privilege(oid, current_database(), 'CREATE')
                """));

            string maintenanceUrl = DatabaseRoleFixture.AppendRole(
                DatabaseRoleFixture.MigratorUrl(databaseUrl),
                DatabaseIsolationContract.OwnerRole);
            await OperationalHealthStore.InstallAsync(
                maintenanceUrl,
                OperationalHealthNames.Schema,
                Deployment);
            OperationalHealthStore live = new(maintenanceUrl, schema, Deployment);
            Assert.Equal(Deployment, await live.ReadDeploymentAsync());
            Assert.Equal(before, await ReadAsync(grants));

            await MaintenanceProgram.ValidateMaintenanceRoleAsync(maintenanceUrl);
            MaintenanceSettings settings = new() { DatabaseUrl = maintenanceUrl, OperationalHealthDeployment = Deployment };
            await PersistenceTestSupport.ExecuteAsync(admin, $"""
                INSERT INTO {schema}.clock_state (fence, incident, incident_at)
                VALUES (clock_timestamp() - interval '1 second', true, clock_timestamp() + interval '8 days');
                """);
            Assert.Equal(0, await OperationalHealthMaintenance.RunAsync(["operational-health", "resume-clock"], settings));
            Assert.Equal(1, await ReadAsync($"SELECT count(*) FROM {schema}.clock_state WHERE NOT incident AND coverage_floor = fence"));
            Assert.Equal(0, await OperationalHealthMaintenance.RunAsync(["operational-health", "reap", "1"], settings));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(clusterUrl, database);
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

    [Theory]
    [InlineData("GRANT INSERT, DELETE ON {0}.observation TO argus_runtime")]
    [InlineData("GRANT SELECT (proof_hash) ON {0}.launch_reservation TO argus_runtime")]
    [InlineData("GRANT UPDATE (active_generation) ON {0}.source_state TO argus_runtime")]
    [InlineData("GRANT SELECT (active_proof_hash) ON {0}.source_state TO PUBLIC")]
    [InlineData("GRANT UPDATE ON {0}.source_status TO argus_runtime")]
    [InlineData("REVOKE SELECT ON {0}.observation FROM argus_runtime")]
    [InlineData("REVOKE USAGE ON SCHEMA {0} FROM argus_runtime")]
    [InlineData("REVOKE EXECUTE ON FUNCTION {0}.oh_reap FROM argus_runtime")]
    [InlineData("CREATE COLLATION {0}.unexpected FROM \"C\"")]
    [InlineData("ALTER FUNCTION {0}.oh_reap SECURITY INVOKER")]
    [InlineData("ALTER TABLE {0}.observation ALTER COLUMN operation SET DEFAULT 'other'")]
    [InlineData("ALTER TABLE {0}.observation ADD COLUMN unexpected text")]
    [InlineData("ALTER TABLE {0}.observation ALTER COLUMN operation DROP NOT NULL")]
    [InlineData("ALTER TABLE {0}.observation ALTER COLUMN status TYPE bigint")]
    [InlineData("ALTER TABLE {0}.observation DROP CONSTRAINT observation_slice_id_fkey")]
    [InlineData("DROP INDEX {0}.observation_observed_at_idx")]
    [InlineData("CREATE OR REPLACE VIEW {0}.source_status AS SELECT service, instance_ref, active_generation, active_epoch, active_since, last_observed_at, updated_at FROM {0}.source_state WHERE false")]
    [InlineData("DROP VIEW {0}.producer_status; CREATE TABLE {0}.producer_status (id integer)")]
    [InlineData("INSERT INTO {0}.schema_version (version) VALUES (0)")]
    [InlineData("DELETE FROM {0}.deployment")]
    public async Task InstallerRefusesDriftWithoutRepairingOrAdoptingIt(string change)
    {
        await ExecuteOwnerSqlAsync(string.Format(CultureInfo.InvariantCulture, change, Schema));
        long before = await ScalarOwnerAsync($"SELECT xmin::text::bigint FROM pg_class WHERE oid = '{Schema}.source_status'::regclass");
        await Assert.ThrowsAsync<InvalidOperationException>(() => OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment));
        Assert.Equal(before, await ScalarOwnerAsync($"SELECT xmin::text::bigint FROM pg_class WHERE oid = '{Schema}.source_status'::regclass"));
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

        await Assert.ThrowsAsync<PostgresException>(() => RuntimeStore.ReserveLaunchAsync("frontend", "instance-1", TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync($"UPDATE {Schema}.clock_state SET fence = '-infinity'"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"UPDATE {Schema}.source_state SET active_generation = 999"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"INSERT INTO {Schema}.inventory (generation, effective_from, expected) VALUES (1, clock_timestamp(), '{{}}'::jsonb)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.launch_reservation"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.clock_guard"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT * FROM {Schema}.clock_sample"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT {Schema}.oh_take_sample(clock_timestamp(), 0)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync(
            $"SELECT {Schema}.oh_resume_clock('{Deployment}', 'test', clock_timestamp(), 0)"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync($"DELETE FROM {Schema}.observation"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteRuntimeSqlAsync($"UPDATE {Schema}.handoff SET ends_at = starts_at"));
        Assert.Equal(1, await ScalarAsync($"""
            SELECT count(*) WHERE {Schema}.oh_reap('{Deployment}', 'test', clock_timestamp(), 0, 10)->>'status' = 'unavailable'
            """));
        Assert.Equal(0, await ScalarOwnerAsync($"""
            SELECT count(*) FROM pg_proc p, aclexplode(coalesce(proacl, acldefault('f', proowner)))
             WHERE p.pronamespace = '{Schema}'::regnamespace AND grantee = 0
            """));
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
    public async Task OnlyTheMigratorAssumingOwnerCanEnterTelemetryMaintenance()
    {
        await MaintenanceProgram.ValidateMaintenanceRoleAsync(MaintenanceDatabaseUrl);
        foreach (string url in new[] { RuntimeDatabaseUrl, DatabaseUrl, DatabaseRoleFixture.OwnerUrl(DatabaseUrl), DatabaseRoleFixture.MigratorUrl(DatabaseUrl) })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => MaintenanceProgram.ValidateMaintenanceRoleAsync(url));
            await Assert.ThrowsAsync<InvalidOperationException>(() => OperationalHealthStore.InstallAsync(url, Schema, Deployment));
        }

        // Test the actual NOLOGIN role, not a superuser assuming that role.
        Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM pg_roles WHERE rolname = '{DatabaseIsolationContract.OwnerRole}' AND NOT rolcanlogin"));
        string direct = DatabaseRoleFixture.ReplaceUserInfo(DatabaseUrl, DatabaseIsolationContract.OwnerRole, Guid.NewGuid().ToString("N"));
        PostgresException failure = await Assert.ThrowsAsync<PostgresException>(() => MaintenanceProgram.ValidateMaintenanceRoleAsync(direct));
        Assert.StartsWith("28", failure.SqlState, StringComparison.Ordinal);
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

        // Waiting precedes sampling. A healthy fresh pair must not be judged
        // against the stale wall time from before the blocked lock acquisition.
        Assert.True(outcome.Allowed);
        Assert.Equal("ok", outcome.Reason);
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
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["instance-1"]}""");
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

        (DateTimeOffset lostStart, DateTimeOffset lostEnd) = await LiveWindowAsync(after: end);
        string lostPayload = ObservationJson(1, Midpoint(lostStart, lostEnd));
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<BatchOutcome> HeldFlushAsync()
        {
            await release.Task;

            return await RuntimeStore.AppendBatchAsync("frontend", "instance-1", first.Epoch, first.Proof, 2, lostStart, lostEnd, 1, "complete", Hash(lostPayload), lostPayload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        }

        Task<BatchOutcome> held = HeldFlushAsync();
        (LaunchGrant second, ActivationOutcome secondOutcome) =
            await ReserveAndActivateAsync(OperationalHealthNames.ServiceFrontend, "instance-1");
        Assert.Equal("active", secondOutcome.Status);
        (DateTimeOffset secondStart, DateTimeOffset secondEnd) = await LiveWindowAsync();
        BatchOutcome resumed = await RuntimeStore.AppendBatchAsync("frontend", "instance-1", second.Epoch, second.Proof, 1, secondStart, secondEnd, 0, "complete", Hash("[]"), "[]", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", resumed.Status);
        release.SetResult();
        Assert.Equal("rejected", (await held).Status);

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
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status WHERE epoch = '{first.Epoch}'"));
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status"));
        CoverageReadOutcome history = await RuntimeStore.ReadCoverageAsync("frontend", "instance-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, secondEnd);
        Assert.NotNull(history.Coverage);
        Assert.Contains(history.Coverage.Intervals, i => i.Kind == "epoch_change_gap" && i.Roster == "expected" && i.Start <= lostStart && i.End >= lostEnd);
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
        LaunchGrant blocked = await MaintenanceStore.ReserveLaunchAsync(OperationalHealthNames.ServiceFrontend, "instance-1", OperationalHealthNames.LaunchGrantLifetime);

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

        await Assert.ThrowsAsync<OperationalHealthUnavailableException>(() => MaintenanceStore.ReserveLaunchAsync("frontend", "instance-1", OperationalHealthNames.LaunchGrantLifetime));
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

    [Fact]
    public async Task ProducerUtcLeadRefusesAheadSliceAndRecoversOriginalTimestamps()
    {
        DateTimeOffset host = DateTimeOffset.FromUnixTimeSeconds(Clock.UtcNow.ToUnixTimeSeconds()).AddSeconds(5);
        DateTimeOffset databaseBehind = host.AddMilliseconds(-1200);
        Clock.FixedUtc = host;
        await SetDatabaseUtcAsync(databaseBehind);
        Assert.Equal(databaseBehind, (await QualifyClockAsync()).Fence);
        (LaunchGrant grant, ActivationOutcome active) = await ReserveAndActivateAsync("frontend", "instance-1");
        Assert.Equal("active", active.Status);
        DateTimeOffset start = databaseBehind;
        DateTimeOffset end = host;
        DateTimeOffset observed = databaseBehind.AddMilliseconds(400);
        string payload = ObservationJson(1, observed);
        BatchOutcome refused = await RuntimeStore.AppendBatchAsync(
            "frontend", "instance-1", grant.Epoch, grant.Proof, 1, start, end, 1, "complete",
            Hash(payload), payload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("rejected", refused.Status);
        Assert.Equal("outside_retention", refused.Reason);
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        await SetDatabaseUtcAsync(host);
        BatchOutcome recovered = await RuntimeStore.AppendBatchAsync(
            "frontend", "instance-1", grant.Epoch, grant.Proof, 1, start, end, 1, "complete",
            Hash(payload), payload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", recovered.Status);
        Assert.Equal(1, await ScalarOwnerAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE observed_at = '{Format(observed)}'"));
        Assert.Equal(1, await ScalarOwnerAsync(
            $"SELECT count(*) FROM {Schema}.coverage_slice WHERE slice_start = '{Format(start)}' AND slice_end = '{Format(end)}'"));
    }

    [Fact]
    public async Task SustainedShortLivedGuardsRecoverWithinBudgetAndRequalifySurvivingProcess()
    {
        DateTimeOffset t = DateTimeOffset.FromUnixTimeSeconds(Clock.UtcNow.ToUnixTimeSeconds());
        Clock.FixedUtc = t;
        await SetDatabaseUtcAsync(t);
        Assert.Equal(t, (await QualifyClockAsync()).Fence);
        string prefix = "short-lived-" + Guid.NewGuid().ToString("N")[..8];
        const int count = 1000;
        await ExecuteOwnerSqlAsync($"""
            DO $guards$
            DECLARE i integer;
            BEGIN
                FOR i IN 1..{count} LOOP
                    PERFORM {Schema}.oh_sample_clock('{Deployment}', NULL, NULL, '{Format(t)}'::timestamptz, 0);
                    PERFORM {Schema}.oh_clock_check('{Deployment}', '{prefix}-' || i, '{Format(t)}'::timestamptz, 0);
                END LOOP;
            END
            $guards$;
            """);
        Assert.Equal(count + 1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.clock_guard"));

        Clock.FixedUtc = t.AddMinutes(10);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Assert.Equal("forward", (await RuntimeStore.CheckClockAsync(
            Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs)).Reason);
        TestOperationalHealthClock maintainer = new() { FixedUtc = Clock.UtcNow };
        OperationalHealthStore maintenance = new(MaintenanceDatabaseUrl, Schema, Deployment) { Clock = maintainer };
        Assert.Equal("confirm", (await maintenance.ResumeClockAsync(
            maintainer.GuardId, maintainer.UtcNow, maintainer.MonotonicMs)).Status);
        maintainer.OffsetMs += 1100;
        Clock.FixedUtc = maintainer.FixedUtc = maintainer.UtcNow.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        Stopwatch recovery = Stopwatch.StartNew();
        Assert.Equal("resumed", (await maintenance.ResumeClockAsync(
            maintainer.GuardId, maintainer.UtcNow, maintainer.MonotonicMs)).Status);
        recovery.Stop();
        Assert.True(recovery.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, await ScalarOwnerAsync(
            $"SELECT count(*) FROM {Schema}.clock_guard WHERE guard_id LIKE '{prefix}-%'"));

        ClockOutcome first = await RuntimeStore.AdmitReadAsync("saved", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("qualifying", first.Reason);
        Assert.False(first.Allowed);
        Stopwatch requalification = Stopwatch.StartNew();
        Clock.OffsetMs += 1100;
        Clock.FixedUtc = Clock.UtcNow.AddMilliseconds(1100);
        await SetDatabaseUtcAsync(Clock.UtcNow);
        ClockOutcome second = await RuntimeStore.AdmitReadAsync("saved", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        requalification.Stop();
        Assert.True(second.Allowed);
        Assert.True(requalification.Elapsed < TimeSpan.FromSeconds(5));
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Format(DateTimeOffset value) =>
        value.ToString("O", CultureInfo.InvariantCulture);
}
