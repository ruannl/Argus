using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Budgets;
using argus.Server.Reporting;

namespace argus.Server.Tests;

public sealed class BudgetPlanContractTests(KitFactory factory) : BudgetTestBase(factory)
{
    [Fact]
    public async Task GetReturnsEligibleExpenseRosterAtRevisionZero()
    {
        var (session, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);

        HttpResponseMessage response = await GetBudgetsAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        JsonElement body = await BodyAsync(response);
        Assert.Equal("ZAR", body.GetProperty("currency").GetString());
        Assert.Equal("0", body.GetProperty("revision").GetString());

        bool groceries = false;
        foreach (JsonElement row in body.GetProperty("categories").EnumerateArray())
        {
            string name = row.GetProperty("display_name").GetString()!;
            Assert.NotEqual("Salary", name);
            Assert.NotEqual("Uncategorised", name);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("planned_amount").ValueKind);
            if (name == "Groceries")
            {
                groceries = true;
                Assert.False(row.GetProperty("is_archived").GetBoolean());
            }
        }
        Assert.True(groceries);

        HttpResponseMessage withQuery = await SendAsync(Get($"{BudgetsPath}?extra=1", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, withQuery.StatusCode);
    }

    [Fact]
    public async Task SaveChangeClearAndNoOpUseOneRevision()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        HttpResponseMessage first = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        JsonElement firstBody = await BodyAsync(first);
        Assert.Equal("1", firstBody.GetProperty("revision").GetString());
        Assert.Equal("5000.00", Row(firstBody, groceries).GetProperty("planned_amount").GetString());
        Assert.Equal(1L, await StateRevisionAsync(customerId));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(1L, await PlanChangedRevisionAsync(customerId, groceries));

