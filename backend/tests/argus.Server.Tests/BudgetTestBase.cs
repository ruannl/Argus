using System.Globalization;
using System.Net;
using System.Text.Json;
using argus.Server.Budgets;

namespace argus.Server.Tests;

public abstract class BudgetTestBase(KitFactory factory) : ApiTestBase(factory)
{
    protected const string BudgetsPath = "/v1/finance/budgets";

    protected const string CategoriesPath = "/v1/finance/categories";

    protected async Task<(string Session, Guid CustomerId)> NewCustomerAsync()
    {
        string email = UniqueEmail();
        string session = await RegisterVerifyLoginAsync(email);
        HttpResponseMessage me = await SendAsync(Get("/v1/me", session: session));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        return (session, (await BodyAsync(me)).GetProperty("id").GetGuid());
    }

    protected async Task<JsonElement> ListCategoriesAsync(string session)
    {
        HttpResponseMessage response = await SendAsync(Get(CategoriesPath, session: session));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("categories");
    }

    protected static JsonElement? FindByName(JsonElement collection, string name)
    {
        foreach (JsonElement item in collection.EnumerateArray())
        {
            if (string.Equals(item.GetProperty("display_name").GetString(), name, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return null;
    }

    protected async Task<Guid> CategoryIdAsync(string session, string name)
    {
        JsonElement? found = FindByName(await ListCategoriesAsync(session), name);
        Assert.NotNull(found);

        return found!.Value.GetProperty("id").GetGuid();
    }

    protected async Task<Guid> SystemCategoryIdAsync(string session)
    {
        foreach (JsonElement item in (await ListCategoriesAsync(session)).EnumerateArray())
        {
            if (item.GetProperty("is_system").GetBoolean())
            {
                return item.GetProperty("id").GetGuid();
            }
        }

        throw new InvalidOperationException("system category missing");
    }

    protected async Task<HttpResponseMessage> GetBudgetsAsync(string session) =>
        await SendAsync(Get(BudgetsPath, session: session));

    protected async Task<HttpResponseMessage> PatchBudgetAsync(string session, string body) =>
        await SendAsync(Patch(BudgetsPath, body, session: session));

    protected async Task<HttpResponseMessage> QueryBudgetAsync(string session, object? body = null) =>
        await SendAsync(Post($"{BudgetsPath}/query", body is null ? "{}" : Json(body), session: session));

    protected static HttpRequestMessage WithImpact(HttpRequestMessage request, string? confirmation)
    {
        if (confirmation is not null)
        {
            request.Headers.Add(Brand.BudgetImpactHeader, confirmation);
        }

        return request;
    }

    protected async Task<HttpResponseMessage> ImpactAsync(string session, Guid categoryId) =>
        await SendAsync(Get($"{CategoriesPath}/{categoryId}/budget-impact", session: session));

    protected async Task<JsonElement> ImpactBodyAsync(string session, Guid categoryId)
    {
        HttpResponseMessage response = await ImpactAsync(session, categoryId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await BodyAsync(response);
    }

    protected async Task<string> ImpactConfirmationAsync(string session, Guid categoryId) =>
        (await ImpactBodyAsync(session, categoryId)).GetProperty("confirmation").GetString()!;

    protected async Task<HttpResponseMessage> PatchCategoryAsync(string session,
                                                                 Guid categoryId,
                                                                 object body,
                                                                 string? impact = null) =>
        await SendAsync(WithImpact(
            Patch($"{CategoriesPath}/{categoryId}", Json(body), session: session),
            impact));

    protected async Task<HttpResponseMessage> DeleteCategoryAsync(string session,
                                                                  Guid categoryId,
                                                                  string? impact = null) =>
        await SendAsync(WithImpact(Delete($"{CategoriesPath}/{categoryId}", session: session), impact));

    protected async Task<Guid> CreateAccountAsync(string session, string name)
    {
        HttpResponseMessage response = await SendAsync(Post("/v1/finance/accounts", Json(new { display_name = name }), session: session));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return (await BodyAsync(response)).GetProperty("id").GetGuid();
    }

    protected async Task<Guid> InsertTransactionAsync(Guid customerId,
                                                      Guid accountId,
                                                      Guid categoryId,
                                                      decimal amount = -100.00m,
                                                      bool confirmed = true,
                                                      bool hidden = false,
                                                      DateOnly? date = null,
                                                      DateOnly? statementStart = null,
                                                      DateOnly? statementEnd = null,
                                                      bool hiddenStatement = false)
    {
        Guid statementId = Guid.NewGuid();
        Guid transactionId = Guid.NewGuid();
        string amountText = amount.ToString("0.00", CultureInfo.InvariantCulture);
        DateOnly transactionDay = date ?? DateOnly.FromDateTime(DateTime.UtcNow);
        string transactionDate = transactionDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly coverageStart = statementStart ?? new DateOnly(2026, 1, 1);
        DateOnly coverageEnd = statementEnd ?? new DateOnly(2026, 1, 31);
        string startText = coverageStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string endText = coverageEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, is_hidden, created_at, updated_at
            )
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'budget statement',
                'budget-fingerprint-{statementId}', DATE '{startText}', DATE '{endText}', {hiddenStatement}, NOW(), NOW()
            );
            INSERT INTO transactions (
                id, customer_id, financial_account_id, statement_import_id, transaction_date,
                description, normalized_description, amount, category_id, source_type,
                source_row_number, identity_key, category_confirmed, is_hidden_by_user, created_at, updated_at
            )
            VALUES (
                '{transactionId}', '{customerId}', '{accountId}', '{statementId}', DATE '{transactionDate}',
                'Budget row', 'budget row', {amountText}, '{categoryId}', 'csv',
                1, 'budget-identity-{transactionId}', {confirmed}, {hidden}, NOW(), NOW()
            );
            """);

        return transactionId;
    }

    protected async Task InsertCoverageStatementAsync(Guid customerId,
                                                      Guid accountId,
                                                      DateOnly startDate,
                                                      DateOnly endDate,
                                                      bool isHidden = false)
    {
        Guid statementId = Guid.NewGuid();
        string startText = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string endText = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await ExecuteSqlAsync($"""
            INSERT INTO statement_imports (
                id, customer_id, financial_account_id, source_type, statement_label,
                statement_fingerprint, start_date, end_date, is_hidden, created_at, updated_at
            )
            VALUES (
                '{statementId}', '{customerId}', '{accountId}', 'csv', 'empty coverage statement',
                'coverage-{statementId}', DATE '{startText}', DATE '{endText}', {isHidden}, NOW(), NOW()
            );
            """);
    }

    protected async Task<long> StateRevisionAsync(Guid customerId) =>
        await ScalarAsync($"SELECT COALESCE((SELECT revision FROM budget_plan_state WHERE customer_id = '{customerId}'), 0)");

    protected async Task<long> PlanRowCountAsync(Guid customerId) =>
        await ScalarAsync($"SELECT COUNT(*) FROM category_budget_plans WHERE customer_id = '{customerId}'");

    protected async Task<string?> PlanAmountAsync(Guid customerId, Guid categoryId) =>
        await StringScalarAsync($"SELECT planned_amount::text FROM category_budget_plans WHERE customer_id = '{customerId}' AND category_id = '{categoryId}'");

    protected async Task<long?> PlanChangedRevisionAsync(Guid customerId, Guid categoryId)
    {
        string? value = await StringScalarAsync($"SELECT changed_revision::text FROM category_budget_plans WHERE customer_id = '{customerId}' AND category_id = '{categoryId}'");

        return value is null ? null : long.Parse(value, CultureInfo.InvariantCulture);
    }

    protected async Task<string?> CategoryKindAsync(Guid customerId, Guid categoryId) =>
        await StringScalarAsync($"SELECT kind FROM categories WHERE customer_id = '{customerId}' AND id = '{categoryId}'");

    protected async Task<long> TransactionVersionAsync(Guid transactionId) =>
        await ScalarAsync($"SELECT version FROM transactions WHERE id = '{transactionId}'");

    protected async Task<Guid?> TransactionCategoryAsync(Guid transactionId)
    {
        string? value = await StringScalarAsync($"SELECT category_id::text FROM transactions WHERE id = '{transactionId}'");

        return value is null ? null : Guid.Parse(value);
    }

    protected static string ImpactHeader(Guid categoryId, long? revision) =>
        BudgetJson.Confirmation(categoryId, revision);
}
