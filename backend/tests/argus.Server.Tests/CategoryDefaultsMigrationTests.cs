using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

public sealed class CategoryDefaultsMigrationTests
{
    private static readonly (string Name, string Kind, int SortOrder)[] _legacyDefaults =
    [
        ("Groceries", "Expense", 1),
        ("Dining and takeaways", "Expense", 2),
        ("Transport", "Expense", 3),
        ("Housing and rent", "Expense", 4),
        ("Home loan", "Expense", 5),
        ("Levies", "Expense", 6),
        ("Utilities", "Expense", 7),
        ("Health", "Expense", 8),
        ("Education and school fees", "Expense", 9),
        ("Shopping", "Expense", 10),
        ("Entertainment", "Expense", 11),
        ("Subscriptions", "Expense", 12),
        ("Fees and charges", "Expense", 13),
        ("Travel", "Expense", 14),
        ("Other expenses", "Expense", 15),
        ("Salary", "Income", 16),
        ("Other income", "Income", 17),
        ("Transfers", "Transfer", 18),
        ("Excluded", "Excluded", 19),
    ];

    [Fact]
    public async Task BackfillStandardizesOnlyUntouchedDefaultsAndPreservesReferences()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "category_backfill_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.CategoryGroupsEfId);
            await using NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            (Guid customerA, Dictionary<string, Guid> defaultsA) = await InsertSeededCustomerAsync(connection, "backfill-a@example.test");
            (Guid customerB, Dictionary<string, Guid> defaultsB) = await InsertSeededCustomerAsync(connection, "backfill-b@example.test");
            (Guid customerC, Dictionary<string, Guid> defaultsC) = await InsertSeededCustomerAsync(connection, "backfill-c@example.test");
            Guid customerD = await InsertUnseededCustomerAsync(connection, "backfill-d@example.test");

