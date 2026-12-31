using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using argus.Server.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Process-level evidence: the actual bootstrap runs twice on a synthetic
/// installation, then the ordinary restricted-role host starts with cleanup
/// enabled. This is deliberately not a fake-seam or KitFactory test.
/// </summary>
public sealed class BootstrapHostIntegrationTests
{
    private const string DevDatabase = "argus_bootstrap_t10";
    private const int HostPort = 3299;

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task BootstrapRefusesConflictingRoleAuthorityWithoutWrites(bool skipSeed, bool extraMembership)
    {
        if (Environment.GetEnvironmentVariable("ARGUS_BOOTSTRAP_HOST_INTEGRATION") != "1")
        {
            Console.WriteLine("NOT RUN: bootstrap role refusal requires the verified staged launcher.");
            return;
        }

        const string database = "argus_bootstrap_bad_role";
        string clusterUrl = TestEnvironment.RequireTestDatabaseUrl();
        string targetUrl = ReplaceDatabase(clusterUrl, database);
        await DatabaseRoleFixture.EnsureAsync(clusterUrl);
        await using NpgsqlConnection cluster = await DisposableTestCluster.OpenVerifiedAdminAsync(clusterUrl);
        await PersistenceTestSupport.ExecuteAsync(cluster, $"CREATE DATABASE {database} TEMPLATE template0");
        string install = CreateInstallation();
        try
        {
            string grant = extraMembership ? "GRANT pg_read_all_data TO argus_runtime" : $"GRANT CREATE ON DATABASE {database} TO argus_runtime";
            await PersistenceTestSupport.ExecuteAsync(cluster, grant);
            NpgsqlConnectionStringBuilder target = DisposableTestCluster.ValidateTarget(
                clusterUrl, Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_ID"), Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME"));
            target.Database = database;
            target.Pooling = false;
            async Task<string> SnapshotAsync()
            {
                await using NpgsqlConnection connection = new(target.ConnectionString);
                await connection.OpenAsync();
                const string identity = "SELECT system_identifier || ':' || current_setting('cluster_name') FROM pg_catalog.pg_control_system()";
                Assert.Equal(await PersistenceTestSupport.ScalarAsync(cluster, identity), await PersistenceTestSupport.ScalarAsync(connection, identity));
                Assert.Equal(database, await PersistenceTestSupport.ScalarAsync(connection, "SELECT current_database()"));

                return Assert.IsType<string>(await PersistenceTestSupport.ScalarAsync(connection, """
                    SELECT jsonb_build_array(
                        (SELECT to_jsonb(d) FROM pg_database d WHERE datname = current_database()),
                        (SELECT to_jsonb(n) FROM pg_namespace n WHERE nspname = 'public'),
                        (SELECT jsonb_agg(to_jsonb(r) - 'rolpassword' ORDER BY rolname)
                         FROM pg_roles r WHERE rolname IN ('argus_owner', 'argus_migrator', 'argus_runtime')),
                        (SELECT jsonb_agg(to_jsonb(m) ORDER BY roleid, member, grantor) FROM pg_auth_members m),
                        (SELECT jsonb_agg(to_jsonb(c) ORDER BY relname) FROM pg_class c WHERE relnamespace = 'public'::regnamespace)
                    )::text
                    """));
            }

            string before = await SnapshotAsync();
            Dictionary<string, string?> environment = BaseEnvironment();
            environment["ARGUS_DATABASE_URL"] = targetUrl;
            environment["ARGUS_DOCKER_CONTAINER"] = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME");
            environment["ARGUS_RUNTIME_PASSWORD"] = DatabaseRoleFixture.RuntimePassword;
            environment["ARGUS_MIGRATOR_PASSWORD"] = DatabaseRoleFixture.MigratorPassword;
            const string invoke = """
                import { runBootstrap } from './scripts/bootstrap-dev.mjs';
                process.exitCode = runBootstrap({ skipSeed: process.argv[1] === 'true' }).ok ? 0 : 1;
                """;
            ProcessResult result = await RunAsync("node", ["--input-type=module", "-e", invoke, skipSeed ? "true" : "false"],
                install, environment, TimeSpan.FromMinutes(3), redact: true);
            Assert.True(before == await SnapshotAsync(), "bootstrap changed roles, membership, grants, or catalog before refusal");
            Assert.False(File.Exists(Path.Combine(install, "backend", ".env")));
            Assert.False(File.Exists(Path.Combine(install, "backend", ".env.maintenance")));
            Assert.False(File.Exists(Path.Combine(install, "frontend", ".env")));
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("database roles, memberships, or privileges do not match", result.Combined, StringComparison.Ordinal);
        }
        finally
        {
            if (extraMembership)
            {
                await PersistenceTestSupport.ExecuteAsync(cluster, "REVOKE pg_read_all_data FROM argus_runtime");
            }
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(clusterUrl, database);
            Directory.Delete(install, recursive: true);
        }
    }

    [Fact]
    public async Task BootstrapTwiceThenRestrictedHostProvesPreparationAndInitialCleanup()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("ARGUS_BOOTSTRAP_HOST_INTEGRATION"), "1", StringComparison.Ordinal))
        {
            Console.WriteLine(
                "NOT RUN: set ARGUS_BOOTSTRAP_HOST_INTEGRATION=1 on the disposable-cluster test launcher.");
            return;
        }

        string testAdminUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(testAdminUrl);
        string devAdminUrl = ReplaceDatabase(testAdminUrl, DevDatabase);
        string install = CreateInstallation();
        string? hostFailure = null;
        try
        {
            var bootstrapEnvironment = BaseEnvironment();
            bootstrapEnvironment["ARGUS_DATABASE_URL"] = devAdminUrl;
            // Require the exact container identity already verified by the
            // launcher; never use the default development Docker container.
            bootstrapEnvironment["ARGUS_DOCKER_CONTAINER"] = Environment.GetEnvironmentVariable("ARGUS_TEST_CLUSTER_NAME")!;
            bootstrapEnvironment["ARGUS_RUNTIME_PASSWORD"] = DatabaseRoleFixture.RuntimePassword;
            bootstrapEnvironment["ARGUS_MIGRATOR_PASSWORD"] = DatabaseRoleFixture.MigratorPassword;
            bootstrapEnvironment["ARGUS_SEED_DEV_PASSWORD"] = "bootstrap-dev-pin";
            bootstrapEnvironment["ARGUS_SEED_USER_PASSWORD"] = "bootstrap-user-pin";

            ProcessResult first = await RunAsync("node", ["scripts/bootstrap-dev.mjs"], install, bootstrapEnvironment, TimeSpan.FromMinutes(3), redact: true);
            Assert.True(first.ExitCode == 0, "first bootstrap failed: " + Redact(first.Combined));

            string backendEnv = File.ReadAllText(Path.Combine(install, "backend", ".env"));
            Assert.Contains("ARGUS_DATABASE_URL=postgres://argus_runtime:", backendEnv, StringComparison.Ordinal);
            Assert.DoesNotContain("ARGUS_TEST_DATABASE_URL", backendEnv, StringComparison.Ordinal);
            Assert.DoesNotContain("ARGUS_MAINTENANCE_DATABASE_URL", backendEnv, StringComparison.Ordinal);
            Assert.DoesNotContain("ARGUS_ADMIN_DATABASE_URL", backendEnv, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(install, "backend", ".env.test")));
            string maintenanceEnv = File.ReadAllText(Path.Combine(install, "backend", ".env.maintenance"));
            Assert.Contains("ARGUS_DATABASE_URL=postgres://argus_migrator:", maintenanceEnv, StringComparison.Ordinal);

            Assert.Equal(2L, await CountAsync(devAdminUrl, "SELECT COUNT(*) FROM customers WHERE canonical_email IN ('dev@example.test', 'user@example.test')"));
            Assert.Equal((long)MigrationCatalog.EfIds.Count, await CountAsync(devAdminUrl, "SELECT COUNT(*) FROM \"__EFMigrationsHistory\""));
            Assert.Equal(2L, await CountAsync(devAdminUrl, "SELECT COUNT(*) FROM pg_policies WHERE schemaname = 'public' AND tablename = 'financial_accounts'"));

            Guid customerId = Guid.Parse(await ScalarAsync(devAdminUrl, "SELECT id FROM customers WHERE canonical_email = 'dev@example.test'"));
            Guid accountId = Guid.NewGuid();
            Guid categoryId = Guid.NewGuid();
            Guid groupId = Guid.NewGuid();
            Guid statementId = Guid.NewGuid();
            Guid goalId = Guid.NewGuid();
            Guid reviewId = Guid.NewGuid();
            Guid operationId = Guid.NewGuid();
            await ExecuteAsync(devAdminUrl, $"""
                INSERT INTO financial_accounts (id, customer_id, display_name, currency, created_at, updated_at)
                VALUES ('{accountId}', '{customerId}', 'Host cleanup account', 'ZAR', NOW(), NOW());
                INSERT INTO categories (id, customer_id, display_name, normalized_name, kind, created_at, updated_at)
                VALUES ('{categoryId}', '{customerId}', 'Custom bootstrap category', 'custom bootstrap category', 'Expense', NOW(), NOW());
                INSERT INTO category_groups (id, customer_id, display_name, normalized_name, created_at, updated_at)
                VALUES ('{groupId}', '{customerId}', 'Custom bootstrap group', 'custom bootstrap group', NOW(), NOW());
                INSERT INTO category_group_memberships (customer_id, category_id, category_kind, group_id, updated_at)
                VALUES ('{customerId}', '{categoryId}', 'Expense', '{groupId}', NOW());
                INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, total_rows, imported_count, created_at, updated_at)
                VALUES ('{statementId}', '{customerId}', '{accountId}', 'generic_csv', 'Retained statement', 'bootstrap-statement', DATE '2025-01-01', DATE '2025-01-31', 1, 1, NOW(), NOW());
                INSERT INTO transactions (id, customer_id, financial_account_id, statement_import_id, transaction_date, description, normalized_description, amount, category_id, source_type, identity_key, created_at, updated_at)
                VALUES (gen_random_uuid(), '{customerId}', '{accountId}', '{statementId}', DATE '2025-01-10', 'Retained purchase', 'retained purchase', -12.34, '{categoryId}', 'generic_csv', 'bootstrap-purchase', NOW(), NOW());
                INSERT INTO import_commit_receipts (id, customer_id, operation_id, financial_account_id, request_digest, state, statement_import_id, result, created_at, updated_at)
                VALUES (gen_random_uuid(), '{customerId}', gen_random_uuid(), '{accountId}', 'bootstrap-digest', 'Committed', '{statementId}', jsonb_build_object('imported', 1), NOW(), NOW());
                INSERT INTO savings_goals (id, customer_id, goal_kind, name, target_amount, is_archived, version, created_at, updated_at)
                VALUES ('{goalId}', '{customerId}', 'reserve', 'Retained reserve', 400.00, FALSE, 1, NOW(), NOW());
                INSERT INTO savings_goal_entries (id, customer_id, goal_id, kind, amount, occurred_on, recorded_at)
                VALUES (gen_random_uuid(), '{customerId}', '{goalId}', 'contribution', 123.45, DATE '2025-01-10', NOW());
                INSERT INTO import_reviews (id, customer_id, financial_account_id, source_kind, parser_config, currency, start_date, end_date, version, status, expires_at, account_import_version, duplicate_policy_version, statement_fingerprint, summary_hash, total_rows, imported_count, suppressed_count, skipped_count, possible_duplicate_count, exact_override_count, statement_override, statement_override_count, payload_bytes, created_at, updated_at)
                VALUES ('{reviewId}', '{customerId}', '{accountId}', 'generic_csv', jsonb_build_object(), 'ZAR', DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() - INTERVAL '1 hour', 0, 1, 'host-fp', 'host-hash', 0, 0, 0, 0, 0, 0, FALSE, 0, 0, NOW(), NOW());
                INSERT INTO transaction_operations (customer_id, operation_id, status, selection_mode, request_digest, confirmation_hash, action, target_stamps, selected_count, changed_count, unchanged_count, captured_at, expires_at, created_at, updated_at)
                VALUES ('{customerId}', '{operationId}', 'Prepared', 'explicit', 'host-request', 'host-confirmation', jsonb_build_object('kind', 'probe'), jsonb_build_object(), 0, 0, 0, NOW() - INTERVAL '2 hours', NOW() - INTERVAL '1 hour', NOW(), NOW());
                """);

            string frontendEnv = File.ReadAllText(Path.Combine(install, "frontend", ".env"));
            string fingerprint = await BusinessFingerprintAsync(devAdminUrl);
            ProcessResult second = await RunAsync("node", ["scripts/bootstrap-dev.mjs"], install, bootstrapEnvironment, TimeSpan.FromMinutes(3), redact: true);
            Assert.True(second.ExitCode == 0, "second bootstrap failed: " + Redact(second.Combined));
            Assert.True(fingerprint == await BusinessFingerprintAsync(devAdminUrl), "bootstrap changed persisted business records");
            Assert.True(backendEnv == File.ReadAllText(Path.Combine(install, "backend", ".env")), "bootstrap changed runtime settings");
            Assert.True(maintenanceEnv == File.ReadAllText(Path.Combine(install, "backend", ".env.maintenance")), "bootstrap changed maintenance settings");
            Assert.True(frontendEnv == File.ReadAllText(Path.Combine(install, "frontend", ".env")), "bootstrap changed frontend settings");

            var hostEnvironment = BaseEnvironment();
            hostEnvironment["ARGUS_PORT"] = HostPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            hostEnvironment["ARGUS_HOST"] = "127.0.0.1";
            hostEnvironment["ARGUS_LOG_LEVEL"] = "warn";
            using var host = StartHost(install, hostEnvironment);
            try
            {
                await WaitForHostAsync(TimeSpan.FromSeconds(60));
                string apiSecret = ReadSetting(backendEnv, "ARGUS_API_SECRET");
                await VerifyLoginAsync(apiSecret, "dev@example.test", bootstrapEnvironment["ARGUS_SEED_DEV_PASSWORD"]!);
                await VerifyLoginAsync(apiSecret, "user@example.test", bootstrapEnvironment["ARGUS_SEED_USER_PASSWORD"]!);
                await WaitUntilAsync(
                    () => ScalarAsync(devAdminUrl, $"SELECT status FROM import_reviews WHERE id = '{reviewId}'"),
                    value => string.Equals(value, "Expired", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30));
                await WaitUntilAsync(
                    () => ScalarAsync(devAdminUrl, $"SELECT status FROM transaction_operations WHERE customer_id = '{customerId}' AND operation_id = '{operationId}'"),
                    value => string.Equals(value, "Expired", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(30));
            }
            catch (Exception exception)
            {
                hostFailure = exception.GetType().Name;
                throw;
            }
            finally
            {
                Kill(host);
            }

            await ExecuteAsync(devAdminUrl, "ALTER TABLE import_reviews DISABLE ROW LEVEL SECURITY");
            Guid blockedReviewId = Guid.NewGuid();
            await ExecuteAsync(devAdminUrl, $"""
                INSERT INTO import_reviews (id, customer_id, financial_account_id, source_kind, parser_config, currency, start_date, end_date, version, status, expires_at, account_import_version, duplicate_policy_version, statement_fingerprint, summary_hash, total_rows, imported_count, suppressed_count, skipped_count, possible_duplicate_count, exact_override_count, statement_override, statement_override_count, payload_bytes, created_at, updated_at)
                VALUES ('{blockedReviewId}', '{customerId}', '{accountId}', 'generic_csv', jsonb_build_object(), 'ZAR', DATE '2025-01-01', DATE '2025-01-31', 1, 'Prepared', NOW() - INTERVAL '1 hour', 0, 1, 'blocked-fp', 'blocked-hash', 0, 0, 0, 0, 0, 0, FALSE, 0, 0, NOW(), NOW());
                """);

            ProcessResult blockedStart = await RunAsync(
                "dotnet", ["run", "--no-build"], Path.Combine(install, "backend"), hostEnvironment, TimeSpan.FromSeconds(60), redact: true);
            Assert.NotEqual(0, blockedStart.ExitCode);
            Assert.Equal("Prepared", await ScalarAsync(devAdminUrl, $"SELECT status FROM import_reviews WHERE id = '{blockedReviewId}'"));

            await ExecuteAsync(devAdminUrl, "ALTER TABLE import_reviews ENABLE ROW LEVEL SECURITY; ALTER TABLE import_reviews FORCE ROW LEVEL SECURITY");
        }
        finally
        {
            if (Directory.Exists(install))
            {
                Directory.Delete(install, recursive: true);
            }
        }

        Assert.Null(hostFailure);
        Console.WriteLine(
            "BOOTSTRAP_HOST_INTEGRATION stages=bootstrap-first,bootstrap-second,restricted-host,cleanup result=passed");
    }

    [Fact]
    public async Task SeedFailureRollsBackTheFirstAccountAndDefaultsAndRetryCompletesThem()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        string database = "seed_retry_" + Guid.NewGuid().ToString("N");
        string adminUrl = PersistenceTestSupport.SchemaUrl(databaseUrl, database);
        await PersistenceTestSupport.CreateDedicatedDatabaseAsync(databaseUrl, database);
        TextWriter output = Console.Out;
        try
        {
            Console.SetOut(TextWriter.Null);
            await PersistenceTestSupport.RunCoordinatorAsync(adminUrl);
            string ownerUrl = DatabaseRoleFixture.MigrationSchemaUrl(databaseUrl, database);
            await ExecuteAsync(adminUrl, "ALTER TABLE customers ADD CONSTRAINT seed_test_second_account CHECK (canonical_email <> 'user@example.test')");
            PostgresException refusal = await Assert.ThrowsAsync<PostgresException>(() =>
                Seed.RunAsync(ownerUrl, "seed-test-first", "seed-test-second", NullLogger.Instance));
            Assert.Equal("seed_test_second_account", refusal.ConstraintName);
            foreach (string table in new[] { "customers", "categories", "category_groups", "category_group_memberships", "category_group_state" })
            {
                Assert.Equal(0L, await CountAsync(adminUrl, $"SELECT count(*) FROM {table}"));
            }

            await ExecuteAsync(adminUrl, "ALTER TABLE customers DROP CONSTRAINT seed_test_second_account");
            await Seed.RunAsync(ownerUrl, "seed-test-first", "seed-test-second", NullLogger.Instance);
            Assert.Equal(2L, await CountAsync(adminUrl, "SELECT count(*) FROM customers"));
            Assert.Equal(76L, await CountAsync(adminUrl, "SELECT count(*) FROM categories"));
            string prior = await BusinessFingerprintAsync(adminUrl);
            await Seed.RunAsync(ownerUrl, "different-test-first", "different-test-second", NullLogger.Instance);
            Assert.True(prior == await BusinessFingerprintAsync(adminUrl), "retry duplicated or rewrote existing seed data");
        }
        finally
        {
            Console.SetOut(output);
            await PersistenceTestSupport.DropDedicatedDatabaseAsync(databaseUrl, database);
        }
    }

    private static string ReadSetting(string contents, string key) =>
        contents.Split('\n').Single(line => line.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..].TrimEnd('\r');

    private static async Task VerifyLoginAsync(string apiSecret, string email, string password)
    {
        using HttpClient client = new();
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://127.0.0.1:{HostPort}/v1/login");
        request.Headers.Add(Brand.ApplicationSecretHeader, apiSecret);
        request.Content = JsonContent.Create(new { email, password });
        using HttpResponseMessage response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<string> BusinessFingerprintAsync(string adminUrl)
    {
        string[] tables = ["customers", "categories", "category_groups", "category_group_memberships", "category_group_state",
            "financial_accounts", "statement_imports", "transactions", "import_commit_receipts", "savings_goals", "savings_goal_entries"];
        string[] parts = await Task.WhenAll(tables.Select(table => ScalarAsync(adminUrl,
            $"SELECT coalesce(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t))::text, '[]') FROM {table} t")));

        return string.Join('\n', parts);
    }

    private static string CreateInstallation()
    {
        string baseDirectory = Environment.GetEnvironmentVariable("ARGUS_TEST_INSTALL_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "argus-t10");
        string install = Path.Combine(baseDirectory, "install-" + Guid.NewGuid().ToString("N"));
        string repository = RepositoryRoot();
        CopyDirectory(Path.Combine(repository, "backend"), Path.Combine(install, "backend"));
        CopyDirectory(Path.Combine(repository, "scripts"), Path.Combine(install, "scripts"));
        Directory.CreateDirectory(Path.Combine(install, "frontend"));
        return install;
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "backend", "argus.Server.csproj")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("repository root could not be located");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            string name = Path.GetFileName(file);
            if (name.Equals(".env", StringComparison.Ordinal) || name.StartsWith(".env.", StringComparison.Ordinal))
            {
                continue;
            }
            File.Copy(file, Path.Combine(destination, name), overwrite: true);
        }
        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            string name = Path.GetFileName(directory);
            if (name is "bin" or "obj" or "tests" or "TestResults")
            {
                continue;
            }
            CopyDirectory(directory, Path.Combine(destination, name));
        }
    }

    private static Dictionary<string, string?> BaseEnvironment()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string key in new[]
                 {
                     "PATH", "HOME", "USER", "TMPDIR", "TEMP", "TMP", "LANG", "LC_ALL",
                     "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "DOTNET_NOLOGO",
                     "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_USE_POLLING_FILE_WATCHER",
                 })
        {
            environment[key] = Environment.GetEnvironmentVariable(key);
        }

        return environment;
    }

    private static Process StartHost(string install, Dictionary<string, string?> environment)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.Combine(install, "backend"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.Environment.Clear();
        foreach ((string key, string? value) in environment)
        {
            if (value is not null)
            {
                startInfo.Environment[key] = value;
            }
        }
        startInfo.ArgumentList.Add("run");

        Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("host process did not start");
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();

        return process;
    }

    private static async Task WaitForHostAsync(TimeSpan timeout)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var cancellation = new CancellationTokenSource(timeout);
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{HostPort}/v1/me", cancellation.Token);
                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(250, cancellation.Token);
            }
            catch (TaskCanceledException) when (!cancellation.IsCancellationRequested)
            {
                await Task.Delay(250, cancellation.Token);
            }
        }

        throw new TimeoutException("restricted host did not start listening");
    }

    private static async Task WaitUntilAsync(Func<Task<string>> read, Func<string, bool> predicate, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (!cancellation.IsCancellationRequested)
        {
            if (predicate(await read()))
            {
                return;
            }

            await Task.Delay(250, cancellation.Token);
        }

        throw new TimeoutException("expected database state was not reached");
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task<ProcessResult> RunAsync(string fileName,
                                                      string[] arguments,
                                                      string workingDirectory,
                                                      Dictionary<string, string?> environment,
                                                      TimeSpan timeout,
                                                      bool redact)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.Environment.Clear();
        foreach ((string key, string? value) in environment)
        {
            if (value is not null)
            {
                startInfo.Environment[key] = value;
            }
        }
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{fileName} did not start");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw new TimeoutException($"{fileName} exceeded its timeout");
        }

        string combined = output.Result + error.Result;
        return new ProcessResult(process.ExitCode, redact ? Redact(combined) : combined);
    }

    private static string Redact(string value)
    {
        return value
            .Replace(DatabaseRoleFixture.RuntimePassword, "[runtime-password]", StringComparison.Ordinal)
            .Replace(DatabaseRoleFixture.MigratorPassword, "[migrator-password]", StringComparison.Ordinal)
            .Replace("bootstrap-dev-pin", "[dev-pin]", StringComparison.Ordinal)
            .Replace("bootstrap-user-pin", "[user-pin]", StringComparison.Ordinal);
    }

    private static string ReplaceDatabase(string databaseUrl, string database)
    {
        var builder = new UriBuilder(databaseUrl)
        {
            Path = "/" + database,
        };

        return builder.Uri.ToString();
    }

    private static async Task<long> CountAsync(string databaseUrl, string sql)
    {
        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(databaseUrl));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarAsync(string databaseUrl, string sql)
    {
        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(databaseUrl));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task ExecuteAsync(string databaseUrl, string sql)
    {
        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(databaseUrl));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record ProcessResult(int ExitCode, string Combined);
}
