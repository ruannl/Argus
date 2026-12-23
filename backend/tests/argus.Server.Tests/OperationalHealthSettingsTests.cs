using argus.Server.Configuration;
using argus.Server.OperationalHealth;

namespace argus.Server.Tests;

public sealed class OperationalHealthSettingsTests
{
    [Fact]
    public void DuplicateOrApplicationCredentialsDisableTheCollector()
    {
        AppSettings duplicate = BaseSettings(
            """{"frontend-1":"same-credential-0123456789abcdef","frontend-2":"same-credential-0123456789abcdef"}""");
        Assert.False(OperationalHealthSettings.FromAppSettings(duplicate).CollectorEnabled);

        AppSettings reused = BaseSettings(
            """{"frontend-1":"application-secret-0123456789abcdef"}""");
        Assert.False(OperationalHealthSettings.FromAppSettings(reused).CollectorEnabled);

        AppSettings duplicateInstance = BaseSettings(
            """{"frontend-1":"credential-one-0123456789abcdef00","frontend-1":"credential-two-0123456789abcdef00"}""");
        Assert.False(OperationalHealthSettings.FromAppSettings(duplicateInstance).CollectorEnabled);
    }

    [Fact]
    public void UniqueServerOnlyCredentialsEnableTheCollector()
    {
        AppSettings settings = BaseSettings(
            """{"frontend-1":"credential-one-0123456789abcdef00","frontend-2":"credential-two-0123456789abcdef00"}""");
        OperationalHealthSettings operational = OperationalHealthSettings.FromAppSettings(settings);

        Assert.True(operational.CollectorEnabled);
        Assert.True(operational.BackendEnabled);
        Assert.Equal(2, operational.FrontendCredentials.Count);
    }

    private static AppSettings BaseSettings(string frontendCredentials) => new()
    {
        DatabaseUrl = "postgres://argus_runtime:password@127.0.0.1:5432/argus",
        Host = "127.0.0.1",
        Port = 3001,
        ApiSecret = "application-secret-0123456789abcdef",
        FrontendUrl = "http://127.0.0.1:3000",
        LogLevel = "info",
        LogFormat = "pretty",
        ResendApiKey = "test-placeholder-key-not-for-production",
        ResendFrom = "local@example.test",
        BillingWebhookSecret = "billing-secret-0123456789abcdef",
        OperationalHealthEnabled = true,
        OperationalHealthDeployment = "deployment-1",
        OperationalHealthInstance = "backend-1",
        OperationalHealthLaunchProof = "launch-proof",
        OperationalHealthLaunchGeneration = 1,
        OperationalHealthLaunchEpoch = Guid.NewGuid(),
        OperationalHealthFrontendCredentials = frontendCredentials,
    };
}
