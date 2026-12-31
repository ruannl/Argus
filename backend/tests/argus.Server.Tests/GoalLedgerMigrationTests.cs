using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

public sealed class GoalLedgerMigrationTests
{
    [Fact]
    public async Task LedgerCatalogMatchesTheContract()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_catalog_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = current_schema() AND c.relname = 'savings_goal_entries' AND c.relrowsecurity AND c.relforcerowsecurity")));
            foreach (string check in new[]
            {
                "savings_goal_entries_kind_check",
                "savings_goal_entries_amount_check",
                "savings_goal_entries_source_check",
                "savings_goal_entries_refund_check",
                "savings_goal_entries_reversal_check",
            })
            {
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT COUNT(*) FROM pg_constraint c
                    JOIN pg_class t ON t.oid = c.conrelid
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    WHERE n.nspname = current_schema() AND c.conname = '{check}' AND c.contype = 'c'
                    """)));
            }
            Assert.Equal(2L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_indexes WHERE schemaname = current_schema()
                  AND indexname IN ('savings_goal_entries_goal_timeline_idx', 'savings_goal_entries_reversal_uidx')
                """)));
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LedgerTableHasLeastPrivilegeRuntimeGrantsAndTwoPolicies()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_rls_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            string runtime = DatabaseIsolationContract.RuntimeRole;

            Assert.Equal(2L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_policies WHERE schemaname = current_schema() AND tablename = 'savings_goal_entries'
                """)));
            await using (NpgsqlCommand command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    SELECT has_table_privilege('{runtime}', 'savings_goal_entries', 'SELECT'),
                           has_table_privilege('{runtime}', 'savings_goal_entries', 'INSERT'),
                           has_table_privilege('{runtime}', 'savings_goal_entries', 'UPDATE'),
                           has_table_privilege('{runtime}', 'savings_goal_entries', 'DELETE'),
                           has_column_privilege('{runtime}', 'savings_goals', 'name', 'UPDATE'),
                           (SELECT COUNT(*) FROM information_schema.columns
                            WHERE table_schema = current_schema() AND table_name = 'savings_goals'
                              AND column_name IN ('set_aside_amount', 'paid_amount', 'amounts_confirmed_at'))
                    """;
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.False(reader.GetBoolean(2));
                Assert.False(reader.GetBoolean(3));
                Assert.True(reader.GetBoolean(4));
                Assert.Equal(0L, reader.GetInt64(5));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LatestRuntimeStartupSucceedsAndDriftIsRefused()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_startup_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await RuntimeDatabaseValidator.ValidateAsync(DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema));

            await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"GRANT UPDATE ON savings_goal_entries TO {DatabaseIsolationContract.RuntimeRole};");
            }

            await using (var context = new ArgusDbContext(PersistenceOptions.Build(DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema))))
            {
                InvalidOperationException drift = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: false, CancellationToken.None));
                Assert.Contains("table or column grants differ", drift.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, schema);
        }
    }

}
