using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace argus.Server.Tests;

public sealed class OperationalHealthStartupTests : IAsyncLifetime
{
    private const string Schema = "argus_operational_health";
    private static readonly string[] _telemetryVariables =
    [
        "ARGUS_OPERATIONAL_HEALTH_ENABLED",
        "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT",
        "ARGUS_OPERATIONAL_HEALTH_INSTANCE",
        "ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF",
        "ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION",
        "ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH",
        "ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS",
    ];

    public Task InitializeAsync()
    {
        TestEnvironment.Configure();
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_ENABLED", "true");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT", "startup-test");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_INSTANCE", "backend-1");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF", "startup-proof");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION", "1");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH", Guid.NewGuid().ToString("D"));
        Environment.SetEnvironmentVariable(
            "ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS",
            """{"frontend-1":"startup-frontend-credential-0123456789"}""");

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (string name in _telemetryVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await using NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl);
        await PersistenceTestSupport.ExecuteAsync(admin, $"DROP SCHEMA IF EXISTS {Schema} CASCADE");
    }

    [Fact]
    public async Task BusinessHostStartsAndRoutesWithTheTelemetrySchemaMissing()
    {
        await AssertRestrictedStartupAsync();
    }

    [Fact]
    public async Task DisabledTelemetryMapsNoCollectorAndDoesNotInstallAnything()
    {
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_ENABLED", "false");
        await AssertRestrictedStartupAsync(disabled: true);
    }

    [Fact]
    public async Task BusinessHostStartsWithAWrongOwnerSchema()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        await using (NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl))
        {
            await using var command = admin.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema}";
            await command.ExecuteNonQueryAsync();
        }

        await AssertRestrictedStartupAsync();
    }

    [Fact]
    public async Task BusinessHostStartsWithAnIncompatibleSchemaVersion()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        await using (NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl))
        {
            await using var command = admin.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}";
            await command.ExecuteNonQueryAsync();
        }

        string maintenanceUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(databaseUrl),
            DatabaseIsolationContract.OwnerRole);
        await OperationalHealthStore.InstallAsync(maintenanceUrl, Schema, "startup-test");
        await ExecuteOwnerSqlAsync(
            databaseUrl,
            $"UPDATE {Schema}.schema_version SET version = 2");

        await AssertRestrictedStartupAsync(installed: true);
    }

    [Fact]
    public async Task BusinessHostStartsWhenTheRuntimeDeploymentIsMisbound()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        await using (NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl))
        {
            await using var command = admin.CreateCommand();
            command.CommandText = $"DROP SCHEMA IF EXISTS {Schema} CASCADE; CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}";
            await command.ExecuteNonQueryAsync();
        }

        string maintenanceUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(databaseUrl),
            DatabaseIsolationContract.OwnerRole);
        await OperationalHealthStore.InstallAsync(maintenanceUrl, Schema, "startup-other");
        await ExecuteOwnerSqlAsync(databaseUrl, $"UPDATE {Schema}.schema_version SET version = 1");

        await AssertRestrictedStartupAsync(installed: true);
    }

    private static async Task AssertRestrictedStartupAsync(bool installed = false, bool disabled = false)
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await using NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl);
        await using NpgsqlCommand command = admin.CreateCommand();
        command.CommandText = $"""
            SELECT jsonb_build_array(n.oid, n.nspowner, n.nspacl,
                (SELECT jsonb_agg(ARRAY[c.oid::text, c.xmin::text] ORDER BY c.oid) FROM pg_class c WHERE c.relnamespace = n.oid),
                (SELECT jsonb_agg(ARRAY[p.oid::text, p.xmin::text] ORDER BY p.oid) FROM pg_proc p WHERE p.pronamespace = n.oid)
                {(installed ? $", (SELECT to_jsonb(s) FROM {Schema}.runtime_status s), (SELECT count(*) FROM {Schema}.clock_state)" : "")})::text
              FROM pg_namespace n WHERE n.nspname = '{Schema}'
            """;
        object? before = await command.ExecuteScalarAsync();
        using (KitFactory factory = new())
        using (HttpClient client = factory.CreateClient())
        {
            AppSettings settings = factory.Services.GetRequiredService<AppSettings>();
            NpgsqlConnectionStringBuilder runtime = new(PersistenceOptions.BuildConnectionString(settings.DatabaseUrl));
            Assert.Equal(DatabaseIsolationContract.RuntimeRole, runtime.Username);
            Assert.True(string.IsNullOrEmpty(runtime.Options));
            Assert.Equal(disabled, factory.Services.GetService<OperationalHealthStore>() is null);
            await AssertBusinessRoutesAsync(factory, client, disabled ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable);
        }

        Assert.Equal(before, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task SaturatedTelemetryConnectionsDoNotBlockAuthorizedBusinessRequests()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await using NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl);
        await using NpgsqlCommand command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}";
        await command.ExecuteNonQueryAsync();
        string maintenance = DatabaseRoleFixture.AppendRole(DatabaseRoleFixture.MigratorUrl(databaseUrl), DatabaseIsolationContract.OwnerRole);
        await OperationalHealthStore.InstallAsync(maintenance, Schema, "startup-test");
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF", null);
        using KitFactory factory = new();
        using HttpClient client = factory.CreateClient();
        await AssertBusinessRoutesAsync(factory, client, HttpStatusCode.Conflict);
        OperationalHealthStore store = factory.Services.GetRequiredService<OperationalHealthStore>();
        IOperationalHealthClock clock = factory.Services.GetRequiredService<IOperationalHealthClock>();
        await using NpgsqlTransaction held = await admin.BeginTransactionAsync();
        command.CommandText = $"SELECT pg_advisory_xact_lock(hashtextextended('{Schema}.clock', 0))";
        await command.ExecuteNonQueryAsync();
        Task<ClockOutcome> ReadClockAsync() => store.CheckClockAsync(clock.GuardId, clock.UtcNow, clock.MonotonicMs);
        Task<ClockOutcome[]> blocked = Task.WhenAll(ReadClockAsync(), ReadClockAsync());
        try
        {
            command.CommandText = """
                SELECT count(*) FROM pg_stat_activity
                 WHERE application_name = 'operational_health_write' AND wait_event_type = 'Lock'
                """;
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(3));
            while ((long)(await command.ExecuteScalarAsync(limit.Token))! < 2)
            {
                command.CommandText = "SELECT pg_stat_clear_snapshot()";
                await command.ExecuteNonQueryAsync(limit.Token);
                command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE application_name = 'operational_health_write' AND wait_event_type = 'Lock'";
                await Task.Delay(20, limit.Token);
            }

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health", limit.Token)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/me", limit.Token)).StatusCode);
            Assert.False(blocked.IsCompleted);
        }
        finally
        {
            await held.RollbackAsync();
            await blocked;
        }
    }

    [Fact]
    public async Task ServingWorkerActivatesOnceAndPersistsBusinessAndDatabaseProbeObservations()
    {
        string databaseUrl = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(databaseUrl);
        await using NpgsqlConnection admin = await DisposableTestCluster.OpenVerifiedAdminAsync(databaseUrl);
        await using NpgsqlCommand command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}";
        await command.ExecuteNonQueryAsync();
        string maintenance = DatabaseRoleFixture.AppendRole(DatabaseRoleFixture.MigratorUrl(databaseUrl), DatabaseIsolationContract.OwnerRole);
        await OperationalHealthStore.InstallAsync(maintenance, Schema, "startup-test");
        OperationalHealthStore issuer = new(maintenance, Schema, "startup-test");
        LaunchGrant grant = await issuer.ReserveLaunchAsync("backend", "backend-1", OperationalHealthNames.LaunchGrantLifetime);
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF", grant.Proof);
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION", grant.Generation.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH", grant.Epoch.ToString("D"));

        using KitFactory factory = new();
        using HttpClient client = factory.CreateClient();
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(35));
        // A committed activation row is visible before its acknowledgement
        // returns to the process. A retained probe proves that the worker has
        // received that acknowledgement and started sealing live windows.
        command.CommandText = $"""
            SELECT count(*) FROM {Schema}.observation
             WHERE service = 'backend' AND instance_ref = 'backend-1'
               AND boundary = 'database_probe' AND operation = 'health.database' AND outcome = 'success'
            """;
        await WaitForCountAsync(command, 1, limit.Token);

        // Create and use a real session after the backend acknowledges its grant.
        await AssertBusinessRoutesAsync(factory, client, HttpStatusCode.Conflict);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        command.CommandText = $"""
            SELECT count(DISTINCT boundary) FROM {Schema}.observation
             WHERE service = 'backend' AND instance_ref = 'backend-1'
               AND ((boundary = 'backend_rest' AND operation = 'account.current' AND outcome = 'success')
                 OR (boundary = 'database_probe' AND operation = 'health.database' AND outcome = 'success'))
            """;
        try
        {
            await WaitForCountAsync(command, 2, limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            command.CommandText = $"""
                SELECT concat((SELECT count(*) FROM {Schema}.coverage_status), ':',
                       coalesce((SELECT string_agg(DISTINCT concat_ws('/', boundary, operation, outcome), ',') FROM {Schema}.observation), 'none'))
                """;
            string[] sliceNotices = factory.LogCapture.Snapshot().Where(line => line.Contains("operational_health backend slice unavailable", StringComparison.Ordinal)).ToArray();
            Assert.Fail("Observed coverage slice count and typed outcomes: " + (string?)await command.ExecuteScalarAsync() + ". Notices: " + string.Join(", ", sliceNotices));
        }
    }

    [Fact]
    public async Task FinanceGuardKeepsItsPublicErrorWhenTheRequestIsAborted()
    {
        using KitFactory factory = new();
        using var server = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton<IStartupFilter, AbortFinanceRequest>()));
        using HttpClient client = server.CreateClient();
        await AssertBusinessRoutesAsync(factory, client, HttpStatusCode.ServiceUnavailable);
        OperationalHealthObservations sink = server.Services.GetRequiredService<OperationalHealthObservations>();
        sink.Queue.Drain(OperationalHealthNames.MaxObservationsPerSlice);

        using HttpResponseMessage response = await client.GetAsync("/v1/finance/accounts");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("internal_server_error", (await ReadJsonAsync(response)).GetProperty("error").GetString());
        Assert.Contains(factory.LogCapture.Snapshot(), line => line.Contains("finance_operation_failed", StringComparison.Ordinal));
        OperationalObservation row = Assert.Single(sink.Queue.Drain(OperationalHealthNames.MaxObservationsPerSlice));
        Assert.Equal("accounts.list", row.Operation);
        Assert.Equal("cancelled", row.Outcome);
        Assert.Null(row.Status);
        Assert.Null(row.FailureCategory);
    }

    private sealed class AbortFinanceRequest : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, invoke) =>
            {
                if (context.Request.Path == "/v1/finance/accounts")
                {
                    context.RequestAborted = new CancellationToken(true);
                }

                await invoke();
            });
            next(app);
        };
    }

    private static async Task WaitForCountAsync(NpgsqlCommand command, long expected, CancellationToken cancellationToken)
    {
        while ((long)(await command.ExecuteScalarAsync(cancellationToken))! < expected)
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    [Fact]
    public async Task AuthorizedBusinessRouteStillWorksWithTelemetryEnabled()
    {
        using var factory = new KitFactory();
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(
            Brand.ApplicationSecretHeader,
            TestEnvironment.ApiSecret);

        string email = $"startup-{Guid.NewGuid():N}@example.test";
        HttpResponseMessage registered = await client.PostAsync(
            "/v1/register",
            new StringContent(JsonSerializer.Serialize(new { email }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, registered.StatusCode);

        string token = factory.Mailer.LastToken("verification", email)
            ?? throw new InvalidOperationException("verification token was not captured");
        HttpResponseMessage verified = await client.PostAsync(
            "/v1/verify",
            new StringContent(
                JsonSerializer.Serialize(new { token, password = TestEnvironment.GoodPassword }),
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);

        HttpResponseMessage login = await client.PostAsync(
            "/v1/login",
            new StringContent(
                JsonSerializer.Serialize(new { email, password = TestEnvironment.GoodPassword }),
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string session = (await ReadJsonAsync(login)).GetProperty("token").GetString()!;

        client.DefaultRequestHeaders.Remove(Brand.SessionHeader);
        client.DefaultRequestHeaders.Add(Brand.SessionHeader, session);
        HttpResponseMessage me = await client.GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    private static async Task AssertBusinessRoutesAsync(KitFactory factory, HttpClient client, HttpStatusCode collectorStatus)
    {
        HttpResponseMessage health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        client.DefaultRequestHeaders.Add(Brand.ApplicationSecretHeader, TestEnvironment.ApiSecret);
        string email = $"startup-{Guid.NewGuid():N}@example.test";
        HttpResponseMessage registered = await client.PostAsync(
            "/v1/register",
            new StringContent(JsonSerializer.Serialize(new { email }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, registered.StatusCode);
        string token = factory.Mailer.LastToken("verification", email)
            ?? throw new InvalidOperationException("verification token was not captured");
        HttpResponseMessage verified = await client.PostAsync(
            "/v1/verify",
            new StringContent(
                JsonSerializer.Serialize(new { token, password = TestEnvironment.GoodPassword }),
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        HttpResponseMessage login = await client.PostAsync(
            "/v1/login",
            new StringContent(
                JsonSerializer.Serialize(new { email, password = TestEnvironment.GoodPassword }),
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        string session = (await ReadJsonAsync(login)).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Add(Brand.SessionHeader, session);

        HttpResponseMessage me = await client.GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        using var telemetry = new HttpRequestMessage(HttpMethod.Post, "https://localhost/internal/operational-health/starts");
        telemetry.Headers.Add(
            OperationalHealthNames.CredentialHeader,
            "startup-frontend-credential-0123456789");
        telemetry.Headers.Add(Brand.OperationalHealthAssignmentHeader, "startup-test:frontend-1");
        telemetry.Content = new StringContent(
            """{"wire_version":1,"generation":1,"epoch":"00000000-0000-0000-0000-000000000001","proof":"startup-proof"}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage unavailable = await client.SendAsync(telemetry);
        Assert.Equal(collectorStatus, unavailable.StatusCode);
    }

    private static async Task ExecuteOwnerSqlAsync(string databaseUrl, string sql)
    {
        string maintenanceUrl = DatabaseRoleFixture.AppendRole(
            DatabaseRoleFixture.MigratorUrl(databaseUrl),
            DatabaseIsolationContract.OwnerRole);
        await using var connection = new NpgsqlConnection(PersistenceOptions.BuildConnectionString(maintenanceUrl));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        string text = await response.Content.ReadAsStringAsync();

        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
