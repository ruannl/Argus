using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using argus.Server.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace argus.Server.Tests;

public sealed class OperationalHealthReadTests : OperationalHealthTestBase
{
    private const string PathName = "/v1/admin/operational-health";
    private static readonly Guid _failureCustomer = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private readonly string _session = Tokens.NewToken();
    private readonly Guid _customer = Guid.NewGuid();
    private int _resolutions;

    protected override string CreateSchemaName() => OperationalHealthNames.Schema;

    public override async Task InitializeAsync()
    {
        // Prepare the business database before creating the canonical telemetry
        // schema; the baseline intentionally permits only the canonical
        // telemetry namespace on an existing installation.
        TestEnvironment.Configure();
        await base.InitializeAsync();
    }

    private async Task<HttpClient> AdminClientAsync(KitFactory factory, Func<Task>? beforeFinal = null)
    {
        WebApplicationFactory<Program> server = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(_ =>
            {
                _resolutions++;

                return new OperationalHealthStore(RuntimeDatabaseUrl, Schema, Deployment) { Clock = Clock, BeforeFinalReadCheck = beforeFinal };
            })));
        HttpClient client = server.CreateClient();
        await ExecuteAdminSqlAsync($"""
            INSERT INTO customers(id, canonical_email, password_hash, is_admin, created_at, updated_at)
            VALUES ('{_customer}', '{_customer}@example.test', 'unused', true, now(), now());
            INSERT INTO sessions(id, customer_id, token_hash, expires_at, last_seen_at, created_at)
            VALUES (gen_random_uuid(), '{_customer}', '{Tokens.HashToken(_session)}', now()+interval '1 hour', now(), now());
            """);
        client.DefaultRequestHeaders.Add(Brand.ApplicationSecretHeader, TestEnvironment.ApiSecret);
        client.DefaultRequestHeaders.Add(Brand.SessionHeader, _session);
        Assert.True((await QualifyClockAsync()).Allowed);

        return client;
    }

    private static async Task RefusedAsync(HttpClient client, HttpStatusCode status, string suffix = "")
    {
        using HttpResponseMessage response = await client.GetAsync(PathName + suffix);
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        string text = await response.Content.ReadAsStringAsync();
        Assert.Equal(status switch
        {
            HttpStatusCode.BadRequest => """{"error":"invalid_request"}""",
            HttpStatusCode.Unauthorized => """{"error":"unauthorized"}""",
            _ => "",
        }, text);
    }

    private static async Task<JsonElement> SnapshotAsync(HttpClient client, string suffix = "")
    {
        using HttpResponseMessage response = await client.GetAsync(PathName + suffix);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return document.RootElement.Clone();
    }

    [Fact]
    public async Task InitialDenialDoesNotResolveStoreOrDiscloseQueryValidation()
    {
        using KitFactory factory = new();
        using HttpClient client = await AdminClientAsync(factory);
        client.DefaultRequestHeaders.Remove(Brand.ApplicationSecretHeader);
        await RefusedAsync(client, HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add(Brand.ApplicationSecretHeader, "wrong");
        await RefusedAsync(client, HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Remove(Brand.ApplicationSecretHeader);
        client.DefaultRequestHeaders.Add(Brand.ApplicationSecretHeader, TestEnvironment.ApiSecret);
        client.DefaultRequestHeaders.Add("Origin", "https://wrong.test");
        await RefusedAsync(client, HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Remove(Brand.SessionHeader);
        await RefusedAsync(client, HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add(Brand.SessionHeader, "invalid");
        await RefusedAsync(client, HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Remove(Brand.SessionHeader);
        client.DefaultRequestHeaders.Add(Brand.SessionHeader, _session);
        await ExecuteAdminSqlAsync($"UPDATE customers SET is_admin=false WHERE id='{_customer}'");
        await RefusedAsync(client, HttpStatusCode.Forbidden, "?admin=true");
        await ExecuteAdminSqlAsync($"UPDATE customers SET is_admin=true WHERE id='{_customer}'");
        foreach (string update in new[] { "last_seen_at=now()-interval '30 minutes'", "last_seen_at=now(), expires_at=now()", "expires_at=now()+interval '1 hour', revoked_at=now()" })
        {
            await ExecuteAdminSqlAsync($"UPDATE sessions SET {update} WHERE customer_id='{_customer}'");
            await RefusedAsync(client, HttpStatusCode.Unauthorized);
        }

        Assert.Equal(0, _resolutions);
    }

    [Theory]
    [InlineData("role", false, HttpStatusCode.Forbidden)]
    [InlineData("role", true, HttpStatusCode.Forbidden)]
    [InlineData("revocation", false, HttpStatusCode.Unauthorized)]
    [InlineData("revocation", true, HttpStatusCode.Unauthorized)]
    [InlineData("expiry", false, HttpStatusCode.Unauthorized)]
    [InlineData("expiry", true, HttpStatusCode.Unauthorized)]
    [InlineData("binding", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("binding", true, HttpStatusCode.ServiceUnavailable)]
    [InlineData("version", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("version", true, HttpStatusCode.ServiceUnavailable)]
    [InlineData("incident", false, HttpStatusCode.ServiceUnavailable)]
    [InlineData("incident", true, HttpStatusCode.ServiceUnavailable)]
    public async Task FinalAdmissionDiscardsAssembledFreshOrSavedPage(string change, bool savedCursor, HttpStatusCode status)
    {
        using KitFactory factory = new();
        bool changed = false;
        bool armed = !savedCursor;
        using HttpClient client = await AdminClientAsync(factory, async () =>
        {
            if (!armed)
            {
                return;
            }

            armed = false;
            await ExecuteAdminSqlAsync(change switch
            {
                "role" => $"UPDATE customers SET is_admin=false WHERE id='{_customer}'",
                "revocation" => $"UPDATE sessions SET revoked_at=now() WHERE customer_id='{_customer}'",
                "expiry" => $"UPDATE sessions SET expires_at=now() WHERE customer_id='{_customer}'",
                "binding" => $"UPDATE {Schema}.deployment SET deployment_ref='other'",
                "version" => $"UPDATE {Schema}.schema_version SET version=2",
                _ => $"UPDATE {Schema}.clock_state SET incident=true",
            });
            changed = true;
        });
        await SeedHistoryAsync();
        string suffix = "";
        if (savedCursor)
        {
            JsonElement firstPage = await SnapshotAsync(client);
            suffix = "?cursor=" + Uri.EscapeDataString(firstPage.GetProperty("next_cursor").GetString()!);
            armed = true;
        }

        await RefusedAsync(client, status, suffix);
        Assert.True(changed);
        if (status == HttpStatusCode.ServiceUnavailable)
        {
            changed = false;
            await RefusedAsync(client, status);
            Assert.False(changed);
        }
    }

    [Fact]
    public async Task PassivePollsDoNotPostponeIdleExpiry()
    {
        using KitFactory factory = new();
        using HttpClient client = await AdminClientAsync(factory);
        await ExecuteAdminSqlAsync($"UPDATE sessions SET last_seen_at=now()-interval '29 minutes 58 seconds' WHERE customer_id='{_customer}'");
        string stamp = $"SELECT (extract(epoch FROM last_seen_at)*1000000)::bigint FROM sessions WHERE customer_id='{_customer}'";
        long original = await ScalarOwnerAsync(stamp);
        Assert.Empty((await SnapshotAsync(client)).GetProperty("sources").EnumerateArray());
        await SnapshotAsync(client);
        Assert.Equal(original, await ScalarOwnerAsync(stamp));
        await Task.Delay(2100);
        await RefusedAsync(client, HttpStatusCode.Unauthorized);
    }

    private async Task SeedHistoryAsync()
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddHours(-1), Clock.UtcNow.AddHours(1), """{"backend":["b","missing"],"frontend":["f"]}""");
        (LaunchGrant grant, _) = await ReserveAndActivateAsync("backend", "b");
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync("backend", "b");
        DateTimeOffset observed = Midpoint(start, end);
        OperationalHealthObservations sink = new(Clock);
        Clock.FixedUtc = observed;
        BackendObservation attempt = new(sink, new string('a', 32));
        attempt.Import(ImportMilestone.FirstCommit);
        attempt.Complete("imports.commit", 500, true);
        BackendObservation replay = new(sink, null);
        replay.Import(ImportMilestone.ReceiptReplay);
        replay.Complete("imports.commit", 200, false);
        replay.Import(ImportMilestone.Inspected);
        replay.Import(ImportMilestone.Prepared);
        sink.Record("backend_rest", "imports.inspect", "expected_refusal", 409, 9, "lifecycle");
        sink.Record("backend_rest", "imports.prepare", "system_failure", 500, 11, "parser_internal", customerRef: _failureCustomer);
        sink.Record("backend_rest", "accounts.list", "cancelled");
        sink.Record("database_probe", "health.database", "system_failure", durationMs: 3, category: "probe_failed");
        for (int i = 1; i <= 40; i++)
        {
            sink.Record("backend_rest", "account.current", i <= 30 ? "system_failure" : "success", i <= 30 ? 500 : 200, i, i <= 30 ? "runtime" : null);
        }

        Clock.FixedUtc = null;
        IReadOnlyList<OperationalObservation> items = sink.Queue.DrainSlice(100).Items;
        string payload = JsonSerializer.Serialize(items, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        BatchOutcome result = await RuntimeStore.AppendBatchAsync("backend", "b", grant.Epoch, grant.Proof, 1, start, end, items.Count, "complete", Hash(payload), payload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("accepted", result.Status);
    }

    [Fact]
    public async Task BoundariesAndInstancesNeverShareDenominators()
    {
        using KitFactory factory = new();
        using HttpClient client = await AdminClientAsync(factory);
        foreach (string instance in new[] { "one", "two" })
        {
            (LaunchGrant grant, _) = await ReserveAndActivateAsync("frontend", instance);
            (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync("frontend", instance);
            Clock.FixedUtc = Midpoint(start, end);
            OperationalHealthObservations observations = new(Clock);
            observations.Record("frontend_operation", "page.admin.data", "success", 200, 4);
            observations.Record("frontend_call", "account.current", "system_failure", null, 20, "transport");
            observations.Record("frontend_call", "account.current", "expected_refusal", 401, 3, "access");
            observations.Record("frontend_call", "account.current", "expected_refusal", 400, 8, "validation");
            observations.Record("frontend_call", "account.current", "expected_refusal", 429, 12, "rate_limit");
            observations.Record("frontend_call", "account.current", "unknown_completion");
            observations.Record("frontend_diagnostic", "framework.render.admin", "system_failure", category: "runtime");
            Clock.FixedUtc = null;
            IReadOnlyList<OperationalObservation> items = observations.Queue.DrainSlice(100).Items;
            string payload = JsonSerializer.Serialize(items, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
            BatchOutcome result = await RuntimeStore.AppendBatchAsync("frontend", instance, grant.Epoch, grant.Proof, 1, start, end, items.Count, "complete", Hash(payload), payload, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
            Assert.Equal("accepted", result.Status);
        }

        JsonElement snapshot = await SnapshotAsync(client);
        Assert.Equal("unknown", snapshot.GetProperty("membership").GetString());
        Assert.Equal(2, snapshot.GetProperty("sources").GetArrayLength());
        JsonElement[] rows = snapshot.GetProperty("metrics").EnumerateArray().ToArray();
        Assert.Equal(6, rows.Length);
        foreach (JsonElement row in rows)
        {
            int instances = row.GetProperty("instance").ValueKind == JsonValueKind.Null ? 2 : 1;
            if (row.GetProperty("boundary").GetString() == "frontend_operation")
            {
                Assert.Equal(instances, row.GetProperty("completed").GetInt32());
                Assert.Equal(0, row.GetProperty("failures").GetInt32());
                continue;
            }

            Assert.Equal("frontend_call", row.GetProperty("boundary").GetString());
            Assert.Equal(instances * 5, row.GetProperty("total").GetInt32());
            Assert.Equal(instances * 4, row.GetProperty("completed").GetInt32());
            Assert.Equal(0.25, row.GetProperty("failure_rate").GetDouble());
            foreach (string field in new[] { "unknown", "access", "validation", "rate_limit", "failures" })
            {
                Assert.Equal(instances, row.GetProperty(field).GetInt32());
            }
        }
    }

    [Fact]
    public async Task ExactWindowsAndSafeScopedKeysetPages()
    {
        using KitFactory factory = new();
        using HttpClient client = await AdminClientAsync(factory);
        await SeedHistoryAsync();
        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.observation(slice_id,service,instance_ref,boundary,operation,outcome,duration_ms,observed_at)
            SELECT s.slice_id,'backend','b','backend_rest','account.login','success',n,now()-n*interval '1 minute'
              FROM {Schema}.coverage_status s CROSS JOIN unnest(ARRAY[10,30,90,1500,10081]) n;
            """);
        foreach ((string window, int count) in new[] { ("15m", 1), ("1h", 2), ("24h", 3), ("7d", 4) })
        {
            JsonElement snapshot = await SnapshotAsync(client, window == "1h" ? "" : "?window=" + window);
            Assert.Equal(window, snapshot.GetProperty("window").GetString());
            Assert.Equal(TimeSpan.Zero, snapshot.GetProperty("as_of").GetDateTimeOffset().Offset);
            Assert.Equal(TimeSpan.Zero, snapshot.GetProperty("failures")[0].GetProperty("observed_at").GetDateTimeOffset().Offset);
            JsonElement Metric(string name) => snapshot.GetProperty("metrics").EnumerateArray().Single(m => m.GetProperty("operation").GetString() == name && m.GetProperty("instance").ValueKind == JsonValueKind.Null);
            Assert.Equal(count, Metric("account.login").GetProperty("completed").GetInt32());
            Assert.Equal(38, Metric("account.current").GetProperty("p95_ms").GetInt32());
            Assert.Equal(0.75, Metric("account.current").GetProperty("failure_rate").GetDouble());
            Assert.Equal(JsonValueKind.Null, Metric("accounts.list").GetProperty("p95_ms").ValueKind);
            Assert.Equal(JsonValueKind.Null, Metric("accounts.list").GetProperty("failure_rate").ValueKind);
            Assert.Equal(1, Metric("imports.inspect").GetProperty("lifecycle").GetInt32());
            Assert.Equal(3, snapshot.GetProperty("sources").GetArrayLength());
            foreach (string group in new[] { "inspected", "prepared", "first_commits", "replays", "rejections", "failures" })
            {
                Assert.Equal(1, snapshot.GetProperty("imports").GetProperty(group).GetInt32());
            }
        }

        const string filters = "?service=backend&operation=account.current&category=runtime";
        JsonElement first = await SnapshotAsync(client, filters);
        string cursor = first.GetProperty("next_cursor").GetString()!;
        JsonElement second = await SnapshotAsync(client, filters + "&cursor=" + cursor);
        Assert.Equal(first.GetProperty("to").GetString(), second.GetProperty("to").GetString());
        Assert.Equal(25, first.GetProperty("failures").GetArrayLength());
        Assert.Equal(5, second.GetProperty("failures").GetArrayLength());
        Assert.Equal(Enumerable.Range(1, 30).Reverse(), new[] { first, second }.SelectMany(page => page.GetProperty("failures").EnumerateArray()).Select(row => row.GetProperty("duration_ms").GetInt32()));
        JsonElement post = await SnapshotAsync(client, "?category=post_commit_response");
        Assert.Equal(first.GetProperty("metrics").GetRawText(), post.GetProperty("metrics").GetRawText());
        JsonElement failure = Assert.Single(post.GetProperty("failures").EnumerateArray());
        Assert.Equal(["boundary", "category", "correlation_ref", "customer_ref", "duration_ms", "instance", "observed_at", "operation", "outcome", "service", "status"], failure.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("imports.commit", failure.GetProperty("operation").GetString());
        Assert.Equal(JsonValueKind.Null, failure.GetProperty("customer_ref").ValueKind);
        JsonElement parserFailure = Assert.Single(
            (await SnapshotAsync(client, "?category=parser_internal")).GetProperty("failures").EnumerateArray());
        Assert.Equal(_failureCustomer, parserFailure.GetProperty("customer_ref").GetGuid());
        foreach (string bad in new[] { "?cursor=" + cursor, filters + "&cursor=" + cursor + "x", "?window=1h&window=7d", "?operation=private", "?category=private", "?service=private", "?deployment=other", "?cursor=" + new string('x', 512) })
        {
            await RefusedAsync(client, HttpStatusCode.BadRequest, bad);
        }

        JsonElement week = await SnapshotAsync(client, "?window=7d");
        string weekPage = "?window=7d&cursor=" + week.GetProperty("next_cursor").GetString();
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.observation SET observed_at=now()-interval '7 days 1 second' WHERE duration_ms=1 AND operation='account.current'");
        JsonElement clipped = await SnapshotAsync(client, weekPage);
        Assert.True(clipped.GetProperty("from").GetDateTimeOffset() > week.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(7, clipped.GetProperty("failures").GetArrayLength());
        Assert.DoesNotContain(clipped.GetProperty("failures").EnumerateArray(), row => row.GetProperty("operation").GetString() == "account.current" && row.GetProperty("duration_ms").GetInt32() == 1);
        await RefusedAsync(client, HttpStatusCode.BadRequest, "?window=24h&cursor=" + week.GetProperty("next_cursor").GetString());
        await ExecuteOwnerSqlAsync($"UPDATE {Schema}.clock_state SET incident=true");
        await RefusedAsync(client, HttpStatusCode.ServiceUnavailable, filters + "&cursor=" + cursor);
        await RefusedAsync(client, HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task FullQueueAndSkippedFlushCannotBecomeQuietOnRecovery()
    {
        BoundedTelemetryQueue<int> queue = new(1);
        Assert.True(queue.TryEnqueue(1));
        Assert.False(queue.TryEnqueue(2));
        Assert.Equal(1, queue.Dropped);
        Assert.Equal(1, queue.Count);
        (IReadOnlyList<int> items, string overflow) = queue.DrainSlice(1);
        Assert.Equal([1], items);
        Assert.Equal("partial", overflow);
        queue.MarkInterrupted();
        (IReadOnlyList<int> empty, string skipped) = queue.DrainSlice(1);
        Assert.Empty(empty);
        Assert.Equal("partial", skipped);
        Assert.Equal("complete", queue.DrainSlice(1).Disposition);

        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["frontend-1"]}""");
        (LaunchGrant grant, _) = await ReserveAndActivateAsync("frontend", "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(grant, 1, overflow, items.Count);
        (_, DateTimeOffset recovered) = await AppendWindowAsync(grant, 2, skipped, empty.Count, after: end.AddMilliseconds(1));
        CoverageReadOutcome report = await RuntimeStore.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, recovered);
        Assert.NotNull(report.Coverage);
        Assert.Equal(2, report.Coverage.Intervals.Count(i => i.Kind == "partial"));
        Assert.DoesNotContain(report.Coverage.Intervals, i => i.Kind is "zero_traffic" or "covered");
    }

    [Theory]
    [InlineData("incident")]
    [InlineData("deployment")]
    [InlineData("version")]
    public async Task EveryProjectionRechecksAuthorityAfterTheLastQuery(string change)
    {
        await QualifyClockAsync();
        DateTimeOffset end = Clock.UtcNow;
        DateTimeOffset start = end.AddHours(-1);
        int checks = 0;
        OperationalHealthStore store = new(RuntimeDatabaseUrl, Schema, Deployment)
        {
            BeforeFinalReadCheck = () =>
            {
                checks++;

                return ExecuteOwnerSqlAsync(change switch
                {
                    "incident" => $"UPDATE {Schema}.clock_state SET incident = true",
                    "deployment" => $"UPDATE {Schema}.deployment SET deployment_ref = 'other'",
                    _ => $"UPDATE {Schema}.schema_version SET version = 2",
                });
            },
        };
        Task RestoreAsync() => ExecuteOwnerSqlAsync($"""
            UPDATE {Schema}.clock_state SET incident = false;
            UPDATE {Schema}.deployment SET deployment_ref = '{Deployment}';
            UPDATE {Schema}.schema_version SET version = 1;
            """);

        SummaryReadOutcome summary = await store.ReadSummaryAsync("frontend", null, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.Equal("unavailable", summary.Status);
        Assert.Null(summary.Summary);
        await RestoreAsync();
        CoverageReadOutcome coverage = await store.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.Equal("unavailable", coverage.Status);
        Assert.Null(coverage.Coverage);
        await RestoreAsync();
        RosterReport roster = await store.ReadRosterAsync(Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, end);
        Assert.Equal("unavailable", roster.Membership);
        Assert.Empty(roster.Entries);
        Assert.Equal(3, checks);
    }

    [Theory]
    [InlineData("UPDATE {0}.deployment SET deployment_ref = 'other'")]
    [InlineData("UPDATE {0}.schema_version SET version = 2")]
    [InlineData("UPDATE {0}.clock_state SET incident = true")]
    public async Task SummaryCannotUseRowsAfterItsClockAdmissionLosesAuthority(string change)
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync("frontend", "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(grant, 1, "complete", 1);
        await ExecuteOwnerSqlAsync($"""
            CREATE FUNCTION {Schema}.change_after_guard() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                {string.Format(System.Globalization.CultureInfo.InvariantCulture, change, Schema)};
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER after_guard AFTER UPDATE OF fence ON {Schema}.clock_state
              FOR EACH ROW EXECUTE FUNCTION {Schema}.change_after_guard();
            """);
        SummaryReadOutcome result = await RuntimeStore.ReadSummaryAsync("frontend", "test.operation", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.Null(result.Summary);
        Assert.Equal("unavailable", result.Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ReplacementMakesOnlyAffectedSlicesIncompleteEvenAfterActivation(int count)
    {
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["frontend-1"]}""");
        (LaunchGrant grant, _) = await ReserveAndActivateAsync("frontend", "frontend-1");
        (DateTimeOffset start, DateTimeOffset firstEnd) = await AppendWindowAsync(grant, 1, "complete", count);
        LaunchGrant replacement = await MaintenanceStore.ReserveLaunchAsync("frontend", "frontend-1", OperationalHealthNames.LaunchGrantLifetime);
        (DateTimeOffset affected, DateTimeOffset end) = await AppendWindowAsync(grant, 2, "complete", count, after: Clock.UtcNow);

        async Task CheckAsync()
        {
            CoverageReadOutcome result = await RuntimeStore.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
            Assert.NotNull(result.Coverage);
            Assert.Contains(result.Coverage.Intervals, i => i.End <= firstEnd && i.Kind == (count == 0 ? "zero_traffic" : "covered"));
            Assert.DoesNotContain(result.Coverage.Intervals, i => i.End > affected && i.Kind is "covered" or "zero_traffic");
            Assert.Contains(result.Coverage.Intervals, i => i.End > affected && i.Kind == "partial");
        }

        await CheckAsync();
        ActivationOutcome active = await RuntimeStore.ActivateAsync("frontend", "frontend-1", replacement.Generation, replacement.Epoch, replacement.Proof, Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs);
        Assert.Equal("active", active.Status);
        await CheckAsync();
    }

    [Fact]
    public async Task InstallPreservesThePendingIntervalWhenUpgradingLaunchReceipts()
    {
        // Frozen InstallScript SQL from f963804, before guarded reservation
        // and handoff history. Never derive this fixture from the new schema.
        string checkpoint = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "operational-health-f963804.sql"));
        await PersistenceTestSupport.DropSchemaAsync(DatabaseUrl, Schema);
        await ExecuteAdminSqlAsync($"CREATE SCHEMA {Schema} AUTHORIZATION {DatabaseIsolationContract.OwnerRole}");
        await ExecuteOwnerSqlAsync(checkpoint.Replace("__SCHEMA__", Schema).Replace("__RUNTIME__", DatabaseIsolationContract.RuntimeRole));
        Guid epoch = Guid.NewGuid();
        const string proof = "synthetic-checkpoint-proof";
        await ExecuteOwnerSqlAsync($"""
            INSERT INTO {Schema}.schema_version (version) VALUES (1);
            INSERT INTO {Schema}.deployment (deployment_ref) VALUES ('{Deployment}');
            SELECT {Schema}.oh_reserve_launch('{Deployment}', 'frontend', 'frontend-1', '{epoch}', '{OperationalHealthStore.HashProof(proof)}', 120);
            SELECT {Schema}.oh_clock_check('{Deployment}', 'old-guard', clock_timestamp(), 0);
            SELECT {Schema}.oh_activate('{Deployment}', 'frontend', 'frontend-1', 1, '{epoch}', '{OperationalHealthStore.HashProof(proof)}', 'old-guard', clock_timestamp(), 1100);
            SELECT {Schema}.oh_reserve_launch('{Deployment}', 'frontend', 'frontend-1', gen_random_uuid(), 'pending', 120);
            """);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM pg_class WHERE relnamespace = '{Schema}'::regnamespace AND relname = 'handoff'"));
        Assert.Equal(1, await ScalarOwnerAsync($"SELECT count(*) FROM {Schema}.launch_reservation WHERE generation = 2 AND predecessor_generation = 1"));
        long issuedMicros = await ScalarOwnerAsync($"SELECT (extract(epoch FROM issued_at) * 1000000)::bigint FROM {Schema}.launch_reservation WHERE generation = 2");
        DateTimeOffset issued = DateTimeOffset.UnixEpoch.AddTicks(issuedMicros * 10);
        await OperationalHealthStore.InstallAsync(MaintenanceDatabaseUrl, Schema, Deployment);
        Assert.Equal(0, await ScalarOwnerAsync($"SELECT count(*) FROM pg_proc WHERE pronamespace = '{Schema}'::regnamespace AND proname = 'oh_reserve_launch' AND pronargs = 6"));
        Assert.True((await QualifyClockAsync()).Allowed);
        await MaintenanceStore.ApplyInventoryAsync(1, Clock.UtcNow.AddMinutes(-1), Clock.UtcNow.AddHours(1), """{"frontend":["frontend-1"]}""");
        LaunchGrant grant = new(proof, 1, epoch, null, null, issued.AddMinutes(2));
        DateTimeOffset start = await RuntimeStore.ReadActiveSinceAsync("frontend", "frontend-1");
        (_, DateTimeOffset end) = await AppendWindowAsync(grant, 1, "complete", 0);
        CoverageReadOutcome report = await RuntimeStore.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.NotNull(report.Coverage);
        Assert.Contains(report.Coverage.Intervals, i => i.Kind == "zero_traffic" && i.Start == start && i.End == issued);
        Assert.Contains(report.Coverage.Intervals, i => i.Kind == "partial" && i.Start == issued && i.End <= end);
    }

    [Fact]
    public async Task RollingInventorySplitsOneReceiptAtMembershipAndExpiryBoundaries()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync("frontend", "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(grant, 1, "complete", 0);
        DateTimeOffset changed = start.AddMilliseconds(5);
        DateTimeOffset expired = start.AddMilliseconds(10);
        Assert.Equal("applied", (await MaintenanceStore.ApplyInventoryAsync(1, start, changed, """{"frontend":["frontend-1"]}""")).Status);
        Assert.Equal("applied", (await MaintenanceStore.ApplyInventoryAsync(2, changed, expired, """{"frontend":["frontend-2"]}""")).Status);
        CoverageReadOutcome report = await RuntimeStore.ReadCoverageAsync("frontend", "frontend-1", Clock.GuardId, Clock.UtcNow, Clock.MonotonicMs, start, end);
        Assert.NotNull(report.Coverage);
        Assert.Contains(report.Coverage.Intervals, i => i.Start == start && i.End == changed && i.Roster == "expected" && i.Kind == "zero_traffic");
        Assert.Contains(report.Coverage.Intervals, i => i.Start == changed && i.End == expired && i.Roster == "extra" && i.Kind == "extra_zero_traffic");
        Assert.Contains(report.Coverage.Intervals, i => i.Start == expired && i.Roster == "expired" && i.Kind == "unknown");
    }

    [Fact]
    public async Task RosterDistinguishesExpectedMissingAndExtraSources()
    {
        await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            """{"frontend":["frontend-1","frontend-2"],"backend":["backend-1"]}""");

        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        await AppendWindowAsync(grant, 1, OperationalHealthNames.DispositionComplete, 1);

        (LaunchGrant extraGrant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-3");
        await AppendWindowAsync(extraGrant, 1, OperationalHealthNames.DispositionComplete, 1, "frontend-3");

        RosterReport report = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);

        Assert.Equal("known", report.Membership);
        Assert.Equal("expected", Entry(report, "frontend", "frontend-1").Status);
        Assert.Equal("missing", Entry(report, "frontend", "frontend-2").Status);
        Assert.Equal("missing", Entry(report, "backend", "backend-1").Status);
        Assert.Equal("extra", Entry(report, "frontend", "frontend-3").Status);
    }

    [Fact]
    public async Task RosterReportsOverlappingAndExpiredInventoryWithoutInferringFromSenders()
    {
        await QualifyClockAsync();
        await ExecuteOwnerSqlAsync($$"""
            INSERT INTO {{Schema}}.inventory (generation, effective_from, effective_to, expected)
            VALUES
                (1, clock_timestamp() - interval '2 hours', clock_timestamp() + interval '2 hours',
                 '{"frontend":["frontend-1"]}'::jsonb),
                (2, clock_timestamp() - interval '1 hour', clock_timestamp() + interval '1 hour',
                 '{"frontend":["frontend-2"]}'::jsonb);
            """);

        RosterReport overlapping = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);
        Assert.Equal("overlapping", overlapping.Membership);

        await ExecuteOwnerSqlAsync($"DELETE FROM {Schema}.inventory");
        await ExecuteOwnerSqlAsync($$"""
            INSERT INTO {{Schema}}.inventory (generation, effective_from, effective_to, expected)
            VALUES (1, clock_timestamp() - interval '2 hours', clock_timestamp() - interval '1 hour',
                    '{"frontend":["frontend-1"]}'::jsonb);
            """);

        RosterReport expired = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            DateTimeOffset.UtcNow);
        Assert.Equal("expired", expired.Membership);
        Assert.Empty(expired.Entries);
    }

    [Fact]
    public async Task InventoryRejectsNonStringInstanceValues()
    {
        InventoryOutcome outcome = await MaintenanceStore.ApplyInventoryAsync(
            1,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            """{"frontend":[123]}""");

        Assert.Equal("rejected", outcome.Status);
        Assert.Equal("invalid_instance", outcome.Reason);
    }

    [Fact]
    public async Task RosterUsesObservationTimeForHistoricalReads()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await MaintenanceStore.ApplyInventoryAsync(
            1,
            now.AddHours(-2),
            now.AddHours(1),
            """{"frontend":["frontend-1"]}""");
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);

        RosterReport historical = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start.AddTicks(-1));
        Assert.Equal("missing", Entry(historical, "frontend", "frontend-1").Status);

        RosterReport current = await RuntimeStore.ReadRosterAsync(
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            end.AddMilliseconds(1));
        Assert.Equal("expected", Entry(current, "frontend", "frontend-1").Status);
    }

    [Fact]
    public async Task CoverageDistinguishesZeroTrafficGapsPartialsAndEpochChanges()
    {
        (LaunchGrant first, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset firstStart, DateTimeOffset firstEnd) = await AppendWindowAsync(
            first,
            1,
            OperationalHealthNames.DispositionComplete,
            0);
        (DateTimeOffset secondStart, DateTimeOffset secondEnd) = await AppendWindowAsync(
            first,
            2,
            OperationalHealthNames.DispositionPartial,
            0,
            after: firstEnd.AddMilliseconds(1));

        await MaintenanceStore.ApplyInventoryAsync(
            1,
            firstStart,
            secondStart,
            """{"frontend":["frontend-1"]}""");
        (LaunchGrant second, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset thirdStart, DateTimeOffset thirdEnd) = await AppendWindowAsync(
            second,
            1,
            OperationalHealthNames.DispositionComplete,
            1,
            after: secondEnd.AddMilliseconds(1));
        await MaintenanceStore.ApplyInventoryAsync(
            2,
            secondStart,
            thirdEnd.AddHours(1),
            """{"frontend":["frontend-1"]}""");

        CoverageReadOutcome outcome = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            firstStart,
            thirdEnd);

        Assert.Equal("ok", outcome.Status);
        Assert.NotNull(outcome.Coverage);
        string[] kinds = outcome.Coverage!.Intervals.Select(interval => interval.Kind).ToArray();
        Assert.Contains("zero_traffic", kinds);
        Assert.Contains("partial", kinds);
        Assert.Contains("gap", kinds);
        Assert.Contains("epoch_change_gap", kinds);
        Assert.Contains("covered", kinds);
        Assert.Contains("roster_change", kinds);
        Assert.Contains(outcome.Coverage.Intervals, interval => interval.Roster == "expected");
        Assert.Equal("reported", outcome.Coverage.EpochStatus);
    }

    [Fact]
    public async Task CoverageReportsAPendingHandoffWithoutPromotingIt()
    {
        (LaunchGrant grant, ActivationOutcome active) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        Assert.True(active.Status == "active", $"Unexpected activation disposition: {active.Status}/{active.Reason}; guard offset {Clock.OffsetMs} ms.");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);
        _ = await MaintenanceStore.ReserveLaunchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            OperationalHealthNames.LaunchGrantLifetime);

        CoverageReadOutcome coverage = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);

        Assert.Equal("pending_handoff", coverage.Coverage!.EpochStatus);
    }

    [Fact]
    public async Task ProducerRegressionMarksTheNewSlicePartialWithoutExtendingHistory()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await AppendWindowAsync(
            grant,
            1,
            OperationalHealthNames.DispositionComplete,
            1);

        string payload = ObservationJson(1, Midpoint(start, end));
        BatchOutcome regression = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            grant.Epoch,
            grant.Proof,
            2,
            start,
            end,
            1,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);

        Assert.Equal("accepted", regression.Status);
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.coverage_status WHERE sequence = 2 AND disposition = 'partial'"));
        Assert.Equal(1L, await ScalarAsync(
            $"SELECT count(*) FROM {Schema}.producer_status WHERE interrupted"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.observation"));
        Assert.Equal(1L, await ScalarAsync($"SELECT count(*) FROM {Schema}.coverage_status WHERE sequence = 2 AND event_count = 0"));

        await MaintenanceStore.ApplyInventoryAsync(
            1,
            start,
            end.AddHours(1),
            """{"frontend":["frontend-1"]}""");
        CoverageReadOutcome coverage = await RuntimeStore.ReadCoverageAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal("interrupted", coverage.Coverage!.EpochStatus);
        Assert.Contains(coverage.Coverage.Intervals, interval => interval.Kind == "partial");
    }

    [Fact]
    public async Task SummaryUsesNearestRankP95AndNullForAnEmptySample()
    {
        (LaunchGrant grant, _) = await ReserveAndActivateAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1");
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(instance: "frontend-1");
        TimeSpan span = end - start;
        object[] observations =
        [
            Observation("success", 100, start + TimeSpan.FromTicks(span.Ticks * 1 / 11)),
            Observation("success", 200, start + TimeSpan.FromTicks(span.Ticks * 2 / 11)),
            Observation("success", 300, start + TimeSpan.FromTicks(span.Ticks * 3 / 11)),
            Observation("success", 400, start + TimeSpan.FromTicks(span.Ticks * 4 / 11)),
            Observation("success", 500, start + TimeSpan.FromTicks(span.Ticks * 5 / 11)),
            Observation("system_failure", 600, start + TimeSpan.FromTicks(span.Ticks * 6 / 11)),
            Observation("system_failure", 700, start + TimeSpan.FromTicks(span.Ticks * 7 / 11)),
            Observation("expected_refusal", 800, start + TimeSpan.FromTicks(span.Ticks * 8 / 11)),
            Observation("cancelled", 900, start + TimeSpan.FromTicks(span.Ticks * 9 / 11)),
            Observation("unknown_completion", 1000, start + TimeSpan.FromTicks(span.Ticks * 10 / 11)),
        ];
        string payload = JsonSerializer.Serialize(observations);
        BatchOutcome accepted = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            "frontend-1",
            grant.Epoch,
            grant.Proof,
            1,
            start,
            end,
            10,
            OperationalHealthNames.DispositionComplete,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        Assert.Equal("accepted", accepted.Status);

        SummaryReadOutcome summary = await RuntimeStore.ReadSummaryAsync(
            OperationalHealthNames.ServiceFrontend,
            "test.operation",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal("ok", summary.Status);
        Assert.NotNull(summary.Summary);
        Assert.Equal(8, summary.Summary!.Completed);
        Assert.Equal(2, summary.Summary.Failures);
        Assert.Equal(2d / 8d, summary.Summary.FailureRate);
        Assert.Equal(800, summary.Summary.P95DurationMs);
        Assert.Equal(1, summary.Summary.Cancelled);
        Assert.Equal(1, summary.Summary.Unknown);

        SummaryReadOutcome empty = await RuntimeStore.ReadSummaryAsync(
            OperationalHealthNames.ServiceFrontend,
            "not.observed",
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs,
            start,
            end);
        Assert.Equal(0, empty.Summary!.Completed);
        Assert.Null(empty.Summary.P95DurationMs);
        Assert.Null(empty.Summary.FailureRate);
    }

    private async Task<(DateTimeOffset Start, DateTimeOffset End)> AppendWindowAsync(
        LaunchGrant grant,
        long sequence,
        string disposition,
        int count,
        string instance = "frontend-1",
        DateTimeOffset? after = null)
    {
        (DateTimeOffset start, DateTimeOffset end) = await LiveWindowAsync(
            OperationalHealthNames.ServiceFrontend,
            instance,
            after: after);
        string payload = ObservationJson(count, Midpoint(start, end));
        BatchOutcome outcome = await RuntimeStore.AppendBatchAsync(
            OperationalHealthNames.ServiceFrontend,
            instance,
            grant.Epoch,
            grant.Proof,
            sequence,
            start,
            end,
            count,
            disposition,
            Hash(payload),
            payload,
            Clock.GuardId,
            Clock.UtcNow,
            Clock.MonotonicMs);
        if (outcome.Status != "accepted")
        {
            DateTimeOffset activeSince = await RuntimeStore.ReadActiveSinceAsync(OperationalHealthNames.ServiceFrontend, instance);
            Assert.Fail($"Append disposition: {outcome.Status}/{outcome.Reason}; start relative to activation: {(start - activeSince).TotalMilliseconds} ms; window: {(end - start).TotalMilliseconds} ms; end relative to host at diagnostic: {(end - Clock.UtcNow).TotalMilliseconds} ms; guard offset {Clock.OffsetMs} ms.");
        }

        return (start, end);
    }

    private static object Observation(string outcome, int durationMs, DateTimeOffset observedAt) => new
    {
        boundary = OperationalHealthNames.BoundaryFrontendOperation,
        operation = "test.operation",
        outcome,
        status = 200,
        duration_ms = durationMs,
        failure_category = (string?)null,
        correlation_ref = (string?)null,
        observed_at = observedAt,
    };

    private static RosterEntry Entry(RosterReport report, string service, string instance) =>
        report.Entries.Single(entry =>
            entry.Service == service &&
            entry.Instance == instance);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
