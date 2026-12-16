using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Imports;
using argus.Server.OperationalHealth;
using Microsoft.Extensions.DependencyInjection;

namespace argus.Server.Tests;

public sealed class StatementImportFaultTests
{
    [Theory]
    [InlineData("statement_inserted")]
    [InlineData("transactions_inserted")]
    [InlineData("tag_links_inserted")]
    [InlineData("receipt_inserted")]
    [InlineData("before_commit")]
    public async Task FaultBeforeCommitLeavesNoDurableEffectsAndRetrySucceeds(string step)
    {
        using ObservationEnvironment telemetry = new();
        FaultInjector injector = new FaultInjector();
        using KitFactory factory = new KitFactory(injector);
        using var client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(client, session, accountId, file);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        if (step == "tag_links_inserted")
        {
            // Reach the seam with a real selected tag so its rollback is
            // proved, not only the absence of a link that was never requested.
            var tagResponse = await client.SendAsync(Request(
                HttpMethod.Post, "/v1/finance/merchant-tags",
                JsonSerializer.Serialize(new { display_name = "Woolworths" }), session));
            Assert.Equal(HttpStatusCode.Created, tagResponse.StatusCode);
            var tagId = (await BodyAsync(tagResponse)).GetProperty("id").GetGuid();
            var rowId = review.GetProperty("page").GetProperty("rows")[0].GetProperty("row_id").GetGuid();
            var patch = await client.SendAsync(Request(
                HttpMethod.Patch,
                $"/v1/finance/imports/reviews/{reviewId}",
                JsonSerializer.Serialize(new
                {
                    expected_review_version = review.GetProperty("summary")
                        .GetProperty("version").GetInt32(),
                    decisions = new[]
                    {
                        new { row_id = rowId, selected_tag_ids = new[] { tagId } },
                    },
                }),
                session));
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            review = await BodyAsync(patch);
        }

        injector.FailOn = step;
        var failed = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(0L, await CountAsync(factory, "statement_imports"));
        Assert.Equal(0L, await CountAsync(factory, "transactions"));
        Assert.Equal(0L, await CountAsync(factory, "import_commit_receipts"));
        Assert.Equal(0L, await CountAsync(factory, "transaction_merchant_tags"));
        Assert.Equal(1L, await CountAsync(factory, "import_reviews"));
        Assert.DoesNotContain(Observations(factory), sample => sample.Operation == "imports.first_commit");

        injector.FailOn = null;
        var retried = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
        Assert.Equal(1L, await CountAsync(factory, "statement_imports"));
        Assert.Equal(3L, await CountAsync(factory, "transactions"));
        Assert.Equal(1L, await CountAsync(factory, "import_commit_receipts"));
        Assert.Equal(step == "tag_links_inserted" ? 1L : 0L, await CountAsync(factory, "transaction_merchant_tags"));
        Assert.Equal(0L, await CountAsync(factory, "import_reviews"));
        Assert.Single(Observations(factory), sample => sample.Operation == "imports.first_commit");
    }

