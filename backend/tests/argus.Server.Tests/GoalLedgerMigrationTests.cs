using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

public sealed class GoalLedgerMigrationTests
{
    [Fact]
    public async Task Prefix13UpgradeBackfillsOpeningEntriesAndRemovesAmountColumns()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_upgrade_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalsEfId);
            await PersistenceTestSupport.SeedRepresentativeRowsAsync(schemaUrl);

            Guid customerId = Guid.NewGuid();
            Guid goalId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'ledger-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, set_aside_amount, paid_amount, target_date, amounts_confirmed_at, is_archived, archived_at, version, created_at, updated_at)
                    VALUES ('{goalId}', '{customerId}', 'planned_expense', 'Holiday', 10000.00, 3000.00, 4000.00, DATE '2026-12-31', TIMESTAMPTZ '2026-11-30 10:15:30+00', FALSE, NULL, 1, NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalLedgerEfId);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal(2L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM savings_goal_entries WHERE goal_id = '{goalId}'")));
                Assert.Equal("contribution", (string)(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT kind FROM savings_goal_entries WHERE goal_id = '{goalId}' AND kind <> 'paid_cost'"))!);
                Assert.Equal("3000.00", Convert.ToString(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT amount FROM savings_goal_entries WHERE goal_id = '{goalId}' AND kind = 'contribution'"))!);
                Assert.Equal("4000.00", Convert.ToString(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT amount FROM savings_goal_entries WHERE goal_id = '{goalId}' AND kind = 'paid_cost'"))!);
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'savings_goals' AND column_name IN ('set_aside_amount', 'paid_amount', 'amounts_confirmed_at')")));
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM transactions WHERE description = 'Preserved row'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task CoordinatorUpgradesAPopulatedPrefix13Schema()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goalcoordinator_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalsEfId);

            Guid customerId = Guid.NewGuid();
            Guid goalId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'coordinator-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, set_aside_amount, paid_amount, target_date, amounts_confirmed_at, is_archived, archived_at, version, created_at, updated_at)
                    VALUES ('{goalId}', '{customerId}', 'reserve', 'Coordinator goal', 10000.00, 2500.00, 0.00, NULL, TIMESTAMPTZ '2026-11-30 10:15:30+00', FALSE, NULL, 1, NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal("Coordinator goal", (string)(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT name FROM savings_goals WHERE id = '{goalId}'"))!);
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM savings_goal_entries WHERE goal_id = '{goalId}' AND kind = 'contribution' AND amount = 2500.00")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'savings_goals' AND column_name IN ('set_aside_amount', 'paid_amount', 'amounts_confirmed_at')")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task Prefix13ReplayKeepsTheHistoricalAmountColumnGrants()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_prefix13_grants_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalsEfId);

            await using NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            string runtime = DatabaseIsolationContract.RuntimeRole;
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT has_column_privilege('{runtime}', 'savings_goals', 'set_aside_amount', 'UPDATE'),
                       has_column_privilege('{runtime}', 'savings_goals', 'paid_amount', 'UPDATE'),
                       has_column_privilege('{runtime}', 'savings_goals', 'amounts_confirmed_at', 'UPDATE'),
                       has_column_privilege('{runtime}', 'savings_goals', 'name', 'UPDATE')
                """;
            await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.GetBoolean(0));
            Assert.True(reader.GetBoolean(1));
            Assert.True(reader.GetBoolean(2));
            Assert.True(reader.GetBoolean(3));
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LedgerCatalogMatchesTheContract()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_catalog_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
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
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LedgerTableHasLeastPrivilegeRuntimeGrantsAndTwoPolicies()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_rls_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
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
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LatestRuntimeStartupSucceedsAndDriftIsRefused()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_startup_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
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
                Assert.Contains("UPDATE grants", drift.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task FrozenPrefix11And12RemainValid()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "goal_ledger_prefixes_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.CustomerRowSecurityEfId);
            await using (var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, "INSERT INTO data_migrations (name) VALUES ('0006_canonical_identity_backfill')");
            }
            await using (var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl)))
            {
                Assert.Equal(11, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
            }

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SalaryCyclesEfId);
            await using (var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl)))
            {
                Assert.Equal(12, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }
}
