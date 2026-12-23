using argus.Server.Budgets;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using argus.Server.Reporting;
using argus.Server.Security;
using Npgsql;

namespace argus.Server.Http;

/// <summary>
/// The standing category plan and its category impact preview. Every route
/// proves the trusted caller and the acting user through FinanceGuard, then
/// applies the customer scope in the store.
/// </summary>
public sealed class BudgetApi(FinanceGuard guard,
                              BudgetStore budgetStore,
                              ReportStore reportStore,
                              RateLimiter rateLimiter,
                              ILoggerFactory loggerFactory)
{
    private readonly ILogger _audit = loggerFactory.CreateLogger("audit");
    private readonly ILogger _logger = loggerFactory.CreateLogger("finance");

    public void Map(WebApplication app)
    {
        app.MapGet("/v1/finance/budgets", GetBudgetAsync).Observe("budgets.current");
        app.MapPatch("/v1/finance/budgets", PatchBudgetAsync).Observe("budgets.update");
        app.MapPost("/v1/finance/budgets/query", QueryBudgetAsync).Observe("budgets.query");
        app.MapGet("/v1/finance/categories/{id:guid}/budget-impact", GetImpactAsync).Observe("budgets.category_impact");
    }

    private Task<(FinanceAuthority? Authority, IResult? Failure)> AuthenticateAsync(HttpContext context,
                                                                                    CancellationToken cancellationToken) =>
        guard.AuthenticateAsync(context, cancellationToken);

    private Task<IResult> GetBudgetAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, () => FinanceGuard.ReadWithRetryAsync(async () =>
        {
            var (authority, failure) = await AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            if (RequestInput.HasQuery(context.Request) || RequestInput.HasBody(context.Request))
            {
                return Errors.InvalidRequest();
            }

            BudgetSnapshot snapshot = await budgetStore.GetSnapshotAsync(authority!, cancellationToken);
            return Results.Json(snapshot);
        }, "budgets_get", _logger, cancellationToken), "budgets_get");

    private Task<IResult> PatchBudgetAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await BudgetJson.ReadBoundedBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (body is null || body.Length == 0 || !BudgetJson.TryParsePatch(body, out BudgetPatchRequest? request, out _))
            {
                return Errors.InvalidRequest();
            }

            BudgetPatchResult result = await budgetStore.SaveAsync(authority!, request!, cancellationToken);
            if (result.ChangedCount + result.ClearedCount > 0)
            {
                _audit.LogInformation(
                    "audit.finance_budget_plan_saved customer_id={CustomerId} changed_count={ChangedCount} cleared_count={ClearedCount}",
                    authority!.CustomerId,
                    result.ChangedCount,
                    result.ClearedCount);
            }

            return Results.Json(result.Snapshot);
        }, "budgets_patch");

    private Task<IResult> QueryBudgetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        context.Request.EnableBuffering();
        return GuardedAsync(context, () => FinanceGuard.ReadWithRetryAsync(async () =>
        {
            var (authority, failure) = await AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            if (!rateLimiter.CheckBudgetRead(authority!.CustomerId))
            {
                return Errors.RateLimited();
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            context.Request.Body.Position = 0;
            (byte[]? body, bool tooLarge) = await BudgetJson.ReadBoundedBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (body is null || body.Length == 0 || !BudgetJson.TryParseQuery(body, out BudgetQueryRequest? request, out _))
            {
                return Errors.InvalidRequest();
            }

            BudgetReportResponse response = await reportStore.BudgetQueryAsync(authority, request!, cancellationToken);
            return Results.Json(response);
        }, "budgets_query", _logger, cancellationToken), "budgets_query");
    }

    private Task<IResult> GetImpactAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, () => FinanceGuard.ReadWithRetryAsync(async () =>
        {
            var (authority, failure) = await AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context);
            if (id is null || RequestInput.HasQuery(context.Request) || RequestInput.HasBody(context.Request))
            {
                return Errors.InvalidRequest();
            }

            BudgetImpactOutcome outcome = await budgetStore.GetCategoryImpactAsync(authority!, id.Value, cancellationToken);
            return outcome switch
            {
                BudgetImpactOutcome.Success success => Results.Json(new
                {
                    category = FinanceCategoryResponse.From(success.Category),
                    planned_amount = success.PlannedAmount is { } amount ? BudgetMoney.Format(amount) : null,
                    confirmation = success.Confirmation,
                }),
                BudgetImpactOutcome.SystemCategoryImmutable => Errors.SystemCategoryImmutable(),
                BudgetImpactOutcome.NotFound => Errors.NotFound(),
                _ => Errors.Internal(),
            };
        }, "categories_budget_impact", _logger, cancellationToken), "categories_budget_impact");

    private async Task<IResult> GuardedAsync(HttpContext context, Func<Task<IResult>> action, string operation)
    {
        try
        {
            return await action();
        }
        catch (BudgetStoreException exception)
        {
            return BudgetError(exception.Code);
        }
        catch (ReportStoreException exception) when (exception.Code == ReportErrorCodes.NotFound)
        {
            return Errors.NotFound();
        }
        catch (ReportStoreException exception) when (exception.Code == ReportErrorCodes.InvalidRequest)
        {
            return Errors.InvalidRequest();
        }
        catch (ReportStoreException exception) when (exception.Code == ReportErrorCodes.ReportBusy)
        {
            return BudgetError(BudgetErrorCodes.Busy);
        }
        catch (ReportStoreException)
        {
            return Errors.Internal();
        }
        catch (FinanceAuthorityException)
        {
            return Errors.Unauthorized();
        }
        catch (PostgresException exception) when (IsRetryable(exception))
        {
            _logger.LogWarning(
                "finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}",
                operation,
                "postgres_retryable",
                exception.SqlState);
            return BudgetError(BudgetErrorCodes.Busy);
        }
        catch (PostgresException exception)
        {
            _logger.LogError(
                "finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}",
                operation,
                "postgres",
                exception.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception) when (PersistenceErrors.FindPostgresException(exception) is { } postgres)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            if (PersistenceErrors.IsRetryable(exception))
            {
                _logger.LogWarning(
                    "finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}",
                    operation,
                    "postgres_retryable",
                    postgres.SqlState);
                return BudgetError(BudgetErrorCodes.Busy);
            }

            _logger.LogError(
                "finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}",
                operation,
                "postgres",
                postgres.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            _logger.LogError(
                "finance_operation_failed operation={Operation} error_class={ErrorClass}",
                operation,
                exception.GetType().Name);
            return Errors.Internal();
        }
    }

    private static Guid? RouteGuid(HttpContext context)
    {
        if (!context.Request.RouteValues.TryGetValue("id", out object? value) ||
            !Guid.TryParse(value?.ToString(), out Guid id) ||
            id == Guid.Empty)
        {
            return null;
        }

        return id;
    }

    private static bool IsRetryable(PostgresException exception) =>
        exception.SqlState is
            PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.DeadlockDetected or
            PostgresErrorCodes.LockNotAvailable or
            PostgresErrorCodes.QueryCanceled;

    private static IResult BudgetError(string code) =>
        Results.Json(new { error = code }, statusCode: BudgetErrorCodes.StatusFor(code));
}
