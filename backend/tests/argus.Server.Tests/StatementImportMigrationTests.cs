using System.Text.Json;
using argus.Server.Data;
using argus.Server.Imports;
using Npgsql;

namespace argus.Server.Tests;

public sealed class StatementImportMigrationTests(KitFactory factory) : IClassFixture<KitFactory>
{
    private readonly KitFactory _factory = factory;

    [Fact]
    public async Task Populated0005UpgradesWithoutDataLoss()
    {
        var schema = "migration_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.ApplyLegacyAsync(schemaUrl, 5);
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid transactionId = Guid.NewGuid();
            Guid tagId = Guid.NewGuid();
            await using (var seed = connection.CreateCommand())
            {
                seed.CommandText = $"""
                    INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
                    VALUES ('{customerId}', 'migration@example.test', 'hash', NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'csv', 'statement',
                        'fingerprint-migration', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, created_at, updated_at)
                    VALUES (
                        '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-05',
                        'Migration row', 'migration row', -12.34, '{categoryId}', 'csv',
                        1, 'migration-identity', NOW(), NOW());
                    INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
                    VALUES ('{tagId}', '{customerId}', 'Tag', 'tag', NOW(), NOW());
                    INSERT INTO transaction_merchant_tags (transaction_id, merchant_tag_id)
                    VALUES ('{transactionId}', '{tagId}');
                    """;
                await seed.ExecuteNonQueryAsync();
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            var canonicalKey = StatementIdentity.ComputeIdentityKey(new DateOnly(2025, 1, 5), -1234, "migration row");
            var storedKey = (string)(await PersistenceTestSupport.ScalarAsync(connection, "SELECT identity_key FROM transactions"))!;
            Assert.Equal(canonicalKey, storedKey);
            var expectedFingerprint = StatementIdentity.ComputeStatementFingerprint(
                [
                    new ParsedStatementRow(
                        transactionId,
                        1,
                        null,
                        1,
                        new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            ["date"] = "2025-01-05",
                            ["description"] = "Migration row",
                            ["amount"] = "-12.34",
                        },
                        new DateOnly(2025, 1, 5),
                        "Migration row",
                        "migration row",
                        -1234,
                        [],
                        [],
                        null,
                        null),
                ],
                new DateOnly(2025, 1, 1),
                new DateOnly(2025, 1, 31));
            Assert.Equal(expectedFingerprint, (string)(await PersistenceTestSupport.ScalarAsync(connection, "SELECT statement_fingerprint FROM statement_imports"))!);

            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM transactions")));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM statement_imports")));
            Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT import_version FROM financial_accounts")));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT identity_version FROM transactions")));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT occurrence_index FROM transactions")));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT fingerprint_occurrence FROM statement_imports")));
            Assert.Equal(customerId, (Guid)(await PersistenceTestSupport.ScalarAsync(connection, "SELECT customer_id FROM transaction_merchant_tags"))!);

            // A second row with the same fallback identity and occurrence must
            // violate the new uniqueness constraint.
            var duplicate = Assert.ThrowsAsync<PostgresException>(() => PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO transactions (
                    id, customer_id, financial_account_id, statement_import_id, transaction_date,
                    description, normalized_description, amount, category_id, source_type,
                    source_row_number, identity_key, occurrence_index, created_at, updated_at)
                VALUES (
                    '{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-05',
                    'Migration row', 'migration row', -12.34, '{categoryId}', 'csv',
                    2, '{canonicalKey}', 1, NOW(), NOW());
                """));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await duplicate).SqlState);

            // A tag link with a foreign owner is rejected by the composite FK.
            Guid foreignOwner = Guid.NewGuid();
            Guid foreignTagId = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
                VALUES ('{foreignOwner}', 'foreign-migration@example.test', 'hash', NOW(), NOW());
                INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{foreignTagId}', '{foreignOwner}', 'Foreign tag', 'foreign tag', NOW(), NOW());
                """);
            var badLink = Assert.ThrowsAsync<PostgresException>(() => PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO transaction_merchant_tags (customer_id, transaction_id, merchant_tag_id)
                VALUES ('{foreignOwner}', '{transactionId}', '{foreignTagId}');
                """));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (await badLink).SqlState);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task PopulatedReviewUpgradesThroughCategorySuggestionWithoutDataLoss()
    {
        var schema = "migration_cat_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            await PersistenceTestSupport.ApplyLegacyAsync(schemaUrl, 8);
            await using var connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl);

            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid reviewId = Guid.NewGuid();
            Guid rowId = Guid.NewGuid();
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
                VALUES ('{customerId}', 'category-migration@example.test', 'hash', NOW(), NOW());
                INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                INSERT INTO import_reviews (
                    id, customer_id, financial_account_id, source_kind, parser_config,
                    start_date, end_date, version, status, expires_at, account_import_version,
                    duplicate_policy_version, statement_fingerprint, summary_hash,
                    total_rows, imported_count, suppressed_count, skipped_count,
                    possible_duplicate_count, exact_override_count, payload_bytes,
                    created_at, updated_at)
                VALUES (
                    '{reviewId}', '{customerId}', '{accountId}', 'csv', jsonb_build_object(),
                    DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() + INTERVAL '1 day', 0,
                    1, 'fingerprint', 'hash', 1, 1, 0, 0, 0, 0, 100, NOW(), NOW());
                INSERT INTO import_review_rows (
                    row_id, review_id, customer_id, source_line, source_row_number,
                    raw_values, description, normalized_description,
                    validation_codes, warnings, created_at, updated_at)
                VALUES (
                    '{rowId}', '{reviewId}', '{customerId}', 1, 1,
                    jsonb_build_object(), 'Row', 'row', jsonb_build_array(), jsonb_build_array(), NOW(), NOW());
                """);

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM import_reviews")));
            Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection, "SELECT COUNT(*) FROM import_review_rows")));
            Assert.True((bool)(await PersistenceTestSupport.ScalarAsync(connection, "SELECT suggested_category_id IS NULL AND selected_category_id IS NULL AND category_decided = FALSE AND keep_without_description = FALSE FROM import_review_rows"))!);
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task PopulatedPrefix23UpgradeReclassifiesFnbProvenanceAndOpenReview()
    {
        var schema = "migration_amb_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.ImportSourceFilenameEfId);

            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid reviewId = Guid.NewGuid();
            Guid rowId = Guid.NewGuid();
            Guid chequeTransactionId = Guid.NewGuid();
            Guid cardTransactionId = Guid.NewGuid();
            Guid receiptId = Guid.NewGuid();
            Guid operationId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'prefix23-amb-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Legacy FNB',
                        'legacy-fnb-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, occurrence_index, created_at, updated_at)
                    VALUES
                        ('{chequeTransactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'SYNTHCARD 01 May', 'synthcard 01 may', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                         1, 'legacy-cheque-identity', 1, NOW(), NOW()),
                        ('{cardTransactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Custom card entry', 'custom card entry', -100.00, '{categoryId}', 'fnb_credit_card_pdf',
                         2, 'legacy-card-identity', 1, NOW(), NOW());
                    INSERT INTO import_reviews (
                        id, customer_id, financial_account_id, source_kind, parser_config,
                        start_date, end_date, version, status, expires_at, account_import_version,
                        duplicate_policy_version, statement_fingerprint, summary_hash,
                        total_rows, imported_count, suppressed_count, skipped_count,
                        possible_duplicate_count, exact_override_count, payload_bytes,
                        created_at, updated_at)
                    VALUES (
                        '{reviewId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', jsonb_build_object(),
                        DATE '2026-04-11', DATE '2026-05-11', 1, 'Prepared', NOW() + INTERVAL '1 day', 0,
                        1, 'legacy-review-fingerprint', 'legacy-review-hash', 1, 1, 0, 0, 0, 0, 200, NOW(), NOW());
                    INSERT INTO import_review_rows (
                        row_id, review_id, customer_id, source_line, source_row_number,
                        raw_values, transaction_date, description, normalized_description, amount_cents,
                        validation_codes, warnings, created_at, updated_at)
                    VALUES (
                        '{rowId}', '{reviewId}', '{customerId}', 1, 1,
                        jsonb_build_object('date', '01 May', 'description', 'Synthetic Readable Now', 'amount', '-100.00'),
                        DATE '2026-05-01', 'Synthetic Readable Now', 'synthetic readable now', -10000,
                        '[]'::jsonb, '[]'::jsonb, NOW(), NOW());
                    INSERT INTO import_commit_receipts (
                        id, customer_id, operation_id, financial_account_id, request_digest, state,
                        statement_import_id, result, created_at, updated_at)
                    VALUES (
                        '{receiptId}', '{customerId}', '{operationId}', '{accountId}', 'legacy-request-digest', 'Committed',
                        '{statementId}', jsonb_build_object('statement_import_id', '{statementId}'), NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal(
                    2L,
                    Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                        $"SELECT COUNT(*) FROM transactions WHERE description_unavailable AND id IN ('{chequeTransactionId}', '{cardTransactionId}')")));
                string reasonsJson = (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT duplicate_reasons::text FROM import_review_rows WHERE row_id = '{rowId}'"))!;
                string candidatesJson = (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT near_candidates::text FROM import_review_rows WHERE row_id = '{rowId}'"))!;
                Assert.Contains("ambiguous_description_match", reasonsJson, StringComparison.Ordinal);
                using JsonDocument candidates = JsonDocument.Parse(candidatesJson);
                Assert.Equal(0, candidates.RootElement.GetArrayLength());
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT near_candidate_total FROM import_review_rows WHERE row_id = '{rowId}'")));
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM import_commit_receipts WHERE id = '{receiptId}' AND state = 'Committed'")));
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM import_review_rows WHERE review_id = '{reviewId}'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task PopulatedPrefix24UpgradePreservesReadableProvenanceAndLegacyUnknownBoundary()
    {
        var schema = "migration_prov_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.AmbiguousDescriptionResolutionEfId);

            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid readableId = Guid.NewGuid();
            Guid unknownId = Guid.NewGuid();
            Guid unavailableId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'prefix24-prov-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Prefix 24',
                        'prefix24-prov-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, occurrence_index, description_unavailable,
                        description_provenance, created_at, updated_at)
                    VALUES
                        ('{readableId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Readable bank text', 'readable bank text', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                         1, 'prov-readable-key', 1, FALSE, 'readable', NOW(), NOW()),
                        ('{unknownId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-02',
                         'Legacy unknown text', 'legacy unknown text', -200.00, '{categoryId}', 'fnb_cheque_pdf',
                         2, 'prov-unknown-key', 1, FALSE, 'unknown', NOW(), NOW()),
                        ('{unavailableId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-03',
                         'Known custom entry', 'known custom entry', -300.00, '{categoryId}', 'fnb_cheque_pdf',
                         3, 'prov-unavailable-key', 1, TRUE, 'unavailable', NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal("false|readable", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT description_unavailable::text || '|' || description_provenance FROM transactions WHERE id = '{readableId}'"))!);
                Assert.Equal("true|unknown", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT description_unavailable::text || '|' || description_provenance FROM transactions WHERE id = '{unknownId}'"))!);
                Assert.Equal("true|unavailable", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT description_unavailable::text || '|' || description_provenance FROM transactions WHERE id = '{unavailableId}'"))!);
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task PopulatedPrefix23UpgradeDoesNotInflateDenseNearCandidatesOrPayload()
    {
        var schema = "migration_dense_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.ImportSourceFilenameEfId);

            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid reviewId = Guid.NewGuid();
            Guid rowId = Guid.NewGuid();
            Guid[] transactionIds = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'prefix23-dense-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Dense legacy',
                        'prefix23-dense-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, occurrence_index, created_at, updated_at)
                    VALUES
                        ('{transactionIds[0]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match one', 'dense match one', -100.00, '{categoryId}', 'fnb_cheque_pdf', 1, 'dense-1', 1, NOW(), NOW()),
                        ('{transactionIds[1]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match two', 'dense match two', -100.00, '{categoryId}', 'fnb_cheque_pdf', 2, 'dense-2', 1, NOW(), NOW()),
                        ('{transactionIds[2]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match three', 'dense match three', -100.00, '{categoryId}', 'fnb_cheque_pdf', 3, 'dense-3', 1, NOW(), NOW()),
                        ('{transactionIds[3]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match four', 'dense match four', -100.00, '{categoryId}', 'fnb_cheque_pdf', 4, 'dense-4', 1, NOW(), NOW()),
                        ('{transactionIds[4]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match five', 'dense match five', -100.00, '{categoryId}', 'fnb_cheque_pdf', 5, 'dense-5', 1, NOW(), NOW()),
                        ('{transactionIds[5]}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                         'Dense match six', 'dense match six', -100.00, '{categoryId}', 'fnb_cheque_pdf', 6, 'dense-6', 1, NOW(), NOW());
                    INSERT INTO import_reviews (
                        id, customer_id, financial_account_id, source_kind, parser_config,
                        start_date, end_date, version, status, expires_at, account_import_version,
                        duplicate_policy_version, statement_fingerprint, summary_hash,
                        total_rows, imported_count, suppressed_count, skipped_count,
                        possible_duplicate_count, exact_override_count, payload_bytes,
                        created_at, updated_at)
                    VALUES (
                        '{reviewId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', jsonb_build_object(),
                        DATE '2026-04-11', DATE '2026-05-11', 1, 'Prepared', NOW() + INTERVAL '1 day', 0,
                        1, 'prefix23-dense-review-fingerprint', 'prefix23-dense-review-hash', 1, 1, 0, 0, 1, 0, 400, NOW(), NOW());
                    INSERT INTO import_review_rows (
                        row_id, review_id, customer_id, source_line, source_row_number,
                        raw_values, transaction_date, description, normalized_description, amount_cents,
                        validation_codes, warnings, duplicate_state, duplicate_reasons, near_candidates, near_candidate_total,
                        created_at, updated_at)
                    VALUES (
                        '{rowId}', '{reviewId}', '{customerId}', 1, 1,
                        jsonb_build_object('date', '01 May', 'description', 'Synthetic Readable Now', 'amount', '-100.00'),
                        DATE '2026-05-01', 'Synthetic Readable Now', 'synthetic readable now', -10000,
                        '[]'::jsonb, '[]'::jsonb, 'none', '["near_match"]'::jsonb,
                        jsonb_build_array(
                            jsonb_build_object('candidateId', '{transactionIds[0]}', 'source', 'existing', 'importId', '{statementId}', 'transactionDate', '2026-05-01', 'amount', '-100.00', 'description', 'Dense match one', 'similarity', 0.1, 'reasons', jsonb_build_array('near_match')),
                            jsonb_build_object('candidateId', '{transactionIds[1]}', 'source', 'existing', 'importId', '{statementId}', 'transactionDate', '2026-05-01', 'amount', '-100.00', 'description', 'Dense match two', 'similarity', 0.1, 'reasons', jsonb_build_array('near_match')),
                            jsonb_build_object('candidateId', '{transactionIds[2]}', 'source', 'existing', 'importId', '{statementId}', 'transactionDate', '2026-05-01', 'amount', '-100.00', 'description', 'Dense match three', 'similarity', 0.1, 'reasons', jsonb_build_array('near_match')),
                            jsonb_build_object('candidateId', '{transactionIds[3]}', 'source', 'existing', 'importId', '{statementId}', 'transactionDate', '2026-05-01', 'amount', '-100.00', 'description', 'Dense match four', 'similarity', 0.1, 'reasons', jsonb_build_array('near_match')),
                            jsonb_build_object('candidateId', '{transactionIds[4]}', 'source', 'existing', 'importId', '{statementId}', 'transactionDate', '2026-05-01', 'amount', '-100.00', 'description', 'Dense match five', 'similarity', 0.1, 'reasons', jsonb_build_array('near_match'))
                        ), 6, NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal(5L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT jsonb_array_length(near_candidates) FROM import_review_rows WHERE row_id = '{rowId}'")));
                Assert.Equal(6L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT near_candidate_total FROM import_review_rows WHERE row_id = '{rowId}'")));
                Assert.Contains("ambiguous_description_match",
                    (string)(await PersistenceTestSupport.ScalarAsync(connection,
                        $"SELECT duplicate_reasons::text FROM import_review_rows WHERE row_id = '{rowId}'"))!,
                    StringComparison.Ordinal);
                Assert.Equal(400L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT payload_bytes FROM import_reviews WHERE id = '{reviewId}'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task OriginalPrefix24UpgradeAddsMissingProvenanceAndPreservesReceipt()
    {
        var schema = "migration_orig24_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.AmbiguousDescriptionResolutionEfId);
            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid transactionId = Guid.NewGuid();
            Guid receiptId = Guid.NewGuid();
            Guid operationId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, """
                    ALTER TABLE transactions DROP COLUMN description_provenance;
                    """);
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'orig24-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Original 24',
                        'orig24-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, occurrence_index, description_unavailable, created_at, updated_at)
                    VALUES (
                        '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                        'Original legacy text', 'original legacy text', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                        1, 'orig24-identity', 1, FALSE, NOW(), NOW());
                    INSERT INTO import_commit_receipts (
                        id, customer_id, operation_id, financial_account_id, request_digest, state,
                        statement_import_id, result, created_at, updated_at)
                    VALUES (
                        '{receiptId}', '{customerId}', '{operationId}', '{accountId}', 'orig24-digest', 'Committed',
                        '{statementId}', jsonb_build_object('statement_import_id', '{statementId}'), NOW(), NOW());
                    """);
                Assert.Equal(0L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    "SELECT COUNT(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'transactions' AND column_name = 'description_provenance'")));
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal("true|unknown", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT description_unavailable::text || '|' || description_provenance FROM transactions WHERE id = '{transactionId}'"))!);
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM import_commit_receipts WHERE id = '{receiptId}' AND state = 'Committed'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }

    [Fact]
    public async Task OriginalPrefix25UpgradeAddsMissingProvenanceAndPreservesReceipt()
    {
        var schema = "migration_orig25_" + Guid.NewGuid().ToString("N");
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string schemaUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, schema);
        await PersistenceTestSupport.CreateSchemaAsync(databaseUrl, schema);
        try
        {
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema);
            await PersistenceTestSupport.RunEfToAsync(ownerUrl, MigrationCatalog.ConservativeFnbAmbiguityUpgradeEfId);
            Guid customerId = Guid.NewGuid();
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid transactionId = Guid.NewGuid();
            Guid receiptId = Guid.NewGuid();
            Guid operationId = Guid.NewGuid();
            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                await PersistenceTestSupport.ExecuteAsync(connection, """
                    ALTER TABLE transactions DROP COLUMN description_provenance;
                    """);
                await PersistenceTestSupport.ExecuteAsync(connection, $"""
                    INSERT INTO customers (id, canonical_email, password_hash, email_verified_at, subscriber_activated_at, created_at, updated_at)
                    VALUES ('{customerId}', 'orig25-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
                    INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                    VALUES ('{accountId}', '{customerId}', 'Cheque', 'ZAR', NOW(), NOW());
                    INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
                    VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
                    INSERT INTO statement_imports (
                        id, customer_id, financial_account_id, source_type, statement_label,
                        statement_fingerprint, start_date, end_date, created_at, updated_at)
                    VALUES (
                        '{statementId}', '{customerId}', '{accountId}', 'fnb_cheque_pdf', 'Original 25',
                        'orig25-fingerprint', DATE '2026-04-11', DATE '2026-05-11', NOW(), NOW());
                    INSERT INTO transactions (
                        id, customer_id, financial_account_id, statement_import_id, transaction_date,
                        description, normalized_description, amount, category_id, source_type,
                        source_row_number, identity_key, occurrence_index, description_unavailable, created_at, updated_at)
                    VALUES (
                        '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-05-01',
                        'Original legacy text', 'original legacy text', -100.00, '{categoryId}', 'fnb_cheque_pdf',
                        1, 'orig25-identity', 1, TRUE, NOW(), NOW());
                    INSERT INTO import_commit_receipts (
                        id, customer_id, operation_id, financial_account_id, request_digest, state,
                        statement_import_id, result, created_at, updated_at)
                    VALUES (
                        '{receiptId}', '{customerId}', '{operationId}', '{accountId}', 'orig25-digest', 'Committed',
                        '{statementId}', jsonb_build_object('statement_import_id', '{statementId}'), NOW(), NOW());
                    """);
            }

            await PersistenceTestSupport.RunCoordinatorAsync(schemaUrl);

            await using (NpgsqlConnection connection = await PersistenceTestSupport.OpenSchemaConnectionAsync(schemaUrl))
            {
                Assert.Equal("true|unknown", (string)(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT description_unavailable::text || '|' || description_provenance FROM transactions WHERE id = '{transactionId}'"))!);
                Assert.Equal(1L, Convert.ToInt64(await PersistenceTestSupport.ScalarAsync(connection,
                    $"SELECT COUNT(*) FROM import_commit_receipts WHERE id = '{receiptId}' AND state = 'Committed'")));
            }
        }
        finally
        {
            await PersistenceTestSupport.DropSchemaAsync(databaseUrl, schema);
        }
    }
}
