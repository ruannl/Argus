using System.Text;
using argus.Server.Data;
using argus.Server.Goals;
using argus.Server.OperationalHealth;
using Npgsql;

namespace argus.Server.Http;

/// <summary>
/// Guarded customer-confirmed savings-goal and movement-ledger transport.
/// Bodies are measured even without Content-Length, unknown/duplicate members
/// are refused before a store call, responses are never cached and private
/// values never enter a URL or a log payload.
/// </summary>
public sealed class GoalApi(FinanceGuard guard, GoalStore store, ILoggerFactory loggerFactory)
{
    private readonly ILogger _audit = loggerFactory.CreateLogger("audit");
    private readonly ILogger _logger = loggerFactory.CreateLogger("finance");

    public void Map(WebApplication app)
    {
        app.MapGet("/v1/finance/goals", ListAsync).Observe("goals.list");
        app.MapGet("/v1/finance/goals/{id:guid}", GetAsync).Observe("goals.current");
        app.MapPost("/v1/finance/goals", CreateAsync).Observe("goals.create");
        app.MapPatch("/v1/finance/goals/{id:guid}", UpdateAsync).Observe("goals.update");
        app.MapPost("/v1/finance/goals/{id:guid}/archive", ArchiveAsync).Observe("goals.archive");
        app.MapPost("/v1/finance/goals/{id:guid}/restore", RestoreAsync).Observe("goals.restore");
        app.MapGet("/v1/finance/goals/{id:guid}/entries", ListEntriesAsync).Observe("goals.list_entries");
        app.MapPost("/v1/finance/goals/{id:guid}/entries", AppendEntryAsync).Observe("goals.append_entry");
        app.MapPost("/v1/finance/goals/{id:guid}/entries/{entryId:guid}/reverse", ReverseEntryAsync).Observe("goals.reverse_entry");
    }

    private Task<IResult> ListAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            (string status, string? cursor)? query = ReadListQuery(context);
            if (query is null)
            {
                return Errors.InvalidRequest();
            }

