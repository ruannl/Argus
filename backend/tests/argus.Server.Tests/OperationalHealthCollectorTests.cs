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
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.source_status WHERE service = 'frontend' AND instance_ref = 'frontend-1'"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.source_status WHERE service = 'frontend' AND instance_ref = 'frontend-1' AND active_since IS NOT NULL"));
        (DateTimeOffset batchStart, DateTimeOffset batchEnd) = await LiveWindowAsync(instance: "frontend-1");

        LaunchGrant other = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-2",
            OperationalHealthNames.LaunchGrantLifetime);
        (int crossStatus, _) = await ExecuteAsync(collector, StartBody(other), Credential, start: true);
        Assert.Equal(409, crossStatus);

        (int invalidStatus, _) = await ExecuteAsync(
            collector,
            BatchBody(grant, "not_a_real_outcome", batchStart, batchEnd),
            Credential,
            start: false);
        Assert.Equal(400, invalidStatus);
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        (int acceptedStatus, _) = await ExecuteAsync(collector, BatchBody(grant, "success", batchStart, batchEnd), Credential, start: false);
        Assert.Equal(200, acceptedStatus);
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        string claimedIdentity = JsonSerializer.Serialize(new
        {
            wire_version = 1,
            epoch = grant.Epoch,
            sequence = 2L,
            start = batchStart,
            end = batchEnd,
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
                    operation = "frontend.operation",
                    outcome = "success",
                    status = 200,
                    duration_ms = 10,
                    failure_category = (string?)null,
                    correlation_ref = (string?)null,
                    observed_at = batchStart + TimeSpan.FromTicks((batchEnd - batchStart).Ticks / 2),
                },
            },
        });
        (int claimedStatus, _) = await ExecuteAsync(collector, claimedIdentity, Credential, start: false);
        Assert.Equal(400, claimedStatus);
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
        (DateTimeOffset batchStart, DateTimeOffset batchEnd) = await LiveWindowAsync(instance: "frontend-1");

        string mismatch = JsonSerializer.Serialize(new
        {
            wire_version = 1,
            epoch = grant.Epoch,
            sequence = 1L,
            start = batchStart,
            end = batchEnd,
            count = 2,
            disposition = "complete",
            proof = grant.Proof,
            observations = new[]
            {
                new
                {
                    boundary = "frontend_operation",
                    operation = "frontend.operation",
                    outcome = "success",
                    status = 200,
                    duration_ms = 10,
                    failure_category = (string?)null,
                    correlation_ref = (string?)null,
                    observed_at = batchStart + TimeSpan.FromTicks((batchEnd - batchStart).Ticks / 2),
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

    [Fact]
    public async Task RejectsUnsupportedWireVersionBoundaryAndFreeText()
    {
        await QualifyClockAsync();
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            OperationalHealthNames.LaunchGrantLifetime);
        OperationalHealthCollector collector = Collector();
        (int activeStatus, _) = await ExecuteAsync(collector, StartBody(grant), Credential, start: true);
        Assert.Equal(200, activeStatus);
        (DateTimeOffset batchStart, DateTimeOffset batchEnd) = await LiveWindowAsync(instance: "frontend-1");

        string valid = BatchBody(grant, "success", batchStart, batchEnd);
        (int missingVersion, _) = await ExecuteAsync(
            collector,
            valid.Replace("\"wire_version\":1,", string.Empty, StringComparison.Ordinal),
            Credential,
            start: false);
        Assert.Equal(400, missingVersion);

        (int backendBoundary, _) = await ExecuteAsync(
            collector,
            valid.Replace("\"boundary\":\"frontend_operation\"", "\"boundary\":\"backend_rest\"", StringComparison.Ordinal),
            Credential,
            start: false);
        Assert.Equal(400, backendBoundary);

        (int freeOperation, _) = await ExecuteAsync(
            collector,
            valid.Replace("\"frontend.operation\"", "\"customer supplied text\"", StringComparison.Ordinal),
            Credential,
            start: false);
        Assert.Equal(400, freeOperation);

        (int unknownCategory, _) = await ExecuteAsync(
            collector,
            valid.Replace("\"failure_category\":null", "\"failure_category\":\"customer@example\"", StringComparison.Ordinal),
            Credential,
            start: false);
        Assert.Equal(400, unknownCategory);

        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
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
            wire_version = 1,
            generation = grant.Generation,
            epoch = grant.Epoch,
            proof = grant.Proof,
        });

    private static string BatchBody(LaunchGrant grant,
                                    string outcome,
                                    DateTimeOffset start,
                                    DateTimeOffset end,
                                    int count = 1) =>
        JsonSerializer.Serialize(new
        {
            wire_version = 1,
            epoch = grant.Epoch,
            sequence = 1L,
            start,
            end,
            count,
            disposition = "complete",
            proof = grant.Proof,
            observations = Enumerable.Range(0, count).Select(index => new
            {
                boundary = "frontend_operation",
                operation = "frontend.operation",
                outcome,
                status = 200,
                duration_ms = 10,
                failure_category = (string?)null,
                correlation_ref = (string?)null,
                observed_at = start + TimeSpan.FromTicks((end - start).Ticks * (index + 1) / (count + 1)),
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
