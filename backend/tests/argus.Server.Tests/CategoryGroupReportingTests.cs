using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using argus.Server.Reporting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace argus.Server.Tests;

/// <summary>
/// Full-stack grouping reconciliation through the guarded report API. The
/// projection is built from the same snapshot and category amounts as the
/// existing Money out headline; these tests never sum edge-case fixtures in the
/// test process to declare success.
/// </summary>
public sealed class CategoryGroupReportingTests(KitFactory factory) : TransactionTestBase(factory)
{
    private const string ReportPath = "/v1/finance/reports/query";
    private const string GroupsPath = "/v1/finance/category-groups";

    private static object CustomBody(DateOnly start, DateOnly end, string view = "overview", Guid? categoryId = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["view"] = view,
            ["period"] = new
            {
                mode = "custom",
                start_date = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                end_date = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
        };
        if (categoryId is not null)
        {
            body["filters"] = new { category_id = categoryId };
        }

        return body;
    }

    private async Task<JsonElement> ReportAsync(string session, object body)
    {
        HttpResponseMessage response = await SendAsync(Post(ReportPath, Json(body), session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private static async Task<JsonElement> ReportAsync(HttpClient client, string session, object body)
    {
        using HttpResponseMessage response = await SendAsync(client, Post(ReportPath, Serialize(body), session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private async Task<Guid> CategoryIdAsync(string session, string name)
    {
        HttpResponseMessage response = await SendAsync(Get("/v1/finance/categories", session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement categories = await BodyAsync(response);
        return categories.GetProperty("categories").EnumerateArray()
            .Single(category => category.GetProperty("display_name").GetString() == name)
            .GetProperty("id")
            .GetGuid();
    }

    private async Task<Guid> CreateCategoryAsync(string session, string name, string kind = "Expense")
    {
        HttpResponseMessage response = await SendAsync(Post(
            "/v1/finance/categories",
            Json(new { display_name = name, kind }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> CreateGroupAsync(string session, string name, string revision)
    {
        HttpResponseMessage response = await SendAsync(Post(
            GroupsPath,
            Json(new { display_name = name, expected_revision = revision }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private async Task<JsonElement> SetMembershipAsync(string session,
                                                       Guid categoryId,
                                                       Guid? groupId,
                                                       string revision)
    {
        HttpResponseMessage response = await SendAsync(Patch(
            $"{GroupsPath}/memberships/{categoryId}",
            Json(new { group_id = groupId, expected_revision = revision }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private static Guid GroupId(JsonElement snapshot, string name) =>
        snapshot.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("display_name").GetString() == name)
            .GetProperty("id")
            .GetGuid();

    private static JsonElement Group(JsonElement breakdown, string name) =>
        breakdown.GetProperty("groups").EnumerateArray()
            .Single(group => group.GetProperty("display_name").GetString() == name);

    private static JsonElement CategoryRow(JsonElement rows, Guid categoryId) =>
        rows.EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == categoryId);

    private static decimal Money(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    private async Task<Guid?> TransactionCategoryAsync(Guid transactionId)
    {
        string? value = await StringScalarAsync(
            $"SELECT category_id::text FROM transactions WHERE id = '{transactionId}'");

        return value is null ? null : Guid.Parse(value);
    }

    [Fact]
    public async Task GroupSubtotalsAndUngroupedRowsReconcileToHeadlineMoneyOut()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountId = await CreateAccountAsync(session);
        Guid fuel = await CategoryIdAsync(session, "Fuel");
        Guid parking = await CategoryIdAsync(session, "Parking and tolls");
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid income = await CreateCategoryAsync(session, "Wages", "Income");
        Guid statementId = await SeedStatementAsync(customerId, accountId);
        await ExecuteSqlAsync($"""
            UPDATE statement_imports SET start_date = DATE '2026-01-01', end_date = DATE '2026-01-31'
            WHERE id = '{statementId}';
            """);
        await SeedTransactionAsync(customerId, accountId, statementId, fuel, new DateOnly(2026, 1, 5), "Fuel", -900m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, parking, new DateOnly(2026, 1, 6), "Parking", -100m, 2);
        await SeedTransactionAsync(customerId, accountId, statementId, groceries, new DateOnly(2026, 1, 7), "Groceries", -200m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, income, new DateOnly(2026, 1, 8), "Salary", 500m, 4);

        JsonElement created = await CreateGroupAsync(session, "Transport", "1");
        Guid transport = GroupId(created, "Transport");
        JsonElement assigned = await SetMembershipAsync(session, fuel, transport, created.GetProperty("revision").GetString()!);
        _ = await SetMembershipAsync(session, parking, transport, assigned.GetProperty("revision").GetString()!);

        JsonElement report = await ReportAsync(session, CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        Assert.Equal("ready", report.GetProperty("status").GetString());
        Assert.Equal("1200.00", report.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());

        JsonElement breakdown = report.GetProperty("expense_group_breakdown");
        JsonElement transportRow = Group(breakdown, "Transport");
        Assert.Equal("1000.00", transportRow.GetProperty("amount").GetString());
        Assert.Equal(JsonValueKind.Null, transportRow.GetProperty("prior_amount").ValueKind);
        JsonElement members = transportRow.GetProperty("categories");
        Assert.Equal(2, members.GetArrayLength());
        Assert.Equal("900.00", CategoryRow(members, fuel).GetProperty("amount").GetString());
        Assert.Equal("100.00", CategoryRow(members, parking).GetProperty("amount").GetString());
        Assert.Equal(JsonValueKind.Object, CategoryRow(members, fuel).GetProperty("descriptor").ValueKind);

        JsonElement ungrouped = breakdown.GetProperty("ungrouped");
        Assert.Single(ungrouped.EnumerateArray());
        Assert.Equal("200.00", CategoryRow(ungrouped, groceries).GetProperty("amount").GetString());

        decimal groupSum = breakdown.GetProperty("groups").EnumerateArray()
            .Sum(group => Money(group.GetProperty("amount").GetString()!));
        decimal ungroupedSum = ungrouped.EnumerateArray()
            .Sum(row => Money(row.GetProperty("amount").GetString()!));
        Assert.Equal(1200m, groupSum + ungroupedSum);

        // The original complete category breakdown and headline are unchanged.
        Assert.Equal("900.00", report.GetProperty("categories").GetProperty("money_out").GetProperty("all_ranks")
            .EnumerateArray().Single(row => row.GetProperty("id").GetGuid() == fuel)
            .GetProperty("amount").GetString());

        // A category filter keeps the same filtered population for both views.
        JsonElement filtered = await ReportAsync(
            session,
            CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), categoryId: fuel));
        Assert.Equal("900.00", filtered.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());
        JsonElement filteredTransport = Group(filtered.GetProperty("expense_group_breakdown"), "Transport");
        Assert.Equal("900.00", filteredTransport.GetProperty("amount").GetString());
        Assert.Single(filteredTransport.GetProperty("categories").EnumerateArray());
        Assert.Equal(0, filtered.GetProperty("expense_group_breakdown").GetProperty("ungrouped").GetArrayLength());
    }

    [Fact]
    public async Task MoveUsesCurrentMembershipForBothPeriodsWithoutChangingTransactions()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountId = await CreateAccountAsync(session);
        Guid x = await CategoryIdAsync(session, "Fuel");
        Guid y = await CategoryIdAsync(session, "Parking and tolls");
        Guid statementId = await SeedStatementAsync(customerId, accountId);
        await ExecuteSqlAsync($"""
            UPDATE statement_imports SET start_date = DATE '2026-01-01', end_date = DATE '2026-02-28'
            WHERE id = '{statementId}';
            """);
        Guid currentX = await SeedTransactionAsync(customerId, accountId, statementId, x, new DateOnly(2026, 2, 5), "Current fuel", -100m, 1);
        Guid priorX = await SeedTransactionAsync(customerId, accountId, statementId, x, new DateOnly(2026, 1, 5), "Prior fuel", -50m, 2);
        Guid priorY = await SeedTransactionAsync(customerId, accountId, statementId, y, new DateOnly(2026, 1, 6), "Prior parking", -30m, 3);

        async Task<string> BaselineAsyncValue()
        {
            long count = await ScalarAsync($"SELECT COUNT(*) FROM transactions WHERE customer_id = '{customerId}'");
            string digest = (await StringScalarAsync(
                $"SELECT md5(string_agg(id::text || ':' || category_id::text || ':' || version::text || ':' || amount::text || ':' || transaction_date::text, ',' ORDER BY id)) FROM transactions WHERE customer_id = '{customerId}'"))!;

            return $"{count}|{digest}";
        }

        string before = await BaselineAsyncValue();

        JsonElement commute = await CreateGroupAsync(session, "Commute", "1");
        Guid commuteId = GroupId(commute, "Commute");
        JsonElement other = await CreateGroupAsync(session, "Other", commute.GetProperty("revision").GetString()!);
        Guid otherId = GroupId(other, "Other");
        JsonElement assigned = await SetMembershipAsync(session, x, commuteId, other.GetProperty("revision").GetString()!);
        assigned = await SetMembershipAsync(session, y, commuteId, assigned.GetProperty("revision").GetString()!);

        DateOnly start = new(2026, 2, 1);
        DateOnly end = new(2026, 2, 28);
        JsonElement report = await ReportAsync(session, CustomBody(start, end));
        Assert.Equal("100.00", report.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());
        Assert.Equal("80.00", report.GetProperty("prior").GetProperty("money").GetProperty("money_out").GetString());
        JsonElement beforeMove = report.GetProperty("expense_group_breakdown");
        Assert.Equal("100.00", Group(beforeMove, "Commute").GetProperty("amount").GetString());
        Assert.Equal("80.00", Group(beforeMove, "Commute").GetProperty("prior_amount").GetString());

        string revision = assigned.GetProperty("revision").GetString()!;
        JsonElement moved = await SetMembershipAsync(session, x, otherId, revision);

        JsonElement afterMove = await ReportAsync(session, CustomBody(start, end));
        Assert.Equal("100.00", afterMove.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());
        Assert.Equal("80.00", afterMove.GetProperty("prior").GetProperty("money").GetProperty("money_out").GetString());
        JsonElement breakdown = afterMove.GetProperty("expense_group_breakdown");
        JsonElement commuteAfter = Group(breakdown, "Commute");
        Assert.Equal("0.00", commuteAfter.GetProperty("amount").GetString());
        Assert.Equal("30.00", commuteAfter.GetProperty("prior_amount").GetString());
        JsonElement commutePriorOnly = CategoryRow(commuteAfter.GetProperty("categories"), y);
        Assert.Equal("0.00", commutePriorOnly.GetProperty("amount").GetString());
        Assert.Equal("30.00", commutePriorOnly.GetProperty("prior_amount").GetString());
        Assert.Equal(JsonValueKind.Null, commutePriorOnly.GetProperty("descriptor").ValueKind);
        JsonElement otherAfter = Group(breakdown, "Other");
        Assert.Equal("100.00", otherAfter.GetProperty("amount").GetString());
        Assert.Equal("50.00", otherAfter.GetProperty("prior_amount").GetString());
        Assert.Equal("100.00", CategoryRow(otherAfter.GetProperty("categories"), x).GetProperty("amount").GetString());
        Assert.Equal("50.00", CategoryRow(otherAfter.GetProperty("categories"), x).GetProperty("prior_amount").GetString());

        string afterTransactions = await BaselineAsyncValue();
        Assert.Equal(before, afterTransactions);
        Assert.Equal(x, await TransactionCategoryAsync(currentX));
        Assert.Equal(x, await TransactionCategoryAsync(priorX));
        Assert.Equal(y, await TransactionCategoryAsync(priorY));

        // Archiving a grouped Expense keeps its eligible historical amounts.
        HttpResponseMessage archived = await SendAsync(Post($"/v1/finance/categories/{x}/archive", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        JsonElement archivedReport = await ReportAsync(session, CustomBody(start, end));
        JsonElement archivedOther = Group(archivedReport.GetProperty("expense_group_breakdown"), "Other");
        Assert.True(CategoryRow(archivedOther.GetProperty("categories"), x).GetProperty("is_archived").GetBoolean());
        Assert.Equal("100.00", archivedOther.GetProperty("amount").GetString());
        Assert.Equal("100.00", archivedReport.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());

        // Leaving Expense removes the association; the negative amount remains in
        // the ungrouped Money out rows without joining a group.
        HttpResponseMessage kindAway = await SendAsync(Patch(
            $"/v1/finance/categories/{x}",
            Json(new { display_name = "Fuel", kind = "Income", confirm_kind_change = true }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, kindAway.StatusCode);
        JsonElement kindReport = await ReportAsync(session, CustomBody(start, end));
        Assert.False(kindReport.TryGetProperty("expense_group_breakdown", out JsonElement kindBreakdown) &&
                     kindBreakdown.GetProperty("groups").EnumerateArray()
                         .Any(group => group.GetProperty("display_name").GetString() == "Other"));
        Assert.Equal(1, kindReport.GetProperty("expense_group_breakdown").GetProperty("groups").GetArrayLength());
        JsonElement ungroupedX = CategoryRow(
            kindReport.GetProperty("expense_group_breakdown").GetProperty("ungrouped"),
            x);
        Assert.Equal("100.00", ungroupedX.GetProperty("amount").GetString());
        Assert.Equal("50.00", ungroupedX.GetProperty("prior_amount").GetString());

        // Group removal leaves its categories ungrouped and the headline intact.
        HttpResponseMessage revisionBody = await SendAsync(Get(GroupsPath, session: session));
        string currentRevision = (await BodyAsync(revisionBody)).GetProperty("revision").GetString()!;
        HttpResponseMessage deletedOther = await SendAsync(DeleteJson(
            $"{GroupsPath}/{otherId}",
            Json(new { expected_revision = currentRevision }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, deletedOther.StatusCode);
        string revisionAfterOther = (await BodyAsync(deletedOther)).GetProperty("revision").GetString()!;

        HttpResponseMessage deletedCommute = await SendAsync(DeleteJson(
            $"{GroupsPath}/{commuteId}",
            Json(new { expected_revision = revisionAfterOther }),
            session: session));
        Assert.Equal(HttpStatusCode.OK, deletedCommute.StatusCode);

        JsonElement finalReport = await ReportAsync(session, CustomBody(start, end));
        Assert.False(finalReport.TryGetProperty("expense_group_breakdown", out _));
        Assert.Equal("100.00", finalReport.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());
        Assert.Equal("80.00", finalReport.GetProperty("prior").GetProperty("money").GetProperty("money_out").GetString());
        Assert.Equal(y, await TransactionCategoryAsync(priorY));
    }

    [Fact]
    public async Task GroupedMixedFixtureReconcilesBeforeAndAfterHeadlineRowPopulationAndSums()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountA = await CreateAccountAsync(session, "Mixed A");
        Guid accountB = await CreateAccountAsync(session, "Mixed B");
        var (systemId, _) = await DefaultCategoriesAsync(session);
        Guid c1 = await CreateCategoryAsync(session, "Mixed fuel");
        Guid c2 = await CreateCategoryAsync(session, "Mixed parking");
        Guid c3 = await CreateCategoryAsync(session, "Mixed tolls");
        Guid c4 = await CreateCategoryAsync(session, "Mixed groceries");
        Guid c5 = await CreateCategoryAsync(session, "Mixed dining");
        Guid c6 = await CreateCategoryAsync(session, "Mixed health");
        Guid income = await CreateCategoryAsync(session, "Mixed salary", "Income");
        Guid transfer = await CreateCategoryAsync(session, "Mixed transfer", "Transfer");
        Guid excluded = await CreateCategoryAsync(session, "Mixed excluded", "Excluded");
        Guid statementA = await SeedStatementAsync(customerId, accountA, label: "Mixed visible");
        Guid statementB = await SeedStatementAsync(customerId, accountB, label: "Mixed second account");
        Guid hiddenStatement = await SeedStatementAsync(customerId, accountA, hidden: true, label: "Mixed hidden");
        await ExecuteSqlAsync($"""
            UPDATE statement_imports SET start_date = DATE '2026-01-01', end_date = DATE '2026-01-31'
            WHERE id IN ('{statementA}', '{statementB}', '{hiddenStatement}');
            """);
        Guid tag = await SeedTagAsync(customerId, "Mixed tag");

        await SeedTransactionAsync(customerId, accountA, statementA, c1, new DateOnly(2026, 1, 5), "Fuel", -300m, 1, [tag]);
        await SeedTransactionAsync(customerId, accountA, statementA, c2, new DateOnly(2026, 1, 6), "Parking", -50m, 2);
        await SeedTransactionAsync(customerId, accountA, statementA, c2, new DateOnly(2026, 1, 7), "Unconfirmed parking", -7m, 3, categoryConfirmed: false);
        await SeedTransactionAsync(customerId, accountB, statementB, c3, new DateOnly(2026, 1, 8), "Tolls", -25m, 1);
        await SeedTransactionAsync(customerId, accountB, statementB, c4, new DateOnly(2026, 1, 9), "Groceries", -10m, 2);
        await SeedTransactionAsync(customerId, accountA, statementA, c5, new DateOnly(2026, 1, 10), "Dining", -5m, 4);
        await SeedTransactionAsync(customerId, accountA, statementA, c6, new DateOnly(2026, 1, 11), "Health", -1m, 5);
        await SeedTransactionAsync(customerId, accountA, statementA, c1, new DateOnly(2026, 1, 12), "Fuel refund", 20m, 6);
        await SeedTransactionAsync(customerId, accountA, statementA, income, new DateOnly(2026, 1, 13), "Salary", 1000m, 7);
        await SeedTransactionAsync(customerId, accountA, statementA, income, new DateOnly(2026, 1, 14), "Income outflow", -40m, 8);
        await SeedTransactionAsync(customerId, accountA, statementA, transfer, new DateOnly(2026, 1, 15), "Transfer", -100m, 9);
        await SeedTransactionAsync(customerId, accountA, statementA, excluded, new DateOnly(2026, 1, 16), "Excluded", -100m, 10);
        await SeedTransactionAsync(customerId, accountA, statementA, systemId, new DateOnly(2026, 1, 17), "Uncategorised", -40m, 11);
        await SeedTransactionAsync(customerId, accountA, statementA, c1, new DateOnly(2026, 1, 18), "Hidden individual", -999m, 12, hidden: true);
        await SeedTransactionAsync(customerId, accountA, hiddenStatement, transfer, new DateOnly(2026, 1, 19), "Hidden transfer", -600m, 1);
        await SeedTransactionAsync(customerId, accountA, hiddenStatement, excluded, new DateOnly(2026, 1, 20), "Hidden excluded", -300m, 2);
        await SeedTransactionAsync(customerId, accountA, hiddenStatement, income, new DateOnly(2026, 1, 21), "Hidden income", 888m, 3);

        object Body(Guid? account = null, Guid? category = null, Guid? merchantTag = null, string? direction = null)
        {
            var filters = new Dictionary<string, object?>();
            if (account is not null)
            {
                filters["financial_account_id"] = account;
            }
            if (category is not null)
            {
                filters["category_id"] = category;
            }
            if (merchantTag is not null)
            {
                filters["merchant_tag"] = merchantTag.Value.ToString("D");
            }
            if (direction is not null)
            {
                filters["direction"] = direction;
            }

            return new
            {
                view = "overview",
                period = new { mode = "custom", start_date = "2026-01-01", end_date = "2026-01-31" },
                filters,
            };
        }

        var cases = new List<(string Name, object Body)>
        {
            ("all", Body()),
            ("account", Body(account: accountB)),
            ("category", Body(category: c2)),
            ("tag", Body(merchantTag: tag)),
            ("direction_out", Body(direction: "out")),
            ("direction_in", Body(direction: "in")),
            ("narrow_dates", new
            {
                view = "overview",
                period = new { mode = "custom", start_date = "2026-01-05", end_date = "2026-01-10" },
            }),
        };
        var baseline = new Dictionary<string, (string Money, string Categories, string Transfers, string Excluded, string Hidden)>(StringComparer.Ordinal);
        foreach ((string name, object body) in cases)
        {
            JsonElement report = await ReportAsync(session, body);
            baseline[name] = (
                report.GetProperty("current").GetProperty("money").GetRawText(),
                report.GetProperty("categories").GetProperty("money_out").GetRawText(),
                report.GetProperty("current").GetProperty("transfers").GetRawText(),
                report.GetProperty("current").GetProperty("excluded").GetRawText(),
                report.GetProperty("current").GetProperty("hidden").GetRawText());
        }

        JsonElement all = await ReportAsync(session, Body());
        Assert.Equal("478.00", all.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString());
        Assert.Equal("1020.00", all.GetProperty("current").GetProperty("money").GetProperty("money_in").GetString());
        Assert.Equal(1L, all.GetProperty("current").GetProperty("transfers").GetProperty("count").GetInt64());
        Assert.Equal(1L, all.GetProperty("current").GetProperty("excluded").GetProperty("count").GetInt64());
        Assert.Equal(4L, all.GetProperty("current").GetProperty("hidden").GetProperty("count").GetInt64());

        JsonElement transport = await CreateGroupAsync(session, "Transport", "1");
        Guid transportId = GroupId(transport, "Transport");
        JsonElement essentials = await CreateGroupAsync(session, "Essentials", transport.GetProperty("revision").GetString()!);
        Guid essentialsId = GroupId(essentials, "Essentials");
        string revision = essentials.GetProperty("revision").GetString()!;
        foreach (Guid category in new[] { c1, c2, c3 })
        {
            revision = (await SetMembershipAsync(session, category, transportId, revision))
                .GetProperty("revision").GetString()!;
        }
        foreach (Guid category in new[] { c4, c5, c6 })
        {
            revision = (await SetMembershipAsync(session, category, essentialsId, revision))
                .GetProperty("revision").GetString()!;
        }

        foreach ((string name, object body) in cases)
        {
            JsonElement grouped = await ReportAsync(session, body);
            Assert.Equal(baseline[name].Money, grouped.GetProperty("current").GetProperty("money").GetRawText());
            Assert.Equal(baseline[name].Categories, grouped.GetProperty("categories").GetProperty("money_out").GetRawText());
            Assert.Equal(baseline[name].Transfers, grouped.GetProperty("current").GetProperty("transfers").GetRawText());
            Assert.Equal(baseline[name].Excluded, grouped.GetProperty("current").GetProperty("excluded").GetRawText());
            Assert.Equal(baseline[name].Hidden, grouped.GetProperty("current").GetProperty("hidden").GetRawText());

            decimal headline = Money(grouped.GetProperty("current").GetProperty("money").GetProperty("money_out").GetString()!);
            if (grouped.TryGetProperty("expense_group_breakdown", out JsonElement breakdown))
            {
                decimal groupedSum = breakdown.GetProperty("groups").EnumerateArray()
                    .Sum(row => Money(row.GetProperty("amount").GetString()!));
                decimal ungroupedSum = breakdown.GetProperty("ungrouped").EnumerateArray()
                    .Sum(row => Money(row.GetProperty("amount").GetString()!));
                Assert.Equal(headline, groupedSum + ungroupedSum);
                Assert.Equal(headline, SumRows(grouped.GetProperty("categories").GetProperty("money_out").GetProperty("all_ranks")));
            }
            else
            {
                Assert.Equal(0m, headline);
            }
        }

        JsonElement groupedAll = await ReportAsync(session, Body());
        JsonElement breakdownAll = groupedAll.GetProperty("expense_group_breakdown");
        Assert.Equal("382.00", Group(breakdownAll, "Transport").GetProperty("amount").GetString());
        Assert.Equal("16.00", Group(breakdownAll, "Essentials").GetProperty("amount").GetString());
        Guid[] ungroupedIds = breakdownAll.GetProperty("ungrouped").EnumerateArray()
            .Select(row => row.GetProperty("id").GetGuid())
            .OrderBy(id => id)
            .ToArray();
        Assert.Equal(2, ungroupedIds.Length);
        Assert.Contains(systemId, ungroupedIds);
        Assert.Contains(income, ungroupedIds);
        Assert.DoesNotContain(c1, ungroupedIds);
        Assert.Equal(478m, breakdownAll.GetProperty("groups").EnumerateArray().Sum(row => Money(row.GetProperty("amount").GetString()!)) +
                          breakdownAll.GetProperty("ungrouped").EnumerateArray().Sum(row => Money(row.GetProperty("amount").GetString()!)));
    }

    private static decimal SumRows(JsonElement rows) =>
        rows.EnumerateArray().Sum(row => Money(row.GetProperty("amount").GetString()!));

    [Fact]
    public async Task AlternateProjectionIsAbsentWheneverNoGroupContributesAcrossBranches()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountId = await CreateAccountAsync(session);
        Guid fuel = await CategoryIdAsync(session, "Fuel");
        Guid statementId = await SeedStatementAsync(customerId, accountId);
        await ExecuteSqlAsync($"""
            UPDATE statement_imports SET start_date = DATE '2026-01-01', end_date = DATE '2026-01-31'
            WHERE id = '{statementId}';
            """);
        await SeedTransactionAsync(customerId, accountId, statementId, fuel, new DateOnly(2026, 1, 5), "Fuel", -25m, 1);

        JsonElement noGroups = await ReportAsync(session, CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        Assert.False(noGroups.TryGetProperty("expense_group_breakdown", out _));

        JsonElement emptyGroup = await CreateGroupAsync(session, "Empty", "1");
        JsonElement configured = await ReportAsync(session, CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        Assert.False(configured.TryGetProperty("expense_group_breakdown", out _));

        _ = await SetMembershipAsync(
            session,
            fuel,
            GroupId(emptyGroup, "Empty"),
            emptyGroup.GetProperty("revision").GetString()!);
        JsonElement overview = await ReportAsync(session, CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        Assert.True(overview.TryGetProperty("expense_group_breakdown", out _));
        Assert.Equal(JsonValueKind.Null, Group(overview.GetProperty("expense_group_breakdown"), "Empty")
            .GetProperty("prior_amount").ValueKind);

        foreach (string view in new[] { "category", "comparison" })
        {
            object body = view == "category"
                ? CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), view, fuel)
                : CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), view);
            JsonElement otherView = await ReportAsync(session, body);
            Assert.False(otherView.TryGetProperty("expense_group_breakdown", out _));
        }

        JsonElement setup = await ReportAsync(session, new { view = "overview" });
        Assert.Equal("setup_required", setup.GetProperty("status").GetString());
        Assert.False(setup.TryGetProperty("expense_group_breakdown", out _));

        var (emptySession, _) = await NewCustomerAsync();
        JsonElement noData = await ReportAsync(emptySession, CustomBody(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        Assert.Equal("no_data", noData.GetProperty("status").GetString());
        Assert.False(noData.TryGetProperty("expense_group_breakdown", out _));
    }

    [Fact]
    public async Task OneReportSnapshotKeepsOneOwnedGroupingVersionThroughAConcurrentMove()
    {
        var injector = new BarrierReportFaultInjector();
        using var concurrentFactory = new KitFactory(null, null, injector);
        using WebApplicationFactory<Program> datedHost = concurrentFactory.WithReportingDate(new DateOnly(2026, 2, 15));
        using HttpClient client = datedHost.CreateClient();
        var db = concurrentFactory.CreateDb();

        string email = $"group-race-{Guid.NewGuid():N}@example.test";
        (string session, string customerEmail) = await RegisterAndLoginAsync(client, concurrentFactory, email);
        string moveSession = await LoginAsync(client, customerEmail);
        Guid customerId;
        using (HttpResponseMessage me = await SendAsync(client, Get("/v1/me", session)))
        {
            customerId = (await BodyAsync(me)).GetProperty("id").GetGuid();
        }

        Guid accountId = await CreateAccountAsync(client, session);
        Guid x = await CreateCategoryAsync(client, session, "Race fuel");
        Guid y = await CreateCategoryAsync(client, session, "Race parking");
        Guid statementId = Guid.NewGuid();
        await using (NpgsqlConnection connection = await db.OpenAsync())
        {
            await PersistenceTestSupport.ExecuteAsync(connection, $"""
                INSERT INTO statement_imports (
                    id, customer_id, financial_account_id, source_type, statement_label,
                    statement_fingerprint, start_date, end_date, created_at, updated_at)
                VALUES ('{statementId}', '{customerId}', '{accountId}', 'generic_csv', 'Group snapshot',
                        'group-snapshot-{Guid.NewGuid():N}', DATE '2026-01-01', DATE '2026-02-28', NOW(), NOW());
                INSERT INTO transactions (
                    id, customer_id, financial_account_id, statement_import_id, transaction_date,
                    description, normalized_description, amount, category_id, category_confirmed,
                    source_type, source_row_number, identity_key, created_at, updated_at)
                VALUES
                    ('{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-02-05',
                     'Current fuel', 'current fuel', -100.00, '{x}', TRUE, 'generic_csv', 1, 'group-race-1', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-01-05',
                     'Prior fuel', 'prior fuel', -50.00, '{x}', TRUE, 'generic_csv', 2, 'group-race-2', NOW(), NOW()),
                    ('{Guid.NewGuid()}', '{customerId}', '{accountId}', '{statementId}', DATE '2026-01-06',
                     'Prior parking', 'prior parking', -30.00, '{y}', TRUE, 'generic_csv', 3, 'group-race-3', NOW(), NOW());
                """);
        }

        JsonElement firstGroup = await CreateGroupAsync(client, session, "Commute", "1");
        Guid commute = GroupId(firstGroup, "Commute");
        JsonElement secondGroup = await CreateGroupAsync(client, session, "Other", firstGroup.GetProperty("revision").GetString()!);
        Guid other = GroupId(secondGroup, "Other");
        JsonElement assigned = await SetMembershipAsync(client, session, x, commute, secondGroup.GetProperty("revision").GetString()!);
        assigned = await SetMembershipAsync(client, session, y, commute, assigned.GetProperty("revision").GetString()!);

        (string foreignSession, _) = await RegisterAndLoginAsync(client, concurrentFactory, "foreign");
        JsonElement foreign = await CreateGroupAsync(client, foreignSession, "Foreign only name");
        Assert.NotEqual(Guid.Empty, GroupId(foreign, "Foreign only name"));

        object body = CustomBody(new DateOnly(2026, 2, 1), new DateOnly(2026, 2, 28));
        Task<HttpResponseMessage> reportTask = SendAsync(client, Post(ReportPath, Json(body), session));
        Assert.True(injector.Reached.Wait(TimeSpan.FromSeconds(10)), "the report did not reach the snapshot barrier");

        Task<HttpResponseMessage> moveTask = SendAsync(client, Patch(
            $"{GroupsPath}/memberships/{x}",
            Json(new { group_id = other, expected_revision = assigned.GetProperty("revision").GetString() }),
            moveSession));
        await WaitForExclusiveAdmissionWaitAsync(db);
        Assert.False(reportTask.IsCompleted, "the report released before the pending move was observed");
        Assert.False(moveTask.IsCompleted, "the move did not wait for the report's shared customer admission");

        injector.Release.Set();
        HttpResponseMessage pausedResponse = await reportTask;
        Assert.Equal(HttpStatusCode.OK, pausedResponse.StatusCode);
        JsonElement paused = await BodyAsync(pausedResponse);
        JsonElement pausedBreakdown = paused.GetProperty("expense_group_breakdown");
        Assert.Equal("100.00", Group(pausedBreakdown, "Commute").GetProperty("amount").GetString());
        Assert.Equal("80.00", Group(pausedBreakdown, "Commute").GetProperty("prior_amount").GetString());
        Assert.DoesNotContain("Foreign only name", paused.GetRawText(), StringComparison.Ordinal);

        HttpResponseMessage movedResponse = await moveTask;
        Assert.Equal(HttpStatusCode.OK, movedResponse.StatusCode);

        JsonElement fresh = await ReportAsync(client, session, body);
        JsonElement freshBreakdown = fresh.GetProperty("expense_group_breakdown");
        Assert.Equal("0.00", Group(freshBreakdown, "Commute").GetProperty("amount").GetString());
        Assert.Equal("30.00", Group(freshBreakdown, "Commute").GetProperty("prior_amount").GetString());
        Assert.Equal("100.00", Group(freshBreakdown, "Other").GetProperty("amount").GetString());
        Assert.Equal("50.00", Group(freshBreakdown, "Other").GetProperty("prior_amount").GetString());
        Assert.DoesNotContain("Foreign only name", fresh.GetRawText(), StringComparison.Ordinal);
    }

    private static async Task WaitForExclusiveAdmissionWaitAsync(TestDatabase db)
    {
        Stopwatch watch = Stopwatch.StartNew();
        await using NpgsqlConnection observer = await db.OpenAsync();
        string diagnostics = string.Empty;
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            await using NpgsqlCommand command = observer.CreateCommand();
            command.CommandText = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity
                    WHERE state = 'active'
                      AND cardinality(pg_blocking_pids(pid)) > 0
                      AND query LIKE '%FROM customers%'
                      AND query LIKE '%FOR UPDATE%'
                )
                """;
            if ((bool)(await command.ExecuteScalarAsync())!)
            {
                return;
            }

            if (watch.Elapsed > TimeSpan.FromSeconds(2))
            {
                await using NpgsqlCommand snapshot = observer.CreateCommand();
                snapshot.CommandText = """
                    SELECT string_agg(
                        pid::text || '|' || state || '|' || coalesce(wait_event_type, '') || '|' ||
                        coalesce(wait_event, '') || '|' || array_to_string(pg_blocking_pids(pid), ',') || '|' ||
                        left(query, 120),
                        E'\n' ORDER BY pid)
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                    """;
                diagnostics = (await snapshot.ExecuteScalarAsync() as string) ?? string.Empty;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"the group write did not reach the exclusive customer-admission wait\n{diagnostics}");
    }

    private sealed class BarrierReportFaultInjector : IReportFaultInjector
    {
        public ManualResetEventSlim Reached { get; } = new(false);

        public ManualResetEventSlim Release { get; } = new(false);

        public void OnStep(ReportFaultPoints point)
        {
            if (point != ReportFaultPoints.AfterTotals)
            {
                return;
            }

            Reached.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<(string Session, string Email)> RegisterAndLoginAsync(HttpClient client,
                                                                                    KitFactory factory,
                                                                                    string suffix)
    {
        string email = $"group-race-{suffix}-{Guid.NewGuid():N}@example.test";
        string password = TestEnvironment.GoodPassword;
        using (HttpResponseMessage register = await SendAsync(client, Post("/v1/register", Serialize(new { email }))))
        {
            Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);
        }
        string token = factory.Mailer.LastToken("verification", email)!;
        using (HttpResponseMessage verify = await SendAsync(client, Post("/v1/verify", Serialize(new { token, password }))))
        {
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        }
        using HttpResponseMessage login = await SendAsync(client, Post("/v1/login", Serialize(new { email, password })));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        return ((await BodyAsync(login)).GetProperty("token").GetString()!, email);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email)
    {
        using HttpResponseMessage login = await SendAsync(client, Post(
            "/v1/login",
            Serialize(new { email, password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        return (await BodyAsync(login)).GetProperty("token").GetString()!;
    }

    private static async Task<Guid> CreateAccountAsync(HttpClient client, string session)
    {
        using HttpResponseMessage response = await SendAsync(client, Post(
            "/v1/finance/accounts",
            Serialize(new { display_name = "Group account" }),
            session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateCategoryAsync(HttpClient client, string session, string name)
    {
        using HttpResponseMessage response = await SendAsync(client, Post(
            "/v1/finance/categories",
            Serialize(new { display_name = name, kind = "Expense" }),
            session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> CreateGroupAsync(HttpClient client, string session, string name)
    {
        using HttpResponseMessage response = await SendAsync(client, Post(
            GroupsPath,
            Serialize(new { display_name = name, expected_revision = "0" }),
            session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private static async Task<JsonElement> CreateGroupAsync(HttpClient client,
                                                            string session,
                                                            string name,
                                                            string revision)
    {
        using HttpResponseMessage response = await SendAsync(client, Post(
            GroupsPath,
            Serialize(new { display_name = name, expected_revision = revision }),
            session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await BodyAsync(response);
    }

    private static async Task<JsonElement> SetMembershipAsync(HttpClient client,
                                                              string session,
                                                              Guid categoryId,
                                                              Guid groupId,
                                                              string revision)
    {
        using HttpResponseMessage response = await SendAsync(client, Patch(
            $"{GroupsPath}/memberships/{categoryId}",
            Serialize(new { group_id = groupId, expected_revision = revision }),
            session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private static HttpRequestMessage Get(string path, string? session = null) =>
        Request(HttpMethod.Get, path, null, session);

    private static HttpRequestMessage Post(string path, string json, string? session = null) =>
        Request(HttpMethod.Post, path, json, session);

    private static HttpRequestMessage Patch(string path, string json, string? session = null) =>
        Request(HttpMethod.Patch, path, json, session);

    private static HttpRequestMessage DeleteJson(string path, string json, string? session = null) =>
        Request(HttpMethod.Delete, path, json, session);

    private static HttpRequestMessage Request(HttpMethod method, string path, string? json, string? session)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null)
        {
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        }
        request.Headers.Add("X-81e1a205-ec1c-4e03-b785-9748db1e7677-Application-Secret", TestEnvironment.ApiSecret);
        if (session is not null)
        {
            request.Headers.Add("X-81e1a205-ec1c-4e03-b785-9748db1e7677-Session", session);
        }
        return request;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request) =>
        await client.SendAsync(request);

    private static string Serialize(object value) => JsonSerializer.Serialize(value);
}