        Factory.LogCapture.Clear();
        HttpResponseMessage noOp = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, noOp.StatusCode);
        Assert.Equal("1", (await BodyAsync(noOp)).GetProperty("revision").GetString());
        Assert.Equal(1L, await StateRevisionAsync(customerId));
        Assert.False(Factory.LogCapture.Contains("audit.finance_budget_plan_saved"));

        HttpResponseMessage changed = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "6000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("2", (await BodyAsync(changed)).GetProperty("revision").GetString());
        Assert.Equal("6000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(2L, await PlanChangedRevisionAsync(customerId, groceries));

        HttpResponseMessage cleared = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "2",
            changes = new[] { new { category_id = groceries, planned_amount = (string?)null } },
        }));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal("3", (await BodyAsync(cleared)).GetProperty("revision").GetString());
        Assert.Null(await PlanAmountAsync(customerId, groceries));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
        Assert.Equal(3L, await StateRevisionAsync(customerId));

        HttpResponseMessage clearAgain = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "3",
            changes = new[] { new { category_id = groceries, planned_amount = (string?)null } },
        }));
        Assert.Equal(HttpStatusCode.OK, clearAgain.StatusCode);
        Assert.Equal("3", (await BodyAsync(clearAgain)).GetProperty("revision").GetString());

        HttpResponseMessage stale = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "1000.00" } },
        }));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("budget_version_conflict", await ErrorKindAsync(stale));
        Assert.Equal(3L, await StateRevisionAsync(customerId));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
    }

    [Fact]
    public async Task SaveRejectsInvalidInputWithoutWriting()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        HttpResponseMessage zero = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "0.00" } },
        }));
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);

        HttpResponseMessage duplicate = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[]
            {
                new { category_id = groceries, planned_amount = "1.00" },
                new { category_id = groceries, planned_amount = "2.00" },
            },
        }));
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        string oneHundredAndOne = string.Join(',', Enumerable.Range(0, 101).Select(_ =>
            $$"""{"category_id":"{{Guid.NewGuid():D}}","planned_amount":"1.00"}"""));
        HttpResponseMessage tooMany = await PatchBudgetAsync(session,
            $$"""{"expected_revision":"0","changes":[{{oneHundredAndOne}}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);

        HttpResponseMessage unknown = await PatchBudgetAsync(session,
            $$"""{"expected_revision":"0","changes":[{"category_id":"{{groceries:D}}","planned_amount":"1.00","extra":1}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        HttpResponseMessage numeric = await PatchBudgetAsync(session,
            $$"""{"expected_revision":"0","changes":[{"category_id":"{{groceries:D}}","planned_amount":1000}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, numeric.StatusCode);

        HttpResponseMessage badRevision = await PatchBudgetAsync(session,
            $$"""{"expected_revision":"01","changes":[{"category_id":"{{groceries:D}}","planned_amount":"1.00"}]}""");
        Assert.Equal(HttpStatusCode.BadRequest, badRevision.StatusCode);

        HttpResponseMessage empty = await PatchBudgetAsync(session, string.Empty);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        HttpResponseMessage oversized = await PatchBudgetAsync(session,
            Json(new { expected_revision = "0", padding = new string('x', 17 * 1024) }));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

        HttpResponseMessage withQuery = await SendAsync(Patch($"{BudgetsPath}?extra=1",
            Json(new { expected_revision = "0", changes = new[] { new { category_id = groceries, planned_amount = "1.00" } } }),
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, withQuery.StatusCode);

        Assert.Equal(0L, await StateRevisionAsync(customerId));
        Assert.Equal(0L, await PlanRowCountAsync(customerId));
    }

    [Fact]
    public async Task SaveAndRosterAreCustomerIsolated()
    {
        var (ownerSession, ownerCustomer) = await NewCustomerAsync();
        Guid ownerGroceries = await CategoryIdAsync(ownerSession, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(ownerSession, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = ownerGroceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string ownerImpact = await ImpactConfirmationAsync(ownerSession, ownerGroceries);

        var (otherSession, otherCustomer) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(otherSession);

        HttpResponseMessage otherBudgets = await GetBudgetsAsync(otherSession);
        Assert.Equal(HttpStatusCode.OK, otherBudgets.StatusCode);
        string raw = await otherBudgets.Content.ReadAsStringAsync();
        Assert.DoesNotContain("5000.00", raw, StringComparison.Ordinal);
        Assert.Equal("0", (await BodyAsync(otherBudgets)).GetProperty("revision").GetString());

        HttpResponseMessage foreignPlan = await PatchBudgetAsync(otherSession, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = ownerGroceries, planned_amount = "100.00" } },
        }));
        Assert.Equal(HttpStatusCode.NotFound, foreignPlan.StatusCode);
        Assert.Equal("not_found", await ErrorKindAsync(foreignPlan));

        HttpResponseMessage foreignImpact = await ImpactAsync(otherSession, ownerGroceries);
        Assert.Equal(HttpStatusCode.NotFound, foreignImpact.StatusCode);

        HttpResponseMessage foreignKind = await PatchCategoryAsync(otherSession, ownerGroceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, ownerImpact);
        Assert.Equal(HttpStatusCode.NotFound, foreignKind.StatusCode);

        HttpResponseMessage foreignDelete = await DeleteCategoryAsync(otherSession, ownerGroceries, ownerImpact);
        Assert.Equal(HttpStatusCode.NotFound, foreignDelete.StatusCode);

        Assert.Equal("5000.00", await PlanAmountAsync(ownerCustomer, ownerGroceries));
        Assert.Equal(1L, await StateRevisionAsync(ownerCustomer));
        Assert.Equal(0L, await StateRevisionAsync(otherCustomer));
    }

    [Fact]
    public async Task SnapshotSuggestsTheTwelveMonthCoveredAverageOfConfirmedRecordedSpending()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid travel = await CategoryIdAsync(session, "Travel");
        Guid account = await CreateAccountAsync(session, "Everyday");
        DateOnly today = ReportingClock.Today(TimeProvider.System);
        DateOnly currentMonthStart = new(today.Year, today.Month, 1);
        (DateOnly windowStart, DateOnly windowEnd) = BudgetSuggestions.Window(today);
        DateOnly firstMonth = windowStart;
        DateOnly secondMonth = windowStart.AddMonths(1);
        DateOnly thirdMonth = windowStart.AddMonths(2);
        await InsertCoverageStatementAsync(customerId, account, windowStart, windowEnd);

        _ = await InsertTransactionAsync(customerId, account, groceries, -1000.00m, date: firstMonth);
        _ = await InsertTransactionAsync(customerId, account, groceries, 200.00m, date: firstMonth);
        _ = await InsertTransactionAsync(customerId, account, groceries, -500.00m, hidden: true, date: secondMonth);
        _ = await InsertTransactionAsync(customerId, account, groceries, -900.00m, confirmed: false, date: secondMonth);
        _ = await InsertTransactionAsync(customerId, account, groceries, -700.00m, date: thirdMonth);
        _ = await InsertTransactionAsync(customerId, account, groceries, -300.00m, date: currentMonthStart);
        _ = await InsertTransactionAsync(customerId, account, travel, 150.00m, date: firstMonth);

        HttpResponseMessage response = await GetBudgetsAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);

        // Only confirmed, visible rows inside the 12 complete covered months count:
        // 1700.00 out minus 200.00 in leaves 1500.00, divided by twelve covered months.
        Assert.Equal("12", body.GetProperty("suggestion_covered_months").GetString());
        Assert.Equal("125.00", Row(body, groceries).GetProperty("suggested_amount").GetString());
        Assert.Equal(JsonValueKind.Null, Row(body, travel).GetProperty("suggested_amount").ValueKind);
        Assert.Equal(JsonValueKind.Null, Row(body, groceries).GetProperty("planned_amount").ValueKind);
    }

    [Fact]
    public async Task SnapshotSuggestsOnlyFullyCoveredMonthsAndExcludesUncoveredMonthsFromBothSides()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Everyday");
        DateOnly today = ReportingClock.Today(TimeProvider.System);
        (DateOnly windowStart, _) = BudgetSuggestions.Window(today);
        DateOnly monthOne = windowStart.AddMonths(1);
        DateOnly monthTwo = windowStart.AddMonths(2);
        DateOnly monthThree = windowStart.AddMonths(3);
        DateOnly partialMonth = windowStart.AddMonths(4);
        DateOnly hiddenMonth = windowStart.AddMonths(5);
        DateOnly monthOneEnd = monthOne.AddMonths(1).AddDays(-1);
        DateOnly monthTwoEnd = monthTwo.AddMonths(1).AddDays(-1);
        DateOnly monthThreeEnd = monthThree.AddMonths(1).AddDays(-1);
        DateOnly partialEnd = partialMonth.AddMonths(1).AddDays(-1);

        _ = await InsertTransactionAsync(customerId, account, groceries, -600.00m, date: monthOne,
            statementStart: monthOne, statementEnd: monthOneEnd);
        _ = await InsertTransactionAsync(customerId, account, groceries, -300.00m, date: monthTwo,
            statementStart: monthTwo, statementEnd: monthTwoEnd);
        _ = await InsertTransactionAsync(customerId, account, groceries, 100.00m, date: monthTwo,
            statementStart: monthTwo, statementEnd: monthTwoEnd);
        _ = await InsertTransactionAsync(customerId, account, groceries, -500.00m, date: monthThree,
            statementStart: monthThree, statementEnd: monthThreeEnd);
        _ = await InsertTransactionAsync(customerId, account, groceries, -9999.00m, date: partialMonth.AddDays(10),
            statementStart: partialMonth.AddDays(5), statementEnd: partialEnd);
        await InsertCoverageStatementAsync(customerId, account, hiddenMonth, hiddenMonth.AddMonths(1).AddDays(-1), isHidden: true);

        HttpResponseMessage response = await GetBudgetsAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);

        // The partial and hidden-covered months count on neither side: 1400.00 out
        // minus 100.00 in leaves 1300.00, divided by the three fully covered months.
        Assert.Equal("3", body.GetProperty("suggestion_covered_months").GetString());
        Assert.Equal("433.33", Row(body, groceries).GetProperty("suggested_amount").GetString());
    }

    [Fact]
    public async Task SnapshotRequiresAtLeastThreeCoveredMonthsForASuggestion()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Everyday");
        DateOnly today = ReportingClock.Today(TimeProvider.System);
        (DateOnly windowStart, _) = BudgetSuggestions.Window(today);
        DateOnly firstMonth = windowStart;
        DateOnly secondMonth = windowStart.AddMonths(1);

        _ = await InsertTransactionAsync(customerId, account, groceries, -1000.00m, date: firstMonth,
            statementStart: firstMonth, statementEnd: firstMonth.AddMonths(1).AddDays(-1));
        _ = await InsertTransactionAsync(customerId, account, groceries, -2000.00m, date: secondMonth,
            statementStart: secondMonth, statementEnd: secondMonth.AddMonths(1).AddDays(-1));

        HttpResponseMessage response = await GetBudgetsAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);

        Assert.Equal("2", body.GetProperty("suggestion_covered_months").GetString());
        Assert.Equal(JsonValueKind.Null, Row(body, groceries).GetProperty("suggested_amount").ValueKind);
    }

    [Fact]
    public async Task BodylessRoutesRejectForbiddenQueryAndBodyInput()
    {
        var (session, _) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        HttpRequestMessage getWithBody = Get(BudgetsPath, session: session);
        getWithBody.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage getBody = await SendAsync(getWithBody);
        Assert.Equal(HttpStatusCode.BadRequest, getBody.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(getBody));

        HttpResponseMessage getQuery = await SendAsync(Get($"{BudgetsPath}?page=1", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, getQuery.StatusCode);

        HttpRequestMessage impactWithBody = Get($"{CategoriesPath}/{groceries}/budget-impact", session: session);
        impactWithBody.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage impactBody = await SendAsync(impactWithBody);
        Assert.Equal(HttpStatusCode.BadRequest, impactBody.StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post($"{BudgetsPath}/query?page=1", "{}", session: session))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Post($"{BudgetsPath}/query", "", session: session))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(Patch(
            $"{CategoriesPath}/{groceries}?unexpected=1",
            Json(new { display_name = "Groceries", kind = "Expense" }),
            session: session))).StatusCode);

        HttpResponseMessage deleteWithBody = await SendAsync(DeleteJson(
            $"{CategoriesPath}/{groceries}",
            "{}",
            session: session));
        Assert.Equal(HttpStatusCode.BadRequest, deleteWithBody.StatusCode);
        Assert.Equal("Expense", await StringScalarAsync($"SELECT kind FROM categories WHERE id = '{groceries}'"));
    }

    private static JsonElement Row(JsonElement body, Guid categoryId)
    {
        foreach (JsonElement row in body.GetProperty("categories").EnumerateArray())
        {
            if (row.GetProperty("category_id").GetGuid() == categoryId)
            {
                return row;
            }
        }

        throw new InvalidOperationException("category missing from budget response");
    }
}
