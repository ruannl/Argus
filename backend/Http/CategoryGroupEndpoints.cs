using System.Text.Json;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using Npgsql;

namespace argus.Server.Http;

/// <summary>
/// Customer-scoped expense category group transport. The body is bounded and
/// strictly parsed, every write carries the revision the editor presented, and
/// no display name or payload value reaches a URL, audit event or log line.
/// </summary>
public sealed class CategoryGroupApi(FinanceGuard guard, CategoryGroupStore store, ILoggerFactory loggerFactory)
{
    private const int BodyBytes = 16 * 1024;

    private readonly ILogger _audit = loggerFactory.CreateLogger("audit");
    private readonly ILogger _logger = loggerFactory.CreateLogger("finance");

    public void Map(WebApplication app)
    {
        app.MapGet("/v1/finance/category-groups", ListAsync).Observe("category_groups.list");
        app.MapPost("/v1/finance/category-groups", CreateAsync).Observe("category_groups.create");
        app.MapPatch("/v1/finance/category-groups/{id:guid}", RenameAsync).Observe("category_groups.rename");
        app.MapDelete("/v1/finance/category-groups/{id:guid}", DeleteAsync).Observe("category_groups.delete");
        app.MapPatch("/v1/finance/category-groups/memberships/{categoryId:guid}", SetMembershipAsync).Observe("category_groups.set_membership");
        app.MapPost("/v1/finance/category-groups/suggested", ApplySuggestedGroupAsync).Observe("category_groups.apply_suggested");
    }