            Guid accountId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid tagId = Guid.NewGuid();
            Guid aliasId = Guid.NewGuid();
            Guid reviewId = Guid.NewGuid();
            Guid reviewRowId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            Guid homeLoanTransaction = Guid.NewGuid();
            Guid leviesTransaction = Guid.NewGuid();
            Guid housingTransaction = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                VALUES ('{accountId}', '{customerA}', 'Cheque', 'ZAR', NOW(), NOW());
                INSERT INTO statement_imports (
                    id, customer_id, financial_account_id, source_type, statement_label,
                    statement_fingerprint, start_date, end_date, created_at, updated_at)
                VALUES (
                    '{statementId}', '{customerA}', '{accountId}', 'generic_csv', 'Old statement',
                    'old-fingerprint', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
                INSERT INTO transactions (
                    id, customer_id, financial_account_id, statement_import_id, transaction_date,
                    description, normalized_description, amount, category_id, source_type,
                    source_row_number, identity_key, version, category_confirmed, created_at, updated_at)
                VALUES
                    ('{homeLoanTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-05',
                     'Home loan debit', 'home loan debit', -100.00, '{defaultsA["Home loan"]}', 'generic_csv',
                     1, 'home-loan-key', 1, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01'),
                    ('{leviesTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-06',
                     'Levies debit', 'levies debit', -50.00, '{defaultsA["Levies"]}', 'generic_csv',
                     2, 'levies-key', 4, FALSE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01'),
                    ('{housingTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-07',
                     'Rent debit', 'rent debit', -300.00, '{defaultsA["Housing and rent"]}', 'generic_csv',
                     3, 'housing-key', 2, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01');
                INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{tagId}', '{customerA}', 'Landlord', 'landlord', NOW(), NOW());
                INSERT INTO merchant_aliases (
                    id, customer_id, display_alias, normalized_alias, merchant_tag_id, category_id, created_at, updated_at)
                VALUES (
                    '{aliasId}', '{customerA}', 'Bond payment', 'bond payment', '{tagId}',
                    '{defaultsA["Home loan"]}', NOW(), NOW());
                INSERT INTO import_reviews (
                    id, customer_id, financial_account_id, source_kind, parser_config, currency,
                    start_date, end_date, version, status, expires_at, account_import_version,
                    duplicate_policy_version, statement_fingerprint, summary_hash, total_rows,
                    imported_count, suppressed_count, skipped_count, possible_duplicate_count,
                    exact_override_count, statement_override, statement_override_count,
                    payload_bytes, created_at, updated_at)
                VALUES (
                    '{reviewId}', '{customerA}', '{accountId}', 'generic_csv', jsonb_build_object(), 'ZAR',
                    DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() + INTERVAL '1 day', 0,
                    1, 'old-fingerprint', 'hash', 1, 1, 0, 0, 0, 0, FALSE, 0, 100, NOW(), NOW());
                INSERT INTO import_review_rows (
                    row_id, review_id, customer_id, source_line, source_row_number, raw_values,
                    description, normalized_description, amount_cents, validation_codes, warnings,
                    suggested_category_id, selected_category_id, category_decided, created_at, updated_at)
                VALUES (
                    '{reviewRowId}', '{reviewId}', '{customerA}', 1, 1, jsonb_build_object(),
                    'Home loan debit', 'home loan debit', -10000, jsonb_build_array(), jsonb_build_array(),
                    '{defaultsA["Home loan"]}', '{defaultsA["Levies"]}', TRUE, NOW(), NOW());
                INSERT INTO budget_plan_state (customer_id, revision) VALUES ('{customerA}', 4);
                INSERT INTO category_budget_plans (
                    customer_id, category_id, category_kind, planned_amount, changed_revision)
                VALUES
                    ('{customerA}', '{defaultsA["Housing and rent"]}', 'Expense', 1000.00, 3),
                    ('{customerA}', '{defaultsA["Home loan"]}', 'Expense', 2000.00, 3),
                    ('{customerA}', '{defaultsA["Levies"]}', 'Expense', 500.00, 3);
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{groupId}', '{customerA}', 'Debt', 'debt', NOW(), NOW());
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerA}', 5, NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerA}', '{defaultsA["Home loan"]}', 'Expense', '{groupId}', NOW());
                """);

            // Customer B customizes several defaults: rename, archive, delete,
            // kind change and a colliding custom Dining out category.
            Guid customDiningOut = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                UPDATE categories SET display_name = 'Supermarket', normalized_name = 'supermarket'
                WHERE id = '{defaultsB["Groceries"]}';
                UPDATE categories SET is_archived = TRUE, archived_at = NOW()
                WHERE id = '{defaultsB["Health"]}';
                DELETE FROM categories WHERE id = '{defaultsB["Travel"]}';
                UPDATE categories SET kind = 'Expense' WHERE id = '{defaultsB["Salary"]}';
                UPDATE categories SET display_name = 'Mortgage', normalized_name = 'mortgage'
                WHERE id = '{defaultsB["Home loan"]}';
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{customDiningOut}', '{customerB}', 'Dining out', 'dining out', 'Expense', FALSE, FALSE,
                    FALSE, NULL, 100, NOW(), NOW());
                """);

            Guid customHousing = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{customHousing}', '{customerC}', 'Housing', 'housing', 'Expense', FALSE, FALSE,
                    FALSE, NULL, 100, NOW(), NOW());
                """);

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.DefaultCategoryBackfillEfId);

            // Untouched workspace A takes the full standardized set and keeps
            // the first housing default's identity for surviving references.
            Assert.Equal(19L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE customer_id = '{customerA}'")));
            Assert.Equal("Groceries,Dining out,Transport,Housing,Utilities,Health,Insurance,Education,Shopping,Entertainment,Subscriptions,Travel,Fees and charges,Other expenses,Salary,Other income,Transfers,Excluded",
                (string)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT string_agg(display_name, ',' ORDER BY sort_order, display_name)
                    FROM categories
                    WHERE customer_id = '{customerA}' AND NOT is_system
                    """))!);
            Assert.Equal(defaultsA["Housing and rent"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'housing'"))!);
            Assert.Equal(defaultsA["Dining and takeaways"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'dining out'"))!);
            Assert.Equal(defaultsA["Education and school fees"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'education'"))!);
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerA}'
                  AND normalized_name IN ('housing and rent', 'home loan', 'levies', 'dining and takeaways', 'education and school fees')
                """)));
            Assert.Equal("Groceries:1,Dining out:2,Transport:3,Housing:4,Utilities:5,Health:6,Insurance:7,Education:8,Shopping:9,Entertainment:10,Subscriptions:11,Travel:12,Fees and charges:13,Other expenses:14,Salary:15,Other income:16,Transfers:17,Excluded:18",
                (string)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT string_agg(display_name || ':' || sort_order, ',' ORDER BY sort_order)
                    FROM categories
                    WHERE customer_id = '{customerA}' AND NOT is_system
                    """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' AND is_default AND NOT is_system
                FROM categories
                WHERE customer_id = '{customerA}' AND normalized_name = 'insurance'
                """))!);

            // Moved transactions reassign to Housing, advance version and
            // updated_at, and preserve confirmation; the target row is untouched.
            Assert.Equal(3L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM transactions
                WHERE category_id = '{defaultsA["Housing and rent"]}'
                  AND customer_id = '{customerA}'
                """)));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT version = 2 AND updated_at > TIMESTAMPTZ '2020-06-01' AND category_confirmed
                FROM transactions WHERE id = '{homeLoanTransaction}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT version = 5 AND updated_at > TIMESTAMPTZ '2020-06-01' AND NOT category_confirmed
                FROM transactions WHERE id = '{leviesTransaction}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT category_id = '{defaultsA["Housing and rent"]}'
                   AND version = 2
                   AND updated_at = TIMESTAMPTZ '2020-01-01 00:00:00+00'
                FROM transactions WHERE id = '{housingTransaction}'
                """))!);

            Assert.Equal(defaultsA["Housing and rent"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM merchant_aliases WHERE id = '{aliasId}'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT suggested_category_id = '{defaultsA["Housing and rent"]}'
                   AND selected_category_id = '{defaultsA["Housing and rent"]}'
                   AND category_decided
                FROM import_review_rows WHERE row_id = '{reviewRowId}'
                """))!);

            Assert.Equal(5L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM budget_plan_state WHERE customer_id = '{customerA}'")));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) = 1
                   AND BOOL_AND(category_id = '{defaultsA["Housing and rent"]}')
                   AND SUM(planned_amount) = 3500.00
                   AND BOOL_AND(changed_revision = 5)
                FROM category_budget_plans WHERE customer_id = '{customerA}'
                """))!);

            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) = 1
                   AND BOOL_AND(category_id = '{defaultsA["Housing and rent"]}')
                   AND BOOL_AND(group_id = '{groupId}')
                FROM category_group_memberships WHERE customer_id = '{customerA}'
                """))!);
            Assert.Equal(6L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM category_group_state WHERE customer_id = '{customerA}'")));

            // Customer B keeps its customized categories and skips only the
            // rename whose target name is already taken.
            Assert.Equal("Supermarket", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Groceries"]}'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived AND sort_order = 8
                FROM categories WHERE id = '{defaultsB["Health"]}'
                """))!);
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE id = '{defaultsB["Travel"]}'")));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' AND sort_order = 16
                FROM categories WHERE id = '{defaultsB["Salary"]}'
                """))!);
            Assert.Equal("Mortgage", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Home loan"]}'"))!);
            Assert.Equal(defaultsB["Housing and rent"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerB}' AND normalized_name = 'housing'"))!);
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE id = '{defaultsB["Levies"]}'")));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT display_name = 'Dining and takeaways' AND is_default AND sort_order = 2
                FROM categories WHERE id = '{defaultsB["Dining and takeaways"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT display_name = 'Dining out' AND NOT is_default AND sort_order = 100
                FROM categories WHERE id = '{customDiningOut}'
                """))!);
            Assert.Equal("Education", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Education and school fees"]}'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' AND is_default AND sort_order = 7
                FROM categories WHERE customer_id = '{customerB}' AND normalized_name = 'insurance'
                """))!);

            // Customer C has a custom Housing category, so housing merge is
            // skipped without touching its custom or legacy housing rows.
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT display_name = 'Housing' AND NOT is_default AND sort_order = 100
                FROM categories WHERE id = '{customHousing}'
                """))!);
            foreach ((string legacyName, int sortOrder) in new[]
                     {
                         ("Housing and rent", 4),
                         ("Home loan", 5),
                         ("Levies", 6),
                     })
            {
                Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT display_name = '{legacyName}' AND sort_order = {sortOrder}
                    FROM categories WHERE id = '{defaultsC[legacyName]}'
                    """))!);
            }
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerC}' AND normalized_name = 'insurance'
                """)));

            // Unseeded customer D is left alone; lazy seeding uses the new set.
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE customer_id = '{customerD}'")));

            await using var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl));
            Assert.Equal(17, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    private static readonly (string Name, string Kind, int SortOrder)[] _standardizedDefaults =
    [
        ("Groceries", "Expense", 1),
        ("Dining out", "Expense", 2),
        ("Transport", "Expense", 3),
        ("Housing", "Expense", 4),
        ("Utilities", "Expense", 5),
        ("Health", "Expense", 6),
        ("Insurance", "Expense", 7),
        ("Education", "Expense", 8),
        ("Shopping", "Expense", 9),
        ("Entertainment", "Expense", 10),
        ("Subscriptions", "Expense", 11),
        ("Travel", "Expense", 12),
        ("Fees and charges", "Expense", 13),
        ("Other expenses", "Expense", 14),
        ("Salary", "Income", 15),
        ("Other income", "Income", 16),
        ("Transfers", "Transfer", 17),
        ("Excluded", "Excluded", 18),
    ];

    [Fact]
    public async Task RevisionMigrationUpdatesUntouchedDefaultsAndPreservesCustomizationsAndReferences()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "category_revision_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.DefaultCategoryBackfillEfId);
            await using NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            (Guid customerA, Dictionary<string, Guid> defaultsA) =
                await InsertDefaultsCustomerAsync(connection, "revision-a@example.test", _standardizedDefaults);
            (Guid customerB, Dictionary<string, Guid> defaultsB) =
                await InsertDefaultsCustomerAsync(connection, "revision-b@example.test", _standardizedDefaults);
            (Guid customerC, Dictionary<string, Guid> defaultsC) =
                await InsertDefaultsCustomerAsync(connection, "revision-c@example.test", _legacyDefaults);
            Guid customerD = await InsertUnseededCustomerAsync(connection, "revision-d@example.test");

            Guid accountId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid housingTransaction = Guid.NewGuid();
            Guid transportTransaction = Guid.NewGuid();
            Guid insuranceTransaction = Guid.NewGuid();
            Guid shoppingTransaction = Guid.NewGuid();
            Guid aliasId = Guid.NewGuid();
            Guid tagId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            Guid customRatesA = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                VALUES ('{accountId}', '{customerA}', 'Cheque', 'ZAR', NOW(), NOW());
                INSERT INTO statement_imports (
                    id, customer_id, financial_account_id, source_type, statement_label,
                    statement_fingerprint, start_date, end_date, created_at, updated_at)
                VALUES (
                    '{statementId}', '{customerA}', '{accountId}', 'generic_csv', 'Old statement',
                    'revision-fingerprint', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
                INSERT INTO transactions (
                    id, customer_id, financial_account_id, statement_import_id, transaction_date,
                    description, normalized_description, amount, category_id, source_type,
                    source_row_number, identity_key, version, category_confirmed, created_at, updated_at)
                VALUES
                    ('{housingTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-05',
                     'Rent debit', 'rent debit', -100.00, '{defaultsA["Housing"]}', 'generic_csv',
                     1, 'revision-housing-key', 1, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01'),
                    ('{transportTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-06',
                     'Fuel debit', 'fuel debit', -50.00, '{defaultsA["Transport"]}', 'generic_csv',
                     2, 'revision-transport-key', 1, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01'),
                    ('{insuranceTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-07',
                     'Insurance debit', 'insurance debit', -30.00, '{defaultsA["Insurance"]}', 'generic_csv',
                     3, 'revision-insurance-key', 1, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01'),
                    ('{shoppingTransaction}', '{customerA}', '{accountId}', '{statementId}', DATE '2025-01-08',
                     'Shopping debit', 'shopping debit', -20.00, '{defaultsA["Shopping"]}', 'generic_csv',
                     4, 'revision-shopping-key', 1, TRUE, TIMESTAMPTZ '2020-01-01', TIMESTAMPTZ '2020-01-01');
                INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{tagId}', '{customerA}', 'Landlord', 'landlord', NOW(), NOW());
                INSERT INTO merchant_aliases (
                    id, customer_id, display_alias, normalized_alias, merchant_tag_id, category_id, created_at, updated_at)
                VALUES ('{aliasId}', '{customerA}', 'Bond payment', 'bond payment', '{tagId}',
                        '{defaultsA["Housing"]}', NOW(), NOW());
                INSERT INTO budget_plan_state (customer_id, revision) VALUES ('{customerA}', 1);
                INSERT INTO category_budget_plans (
                    customer_id, category_id, category_kind, planned_amount, changed_revision)
                VALUES ('{customerA}', '{defaultsA["Housing"]}', 'Expense', 4000.00, 1);
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{customRatesA}', '{customerA}', 'Rates and Taxes', 'rates and taxes', 'Expense', FALSE, FALSE,
                    FALSE, NULL, 100, NOW(), NOW());
                """);

            // Customer B customizes old defaults and already owns a Housing
            // group; those choices must survive the revision.
            Guid customDining = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                UPDATE categories SET display_name = 'Supermarket', normalized_name = 'supermarket'
                WHERE id = '{defaultsB["Groceries"]}';
                UPDATE categories SET is_archived = TRUE, archived_at = NOW()
                WHERE id = '{defaultsB["Travel"]}';
                UPDATE categories SET kind = 'Expense'
                WHERE id = '{defaultsB["Salary"]}';
                UPDATE categories SET display_name = 'Home base', normalized_name = 'home base'
                WHERE id = '{defaultsB["Housing"]}';
                UPDATE categories SET display_name = 'Eating out', normalized_name = 'eating out'
                WHERE id = '{defaultsB["Dining out"]}';
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{customDining}', '{customerB}', 'Dining out', 'dining out', 'Expense', FALSE, FALSE,
                    FALSE, NULL, 100, NOW(), NOW());
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{groupId}', '{customerB}', 'Housing', 'housing', NOW(), NOW());
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerB}', 7, NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerB}', '{defaultsB["Utilities"]}', 'Expense', '{groupId}', NOW());
                """);

            // Customer C has an old legacy seed set; direct legacy mappings
            // apply and obsolete old defaults are archived rather than deleted.
            Guid customRatesC = Guid.NewGuid();
            Guid legacyHousingGroup = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{customRatesC}', '{customerC}', 'Rates and Taxes', 'rates and taxes', 'Expense', FALSE, FALSE,
                    FALSE, NULL, 100, NOW(), NOW());
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{legacyHousingGroup}', '{customerC}', 'Housing', 'housing', NOW(), NOW());
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerC}', 3, NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerC}', '{defaultsC["Housing and rent"]}', 'Expense', '{legacyHousingGroup}', NOW());
                """);

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.DefaultCategoryRevisionEfId);

            // Customer A takes the new active set while old replaced defaults
            // stay as archived rows and all references remain attached by id.
            Assert.Equal(29L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerA}' AND is_default AND NOT is_system AND NOT is_archived
                """)));
            Assert.Equal("Rent / bond repayment,Levies,Utilities,Home maintenance,Fuel,Public transport and rides,Vehicle maintenance,Parking and tolls,Medical aid,Medical insurance,Medical expenses,Short-term insurance,Life and funeral cover,Groceries,Dining out,Clothing,Personal care,Household goods,Education,Entertainment,Subscriptions,Travel,Gifts and donations,Bank fees and charges,Other expenses,Salary,Other income,Transfers,Excluded",
                (string)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT string_agg(display_name, ',' ORDER BY sort_order, display_name)
                    FROM categories
                    WHERE customer_id = '{customerA}' AND is_default AND NOT is_system AND NOT is_archived
                    """))!);
            Assert.Equal(defaultsA["Housing"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'rent / bond repayment'"))!);
            Assert.Equal(defaultsA["Health"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'medical expenses'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived AND archived_at IS NOT NULL
                FROM categories WHERE customer_id = '{customerA}' AND id = '{defaultsA["Transport"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived AND archived_at IS NOT NULL
                FROM categories WHERE customer_id = '{customerA}' AND id = '{defaultsA["Insurance"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived AND archived_at IS NOT NULL
                FROM categories WHERE customer_id = '{customerA}' AND id = '{defaultsA["Shopping"]}'
                """))!);
            Assert.False((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT EXISTS (
                    SELECT 1 FROM categories
                    WHERE customer_id = '{customerA}' AND normalized_name = 'rates and taxes' AND is_default)
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT NOT is_default FROM categories
                WHERE customer_id = '{customerA}' AND id = '{customRatesA}'
                """))!);
            Assert.Equal(defaultsA["Housing"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM transactions WHERE id = '{housingTransaction}'"))!);
            Assert.Equal(defaultsA["Transport"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM transactions WHERE id = '{transportTransaction}'"))!);
            Assert.Equal(defaultsA["Insurance"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM transactions WHERE id = '{insuranceTransaction}'"))!);
            Assert.Equal(defaultsA["Shopping"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM transactions WHERE id = '{shoppingTransaction}'"))!);
            Assert.Equal(defaultsA["Housing"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM merchant_aliases WHERE id = '{aliasId}'"))!);
            Assert.Equal(defaultsA["Housing"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT category_id FROM category_budget_plans WHERE customer_id = '{customerA}'"))!);
            Assert.Equal(4L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM category_group_memberships
                WHERE customer_id = '{customerA}'
                """)));
            Assert.Equal(4L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM category_group_memberships AS membership
                JOIN category_groups AS groups ON groups.customer_id = membership.customer_id
                                                AND groups.id = membership.group_id
                WHERE membership.customer_id = '{customerA}' AND groups.normalized_name = 'housing'
                """)));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM category_group_state WHERE customer_id = '{customerA}'")));

            // Customer B keeps renamed, archived, kind-changed and custom rows,
            // skips a colliding new default, and keeps the existing Housing
            // group and its revision untouched.
            Assert.Equal("Supermarket", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Groceries"]}'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived FROM categories WHERE id = '{defaultsB["Travel"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' FROM categories WHERE id = '{defaultsB["Salary"]}'
                """))!);
            Assert.Equal("Home base", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Housing"]}'"))!);
            Assert.Equal("Eating out", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{defaultsB["Dining out"]}'"))!);
            Assert.Equal("Dining out", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT display_name FROM categories WHERE id = '{customDining}'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT EXISTS (
                    SELECT 1 FROM categories
                    WHERE customer_id = '{customerB}' AND normalized_name = 'rent / bond repayment' AND is_default)
                """))!);
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM category_groups WHERE customer_id = '{customerB}'
                """)));
            Assert.Equal(7L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM category_group_state WHERE customer_id = '{customerB}'")));
            Assert.Equal(groupId, (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT group_id FROM category_group_memberships WHERE customer_id = '{customerB}' AND category_id = '{defaultsB["Utilities"]}'"))!);

            // Customer C uses the older default names: direct mappings keep
            // their ids, conflicting custom names win, and obsolete rows are
            // archived. Its existing Housing group is not replaced or changed.
            Assert.Equal(defaultsC["Housing and rent"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerC}' AND normalized_name = 'rent / bond repayment'"))!);
            Assert.Equal(defaultsC["Dining and takeaways"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerC}' AND normalized_name = 'dining out'"))!);
            Assert.Equal(defaultsC["Education and school fees"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerC}' AND normalized_name = 'education'"))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived FROM categories WHERE id = '{defaultsC["Transport"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived FROM categories WHERE id = '{defaultsC["Shopping"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT NOT is_archived AND display_name = 'Medical expenses'
                FROM categories WHERE id = '{defaultsC["Health"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT NOT is_default FROM categories WHERE id = '{customRatesC}'
                """))!);
            Assert.Equal(legacyHousingGroup, (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM category_groups WHERE customer_id = '{customerC}' AND normalized_name = 'housing'"))!);
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM category_group_memberships WHERE customer_id = '{customerC}'
                """)));
            Assert.Equal(3L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM category_group_state WHERE customer_id = '{customerC}'")));

            // Unseeded customer D is untouched.
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE customer_id = '{customerD}'")));

            await using var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl));
            Assert.Equal(18, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    private static readonly (string Name, string Kind, int SortOrder)[] _revisedDefaults =
    [
        ("Rent / bond repayment", "Expense", 1),
        ("Rates and taxes", "Expense", 2),
        ("Levies", "Expense", 3),
        ("Utilities", "Expense", 4),
        ("Home maintenance", "Expense", 5),
        ("Fuel", "Expense", 6),
        ("Public transport and rides", "Expense", 7),
        ("Vehicle maintenance", "Expense", 8),
        ("Parking and tolls", "Expense", 9),
        ("Medical aid", "Expense", 10),
        ("Medical insurance", "Expense", 11),
        ("Medical expenses", "Expense", 12),
        ("Short-term insurance", "Expense", 13),
        ("Life and funeral cover", "Expense", 14),
        ("Groceries", "Expense", 15),
        ("Dining out", "Expense", 16),
        ("Clothing", "Expense", 17),
        ("Personal care", "Expense", 18),
        ("Household goods", "Expense", 19),
        ("Education", "Expense", 20),
        ("Entertainment", "Expense", 21),
        ("Subscriptions", "Expense", 22),
        ("Travel", "Expense", 23),
        ("Gifts and donations", "Expense", 24),
        ("Bank fees and charges", "Expense", 25),
        ("Other expenses", "Expense", 26),
        ("Salary", "Income", 27),
        ("Other income", "Income", 28),
        ("Transfers", "Transfer", 29),
        ("Excluded", "Excluded", 30),
    ];

    [Fact]
    public async Task AdditionsMigrationAddsNewDefaultsAndPreservesCustomizations()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schema = "category_additions_" + Guid.NewGuid().ToString("N");
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.ReviewSuggestionEvidenceEfId);
            await using NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            (Guid customerA, Dictionary<string, Guid> defaultsA) =
                await InsertDefaultsCustomerAsync(connection, "additions-a@example.test", _revisedDefaults);
            (Guid customerB, Dictionary<string, Guid> defaultsB) =
                await InsertDefaultsCustomerAsync(connection, "additions-b@example.test", _revisedDefaults);
            Guid customerC = await InsertUnseededCustomerAsync(connection, "additions-c@example.test");

            Guid housingGroup = Guid.NewGuid();
            Guid customInternet = Guid.NewGuid();
            Guid customPets = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{housingGroup}', '{customerA}', 'Housing', 'housing', NOW(), NOW());
                INSERT INTO category_group_state (customer_id, revision, updated_at)
                VALUES ('{customerA}', 2, NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerA}', '{defaultsA["Rates and taxes"]}', 'Expense', '{housingGroup}', NOW());
                UPDATE categories SET display_name = 'Supermarket', normalized_name = 'supermarket'
                WHERE id = '{defaultsB["Groceries"]}';
                UPDATE categories SET display_name = 'Petrol', normalized_name = 'petrol'
                WHERE id = '{defaultsB["Fuel"]}';
                UPDATE categories SET is_archived = TRUE, archived_at = NOW()
                WHERE id = '{defaultsB["Travel"]}';
                UPDATE categories SET kind = 'Expense'
                WHERE id = '{defaultsB["Salary"]}';
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES
                    ('{customInternet}', '{customerB}', 'Internet', 'internet', 'Expense', FALSE, FALSE,
                     FALSE, NULL, 100, NOW(), NOW()),
                    ('{customPets}', '{customerB}', 'Pets', 'pets', 'Expense', FALSE, FALSE,
                     TRUE, NOW(), 101, NOW(), NOW());
                """);

            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.DefaultCategoryAdditionsEfId);

            // Untouched workspace A takes the seven additions and the revised
            // order while preserving its existing ids and group membership.
            Assert.Equal(37L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerA}' AND is_default AND NOT is_system AND NOT is_archived
                """)));
            Assert.Equal("Rent / bond repayment,Rates and taxes,Levies,Utilities,Home maintenance,Internet,Phone / mobile,Home security,Fuel,Public transport and rides,Vehicle maintenance,Parking and tolls,Medical aid,Medical insurance,Medical expenses,Short-term insurance,Life and funeral cover,Groceries,Dining out,Clothing,Personal care,Household goods,Childcare,Pets,Education,Entertainment,Subscriptions,Travel,Gifts and donations,Debt repayments,Bank fees and charges,Other expenses,Salary,Other income,Transfers,Savings and investments,Excluded",
                (string)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT string_agg(display_name, ',' ORDER BY sort_order, display_name)
                    FROM categories
                    WHERE customer_id = '{customerA}' AND is_default AND NOT is_system AND NOT is_archived
                    """))!);
            Assert.Equal("Internet:Expense:6,Phone / mobile:Expense:7,Home security:Expense:8,Childcare:Expense:23,Pets:Expense:24,Debt repayments:Expense:30,Savings and investments:Transfer:36",
                (string)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                    SELECT string_agg(display_name || ':' || kind || ':' || sort_order, ',' ORDER BY sort_order)
                    FROM categories
                    WHERE customer_id = '{customerA}'
                      AND is_default
                      AND display_name IN (
                          'Internet', 'Phone / mobile', 'Home security', 'Childcare',
                          'Pets', 'Debt repayments', 'Savings and investments')
                    """))!);
            Assert.Equal(defaultsA["Groceries"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'groceries'"))!);
            Assert.Equal(defaultsA["Transfers"], (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT id FROM categories WHERE customer_id = '{customerA}' AND normalized_name = 'transfers'"))!);
            Assert.Equal(housingGroup, (Guid)(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT group_id FROM category_group_memberships WHERE customer_id = '{customerA}'"))!);
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM category_group_memberships WHERE customer_id = '{customerA}'
                """)));
            Assert.Equal(2L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT revision FROM category_group_state WHERE customer_id = '{customerA}'")));

            // Customer B keeps renamed, archived, kind-changed and custom rows;
            // additions whose names are already taken are skipped.
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT display_name = 'Supermarket' AND sort_order = 15
                FROM categories WHERE id = '{defaultsB["Groceries"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT display_name = 'Petrol' AND sort_order = 6
                FROM categories WHERE id = '{defaultsB["Fuel"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT is_archived AND sort_order = 23
                FROM categories WHERE id = '{defaultsB["Travel"]}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' AND sort_order = 27
                FROM categories WHERE id = '{defaultsB["Salary"]}'
                """))!);
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerB}' AND normalized_name = 'internet'
                """)));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT NOT is_default AND NOT is_archived AND sort_order = 100
                FROM categories WHERE id = '{customInternet}'
                """))!);
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT COUNT(*) FROM categories
                WHERE customer_id = '{customerB}' AND normalized_name = 'pets'
                """)));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT NOT is_default AND is_archived AND sort_order = 101
                FROM categories WHERE id = '{customPets}'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Expense' AND is_default AND sort_order = 8
                FROM categories
                WHERE customer_id = '{customerB}' AND normalized_name = 'home security'
                """))!);
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, $"""
                SELECT kind = 'Transfer' AND is_default AND sort_order = 36
                FROM categories
                WHERE customer_id = '{customerB}' AND normalized_name = 'savings and investments'
                """))!);

            // Unseeded customer C is untouched; lazy seeding uses the new set.
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                $"SELECT COUNT(*) FROM categories WHERE customer_id = '{customerC}'")));

            await using var context = new ArgusDbContext(PersistenceOptions.Build(ownerUrl));
            Assert.Equal(20, (await SchemaValidator.ValidateAsync(context, requireLedgers: true, CancellationToken.None)).EffectivePrefix);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    private static async Task<(Guid CustomerId, Dictionary<string, Guid> Categories)> InsertDefaultsCustomerAsync(
        NpgsqlConnection connection,
        string email,
        IReadOnlyList<(string Name, string Kind, int SortOrder)> defaults)
    {
        (Guid customerId, Dictionary<string, Guid> _) = await InsertSeededCustomerAsync(connection, email);
        if (!defaults.SequenceEqual(_legacyDefaults))
        {
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                DELETE FROM categories WHERE customer_id = '{customerId}' AND NOT is_system;
                """);
            await InsertCategoryRowsAsync(connection, customerId, defaults);
        }

        return (customerId, await ReadCategoryIdsAsync(connection, customerId));
    }

    private static async Task InsertCategoryRowsAsync(NpgsqlConnection connection,
                                                      Guid customerId,
                                                      IReadOnlyList<(string Name, string Kind, int SortOrder)> defaults)
    {
        foreach ((string name, string kind, int sortOrder) in defaults)
        {
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    gen_random_uuid(), '{customerId}', '{name}', '{name.ToLowerInvariant()}', '{kind}', FALSE, TRUE,
                    FALSE, NULL, {sortOrder}, NOW(), NOW());
                """);
        }
    }

    private static async Task<Dictionary<string, Guid>> ReadCategoryIdsAsync(NpgsqlConnection connection,
                                                                             Guid customerId)
    {
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT display_name, id FROM categories WHERE customer_id = '{customerId}'
            """;
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = reader.GetGuid(1);
        }

        return result;
    }

    private static async Task<(Guid CustomerId, Dictionary<string, Guid> Categories)> InsertSeededCustomerAsync(
        NpgsqlConnection connection,
        string email)
    {
        Guid customerId = Guid.NewGuid();
        await PersistenceTestSupport.ExecuteAsync(connection, $"""
            INSERT INTO customers (
                id, canonical_email, password_hash, email_verified_at, subscriber_activated_at,
                categories_seeded_at, created_at, updated_at)
            VALUES ('{customerId}', '{email}', 'hash', NOW(), NOW(), NOW(), NOW(), NOW());
            """);

        var categories = new Dictionary<string, Guid>(StringComparer.Ordinal);
        Guid systemId = Guid.NewGuid();
        categories["Uncategorised"] = systemId;
        await PersistenceTestSupport.ExecuteAsync(connection, $"""
            INSERT INTO categories (
                id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                is_archived, archived_at, sort_order, created_at, updated_at)
            VALUES (
                '{systemId}', '{customerId}', 'Uncategorised', 'uncategorised', 'Uncategorised', TRUE, TRUE,
                FALSE, NULL, 0, NOW(), NOW());
            """);

        foreach ((string name, string kind, int sortOrder) in _legacyDefaults)
        {
            Guid categoryId = Guid.NewGuid();
            categories[name] = categoryId;
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO categories (
                    id, customer_id, display_name, normalized_name, kind, is_system, is_default,
                    is_archived, archived_at, sort_order, created_at, updated_at)
                VALUES (
                    '{categoryId}', '{customerId}', '{name}', '{name.ToLowerInvariant()}', '{kind}', FALSE, TRUE,
                    FALSE, NULL, {sortOrder}, NOW(), NOW());
                """);
        }

        return (customerId, categories);
    }

    private static async Task<Guid> InsertUnseededCustomerAsync(NpgsqlConnection connection, string email)
    {
        Guid customerId = Guid.NewGuid();
        await PersistenceTestSupport.ExecuteAsync(connection, $"""
            INSERT INTO customers (
                id, canonical_email, password_hash, email_verified_at, subscriber_activated_at,
                categories_seeded_at, created_at, updated_at)
            VALUES ('{customerId}', '{email}', 'hash', NOW(), NOW(), NULL, NOW(), NOW());
            """);

        return customerId;
    }
}
