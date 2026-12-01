using System.Net;
using System.Text.Json;

namespace argus.Server.Tests;

public sealed class BudgetCategoryContractTests(KitFactory factory) : BudgetTestBase(factory)
{
    private async Task SetPlanAsync(string session, Guid categoryId, string amount, string expectedRevision)
    {
        HttpResponseMessage response = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = expectedRevision,
            changes = new[] { new { category_id = categoryId, planned_amount = amount } },
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ImpactShowsTheOwnedCategoryAndCurrentConfirmation()
    {
        var (session, _) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        JsonElement empty = await ImpactBodyAsync(session, groceries);
        Assert.Equal(groceries, empty.GetProperty("category").GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("planned_amount").ValueKind);
        Assert.Equal($"{groceries:D}:none", empty.GetProperty("confirmation").GetString());

        await SetPlanAsync(session, groceries, "5000.00", "0");

        JsonElement planned = await ImpactBodyAsync(session, groceries);
        Assert.Equal("5000.00", planned.GetProperty("planned_amount").GetString());
        Assert.Equal($"{groceries:D}:1", planned.GetProperty("confirmation").GetString());

        Guid system = await SystemCategoryIdAsync(session);
        HttpResponseMessage systemResponse = await ImpactAsync(session, system);
        Assert.Equal(HttpStatusCode.BadRequest, systemResponse.StatusCode);
        Assert.Equal("system_category_immutable", await ErrorKindAsync(systemResponse));

        HttpResponseMessage unknown = await ImpactAsync(session, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        HttpResponseMessage query = await SendAsync(Get($"{CategoriesPath}/{groceries}/budget-impact?extra=1", session: session));
        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
    }

    [Fact]
    public async Task KindChangeRequiresTheDisclosedAmountAndRemovesIt()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        await SetPlanAsync(session, groceries, "5000.00", "0");
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        HttpResponseMessage missing = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true });
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("budget_impact_confirmation_required", await ErrorKindAsync(missing));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, groceries));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));

        HttpResponseMessage wrong = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true },
            ImpactHeader(groceries, 999));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(wrong));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));

        HttpResponseMessage removed = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true },
            confirmation);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        JsonElement body = await BodyAsync(removed);
        Assert.Equal("5000.00", body.GetProperty("removed_planned_amount").GetString());
        Assert.Equal("Income", body.GetProperty("kind").GetString());
        Assert.Null(await PlanAmountAsync(customerId, groceries));
        Assert.Equal(2L, await StateRevisionAsync(customerId));

        HttpResponseMessage back = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Expense", confirm_kind_change = true });
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.Null(await PlanAmountAsync(customerId, groceries));
        Assert.Equal(2L, await StateRevisionAsync(customerId));

        HttpResponseMessage staleDraft = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "1000.00" } },
        }));
        Assert.Equal(HttpStatusCode.Conflict, staleDraft.StatusCode);
        Assert.Equal("budget_version_conflict", await ErrorKindAsync(staleDraft));
    }

    [Fact]
    public async Task RenameArchiveAndRestoreKeepThePlan()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        await SetPlanAsync(session, groceries, "5000.00", "0");
        string staleConfirmation = await ImpactConfirmationAsync(session, groceries);

        HttpResponseMessage rename = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Expense" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await BodyAsync(rename)).GetProperty("removed_planned_amount").ValueKind);
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(1L, await StateRevisionAsync(customerId));

        HttpResponseMessage headerOnRename = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries and food", kind = "Expense" }, staleConfirmation);
        Assert.Equal(HttpStatusCode.Conflict, headerOnRename.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(headerOnRename));

        HttpResponseMessage archived = await SendAsync(Post($"{CategoriesPath}/{groceries}/archive", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(1L, await StateRevisionAsync(customerId));

        HttpResponseMessage budgets = await GetBudgetsAsync(session);
        JsonElement row = FindRow(await BodyAsync(budgets), groceries);
        Assert.True(row.GetProperty("is_archived").GetBoolean());
        Assert.Equal("5000.00", row.GetProperty("planned_amount").GetString());

        HttpResponseMessage restored = await SendAsync(Post($"{CategoriesPath}/{groceries}/restore", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));
        Assert.Equal(1L, await StateRevisionAsync(customerId));
    }

    [Fact]
    public async Task DeleteRequiresTheAmountAndReassignsTransactions()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Guid account = await CreateAccountAsync(session, "Cheque");
        Guid transaction = await InsertTransactionAsync(customerId, account, groceries);
        Guid system = await SystemCategoryIdAsync(session);
        await SetPlanAsync(session, groceries, "5000.00", "0");
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        HttpResponseMessage missing = await DeleteCategoryAsync(session, groceries);
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("budget_impact_confirmation_required", await ErrorKindAsync(missing));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, groceries));

        HttpResponseMessage wrong = await DeleteCategoryAsync(session, groceries, ImpactHeader(groceries, 999));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(wrong));

        HttpResponseMessage deleted = await DeleteCategoryAsync(session, groceries, confirmation);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        JsonElement body = await BodyAsync(deleted);
        Assert.Equal("5000.00", body.GetProperty("removed_planned_amount").GetString());
        Assert.Equal(1L, body.GetProperty("reassigned_transaction_count").GetInt64());
        Assert.Equal(system, body.GetProperty("uncategorised_category_id").GetGuid());
        Assert.Null(await PlanAmountAsync(customerId, groceries));
        Assert.Equal(2L, await StateRevisionAsync(customerId));
        Assert.Equal(system, await TransactionCategoryAsync(transaction));
        Assert.Equal(2L, await TransactionVersionAsync(transaction));
        Assert.Null(await CategoryKindAsync(customerId, groceries));

        Guid travel = await CategoryIdAsync(session, "Travel");
        HttpResponseMessage noPlan = await DeleteCategoryAsync(session, travel, ImpactHeader(travel, null));
        Assert.Equal(HttpStatusCode.OK, noPlan.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await BodyAsync(noPlan)).GetProperty("removed_planned_amount").ValueKind);
    }

    [Fact]
    public async Task ChangedOrClearedAmountInvalidatesTheConfirmation()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        await SetPlanAsync(session, groceries, "5000.00", "0");
        string first = await ImpactConfirmationAsync(session, groceries);

        await SetPlanAsync(session, groceries, "6000.00", "1");
        HttpResponseMessage changedBack = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, first);
        Assert.Equal(HttpStatusCode.Conflict, changedBack.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(changedBack));

        await SetPlanAsync(session, groceries, "5000.00", "2");
        HttpResponseMessage changedBackAgain = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, first);
        Assert.Equal(HttpStatusCode.Conflict, changedBackAgain.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(changedBackAgain));

        HttpResponseMessage cleared = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "3",
            changes = new[] { new { category_id = groceries, planned_amount = (string?)null } },
        }));
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        string current = await ImpactConfirmationAsync(session, groceries);
        Assert.Equal($"{groceries:D}:none", current);

        HttpResponseMessage clearedOldHeader = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, first);
        Assert.Equal(HttpStatusCode.Conflict, clearedOldHeader.StatusCode);
        Assert.Equal("budget_impact_changed", await ErrorKindAsync(clearedOldHeader));

        await SetPlanAsync(session, groceries, "7000.00", "4");
        string currentAmount = await ImpactConfirmationAsync(session, groceries);
        HttpResponseMessage removed = await PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, currentAmount);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Equal("7000.00", (await BodyAsync(removed)).GetProperty("removed_planned_amount").GetString());
    }

    [Fact]
    public async Task FailedCategoryMutationRollsBackThePlanRemoval()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid alpha = await CategoryIdAsync(session, "Groceries");
        HttpResponseMessage betaResponse = await SendAsync(Post(CategoriesPath, Json(new { display_name = "Beta", kind = "Expense" }), session: session));
        Assert.Equal(HttpStatusCode.Created, betaResponse.StatusCode);
        await SetPlanAsync(session, alpha, "5000.00", "0");
        string confirmation = await ImpactConfirmationAsync(session, alpha);

        HttpResponseMessage duplicate = await PatchCategoryAsync(session, alpha,
            new { display_name = "Beta", kind = "Income", confirm_kind_change = true }, confirmation);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("duplicate_name", await ErrorKindAsync(duplicate));
        Assert.Equal("5000.00", await PlanAmountAsync(customerId, alpha));
        Assert.Equal(1L, await StateRevisionAsync(customerId));
        Assert.Equal("Expense", await CategoryKindAsync(customerId, alpha));
    }

    private static JsonElement FindRow(JsonElement body, Guid categoryId)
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
