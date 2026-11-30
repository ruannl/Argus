using System.Net;
using System.Text.Json;

namespace argus.Server.Tests;

/// <summary>
/// Real PostgreSQL contracts for goal metadata and the immutable movement
/// ledger: derived totals, typed entries, reversals, authorization, revisions,
/// paging, timestamps and privacy-safe audit events.
/// </summary>
public sealed class GoalLedgerContractTests(KitFactory factory) : ApiTestBase(factory)
{
    private const string GoalsPath = "/v1/finance/goals";
    private const string IndependentFinanceDigestSql = """
        SELECT md5(
          COALESCE((SELECT string_agg(t::text, '|' ORDER BY t::text) FROM transactions t), '') ||
          COALESCE((SELECT string_agg(s::text, '|' ORDER BY s::text) FROM statement_imports s), '') ||
          COALESCE((SELECT string_agg(c::text, '|' ORDER BY c::text) FROM categories c), '') ||
          COALESCE((SELECT string_agg(m::text, '|' ORDER BY m::text) FROM merchant_tags m), '') ||
          COALESCE((SELECT string_agg(a::text, '|' ORDER BY a::text) FROM merchant_aliases a), '') ||
          COALESCE((SELECT string_agg(sc::text, '|' ORDER BY sc::text) FROM salary_cycle_state sc), '') ||
          COALESCE((SELECT string_agg(ss::text, '|' ORDER BY ss::text) FROM salary_cycle_starts ss), '')
        )
        """;

    private async Task<(string Session, Guid CustomerId)> NewCustomerAsync()
    {
        string email = UniqueEmail();
        string session = await RegisterVerifyLoginAsync(email);
        HttpResponseMessage me = await SendAsync(Get("/v1/me", session: session));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        return (session, (await BodyAsync(me)).GetProperty("id").GetGuid());
    }

    private static string GoalJson(Guid id,
                                   string kind = "reserve",
                                   string name = "Holiday",
                                   string target = "10000.00",
                                   string? date = null,
                                   string? openingSetAside = null,
                                   string? openingPaid = null,
                                   string openingDate = "2026-01-01") =>
        Json(new
        {
            id = id.ToString(),
            goal_kind = kind,
            name,
            target_amount = target,
            target_date = date,
            opening = openingSetAside is null
                ? null
                : new { set_aside_amount = openingSetAside, paid_amount = openingPaid ?? "0.00", occurred_on = openingDate },
        });

    private static string EntryJson(Guid id,
                                    string kind,
                                    string amount,
                                    string expectedVersion,
                                    string? source = null,
                                    bool? retained = null,
                                    string occurredOn = "2026-02-01") =>
        Json(new
        {
            id = id.ToString(),
            kind,
            amount,
            source,
            refund_retained = retained,
            occurred_on = occurredOn,
            note = (string?)null,
            expected_version = expectedVersion,
        });

