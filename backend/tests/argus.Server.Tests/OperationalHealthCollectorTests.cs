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
    public async Task HeldFirstRequestAndChangedPredecessorCannotDisplaceTheNewWriter()
    {
        await QualifyClockAsync();
        OperationalHealthCollector collector = Collector();
        LaunchGrant old = await MaintenanceStore.ReserveLaunchAsync("frontend", "frontend-1", OperationalHealthNames.LaunchGrantLifetime);
        string request = StartBody(old);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> DeliverAfterReleaseAsync()
        {
            await release.Task;

            return (await ExecuteAsync(collector, request, Credential, start: true)).Status;
        }

        Task<int> held = DeliverAfterReleaseAsync();
        LaunchGrant replacement = await MaintenanceStore.ReserveLaunchAsync("frontend", "frontend-1", OperationalHealthNames.LaunchGrantLifetime);
        Assert.Equal(200, (await ExecuteAsync(collector, StartBody(replacement), Credential, start: true)).Status);
        Assert.Equal(200, (await ExecuteAsync(collector, StartBody(replacement), Credential, start: true)).Status);
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(instance: "frontend-1");
        string batch = BatchBody(replacement, "success", start, end);
        Assert.Equal(200, (await ExecuteAsync(collector, batch, Credential, start: false)).Status);
        Assert.Equal(200, (await ExecuteAsync(collector, batch, Credential, start: false)).Status);
        string snapshot = $"""
            SELECT hashtextextended(concat(
              (SELECT row_to_json(c) FROM {Schema}.clock_state c),
              (SELECT row_to_json(s) FROM {Schema}.source_status s),
              (SELECT count(*) FROM {Schema}.launch_reservation),
              (SELECT count(*) FROM {Schema}.coverage_status),
              (SELECT count(*) FROM {Schema}.observation)), 0)
            """;
        long before = await ScalarOwnerAsync(snapshot);
        Assert.True(old.ExpiresAt > Clock.UtcNow);
        release.SetResult();
        Assert.Equal(409, await held);
        string changed = request.Insert(1, "\"predecessor_generation\":1,");
        Assert.Equal(400, (await ExecuteAsync(collector, changed, Credential, start: true)).Status);
        Assert.Equal(409, (await ExecuteAsync(collector, BatchBody(replacement with { Proof = old.Proof }, "success", start, end), Credential, start: false)).Status);
        Assert.Equal(before, await ScalarOwnerAsync(snapshot));
        Assert.Equal(replacement.Generation, await ScalarAsync($"SELECT active_generation FROM {Schema}.source_status"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
        Assert.Equal(1, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status"));
    }

    [Fact]
    public async Task SessionAndOtherDeploymentProofsCannotStartOrSupplyObservations()
    {
        LaunchGrant grant = await MaintenanceStore.ReserveLaunchAsync("frontend", "frontend-1", OperationalHealthNames.LaunchGrantLifetime);
        string state = $"SELECT hashtextextended(row_to_json(c)::text, 0) FROM {Schema}.clock_state c";
        long before = await ScalarAsync(state);
        foreach (string credential in new[] { "synthetic-session-token-0123456789abcdef", "other-deployment-credential-0123456789abcdef" })
        {
            (int status, string body) = await ExecuteAsync(Collector(), StartBody(grant), credential, start: true);
            Assert.Equal(401, status);
            Assert.DoesNotContain(grant.Proof, body, StringComparison.Ordinal);
            Assert.DoesNotContain(credential, body, StringComparison.Ordinal);
        }
        OperationalHealthStore other = new(RuntimeDatabaseUrl, Schema, "different-deployment");
        Assert.Equal(503, (await ExecuteAsync(Collector(other), StartBody(grant), Credential, start: true)).Status);
        Assert.Equal(before, await ScalarAsync(state));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM {Schema}.source_status WHERE active_generation IS NOT NULL"));
        Assert.Equal(0, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
    }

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
        (int duplicateKeys, _) = await ExecuteAsync(collector, valid.Insert(1, "\"wire_version\":2,"), Credential, start: false);
        Assert.Equal(400, duplicateKeys);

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

        foreach (string kind in new[] { "database_probe", "import_commit" })
        {
            (int status, string body) = await ExecuteAsync(collector, valid.Replace("frontend_operation", kind, StringComparison.Ordinal), Credential, start: false);
            Assert.Equal(400, status);
            Assert.DoesNotContain(kind, body, StringComparison.Ordinal);
        }

        string malformedRef = valid.Replace("\"correlation_ref\":null", "\"correlation_ref\":\"aaaaaaaaaaaaaaaaaaaaaa\\n\"", StringComparison.Ordinal);
        Assert.Equal(400, (await ExecuteAsync(collector, malformedRef, Credential, start: false)).Status);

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

    private OperationalHealthCollector Collector(OperationalHealthStore? store = null) =>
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
            store ?? RuntimeStore,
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
