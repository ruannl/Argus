using System.Globalization;
using System.Net;
using System.Text.Json;
using argus.Server.Security;
using Microsoft.Extensions.DependencyInjection;

namespace argus.Server.Tests;

public sealed class BudgetReportContractTests(KitFactory factory) : BudgetTestBase(factory)
{
    [Fact]
    public async Task DefaultQueryFallsBackToMonthToDateWithoutSalaryBoundaries()
    {
        var (session, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);

        HttpResponseMessage response = await QueryBudgetAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);
        Assert.Equal("ready", body.GetProperty("status").GetString());
        Assert.Equal("ZAR", body.GetProperty("plan").GetProperty("currency").GetString());
        Assert.Equal("0", body.GetProperty("plan").GetProperty("revision").GetString());
        Assert.Equal("Africa/Johannesburg", body.GetProperty("time_zone").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("rejection_reason").ValueKind);

        JsonElement comparison = body.GetProperty("comparison");
        Assert.Equal("all_accounts", comparison.GetProperty("scope").GetString());
        Assert.Equal("0", comparison.GetProperty("imported_row_count").GetString());
        Assert.Empty(comparison.GetProperty("planned_rows").EnumerateArray());
        Assert.Empty(comparison.GetProperty("unplanned_expense_rows").EnumerateArray());

        JsonElement period = comparison.GetProperty("period");
        Assert.Equal("calendar", period.GetProperty("mode").GetString());
        Assert.Equal("month_to_date", period.GetProperty("preset").GetString());
        Assert.Equal("Month to date", period.GetProperty("matched_period_label").GetString());

