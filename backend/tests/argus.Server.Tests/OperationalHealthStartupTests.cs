using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using argus.Server.OperationalHealth;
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
        await PersistenceTestSupport.DropSchemaAsync(databaseUrl, Schema);
    }

    [Fact]
    public async Task BusinessHostStartsAndRoutesWithTheTelemetrySchemaMissing()
    {
        using var factory = new KitFactory();
        using HttpClient client = factory.CreateClient();

        await AssertBusinessRoutesAsync(factory, client);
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

        using var factory = new KitFactory();
        using HttpClient client = factory.CreateClient();

        await AssertBusinessRoutesAsync(factory, client);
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

        using var factory = new KitFactory();
        using HttpClient client = factory.CreateClient();

        await AssertBusinessRoutesAsync(factory, client);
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

        using var factory = new KitFactory();
        using HttpClient client = factory.CreateClient();

        await AssertBusinessRoutesAsync(factory, client);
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

    private static async Task AssertBusinessRoutesAsync(KitFactory factory, HttpClient client)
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

        using var telemetry = new HttpRequestMessage(HttpMethod.Post, "/internal/operational-health/starts");
        telemetry.Headers.Add(
            OperationalHealthNames.CredentialHeader,
            "startup-frontend-credential-0123456789");
        telemetry.Content = new StringContent(
            """{"wire_version":1,"generation":1,"epoch":"00000000-0000-0000-0000-000000000001","proof":"startup-proof"}""",
            Encoding.UTF8,
            "application/json");
        HttpResponseMessage unavailable = await client.SendAsync(telemetry);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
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
