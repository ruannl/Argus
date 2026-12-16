using System.Text;
using System.Text.Json;
using argus.Server.Configuration;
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
                    operation = "page.home.data",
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
    public async Task CoherentForeignBundleCannotChangeOwnershipOrClockOnAnAssignmentMismatch()
    {
        (LaunchGrant original, ActivationOutcome active) = await ReserveAndActivateAsync("frontend", "frontend-1");
        Assert.Equal("active", active.Status);
        Assert.Equal("active", (await ActivateNewAsync("frontend", "frontend-2")).Status);
        LaunchGrant pending = await MaintenanceStore.ReserveLaunchAsync("frontend", "frontend-1", OperationalHealthNames.LaunchGrantLifetime);
        OperationalHealthCollector collector = Collector();
        string snapshot = $"""
            SELECT hashtextextended(jsonb_build_array(
              (SELECT jsonb_agg(to_jsonb(s) ORDER BY instance_ref) FROM {Schema}.source_state s),
              (SELECT jsonb_agg(to_jsonb(r)) FROM {Schema}.launch_reservation r),
              (SELECT jsonb_agg(to_jsonb(c)) FROM {Schema}.clock_state c),
              (SELECT jsonb_agg(to_jsonb(g)) FROM {Schema}.clock_guard g),
              (SELECT jsonb_agg(to_jsonb(p)) FROM {Schema}.clock_sample p),
              (SELECT jsonb_agg(to_jsonb(h)) FROM {Schema}.handoff h),
              (SELECT jsonb_agg(to_jsonb(s)) FROM {Schema}.coverage_slice s),
              (SELECT jsonb_agg(to_jsonb(o)) FROM {Schema}.observation o))::text, 0)
            """;
        long before = await ScalarOwnerAsync(snapshot);
        foreach (string? assignment in new[] { "test-deployment:frontend-2", "other-deployment:frontend-1", null })
        {
            (int status, string body) = await ExecuteAsync(collector, StartBody(pending), Credential, start: true, assignment: assignment);
            Assert.Equal(409, status);
            Assert.DoesNotContain(pending.Proof, body, StringComparison.Ordinal);
            Assert.Equal(before, await ScalarOwnerAsync(snapshot));
        }

        Assert.Equal(original.Generation, await ScalarAsync($"SELECT active_generation FROM {Schema}.source_status WHERE instance_ref = 'frontend-1'"));
        Assert.Equal(200, (await ExecuteAsync(collector, StartBody(pending), Credential, start: true)).Status);
        Assert.Equal(pending.Generation, await ScalarAsync($"SELECT active_generation FROM {Schema}.source_status WHERE instance_ref = 'frontend-1'"));
    }

    [Fact]
    public async Task TrustedCallAndRestSamplesJoinByReferenceButTransportFailureHasNoRestMatch()
    {
        (LaunchGrant backend, ActivationOutcome backendActivation) = await ReserveAndActivateAsync("backend", "backend-1");
        (LaunchGrant frontend, ActivationOutcome frontendActivation) = await ReserveAndActivateAsync("frontend", "frontend-1");
        Assert.Equal("active", backendActivation.Status);
        Assert.Equal("active", frontendActivation.Status);
        DateTimeOffset start = await RuntimeStore.ReadActiveSinceAsync("frontend", "frontend-1");
        DateTimeOffset referenceTime = Clock.UtcNow;
        string received = Guid.NewGuid().ToString("N");
        string lost = Guid.NewGuid().ToString("N");
        OperationalHealthObservations sink = new(Clock);
        DefaultHttpContext request = new();
        request.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new OperationalRoute("account.current")), null));
        request.Request.Headers[Brand.ApplicationSecretHeader] = TestEnvironment.ApiSecret;
        request.Request.Headers[Brand.OperationalHealthCorrelationHeader] = received;
        request.Request.Headers["X-Request-Id"] = lost; // Accepted only for the separate request logger.
        TestEnvironment.Configure();
        await OperationalHealthRest.ObserveAsync(request, _ => Task.CompletedTask, AppSettings.Load(), sink);
        OperationalObservation backendSample = Assert.Single(sink.Queue.Drain(2));
        DateTimeOffset end = Clock.UtcNow;
        Guid customerRef = Guid.NewGuid();
        JsonSerializerOptions json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        string backendJson = JsonSerializer.Serialize(new[] { backendSample }, json);
        BatchOutcome backendBatch = await RuntimeStore.AppendBatchAsync("backend", "backend-1", backend.Epoch, backend.Proof, 1,
            start, end, 1, "complete", OperationalHealthStore.HashProof(backendJson), backendJson, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", backendBatch.Status);

        string frontendJson = JsonSerializer.Serialize(new
        {
            wire_version = 1,
            epoch = frontend.Epoch,
            proof = frontend.Proof,
            sequence = 1,
            start,
            end,
            count = 2,
            disposition = "complete",
            observations = new OperationalObservation[]
            {
                new("frontend_call", "account.current", "success", 200, 12, null, received, referenceTime),
                new("frontend_call", "account.current", "system_failure", null, 12, "transport", lost, referenceTime, customerRef),
            },
        }, json);
        Assert.Equal(200, (await ExecuteAsync(Collector(), frontendJson, Credential, start: false)).Status);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE operation = 'account.current' AND correlation_ref = '{received}' AND boundary IN ('frontend_call', 'backend_rest')"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE correlation_ref = '{lost}' AND boundary = 'backend_rest'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE correlation_ref = '{lost}' AND boundary = 'frontend_call' AND failure_category = 'transport' AND customer_ref = '{customerRef}'"));
        Assert.Equal(0L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE customer_ref IS NOT NULL AND outcome <> 'system_failure'"));
    }

    [Fact]
    public async Task FrontendOperationAcceptsCallFailureCategoriesWithoutInventingBackendResults()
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
        DateTimeOffset at = Midpoint(batchStart, batchEnd);
        string body = JsonSerializer.Serialize(new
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
                    boundary = OperationalHealthNames.BoundaryFrontendOperation,
                    operation = "route.imports.upload",
                    outcome = OperationalHealthNames.OutcomeSystemFailure,
                    status = (int?)null,
                    duration_ms = (int?)12,
                    failure_category = "transport",
                    correlation_ref = (string?)null,
                    observed_at = at,
                },
                new
                {
                    boundary = OperationalHealthNames.BoundaryFrontendOperation,
                    operation = "action.imports.commit",
                    outcome = OperationalHealthNames.OutcomeSystemFailure,
                    status = (int?)null,
                    duration_ms = (int?)15,
                    failure_category = "invalid_response",
                    correlation_ref = (string?)null,
                    observed_at = at,
                },
            },
        });

        Assert.Equal(200, (await ExecuteAsync(collector, body, Credential, start: false)).Status);
        Assert.Equal(2L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE boundary = 'frontend_operation' " +
            "AND failure_category IN ('transport', 'invalid_response')"));
        Assert.Equal(0L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.observation WHERE boundary = 'backend_rest'"));
    }

    [Fact]
    public async Task ProbeAndUnownedFrameworkDiagnosticsDoNotCountAsOperationTraffic()
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["frontend-1"]}""");
        (LaunchGrant grant, ActivationOutcome activation) = await ReserveAndActivateAsync("frontend", "frontend-1");
        Assert.Equal("active", activation.Status);
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(instance: "frontend-1");
        end = end.AddTicks(-(end.Ticks % 10));
        DateTimeOffset midpoint = Midpoint(start, end);
        string body = JsonSerializer.Serialize(new
        {
            wire_version = 1,
            epoch = grant.Epoch,
            sequence = 1,
            start,
            end,
            count = 2,
            disposition = "complete",
            proof = grant.Proof,
            observations = new[]
            {
                new { boundary = "http_probe", operation = "health.http", outcome = "success", observed_at = midpoint, duration_ms = (int?)8, failure_category = (string?)null },
                new { boundary = "frontend_diagnostic", operation = "framework.render.home", outcome = "system_failure", observed_at = midpoint, duration_ms = (int?)null, failure_category = (string?)"runtime" },
            },
        });

        Assert.Equal(400, (await ExecuteAsync(Collector(), body.Replace("\"duration_ms\":null", "\"duration_ms\":10", StringComparison.Ordinal), Credential, start: false)).Status);
        Assert.Equal(200, (await ExecuteAsync(Collector(), body, Credential, start: false)).Status);
        Assert.Equal(2L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));

        SummaryReadOutcome summary = await RuntimeStore.ReadSummaryAsync("frontend", null, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.IsType<OperationSummary>(summary.Summary);
        Assert.Equal(0, summary.Summary.Completed);
        Assert.Equal(0, summary.Summary.Failures);
        Assert.Null(summary.Summary.P95DurationMs);
        Assert.Null(summary.Summary.FailureRate);
        CoverageReadOutcome read = await RuntimeStore.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.Contains(Assert.IsType<SourceCoverage>(read.Coverage).Intervals, interval => interval.Kind == "zero_traffic");
    }

    [Fact]
    public async Task CompletionAtTheSealCutoffIsRetainedAsTrafficInItsOwningInterval()
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"backend":["backend-1"]}""");
        (LaunchGrant grant, ActivationOutcome activation) = await ReserveAndActivateAsync("backend", "backend-1");
        Assert.Equal("active", activation.Status);
        (DateTimeOffset start, DateTimeOffset cutoff) = await LiveWindowAsync("backend", "backend-1");
        FixedSealClock sampleClock = new() { UtcNow = cutoff };
        OperationalHealthObservations sink = new(sampleClock);
        sink.Record("backend_rest", "account.current", "success");
        var first = sink.Seal(start);
        Assert.Empty(first.Items);
        Assert.Equal("complete", first.Disposition);

        (_, sampleClock.UtcNow) = await LiveWindowAsync("backend", "backend-1", after: cutoff);
        var second = sink.Seal(first.End);
        Assert.Equal(first.End, Assert.Single(second.Items).ObservedAt);
        Assert.Equal("complete", second.Disposition);

        JsonSerializerOptions json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        async Task AppendAsync(long sequence, DateTimeOffset from, (DateTimeOffset End, OperationalObservation[] Items, string Disposition) slice)
        {
            string body = JsonSerializer.Serialize(slice.Items, json);
            BatchOutcome batch = await RuntimeStore.AppendBatchAsync("backend", "backend-1", grant.Epoch, grant.Proof, sequence,
                from, slice.End, slice.Items.Length, slice.Disposition, OperationalHealthStore.HashProof(body), body, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
            Assert.True(batch.Status == "accepted", $"Unexpected slice disposition: {batch.Status}/{batch.Reason}");
        }

        await AppendAsync(1, start, first);
        await AppendAsync(2, first.End, second);
        CoverageReadOutcome read = await RuntimeStore.ReadCoverageAsync("backend", "backend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, first.End, second.End);
        var intervals = Assert.IsType<SourceCoverage>(read.Coverage).Intervals;
        Assert.Contains(intervals, interval => interval.Kind == "covered");
        Assert.DoesNotContain(intervals, interval => interval.Kind == "zero_traffic");
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation WHERE operation = 'account.current'"));
    }

    private sealed class FixedSealClock : IOperationalHealthClock
    {
        public DateTimeOffset UtcNow { get; set; }
        public string GuardId => "unused";
        public long MonotonicMs => 0;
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
                    operation = "page.home.data",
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

        string customerOnSuccess = valid.Replace(
            "\"correlation_ref\":null",
            "\"correlation_ref\":null,\"customer_ref\":\"33333333-3333-4333-8333-333333333333\"",
            StringComparison.Ordinal);
        Assert.Equal(400, (await ExecuteAsync(collector, customerOnSuccess, Credential, start: false)).Status);

        (int freeOperation, _) = await ExecuteAsync(
            collector,
            valid.Replace("\"page.home.data\"", "\"customer supplied text\"", StringComparison.Ordinal),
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
                operation = "page.home.data",
                outcome,
                status = 200,
                duration_ms = 10,
                failure_category = outcome == "system_failure" ? "runtime" : null,
                correlation_ref = (string?)null,
                observed_at = start + TimeSpan.FromTicks((end - start).Ticks * (index + 1) / (count + 1)),
            }).ToArray(),
        });

    private static async Task<(int Status, string Body)> ExecuteAsync(OperationalHealthCollector collector,
                                                                     string json,
                                                                     string? credential,
                                                                     bool start,
                                                                     string? assignment = "test-deployment:frontend-1")
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        if (credential is not null)
        {
            context.Request.Headers[OperationalHealthNames.CredentialHeader] = credential;
        }
        if (start && assignment is not null)
        {
            context.Request.Headers[Brand.OperationalHealthAssignmentHeader] = assignment;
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