    private async Task<JsonElement> CreateGoalAsync(string session,
                                                    Guid id,
                                                    string kind = "reserve",
                                                    string target = "10000.00",
                                                    string? openingSetAside = "3000.00",
                                                    string? openingPaid = "0.00",
                                                    string? date = null,
                                                    string name = "Holiday")
    {
        HttpResponseMessage response = await SendAsync(Post(
            GoalsPath,
            GoalJson(id, kind, name: name, date: date, openingSetAside: openingSetAside, openingPaid: openingPaid),
            session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private async Task<HttpResponseMessage> AppendAsync(string session, Guid goalId, Guid entryId, string kind, string amount, string version, string? source = null, bool? retained = null) =>
        await SendAsync(Post(
            $"{GoalsPath}/{goalId}/entries",
            EntryJson(entryId, kind, amount, version, source, retained),
            session: session));

    [Fact]
    public async Task LedgerSupportsContributionsWithdrawalsMetadataLifecycleAndTimeline()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();

        JsonElement created = await CreateGoalAsync(session, goalId);
        Assert.Equal("3000.00", created.GetProperty("set_aside_amount").GetString());
        Assert.Equal("3000.00", created.GetProperty("progress_amount").GetString());
        Assert.Equal("7000.00", created.GetProperty("remaining_amount").GetString());
        Assert.Equal("1", created.GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.String, created.GetProperty("last_recorded_at").ValueKind);

        Guid contributionId = Guid.NewGuid();
        HttpResponseMessage contribution = await AppendAsync(session, goalId, contributionId, "contribution", "2000.00", "1");
        Assert.Equal(HttpStatusCode.Created, contribution.StatusCode);
        JsonElement contributionBody = await BodyAsync(contribution);
        Assert.Equal("5000.00", contributionBody.GetProperty("goal").GetProperty("set_aside_amount").GetString());
        Assert.Equal("2", contributionBody.GetProperty("goal").GetProperty("version").GetString());
        Assert.Equal("contribution", contributionBody.GetProperty("entry").GetProperty("kind").GetString());

        HttpResponseMessage withdrawal = await AppendAsync(session, goalId, Guid.NewGuid(), "withdrawal", "500.00", "2");
        Assert.Equal(HttpStatusCode.Created, withdrawal.StatusCode);
        Assert.Equal("4500.00", (await BodyAsync(withdrawal)).GetProperty("goal").GetProperty("set_aside_amount").GetString());

        HttpResponseMessage entries = await SendAsync(Get($"{GoalsPath}/{goalId}/entries", session: session));
        Assert.Equal(HttpStatusCode.OK, entries.StatusCode);
        Assert.Equal(3, (await BodyAsync(entries)).GetProperty("items").GetArrayLength());

        HttpResponseMessage metadata = await SendAsync(Patch(
            $"{GoalsPath}/{goalId}",
            Json(new { name = "Emergency buffer", target_amount = "12000.00", target_date = (string?)null, expected_version = "3" }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        JsonElement metadataBody = await BodyAsync(metadata);
        Assert.Equal("4500.00", metadataBody.GetProperty("set_aside_amount").GetString());
        Assert.Equal("7500.00", metadataBody.GetProperty("remaining_amount").GetString());
        Assert.Equal("4", metadataBody.GetProperty("version").GetString());

        HttpResponseMessage archived = await SendAsync(Post($"{GoalsPath}/{goalId}/archive", Json(new { expected_version = "4" }), session: session));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.True((await BodyAsync(archived)).GetProperty("is_archived").GetBoolean());

        HttpResponseMessage blocked = await AppendAsync(session, goalId, Guid.NewGuid(), "contribution", "1.00", "5");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal("goal_archived", await ErrorKindAsync(blocked));

        HttpResponseMessage restored = await SendAsync(Post($"{GoalsPath}/{goalId}/restore", Json(new { expected_version = "5" }), session: session));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.False((await BodyAsync(restored)).GetProperty("is_archived").GetBoolean());
        Assert.Equal("6", (await BodyAsync(restored)).GetProperty("version").GetString());
    }

    [Fact]
    public async Task PlannedLedgerHandlesReservePaymentsRefundsAndReversals()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();
        JsonElement created = await CreateGoalAsync(session, goalId, "planned_expense", "10000.00", "6000.00", "4000.00");
        Assert.Equal("6000.00", created.GetProperty("set_aside_amount").GetString());
        Assert.Equal("4000.00", created.GetProperty("paid_amount").GetString());
        Assert.Equal("10000.00", created.GetProperty("progress_amount").GetString());
        Assert.True(created.GetProperty("target_reached").GetBoolean());

        HttpResponseMessage payment = await AppendAsync(session, goalId, Guid.NewGuid(), "paid_cost", "1000.00", "1", "reserve");
        Assert.Equal(HttpStatusCode.Created, payment.StatusCode);
        JsonElement paid = (await BodyAsync(payment)).GetProperty("goal");
        Assert.Equal("5000.00", paid.GetProperty("set_aside_amount").GetString());
        Assert.Equal("5000.00", paid.GetProperty("paid_amount").GetString());
        Assert.Equal("10000.00", paid.GetProperty("progress_amount").GetString());

        Guid refundId = Guid.NewGuid();
        HttpResponseMessage refund = await AppendAsync(session, goalId, refundId, "refund", "1000.00", "2", retained: true);
        Assert.Equal(HttpStatusCode.Created, refund.StatusCode);
        JsonElement retained = (await BodyAsync(refund)).GetProperty("goal");
        Assert.Equal("6000.00", retained.GetProperty("set_aside_amount").GetString());
        Assert.Equal("4000.00", retained.GetProperty("paid_amount").GetString());

        HttpResponseMessage reverse = await SendAsync(Post(
            $"{GoalsPath}/{goalId}/entries/{refundId}/reverse",
            Json(new { id = Guid.NewGuid(), occurred_on = "2026-03-01", note = "refund corrected", expected_version = "3" }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, reverse.StatusCode);
        JsonElement reversed = await BodyAsync(reverse);
        Assert.Equal("5000.00", reversed.GetProperty("goal").GetProperty("set_aside_amount").GetString());
        Assert.Equal("5000.00", reversed.GetProperty("goal").GetProperty("paid_amount").GetString());
        Assert.Equal("reversal", reversed.GetProperty("entry").GetProperty("kind").GetString());
        Assert.Equal(refundId, reversed.GetProperty("entry").GetProperty("reverses_entry_id").GetGuid());

        HttpResponseMessage twice = await SendAsync(Post(
            $"{GoalsPath}/{goalId}/entries/{refundId}/reverse",
            Json(new { id = Guid.NewGuid(), occurred_on = "2026-03-02", note = (string?)null, expected_version = "4" }),
            session: session));
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Equal("entry_already_reversed", await ErrorKindAsync(twice));

        HttpResponseMessage notRetained = await AppendAsync(session, goalId, Guid.NewGuid(), "refund", "1000.00", "4", retained: false);
        Assert.Equal(HttpStatusCode.Created, notRetained.StatusCode);
        JsonElement unretained = (await BodyAsync(notRetained)).GetProperty("goal");
        Assert.Equal("5000.00", unretained.GetProperty("set_aside_amount").GetString());
        Assert.Equal("4000.00", unretained.GetProperty("paid_amount").GetString());
        Assert.Equal("1000.00", unretained.GetProperty("remaining_amount").GetString());
    }

    [Fact]
    public async Task LedgerRejectsInvalidShapesDuplicateIdentityAndStaleOrForeignWrites()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();
        await CreateGoalAsync(session, goalId);

        string[] invalidEntries =
        [
            EntryJson(Guid.NewGuid(), "contribution", "1.234", "1"),
            EntryJson(Guid.NewGuid(), "contribution", "0.00", "1"),
            EntryJson(Guid.NewGuid(), "paid_cost", "100.00", "1"),
            EntryJson(Guid.NewGuid(), "refund", "100.00", "1"),
            EntryJson(Guid.NewGuid(), "withdrawal", "9999.00", "1"),
            EntryJson(Guid.NewGuid(), "reversal", "100.00", "1"),
            Json(new { id = Guid.NewGuid(), kind = "contribution", amount = "1.00", occurred_on = "2026-02-01", expected_version = "1", surprise = true }),
            Json(new { id = Guid.NewGuid(), kind = "contribution", amount = "1.00", occurred_on = "2026-02-30", expected_version = "1" }),
        ];
        foreach (string body in invalidEntries)
        {
            HttpResponseMessage response = await SendAsync(Post($"{GoalsPath}/{goalId}/entries", body, session: session));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Guid duplicateId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Created, (await AppendAsync(session, goalId, duplicateId, "contribution", "100.00", "1")).StatusCode);
        HttpResponseMessage duplicate = await AppendAsync(session, goalId, duplicateId, "contribution", "200.00", "2");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("entry_exists", await ErrorKindAsync(duplicate));

        HttpResponseMessage stale = await AppendAsync(session, goalId, Guid.NewGuid(), "contribution", "100.00", "1");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("version_conflict", await ErrorKindAsync(stale));

        var (otherSession, _) = await NewCustomerAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(Get($"{GoalsPath}/{goalId}", session: otherSession))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(Post($"{GoalsPath}/{goalId}/entries", EntryJson(Guid.NewGuid(), "contribution", "1.00", "2"), session: otherSession))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(Get(GoalsPath, secret: null, session: session))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(Get(GoalsPath, session: session, origin: "http://evil.test"))).StatusCode);
    }

    [Fact]
    public async Task GoalAndTimelinePagesAreBounded()
    {
        var (session, _) = await NewCustomerAsync();
        for (int index = 0; index < 26; index++)
        {
            await CreateGoalAsync(session, Guid.NewGuid(), name: $"Goal {index}", openingSetAside: "0.00");
        }

        HttpResponseMessage first = await SendAsync(Get(GoalsPath, session: session));
        JsonElement firstBody = await BodyAsync(first);
        Assert.Equal(25, firstBody.GetProperty("items").GetArrayLength());
        string cursor = firstBody.GetProperty("next_cursor").GetString()!;
        HttpResponseMessage second = await SendAsync(Get($"{GoalsPath}?cursor={Uri.EscapeDataString(cursor)}", session: session));
        Assert.Equal(1, (await BodyAsync(second)).GetProperty("items").GetArrayLength());

        Guid goalId = firstBody.GetProperty("items")[0].GetProperty("id").GetGuid();
        for (int index = 0; index < 26; index++)
        {
            string version = (await BodyAsync(await SendAsync(Get($"{GoalsPath}/{goalId}", session: session)))).GetProperty("version").GetString()!;
            HttpResponseMessage entry = await AppendAsync(session, goalId, Guid.NewGuid(), "contribution", "1.00", version);
            Assert.Equal(HttpStatusCode.Created, entry.StatusCode);
        }

        HttpResponseMessage entries = await SendAsync(Get($"{GoalsPath}/{goalId}/entries", session: session));
        JsonElement entriesBody = await BodyAsync(entries);
        Assert.Equal(25, entriesBody.GetProperty("items").GetArrayLength());
        string entryCursor = entriesBody.GetProperty("next_cursor").GetString()!;
        HttpResponseMessage nextEntries = await SendAsync(Get($"{GoalsPath}/{goalId}/entries?cursor={Uri.EscapeDataString(entryCursor)}", session: session));
        Assert.Equal(1, (await BodyAsync(nextEntries)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task LedgerAuditLogsNeverCarryPrivateNamesNotesOrAmounts()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();
        await CreateGoalAsync(session, goalId, name: "Canary private goal", openingSetAside: "1234.56");
        HttpResponseMessage entry = await AppendAsync(session, goalId, Guid.NewGuid(), "contribution", "9.99", "1");
        Assert.Equal(HttpStatusCode.Created, entry.StatusCode);

        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("audit.goal_created", logs, StringComparison.Ordinal);
        Assert.Contains("audit.goal_entry_recorded", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("Canary private goal", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("1234.56", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("9.99", logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LedgerWritesLeaveImportedMoneyAndReportsUnchanged()
    {
        var (session, customerId) = await NewCustomerAsync();
        HttpResponseMessage account = await SendAsync(Post("/v1/finance/accounts", Json(new { display_name = "Cheque" }), session: session));
        Guid accountId = (await BodyAsync(account)).GetProperty("id").GetGuid();
        HttpResponseMessage categories = await SendAsync(Get("/v1/finance/categories", session: session));
        Guid categoryId = (await BodyAsync(categories)).GetProperty("categories")[0].GetProperty("id").GetGuid();
        Guid statementId = Guid.NewGuid();
        Guid transactionId = Guid.NewGuid();
        Guid merchantTagId = Guid.NewGuid();
        Guid merchantAliasId = Guid.NewGuid();
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (id, customer_id, financial_account_id, source_type, statement_label, statement_fingerprint, start_date, end_date, created_at, updated_at)
            VALUES ('{statementId}', '{customerId}', '{accountId}', 'generic_csv', 'synthetic', 'fp-{Guid.NewGuid():N}', DATE '2026-01-01', DATE '2026-01-31', NOW(), NOW());
            INSERT INTO transactions (id, customer_id, financial_account_id, statement_import_id, transaction_date, description, normalized_description, amount, category_id, source_type, source_row_number, identity_key, created_at, updated_at)
            VALUES ('{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-01-05', 'Synthetic row', 'synthetic row', -12.34, '{categoryId}', 'generic_csv', 1, 'ledger-independence', NOW(), NOW());
            INSERT INTO merchant_tags (id, customer_id, display_name, normalized_name, created_at, updated_at)
            VALUES ('{merchantTagId}', '{customerId}', 'Synthetic tag', 'synthetic tag', NOW(), NOW());
            INSERT INTO merchant_aliases (id, customer_id, display_alias, normalized_alias, merchant_tag_id, category_id, created_at, updated_at)
            VALUES ('{merchantAliasId}', '{customerId}', 'Synthetic alias', 'synthetic alias', '{merchantTagId}', '{categoryId}', NOW(), NOW());
            INSERT INTO salary_cycle_state (customer_id, revision, updated_at)
            VALUES ('{customerId}', 1, NOW());
            INSERT INTO salary_cycle_starts (id, customer_id, start_date, created_at)
            VALUES ('{Guid.NewGuid()}', '{customerId}', DATE '2026-01-05', NOW());
            """);

        string digest = await StringScalarAsync(IndependentFinanceDigestSql) ?? string.Empty;
        string reportBefore = await ReportTextAsync(session);
        Guid goalId = Guid.NewGuid();
        await CreateGoalAsync(session, goalId);
        Assert.Equal(HttpStatusCode.Created, (await AppendAsync(session, goalId, Guid.NewGuid(), "contribution", "100.00", "1")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await AppendAsync(session, goalId, Guid.NewGuid(), "withdrawal", "50.00", "2")).StatusCode);
        Assert.Equal(digest, await StringScalarAsync(IndependentFinanceDigestSql));
        Assert.Equal(reportBefore, await ReportTextAsync(session));

        string ledgerDigest = await StringScalarAsync("SELECT md5(COALESCE((SELECT string_agg(e::text, '|' ORDER BY e::text) FROM savings_goal_entries e), ''))") ?? string.Empty;
        HttpResponseMessage transactionEdit = await SendAsync(Patch(
            $"/v1/finance/transactions/{transactionId}",
            Json(new { expected_version = 1, changes = new { is_hidden_by_user = true }, confirm = true }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, transactionEdit.StatusCode);
        Assert.Equal(ledgerDigest, await StringScalarAsync("SELECT md5(COALESCE((SELECT string_agg(e::text, '|' ORDER BY e::text) FROM savings_goal_entries e), ''))"));
    }

    [Fact]
    public async Task ReversedStatusIsVisibleWithoutLoadingTheReversalPage()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();
        await CreateGoalAsync(session, goalId, openingSetAside: "0.00");

        Guid originalId = Guid.NewGuid();
        Assert.Equal(
            HttpStatusCode.Created,
            (await AppendAsync(session, goalId, originalId, "contribution", "100.00", "1")).StatusCode);

        for (int index = 0; index < 24; index++)
        {
            Assert.Equal(
                HttpStatusCode.Created,
                (await AppendAsync(
                    session,
                    goalId,
                    Guid.NewGuid(),
                    "contribution",
                    "1.00",
                    (index + 2).ToString(System.Globalization.CultureInfo.InvariantCulture))).StatusCode);
        }

        HttpResponseMessage reversal = await SendAsync(Post(
            $"{GoalsPath}/{goalId}/entries/{originalId}/reverse",
            Json(new
            {
                id = Guid.NewGuid(),
                occurred_on = "2026-12-31",
                note = (string?)null,
                expected_version = "26",
            }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, reversal.StatusCode);

        HttpResponseMessage first = await SendAsync(Get($"{GoalsPath}/{goalId}/entries", session: session));
        JsonElement firstBody = await BodyAsync(first);
        JsonElement original = firstBody
            .GetProperty("items")
            .EnumerateArray()
            .Single(item => item.GetProperty("id").GetGuid() == originalId);
        Assert.True(original.GetProperty("reversed").GetBoolean());
        string cursor = firstBody.GetProperty("next_cursor").GetString()!;

        HttpResponseMessage second = await SendAsync(Get(
            $"{GoalsPath}/{goalId}/entries?cursor={Uri.EscapeDataString(cursor)}",
            session: session));
        JsonElement reversalRow = (await BodyAsync(second))
            .GetProperty("items")
            .EnumerateArray()
            .Single(item => item.GetProperty("kind").GetString() == "reversal");
        Assert.Equal(originalId, reversalRow.GetProperty("reverses_entry_id").GetGuid());
    }

    [Fact]
    public async Task EveryGoalRouteEnforcesTheSharedAuthorityBodyAndQueryBoundaries()
    {
        var (session, _) = await NewCustomerAsync();
        Guid goalId = Guid.NewGuid();
        await CreateGoalAsync(session, goalId);
        Guid entryId = Guid.NewGuid();
        Assert.Equal(
            HttpStatusCode.Created,
            (await AppendAsync(session, goalId, entryId, "contribution", "100.00", "1")).StatusCode);

        var routes = new (string Name, string Method, string Path, string? Body, bool HasGoalId, bool IsWrite)[]
        {
            ("list", "GET", GoalsPath, null, false, false),
            ("detail", "GET", $"{GoalsPath}/{goalId}", null, true, false),
            ("create", "POST", GoalsPath, GoalJson(Guid.NewGuid()), false, true),
            ("update", "PATCH", $"{GoalsPath}/{goalId}", Json(new { name = "Renamed", target_amount = "9000.00", target_date = (string?)null, expected_version = "2" }), true, true),
            ("archive", "POST", $"{GoalsPath}/{goalId}/archive", Json(new { expected_version = "2" }), true, true),
            ("restore", "POST", $"{GoalsPath}/{goalId}/restore", Json(new { expected_version = "2" }), true, true),
            ("entries", "GET", $"{GoalsPath}/{goalId}/entries", null, true, false),
            ("append", "POST", $"{GoalsPath}/{goalId}/entries", EntryJson(Guid.NewGuid(), "contribution", "1.00", "2"), true, true),
            ("reverse", "POST", $"{GoalsPath}/{goalId}/entries/{entryId}/reverse", Json(new { id = Guid.NewGuid(), occurred_on = "2026-03-01", note = (string?)null, expected_version = "2" }), true, true),
        };

        foreach (var route in routes)
        {
            Assert.Equal(
                HttpStatusCode.Unauthorized,
                (await SendAsync(RouteRequest(route.Method, route.Path, route.Body, null, session, null))).StatusCode);
            Assert.Equal(
                HttpStatusCode.Forbidden,
                (await SendAsync(RouteRequest(route.Method, route.Path, route.Body, TestEnvironment.ApiSecret, session, "http://evil.test"))).StatusCode);
            Assert.Equal(
                HttpStatusCode.Unauthorized,
                (await SendAsync(RouteRequest(route.Method, route.Path, route.Body, TestEnvironment.ApiSecret, "not-a-session", null))).StatusCode);
        }

        var (otherSession, otherCustomerId) = await NewCustomerAsync();
        await ExecuteSqlAsync($"UPDATE customers SET is_admin = TRUE WHERE id = '{otherCustomerId}'");
        HttpResponseMessage otherList = await SendAsync(Get(GoalsPath, session: otherSession));
        Assert.Equal(HttpStatusCode.OK, otherList.StatusCode);
        Assert.Equal(0, (await BodyAsync(otherList)).GetProperty("items").GetArrayLength());
        foreach (var route in routes.Where(route => route.HasGoalId))
        {
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await SendAsync(RouteRequest(route.Method, route.Path, route.Body, TestEnvironment.ApiSecret, otherSession, null))).StatusCode);
        }

        string oversized = Json(new { value = new string('x', 17 * 1024) });
        foreach (var route in routes.Where(route => route.IsWrite))
        {
            Assert.Equal(
                HttpStatusCode.RequestEntityTooLarge,
                (await SendAsync(RouteRequest(route.Method, route.Path, oversized, TestEnvironment.ApiSecret, session, null))).StatusCode);
        }
        Assert.Equal(
            HttpStatusCode.RequestEntityTooLarge,
            (await SendAsync(PostChunked($"{GoalsPath}/{goalId}/entries", oversized, session: session))).StatusCode);

        foreach (string path in new[]
        {
            $"{GoalsPath}?bogus=1",
            $"{GoalsPath}?status=active&status=archived",
            $"{GoalsPath}?cursor=a&cursor=b",
            $"{GoalsPath}/{goalId}/entries?bogus=1",
            $"{GoalsPath}/{goalId}/entries?cursor=a&cursor=b",
        })
        {
            Assert.Equal(
                HttpStatusCode.BadRequest,
                (await SendAsync(Get(path, session: session))).StatusCode);
        }
    }

    [Fact]
    public async Task GoalRoutesShareTheFinanceRateLimitBucket()
    {
        var (session, _) = await NewCustomerAsync();
        const string ip = "203.0.113.77";

        HttpResponseMessage? last = null;
        for (int index = 0; index < 1000; index++)
        {
            last?.Dispose();
            last = await SendAsync(WithTestIp(Get(GoalsPath, session: session), ip));
            Assert.Equal(HttpStatusCode.OK, last.StatusCode);
        }
        last?.Dispose();

        foreach (HttpRequestMessage request in new[]
        {
            Get(GoalsPath, session: session),
            Post(GoalsPath, GoalJson(Guid.NewGuid()), session: session),
            Get($"{GoalsPath}/{Guid.NewGuid()}/entries", session: session),
        })
        {
            HttpResponseMessage response = await SendAsync(WithTestIp(request, ip));
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("rate_limited", await ErrorKindAsync(response));
        }
    }

    private static HttpRequestMessage RouteRequest(string method,
                                                   string path,
                                                   string? body,
                                                   string? secret,
                                                   string? session,
                                                   string? origin) =>
        method switch
        {
            "GET" => Get(path, secret, session, origin),
            "POST" => Post(path, body ?? "{}", secret, session, origin),
            "PATCH" => Patch(path, body ?? "{}", secret, session, origin),
            _ => throw new InvalidOperationException(method),
        };

    private static HttpRequestMessage WithTestIp(HttpRequestMessage request, string ip)
    {
        request.Headers.Add("X-Test-Remote-Ip", ip);

        return request;
    }

    private async Task<string> ReportTextAsync(string session)
    {
        HttpResponseMessage response = await SendAsync(Post("/v1/finance/reports/query", Json(new { view = "overview" }), session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);

        return body.GetProperty("current").GetRawText() + body.GetProperty("categories").GetRawText();
    }
}