            GoalListResponse result = await store.ListAsync(authority!, query.Value.status, query.Value.cursor, cancellationToken);
            return Results.Json(result);
        }, "goals_list");

    private Task<IResult> GetAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }

            return Results.Json(await store.GetAsync(authority!, id.Value, cancellationToken));
        }, "goals_detail");

    private Task<IResult> ListEntriesAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }

            string? cursor = null;
            foreach (string key in context.Request.Query.Keys)
            {
                if (!string.Equals(key, "cursor", StringComparison.Ordinal) ||
                    context.Request.Query[key].Count != 1)
                {
                    return Errors.InvalidRequest();
                }
            }
            if (context.Request.Query.TryGetValue("cursor", out var cursorValues))
            {
                cursor = cursorValues.SingleOrDefault();
                if (string.IsNullOrEmpty(cursor))
                {
                    return Errors.InvalidRequest();
                }
            }

            GoalEntryListResponse result = await store.ListEntriesAsync(authority!, id.Value, cursor, cancellationToken);
            return Results.Json(result);
        }, "goal_entries_list");

    private Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            (string? body, IResult? bodyFailure) = await ReadBodyAsync(context.Request, cancellationToken);
            if (bodyFailure is not null)
            {
                return bodyFailure;
            }
            if (!GoalRequestParser.TryParseCreate(body, out GoalCreateRequest? request))
            {
                return Errors.InvalidRequest();
            }

            GoalView result = await store.CreateAsync(authority!, request!, cancellationToken);
            _audit.LogInformation(
                "audit.goal_created customer_id={CustomerId} goal_id={GoalId}",
                authority!.CustomerId,
                result.Id);

            return Results.Json(result, statusCode: 201);
        }, "goals_create");

    private Task<IResult> UpdateAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }

            (string? body, IResult? bodyFailure) = await ReadBodyAsync(context.Request, cancellationToken);
            if (bodyFailure is not null)
            {
                return bodyFailure;
            }
            if (!GoalRequestParser.TryParseUpdate(body, out GoalUpdateRequest? request))
            {
                return Errors.InvalidRequest();
            }

            GoalView result = await store.UpdateAsync(authority!, id.Value, request!, cancellationToken);
            _audit.LogInformation(
                "audit.goal_updated customer_id={CustomerId} goal_id={GoalId}",
                authority!.CustomerId,
                result.Id);

            return Results.Json(result);
        }, "goals_update");

    private Task<IResult> ArchiveAsync(HttpContext context, CancellationToken cancellationToken) =>
        LifecycleAsync(context, archived: true, cancellationToken);

    private Task<IResult> RestoreAsync(HttpContext context, CancellationToken cancellationToken) =>
        LifecycleAsync(context, archived: false, cancellationToken);

    private Task<IResult> LifecycleAsync(HttpContext context, bool archived, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }

            (string? body, IResult? bodyFailure) = await ReadBodyAsync(context.Request, cancellationToken);
            if (bodyFailure is not null)
            {
                return bodyFailure;
            }
            if (!GoalRequestParser.TryParseLifecycle(body, out GoalLifecycleRequest? request))
            {
                return Errors.InvalidRequest();
            }

            GoalView result = await store.SetArchivedAsync(
                authority!, id.Value, archived, request!.ExpectedVersion, cancellationToken);
            _audit.LogInformation(
                archived ? "audit.goal_archived customer_id={CustomerId} goal_id={GoalId}" : "audit.goal_restored customer_id={CustomerId} goal_id={GoalId}",
                authority!.CustomerId,
                result.Id);

            return Results.Json(result);
        }, archived ? "goals_archive" : "goals_restore");

    private Task<IResult> AppendEntryAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }

            (string? body, IResult? bodyFailure) = await ReadBodyAsync(context.Request, cancellationToken);
            if (bodyFailure is not null)
            {
                return bodyFailure;
            }
            if (!GoalRequestParser.TryParseEntry(body, out GoalEntryCreateRequest? request))
            {
                return Errors.InvalidRequest();
            }

            GoalEntryCommandResponse result = await store.AppendEntryAsync(authority!, id.Value, request!, cancellationToken);
            _audit.LogInformation(
                "audit.goal_entry_recorded customer_id={CustomerId} goal_id={GoalId} entry_id={EntryId} kind={Kind}",
                authority!.CustomerId,
                result.Goal.Id,
                result.Entry.Id,
                result.Entry.Kind);

            return Results.Json(result, statusCode: 201);
        }, "goal_entries_append");

    private Task<IResult> ReverseEntryAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            (FinanceAuthority? authority, IResult? failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            Guid? id = RouteGuid(context, "id");
            Guid? entryId = RouteGuid(context, "entryId");
            if (id is null || entryId is null)
            {
                return Errors.NotFound();
            }

            (string? body, IResult? bodyFailure) = await ReadBodyAsync(context.Request, cancellationToken);
            if (bodyFailure is not null)
            {
                return bodyFailure;
            }
            if (!GoalRequestParser.TryParseReverse(body, out GoalReverseRequest? request))
            {
                return Errors.InvalidRequest();
            }

            GoalEntryCommandResponse result = await store.ReverseEntryAsync(
                authority!, id.Value, entryId.Value, request!, cancellationToken);
            _audit.LogInformation(
                "audit.goal_entry_reversed customer_id={CustomerId} goal_id={GoalId} entry_id={EntryId}",
                authority!.CustomerId,
                result.Goal.Id,
                result.Entry.Id);

            return Results.Json(result, statusCode: 201);
        }, "goal_entries_reverse");

    private static (string status, string? cursor)? ReadListQuery(HttpContext context)
    {
        string status = "active";
        string? cursor = null;
        foreach (string key in context.Request.Query.Keys)
        {
            if (key is not ("status" or "cursor") || context.Request.Query[key].Count != 1)
            {
                return null;
            }
        }

        if (context.Request.Query.TryGetValue("status", out var statusValues))
        {
            status = statusValues.SingleOrDefault() ?? string.Empty;
            if (status is not ("active" or "archived"))
            {
                return null;
            }
        }
        if (context.Request.Query.TryGetValue("cursor", out var cursorValues))
        {
            cursor = cursorValues.SingleOrDefault();
            if (string.IsNullOrEmpty(cursor))
            {
                return null;
            }
        }

        return (status, cursor);
    }

    private async Task<IResult> GuardedAsync(HttpContext context, Func<Task<IResult>> action, string operation)
    {
        try
        {
            return await action();
        }
        catch (GoalStoreException exception)
        {
            return GoalError(exception.Code);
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
            return GoalError(GoalErrorCodes.GoalBusy);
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
            _logger.LogError(exception, "finance_operation_failed operation={Operation} error_class={ErrorClass}", operation, exception.GetType().Name);
            return Errors.Internal();
        }
    }

    private static async Task<(string? Body, IResult? Failure)> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > GoalLimits.BodyBytes)
        {
            return (null, GoalError(GoalErrorCodes.RequestTooLarge));
        }

        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > GoalLimits.BodyBytes)
            {
                return (null, GoalError(GoalErrorCodes.RequestTooLarge));
            }

            output.Write(buffer, 0, read);
        }

        if (output.Length == 0)
        {
            return (null, Errors.InvalidRequest());
        }

        return (Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length), null);
    }

    private static Guid? RouteGuid(HttpContext context, string name)
    {
        if (!context.Request.RouteValues.TryGetValue(name, out object? value) ||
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

    private static IResult GoalError(string code) =>
        Results.Json(new { error = code }, statusCode: GoalErrorCodes.StatusFor(code));
}