        DateOnly today = DateOnly.ParseExact(body.GetProperty("today").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        Assert.Equal(today, DateOnly.ParseExact(period.GetProperty("end_date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.Equal(
            new DateOnly(today.Year, today.Month, 1),
            DateOnly.ParseExact(period.GetProperty("start_date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        Assert.True(period.GetProperty("is_partial").GetBoolean());
        Assert.False(period.GetProperty("is_future").GetBoolean());
        Assert.False(period.GetProperty("extends_beyond_today").GetBoolean());

        JsonElement uncategorised = comparison.GetProperty("uncategorised");
        Assert.Equal("0", uncategorised.GetProperty("recorded").GetProperty("count").GetString());
        Assert.NotEqual(JsonValueKind.Null, uncategorised.GetProperty("filter").ValueKind);
    }

    [Fact]
    public async Task CustomAndUnsupportedPeriodsAreExplicit()
    {
        var (session, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);

        JsonElement first = await BodyAsync(await QueryBudgetAsync(session));
        DateOnly today = DateOnly.ParseExact(first.GetProperty("today").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly monthStart = new(today.Year, today.Month, 1);

        JsonElement matched = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new
            {
                mode = "custom",
                start_date = monthStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                end_date = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
        }));
        Assert.Equal("ready", matched.GetProperty("status").GetString());
        Assert.Equal("custom", matched.GetProperty("comparison").GetProperty("period").GetProperty("mode").GetString());
        Assert.Equal("Month to date", matched.GetProperty("comparison").GetProperty("period").GetProperty("matched_period_label").GetString());
        Assert.True(matched.GetProperty("comparison").GetProperty("period").GetProperty("is_partial").GetBoolean());

        DateOnly previousStart = monthStart.AddMonths(-1);
        DateOnly previousEnd = monthStart.AddDays(-1);
        JsonElement previous = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new
            {
                mode = "custom",
                start_date = previousStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                end_date = previousEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
        }));
        Assert.Equal("ready", previous.GetProperty("status").GetString());
        Assert.Equal(
            previousStart.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            previous.GetProperty("comparison").GetProperty("period").GetProperty("matched_period_label").GetString());

        DateOnly nonMatch = monthStart.AddMonths(2).AddDays(1);
        JsonElement unsupportedCustom = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new
            {
                mode = "custom",
                start_date = nonMatch.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                end_date = nonMatch.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
        }));
        Assert.Equal("unsupported_period", unsupportedCustom.GetProperty("status").GetString());
        Assert.Equal("custom_not_single_period", unsupportedCustom.GetProperty("rejection_reason").GetString());
        Assert.Equal(JsonValueKind.Null, unsupportedCustom.GetProperty("comparison").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, unsupportedCustom.GetProperty("plan").ValueKind);

        JsonElement multi = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new { mode = "calendar", preset = "last_three_months" },
        }));
        Assert.Equal("unsupported_period", multi.GetProperty("status").GetString());
        Assert.Equal("multi_month", multi.GetProperty("rejection_reason").GetString());
        Assert.Equal(JsonValueKind.Null, multi.GetProperty("comparison").ValueKind);

        JsonElement multiTwelve = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new { mode = "calendar", preset = "last_twelve_months" },
        }));
        Assert.Equal("unsupported_period", multiTwelve.GetProperty("status").GetString());
        Assert.Equal("multi_month", multiTwelve.GetProperty("rejection_reason").GetString());
        Assert.Equal(JsonValueKind.Null, multiTwelve.GetProperty("comparison").ValueKind);

        DateOnly futureStart = monthStart.AddMonths(1);
        JsonElement future = await BodyAsync(await QueryBudgetAsync(session, new
        {
            period = new
            {
                mode = "calendar",
                preset = "month",
                month = futureStart.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            },
        }));
        Assert.Equal("ready", future.GetProperty("status").GetString());
        Assert.True(future.GetProperty("comparison").GetProperty("period").GetProperty("is_future").GetBoolean());
        Assert.True(future.GetProperty("comparison").GetProperty("period").GetProperty("extends_beyond_today").GetBoolean());
    }

    [Fact]
    public async Task QueryRejectsInvalidBodiesQueriesAndSizes()
    {
        var (session, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);

        HttpResponseMessage unknown = await QueryBudgetAsync(session, new { filters = new { } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        HttpResponseMessage pageZero = await QueryBudgetAsync(session, new { coverage_page = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, pageZero.StatusCode);

        HttpResponseMessage queryString = await SendAsync(Post($"{BudgetsPath}/query?extra=1", "{}", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, queryString.StatusCode);

        HttpResponseMessage malformed = await SendAsync(Post($"{BudgetsPath}/query", "{", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        HttpResponseMessage oversized = await QueryBudgetAsync(session, new { padding = new string('x', 17 * 1024) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
    }

    [Fact]
    public async Task QueryRequiresTrustedCallerAndSession()
    {
        var (session, _) = await NewCustomerAsync();

        HttpResponseMessage badOrigin = await SendAsync(Post($"{BudgetsPath}/query", "{}", session: session, origin: "https://evil.test"));
        Assert.Equal(HttpStatusCode.Forbidden, badOrigin.StatusCode);
        Assert.Equal(string.Empty, await badOrigin.Content.ReadAsStringAsync());

        HttpResponseMessage badSecret = await SendAsync(Post($"{BudgetsPath}/query", "{}", secret: "wrong", session: session));
        Assert.Equal(HttpStatusCode.Unauthorized, badSecret.StatusCode);

        HttpResponseMessage noSession = await SendAsync(Post($"{BudgetsPath}/query", "{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
    }

    [Fact]
    public async Task UnplannedExpenseRowsAreSortedByRecordedNetSpendingDescending()
    {
        var (session, customerId) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid dining = await CategoryIdAsync(session, "Dining out");
        Guid travel = await CategoryIdAsync(session, "Travel");
        Guid medical = await CategoryIdAsync(session, "Medical expenses");
        Guid account = await CreateAccountAsync(session, "Budget account");
        JsonElement first = await BodyAsync(await QueryBudgetAsync(session));
        DateOnly today = DateOnly.ParseExact(
            first.GetProperty("today").GetString()!,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture);

        _ = await InsertTransactionAsync(customerId, account, travel, -300.00m, date: today);
        _ = await InsertTransactionAsync(customerId, account, dining, -1200.00m, date: today);
        _ = await InsertTransactionAsync(customerId, account, groceries, -800.00m, date: today);
        _ = await InsertTransactionAsync(customerId, account, groceries, 100.00m, date: today);
        _ = await InsertTransactionAsync(customerId, account, medical, 50.00m, date: today);

        JsonElement comparison = (await BodyAsync(await QueryBudgetAsync(session))).GetProperty("comparison");
        Guid[] order = comparison.GetProperty("unplanned_expense_rows")
            .EnumerateArray()
            .Select(row => row.GetProperty("category_id").GetGuid())
            .ToArray();
        Assert.Equal(new[] { dining, groceries, travel, medical }, order);
    }

    [Fact]
    public async Task QueryIsCustomerScopedAndUsesTheBudgetRateBucket()
    {
        var (ownerSession, _) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(ownerSession, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(ownerSession, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);

        var (otherSession, _) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(otherSession);
        HttpResponseMessage other = await QueryBudgetAsync(otherSession);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        string raw = await other.Content.ReadAsStringAsync();
        Assert.DoesNotContain("5000.00", raw, StringComparison.Ordinal);
        Assert.Equal("0", (await BodyAsync(other)).GetProperty("plan").GetProperty("revision").GetString());

        var (rateSession, rateCustomer) = await NewCustomerAsync();
        RateLimiter limiter = Factory.Services.GetRequiredService<RateLimiter>();
        for (int index = 0; index < 120; index++)
        {
            Assert.True(limiter.CheckBudgetRead(rateCustomer));
        }

        HttpResponseMessage limited = await QueryBudgetAsync(rateSession);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limited", await ErrorKindAsync(limited));
    }
}
