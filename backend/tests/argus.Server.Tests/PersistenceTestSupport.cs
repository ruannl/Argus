using argus.Server.Data;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Test-only persistence wiring. Raw Npgsql stays here for schema setup,
/// fixture creation and independent observation; production code no longer
/// executes commands through it.
/// </summary>
public static class PersistenceTestSupport
{
    public static string SchemaUrl(string databaseUrl, string schema)
    {
        UriBuilder url = new(databaseUrl);
        if (url.Path == "/argus_test" && schema != "public")
        {
            url.Path = DatabaseRoleFixture.ValidateSchemaIdentifier(schema);
        }
        string query = url.Query.TrimStart('?');
        url.Query = (query.Length > 0 ? query + "&" : "") + "search_path=" + Uri.EscapeDataString(schema);

        return url.Uri.ToString();
    }

    public static async Task CreateDedicatedDatabaseAsync(string databaseUrl,
                                                          string schema,
                                                          CancellationToken cancellationToken = default,
                                                          bool usePublicSchema = false)
    {
        await DatabaseRoleFixture.EnsureAsync(databaseUrl, cancellationToken);
        string identifier = DatabaseRoleFixture.ValidateSchemaIdentifier(schema);
        await using NpgsqlConnection launcher = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl, cancellationToken);
        await ExecuteAsync(launcher, $"CREATE DATABASE {identifier}", cancellationToken);
        try
        {
            await using NpgsqlConnection connection = await OpenSchemaConnectionAsync(SchemaUrl(databaseUrl, schema), cancellationToken);
            const string identity = "SELECT system_identifier || ':' || current_setting('cluster_name') FROM pg_catalog.pg_control_system()";
            Assert.Equal(await ScalarAsync(launcher, identity, cancellationToken), await ScalarAsync(connection, identity, cancellationToken));
            Assert.Equal(identifier, await ScalarAsync(connection, "SELECT pg_catalog.current_database()", cancellationToken));
            string applicationSchema = usePublicSchema ? "public" : identifier;
            string prepareSchema = usePublicSchema ? "REVOKE CREATE ON SCHEMA public FROM PUBLIC;" : $"CREATE SCHEMA {identifier};";
            await ExecuteAsync(connection, $"""
                {prepareSchema}
                GRANT USAGE, CREATE ON SCHEMA {applicationSchema} TO {DatabaseIsolationContract.OwnerRole};
                GRANT USAGE ON SCHEMA {applicationSchema} TO {DatabaseIsolationContract.RuntimeRole};
                """, cancellationToken);
        }
        catch
        {
            await ExecuteAsync(launcher, $"DROP DATABASE {identifier} WITH (FORCE)", CancellationToken.None);
            throw;
        }
    }

    public static async Task DropDedicatedDatabaseAsync(string databaseUrl, string schema, CancellationToken cancellationToken = default)
    {
        string identifier = DatabaseRoleFixture.ValidateSchemaIdentifier(schema);
        await using NpgsqlConnection launcher = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl, cancellationToken);
        ClearPool(SchemaUrl(databaseUrl, schema));
        ClearPool(DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema));
        ClearPool(DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, schema));
        await ExecuteAsync(launcher, $"DROP DATABASE {identifier} WITH (FORCE)", cancellationToken);
    }

    public static async Task DropSchemaAsync(string databaseUrl, string schema, CancellationToken cancellationToken = default)
    {
        string identifier = DatabaseRoleFixture.ValidateSchemaIdentifier(schema);
        await using NpgsqlConnection launcher = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl, cancellationToken);
        await ExecuteAsync(launcher, $"DROP SCHEMA IF EXISTS {identifier} CASCADE", cancellationToken);
    }

    private static void ClearPool(string url) =>
        NpgsqlConnection.ClearPool(new NpgsqlConnection(PersistenceOptions.BuildConnectionString(url)));

    public static async Task ApplyLegacyAsync(NpgsqlConnection connection,
                                              int migrationCount,
                                              bool canonicalMarkerPresent = false,
                                              CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                name TEXT PRIMARY KEY,
                applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE IF NOT EXISTS data_migrations (
                name TEXT PRIMARY KEY,
                applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """, cancellationToken);

        for (int index = 0; index < migrationCount; index++)
        {
            string legacyName = LegacyMigrationFixtures.LegacyNames[index];
            await ExecuteAsync(connection, GetLegacySql(index), cancellationToken);
            await using var record = connection.CreateCommand();
            record.CommandText = "INSERT INTO schema_migrations (name) VALUES (@name)";
            record.Parameters.AddWithValue("name", legacyName);
            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        if (canonicalMarkerPresent)
        {
            await ExecuteAsync(
                connection,
                $"INSERT INTO data_migrations (name) VALUES ('{LegacyMigrationFixtures.CanonicalBackfillMarker}')",
                cancellationToken);
        }
    }

    public static async Task PreparePublicDatabaseAsync(string databaseUrl, CancellationToken cancellationToken = default)
    {
        await DatabaseRoleFixture.EnsureAsync(databaseUrl, cancellationToken);
        await using NpgsqlConnection connection = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl, cancellationToken);
        await ExecuteAsync(connection, $"""
            GRANT USAGE, CREATE ON SCHEMA public TO {DatabaseIsolationContract.OwnerRole};
            GRANT USAGE ON SCHEMA public TO {DatabaseIsolationContract.RuntimeRole};
            REVOKE CREATE ON SCHEMA public FROM PUBLIC;
            """, cancellationToken);
        string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, "public");
        await new InitializationCoordinator(ownerUrl, NoopInitializationFaultInjector.Instance).InitializeAsync(cancellationToken);
    }

    public static Task RunCoordinatorAsync(string schemaUrl,
                                           IInitializationFaultInjector? faultInjector = null,
                                           CancellationToken cancellationToken = default) =>
        new InitializationCoordinator(
            DatabaseRoleFixture.OwnerUrl(DatabaseRoleFixture.MigratorUrl(schemaUrl)),
            faultInjector ?? NoopInitializationFaultInjector.Instance).InitializeAsync(cancellationToken);

    public static async Task<NpgsqlConnection> OpenSchemaConnectionAsync(string schemaUrl,
                                                                         CancellationToken cancellationToken = default)
    {
        var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(schemaUrl));
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    public static async Task ExecuteAsync(NpgsqlConnection connection,
                                          string sql,
                                          CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<object?> ScalarAsync(NpgsqlConnection connection,
                                                  string sql,
                                                  CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return await command.ExecuteScalarAsync(cancellationToken);
    }

    public static async Task SeedRepresentativeRowsAsync(string schemaUrl,
                                                        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSchemaConnectionAsync(schemaUrl, cancellationToken);
        Guid customerId = Guid.NewGuid();
        Guid accountId = Guid.NewGuid();
        Guid categoryId = Guid.NewGuid();
        Guid statementId = Guid.NewGuid();
        Guid transactionId = Guid.NewGuid();
        await ExecuteAsync(connection, $"""
            INSERT INTO customers (id, canonical_email, password_hash, email_verified_at,
                                   subscriber_activated_at, created_at, updated_at)
            VALUES ('{customerId}', 'preserved-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW(), NOW(), NOW());
            INSERT INTO financial_accounts (id, customer_id, display_name, institution, currency, created_at, updated_at)
            VALUES ('{accountId}', '{customerId}', 'Preserved account', 'FNB', 'ZAR', NOW(), NOW());
            INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
            VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'fnb_csv', 'Preserved statement',
                'preserved-fingerprint', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, created_at, updated_at)
            VALUES (
                '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-05',
                'Preserved row', 'preserved row', -12.34, '{categoryId}', 'fnb_csv',
                1, 'preserved-key', NOW(), NOW());
            """, cancellationToken);
    }

    public static async Task SeedLegacy0005RowsAsync(string schemaUrl,
                                                     CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSchemaConnectionAsync(schemaUrl, cancellationToken);
        Guid customerId = Guid.NewGuid();
        Guid accountId = Guid.NewGuid();
        Guid categoryId = Guid.NewGuid();
        Guid statementId = Guid.NewGuid();
        Guid transactionId = Guid.NewGuid();
        await ExecuteAsync(connection, $"""
            INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
            VALUES ('{customerId}', 'legacy-preserved-{Guid.NewGuid():N}@example.test', 'hash', NOW(), NOW());
            INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
            VALUES ('{accountId}', '{customerId}', 'Legacy account', 'ZAR', NOW(), NOW());
            INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, is_system, is_default, created_at, updated_at)
            VALUES ('{categoryId}', '{customerId}', 'Groceries', 'groceries', 'Expense', FALSE, FALSE, NOW(), NOW());
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'fnb_csv', 'Legacy statement',
                'legacy-preserved-fingerprint', DATE '2025-01-01', DATE '2025-01-31', NOW(), NOW());
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, created_at, updated_at)
            VALUES (
                '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-05',
                'Legacy preserved row', 'legacy preserved row', -12.34, '{categoryId}', 'fnb_csv',
                1, 'legacy-preserved-key', NOW(), NOW());
            """, cancellationToken);
    }

    public static async Task<IReadOnlyList<string>> ReadDataDigestsAsync(string schemaUrl,
                                                                         CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSchemaConnectionAsync(schemaUrl, cancellationToken);
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT table_name
                FROM information_schema.tables
                WHERE table_schema = current_schema()
                  AND table_type = 'BASE TABLE'
                ORDER BY table_name
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var digests = new List<string>();
        foreach (string table in tables)
        {
            object? value = await ScalarAsync(connection,
                $"SELECT COALESCE(md5(string_agg(to_jsonb(t)::text, '' ORDER BY to_jsonb(t)::text)), 'EMPTY') FROM \"{table}\" t",
                cancellationToken);
            digests.Add($"{table}|{Convert.ToString(value)}");
        }

        return digests;
    }

    private static string GetLegacySql(int index) => index switch
    {
        0 => LegacyMigrationFixtures.M0001CustomerAccounts,
        1 => LegacyMigrationFixtures.M0002EmailVerificationTokens,
        2 => LegacyMigrationFixtures.M0003PasswordResetTokens,
        3 => LegacyMigrationFixtures.M0004FailedLoginLockout,
        4 => LegacyMigrationFixtures.M0005FinanceFoundation,
        5 => LegacyMigrationFixtures.M0006StatementImport,
        6 => LegacyMigrationFixtures.M0007TransactionWorkspace,
        7 => LegacyMigrationFixtures.M0008SuggestionLearning,
        8 => LegacyMigrationFixtures.M0009ReviewCategorySuggestion,
        9 => LegacyMigrationFixtures.M0010TransactionCategoryConfirmation,
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };
}

public sealed class BarrierInitializationFaultInjector : IInitializationFaultInjector
{
    public enum BarrierPoint
    {
        AfterLockAcquireAttempt,
        AfterMigrationCommit,
        BeforeBaselineCommit,
    }

    private readonly BarrierPoint _point;
    private readonly int _commitOrdinal;

    public BarrierInitializationFaultInjector(BarrierPoint point, int commitOrdinal = 1)
    {
        _point = point;
        _commitOrdinal = commitOrdinal;
    }

    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int? BackendPid { get; private set; }

    public Task AfterLockAcquireAttemptAsync(bool acquired, CancellationToken cancellationToken) =>
        _point == BarrierPoint.AfterLockAcquireAttempt && acquired
            ? PauseAsync(cancellationToken)
            : Task.CompletedTask;

    public Task AfterLeaseAcquiredAsync(int backendPid, CancellationToken cancellationToken)
    {
        BackendPid = backendPid;

        return Task.CompletedTask;
    }

    public Task BeforeUnlockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterMigrationCommitAsync(int commitOrdinal, CancellationToken cancellationToken) =>
        _point == BarrierPoint.AfterMigrationCommit && commitOrdinal == _commitOrdinal
            ? PauseAsync(cancellationToken)
            : Task.CompletedTask;

    public Task BeforeBaselineCommitAsync(CancellationToken cancellationToken) =>
        _point == BarrierPoint.BeforeBaselineCommit ? PauseAsync(cancellationToken) : Task.CompletedTask;

    private async Task PauseAsync(CancellationToken cancellationToken)
    {
        Reached.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
    }
}


public sealed class FaultingInitializationFaultInjector : IInitializationFaultInjector
{
    public enum FaultPoint
    {
        AfterLockAcquireAttempt,
        BeforeUnlock,
    }

    private readonly FaultPoint _point;

    public FaultingInitializationFaultInjector(FaultPoint point)
    {
        _point = point;
    }

    public Task AfterLockAcquireAttemptAsync(bool acquired, CancellationToken cancellationToken) =>
        _point == FaultPoint.AfterLockAcquireAttempt
            ? Task.FromException(new InvalidOperationException("injected ambiguous lock acquisition"))
            : Task.CompletedTask;

    public Task AfterLeaseAcquiredAsync(int backendPid, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeUnlockAsync(CancellationToken cancellationToken) =>
        _point == FaultPoint.BeforeUnlock
            ? Task.FromException(new InvalidOperationException("injected ambiguous unlock"))
            : Task.CompletedTask;

    public Task AfterMigrationCommitAsync(int commitOrdinal, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeBaselineCommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}


public sealed class CountingInitializationFaultInjector : IInitializationFaultInjector
{
    private int _attempts;

    public TaskCompletionSource FirstFailedAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int? BackendPid { get; private set; }

    public int Attempts => Volatile.Read(ref _attempts);

    public Task AfterLockAcquireAttemptAsync(bool acquired, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);
        if (!acquired)
        {
            FirstFailedAttempt.TrySetResult();
        }

        return Task.CompletedTask;
    }

    public Task AfterLeaseAcquiredAsync(int backendPid, CancellationToken cancellationToken)
    {
        BackendPid = backendPid;

        return Task.CompletedTask;
    }

    public Task BeforeUnlockAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterMigrationCommitAsync(int commitOrdinal, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task BeforeBaselineCommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
