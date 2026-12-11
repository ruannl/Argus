using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

public sealed class CategoryGroupMigrationTests
{
    private static readonly string[] _groupTables =
        ["category_groups", "category_group_memberships", "category_group_state"];

    [Fact]
    public async Task FreshSchemaHasPrefix16GroupTablesAndLeastPrivilegeGrants()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "group_fresh_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            await RuntimeDatabaseValidator.ValidateAsync(DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema));
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            string runtime = DatabaseIsolationContract.RuntimeRole;

            Assert.Equal(3L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.relname IN ('category_groups', 'category_group_memberships', 'category_group_state')
                  AND c.relrowsecurity AND c.relforcerowsecurity
                  AND pg_get_userbyid(c.relowner) = '{DatabaseIsolationContract.OwnerRole}'
                """)));
            Assert.Equal(6L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_policies
                WHERE schemaname = current_schema()
                  AND tablename IN ('category_groups', 'category_group_memberships', 'category_group_state')
                """)));

            await using (NpgsqlCommand command = connection.CreateCommand())
            {
                command.CommandText = $"""
                    SELECT has_table_privilege('{runtime}', 'category_groups', 'SELECT'),
                           has_table_privilege('{runtime}', 'category_groups', 'INSERT'),
                           has_table_privilege('{runtime}', 'category_groups', 'DELETE'),
                           has_table_privilege('{runtime}', 'category_groups', 'TRUNCATE'),
                           has_column_privilege('{runtime}', 'category_groups', 'display_name', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_groups', 'normalized_name', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_groups', 'customer_id', 'UPDATE'),
                           has_table_privilege('{runtime}', 'category_group_memberships', 'SELECT'),
                           has_table_privilege('{runtime}', 'category_group_memberships', 'INSERT'),
                           has_table_privilege('{runtime}', 'category_group_memberships', 'DELETE'),
                           has_column_privilege('{runtime}', 'category_group_memberships', 'group_id', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_group_memberships', 'category_id', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_group_memberships', 'category_kind', 'UPDATE'),
                           has_table_privilege('{runtime}', 'category_group_state', 'SELECT'),
                           has_table_privilege('{runtime}', 'category_group_state', 'INSERT'),
                           has_table_privilege('{runtime}', 'category_group_state', 'DELETE'),
                           has_column_privilege('{runtime}', 'category_group_state', 'revision', 'UPDATE'),
                           has_column_privilege('{runtime}', 'category_group_state', 'customer_id', 'UPDATE')
                    """;
                await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
                Assert.True(reader.GetBoolean(2));
                Assert.False(reader.GetBoolean(3));
                Assert.True(reader.GetBoolean(4));
                Assert.True(reader.GetBoolean(5));
                Assert.False(reader.GetBoolean(6));
                Assert.True(reader.GetBoolean(7));
                Assert.True(reader.GetBoolean(8));
                Assert.True(reader.GetBoolean(9));
                Assert.True(reader.GetBoolean(10));
                Assert.False(reader.GetBoolean(11));
                Assert.False(reader.GetBoolean(12));
                Assert.True(reader.GetBoolean(13));
                Assert.True(reader.GetBoolean(14));
                Assert.False(reader.GetBoolean(15));
                Assert.True(reader.GetBoolean(16));
                Assert.False(reader.GetBoolean(17));
            }

            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace,
                     LATERAL aclexplode(c.relacl) acl
                WHERE n.nspname = current_schema()
                  AND c.relname IN ('category_groups', 'category_group_memberships', 'category_group_state')
                  AND acl.grantee = 0
                """)));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, """
                SELECT COUNT(*) FROM category_groups
                """)));

            await using var context = new ArgusDbContext(PersistenceOptions.Build(
                DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema)));
            Assert.Equal(16, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task Prefix15UpgradeAddsEmptyGroupTablesAndPreservesExistingData()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "group_upgrade_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.CategoryBudgetPlansEfId);
            await PersistenceTestSupport.SeedRepresentativeRowsAsync(schemaUrl);

            Guid customerId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'group-upgrade-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Preserved group category', 'preserved group category', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO budget_plan_state (customer_id, revision) VALUES ('{customerId}', 1);
                    INSERT INTO category_budget_plans (customer_id, category_id, category_kind, planned_amount, changed_revision)
                    VALUES ('{customerId}', '{categoryId}', 'Expense', 5000.00, 1);
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                foreach (string table in _groupTables)
                {
                    Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM {table}")));
                }
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM category_budget_plans WHERE category_id = '{categoryId}'")));
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM transactions WHERE description = 'Preserved row'")));
            }

            await using var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl));
            Assert.Equal(16, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task GroupForeignKeysAreImmediateNonCascadingAndEnforceExpenseMembership()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "group_fk_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);
            Guid customerId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            Guid expenseId = Guid.NewGuid();
            Guid incomeId = Guid.NewGuid();

            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                VALUES ('{customerId}', 'group-fk-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                VALUES
                    ('{expenseId}', '{customerId}', 'Fuel', 'fuel-{expenseId:N}', 'Expense', FALSE, FALSE, NOW(), NOW()),
                    ('{incomeId}', '{customerId}', 'Salary', 'salary-{incomeId:N}', 'Income', FALSE, FALSE, NOW(), NOW());
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{groupId}', '{customerId}', 'Transport', 'transport-{groupId:N}', NOW(), NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerId}', '{expenseId}', 'Expense', '{groupId}', NOW());
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerId}', 1, NOW());
                """);

            PostgresException kindChange = await Assert.ThrowsAsync<PostgresException>(() =>
                PersistenceTestSupport.ExecuteAsync(connection,
                    $"UPDATE categories SET kind = 'Income' WHERE id = '{expenseId}'"));
            Assert.Equal("23503", kindChange.SqlState);

            PostgresException categoryDelete = await Assert.ThrowsAsync<PostgresException>(() =>
                PersistenceTestSupport.ExecuteAsync(connection,
                    $"DELETE FROM categories WHERE id = '{expenseId}'"));
            Assert.Equal("23503", categoryDelete.SqlState);

            PostgresException groupDelete = await Assert.ThrowsAsync<PostgresException>(() =>
                PersistenceTestSupport.ExecuteAsync(connection,
                    $"DELETE FROM category_groups WHERE id = '{groupId}'"));
            Assert.Equal("23503", groupDelete.SqlState);

            PostgresException ineligibleKind = await Assert.ThrowsAsync<PostgresException>(() =>
                PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                    VALUES ('{customerId}', '{incomeId}', 'Income', '{groupId}', NOW())
                    """));
            Assert.Equal("23514", ineligibleKind.SqlState);

            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                DELETE FROM category_group_memberships WHERE category_id = '{expenseId}';
                DELETE FROM category_groups WHERE id = '{groupId}';
                DELETE FROM category_group_memberships WHERE customer_id = '{customerId}';
                DELETE FROM category_groups WHERE customer_id = '{customerId}';
                DELETE FROM category_group_state WHERE customer_id = '{customerId}';
                DELETE FROM customers WHERE id = '{customerId}';
                """);

            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM category_groups WHERE customer_id = '{customerId}'")));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"SELECT COUNT(*) FROM category_group_state WHERE customer_id = '{customerId}'")));
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }
}
