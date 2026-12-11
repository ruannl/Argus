using System.Text;
using System.Text.Json;
using argus.Server.OperationalHealth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace argus.Server.Tests;

public sealed class OperationalHealthCollectorTests : OperationalHealthTestBase
{
    private const string Credential = "collector-credential-0123456789abcdef";

    [Fact]
    public async Task UnknownCredentialsAreRejectedAndTheInstanceIsAttachedByTheRegistry()
    {
        await QualifyClockAsync();
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            OperationalHealthNames.LaunchGrantLifetime);
        OperationalHealthCollector collector = Collector();

        (int missingStatus, string missingBody) = await ExecuteAsync(
            collector,
            StartBody(grant),
            credential: null,
            start: true);
        Assert.Equal(401, missingStatus);
        Assert.DoesNotContain(grant.Proof, missingBody, StringComparison.Ordinal);

        (int wrongStatus, _) = await ExecuteAsync(collector, StartBody(grant), "wrong-credential", start: true);
        Assert.Equal(401, wrongStatus);

        (int applicationSecretStatus, _) = await ExecuteAsync(
            collector,
            StartBody(grant),
            TestEnvironment.ApiSecret,
            start: true);
        Assert.Equal(401, applicationSecretStatus);

        (int activeStatus, string activeBody) = await ExecuteAsync(collector, StartBody(grant), Credential, start: true);
        Assert.Equal(200, activeStatus);
        Assert.Contains("\"active\"", activeBody, StringComparison.Ordinal);

        LaunchGrant other = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-2",
            OperationalHealthNames.LaunchGrantLifetime);
        (int crossStatus, _) = await ExecuteAsync(collector, StartBody(other), Credential, start: true);
        Assert.Equal(409, crossStatus);

        (int invalidStatus, _) = await ExecuteAsync(
            collector,
            BatchBody(grant, outcome: "not_a_real_outcome"),
            Credential,
            start: false);
        Assert.Equal(400, invalidStatus);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        (int acceptedStatus, _) = await ExecuteAsync(collector, BatchBody(grant, outcome: "success"), Credential, start: false);
        Assert.Equal(200, acceptedStatus);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        string claimedIdentity = JsonSerializer.Serialize(new
        {
            epoch = grant.Epoch,
            sequence = 2L,
            start = DateTimeOffset.UtcNow.AddSeconds(-10),
            end = DateTimeOffset.UtcNow,
            count = 1,
            disposition = "complete",
            proof = grant.Proof,
            service = "backend",
            instance = "other-instance",
            observations = new[]
            {
                new
                {
                    boundary = "frontend_operation",
                    operation = "test.operation",
                    outcome = "success",
                    status = 200,
                    duration_ms = 10,
                    failure_category = (string?)null,
                    correlation_ref = (string?)null,
                    observed_at = DateTimeOffset.UtcNow.AddSeconds(-5),
                },
            },
        });
        (int claimedStatus, _) = await ExecuteAsync(collector, claimedIdentity, Credential, start: false);
        Assert.Equal(200, claimedStatus);
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE service = 'backend' OR instance_ref = 'other-instance'"));
    }

    [Fact]
    public async Task BatchRejectsCountMismatchAndOversizedBodies()
    {
        await QualifyClockAsync();
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            OperationalHealthNames.LaunchGrantLifetime);
        OperationalHealthCollector collector = Collector();
        (int activeStatus, _) = await ExecuteAsync(collector, StartBody(grant), Credential, start: true);
        Assert.Equal(200, activeStatus);

        string mismatch = JsonSerializer.Serialize(new
        {
            epoch = grant.Epoch,
            sequence = 1L,
            start = DateTimeOffset.UtcNow.AddSeconds(-10),
            end = DateTimeOffset.UtcNow,
            count = 2,
            disposition = "complete",
            proof = grant.Proof,
            observations = new[]
            {
                new
                {
                    boundary = "frontend_operation",
                    operation = "test.operation",
                    outcome = "success",
                    status = 200,
                    duration_ms = 10,
                    failure_category = (string?)null,
                    correlation_ref = (string?)null,
                    observed_at = DateTimeOffset.UtcNow.AddSeconds(-5),
                },
            },
        });
        (int mismatchStatus, _) = await ExecuteAsync(collector, mismatch, Credential, start: false);
        Assert.Equal(400, mismatchStatus);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        string oversized = new string('x', OperationalHealthNames.MaxBatchBytes + 1);
        (int oversizedStatus, _) = await ExecuteAsync(collector, oversized, Credential, start: false);
        Assert.Equal(413, oversizedStatus);
    }

    private OperationalHealthCollector Collector() =>
        new(new OperationalHealthSettings
        {
            BackendEnabled = false,
            CollectorEnabled = true,
            Deployment = Deployment,
            Instance = "frontend-1",
            FrontendCredentials = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["frontend-1"] = Credential,
            },
        },
            RuntimeStore,
            Clock,
            NullLogger.Instance);

    private static string StartBody(LaunchGrant grant) =>
        JsonSerializer.Serialize(new
        {
            generation = grant.Generation,
            epoch = grant.Epoch,
            proof = grant.Proof,
        });

    private static string BatchBody(LaunchGrant grant, string outcome, int count = 1) =>
        JsonSerializer.Serialize(new
        {
            epoch = grant.Epoch,
            sequence = 1L,
            start = DateTimeOffset.UtcNow.AddSeconds(-10),
            end = DateTimeOffset.UtcNow,
            count,
            disposition = "complete",
            proof = grant.Proof,
            observations = Enumerable.Range(0, count).Select(index => new
            {
                boundary = "frontend_operation",
                operation = "test.operation",
                outcome,
                status = 200,
                duration_ms = 10,
                failure_category = (string?)null,
                correlation_ref = (string?)null,
                observed_at = DateTimeOffset.UtcNow.AddSeconds(-5 + index),
            }).ToArray(),
        });

    private static async Task<(int Status, string Body)> ExecuteAsync(OperationalHealthCollector collector,
                                                                     string json,
                                                                     string? credential,
                                                                     bool start)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        if (credential is not null)
        {
            context.Request.Headers[OperationalHealthNames.CredentialHeader] = credential;
        }

        context.Response.Body = new MemoryStream();
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddLogging();
        context.RequestServices = services.BuildServiceProvider();

        IResult result = start
            ? await collector.StartAsync(context, CancellationToken.None)
            : await collector.BatchAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        string body = await reader.ReadToEndAsync();

        return (context.Response.StatusCode, body);
    }
}