    [Fact]
    public async Task FaultAfterCommitBeforeResponseReplaysTheSameReceipt()
    {
        using ObservationEnvironment telemetry = new();
        FaultInjector injector = new FaultInjector();
        using KitFactory factory = new KitFactory(injector);
        using var client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        using (HttpRequestMessage inspect = Request(HttpMethod.Post, "/v1/finance/imports/inspect", null, session))
        {
            MultipartFormDataContent content = new();
            content.Add(new StringContent(JsonSerializer.Serialize(new { financial_account_id = accountId, source_kind = "fnb" })), "options");
            content.Add(new ByteArrayContent(file), "file", "private-synthetic-filename.csv");
            inspect.Content = content;
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(inspect)).StatusCode);
        }

        var review = await PrepareAsync(client, session, accountId, file);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();

        injector.FailOn = "after_commit_before_response";
        var lost = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
        Assert.Equal(1L, await CountAsync(factory, "statement_imports"));
        Assert.Equal(3L, await CountAsync(factory, "transactions"));
        Assert.Equal(1L, await CountAsync(factory, "import_commit_receipts"));
        Assert.Equal(0L, await CountAsync(factory, "import_reviews"));
        IReadOnlyList<OperationalObservation> afterFault = Observations(factory);
        Assert.Equal(["imports.inspected", "imports.prepared", "imports.first_commit"],
                     afterFault.Where(sample => sample.Boundary == "import_milestone").Select(sample => sample.Operation));
        Assert.Single(afterFault, sample => sample.Operation == "imports.commit" && sample is { Outcome: "system_failure", FailureCategory: "post_commit_response" });
        Assert.DoesNotContain("private-synthetic-filename", JsonSerializer.Serialize(afterFault), StringComparison.Ordinal);

        injector.FailOn = null;
        var replay = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = await BodyAsync(replay);
        Assert.True(replayBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(1L, await CountAsync(factory, "statement_imports"));
        Assert.Equal(3L, await CountAsync(factory, "transactions"));
        OperationalObservation replayMilestone = Assert.Single(Observations(factory), sample => sample.Boundary == "import_milestone");
        Assert.Equal("imports.receipt_replay", replayMilestone.Operation);

        var nextReview = await PrepareAsync(client, session, accountId, file);
        var nextId = nextReview.GetProperty("summary").GetProperty("id").GetGuid();
        _ = Observations(factory);
        int nextVersion = nextReview.GetProperty("summary").GetProperty("version").GetInt32();
        using var abandoned = await client.SendAsync(Request(HttpMethod.Post, $"/v1/finance/imports/reviews/{nextId}/abandon",
            JsonSerializer.Serialize(new { expected_review_version = nextVersion }), session));
        Assert.Equal(HttpStatusCode.OK, abandoned.StatusCode);

        Guid statementId = replayBody.GetProperty("statement").GetProperty("id").GetGuid();
        var detail = await BodyAsync(await client.SendAsync(GetRequest($"/v1/finance/imports/{statementId}", session)));
        using var deleted = await client.SendAsync(Request(HttpMethod.Delete, $"/v1/finance/imports/{statementId}",
            JsonSerializer.Serialize(new
            {
                expected_version = detail.GetProperty("statement").GetProperty("version").GetInt32(),
                expected_transaction_count = detail.GetProperty("expected_transaction_count").GetInt64(),
                confirm = true,
            }), session));
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await CommitAsync(client, session, reviewId, review)).StatusCode);
        Assert.Equal(0L, await CountAsync(factory, "transactions"));
        Assert.DoesNotContain(Observations(factory), sample => sample.Boundary == "import_milestone");
    }

    [Fact]
    public async Task FullTelemetryQueueCannotDelayOrChangeCommitDenialAndReceiptReplay()
    {
        using ObservationEnvironment telemetry = new();
        using KitFactory factory = new();
        using HttpClient client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        JsonElement review = await PrepareAsync(client, session, accountId, file);
        Guid reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        OperationalHealthObservations sink = factory.Services.GetRequiredService<OperationalHealthObservations>();
        for (int i = 0; i < OperationalHealthNames.MaxObservationsPerSlice; i++)
        {
            sink.Record("backend_rest", "account.current", "success");
        }

        long baseline = sink.Queue.Dropped;
        Assert.Equal(HttpStatusCode.Unauthorized, (await CommitAsync(client, "not-a-session", reviewId, review)).StatusCode);
        Assert.Equal(0L, await CountAsync(factory, "import_commit_receipts"));
        Assert.Equal(HttpStatusCode.Created, (await CommitAsync(client, session, reviewId, review)).StatusCode);
        using var replay = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        Assert.Equal(1L, await CountAsync(factory, "import_commit_receipts"));
        Assert.Equal(3L, await CountAsync(factory, "transactions"));
        Assert.True(sink.Queue.Dropped >= baseline + 5);
        Assert.Equal("partial", sink.Queue.DrainSlice(OperationalHealthNames.MaxObservationsPerSlice).Disposition);
    }

    [Fact]
    public async Task LostReplyReplayPreservesCategoryIdentitiesAndLaterEdits()
    {
        FaultInjector injector = new FaultInjector();
        using KitFactory factory = new KitFactory(injector);
        using var client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(client, session, accountId, file);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var rowId = review.GetProperty("page").GetProperty("rows")[0].GetProperty("row_id").GetGuid();

        var categoryBody = await BodyAsync(await client.SendAsync(GetRequest("/v1/finance/categories", session)));
        Guid CategoryId(string name) =>
            categoryBody.GetProperty("categories").EnumerateArray()
                .Single(item => item.GetProperty("display_name").GetString() == name)
                .GetProperty("id").GetGuid();
        var dining = CategoryId("Dining and takeaways");
        var travel = CategoryId("Travel");

        var patch = await client.SendAsync(Request(
            HttpMethod.Patch,
            $"/v1/finance/imports/reviews/{reviewId}",
            JsonSerializer.Serialize(new
            {
                expected_review_version = review.GetProperty("summary").GetProperty("version").GetInt32(),
                decisions = new[] { new { row_id = rowId, selected_category_id = dining } },
            }),
            session));
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        var patched = await BodyAsync(patch);
        var commitReview = JsonSerializer.SerializeToElement(new { summary = patched });

        injector.FailOn = "after_commit_before_response";
        var lost = await CommitAsync(client, session, reviewId, commitReview);
        Assert.Equal(HttpStatusCode.InternalServerError, lost.StatusCode);
        var before = await TransactionFactsAsync(factory, reviewId);
        Assert.Equal(3, before.Count);
        Assert.Contains(before, fact => fact.CategoryId == dining && fact.Confirmed);

        injector.FailOn = null;
        var replay = await CommitAsync(client, session, reviewId, commitReview);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True((await BodyAsync(replay)).GetProperty("replayed").GetBoolean());
        var afterReplay = await TransactionFactsAsync(factory, reviewId);
        Assert.Equal(before, afterReplay);

        var edited = before.Single(fact => fact.CategoryId == dining);
        var edit = await client.SendAsync(Request(
            HttpMethod.Patch,
            $"/v1/finance/transactions/{edited.Id}",
            JsonSerializer.Serialize(new
            {
                expected_version = edited.Version,
                changes = new { category_id = travel },
            }),
            session));
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var afterEdit = await TransactionFactsAsync(factory, reviewId);
        var editedFact = afterEdit.Single(fact => fact.Id == edited.Id);
        Assert.Equal(travel, editedFact.CategoryId);
        Assert.Equal(edited.Version + 1, editedFact.Version);

        var replayAfterEdit = await CommitAsync(client, session, reviewId, commitReview);
        Assert.Equal(HttpStatusCode.OK, replayAfterEdit.StatusCode);
        Assert.True((await BodyAsync(replayAfterEdit)).GetProperty("replayed").GetBoolean());
        Assert.Equal(afterEdit, await TransactionFactsAsync(factory, reviewId));
    }

    private static async Task<List<TransactionFact>> TransactionFactsAsync(KitFactory factory, Guid reviewId)
    {
        var db = factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.id, t.category_id, t.category_confirmed, t.version
            FROM transactions t
            JOIN import_commit_receipts r ON r.statement_import_id = t.statement_import_id
            WHERE r.operation_id = @review_id
            ORDER BY t.id
            """;
        command.Parameters.AddWithValue("review_id", reviewId);
        await using var reader = await command.ExecuteReaderAsync();
        var facts = new List<TransactionFact>();
        while (await reader.ReadAsync())
        {
            facts.Add(new TransactionFact(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetBoolean(2),
                reader.GetInt32(3)));
        }
        return facts;
    }

    private sealed record TransactionFact(Guid Id, Guid CategoryId, bool Confirmed, int Version);

    private static HttpRequestMessage GetRequest(string path, string? session) =>
        Request(HttpMethod.Get, path, null, session);

    [Theory]
    [InlineData("before_commit", "tagged")]
    [InlineData("before_commit", "no_tags")]
    [InlineData("before_commit", "suppressed")]
    [InlineData("tags_validated", "no_tags")]
    [InlineData("tags_validated", "suppressed")]
    public async Task ExpiryAtCommitSeamsRollsBackEveryEffect(string pauseStep, string scenario)
    {
        using ObservationEnvironment telemetry = new();
        using PausingFaultInjector injector = new PausingFaultInjector();
        using KitFactory factory = new KitFactory(injector);
        using var client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;

        if (scenario == "suppressed")
        {
            var first = await PrepareAsync(client, session, accountId, file);
            var firstId = first.GetProperty("summary").GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.Created, (await CommitAsync(client, session, firstId, first)).StatusCode);
        }

        var review = await PrepareAsync(client, session, accountId, file);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        if (scenario == "tagged")
        {
            var tag = await client.SendAsync(Request(HttpMethod.Post, "/v1/finance/merchant-tags", JsonSerializer.Serialize(new { display_name = "Expiry tag" }), session));
            Assert.Equal(HttpStatusCode.Created, tag.StatusCode);
            var tagId = (await BodyAsync(tag)).GetProperty("id").GetGuid();
            var rowId = review.GetProperty("page").GetProperty("rows")[0].GetProperty("row_id").GetGuid();
            var patch = await client.SendAsync(Request(HttpMethod.Patch,
                $"/v1/finance/imports/reviews/{reviewId}", JsonSerializer.Serialize(new
                {
                    expected_review_version = review.GetProperty("summary").GetProperty("version").GetInt32(),
                    decisions = new[] { new { row_id = rowId, selected_tag_ids = new[] { tagId } } },
                }), session));
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            review = await BodyAsync(patch);
        }
        else if (scenario == "suppressed")
        {
            Assert.Equal(0, review.GetProperty("summary").GetProperty("imported_count").GetInt32());
            var patch = await client.SendAsync(Request(HttpMethod.Patch,
                $"/v1/finance/imports/reviews/{reviewId}", JsonSerializer.Serialize(new
                {
                    expected_review_version = review.GetProperty("summary").GetProperty("version").GetInt32(),
                    decisions = Array.Empty<object>(),
                    statement_override = true,
                }), session));
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            review = await BodyAsync(patch);
        }

        var deadline = await ImportExpiryTestHelpers.SetDeadlineAsync(factory, reviewId);
        _ = Observations(factory);
        var before = await ImportSnapshotAsync(factory, accountId);
        factory.LogCapture.Clear();
        injector.PauseAt = pauseStep;
        var commit = Task.Run(() => CommitAsync(client, session, reviewId, review));
        await using var observer = await factory.CreateDb().OpenAsync();
        HttpResponseMessage? result = null;
        try
        {
            await injector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(commit.IsCompleted);
            if (pauseStep == "before_commit")
            {
                Assert.Contains("statement_inserted", injector.Steps);
                Assert.Contains("transactions_inserted", injector.Steps);
                Assert.Contains("tag_links_inserted", injector.Steps);
                Assert.Contains("receipt_inserted", injector.Steps);
            }
            await using (var stillValid = observer.CreateCommand())
            {
                stillValid.CommandText = "SELECT clock_timestamp() < @deadline";
                stillValid.Parameters.AddWithValue("deadline", deadline);
                Assert.Equal(true, await stillValid.ExecuteScalarAsync());
            }
            await ImportExpiryTestHelpers.WaitForDeadlineAsync(observer, deadline);
        }
        finally
        {
            injector.Release.Set();
            result = await commit.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(HttpStatusCode.Gone, result.StatusCode);
        Assert.Equal("review_expired", (await BodyAsync(result)).GetProperty("error").GetString());
        Assert.Equal(before, await ImportSnapshotAsync(factory, accountId));
        Assert.False(factory.LogCapture.Contains("audit.import_committed"));
        IReadOnlyList<OperationalObservation> refused = Observations(factory);
        Assert.DoesNotContain(refused, sample => sample.Boundary == "import_milestone");
        Assert.Single(refused, sample => sample.Operation == "imports.commit" &&
                                        sample is { Outcome: "expected_refusal", FailureCategory: "lifecycle", Status: 410 });
    }

    [Fact]
    public async Task CommittedReceiptReplaysAfterOriginalDeadlineInNewHost()
    {
        using KitFactory factory = new KitFactory();
        using var client = factory.CreateClient();
        await ResetAsync(factory);
        var session = await NewSessionAsync(factory, client);
        var accountId = await CreateAccountAsync(client, session);
        var file = StatementFixtureBuilder.BuildFnbCsv(3, chequeAccount: false).Bytes;
        var review = await PrepareAsync(client, session, accountId, file);
        var reviewId = review.GetProperty("summary").GetProperty("id").GetGuid();
        var deadline = await ImportExpiryTestHelpers.SetDeadlineAsync(factory, reviewId);

        var committed = await CommitAsync(client, session, reviewId, review);
        Assert.Equal(HttpStatusCode.Created, committed.StatusCode);
        var firstBody = await BodyAsync(committed);
        var firstId = firstBody.GetProperty("statement").GetProperty("id").GetGuid();
        var afterCommit = await ImportSnapshotAsync(factory, accountId);
        await using var observer = await factory.CreateDb().OpenAsync();
        await ImportExpiryTestHelpers.WaitForDeadlineAsync(observer, deadline);

        using KitFactory newFactory = new KitFactory();
        using var newClient = newFactory.CreateClient();
        var replay = await CommitAsync(newClient, session, reviewId, review);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = await BodyAsync(replay);
        Assert.True(replayBody.GetProperty("replayed").GetBoolean());
        Assert.Equal(firstId, replayBody.GetProperty("statement").GetProperty("id").GetGuid());
        Assert.Equal(firstBody.GetProperty("statement").GetRawText(), replayBody.GetProperty("statement").GetRawText());
        Assert.Equal(afterCommit, await ImportSnapshotAsync(factory, accountId));
    }

    private static async Task<string> ImportSnapshotAsync(KitFactory factory, Guid accountId)
    {
        await using var connection = await factory.CreateDb().OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT jsonb_build_object(
                'account', (SELECT to_jsonb(a) FROM financial_accounts a WHERE id = @account),
                'reviews', (SELECT COALESCE(jsonb_agg(to_jsonb(r) ORDER BY r.id), '[]'::jsonb) FROM import_reviews r),
                'review_rows', (SELECT COALESCE(jsonb_agg(to_jsonb(r) ORDER BY r.row_id), '[]'::jsonb) FROM import_review_rows r),
                'statements', (SELECT COALESCE(jsonb_agg(to_jsonb(s) ORDER BY s.id), '[]'::jsonb) FROM statement_imports s),
                'transactions', (SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY t.id), '[]'::jsonb) FROM transactions t),
                'tags', (SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY t.transaction_id, t.merchant_tag_id), '[]'::jsonb) FROM transaction_merchant_tags t),
                'receipts', (SELECT COALESCE(jsonb_agg(to_jsonb(r) ORDER BY r.id), '[]'::jsonb) FROM import_commit_receipts r)
            )::text
            """;
        command.Parameters.AddWithValue("account", accountId);

        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ResetAsync(KitFactory factory)
    {
        var db = factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "TRUNCATE import_review_rows, import_reviews, import_commit_receipts, import_quota_locks, " +
            "transaction_merchant_tags, transactions, statement_imports, merchant_tags, " +
            "categories, financial_accounts, customers, sessions, email_verification_tokens, " +
            "password_reset_tokens, salary_cycle_starts, salary_cycle_state CASCADE";
        await command.ExecuteNonQueryAsync();
        factory.Mailer.Clear();
        factory.LogCapture.Clear();
    }

    private static async Task<string> NewSessionAsync(KitFactory factory, HttpClient client)
    {
        var email = $"fault-{Guid.NewGuid():N}@example.test";
        var password = TestEnvironment.GoodPassword;
        var register = await client.SendAsync(Request(HttpMethod.Post, "/v1/register", JsonSerializer.Serialize(new { email })));
        Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        var verification = factory.Mailer.LastToken("verification", email);
        Assert.NotNull(verification);
        var verify = await client.SendAsync(Request(HttpMethod.Post, "/v1/verify", JsonSerializer.Serialize(new { token = verification, password })));
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        var login = await client.SendAsync(Request(HttpMethod.Post, "/v1/login", JsonSerializer.Serialize(new { email, password })));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        return (await BodyAsync(login)).GetProperty("token").GetString()!;
    }

    private static async Task<Guid> CreateAccountAsync(HttpClient client, string session)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/finance/accounts", JsonSerializer.Serialize(new { display_name = "Cheque" }), session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> PrepareAsync(HttpClient client,
                                                        string session,
                                                        Guid accountId,
                                                        byte[] file)
    {
        var options = JsonSerializer.Serialize(new { financial_account_id = accountId, source_kind = "fnb", start_date = "2024-01-01", end_date = "2024-01-31", currency = "ZAR", confirm_zar = true, });
        MultipartFormDataContent content = new MultipartFormDataContent();
        content.Add(new StringContent(options, Encoding.UTF8, "application/json"), "options");
        content.Add(new ByteArrayContent(file), "file", "statement.bin");
        var request = Request(HttpMethod.Post, "/v1/finance/imports/reviews", null, session);
        request.Content = content;
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private static Task<HttpResponseMessage> CommitAsync(HttpClient client,
                                                         string session,
                                                         Guid reviewId,
                                                         JsonElement review)
    {
        var summary = review.TryGetProperty("summary", out var nested) ? nested : review;
        var body = JsonSerializer.Serialize(new { expected_review_version = summary.GetProperty("version").GetInt32(), confirmed_summary_hash = summary.GetProperty("summary_hash").GetString(), });

        return client.SendAsync(Request(HttpMethod.Post, $"/v1/finance/imports/reviews/{reviewId}/commit", body, session));
    }

    private static HttpRequestMessage Request(HttpMethod method,
                                              string path,
                                              string? json,
                                              string? session = null)
    {
        HttpRequestMessage request = new HttpRequestMessage(method, path);
        request.Headers.Add(Brand.ApplicationSecretHeader, TestEnvironment.ApiSecret);
        if (session is not null)
        {
            request.Headers.Add(Brand.SessionHeader, session);
        }
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<long> CountAsync(KitFactory factory, string table)
    {
        var db = factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";

        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static IReadOnlyList<OperationalObservation> Observations(KitFactory factory) =>
        factory.Services.GetRequiredService<OperationalHealthObservations>().Queue.Drain(OperationalHealthNames.MaxObservationsPerSlice);

    private sealed class ObservationEnvironment : IDisposable
    {
        private readonly Dictionary<string, string?> _before = [];

        public ObservationEnvironment()
        {
            foreach ((string key, string value) in new Dictionary<string, string>
            {
                ["ENABLED"] = "true",
                ["DEPLOYMENT"] = "fault-test-unavailable",
                ["INSTANCE"] = "backend-fault-test",
                ["LAUNCH_PROOF"] = "synthetic-fault-test-proof",
                ["LAUNCH_GENERATION"] = "1",
                ["LAUNCH_EPOCH"] = Guid.NewGuid().ToString("D"),
            })
            {
                string name = Brand.EnvPrefix + "OPERATIONAL_HEALTH_" + key;
                _before.Add(name, Environment.GetEnvironmentVariable(name));
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach ((string name, string? previous) in _before)
            {
                Environment.SetEnvironmentVariable(name, previous);
            }
        }
    }

    private sealed class FaultInjector : IImportFaultInjector
    {
        public string? FailOn { get; set; }

        public void OnStep(string step)
        {
            if (step == FailOn)
            {
                throw new InvalidOperationException("test fault");
            }
        }
    }

    private sealed class PausingFaultInjector : IImportFaultInjector, IDisposable
    {
        public string? PauseAt { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public ConcurrentQueue<string> Steps { get; } = new();

        public void OnStep(string step)
        {
            Steps.Enqueue(step);
            if (step == PauseAt)
            {
                Entered.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(20)))
                {
                    throw new TimeoutException("The test did not release the import commit.");
                }
            }
        }

        public void Dispose() => Release.Dispose();
    }
}
