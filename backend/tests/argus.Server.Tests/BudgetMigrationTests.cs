using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

public sealed class BudgetMigrationTests
{
    [Fact]
    public async Task FreshSchemaHasPrefix15PlanTablesAndLeastPrivilegeGrants()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "budget_fresh_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            string runtime = DatabaseIsolationContract.RuntimeRole;

            Assert.Equal(2L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.relname IN ('budget_plan_state', 'category_budget_plans')
                  AND c.relrowsecurity AND c.relforcerowsecurity
                """)));
            Assert.Equal(4L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_policies
                WHERE schemaname = current_schema()
                  AND tablename IN ('budget_plan_state', 'category_budget_plans')
                """)));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.conname = 'categories_customer_id_id_kind_key'
                  AND c.contype = 'u'
                """)));

            string foreignKey = (string)(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT pg_get_constraintdef(c.oid)
                FROM pg_constraint c
                JOIN pg_class t ON t.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.conname = 'category_budget_plans_category_fkey'
                """))!;
            Assert.Contains("FOREIGN KEY (customer_id, category_id, category_kind)", foreignKey, StringComparison.Ordinal);
            Assert.Contains("categories(customer_id, id, kind)", foreignKey, StringComparison.Ordinal);

            await using (NpgsqlCommand command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT c.confupdtype::text,
                           c.confdeltype::text,
                           c.condeferrable,
                           c.condeferred
                    FROM pg_constraint c
                    JOIN pg_class t ON t.oid = c.conrelid
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    WHERE n.nspname = current_schema()
                      AND c.conname = 'category_budget_plans_category_fkey'
                    """;
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("a", reader.GetString(0));
                Assert.Equal("a", reader.GetString(1));
                Assert.False(reader.GetBoolean(2));
                Assert.False(reader.GetBoolean(3));
            }

            await using (NpgsqlCommand command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    SELECT has_table_privilege('{runtime}', 'budget_plan_state', 'SELECT'),
                           has_table_privilege('{runtime}', 'budget_plan_state', 'INSERT'),
                           has_table_privilege('{runtime}', 'budget_plan_state', 'UPDATE'),
                           has_table_privilege('{runtime}', 'budget_plan_state', 'DELETE'),
                           has_column_privilege('{runtime}', 'budget_plan_state', 'revision', 'UPDATE'),
                           has_column_privilege('{runtime}', 'budget_plan_state', 'customer_id', 'UPDATE'),
                           has_table_privilege('{runtime}', 'category_budget_plans', 'SELECT'),
                           has_table_privilege('{runtime}', 'category_budget_plans', 'INSERT'),
                           has_table_privilege('{runtime}', 'category_budget_plans', 'UPDATE'),
                           has_table_privilege('{runtime}', 'category_budget_plans', 'DELETE'),
                           has_column_privilege('{runtime}', 'category_budget_plans', 'planned_amount', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_budget_plans', 'changed_revision', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_budget_plans', 'category_kind', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_budget_plans', 'customer_id', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_budget_plans', 'category_id', 'UPDATE')
                    """;
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.False(reader.GetBoolean(2));
                Assert.False(reader.GetBoolean(3));
                Assert.True(reader.GetBoolean(4));
                Assert.False(reader.GetBoolean(5));
                Assert.True(reader.GetBoolean(6));
                Assert.True(reader.GetBoolean(7));
                Assert.False(reader.GetBoolean(8));
                Assert.True(reader.GetBoolean(9));
                Assert.True(reader.GetBoolean(10));
                Assert.True(reader.GetBoolean(11));
                Assert.False(reader.GetBoolean(12));
                Assert.False(reader.GetBoolean(13));
                Assert.False(reader.GetBoolean(14));
            }

            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*)
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace,
                     LATERAL aclexplode(c.relacl) acl
                WHERE n.nspname = current_schema()
                  AND c.relname IN ('budget_plan_state', 'category_budget_plans')
                  AND acl.grantee = 0
                """)));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*)
                FROM pg_attribute a
                JOIN pg_class c ON c.oid = a.attrelid
                JOIN pg_namespace n ON n.oid = c.relnamespace,
                     LATERAL aclexplode(a.attacl) acl
                WHERE n.nspname = current_schema()
                  AND c.relname IN ('budget_plan_state', 'category_budget_plans')
                  AND acl.grantee = 0
                """)));
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task Prefix14UpgradeAddsEmptyPlanAndGroupTablesAndPreservesExistingData()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "budget_upgrade_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalLedgerEfId);
            await PersistenceTestSupport.SeedRepresentativeRowsAsync(schemaUrl);

            Guid customerId = Guid.NewGuid();
            Guid goalId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'budget-upgrade-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, target_date, is_archived, archived_at, version, created_at, updated_at)
                    VALUES ('{goalId}', '{customerId}', 'reserve', 'Preserved goal', 5000.00, NULL, FALSE, NULL, 1, NOW(), NOW());
                    INSERT INTO savings_goal_entries (id, customer_id, goal_id, kind, amount, source, refund_retained, occurred_on, note, reverses_entry_id, recorded_at)
                    VALUES ('{Guid.NewGuid()}', '{customerId}', '{goalId}', 'contribution', 5000.00, NULL, NULL, DATE '2026-01-01', NULL, NULL, NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM budget_plan_state")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM category_budget_plans")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM category_groups")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM category_group_memberships")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM category_group_state")));
                Assert.Equal("Preserved goal", (string)(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT name FROM savings_goals WHERE id = '{goalId}'"))!);
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM savings_goal_entries WHERE goal_id = '{goalId}'")));
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM transactions WHERE description = 'Preserved row'")));
            }

            await using (var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl)))
            {
                Assert.Equal(16, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task FrozenPrefixes11Through14RemainValid()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "budget_prefixes_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.CustomerRowSecurityEfId);
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, "INSERT INTO data_migrations (name) VALUES ('0006_canonical_identity_backfill')");
            }
            Assert.Equal(11, await ValidatePrefixAsync(ownerUrl));

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SalaryCyclesEfId);
            Assert.Equal(12, await ValidatePrefixAsync(ownerUrl));

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalsEfId);
            Assert.Equal(13, await ValidatePrefixAsync(ownerUrl));

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.SavingsGoalLedgerEfId);
            Assert.Equal(14, await ValidatePrefixAsync(ownerUrl));
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task LatestRuntimeStartupSucceedsAndPublicGrantDriftIsRefused()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "budget_public_drift_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await RuntimeDatabaseValidator.ValidateAsync(DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema));

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, "GRANT SELECT ON budget_plan_state TO PUBLIC;");
            }
            await using (var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl)))
            {
                InvalidOperationException tableDrift = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: false, CancellationToken.None));
                Assert.Contains("PUBLIC grant", tableDrift.Message, StringComparison.Ordinal);
            }

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, """
                    REVOKE SELECT ON budget_plan_state FROM PUBLIC;
                    GRANT UPDATE (planned_amount) ON category_budget_plans TO PUBLIC;
                    """);
            }
            await using (var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl)))
            {
                InvalidOperationException columnDrift = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    IsolationSchemaValidator.ValidateAsync(context, requireRuntimeLogin: false, CancellationToken.None));
                Assert.Contains("PUBLIC column grant", columnDrift.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task CategoryForeignKeyIsImmediateNonCascadingAndEnforced()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "budget_category_fk_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            Guid customerId = Guid.NewGuid();
            Guid expenseCategoryId = Guid.NewGuid();
            Guid incomeCategoryId = Guid.NewGuid();
            Guid systemCategoryId = Guid.NewGuid();

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'budget-fk-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES
                        ('{expenseCategoryId}', '{customerId}', 'Groceries', 'groceries-{expenseCategoryId:N}', 'Expense', FALSE, FALSE, NOW(), NOW()),
                        ('{incomeCategoryId}', '{customerId}', 'Salary', 'salary-{incomeCategoryId:N}', 'Income', FALSE, FALSE, NOW(), NOW()),
                        ('{systemCategoryId}', '{customerId}', 'Uncategorised', 'uncategorised-{systemCategoryId:N}', 'Uncategorised', TRUE, FALSE, NOW(), NOW());
                    INSERT INTO budget_plan_state (customer_id, revision) VALUES ('{customerId}', 1);
                    INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
                    VALUES ('{customerId}', '{expenseCategoryId}', 'Expense', 5000.00, 1);
                    """);

                PostgresException kindChange = await Assert.ThrowsAsync<PostgresException>(() =>
                    PersistenceTestSupport.ExecuteAsync(connection,
                        $"UPDATE categories SET kind = 'Income' WHERE id = '{expenseCategoryId}'"));
                Assert.Equal("23503", kindChange.SqlState);

                PostgresException categoryDelete = await Assert.ThrowsAsync<PostgresException>(() =>
                    PersistenceTestSupport.ExecuteAsync(connection,
                        $"DELETE FROM categories WHERE id = '{expenseCategoryId}'"));
                Assert.Equal("23503", categoryDelete.SqlState);

                PostgresException ineligibleKind = await Assert.ThrowsAsync<PostgresException>(() =>
                    PersistenceTestSupport.ExecuteAsync(connection, $"""
                        INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
                        VALUES ('{customerId}', '{incomeCategoryId}', 'Income', 100.00, 2)
                        """));
                Assert.Equal("23514", ineligibleKind.SqlState);

                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    DELETE FROM category_budget_plans WHERE category_id = '{expenseCategoryId}';
                    UPDATE categories SET kind = 'Income' WHERE id = '{expenseCategoryId}';
                    DELETE FROM categories WHERE id = '{expenseCategoryId}';
                    DELETE FROM customers WHERE id = '{customerId}';
                    """);

                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM budget_plan_state WHERE customer_id = '{customerId}'")));
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM category_budget_plans WHERE customer_id = '{customerId}'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    private static async Task<int> ValidatePrefixAsync(string ownerUrl)
    {
        await using var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl));
        return (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix;
    }
}
