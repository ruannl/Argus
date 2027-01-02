using argus.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace argus.Server.Tests;

public sealed class PersistenceMigrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedBaselineDdlRollsBackAndReleasesThePhysicalLease(bool terminate)
    {
        string schema = "interrupted_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var barrier = new BarrierInitializationFaultInjector(BarrierInitializationFaultInjector.BarrierPoint.BeforeBaselineCommit);
            using CancellationTokenSource cancellation = new();
            Task initializer = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, barrier, cancellation.Token);
            await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using NpgsqlConnection observer = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            try
            {
                Assert.Equal(false, await PersistenceTestSupport.ScalarAsync(observer, _lockProbeSql));
                Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(observer, "SELECT to_regclass('customers') IS NULL"));
                if (terminate)
                {
                    Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(observer, $"SELECT pg_terminate_backend({barrier.BackendPid}, 5000)"));
                    barrier.Release.TrySetResult();
                    await Assert.ThrowsAnyAsync<Exception>(() => initializer);
                }
                else
                {
                    cancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => initializer);
                }
            }
            finally
            {
                barrier.Release.TrySetResult();
            }

            Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(observer, "SELECT to_regclass('customers') IS NULL"));
            if (Equals(false, await PersistenceTestSupport.ScalarAsync(observer, """SELECT to_regclass('"__EFMigrationsHistory"') IS NULL""")))
            {
                Assert.Equal(0L, await PersistenceTestSupport.ScalarAsync(observer, """SELECT count(*) FROM "__EFMigrationsHistory" """));
            }
            Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(observer, _lockProbeSql));
            Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(observer, _unlockProbeSql));
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            Assert.Equal(string.Join(',', MigrationCatalog.EfIds), await PersistenceTestSupport.ScalarAsync(observer, """SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId") FROM "__EFMigrationsHistory" """));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    private static readonly string _lockProbeSql = $"SELECT pg_try_advisory_lock({InitializationCoordinator.LockKey1}, {InitializationCoordinator.LockKey2})";
    private static readonly string _unlockProbeSql = $"SELECT pg_advisory_unlock({InitializationCoordinator.LockKey1}, {InitializationCoordinator.LockKey2})";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ConcurrentInitializersSerializeOnTheSessionAdvisoryLock(bool firstSync, bool secondSync)
    {
        var schema = "concurrent_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var barrier = new BarrierInitializationFaultInjector(BarrierInitializationFaultInjector.BarrierPoint.AfterMigrationCommit);
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            Task Start(bool synchronous, IInitializationFaultInjector faultInjector)
            {
                InitializationCoordinator coordinator = new(ownerUrl, faultInjector);
                return synchronous ? Task.Run(coordinator.Initialize) : coordinator.InitializeAsync();
            }
            Task first = Start(firstSync, barrier);
            Task second = Task.CompletedTask;
            var contender = new CountingInitializationFaultInjector();
            try
            {
                await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
                second = Start(secondSync, contender);
                await contender.FirstFailedAttempt.Task.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.False(second.IsCompleted, "the second initializer must wait on the session advisory lock");
            }
            finally
            {
                barrier.Release.TrySetResult();
                await Task.WhenAll(first, second);
            }
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            Assert.Equal((long)MigrationCatalog.EfIds.Count, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\"")));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task CompleteBaselineValidationUsesTheSameLock()
    {
        var schema = "nopending_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await AssertContenderWaitsAtAsync(schemaUrl, BarrierInitializationFaultInjector.BarrierPoint.AfterLockAcquireAttempt);

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            Assert.Equal((long)MigrationCatalog.EfIds.Count, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\"")));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task SameSessionHoldsLockAcrossMigrationCommit()
    {
        var schema = "samepid_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var barrier = new BarrierInitializationFaultInjector(BarrierInitializationFaultInjector.BarrierPoint.AfterMigrationCommit);
            Task coordinator = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, barrier);
            await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            int backendPid = barrier.BackendPid ?? throw new InvalidOperationException("initializer backend id was not captured");

            await using (var observer = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                int observedPid = Convert.ToInt32(await PersistenceTestSupport.ScalarAsync(observer,
                    $"SELECT l.pid FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()"));
                Assert.Equal(backendPid, observedPid);
            }

            barrier.Release.TrySetResult();
            await coordinator;
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task CancellationWhileWaitingReleasesTheAttemptCleanly()
    {
        var schema = "cancel_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var barrier = new BarrierInitializationFaultInjector(BarrierInitializationFaultInjector.BarrierPoint.AfterMigrationCommit);
            Task first = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, barrier);
            await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            Task second = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, cancellationToken: cancellation.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

            barrier.Release.TrySetResult();
            await first;

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            Assert.Equal((long)MigrationCatalog.EfIds.Count, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\"")));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()")));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task SiblingDatabaseAdvisoryLockIsNotSelectedByTheTestDatabaseScope()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string sibling = "sibling_" + Guid.NewGuid().ToString("N");
        var baseBuilder = new NpgsqlConnectionStringBuilder(PersistenceOptions.BuildConnectionString(databaseUrl));
        var maintenanceBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString) { Database = "postgres" };
        var siblingBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString) { Database = sibling };
        await using var maintenance = new NpgsqlConnection(maintenanceBuilder.ConnectionString);
        await maintenance.OpenAsync();
        try
        {
            await PersistenceTestSupport.ExecuteAsync(maintenance, $"CREATE DATABASE {sibling}");
            await using (var siblingConnection = new NpgsqlConnection(siblingBuilder.ConnectionString))
            {
                await siblingConnection.OpenAsync();
                await PersistenceTestSupport.ScalarAsync(siblingConnection, $"SELECT pg_try_advisory_lock({InitializationCoordinator.LockKey1}, {InitializationCoordinator.LockKey2})");

                await using var testConnection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(databaseUrl));
                await testConnection.OpenAsync();
                int selectedInTestDatabase = Convert.ToInt32(await PersistenceTestSupport.ScalarAsync(testConnection,
                    $"SELECT COUNT(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()"));
                Assert.Equal(0, selectedInTestDatabase);

                int selectedInSibling = Convert.ToInt32(await PersistenceTestSupport.ScalarAsync(siblingConnection,
                    $"SELECT COUNT(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()"));
                Assert.Equal(1, selectedInSibling);
            }
        }
        finally
        {
            await PersistenceTestSupport.ExecuteAsync(maintenance, $"DROP DATABASE IF EXISTS {sibling} WITH (FORCE)");
        }
    }

    [Fact]
    public async Task AmbiguousLockAcquisitionAbortsBeforeSchemaEffects()
    {
        var schema = "ambiguous_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var fault = new FaultingInitializationFaultInjector(FaultingInitializationFaultInjector.FaultPoint.AfterLockAcquireAttempt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, fault));

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_type = 'BASE TABLE'")));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()")));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task FailedUnlockReportsFailureAndLeavesARecoverableInitializedState()
    {
        var schema = "unlock_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            var fault = new FaultingInitializationFaultInjector(FaultingInitializationFaultInjector.FaultPoint.BeforeUnlock);
            InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, fault));
            Assert.Contains("cleanup failed", exception.Message, StringComparison.OrdinalIgnoreCase);

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            Assert.Equal((long)MigrationCatalog.EfIds.Count, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\"")));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM pg_locks l JOIN pg_database d ON d.oid = l.database WHERE l.locktype = 'advisory' AND l.classid = {InitializationCoordinator.LockKey1}::oid AND l.objid = {InitializationCoordinator.LockKey2}::oid AND l.objsubid = 2 AND d.datname = current_database()")));

            Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(connection, _lockProbeSql));
            Assert.Equal(true, await PersistenceTestSupport.ScalarAsync(connection, _unlockProbeSql));
            object? rowVersion = await PersistenceTestSupport.ScalarAsync(connection, """SELECT xmin::text FROM "__EFMigrationsHistory" """);
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            Assert.Equal(rowVersion, await PersistenceTestSupport.ScalarAsync(connection, """SELECT xmin::text FROM "__EFMigrationsHistory" """));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    private static async Task AssertContenderWaitsAtAsync(string schemaUrl,
                                                           BarrierInitializationFaultInjector.BarrierPoint point)
    {
        var barrier = new BarrierInitializationFaultInjector(point);
        Task first = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, barrier);
        await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var counting = new CountingInitializationFaultInjector();
        Task second = PersistenceTestSupport.RunCoordinatorAsync(schemaUrl, counting);
        await counting.FirstFailedAttempt.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(second.IsCompleted, "contender must still be waiting after a failed advisory-lock attempt");

        barrier.Release.TrySetResult();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task SemanticDriftRejectsChangedDefinitionsWithoutDataEffects()
    {
        await AssertDriftRejectedAsync("DROP INDEX transactions_customer_unconfirmed_idx; CREATE INDEX transactions_customer_unconfirmed_idx ON transactions(customer_id) WHERE category_confirmed = TRUE;");
        await AssertDriftRejectedAsync("ALTER TABLE transactions ALTER COLUMN category_confirmed SET DEFAULT FALSE;");
        await AssertDriftRejectedAsync("ALTER TABLE financial_accounts ALTER COLUMN currency SET DEFAULT 'zar';");
        await AssertDriftRejectedAsync("CREATE OR REPLACE FUNCTION argus_merchant_key(description text) RETURNS text LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$ SELECT 'changed' $$;");
        await AssertDriftRejectedAsync("""
            CREATE OR REPLACE FUNCTION argus_merchant_key(description text) RETURNS text
            LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                SELECT string_agg(token, ' ' ORDER BY ordinality)
                FROM (
                    SELECT token, ordinality
                    FROM unnest(regexp_split_to_array(lower(coalesce(description, '')), '[^A-Z0-9]+'))
                         WITH ORDINALITY AS parts(token, ordinality)
                    WHERE token <> ''
                      AND token !~ '^[0-9]+$'
                      AND token !~ '^(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)$'
                      AND length(token) > 1
                    ORDER BY ordinality
                    LIMIT 2
                ) AS significant
            $$;
            """);
        await AssertDriftRejectedAsync("""
            CREATE OR REPLACE FUNCTION argus_merchant_key(description text) RETURNS text
            LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                SELECT string_agg(token, ' ' ORDER BY ordinality)
                FROM (
                    SELECT token, ordinality
                    FROM unnest(regexp_split_to_array(lower(coalesce(description, '')), '[^a-z0-9]+::textCREATE OR REPLACE '))
                         WITH ORDINALITY AS parts(token, ordinality)
                    WHERE token <> ''
                      AND token !~ '^[0-9]+$'
                      AND token !~ '^(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)$'
                      AND length(token) > 1
                    ORDER BY ordinality
                    LIMIT 2
                ) AS significant
            $$;
            """);
        await AssertDriftRejectedAsync(MerchantKeyFunctionSql("[^a-z0-9]+::text"));
        await AssertDriftRejectedAsync("ALTER TABLE sessions DROP CONSTRAINT sessions_customer_id_fkey; ALTER TABLE sessions ADD CONSTRAINT sessions_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES customers(id) ON DELETE CASCADE;");
        await AssertDriftRejectedAsync("ALTER TABLE categories DROP CONSTRAINT categories_kind_check; ALTER TABLE categories ADD CONSTRAINT categories_kind_check CHECK (is_system = TRUE OR is_system = FALSE);");
        await AssertDriftRejectedAsync("ALTER TABLE categories DROP CONSTRAINT categories_kind_check; ALTER TABLE categories ADD CONSTRAINT categories_kind_check CHECK ((is_system = TRUE AND kind = 'uncategorised' AND is_archived = FALSE) OR (is_system = FALSE AND kind IN ('Income', 'Expense', 'Transfer', 'Excluded')));");
        await AssertDriftRejectedAsync("ALTER TABLE categories DROP CONSTRAINT categories_kind_check; ALTER TABLE categories ADD CONSTRAINT categories_kind_check CHECK (is_system = TRUE AND (kind = 'Uncategorised' OR is_archived = FALSE) OR (is_system = FALSE AND kind IN ('Income', 'Expense', 'Transfer', 'Excluded')));");
        await AssertDriftRejectedAsync("ALTER TABLE transactions DROP CONSTRAINT transactions_source_id_pair_check; ALTER TABLE transactions ADD CONSTRAINT transactions_source_id_pair_check CHECK ((source_id_namespace IS NULL) = (source_id_value IS NULL)) NOT VALID;");
        await AssertDriftRejectedAsync("ALTER TABLE categories DROP CONSTRAINT categories_customer_id_normalized_name_key; CREATE INDEX categories_customer_id_normalized_name_key ON categories(customer_id, normalized_name);");
    }

    [Fact]
    public async Task QuotedSqlTextInsideLiteralsIsNotNormalizedAway()
    {
        var schema = "quotedliteral_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, """
                    ALTER TABLE categories DROP CONSTRAINT categories_kind_check;
                    ALTER TABLE categories ADD CONSTRAINT categories_kind_check CHECK (
                        (is_system = TRUE AND kind = 'uncategorised' AND is_archived = FALSE) OR
                        (is_system = FALSE AND kind IN ('Income', 'Expense::text', 'Transfer', 'Excluded')));
                    """);
            }

            IReadOnlyList<string> before = await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl);
            await Assert.ThrowsAsync<BaselineAdmissionException>(() => PersistenceTestSupport.RunCoordinatorAsync(schemaUrl));
            Assert.Equal(before, await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task ChangedMerchantKeyCastChainRejectsWithoutDataEffects()
    {
        await AssertDriftRejectedAsync(MerchantKeyFunctionSql("[^a-z0-9]+", descriptionExpression: "description::jsonb::text"));
    }

    [Fact]
    public async Task MerchantKeyPlaceholderCollisionRejectsWithoutDataEffects()
    {
        await AssertDriftRejectedAsync($"SET check_function_bodies = off; {MerchantKeyFunctionSql("[^a-z0-9]+", predicate: "token <> __argus_quoted_1__")}");
    }

    [Fact]
    public async Task MerchantKeyLiteralContainingPlaceholderTextRejectsWithoutDataEffects()
    {
        await AssertDriftRejectedAsync(MerchantKeyFunctionSql("[^a-z0-9]+__argus_quoted_1__"));
    }

    private static string MerchantKeyFunctionSql(string regexLiteral,
                                                 string predicate = "token <> ''",
                                                 string descriptionExpression = "description")
    {
        return $"""
            CREATE OR REPLACE FUNCTION argus_merchant_key(description text) RETURNS text
            LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                SELECT string_agg(token, ' ' ORDER BY ordinality)
                FROM (
                    SELECT token, ordinality
                    FROM unnest(regexp_split_to_array(lower(coalesce({descriptionExpression}, '')), '{regexLiteral}'))
                         WITH ORDINALITY AS parts(token, ordinality)
                    WHERE {predicate}
                      AND token !~ '^[0-9]+$'
                      AND token !~ '^(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)$'
                      AND length(token) > 1
                    ORDER BY ordinality
                    LIMIT 2
                ) AS significant
            $$;
            """;
    }

    private static async Task AssertDriftRejectedAsync(string driftSql)
    {
        var schema = "semantic_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await PersistenceTestSupport.SeedRepresentativeRowsAsync(schemaUrl);
            await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, driftSql);
            }
            IReadOnlyList<string> before = await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl);

            await Assert.ThrowsAsync<BaselineAdmissionException>(() => PersistenceTestSupport.RunCoordinatorAsync(schemaUrl));
            Assert.Equal(before, await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task ForeignSchemaForeignKeyTargetRejectsWithoutDataEffects()
    {
        var schema = "foreignfk_" + Guid.NewGuid().ToString("N");
        var foreignSchema = "other_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await PersistenceTestSupport.SeedRepresentativeRowsAsync(schemaUrl);
            await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    CREATE SCHEMA {foreignSchema};
                    CREATE TABLE {foreignSchema}.customers (id uuid PRIMARY KEY);
                    ALTER TABLE sessions DROP CONSTRAINT sessions_customer_id_fkey;
                    ALTER TABLE sessions ADD CONSTRAINT sessions_customer_id_fkey FOREIGN KEY (customer_id) REFERENCES {foreignSchema}.customers(id);
                    """);
            }

            IReadOnlyList<string> before = await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl);
            await Assert.ThrowsAsync<BaselineAdmissionException>(() => PersistenceTestSupport.RunCoordinatorAsync(schemaUrl));
            Assert.Equal(before, await PersistenceTestSupport.ReadDataDigestsAsync(schemaUrl));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public void DesignTimeDatabaseApplyIsRejectedBeforeOpeningAConnection()
    {
        var factory = new DesignTimeDbContextFactory();
        using var context = factory.CreateDbContext([]);

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => context.Database.Migrate());
        Assert.Contains("design-time database access", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

}