    private Task<IResult> ListAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            CategoryGroupSnapshot snapshot = await store.ListAsync(authority!, cancellationToken);
            return Snapshot(snapshot);
        }, "category_groups_list");

    private Task<IResult> CreateAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await ReadBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (!TryParseGroupBody(body, requireName: true, out string? expectedRevision, out string? displayName, out _))
            {
                return Errors.InvalidRequest();
            }

            CategoryGroupOutcome outcome = await store.CreateAsync(authority!, displayName, expectedRevision, cancellationToken);
            if (outcome is CategoryGroupOutcome.Success success)
            {
                _audit.LogInformation(
                    "audit.finance_category_group_created customer_id={CustomerId} revision={Revision}",
                    authority!.CustomerId,
                    success.Snapshot.Revision);
                return Snapshot(success.Snapshot, statusCode: 201);
            }

            return OutcomeError(outcome);
        }, "category_groups_create");

    private Task<IResult> RenameAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await ReadBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (!TryParseGroupBody(body, requireName: true, out string? expectedRevision, out string? displayName, out _))
            {
                return Errors.InvalidRequest();
            }

            CategoryGroupOutcome outcome = await store.RenameAsync(authority!, id.Value, displayName, expectedRevision, cancellationToken);
            if (outcome is CategoryGroupOutcome.Success success)
            {
                _audit.LogInformation(
                    "audit.finance_category_group_renamed customer_id={CustomerId} group_id={GroupId} revision={Revision}",
                    authority!.CustomerId,
                    id.Value,
                    success.Snapshot.Revision);
                return Snapshot(success.Snapshot);
            }

            return OutcomeError(outcome);
        }, "category_groups_rename");

    private Task<IResult> DeleteAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            Guid? id = RouteGuid(context, "id");
            if (id is null)
            {
                return Errors.NotFound();
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await ReadBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (!TryParseGroupBody(body, requireName: false, out string? expectedRevision, out _, out _))
            {
                return Errors.InvalidRequest();
            }

            CategoryGroupOutcome outcome = await store.DeleteAsync(authority!, id.Value, expectedRevision, cancellationToken);
            if (outcome is CategoryGroupOutcome.Success success)
            {
                _audit.LogInformation(
                    "audit.finance_category_group_deleted customer_id={CustomerId} group_id={GroupId} revision={Revision}",
                    authority!.CustomerId,
                    id.Value,
                    success.Snapshot.Revision);
                return Snapshot(success.Snapshot);
            }

            return OutcomeError(outcome);
        }, "category_groups_delete");

    private Task<IResult> SetMembershipAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            Guid? categoryId = RouteGuid(context, "categoryId");
            if (categoryId is null)
            {
                return Errors.NotFound();
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await ReadBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (!TryParseMembershipBody(body, out string? expectedRevision, out Guid? groupId, out _))
            {
                return Errors.InvalidRequest();
            }

            CategoryGroupOutcome outcome = await store.SetMembershipAsync(
                authority!,
                categoryId.Value,
                groupId,
                expectedRevision,
                cancellationToken);
            if (outcome is CategoryGroupOutcome.Success success)
            {
                _audit.LogInformation(
                    "audit.finance_category_group_membership_changed customer_id={CustomerId} category_id={CategoryId} group_id={GroupId} revision={Revision}",
                    authority!.CustomerId,
                    categoryId.Value,
                    groupId,
                    success.Snapshot.Revision);
                return Snapshot(success.Snapshot);
            }

            return OutcomeError(outcome);
        }, "category_groups_membership");

    private Task<IResult> ApplySuggestedGroupAsync(HttpContext context, CancellationToken cancellationToken) =>
        GuardedAsync(context, async () =>
        {
            var (authority, failure) = await guard.AuthenticateAsync(context, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }
            if (RequestInput.HasQuery(context.Request))
            {
                return Errors.InvalidRequest();
            }

            (byte[]? body, bool tooLarge) = await ReadBodyAsync(context.Request, cancellationToken);
            if (tooLarge)
            {
                return Errors.RequestTooLarge();
            }
            if (!TryParseGroupBody(body, requireName: true, out string? expectedRevision, out string? displayName, out _))
            {
                return Errors.InvalidRequest();
            }

            CategoryGroupOutcome outcome = await store.ApplySuggestedGroupAsync(
                authority!,
                displayName,
                expectedRevision,
                cancellationToken);
            if (outcome is CategoryGroupOutcome.Success success)
            {
                _audit.LogInformation(
                    "audit.finance_category_groups_suggested_applied customer_id={CustomerId} revision={Revision}",
                    authority!.CustomerId,
                    success.Snapshot.Revision);
                return Snapshot(success.Snapshot);
            }

            return OutcomeError(outcome);
        }, "category_groups_apply_suggested");

    private static IResult OutcomeError(CategoryGroupOutcome outcome) => outcome switch
    {
        CategoryGroupOutcome.InvalidRequest => Errors.InvalidRequest(),
        CategoryGroupOutcome.NotFound => Errors.NotFound(),
        CategoryGroupOutcome.StaleRevision => GroupError("category_group_version_conflict", statusCode: 409),
        CategoryGroupOutcome.DuplicateName => GroupError("duplicate_group_name", statusCode: 409),
        CategoryGroupOutcome.CategoryIneligible => GroupError("category_group_category_ineligible", statusCode: 409),
        _ => Errors.Internal(),
    };

    private static IResult GroupError(string code, int statusCode) =>
        Results.Json(new { error = code }, statusCode: statusCode);

    private static IResult Snapshot(CategoryGroupSnapshot snapshot, int statusCode = 200) =>
        Results.Json(new
        {
            revision = snapshot.Revision,
            groups = snapshot.Groups
                .Select(group => new { id = group.Id, display_name = group.DisplayName })
                .ToArray(),
            categories = snapshot.Categories
                .Select(category => new
                {
                    id = category.Id,
                    display_name = category.DisplayName,
                    is_archived = category.IsArchived,
                    group_id = category.GroupId,
                })
                .ToArray(),
            suggested_groups = snapshot.SuggestedGroups
                .Select(group => new
                {
                    display_name = group.DisplayName,
                    already_exists = group.AlreadyExists,
                    categories = group.Categories.ToArray(),
                })
                .ToArray(),
        }, statusCode: statusCode);

    private static async Task<(byte[]? Body, bool TooLarge)> ReadBodyAsync(HttpRequest request,
                                                                           CancellationToken cancellationToken)
    {
        if (request.ContentLength is > BodyBytes)
        {
            return (null, true);
        }

        using var output = new MemoryStream();
        byte[] buffer = new byte[8 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > BodyBytes)
            {
                return (null, true);
            }

            output.Write(buffer, 0, read);
        }

        return output.Length == 0 ? (null, false) : (output.ToArray(), false);
    }

    private static bool TryParseGroupBody(ReadOnlySpan<byte> body,
                                          bool requireName,
                                          out string? expectedRevision,
                                          out string? displayName,
                                          out bool unknownField)
    {
        expectedRevision = null;
        displayName = null;
        unknownField = false;
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool revisionSeen = false;
            bool nameSeen = false;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "expected_revision":
                        if (revisionSeen || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        revisionSeen = true;
                        expectedRevision = property.Value.GetString();
                        break;
                    case "display_name":
                        if (nameSeen || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        nameSeen = true;
                        displayName = property.Value.GetString();
                        break;
                    default:
                        unknownField = true;
                        return false;
                }
            }

            if (!revisionSeen || !CategoryGroupStore.TryParseRevision(expectedRevision, out _))
            {
                return false;
            }

            return requireName ? nameSeen : !nameSeen;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // A well-formed JSON string can still contain an invalid Unicode
            // escape; decoding it fails here rather than at parse time. Treat
            // it as malformed input without logging the rejected code unit.
            return false;
        }
    }

    private static bool TryParseMembershipBody(ReadOnlySpan<byte> body,
                                               out string? expectedRevision,
                                               out Guid? groupId,
                                               out bool unknownField)
    {
        expectedRevision = null;
        groupId = null;
        unknownField = false;
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(body.ToArray());
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool revisionSeen = false;
            bool groupSeen = false;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "expected_revision":
                        if (revisionSeen || property.Value.ValueKind != JsonValueKind.String)
                        {
                            return false;
                        }
                        revisionSeen = true;
                        expectedRevision = property.Value.GetString();
                        break;
                    case "group_id":
                        if (groupSeen)
                        {
                            return false;
                        }
                        groupSeen = true;
                        if (property.Value.ValueKind == JsonValueKind.Null)
                        {
                            groupId = null;
                        }
                        else if (property.Value.ValueKind == JsonValueKind.String &&
                                 Guid.TryParseExact(property.Value.GetString(), "D", out Guid parsed) &&
                                 parsed != Guid.Empty)
                        {
                            groupId = parsed;
                        }
                        else
                        {
                            return false;
                        }
                        break;
                    default:
                        unknownField = true;
                        return false;
                }
            }

            return revisionSeen &&
                   groupSeen &&
                   CategoryGroupStore.TryParseRevision(expectedRevision, out _);
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            // See TryParseGroupBody: an invalid Unicode escape is a malformed
            // request, not an internal failure.
            return false;
        }
    }

    private static Guid? RouteGuid(HttpContext context, string name) =>
        context.Request.RouteValues.TryGetValue(name, out object? value) &&
        Guid.TryParse(value?.ToString(), out Guid id) &&
        id != Guid.Empty
            ? id
            : null;

    private async Task<IResult> GuardedAsync(HttpContext context, Func<Task<IResult>> action, string operation)
    {
        try
        {
            return await action();
        }
        catch (FinanceAuthorityException)
        {
            return Errors.Unauthorized();
        }
        catch (PostgresException exception) when (IsRetryable(exception))
        {
            _logger.LogWarning("finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}", operation, "postgres_retryable", exception.SqlState);
            return GroupError("category_group_busy", statusCode: 409);
        }
        catch (PostgresException exception)
        {
            _logger.LogError("finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}", operation, "postgres", exception.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception) when (PersistenceErrors.FindPostgresException(exception) is { } postgres)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            _logger.LogError("finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}", operation, "postgres", postgres.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            _logger.LogError(exception, "finance_operation_failed operation={Operation} error_class={ErrorClass}", operation, exception.GetType().Name);
            return Errors.Internal();
        }
    }

    private static bool IsRetryable(PostgresException exception) =>
        exception.SqlState is
            PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.DeadlockDetected or
            PostgresErrorCodes.LockNotAvailable or
            PostgresErrorCodes.QueryCanceled;
}
