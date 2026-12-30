using System.Diagnostics;
using System.Net;
using System.Text.Json;
using argus.Server.Finance;
using argus.Server.Transactions;
using Xunit.Abstractions;

namespace argus.Server.Tests;

public sealed class TransactionQueryTests(KitFactory factory, ITestOutputHelper output)
    : TransactionTestBase(factory)
{
    private const string QueryPath = "/v1/finance/transactions/query";

    private async Task<HttpResponseMessage> QueryResponseAsync(string session, object body) =>
        await SendAsync(Post(QueryPath, Json(body), session: session));

    private async Task<JsonElement> QueryAsync(string session, object? body = null)
    {
        var response = await QueryResponseAsync(session, body ?? new { });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    private static JsonElement[] Rows(JsonElement page) =>
        page.GetProperty("transactions").EnumerateArray().ToArray();

    private static long Count(JsonElement page, string name) =>
        page.GetProperty(name).GetInt64();

    [Fact]
    public async Task CountsSeparateInventoryVisibleAndHiddenMatches()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var hiddenStatementId = await SeedStatementAsync(customerId, accountId, hidden: true);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 2, 1), "Visible one", -10.00m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 2, 2), "Visible two", 0m, 2);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 2, 3), "Visible three", 9999999999999999.99m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 2, 4), "Individual hidden", -1.00m, 4, hidden: true);
        await SeedTransactionAsync(customerId, accountId, hiddenStatementId, expenseId, new DateOnly(2024, 2, 5), "Parent hidden", -2.00m, 1);

        var visible = await QueryAsync(session);
        Assert.Equal(5, Count(visible, "inventory_count"));
        Assert.Equal(3, Count(visible, "matching_visible_count"));
        Assert.Equal(2, Count(visible, "matching_hidden_count"));
        Assert.Equal(5, Count(visible, "matching_total"));
        Assert.Equal(3, Count(visible, "filtered_total"));
        Assert.Equal(3, Rows(visible).Length);
        Assert.All(Rows(visible), row => Assert.False(row.GetProperty("effective_hidden").GetBoolean()));

        var hidden = await QueryAsync(session, new { filters = new { visibility = "hidden" }, });
        Assert.Equal(2, Rows(hidden).Length);
        Assert.Equal(2, Count(hidden, "filtered_total"));
        var reasons = Rows(hidden).Select(row => row.GetProperty("hidden_reason").GetString()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "individual", "statement" }, reasons);

        var all = await QueryAsync(session, new { filters = new { visibility = "all" }, });
        Assert.Equal(5, Rows(all).Length);
        Assert.Equal(5, Count(all, "filtered_total"));
        Assert.Equal(5, Count(all, "inventory_count"));
    }

    [Fact]
    public async Task HealthCountsUnconfirmedAndUncategorisedOnceWhileExcludingHiddenRows()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        Guid transferId = (await BodyAsync(await SendAsync(Post(
            "/v1/finance/categories",
            Json(new { display_name = "Own transfers", kind = "Transfer" }),
            session: session)))).GetProperty("id").GetGuid();
        Guid excludedId = (await BodyAsync(await SendAsync(Post(
            "/v1/finance/categories",
            Json(new { display_name = "Excluded movements", kind = "Excluded" }),
            session: session)))).GetProperty("id").GetGuid();
        Guid statementId = await SeedStatementAsync(customerId, accountId);
        Guid hiddenStatementId = await SeedStatementAsync(customerId, accountId, hidden: true);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 1, 1), "Confirmed expense", -10m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 1, 2), "Unconfirmed expense", -11m, 2, categoryConfirmed: false);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 1, 3), "Confirmed uncategorised", -12m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 1, 4), "Unconfirmed uncategorised", -13m, 4, categoryConfirmed: false);
        await SeedTransactionAsync(customerId, accountId, statementId, transferId, new DateOnly(2024, 1, 5), "Confirmed transfer", -14m, 5);
        await SeedTransactionAsync(customerId, accountId, statementId, excludedId, new DateOnly(2024, 1, 6), "Confirmed excluded", -15m, 6);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 1, 7), "Hidden unconfirmed", -16m, 7, hidden: true, categoryConfirmed: false);
        await SeedTransactionAsync(customerId, accountId, hiddenStatementId, systemId, new DateOnly(2024, 1, 8), "Parent-hidden uncategorised", -17m, 1);

        JsonElement page = await QueryAsync(session);
        JsonElement health = page.GetProperty("transaction_health");
        Assert.Equal(6, health.GetProperty("total").GetInt64());
        Assert.Equal(3, health.GetProperty("attention").GetInt64());
        Assert.Equal(2, health.GetProperty("unconfirmed").GetInt64());
        Assert.Equal(2, health.GetProperty("uncategorised").GetInt64());

        JsonElement periodPage = await QueryAsync(session, new
        {
            filters = new { start_date = "2024-01-02", end_date = "2024-01-03" },
        });
        JsonElement periodHealth = periodPage.GetProperty("transaction_health");
        Assert.Equal(2, periodHealth.GetProperty("total").GetInt64());
        Assert.Equal(2, periodHealth.GetProperty("attention").GetInt64());
        Assert.Equal(1, periodHealth.GetProperty("unconfirmed").GetInt64());
        Assert.Equal(1, periodHealth.GetProperty("uncategorised").GetInt64());

        JsonElement hiddenPage = await QueryAsync(session, new { filters = new { visibility = "hidden" } });
        Assert.Equal(2, hiddenPage.GetProperty("filtered_total").GetInt64());
        Assert.Equal(health.GetRawText(), hiddenPage.GetProperty("transaction_health").GetRawText());

        HttpResponseMessage healthResponse = await SendAsync(Get("/v1/finance/transactions/health", session: session));
        Assert.Equal(HttpStatusCode.OK, healthResponse.StatusCode);
        Assert.Equal(health.GetRawText(), (await BodyAsync(healthResponse)).GetRawText());

        HttpResponseMessage unauthorized = await SendAsync(Get("/v1/finance/transactions/health"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var (otherSession, _) = await NewCustomerAsync();
        HttpResponseMessage otherResponse = await SendAsync(Get("/v1/finance/transactions/health", session: otherSession));
        Assert.Equal(HttpStatusCode.OK, otherResponse.StatusCode);
        JsonElement otherHealth = await BodyAsync(otherResponse);
        Assert.Equal(0, otherHealth.GetProperty("total").GetInt64());
        Assert.Equal(0, otherHealth.GetProperty("attention").GetInt64());
    }

    [Fact]
    public async Task LargePageNumbersReturnEmptyPagesWithoutOffsetWrapping()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        for (int index = 1; index <= 8; index++)
        {
            await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, index), $"Paged row {index}", -index, index);
        }

        var first = await QueryAsync(session, new { page = 1, page_size = 100 });
        Assert.Equal(8, Rows(first).Length);

        // Both offsets exceed int.MaxValue; one would wrap to row 5 and one
        // would become negative under a 32-bit narrowing.
        foreach (int page in new[] { 42_949_674, 21_474_838 })
        {
            var far = await QueryAsync(session, new { page, page_size = 100 });
            Assert.Equal(HttpStatusCode.OK, (await QueryResponseAsync(session, new { page, page_size = 100 })).StatusCode);
            Assert.Empty(Rows(far));
            Assert.Equal(8, Count(far, "filtered_total"));
            Assert.Equal(page, far.GetProperty("page").GetInt32());
        }
    }

    [Fact]
    public async Task AmountsAreExactInvariantStringsAndDirectionFollowsSign()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 3, 1), "Negative", -12.30m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 3, 2), "Zero", 0m, 2);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 3, 3), "Extreme", 9999999999999999.99m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 3, 4), "Positive", 7.5m, 4);

        var page = await QueryAsync(session, new { sort_by = "amount", sort_direction = "asc" });
        var rows = Rows(page);
        Assert.Equal(new[] { "out", "zero", "in", "in" }, rows.Select(r => r.GetProperty("direction").GetString()));

        var byDescription = Rows(await QueryAsync(session, new { sort_by = "description", sort_direction = "asc", })).ToDictionary(row => row.GetProperty("description").GetString()!, row => row.GetProperty("amount").GetString());

        Assert.Equal("-12.30", byDescription["Negative"]);
        Assert.Equal("0.00", byDescription["Zero"]);
        Assert.Equal("9999999999999999.99", byDescription["Extreme"]);
        Assert.Equal("7.50", byDescription["Positive"]);
        Assert.All(rows, row => Assert.Equal("ZAR", row.GetProperty("currency").GetString()));
        Assert.Contains(rows, row => row.GetProperty("amount").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task SearchIsOneEscapedLiteralSubstringAcrossDescriptionOrTag()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var cafeTag = await CreateTagAsync(session, "Cafe");
        var discountTag = await CreateTagAsync(session, "Discount");
        var archivedTag = await CreateTagAsync(session, "Old Label");

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 1), "CAFE 100% discount", -10m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 2), "Weekly shop", -20m, 2, tagIds: [cafeTag]);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 3), "literal _ underscore", -30m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 4), "Old label history", -40m, 4, tagIds: [archivedTag]);

        var archive = await SendAsync(Post($"/v1/finance/merchant-tags/{archivedTag}/archive", "{}", session: session));
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);

        var percent = Rows(await QueryAsync(session, new { filters = new { search = "100%" }, }));
        Assert.Single(percent);
        Assert.Equal("CAFE 100% discount", percent[0].GetProperty("description").GetString());

        var underscore = Rows(await QueryAsync(session, new { filters = new { search = "_" }, }));
        Assert.Single(underscore);
        Assert.Equal("literal _ underscore", underscore[0].GetProperty("description").GetString());

        var byTag = Rows(await QueryAsync(session, new { filters = new { search = "cafe" }, }));
        Assert.Equal(2, byTag.Length);
        Assert.Equal(new[] { "CAFE 100% discount", "Weekly shop" }, byTag.Select(row => row.GetProperty("description").GetString()).Order(StringComparer.Ordinal).ToArray());

        var archivedTagSearch = Rows(await QueryAsync(session, new { filters = new { search = "old label" }, }));
        Assert.Single(archivedTagSearch);

        var wholeSubstring = Rows(await QueryAsync(session, new { filters = new { search = "cafe 100" }, }));
        Assert.Single(wholeSubstring);

        var missing = Rows(await QueryAsync(session, new { filters = new { search = "no-such-value" }, }));
        Assert.Empty(missing);
        Assert.Equal(4, Count(await QueryAsync(session), "inventory_count"));
        Assert.All(new[] { discountTag, cafeTag }, id => Assert.NotEqual(Guid.Empty, id));
    }

    [Fact]
    public async Task FiltersCombineAcrossDimensions()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var otherAccountId = await CreateAccountAsync(session, "Savings");
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var tagA = await CreateTagAsync(session, "Tag A");
        var tagB = await CreateTagAsync(session, "Tag B");
        var statementId = await SeedStatementAsync(customerId, accountId);
        var otherStatementId = await SeedStatementAsync(customerId, otherAccountId);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "Jan first", -10m, 1, tagIds: [tagA]);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 2), "Jan second", -20m, 2, tagIds: [tagA, tagB]);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 3), "Untagged income", 30m, 3);
        await SeedTransactionAsync(customerId, otherAccountId, otherStatementId, expenseId, new DateOnly(2024, 6, 1), "Other account", -40m, 1, tagIds: [tagB]);

        async Task<int> CountAsync(object filters) =>
            Rows(await QueryAsync(session, new { filters })).Length;

        Assert.Equal(2, await CountAsync(new { start_date = "2024-05-01", end_date = "2024-05-02", }));
        Assert.Equal(2, await CountAsync(new { financial_account_id = accountId, start_date = "2024-05-02", }));
        Assert.Equal(1, await CountAsync(new { statement_import_id = otherStatementId, }));
        Assert.Equal(1, await CountAsync(new { category_id = systemId }));
        Assert.Equal(2, await CountAsync(new { merchant_tag = tagA }));
        Assert.Equal(1, await CountAsync(new { merchant_tag = "untagged" }));
        Assert.Equal(1, await CountAsync(new { category_kind = "Uncategorised" }));
        Assert.Equal(1, await CountAsync(new { direction = "in" }));
        Assert.Equal(3, await CountAsync(new { direction = "out" }));
        Assert.Equal(0, await CountAsync(new { category_id = systemId, category_kind = "Expense", }));
        Assert.Equal(3, await CountAsync(new { financial_account_id = accountId }));
    }

    [Fact]
    public async Task MultiAccountFilterSelectsOwnedAccountsAndRejectsInvalidLists()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid accountA = await CreateAccountAsync(session, "Everyday");
        Guid accountB = await CreateAccountAsync(session, "Savings");
        Guid accountC = await CreateAccountAsync(session, "Other");
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        Guid statementA = await SeedStatementAsync(customerId, accountA);
        Guid statementB = await SeedStatementAsync(customerId, accountB);
        Guid statementC = await SeedStatementAsync(customerId, accountC);
        await SeedTransactionAsync(customerId, accountA, statementA, expenseId, new DateOnly(2024, 5, 1), "A row", -10m, 1);
        await SeedTransactionAsync(customerId, accountB, statementB, expenseId, new DateOnly(2024, 5, 2), "B row", -20m, 2);
        await SeedTransactionAsync(customerId, accountC, statementC, expenseId, new DateOnly(2024, 5, 3), "C row", -40m, 3);

        JsonElement both = await QueryAsync(session, new
        {
            filters = new { financial_account_ids = new[] { accountB, accountA } },
        });
        Assert.Equal(2, Count(both, "filtered_total"));
        Assert.Equal(
            new[] { accountA, accountB }.Order().ToArray(),
            Rows(both).Select(row => row.GetProperty("financial_account").GetProperty("id").GetGuid()).Order().ToArray());
        Assert.Equal("30.00", both.GetProperty("money_totals").GetProperty("money_out").GetString());

        JsonElement singleFromList = await QueryAsync(session, new
        {
            filters = new { financial_account_ids = new[] { accountA } },
        });
        Assert.Single(Rows(singleFromList));
        Assert.Equal("10.00", singleFromList.GetProperty("money_totals").GetProperty("money_out").GetString());

        using HttpResponseMessage foreign = await QueryResponseAsync(session, new
        {
            filters = new { financial_account_ids = new[] { accountA, Guid.NewGuid() } },
        });
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("not_found", await ErrorKindAsync(foreign));

        using HttpResponseMessage mixed = await QueryResponseAsync(session, new
        {
            filters = new { financial_account_id = accountA, financial_account_ids = new[] { accountB } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);

        using HttpResponseMessage empty = await QueryResponseAsync(session, new
        {
            filters = new { financial_account_ids = Array.Empty<Guid>() },
        });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        using HttpResponseMessage duplicate = await QueryResponseAsync(session, new
        {
            filters = new { financial_account_ids = new[] { accountA, accountA } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
    }

    [Fact]
    public async Task ArchivedAccountsCategoriesAndTagsRemainHistoryFilters()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var tagId = await CreateTagAsync(session, "Archived label");
        var statementId = await SeedStatementAsync(customerId, accountId);
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 7, 1), "Archived history", -5m, 1, tagIds: [tagId]);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Post($"/v1/finance/accounts/{accountId}/archive", "{}", session: session))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Post($"/v1/finance/categories/{expenseId}/archive", "{}", session: session))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(Post($"/v1/finance/merchant-tags/{tagId}/archive", "{}", session: session))).StatusCode);

        var rows = Rows(await QueryAsync(session, new { filters = new { financial_account_id = accountId, category_id = expenseId, merchant_tag = tagId, }, }));
        var row = Assert.Single(rows);
        Assert.True(row.GetProperty("financial_account").GetProperty("is_archived").GetBoolean());
        Assert.True(row.GetProperty("category").GetProperty("is_archived").GetBoolean());
        Assert.True(row.GetProperty("merchant_tags")[0].GetProperty("is_archived").GetBoolean());

        var detail = await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session));
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal("Archived history", (await BodyAsync(detail)).GetProperty("transaction").GetProperty("description").GetString());
    }

    [Fact]
    public async Task PagingSortingAndValidationAreWhitelisted()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var firstId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 8, 1), "Alpha", -100m, 1);
        var secondId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 8, 1), "Alpha", 9m, 2);

        var ascending = Rows(await QueryAsync(session, new { sort_by = "amount", sort_direction = "asc", }));
        Assert.Equal(new[] { "Alpha", "Alpha" }, ascending.Select(row => row.GetProperty("description").GetString()));
        Assert.Equal("-100.00", ascending[0].GetProperty("amount").GetString());
        Assert.Equal("9.00", ascending[1].GetProperty("amount").GetString());

        var tied = Rows(await QueryAsync(session, new { sort_by = "description", sort_direction = "asc", }));
        Assert.Equal(new[] { firstId, secondId }.Select(id => id.ToString()).Order(StringComparer.Ordinal).ToArray(), tied.Select(row => row.GetProperty("id").GetGuid().ToString()).Order(StringComparer.Ordinal).ToArray());

        var page = await QueryAsync(session, new { page = 2, page_size = 25 });
        Assert.Empty(Rows(page));
        Assert.Equal(2, Count(page, "inventory_count"));
        Assert.Equal(2, Count(page, "matching_visible_count"));

        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { page_size = 30, })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { sort_by = "created_at", })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { filters = new { start_date = "2024-09-01", end_date = "2024-08-01" }, })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { filters = new { start_date = "2024-13-01" }, })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { filters = new { direction = "sideways" }, })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { unknown_field = "x", })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await QueryResponseAsync(session, new { filters = new { search = new string('a', 201) }, })).StatusCode);
    }

    [Fact]
    public async Task ForeignIdentifiersAreIndistinguishableAndMixedFiltersAreDenied()
    {
        var (session, customerId) = await NewCustomerAsync();
        var (_, otherCustomerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 9, 1), "Owned row", -1m, 1);

        Guid foreignAccount = Guid.NewGuid();
        Guid foreignStatement = Guid.NewGuid();
        Guid foreignCategory = Guid.NewGuid();
        Guid foreignTag = Guid.NewGuid();

        foreach (var filters in new object[]
                 {
                     new { financial_account_id = foreignAccount },
                     new { statement_import_id = foreignStatement },
                     new { category_id = foreignCategory },
                     new { merchant_tag = foreignTag },
                 })
        {
            var response = await QueryResponseAsync(session, new { filters });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("not_found", await ErrorKindAsync(response));
        }

        var mixed = await QueryResponseAsync(session, new { filters = new { financial_account_id = accountId, category_id = foreignCategory, }, });
        Assert.Equal(HttpStatusCode.NotFound, mixed.StatusCode);

        var foreignDetail = await SendAsync(Get($"/v1/finance/transactions/{Guid.NewGuid()}", session: session));
        Assert.Equal(HttpStatusCode.NotFound, foreignDetail.StatusCode);

        var ownedDetail = await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session));
        Assert.Equal(HttpStatusCode.OK, ownedDetail.StatusCode);

        var rows = Rows(await QueryAsync(session));
        Assert.Single(rows);
        Assert.NotEqual(Guid.Empty, otherCustomerId);
    }

    [Fact]
    public async Task DetailProjectionIncludesSourceAndOrderedTags()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId, label: "Detail statement");
        var zebra = await CreateTagAsync(session, "Zebra");
        var alpha = await CreateTagAsync(session, "Alpha");
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 10, 1), "Detail row", -42.10m, 7, tagIds: [zebra, alpha], sourcePage: 3);

        var response = await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var body = await BodyAsync(response);
        var transaction = body.GetProperty("transaction");

        Assert.Equal(rowId, transaction.GetProperty("id").GetGuid());
        Assert.Equal("2024-10-01", transaction.GetProperty("transaction_date").GetString());
        Assert.Equal("Detail row", transaction.GetProperty("description").GetString());
        Assert.Equal("-42.10", transaction.GetProperty("amount").GetString());
        Assert.Equal("out", transaction.GetProperty("direction").GetString());
        Assert.Equal("ZAR", transaction.GetProperty("currency").GetString());
        Assert.Equal(accountId, transaction.GetProperty("financial_account").GetProperty("id").GetGuid());
        Assert.Equal(expenseId, transaction.GetProperty("category").GetProperty("id").GetGuid());
        Assert.Equal("Expense", transaction.GetProperty("category").GetProperty("kind").GetString());
        Assert.Equal(statementId, transaction.GetProperty("statement_import").GetProperty("id").GetGuid());
        Assert.Equal("Detail statement", transaction.GetProperty("statement_import").GetProperty("statement_label").GetString());
        Assert.Equal(["Alpha", "Zebra"], transaction.GetProperty("merchant_tags").EnumerateArray().Select(tag => tag.GetProperty("display_name").GetString()));
        Assert.Equal(3, body.GetProperty("source_page").GetInt32());
        Assert.Equal(7, body.GetProperty("source_row_number").GetInt32());
        Assert.False(transaction.GetProperty("effective_hidden").GetBoolean());
        Assert.Equal("none", transaction.GetProperty("hidden_reason").GetString());
    }

    [Fact]
    public async Task SuggestionsAreBoundedWholeTokenMatchesExcludingAssignedTags()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);

        List<Guid> tagIds = new List<Guid>();
        for (var index = 0; index < 22; index++)
        {
            tagIds.Add(await CreateTagAsync(session, $"t{index:D2}"));
        }
        var description = string.Join(' ', Enumerable.Range(0, 22).Select(index => $"t{index:D2}"));
        var assigned = tagIds[0];
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 11, 1), description, -1m, 1, tagIds: [assigned]);

        var response = await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session));
        var body = await BodyAsync(response);
        var suggestions = body.GetProperty("suggested_tags").EnumerateArray().ToArray();
        Assert.Equal(20, suggestions.Length);
        Assert.True(body.GetProperty("has_more_suggestions").GetBoolean());
        Assert.DoesNotContain(suggestions, tag => tag.GetProperty("id").GetGuid() == assigned);
        Assert.Equal(suggestions.Select(tag => tag.GetProperty("display_name").GetString()).Order().ToArray(), suggestions.Select(tag => tag.GetProperty("display_name").GetString()).ToArray());
        Guid firstSuggestedId = suggestions[0].GetProperty("id").GetGuid();
        JsonElement firstEvidence = body.GetProperty("suggested_tag_evidence").GetProperty(firstSuggestedId.ToString());
        Assert.Equal("tag_name", firstEvidence.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, firstEvidence.GetProperty("used_count").ValueKind);
        Assert.Equal(JsonValueKind.Null, firstEvidence.GetProperty("total_count").ValueKind);
    }

    [Fact]
    public async Task HistorySuggestsTagsAndCategoryForTheSameMerchantKey()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var woolworthsTag = await CreateTagAsync(session, "Woolworths");

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "WOOLWORTHS 410586*6466 22 AUG", -100m, 1, tagIds: [woolworthsTag]);
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 2), "WOOLWORTHS 410586*5387 24 AUG", -50m, 2);

        var body = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session)));
        var suggested = body.GetProperty("suggested_tags").EnumerateArray().ToArray();
        Assert.Contains(suggested, tag => tag.GetProperty("id").GetGuid() == woolworthsTag);
        Assert.Equal(expenseId, body.GetProperty("suggested_category").GetProperty("id").GetGuid());
        JsonElement tagEvidence = body.GetProperty("suggested_tag_evidence").GetProperty(woolworthsTag.ToString());
        Assert.Equal("history", tagEvidence.GetProperty("kind").GetString());
        Assert.Equal(1, tagEvidence.GetProperty("used_count").GetInt32());
        Assert.Equal(2, tagEvidence.GetProperty("total_count").GetInt32());
        JsonElement categoryEvidence = body.GetProperty("suggested_category_evidence");
        Assert.Equal("history", categoryEvidence.GetProperty("kind").GetString());
        Assert.Equal(1, categoryEvidence.GetProperty("used_count").GetInt32());
        Assert.Equal(2, categoryEvidence.GetProperty("total_count").GetInt32());

        var page = await QueryAsync(session, new { page = 1, page_size = 25 });
        var pageSuggestion = page.GetProperty("suggestions").EnumerateArray()
            .Single(item => item.GetProperty("transaction_id").GetGuid() == rowId);
        Assert.Equal(expenseId, pageSuggestion.GetProperty("suggested_category").GetProperty("id").GetGuid());
        Assert.Equal(
            "history",
            pageSuggestion.GetProperty("suggested_tag_evidence")
                .GetProperty(woolworthsTag.ToString())
                .GetProperty("kind")
                .GetString());
        Assert.Equal(
            "history",
            pageSuggestion.GetProperty("suggested_category_evidence").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task ConfirmedCategoryHistorySuggestsForSimilarMerchantFamilies()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var categories = await ListCategoriesAsync(session);
        Guid groceriesId = categories.Single(category => category.GetProperty("display_name").GetString() == "Groceries").GetProperty("id").GetGuid();
        Guid travelId = categories.Single(category => category.GetProperty("display_name").GetString() == "Travel").GetProperty("id").GetGuid();
        Guid systemId = categories.Single(category => category.GetProperty("is_system").GetBoolean()).GetProperty("id").GetGuid();
        Guid statementId = await SeedStatementAsync(customerId, accountId);

        await SeedTransactionAsync(customerId, accountId, statementId, groceriesId, new DateOnly(2024, 5, 1), "WOOLWORTHS 410586*6466 22 AUG", -100m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, groceriesId, new DateOnly(2024, 5, 2), "WOOLWORTHS ROSEBANK", -80m, 2);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 3), "WOOLWORTHS SYSTEM ROW", -50m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, groceriesId, new DateOnly(2024, 5, 4), "SUPERSPAR MENLYN MA", -70m, 4);
        await SeedTransactionAsync(customerId, accountId, statementId, travelId, new DateOnly(2024, 5, 5), "CARD PURCHASE ONE", -40m, 5);

        Guid woolworthsRow = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 1), "WOOLWORTHS FOOD MENLYN", -50m, 6);
        Guid sparRow = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 2), "SPAR DELY ROAD", -30m, 7);
        Guid sparklesRow = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 3), "SPARKLES STATIONERY", -20m, 8);
        Guid woolworthsXRow = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 4), "WOOLWORTHSX FOOD", -18m, 9);
        Guid genericCardRow = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 5), "CARD PAYMENT OTHER MERCHANT", -16m, 10);

        var woolworths = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{woolworthsRow}", session: session)));
        Assert.Equal(groceriesId, woolworths.GetProperty("suggested_category").GetProperty("id").GetGuid());
        JsonElement woolworthsEvidence = woolworths.GetProperty("suggested_category_evidence");
        Assert.Equal("history", woolworthsEvidence.GetProperty("kind").GetString());
        Assert.Equal(2, woolworthsEvidence.GetProperty("used_count").GetInt32());
        Assert.Equal(2, woolworthsEvidence.GetProperty("total_count").GetInt32());

        var spar = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{sparRow}", session: session)));
        Assert.Equal(groceriesId, spar.GetProperty("suggested_category").GetProperty("id").GetGuid());
        JsonElement sparEvidence = spar.GetProperty("suggested_category_evidence");
        Assert.Equal("history", sparEvidence.GetProperty("kind").GetString());
        Assert.Equal(1, sparEvidence.GetProperty("used_count").GetInt32());
        Assert.Equal(1, sparEvidence.GetProperty("total_count").GetInt32());

        var sparkles = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{sparklesRow}", session: session)));
        Assert.Equal(JsonValueKind.Null, sparkles.GetProperty("suggested_category").ValueKind);

        var woolworthsX = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{woolworthsXRow}", session: session)));
        Assert.Equal(JsonValueKind.Null, woolworthsX.GetProperty("suggested_category").ValueKind);

        var genericCard = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{genericCardRow}", session: session)));
        Assert.Equal(JsonValueKind.Null, genericCard.GetProperty("suggested_category").ValueKind);
    }

    [Fact]
    public async Task BankPrefixExclusionStopsFamilySuggestionAndLeavesDescriptionSearchable()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var householdTag = await CreateTagAsync(session, "Household");

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "MAGTAPE ALPHA SUPPLIER", -100m, 1, tagIds: [householdTag]);
        var targetId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 2), "MAGTAPE BETA SERVICES", -50m, 2);

        var before = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Equal(expenseId, before.GetProperty("suggested_category").GetProperty("id").GetGuid());
        Assert.DoesNotContain(
            before.GetProperty("suggested_tags").EnumerateArray(),
            tag => tag.GetProperty("id").GetGuid() == householdTag);

        var exclusion = await SendAsync(Post("/v1/finance/suggestion-exclusions", Json(new { keyword = "magtape" }), session: session));
        Assert.Equal(HttpStatusCode.Created, exclusion.StatusCode);

        var after = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("suggested_category").ValueKind);
        Assert.Empty(after.GetProperty("suggested_tags").EnumerateArray());
        Assert.Equal("MAGTAPE BETA SERVICES", (await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{targetId}'"))!);

        var search = Rows(await QueryAsync(session, new { filters = new { search = "MAGTAPE" } }));
        Assert.Equal(2, search.Length);
        Assert.All(search, row => Assert.StartsWith("MAGTAPE", row.GetProperty("description").GetString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExcludedKeywordKeepsHistoryForTheSameRemainingMerchantKey()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var householdTag = await CreateTagAsync(session, "Household");

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "MAGTAPE WOOLWORTHS", -100m, 1, tagIds: [householdTag]);
        var targetId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 2), "MAGTAPE WOOLWORTHS SANDTON", -50m, 2);
        var exclusion = await SendAsync(Post("/v1/finance/suggestion-exclusions", Json(new { keyword = "magtape" }), session: session));
        Assert.Equal(HttpStatusCode.Created, exclusion.StatusCode);

        var after = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Contains(
            after.GetProperty("suggested_tags").EnumerateArray(),
            tag => tag.GetProperty("id").GetGuid() == householdTag);
        Assert.Equal(expenseId, after.GetProperty("suggested_category").GetProperty("id").GetGuid());
        JsonElement tagEvidence = after.GetProperty("suggested_tag_evidence").GetProperty(householdTag.ToString());
        Assert.Equal("history", tagEvidence.GetProperty("kind").GetString());
        Assert.Equal(1, tagEvidence.GetProperty("used_count").GetInt32());
        Assert.Equal(2, tagEvidence.GetProperty("total_count").GetInt32());
    }

    [Fact]
    public async Task ExcludedFamilyFallbackMergesCountsForCollapsedStoredKeys()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "MAGTAPE WOOLWORTHS", -100m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 2), "WOOLWORTHS 123", -80m, 2);
        var targetId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 3), "WOOLWORTHS FOOD MENLYN", -50m, 3);
        var exclusion = await SendAsync(Post("/v1/finance/suggestion-exclusions", Json(new { keyword = "magtape" }), session: session));
        Assert.Equal(HttpStatusCode.Created, exclusion.StatusCode);

        var after = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Equal(expenseId, after.GetProperty("suggested_category").GetProperty("id").GetGuid());
        JsonElement evidence = after.GetProperty("suggested_category_evidence");
        Assert.Equal("history", evidence.GetProperty("kind").GetString());
        Assert.Equal(2, evidence.GetProperty("used_count").GetInt32());
        Assert.Equal(2, evidence.GetProperty("total_count").GetInt32());
    }

    [Fact]
    public async Task ExcludingMerchantWordRemovesExactHistoryTagAndCategorySuggestions()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var householdTag = await CreateTagAsync(session, "Household");

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 5, 1), "WOOLWORTHS 123", -100m, 1, tagIds: [householdTag]);
        var targetId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 2), "WOOLWORTHS 456", -50m, 2);

        var before = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Contains(
            before.GetProperty("suggested_tags").EnumerateArray(),
            tag => tag.GetProperty("id").GetGuid() == householdTag);
        Assert.Equal(expenseId, before.GetProperty("suggested_category").GetProperty("id").GetGuid());

        var exclusion = await SendAsync(Post("/v1/finance/suggestion-exclusions", Json(new { keyword = "woolworths" }), session: session));
        Assert.Equal(HttpStatusCode.Created, exclusion.StatusCode);

        var after = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{targetId}", session: session)));
        Assert.Empty(after.GetProperty("suggested_tags").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("suggested_category").ValueKind);
        Assert.Equal("WOOLWORTHS 456", (await StringScalarAsync($"SELECT description FROM transactions WHERE id = '{targetId}'"))!);
    }

    [Fact]
    public async Task PageIncludesAtMostThreeUnassignedSuggestedTagsPerRow()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);

        string[] names = ["alpha", "bravo", "charlie", "delta", "echo"];
        Guid[] tagIds = new Guid[names.Length];
        for (int index = 0; index < names.Length; index++)
        {
            tagIds[index] = await CreateTagAsync(session, names[index]);
        }
        string description = string.Join(' ', names.Select(name => name.ToUpperInvariant()));
        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 11, 2), description, -5m, 1, tagIds: [tagIds[0]]);

        var page = await QueryAsync(session, new { page = 1, page_size = 25 });
        var entry = page.GetProperty("suggestions").EnumerateArray()
            .Single(item => item.GetProperty("transaction_id").GetGuid() == rowId);
        var suggested = entry.GetProperty("suggested_tags").EnumerateArray().ToArray();

        Assert.Equal(3, suggested.Length);
        Assert.True(entry.GetProperty("has_more_suggestions").GetBoolean());
        Assert.DoesNotContain(suggested, tag => tag.GetProperty("id").GetGuid() == tagIds[0]);
        Assert.All(suggested, tag => Assert.False(tag.GetProperty("is_archived").GetBoolean()));
    }

    [Fact]
    public async Task AliasSuggestsTagAndCategoryForAnAbbreviatedMerchant()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, _) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var pharmacyTag = await CreateTagAsync(session, "Serene Pharmacy");
        var pharmacyResponse = await SendAsync(Post("/v1/finance/categories", Json(new { display_name = "Pharmacy and personal care", kind = "Expense" }), session: session));
        Assert.Equal(HttpStatusCode.Created, pharmacyResponse.StatusCode);
        var pharmacyCategory = (await BodyAsync(pharmacyResponse)).GetProperty("id").GetGuid();

        var aliasResponse = await SendAsync(Post("/v1/finance/merchant-aliases", Json(new
        {
            display_alias = "apteek",
            merchant_tag_id = pharmacyTag,
            category_id = pharmacyCategory,
        }), session: session));
        Assert.Equal(HttpStatusCode.Created, aliasResponse.StatusCode);

        var rowId = await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 5, 3), "SERENE APTEEK 410586*5387 02 OCT", -100m, 1);

        var body = await BodyAsync(await SendAsync(Get($"/v1/finance/transactions/{rowId}", session: session)));
        var suggested = body.GetProperty("suggested_tags").EnumerateArray().ToArray();
        Assert.Contains(suggested, tag => tag.GetProperty("id").GetGuid() == pharmacyTag);
        Assert.Equal(pharmacyCategory, body.GetProperty("suggested_category").GetProperty("id").GetGuid());
        Assert.Equal(
            "alias",
            body.GetProperty("suggested_tag_evidence")
                .GetProperty(pharmacyTag.ToString())
                .GetProperty("kind")
                .GetString());
        Assert.Equal(
            "alias",
            body.GetProperty("suggested_category_evidence").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task TagSuggestionAlgorithmMatchesWholeTokensAndTruncatedOrCompoundTagWords()
    {
        (Guid Id, string[] Tokens)[] tags = new (Guid Id, string[] Tokens)[]
        {
            (Guid.NewGuid(), ["cafe"]),
            (Guid.NewGuid(), ["cafe", "nero"]),
            (Guid.NewGuid(), ["nero"]),
        };

        var matches = TagSuggestions.Match("the cafe nero visit", tags).ToArray();
        Assert.Equal(new[] { tags[1].Id, tags[0].Id, tags[2].Id }, matches);

        var reversed = TagSuggestions.Match("nero cafe", tags).ToArray();
        Assert.Equal(new[] { tags[0].Id, tags[2].Id }, reversed);

        Assert.Empty(TagSuggestions.Match(string.Empty, tags));
        Assert.Equal(new[] { tags[2].Id }, TagSuggestions.Match("café nero", tags));

        var pharmacy = Guid.NewGuid();
        Assert.Equal(
            new[] { pharmacy },
            TagSuggestions.Match("cmpa serene pharm", [(pharmacy, ["serene", "pharmacy"])]));

        var supermarket = Guid.NewGuid();
        Assert.Equal(
            new[] { supermarket },
            TagSuggestions.Match("sparkles supermarke", [(supermarket, ["sparkles", "supermarket"])]));

        // A longer statement word is a different merchant, not a truncation.
        var woolworths = Guid.NewGuid();
        Assert.Empty(TagSuggestions.Match("woolworthsx groceries", [(woolworths, ["woolworths"])]));

        // Short tags never prefix-match: "Spar" must not match "Sparkles".
        var spar = Guid.NewGuid();
        Assert.Empty(TagSuggestions.Match("sparkles supermarket", [(spar, ["spar"])]));

        // Store-banner compounds ending in the tag word still match.
        Assert.Equal(
            new[] { spar },
            TagSuggestions.Match("superspar menlyn ma", [(spar, ["spar"])]));
        Assert.Equal(
            new[] { spar },
            TagSuggestions.Match("kwikspar dely road", [(spar, ["spar"])]));
        Assert.DoesNotContain(
            TagSuggestions.MatchWithQuality("superspar menlyn ma", [(spar, ["spar"])]),
            match => match.Exact);
        Assert.All(
            TagSuggestions.MatchWithQuality("spar menlyn ma", [(spar, ["spar"])]),
            match => Assert.True(match.Exact));
        SuggestionResult partialSuggestion = MerchantSuggestions.Build(
            "superspar menlyn ma", [(spar, ["spar"])], SuggestionData.Empty);
        Assert.Equal(
            SuggestionEvidenceKinds.TagNamePartial,
            partialSuggestion.TagEvidence[spar].Kind);
        SuggestionResult exactSuggestion = MerchantSuggestions.Build(
            "spar menlyn ma", [(spar, ["spar"])], SuggestionData.Empty);
        Assert.Equal(
            SuggestionEvidenceKinds.TagName,
            exactSuggestion.TagEvidence[spar].Kind);

        // Exact words rank above a truncation-only match.
        var exact = Guid.NewGuid();
        var specific = Guid.NewGuid();
        var ranked = TagSuggestions.Match(
            "serene pharm",
            [(exact, ["serene"]), (specific, ["serene", "pharmacy"])]).ToArray();
        Assert.Equal(new[] { specific, exact }, ranked);
    }

    [Fact]
    public async Task GuardAndNoStoreCoverSuccessAndFailure()
    {
        var (session, _) = await NewCustomerAsync();

        var unauthorized = await SendAsync(Post(QueryPath, Json(new { })));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var badSecret = await SendAsync(Post(QueryPath, Json(new { }), secret: "wrong-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, badSecret.StatusCode);

        var badOrigin = await SendAsync(Post(QueryPath, Json(new { }), session: session, origin: "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, badOrigin.StatusCode);
        Assert.Equal(string.Empty, await badOrigin.Content.ReadAsStringAsync());

        var ok = await QueryResponseAsync(session, new { });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("no-store", ok.Headers.CacheControl?.ToString());

        var invalid = await QueryResponseAsync(session, new { page = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("no-store", invalid.Headers.CacheControl?.ToString());

        var oversized = await SendAsync(Post(QueryPath, Json(new { filters = new { search = new string('a', 17 * 1024) } }), session: session));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        Assert.Equal("request_too_large", await ErrorKindAsync(oversized));
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task TwentyThousandRowMeasurementRecordsTimingsAndPlan()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        var denseTags = new[]
        {
            await CreateTagAsync(session, "Perf tag A"),
            await CreateTagAsync(session, "Perf tag B"),
        };
        await SeedPerformanceRowsAsync(customerId, accountId, statementId, expenseId, 20_000, 1);
        await ExecuteSqlParamsAsync(
            """
            INSERT INTO transaction_merchant_tags (customer_id, transaction_id, merchant_tag_id)
            SELECT @customer_id, t.id, tag.tag_id
            FROM transactions t
            CROSS JOIN unnest(@tag_ids) AS tag(tag_id)
            WHERE t.customer_id = @customer_id AND t.statement_import_id = @statement_id
              AND t.source_row_number % 5 = 0
            ON CONFLICT DO NOTHING
            """,
            ("customer_id", customerId),
            ("statement_id", statementId),
            ("tag_ids", denseTags));

        var hiddenStatementId = await SeedStatementAsync(customerId, accountId, hidden: true);
        await SeedPerformanceRowsAsync(customerId, accountId, hiddenStatementId, systemId, 1_000, 20_001);

        var (otherSession, otherCustomerId) = await NewCustomerAsync();
        var otherAccount = await CreateAccountAsync(otherSession, "Other customer account");
        var otherStatement = await SeedStatementAsync(otherCustomerId, otherAccount);
        var (_, otherExpenseId) = await DefaultCategoriesAsync(otherSession);
        await SeedPerformanceRowsAsync(otherCustomerId, otherAccount, otherStatement, otherExpenseId, 5_000, 1);

        async Task<(long Elapsed, JsonElement Body)> MeasureAsync(object body)
        {
            Stopwatch watch = Stopwatch.StartNew();
            var response = await QueryResponseAsync(session, body);
            watch.Stop();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            return (watch.ElapsedMilliseconds, await BodyAsync(response));
        }

        var visible = await MeasureAsync(new { page = 1, page_size = 25 });
        var search = await MeasureAsync(new { filters = new { search = "bulk row 19999" }, page = 1, page_size = 25, });
        var filtered = await MeasureAsync(new { filters = new { category_id = expenseId, direction = "out" }, sort_by = "amount", sort_direction = "asc", page = 1, page_size = 100, });
        var hidden = await MeasureAsync(new { filters = new { visibility = "hidden" }, page = 1, page_size = 50, });

        Assert.Equal(21_000, visible.Body.GetProperty("inventory_count").GetInt64());
        Assert.Equal(20_000, visible.Body.GetProperty("matching_visible_count").GetInt64());
        Assert.Equal(1_000, hidden.Body.GetProperty("filtered_total").GetInt64());
        Assert.True(search.Body.GetProperty("filtered_total").GetInt64() >= 1);

        output.WriteLine("P3-20K dataset_owned=21000 dataset_other=5000 visible_ms={0} search_ms={1} filtered_amount_ms={2} hidden_ms={3}", visible.Elapsed, search.Elapsed, filtered.Elapsed, hidden.Elapsed);

        var db = Factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var explain = connection.CreateCommand();
        explain.CommandText = """
            EXPLAIN (ANALYZE, BUFFERS)
            SELECT t.id, t.version, t.transaction_date, t.description, t.amount,
                   a.id, a.display_name, a.is_archived,
                   c.id, c.display_name, c.kind, c.is_system, c.is_archived,
                   s.id, s.statement_label, s.source_type, s.is_hidden,
                   t.is_hidden_by_user, t.source_page, t.source_row_number
            FROM transactions t
            JOIN financial_accounts a
              ON a.customer_id = t.customer_id AND a.id = t.financial_account_id
            JOIN categories c
              ON c.customer_id = t.customer_id AND c.id = t.category_id
            JOIN statement_imports s
              ON s.customer_id = t.customer_id AND s.id = t.statement_import_id
            WHERE t.customer_id = @customer_id
              AND NOT (s.is_hidden OR t.is_hidden_by_user)
            ORDER BY t.transaction_date DESC, t.id DESC
            LIMIT 25
            """;
        explain.Parameters.AddWithValue("customer_id", customerId);
        await using var reader = await explain.ExecuteReaderAsync();
        List<string> planLines = new List<string>();
        while (await reader.ReadAsync())
        {
            planLines.Add(reader.GetString(0));
        }
        output.WriteLine("P3-20K plan: {0}", string.Join(" | ", planLines.Take(12)));
    }

    private async Task SeedPerformanceRowsAsync(Guid customerId,
                                                Guid accountId,
                                                Guid statementId,
                                                Guid categoryId,
                                                int count,
                                                int firstRow)
    {
        await ExecuteSqlParamsAsync(
            """
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id,
                transaction_date, description, normalized_description, amount,
                category_id, source_type, source_row_number, identity_key,
                occurrence_index, is_hidden_by_user, version, created_at, updated_at)
            SELECT
                gen_random_uuid(), @customer_id, @account_id, @statement_id,
                DATE '2024-01-01' + (series % 300),
                'Bulk row ' || series,
                'bulk row ' || series,
                (-(1 + (series % 1000)))::numeric(18, 2),
                @category_id, 'fnb_csv', series, 'perf-' || series,
                1, FALSE, 1, NOW(), NOW()
            FROM generate_series(@first_row, @first_row + @count - 1) AS series
            """,
            ("customer_id", customerId),
            ("account_id", accountId),
            ("statement_id", statementId),
            ("category_id", categoryId),
            ("first_row", firstRow),
            ("count", count));
    }

    [Fact]
    public void LegacyFilterCanonicalStaysStableWhenConfirmationIsAbsent()
    {
        Assert.Equal(
            "search=|start=|end=|account=|statement=|category=|tag=|untagged=False|kind=|direction=|visibility=Visible",
            TransactionFilter.Default.Canonical());
        Assert.EndsWith(
            "|visibility=Visible|confirmed=False",
            (TransactionFilter.Default with { CategoryConfirmed = false }).Canonical());
        Assert.EndsWith(
            "|visibility=Visible|confirmed=True",
            (TransactionFilter.Default with { CategoryConfirmed = true }).Canonical());
    }

    [Fact]
    public async Task CategoryConfirmedFilterAndProjectionExposeProvenance()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (_, expenseId) = await DefaultCategoriesAsync(session);
        var statementId = await SeedStatementAsync(customerId, accountId);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 1), "Suggested row", -10.00m, 1, categoryConfirmed: false);
        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 4, 2), "Confirmed row", -11.00m, 2, categoryConfirmed: true);

        var all = await QueryAsync(session);
        Assert.Equal(2, Rows(all).Length);
        Assert.Contains(Rows(all), row => !row.GetProperty("category_confirmed").GetBoolean());
        Assert.Contains(Rows(all), row => row.GetProperty("category_confirmed").GetBoolean());

        var unconfirmed = await QueryAsync(session, new { filters = new { category_confirmed = false }, });
        Assert.Single(Rows(unconfirmed));
        Assert.Equal("Suggested row", Rows(unconfirmed)[0].GetProperty("description").GetString());
        Assert.False(Rows(unconfirmed)[0].GetProperty("category_confirmed").GetBoolean());
        Assert.Equal(1, Count(unconfirmed, "filtered_total"));

        var confirmed = await QueryAsync(session, new { filters = new { category_confirmed = true }, });
        Assert.Single(Rows(confirmed));
        Assert.Equal("Confirmed row", Rows(confirmed)[0].GetProperty("description").GetString());

        var separate = await QueryAsync(session, new { filters = new { category_confirmed = false, direction = "out" }, });
        Assert.Single(Rows(separate));
    }

    [Fact]
    public async Task EmptyInventoryIsNotAClaimAboutFinanceData()
    {
        var (session, _) = await NewCustomerAsync();

        var page = await QueryAsync(session);
        Assert.Empty(Rows(page));
        Assert.Equal(0, Count(page, "inventory_count"));
        Assert.Equal(0, Count(page, "matching_visible_count"));
        Assert.Equal(0, Count(page, "matching_hidden_count"));
        Assert.Equal(0, Count(page, "filtered_total"));
        Assert.Equal(1, page.GetProperty("page").GetInt32());
        Assert.Equal(25, page.GetProperty("page_size").GetInt32());
        Assert.Equal("date", page.GetProperty("sort_by").GetString());
        Assert.Equal("desc", page.GetProperty("sort_direction").GetString());
    }

    [Fact]
    public void ReportingFilterAppendsOnlyWhenPresentAndKeepsOldCanonicalBytes()
    {
        string legacy = TransactionFilter.Default.Canonical();
        Assert.Equal(
            (TransactionFilter.Default with { CategoryConfirmed = false }).Canonical(),
            legacy + "|confirmed=False");

        Guid excludedA = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
        Guid excludedB = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
        string included = (TransactionFilter.Default with
        {
            CalculationScope = "included",
            ExcludedCategoryIds = [excludedB, excludedA],
        }).Canonical();

        Assert.EndsWith(
            "|calculation_scope=included|excluded_categories=000000000000000000000000000000aa,000000000000000000000000000000bb",
            included);
        Assert.DoesNotContain("calculation_scope", legacy);
        Assert.DoesNotContain("excluded_categories", legacy);
    }

    [Fact]
    public void ReportingFilterParserRejectsBroadeningForms()
    {
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, "visible", "included", []),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, null, null, []),
            out _));

        Guid duplicate = Guid.NewGuid();
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, null, "included", [duplicate, duplicate]),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, null, "all", null),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, null, null,
                [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]),
            out _));

        Assert.True(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, null, "included",
                [Guid.Parse("00000000-0000-0000-0000-0000000000bb"), Guid.Parse("00000000-0000-0000-0000-0000000000aa")]),
            out TransactionFilter filter));
        Assert.Equal(
            [Guid.Parse("00000000-0000-0000-0000-0000000000aa"), Guid.Parse("00000000-0000-0000-0000-0000000000bb")],
            filter.NormalizedExcludedCategoryIds);
        Assert.Equal("included", filter.CalculationScope);
    }

    [Fact]
    public void MultiAccountFilterValidationAndCanonicalStayDeterministic()
    {
        Guid accountA = Guid.Parse("00000000-0000-0000-0000-0000000000aa");
        Guid accountB = Guid.Parse("00000000-0000-0000-0000-0000000000bb");
        Assert.True(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "visible",
                null,
                null,
                [accountB, accountA]),
            out TransactionFilter filter));
        Assert.Null(filter.FinancialAccountId);
        Assert.NotNull(filter.FinancialAccountIds);
        Assert.Equal([accountA, accountB], filter.FinancialAccountIds!);
        Assert.EndsWith(
            "|accounts=000000000000000000000000000000aa,000000000000000000000000000000bb",
            filter.Canonical());

        Assert.True(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "visible",
                null,
                null,
                [accountA]),
            out TransactionFilter single));
        Assert.Equal(accountA, single.FinancialAccountId);
        Assert.Null(single.FinancialAccountIds);

        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, "visible", null, null, []),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, null, null, null, null, null, null, null, "visible", null, null, [accountA, accountA]),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(null, null, null, accountA, null, null, null, null, null, null, "visible", null, null, [accountB]),
            out _));
        Assert.False(TransactionRequestParser.TryParseFilter(
            new TransactionFiltersRequest(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                "visible",
                null,
                null,
                Enumerable.Range(0, TransactionLimits.MaxFinancialAccountIds + 1).Select(_ => Guid.NewGuid()).ToArray()),
            out _));
    }

    [Fact]
    public async Task IncludedScopeAndCategoryExclusionsFilterTheSharedQuery()
    {
        var (session, customerId) = await NewCustomerAsync();
        var accountId = await CreateAccountAsync(session);
        var (systemId, expenseId) = await DefaultCategoriesAsync(session);
        var transferResponse = await SendAsync(Post(
            "/v1/finance/categories",
            Json(new { display_name = "Own transfers", kind = "Transfer" }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, transferResponse.StatusCode);
        Guid transferId = (await BodyAsync(transferResponse)).GetProperty("id").GetGuid();
        var excludedResponse = await SendAsync(Post(
            "/v1/finance/categories",
            Json(new { display_name = "Excluded movements", kind = "Excluded" }),
            session: session));
        Assert.Equal(HttpStatusCode.Created, excludedResponse.StatusCode);
        Guid excludedId = (await BodyAsync(excludedResponse)).GetProperty("id").GetGuid();
        var statementId = await SeedStatementAsync(customerId, accountId);

        await SeedTransactionAsync(customerId, accountId, statementId, expenseId, new DateOnly(2024, 6, 1), "Food", -10m, 1);
        await SeedTransactionAsync(customerId, accountId, statementId, transferId, new DateOnly(2024, 6, 2), "Own transfer", -20m, 2);
        await SeedTransactionAsync(customerId, accountId, statementId, excludedId, new DateOnly(2024, 6, 3), "Excluded", -30m, 3);
        await SeedTransactionAsync(customerId, accountId, statementId, systemId, new DateOnly(2024, 6, 4), "Uncategorised", -40m, 4);

        var includedOnly = await QueryAsync(session, new { filters = new { calculation_scope = "included" }, });
        Assert.Equal(2, Rows(includedOnly).Length);
        Assert.All(Rows(includedOnly), row =>
            Assert.DoesNotContain(row.GetProperty("category").GetProperty("kind").GetString(), new[] { "Transfer", "Excluded" }));

        var excludedOther = await QueryAsync(session, new
        {
            filters = new
            {
                calculation_scope = "included",
                excluded_category_ids = new[] { systemId, expenseId },
            },
        });
        Assert.Empty(Rows(excludedOther));

        var hiddenDiagnosticShape = await QueryAsync(session, new
        {
            filters = new
            {
                visibility = "hidden",
            },
        });
        Assert.Empty(Rows(hiddenDiagnosticShape));

        var allKinds = await QueryAsync(session, new { filters = new { visibility = "all" }, });
        Assert.Equal(4, Rows(allKinds).Length);
    }
}
