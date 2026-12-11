using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace argus.Server.Tests;

public sealed class OperationalHealthStartupTests : IAsyncLifetime
{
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

    public Task DisposeAsync()
    {
        foreach (string name in _telemetryVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task BusinessHostStartsAndRoutesWithTheTelemetrySchemaMissing()
    {
        using var factory = new WebApplicationFactory<Program>();
        using HttpClient client = factory.CreateClient();

        HttpResponseMessage health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        HttpResponseMessage me = await client.GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }
}
