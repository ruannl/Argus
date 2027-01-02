using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.Tests;

public sealed class BaselineAdmissionTests
{
    private const string CandidateDatabase = "argus_baseline_admission";

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public Task InterruptedInstallationRequiresExactCatalogAndPreservesReceipts(int boundary, bool drift) =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            // Each targeted EF call commits CREATE TABLE IF NOT EXISTS for history
            // before the transaction containing the actual DDL and history insert.
            BarrierInitializationFaultInjector barrier = new(BarrierInitializationFaultInjector.BarrierPoint.AfterMigrationCommit, boundary * 2);
            using CancellationTokenSource cancel = new();
            Task applying = new InitializationCoordinator(ownerUrl, barrier).InitializeAsync(cancel.Token);
            await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applying);
            const string history = """SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId") FROM public."__EFMigrationsHistory" """;
            Assert.Equal(string.Join(',', MigrationCatalog.EfIds.Take(boundary)), await PersistenceTestSupport.ScalarAsync(admin, history));
            await PersistenceTestSupport.ExecuteAsync(admin, """
                WITH c AS (
                    INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
                    VALUES (gen_random_uuid(), 'receipt@example.test', 'synthetic', now(), now()) RETURNING id
                ), a AS (
                    INSERT INTO financial_accounts (id, customer_id, display_name, created_at, updated_at)
                    SELECT gen_random_uuid(), id, 'Account', now(), now() FROM c RETURNING id, customer_id
                ), s AS (
                    INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, created_at, updated_at)
                    SELECT gen_random_uuid(), customer_id, id, 'generic_csv', 'Previous', 'before', current_date, current_date, now(), now() FROM a RETURNING *
                )
                INSERT INTO import_commit_receipts (id, customer_id, operation_id, financial_account_id, request_digest, state, statement_import_id, result, created_at, updated_at)
                SELECT gen_random_uuid(), customer_id, gen_random_uuid(), financial_account_id, 'old', 'Committed', id, '{"prior":true}', now(), now() FROM s
                """);
            if (drift)
            {
                await PersistenceTestSupport.ExecuteAsync(admin, "GRANT UPDATE ON statement_imports TO argus_runtime");
            }
            string runtime = DatabaseRoleFixture.RuntimeUrl(DatabaseRoleFixture.DatabaseFromSchemaUrl(ownerUrl));
            string before = await FingerprintAsync(admin);
            if (boundary == 1)
            {
                await Assert.ThrowsAsync<BaselineAdmissionException>(() => RuntimeDatabaseValidator.ValidateAsync(runtime));
                await Assert.ThrowsAsync<BaselineAdmissionException>(() => RuntimeDatabaseValidator.InspectBootstrapAsync(ownerUrl, CancellationToken.None));
                Assert.Equal(before, await FingerprintAsync(admin));
            }
            InitializationCoordinator coordinator = new(ownerUrl, NoopInitializationFaultInjector.Instance);
            if (drift)
            {
                await Assert.ThrowsAsync<BaselineAdmissionException>(() => coordinator.InitializeAsync());
                Assert.Equal(before, await FingerprintAsync(admin));

                return;
            }
            await coordinator.InitializeAsync();
            Assert.Equal(string.Join(',', MigrationCatalog.EfIds), await PersistenceTestSupport.ScalarAsync(admin, history));
            Assert.Equal(1L, await PersistenceTestSupport.ScalarAsync(admin, """
                SELECT count(*) FROM import_commit_receipts r JOIN statement_imports s ON r.statement_import_id = s.id
                WHERE s.statement_fingerprint = 'before' AND s.reconciliation_counts IS NULL AND r.result = '{"prior":true}'::jsonb AND r.request_digest = 'old'
                """));
            await RuntimeDatabaseValidator.ValidateAsync(runtime);
            string latest = await FingerprintAsync(admin);
            await coordinator.InitializeAsync();
            Assert.Equal(latest, await FingerprintAsync(admin));
        });

    [Fact]
    public Task PristineDatabaseAndExactOwnerHistorySkeletonCanEnterTheInstaller() =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            Assert.False(await ClassifyAsync(ownerUrl, allowInstall: true));
            BaselineAdmissionException missing = await Assert.ThrowsAsync<BaselineAdmissionException>(() => ClassifyAsync(ownerUrl, allowInstall: false));
            Assert.Equal(BaselineTargetAdmission.MissingBaseline, missing.Message);

            await CreateHistoryAsync(admin);
            Assert.False(await ClassifyAsync(ownerUrl, allowInstall: true));
            await new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync();
            Assert.Equal(string.Join(',', MigrationCatalog.EfIds), await PersistenceTestSupport.ScalarAsync(
                admin, """SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId") FROM public."__EFMigrationsHistory" """));
        });

    [Fact]
    public Task DamagedEmptyHistoryIsRefusedBeforeAnyInstallationWrites() =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            await CreateHistoryAsync(admin);
            await PersistenceTestSupport.ExecuteAsync(admin, """REVOKE DELETE ON public."__EFMigrationsHistory" FROM argus_owner""");
            string before = await FingerprintAsync(admin);

            BaselineAdmissionException migrate = await Assert.ThrowsAsync<BaselineAdmissionException>(() =>
                new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync());
            Assert.Equal(BaselineTargetAdmission.InvalidHistory, migrate.Message);
            Assert.True(before == await FingerprintAsync(admin), "migration wrote to the damaged empty history or installed objects");
            BaselineAdmissionException bootstrap = await Assert.ThrowsAsync<BaselineAdmissionException>(() =>
                RuntimeDatabaseValidator.InspectBootstrapAsync(ownerUrl, CancellationToken.None));
            Assert.Equal(BaselineTargetAdmission.InvalidHistory, bootstrap.Message);
            Assert.True(before == await FingerprintAsync(admin), "bootstrap inspection changed the catalog");
        });

    [Fact]
    public Task CompleteBaselineAdmissionIgnoresTemporaryObjectsInAnotherSession() =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            await new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync();
            await PersistenceTestSupport.ExecuteAsync(admin, "CREATE TEMP TABLE schema_migrations (id integer, notes text); INSERT INTO schema_migrations VALUES (42, 'unrelated session data')");

            await RuntimeDatabaseValidator.ValidateAsync(DatabaseRoleFixture.RuntimeUrl(DatabaseRoleFixture.DatabaseFromSchemaUrl(ownerUrl)));
            await new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync();

            Assert.Equal(42, Assert.IsType<int>(await PersistenceTestSupport.ScalarAsync(admin, "SELECT id FROM pg_temp.schema_migrations")));
        });

    [Theory]
    [InlineData("CREATE SCHEMA hidden; CREATE TABLE hidden.items (id integer);", BaselineTargetAdmission.IneligibleTarget)]
    [InlineData("CREATE SEQUENCE public.\"PK___EFMigrationsHistory\";", BaselineTargetAdmission.IneligibleTarget)]
    [InlineData("CREATE TABLE public.data_migrations (name text PRIMARY KEY);", BaselineTargetAdmission.InvalidHistory)]
    [InlineData("CREATE VIEW public.\"__EFMigrationsHistory\" AS SELECT 'forged'::text;", BaselineTargetAdmission.InvalidHistory)]
    [InlineData("CREATE TABLE public.\"__EFMigrationsHistory\" (\"MigrationId\" character varying(150) PRIMARY KEY, \"ProductVersion\" character varying(32) NOT NULL);",
        BaselineTargetAdmission.InvalidHistory)]
    public Task IneligibleCatalogsHaveNoAdmissionPath(string fixture, string diagnostic) =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            await PersistenceTestSupport.ExecuteAsync(admin, fixture);
            BaselineAdmissionException install = await Assert.ThrowsAsync<BaselineAdmissionException>(() => ClassifyAsync(ownerUrl, allowInstall: true));
            Assert.Equal(diagnostic, install.Message);
            BaselineAdmissionException readOnly = await Assert.ThrowsAsync<BaselineAdmissionException>(() => ClassifyAsync(ownerUrl, allowInstall: false));
            Assert.Equal(diagnostic, readOnly.Message);
        });

    [Theory]
    [InlineData("legacy-only")]
    [InlineData("mixed")]
    [InlineData("old-latest")]
    [InlineData("intermediate")]
    [InlineData("inconsistent")]
    [InlineData("foreign")]
    [InlineData("forged-current")]
    public Task EveryEntryPointRefusesUnsupportedOrUntrackedTargetsWithoutChanges(string state) =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            switch (state)
            {
                case "old-latest":
                    string directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "baseline-reference");
                    await PersistenceTestSupport.ExecuteAsync(admin, await File.ReadAllTextAsync(Path.Combine(directory, "catalog.sql")));
                    await PersistenceTestSupport.ExecuteAsync(admin, "SET search_path TO public, pg_catalog, pg_temp");
                    foreach (string line in File.ReadLines(Path.Combine(directory, "catalog-details.txt")).Where(line => line.StartsWith("ef|", StringComparison.Ordinal)))
                    {
                        using System.Text.Json.JsonDocument row = System.Text.Json.JsonDocument.Parse(line[3..]);
                        await InsertHistoryAsync(admin, row.RootElement[0].GetString()!, row.RootElement[1].GetString()!);
                    }
                    await PersistenceTestSupport.ExecuteAsync(admin, """
                        INSERT INTO public.data_migrations (name) VALUES ('0006_canonical_identity_backfill');
                        INSERT INTO public.customers (id, canonical_email, password_hash, created_at, updated_at)
                        VALUES (gen_random_uuid(), 'old-latest@example.test', 'synthetic', now(), now());
                        INSERT INTO public.financial_accounts (id, customer_id, display_name, created_at, updated_at)
                        SELECT gen_random_uuid(), id, 'Retain this account', now(), now()
                        FROM public.customers WHERE canonical_email = 'old-latest@example.test';
                        """);
                    break;
                case "legacy-only":
                case "mixed":
                    await PersistenceTestSupport.ApplyLegacyAsync(admin, migrationCount: 1);
                    await PersistenceTestSupport.ExecuteAsync(admin, """
                        INSERT INTO public.customers (id, canonical_email, password_hash, created_at, updated_at)
                        VALUES (gen_random_uuid(), 'old@example.test', 'synthetic', now(), now());
                        """);
                    if (state == "mixed")
                    {
                        await CreateHistoryAsync(admin, runtimeRead: true);
                        await InsertHistoryAsync(admin, MigrationCatalog.InitialBaselineId);
                    }
                    break;
                case "intermediate":
                    await CreateHistoryAsync(admin, runtimeRead: true);
                    await InsertHistoryAsync(admin, "20261114000011_0011_customer_row_security");
                    break;
                case "inconsistent":
                    await CreateHistoryAsync(admin);
                    await PersistenceTestSupport.ExecuteAsync(admin, "CREATE TABLE public.customers (id uuid PRIMARY KEY); INSERT INTO public.customers VALUES (gen_random_uuid())");
                    break;
                case "foreign":
                    await PersistenceTestSupport.ExecuteAsync(admin, "CREATE SCHEMA foreign_app; CREATE TABLE foreign_app.records (name text); INSERT INTO foreign_app.records VALUES ('preserve')");
                    break;
                case "forged-current":
                    await CreateHistoryAsync(admin, runtimeRead: true);
                    await InsertHistoryAsync(admin, MigrationCatalog.InitialBaselineId);
                    break;
            }

            string before = await FingerprintAsync(admin);
            string diagnostic = state switch
            {
                "foreign" => BaselineTargetAdmission.IneligibleTarget,
                "inconsistent" or "forged-current" => BaselineTargetAdmission.SchemaDrift,
                _ => BaselineTargetAdmission.InvalidHistory,
            };
            using var settings = new EnvironmentScope();
            settings.Set("ARGUS_DATABASE_URL", ownerUrl);
            foreach (string mode in new[] { "migrate", "seed" })
            {
                Assert.Equal(1, await MaintenanceProgram.RunAsync([mode]));
                Assert.Equal(before, await FingerprintAsync(admin));
            }
            string runtimeUrl = DatabaseRoleFixture.RuntimeUrl(DatabaseRoleFixture.DatabaseFromSchemaUrl(ownerUrl));
            BaselineAdmissionException refusal = await Assert.ThrowsAsync<BaselineAdmissionException>(() => RuntimeDatabaseValidator.ValidateAsync(runtimeUrl));
            Assert.Equal(diagnostic, refusal.Message);
            Assert.Equal(before, await FingerprintAsync(admin));
        });

    [Theory]
    [InlineData("install", null, null, null, null)]
    [InlineData("apply-inventory", "1", "2026-12-30T00:00:00Z", "2026-12-30T00:05:00Z", """{"backend":["backend-1"]}""")]
    [InlineData("reserve-launch", "backend", "backend-1", null, null)]
    [InlineData("reap", "1", null, null, null)]
    [InlineData("resume-clock", null, null, null, null)]
    public Task TelemetryMaintenanceCannotWriteBeforeTheBusinessBaseline(string command, string? a, string? b, string? c, string? d) =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            await PersistenceTestSupport.ExecuteAsync(admin, """
                CREATE SCHEMA argus_operational_health;
                CREATE TABLE argus_operational_health.canary (id integer);
                INSERT INTO argus_operational_health.canary VALUES (1);
                """);
            using var settings = new EnvironmentScope();
            settings.Set("ARGUS_DATABASE_URL", ownerUrl);
            settings.Set("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT", "baseline-test");
            string before = await FingerprintAsync(admin);
            string[] args = new[] { "operational-health", command, a, b, c, d }.OfType<string>().ToArray();
            Assert.True(OperationalHealth.OperationalHealthMaintenance.ValidArguments(args));
            Assert.Equal(BaselineTargetAdmission.IneligibleTarget, await RefusalAsync(args));
            Assert.Equal("maintenance requires exactly one command mode", await RefusalAsync([.. args, "migrate"]));
            Assert.Equal(before, await FingerprintAsync(admin));

            static async Task<string> RefusalAsync(string[] commandArgs)
            {
                TextWriter previous = Console.Error;
                using StringWriter error = new();
                try
                {
                    Console.SetError(error);
                    Assert.Equal(1, await MaintenanceProgram.RunAsync(commandArgs));
                    return error.ToString().Trim();
                }
                finally
                {
                    Console.SetError(previous);
                }
            }
        });

    [Theory]
    [InlineData("ALTER TABLE public.financial_accounts NO FORCE ROW LEVEL SECURITY", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("ALTER TABLE public.transactions DISABLE TRIGGER ALL", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("ALTER TABLE public.transactions OWNER TO postgres", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("GRANT UPDATE (amount) ON public.transactions TO argus_runtime", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("REVOKE UPDATE (description_provenance) ON public.transactions FROM argus_runtime", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("GRANT SELECT (password_hash) ON public.customers TO PUBLIC", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("GRANT SELECT ON public.financial_accounts TO argus_runtime WITH GRANT OPTION", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("REVOKE DELETE ON public.financial_accounts FROM argus_owner", BaselineTargetAdmission.SchemaDrift)]
    [InlineData("UPDATE public.\"__EFMigrationsHistory\" SET \"ProductVersion\" = 'bad-version'", BaselineTargetAdmission.InvalidHistory)]
    [InlineData("GRANT pg_read_all_data TO argus_runtime", BaselineTargetAdmission.WrongRole)]
    public Task DriftPreventsBothCoordinatorAndRuntimeAdmission(string mutation, string expected) =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            await new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync();
            await PersistenceTestSupport.ExecuteAsync(admin, mutation);
            try
            {
                string before = await FingerprintAsync(admin);
                BaselineAdmissionException migrator = await Assert.ThrowsAsync<BaselineAdmissionException>(() =>
                    new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync());
                BaselineAdmissionException runtime = await Assert.ThrowsAsync<BaselineAdmissionException>(() =>
                    RuntimeDatabaseValidator.ValidateAsync(DatabaseRoleFixture.RuntimeUrl(DatabaseRoleFixture.DatabaseFromSchemaUrl(ownerUrl))));
                Assert.Equal(expected, migrator.Message);
                Assert.Equal(expected, runtime.Message);
                Assert.Equal(before, await FingerprintAsync(admin));
            }
            finally
            {
                if (expected == BaselineTargetAdmission.WrongRole)
                {
                    await PersistenceTestSupport.ExecuteAsync(admin, "REVOKE pg_read_all_data FROM argus_runtime");
                }
            }
        });

    [Fact]
    public Task RuntimeLoginCannotInstallEvenOnAPristineTarget() =>
        InCandidateAsync(async (admin, ownerUrl) =>
        {
            string before = await FingerprintAsync(admin);
            string runtimeUrl = DatabaseRoleFixture.RuntimeUrl(DatabaseRoleFixture.DatabaseFromSchemaUrl(ownerUrl));
            BaselineAdmissionException refusal = await Assert.ThrowsAsync<BaselineAdmissionException>(() =>
                new InitializationCoordinator(runtimeUrl, NoopInitializationFaultInjector.Instance).InitializeAsync());
            Assert.Equal(BaselineTargetAdmission.WrongRole, refusal.Message);
            Assert.Equal(before, await FingerprintAsync(admin));
        });

    private static async Task CreateHistoryAsync(NpgsqlConnection admin, bool runtimeRead = false)
    {
        await PersistenceTestSupport.ExecuteAsync(admin, $"""
            SET ROLE {DatabaseIsolationContract.OwnerRole};
            CREATE TABLE public."__EFMigrationsHistory" (
                "MigrationId" character varying(150) NOT NULL,
                "ProductVersion" character varying(32) NOT NULL,
                CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId"));
            RESET ROLE;
            """);
        if (runtimeRead)
        {
            await PersistenceTestSupport.ExecuteAsync(admin,
                $"""GRANT SELECT ON public."__EFMigrationsHistory" TO {DatabaseIsolationContract.RuntimeRole}""");
        }
    }

    private static async Task InsertHistoryAsync(NpgsqlConnection admin, string id, string version = "10.0.0")
    {
        await using NpgsqlCommand command = admin.CreateCommand();
        command.CommandText = """INSERT INTO public."__EFMigrationsHistory" VALUES (@id, @version)""";
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("version", version);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> FingerprintAsync(NpgsqlConnection admin)
    {
        await using NpgsqlCommand command = admin.CreateCommand();
        command.CommandText = """
            SELECT string_agg(item, E'\n' ORDER BY item)
            FROM (
                SELECT to_jsonb(n)::text AS item FROM pg_catalog.pg_namespace n
                WHERE nspname IN ('public','foreign_app','argus_operational_health')
                UNION ALL
                SELECT to_jsonb(c)::text FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE nspname IN ('public','foreign_app','argus_operational_health')
                UNION ALL
                SELECT to_jsonb(a)::text FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE nspname IN ('public','foreign_app','argus_operational_health')
                UNION ALL
                SELECT to_jsonb(m)::text FROM pg_catalog.pg_auth_members m
                WHERE pg_catalog.pg_get_userbyid(m.roleid) IN ('argus_owner', 'argus_migrator', 'argus_runtime')
                   OR pg_catalog.pg_get_userbyid(m.member) IN ('argus_owner', 'argus_migrator', 'argus_runtime')
            ) items
            """;
        string catalog = (string)(await command.ExecuteScalarAsync())!;
        foreach (string table in new[] { """public."__EFMigrationsHistory" """, "public.schema_migrations", "public.data_migrations",
                     "public.customers", "public.financial_accounts", "foreign_app.records", "argus_operational_health.canary" })
        {
            command.CommandText = $"SELECT pg_catalog.to_regclass('{table.Trim()}') IS NOT NULL";
            if (Equals(true, await command.ExecuteScalarAsync()))
            {
                command.CommandText = $"SELECT coalesce(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t))::text, '[]') FROM {table} t";
                catalog += "\n" + (string)(await command.ExecuteScalarAsync())!;
            }
        }

        return catalog;
    }

    private sealed class EnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> _prior = new(StringComparer.Ordinal);

        public void Set(string key, string value)
        {
            _prior.TryAdd(key, Environment.GetEnvironmentVariable(key));
            Environment.SetEnvironmentVariable(key, value);
        }

        public void Dispose()
        {
            foreach ((string key, string? value) in _prior)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    private static async Task<bool> ClassifyAsync(string ownerUrl, bool allowInstall)
    {
        await using ArgusDbContext context = new(PersistenceOptions.Build(ownerUrl, initializer: true));
        await context.Database.OpenConnectionAsync();

        return await BaselineTargetAdmission.ClassifyAsync(context, "public", MigrationCatalog.EfIds, DatabaseIdentity.Maintenance, allowInstall, CancellationToken.None);
    }

    private static async Task InCandidateAsync(Func<NpgsqlConnection, string, Task> test)
    {
        string baseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await using NpgsqlConnection maintenance = await DisposableTestCluster.OpenVerifiedAdminAsync(baseUrl);
        await DatabaseRoleFixture.EnsureAsync(baseUrl);
        await PersistenceTestSupport.ExecuteAsync(maintenance, $"CREATE DATABASE {CandidateDatabase}");
        try
        {
            string candidateUrl = new UriBuilder(baseUrl) { Path = CandidateDatabase }.Uri.ToString();
            NpgsqlConnectionStringBuilder options = DisposableTestCluster.ValidateTarget(
                baseUrl, Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_ID"), Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME"));
            options.Database = CandidateDatabase;
            await using NpgsqlConnection candidate = new(options.ConnectionString);
            await candidate.OpenAsync();
            const string identity = "SELECT system_identifier || ':' || current_setting('cluster_name') FROM pg_catalog.pg_control_system()";
            Assert.Equal(await PersistenceTestSupport.ScalarAsync(maintenance, identity), await PersistenceTestSupport.ScalarAsync(candidate, identity));
            Assert.Equal(CandidateDatabase, await PersistenceTestSupport.ScalarAsync(candidate, "SELECT pg_catalog.current_database()"));
            await PersistenceTestSupport.ExecuteAsync(candidate, $"""
                GRANT USAGE, CREATE ON SCHEMA public TO {DatabaseIsolationContract.OwnerRole};
                GRANT USAGE ON SCHEMA public TO {DatabaseIsolationContract.RuntimeRole};
                REVOKE CREATE ON SCHEMA public FROM PUBLIC;
                """);
            await test(candidate, DatabaseRoleFixture.MigrationSchemaUrl(candidateUrl, "public"));
        }
        finally
        {
            await PersistenceTestSupport.ExecuteAsync(maintenance, $"DROP DATABASE {CandidateDatabase} WITH (FORCE)");
        }
    }
}
