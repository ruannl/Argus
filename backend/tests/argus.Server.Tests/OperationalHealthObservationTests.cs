using System.Diagnostics;
using argus.Server.Configuration;
using argus.Server.Imports;
using argus.Server.OperationalHealth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace argus.Server.Tests;

public sealed class OperationalHealthObservationTests
{
    [Fact]
    public void EveryBusinessRouteHasOneFixedLabelAndProbeRoutesHaveNone()
    {
        using KitFactory factory = new();
        using HttpClient client = factory.CreateClient();
        Endpoint[] endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.ToArray();
        RouteEndpoint read = Assert.Single(endpoints.OfType<RouteEndpoint>(), endpoint => endpoint.RoutePattern.RawText == "/v1/admin/operational-health");
        Assert.Null(read.Metadata.GetMetadata<OperationalRoute>());
        RouteEndpoint[] business = endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint != read && endpoint.RoutePattern.RawText?.StartsWith("/v1/", StringComparison.Ordinal) == true).ToArray();
        Assert.True(business.Length > 60);
        string[] operations = business.Select(endpoint => Assert.Single(endpoint.Metadata.GetOrderedMetadata<OperationalRoute>()).Operation).ToArray();
        Assert.Equal(operations.Length, operations.Distinct().Count());
        Assert.All(endpoints.OfType<RouteEndpoint>().Except(business), endpoint => Assert.Null(endpoint.Metadata.GetMetadata<OperationalRoute>()));
        Assert.All(operations.Where(label => label != "billing.webhook"),
                   label => Assert.True(OperationalHealthOperations.FrontendAccepts("frontend_call", label), label));
    }

    [Theory]
    [InlineData(200, "success", null)]
    [InlineData(400, "expected_refusal", "validation")]
    [InlineData(403, "expected_refusal", "access")]
    [InlineData(409, "expected_refusal", "lifecycle")]
    [InlineData(429, "expected_refusal", "rate_limit")]
    [InlineData(500, "system_failure", "runtime")]
    public async Task StatusIsClassifiedOnceAndTrustedCorrelationIsIndependentOfRequestId(int status, string outcome, string? category)
    {
        TestEnvironment.Configure();
        AppSettings settings = AppSettings.Load();
        OperationalHealthObservations sink = new(new OperationalHealthProcessClock());
        string trustedRef = Guid.NewGuid().ToString("N");
        DefaultHttpContext context = RoutedContext();
        context.Request.Headers["X-Request-Id"] = "arbitrary-request-id";
        context.Request.Headers[Brand.OperationalHealthCorrelationHeader] = trustedRef;
        context.Request.Headers[Brand.ApplicationSecretHeader] = settings.ApiSecret;
        await OperationalHealthRest.ObserveAsync(context, current =>
        {
            current.Response.StatusCode = status;
            return Task.CompletedTask;
        }, settings, sink);
        OperationalObservation sample = Assert.Single(sink.Queue.Drain(2));
        Assert.Equal(outcome, sample.Outcome);
        Assert.Equal(category, sample.FailureCategory);
        Assert.Equal(trustedRef, sample.CorrelationRef);
        Assert.Equal(status, sample.Status);
    }

    [Fact]
    public async Task UntrustedCorrelationEscapedExceptionAndCancellationAreDistinct()
    {
        TestEnvironment.Configure();
        AppSettings settings = AppSettings.Load();
        OperationalHealthObservations sink = new(new OperationalHealthProcessClock());
        DefaultHttpContext failed = RoutedContext();
        failed.Request.Headers[Brand.OperationalHealthCorrelationHeader] = Guid.NewGuid().ToString("N");
        InvalidOperationException fault = new("private-exception-text");
        Assert.Same(fault, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OperationalHealthRest.ObserveAsync(failed, _ => throw fault, settings, sink)));
        OperationalObservation failure = Assert.Single(sink.Queue.Drain(2));
        Assert.Null(failure.CorrelationRef);
        Assert.Equal("system_failure", failure.Outcome);
        Assert.DoesNotContain(fault.Message, failure.ToString(), StringComparison.Ordinal);

        DefaultHttpContext cancelled = RoutedContext();
        cancelled.RequestAborted = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => OperationalHealthRest.ObserveAsync(cancelled, _ =>
            Task.FromException(new OperationCanceledException()), settings, sink));
        OperationalObservation aborted = Assert.Single(sink.Queue.Drain(2));
        Assert.Null(aborted.Status);
        Assert.Equal("cancelled", aborted.Outcome);
    }

    [Fact]
    public async Task CustomerReferenceIsAttachedOnlyToSystemFailures()
    {
        TestEnvironment.Configure();
        AppSettings settings = AppSettings.Load();
        OperationalHealthObservations sink = new(new OperationalHealthProcessClock());
        Guid customerId = Guid.NewGuid();

        DefaultHttpContext failed = RoutedContext();
        await OperationalHealthRest.ObserveAsync(failed, current =>
        {
            OperationalHealthCustomer.Set(current, customerId);
            current.Response.StatusCode = 500;
            return Task.CompletedTask;
        }, settings, sink);
        OperationalObservation failure = Assert.Single(sink.Queue.Drain(2));
        Assert.Equal("system_failure", failure.Outcome);
        Assert.Equal(customerId, failure.CustomerRef);

        DefaultHttpContext succeeded = RoutedContext();
        await OperationalHealthRest.ObserveAsync(succeeded, current =>
        {
            OperationalHealthCustomer.Set(current, customerId);
            current.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, settings, sink);
        OperationalObservation success = Assert.Single(sink.Queue.Drain(2));
        Assert.Equal("success", success.Outcome);
        Assert.Null(success.CustomerRef);
    }

    [Fact]
    public void CollectionFaultAndOverflowAreOutOfBandAndMarkPartial()
    {
        BrokenClock clock = new();
        OperationalHealthObservations sink = new(clock);
        sink.Record("backend_rest", "account.current", "success");
        Assert.Equal("partial", sink.Queue.DrainSlice(10).Disposition);
        clock.Throw = false;
        for (int i = 0; i <= OperationalHealthNames.MaxObservationsPerSlice; i++)
        {
            sink.Record("backend_rest", "account.current", "success");
        }

        Assert.Equal(1, sink.Queue.Dropped);
        (IReadOnlyList<OperationalObservation> items, string disposition) = sink.Queue.DrainSlice(OperationalHealthNames.MaxObservationsPerSlice);
        Assert.Equal(OperationalHealthNames.MaxObservationsPerSlice, items.Count);
        Assert.Equal("partial", disposition);
    }

    [Fact]
    public async Task CompletionContendingWithTheSealDoesNotWaitOrMakeTheOwningIntervalQuiet()
    {
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        DateTimeOffset cutoff = start.AddSeconds(10);
        TaskCompletionSource sealing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim resume = new();
        CallbackClock clock = new(() => cutoff);
        OperationalHealthObservations sink = new(clock);
        sink.Record("backend_rest", "account.current", "success");

        clock.Read = () =>
        {
            sealing.TrySetResult();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(10)), "Sealing did not resume.");
            return cutoff;
        };
        Task<(DateTimeOffset End, OperationalObservation[] Items, string Disposition)> seal = Task.Run(() => sink.Seal(start));
        try
        {
            await sealing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Run(() => sink.Record("backend_rest", "account.current", "success")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, sink.Queue.Dropped);
        }
        finally
        {
            resume.Set();
        }

        var first = await seal;
        Assert.Empty(first.Items);
        Assert.Equal("partial", first.Disposition);
        clock.Read = () => cutoff.AddSeconds(10);
        var second = sink.Seal(first.End);
        Assert.Equal("partial", second.Disposition);
        Assert.Equal(cutoff, Assert.Single(second.Items).ObservedAt);
        clock.Read = () => cutoff.AddSeconds(20);
        Assert.Equal("complete", sink.Seal(second.End).Disposition);
    }

    [Fact]
    public void CoverageFloorDiscardsPreAcknowledgementSamplesEvenAtTheSameTimestamp()
    {
        DateTimeOffset at = DateTimeOffset.UnixEpoch;
        CallbackClock clock = new(() => at);
        OperationalHealthObservations sink = new(clock);
        sink.Record("backend_rest", "account.login", "success");
        DateTimeOffset start = sink.BeginCoverage();
        sink.Record("backend_rest", "account.current", "success");
        clock.Read = () => at.AddSeconds(10);

        var slice = sink.Seal(start);
        Assert.Equal("partial", slice.Disposition);
        Assert.Equal("account.current", Assert.Single(slice.Items).Operation);
    }

    [Fact]
    public void ProducerSealMarginCoversGuardDisagreementAndExplicitSealKeepsBoundaryEvents()
    {
        Assert.True(OperationalHealthNames.ProducerSealMargin > OperationalHealthNames.ClockDisagreementTolerance);
        DateTimeOffset start = DateTimeOffset.UnixEpoch;
        DateTimeOffset cutoff = start.AddSeconds(7);
        CallbackClock clock = new(() => start);
        OperationalHealthObservations sink = new(clock);
        sink.Record("backend_rest", "account.current", "success");
        clock.Read = () => cutoff;
        sink.Record("backend_rest", "account.current", "success");

        var first = sink.SealUntil(start, cutoff);
        Assert.Equal(cutoff, first.End);
        Assert.Equal(start, Assert.Single(first.Items).ObservedAt);
        Assert.Equal("complete", first.Disposition);
        clock.Read = () => cutoff.AddSeconds(5);
        var second = sink.SealUntil(first.End, cutoff.AddSeconds(5));
        Assert.Equal(cutoff, Assert.Single(second.Items).ObservedAt);
        Assert.Equal("complete", second.Disposition);
    }

    [Fact]
    public async Task ProbeChecksOnlyItsOwnListenerAndUsesAnIndependentRuntimeDatabaseConnection()
    {
        string url = TestEnvironment.RequireTestDatabaseUrl();
        await DatabaseRoleFixture.EnsureAsync(url);
        string runtime = DatabaseRoleFixture.RuntimeUrl(url);
        await using WebApplication app = WebApplication.CreateSlimBuilder().Build();
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        TaskCompletionSource<OperationalHealthProbes> owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IResult> PingAsync(HttpContext context) => (await owner.Task).Ping(context);
        app.MapGet(OperationalHealthNames.PingPath, (Func<HttpContext, Task<IResult>>)PingAsync);
        await app.StartAsync();
        string origin = Assert.Single(app.Urls);
        int port = new Uri(origin).Port;

        OperationalHealthProbes own = new(runtime, origin, port);
        owner.SetResult(own);
        OperationalHealthObservations sink = new(new OperationalHealthProcessClock());
        await own.RunAsync(sink, CancellationToken.None);
        Assert.Equal(["http_probe", "database_probe"], sink.Queue.Drain(2).Select(item => item.Boundary));
        await own.RunAsync(sink, CancellationToken.None);
        Assert.All(sink.Queue.Drain(2), item => Assert.Equal("success", item.Outcome));

        // A responding peer's listener cannot produce a successful sample for a
        // different process, even if deployment configuration points at it.
        UriBuilder unreachableDatabase = new(runtime) { Path = "/missing-probe-database" };
        OperationalHealthProbes foreign = new(unreachableDatabase.Uri.AbsoluteUri, origin, port);
        await foreign.RunAsync(sink, CancellationToken.None);
        IReadOnlyList<OperationalObservation> failures = sink.Queue.Drain(2);
        Assert.Equal(2, failures.Count);
        Assert.All(failures, item =>
        {
            Assert.Equal("system_failure", item.Outcome);
            Assert.Equal("probe_failed", item.FailureCategory);
            Assert.DoesNotContain("missing-probe-database", item.ToString(), StringComparison.Ordinal);
        });

        // No configured same-instance check is absent evidence, not a success.
        OperationalHealthProbes missing = new(runtime, origin, port + 1);
        await missing.RunAsync(sink, CancellationToken.None);
        Assert.Equal("database_probe", Assert.Single(sink.Queue.Drain(2)).Boundary);
    }

    [Fact]
    public async Task ParserProcessDoesNotInheritProofRegistryOrRuntimeCredentials()
    {
        ProcessStartInfo child = new("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        child.ArgumentList.Add("-c");
        child.ArgumentList.Add("""
            cat >/dev/null
            test -z "${ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF+x}${ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS+x}${ARGUS_DATABASE_URL+x}" || exit 7
            printf '%s' '{"ok":false,"reason":"encrypted_pdf","statement":null}'
            """);
        child.Environment["ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF"] = "synthetic-launch-sentinel";
        child.Environment["ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS"] = "synthetic-registry-sentinel";
        child.Environment["ARGUS_DATABASE_URL"] = "synthetic-runtime-sentinel";
        using PdfParserRunner runner = new(() => child);
        PdfChildRequestOptions options = new(null, null, null, 2_000);
        StatementRejectedException refused = await Assert.ThrowsAsync<StatementRejectedException>(() => runner.ParseAsync([1], options));
        Assert.Equal(ParserReasons.EncryptedPdf, refused.Reason);
        Assert.Equal(ParserRejection.Input, refused.Provenance);

        child.ArgumentList[1] = "cat >/dev/null; exit 7";
        StatementRejectedException failed = await Assert.ThrowsAsync<StatementRejectedException>(() => runner.ParseAsync([1], options));
        Assert.Equal(ParserReasons.UnsupportedLayout, failed.Reason);
        Assert.Equal(ParserRejection.Internal, failed.Provenance);
    }

    private static DefaultHttpContext RoutedContext()
    {
        DefaultHttpContext context = new();
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(new OperationalRoute("account.current")), "test"));

        return context;
    }

    private sealed class BrokenClock : IOperationalHealthClock
    {
        internal bool Throw { get; set; } = true;
        public string GuardId => "test";
        public DateTimeOffset UtcNow => Throw ? throw new InvalidOperationException("private-clock-sentinel") : DateTimeOffset.UtcNow;
        public long MonotonicMs => 0;
    }

    private sealed class CallbackClock(Func<DateTimeOffset> read) : IOperationalHealthClock
    {
        internal Func<DateTimeOffset> Read { get; set; } = read;
        public string GuardId => "test";
        public DateTimeOffset UtcNow => Read();
        public long MonotonicMs => 0;
    }
}
