using System.Globalization;
using System.Net;
using System.Text.Json;

namespace argus.Server.Tests;

public sealed class BudgetReconciliationTests(KitFactory factory) : BudgetTestBase(factory)
{
    [Fact]
    public async Task RequirementExamplesReconcileWithExactDescriptors()
    {
        var (session, customerId) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid travel = await CategoryIdAsync(session, "Travel");
        Guid health = await CategoryIdAsync(session, "Health");
        Guid dining = await CategoryIdAsync(session, "Dining and takeaways");
        Guid transfers = await CategoryIdAsync(session, "Transfers");
        Guid excluded = await CategoryIdAsync(session, "Excluded");
        Guid system = await SystemCategoryIdAsync(session);
        Guid account = await CreateAccountAsync(session, "Budget account");

        HttpResponseMessage first = await QueryBudgetAsync(session);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        DateOnly today = DateOnly.ParseExact(
            (await BodyAsync(first)).GetProperty("today").GetString()!,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture);

        Guid suggestion = await InsertTransactionAsync(customerId, account, groceries, -300.00m, confirmed: false, date: today);
        await InsertTransactionAsync(customerId, account, groceries, -3600.00m, date: today);
        await InsertTransactionAsync(customerId, account, groceries, 400.00m, date: today);
        await InsertTransactionAsync(customerId, account, travel, -2500.00m, date: today);
        await InsertTransactionAsync(customerId, account, health, -200.00m, date: today);
        await InsertTransactionAsync(customerId, account, health, 500.00m, date: today);
        await InsertTransactionAsync(customerId, account, dining, -100.00m, date: today);
        await InsertTransactionAsync(customerId, account, system, -50.00m, date: today);
        await InsertTransactionAsync(customerId, account, system, 20.00m, confirmed: false, date: today);
        await InsertTransactionAsync(customerId, account, groceries, -700.00m, hidden: true, date: today);
        await InsertTransactionAsync(customerId, account, transfers, -100.00m, date: today);
        await InsertTransactionAsync(customerId, account, excluded, -200.00m, date: today);

        HttpResponseMessage plan = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[]
            {
                new { category_id = groceries, planned_amount = "5000.00" },
                new { category_id = travel, planned_amount = "2000.00" },
                new { category_id = health, planned_amount = "5000.00" },
            },
        }));
        Assert.Equal(HttpStatusCode.OK, plan.StatusCode);

        HttpResponseMessage response = await QueryBudgetAsync(session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement body = await BodyAsync(response);
        Assert.Equal("ready", body.GetProperty("status").GetString());
        JsonElement comparison = body.GetProperty("comparison");
        Assert.Equal("all_accounts", comparison.GetProperty("scope").GetString());
        Assert.Equal("12", comparison.GetProperty("imported_row_count").GetString());
        Assert.Equal("11", comparison.GetProperty("visible_row_count").GetString());
        Assert.Equal("9", comparison.GetProperty("included_row_count").GetString());

        JsonElement groceriesRow = FindRow(comparison.GetProperty("planned_rows"), groceries);
        Assert.Equal("5000.00", groceriesRow.GetProperty("planned_amount").GetString());
        AssertFlow(groceriesRow.GetProperty("actual"), 2, "3600.00", "400.00", "3200.00");
        AssertFlow(groceriesRow.GetProperty("suggestions"), 1, "300.00", "0.00", "300.00");
        Assert.Equal("1800.00", groceriesRow.GetProperty("difference").GetString());
        JsonElement actualFilter = groceriesRow.GetProperty("actual_filter");
        Assert.Equal(groceries, actualFilter.GetProperty("category_id").GetGuid());
        Assert.Equal("Expense", actualFilter.GetProperty("category_kind").GetString());
        Assert.True(actualFilter.GetProperty("category_confirmed").GetBoolean());
        Assert.Equal("visible", actualFilter.GetProperty("visibility").GetString());
        Assert.Equal("included", actualFilter.GetProperty("calculation_scope").GetString());
        Assert.Equal(JsonValueKind.Null, actualFilter.GetProperty("financial_account_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, actualFilter.GetProperty("direction").ValueKind);
        Assert.False(groceriesRow.GetProperty("suggestion_filter").GetProperty("category_confirmed").GetBoolean());

        JsonElement travelRow = FindRow(comparison.GetProperty("planned_rows"), travel);
        AssertFlow(travelRow.GetProperty("actual"), 1, "2500.00", "0.00", "2500.00");
        Assert.Equal("-500.00", travelRow.GetProperty("difference").GetString());

        JsonElement healthRow = FindRow(comparison.GetProperty("planned_rows"), health);
        AssertFlow(healthRow.GetProperty("actual"), 2, "200.00", "500.00", "-300.00");
        Assert.Equal("5300.00", healthRow.GetProperty("difference").GetString());

        JsonElement total = comparison.GetProperty("planned_total");
        Assert.Equal("12000.00", total.GetProperty("planned_amount").GetString());
        AssertFlow(total.GetProperty("actual"), 5, "6300.00", "900.00", "5400.00");
        Assert.Equal("6600.00", total.GetProperty("difference").GetString());

        JsonElement unplanned = FindRow(comparison.GetProperty("unplanned_expense_rows"), dining);
        AssertFlow(unplanned.GetProperty("actual"), 1, "100.00", "0.00", "100.00");
        Assert.Equal("0", unplanned.GetProperty("suggestions").GetProperty("count").GetString());

        JsonElement uncategorised = comparison.GetProperty("uncategorised");
        AssertFlow(uncategorised.GetProperty("recorded"), 2, "50.00", "20.00", "30.00");
        Assert.NotEqual(JsonValueKind.Null, uncategorised.GetProperty("filter").ValueKind);

        await ExecuteSqlAsync($"UPDATE transactions SET category_confirmed = TRUE WHERE id = '{suggestion}'");
        HttpResponseMessage confirmed = await QueryBudgetAsync(session);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        JsonElement confirmedComparison = (await BodyAsync(confirmed)).GetProperty("comparison");
        JsonElement confirmedGroceries = FindRow(confirmedComparison.GetProperty("planned_rows"), groceries);
        AssertFlow(confirmedGroceries.GetProperty("actual"), 3, "3900.00", "400.00", "3500.00");
        Assert.Equal("0", confirmedGroceries.GetProperty("suggestions").GetProperty("count").GetString());
        Assert.Equal("1500.00", confirmedGroceries.GetProperty("difference").GetString());
    }

    [Fact]
    public async Task TwoAccountDrillDownDescriptorsReconcileCompletePagedIdSetsAndSignedTotals()
    {
        var (session, customerId) = await NewCustomerAsync();
        _ = await ListCategoriesAsync(session);
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid system = await SystemCategoryIdAsync(session);
        Guid accountA = await CreateAccountAsync(session, "Overlap account A");
        Guid accountB = await CreateAccountAsync(session, "Overlap account B");

        HttpResponseMessage first = await QueryBudgetAsync(session);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        DateOnly today = DateOnly.ParseExact(
            (await BodyAsync(first)).GetProperty("today").GetString()!,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture);
        DateOnly firstOfMonth = new(today.Year, today.Month, 1);

        // Both accounts, both directions, both confirmation states, one hidden
        // and one outside the comparison, so the descriptor must select the
        // same IDs the comparison aggregated.
        Guid confirmedOutA = await InsertTransactionAsync(customerId, accountA, groceries, -1000.00m, date: firstOfMonth);
        Guid confirmedRefundA = await InsertTransactionAsync(customerId, accountA, groceries, 200.00m, date: today);
        Guid confirmedOutB = await InsertTransactionAsync(customerId, accountB, groceries, -600.00m, date: today);
        Guid suggestionB = await InsertTransactionAsync(customerId, accountB, groceries, -300.00m, confirmed: false, date: today);
        Guid hiddenB = await InsertTransactionAsync(customerId, accountB, groceries, -500.00m, hidden: true, date: firstOfMonth);
        Guid systemOutA = await InsertTransactionAsync(customerId, accountA, system, -80.00m, date: today);
        Guid systemRefundB = await InsertTransactionAsync(customerId, accountB, system, 20.00m, confirmed: false, date: today);
        var pagingRows = new List<Guid>();
        for (int index = 0; index < 26; index++)
        {
            pagingRows.Add(await InsertTransactionAsync(customerId, accountA, groceries, -1.00m, date: today));
        }
        // Outside the selected month-to-date window: never admitted or counted.
        Guid outOfWindow = await InsertTransactionAsync(
            customerId,
            accountA,
            groceries,
            -900.00m,
            date: today.AddDays(-40));

        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);

        JsonElement comparison = (await BodyAsync(await QueryBudgetAsync(session))).GetProperty("comparison");
        JsonElement groceriesRow = FindRow(comparison.GetProperty("planned_rows"), groceries);

        DescriptorRows actual = await QueryDescriptorAsync(session, groceriesRow.GetProperty("actual_filter"));
        Guid[] expectedActual = new[] { confirmedOutA, confirmedRefundA, confirmedOutB }
            .Concat(pagingRows)
            .OrderBy(id => id)
            .ToArray();
        Assert.Equal(expectedActual, actual.Ids.OrderBy(id => id));
        Assert.Equal(29, actual.Ids.Length);
        Assert.Equal("1626.00", actual.MoneyOut);
        Assert.Equal("200.00", actual.MoneyIn);
        Assert.Equal("-1426.00", actual.Net);
        Assert.DoesNotContain(hiddenB, actual.Ids);
        Assert.DoesNotContain(suggestionB, actual.Ids);
        Assert.DoesNotContain(systemOutA, actual.Ids);
        Assert.DoesNotContain(outOfWindow, actual.Ids);
        Assert.Equal("33", comparison.GetProperty("imported_row_count").GetString());
        Assert.Equal("32", comparison.GetProperty("visible_row_count").GetString());
        Assert.Equal("32", comparison.GetProperty("included_row_count").GetString());

        DescriptorRows suggestions = await QueryDescriptorAsync(session, groceriesRow.GetProperty("suggestion_filter"));
        Assert.Equal(new[] { suggestionB }, suggestions.Ids);
        Assert.Equal("300.00", suggestions.MoneyOut);
        Assert.DoesNotContain(hiddenB, suggestions.Ids);

        JsonElement uncategorised = comparison.GetProperty("uncategorised");
        Assert.NotEqual(JsonValueKind.Null, uncategorised.GetProperty("filter").ValueKind);
        DescriptorRows uncategorisedRows = await QueryDescriptorAsync(session, uncategorised.GetProperty("filter"));
        Assert.Equal(
            new[] { systemOutA, systemRefundB }.OrderBy(id => id),
            uncategorisedRows.Ids.OrderBy(id => id));
        Assert.Equal("80.00", uncategorisedRows.MoneyOut);
        Assert.Equal("20.00", uncategorisedRows.MoneyIn);
        Assert.Equal("-60.00", uncategorisedRows.Net);

        // The same descriptor must reconcile while an unrelated Overview focus
        // (account, direction, category) narrows the ordinary list.
        DescriptorRows narrowed = await QueryDescriptorAsync(session, groceriesRow.GetProperty("actual_filter"), new
        {
            financial_account_id = accountA,
            direction = "out",
        });
        Assert.Equal(
            new[] { confirmedOutA }.Concat(pagingRows).OrderBy(id => id),
            narrowed.Ids.OrderBy(id => id));
        Assert.Equal(27, narrowed.Ids.Length);

        Assert.Equal("3574.00", groceriesRow.GetProperty("difference").GetString());
        AssertFlow(groceriesRow.GetProperty("actual"), 29, "1626.00", "200.00", "1426.00");
    }

    private sealed record DescriptorRows(Guid[] Ids, string MoneyOut, string MoneyIn, string Net);

    private async Task<DescriptorRows> QueryDescriptorAsync(string session, JsonElement descriptor, object? additional = null)
    {
        var filters = new Dictionary<string, object?>();
        foreach (JsonProperty property in descriptor.EnumerateObject())
        {
            filters[property.Name] = FilterValue(property.Value);
        }

        // A deliberate Overview focus is applied after the descriptor so the
        // focused list can only narrow the exact comparison evidence.
        if (additional is not null)
        {
            foreach (JsonProperty property in JsonSerializer.SerializeToElement(additional).EnumerateObject())
            {
                filters[property.Name] = FilterValue(property.Value);
            }
        }

        var ids = new List<Guid>();
        long filteredTotal = -1;
        string moneyOut = string.Empty;
        string moneyIn = string.Empty;
        string net = string.Empty;
        int page = 1;
        while (true)
        {
            HttpResponseMessage response = await SendAsync(Post("/v1/finance/transactions/query", Json(new
            {
                filters,
                page,
                page_size = 25,
            }), session: session));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            JsonElement body = await BodyAsync(response);
            filteredTotal = body.GetProperty("filtered_total").GetInt64();
            JsonElement money = body.GetProperty("money_totals");
            moneyOut = money.GetProperty("money_out").GetString()!;
            moneyIn = money.GetProperty("money_in").GetString()!;
            net = money.GetProperty("net").GetString()!;
            Guid[] pageIds = Ids(body);
            ids.AddRange(pageIds);
            if (pageIds.Length == 0 || ids.Count >= filteredTotal)
            {
                break;
            }
            page++;
        }

        Assert.Equal(filteredTotal, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());

        return new DescriptorRows(ids.ToArray(), moneyOut, moneyIn, net);
    }

    private static object? FilterValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => value.EnumerateArray().Select(item => item.GetGuid()).ToArray(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => value.GetInt64(),
        _ => null,
    };

    private static Guid[] Ids(JsonElement page) =>
        page.GetProperty("transactions").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();

    private static JsonElement FindRow(JsonElement rows, Guid categoryId)
    {
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (row.GetProperty("category_id").GetGuid() == categoryId)
            {
                return row;
            }
        }

        throw new InvalidOperationException("category row missing");
    }

    private static void AssertFlow(JsonElement flow, long count, string moneyOut, string moneyIn, string net)
    {
        Assert.Equal(count.ToString(CultureInfo.InvariantCulture), flow.GetProperty("count").GetString());
        Assert.Equal(moneyOut, flow.GetProperty("money_out").GetString());
        Assert.Equal(moneyIn, flow.GetProperty("money_in").GetString());
        Assert.Equal(net, flow.GetProperty("net_spending").GetString());
    }
}
