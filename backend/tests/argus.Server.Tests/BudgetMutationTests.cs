using System.Net;

namespace argus.Server.Tests;

public sealed class BudgetMutationTests(KitFactory factory) : BudgetTestBase(factory)
{
    [Fact]
    public async Task ConcurrentSavesHaveOneWinner()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        string first = Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "1000.00" } },
        });
        string second = Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "2000.00" } },
        });

        HttpResponseMessage[] responses = await Task.WhenAll(
            PatchBudgetAsync(session, first),
            PatchBudgetAsync(session, second));

        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        HttpResponseMessage conflict = responses.Single(response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal("budget_version_conflict", await ErrorKindAsync(conflict));
        Assert.Equal(1L, await StateRevisionAsync(customerId));
        Assert.Equal(1L, await PlanRowCountAsync(customerId));
        string? amount = await PlanAmountAsync(customerId, groceries);
        Assert.NotNull(amount);
        Assert.Contains(amount, new[] { "1000.00", "2000.00" });
        Assert.Equal(1L, await PlanChangedRevisionAsync(customerId, groceries));
    }

    [Fact]
    public async Task SuccessfulSaveAuditsWithoutAmountAndNoOpDoesNot()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");

        Factory.LogCapture.Clear();
        HttpResponseMessage saved = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        string logs = string.Join('\n', Factory.LogCapture.Snapshot());
        Assert.Contains("audit.finance_budget_plan_saved", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("5000.00", logs, StringComparison.Ordinal);

        Factory.LogCapture.Clear();
        HttpResponseMessage noOp = await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }));
        Assert.Equal(HttpStatusCode.OK, noOp.StatusCode);
        Assert.DoesNotContain("audit.finance_budget_plan_saved", string.Join('\n', Factory.LogCapture.Snapshot()), StringComparison.Ordinal);
        Assert.Equal(1L, await StateRevisionAsync(customerId));
    }

    [Fact]
    public async Task BudgetRoutesRequireTrustedCallerAndSession()
    {
        var (session, _) = await NewCustomerAsync();

        HttpResponseMessage badOrigin = await SendAsync(Get(BudgetsPath, session: session, origin: "https://evil.test"));
        Assert.Equal(HttpStatusCode.Forbidden, badOrigin.StatusCode);
        Assert.Equal(string.Empty, await badOrigin.Content.ReadAsStringAsync());

        HttpResponseMessage badSecret = await SendAsync(Get(BudgetsPath, secret: "wrong", session: session));
        Assert.Equal(HttpStatusCode.Unauthorized, badSecret.StatusCode);
        Assert.Equal("unauthorized", await ErrorKindAsync(badSecret));

        HttpResponseMessage noSession = await SendAsync(Get(BudgetsPath));
        Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);

        HttpResponseMessage patchBadSecret = await SendAsync(Patch(BudgetsPath, "{}", secret: "wrong", session: session));
        Assert.Equal(HttpStatusCode.Unauthorized, patchBadSecret.StatusCode);

        HttpResponseMessage impactBadOrigin = await SendAsync(Get($"{CategoriesPath}/{Guid.NewGuid()}/budget-impact", session: session, origin: "https://evil.test"));
        Assert.Equal(HttpStatusCode.Forbidden, impactBadOrigin.StatusCode);
    }

    [Fact]
    public async Task CategoryChangeAndPlanSaveStayCoherent()
    {
        var (session, customerId) = await NewCustomerAsync();
        Guid groceries = await CategoryIdAsync(session, "Groceries");
        Assert.Equal(HttpStatusCode.OK, (await PatchBudgetAsync(session, Json(new
        {
            expected_revision = "0",
            changes = new[] { new { category_id = groceries, planned_amount = "5000.00" } },
        }))).StatusCode);
        string confirmation = await ImpactConfirmationAsync(session, groceries);

        Task<HttpResponseMessage> kindChange = PatchCategoryAsync(session, groceries,
            new { display_name = "Groceries", kind = "Income", confirm_kind_change = true }, confirmation);
        Task<HttpResponseMessage> planSave = PatchBudgetAsync(session, Json(new
        {
            expected_revision = "1",
            changes = new[] { new { category_id = groceries, planned_amount = "6000.00" } },
        }));

        HttpResponseMessage[] responses = await Task.WhenAll(kindChange, planSave);
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));

        string? kind = await CategoryKindAsync(customerId, groceries);
        if (kind == "Income")
        {
            Assert.Equal(0L, await PlanRowCountAsync(customerId));
            Assert.Equal(2L, await StateRevisionAsync(customerId));
        }
        else
        {
            Assert.Equal("Expense", kind);
            Assert.Equal("6000.00", await PlanAmountAsync(customerId, groceries));
            Assert.Equal(2L, await StateRevisionAsync(customerId));
        }
    }
}
