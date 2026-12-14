using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using argus.Server.Security;

namespace argus.Server.Http;

internal static class OperationalHealthReadEndpoints
{
    internal static async Task<IResult> ReadAsync(HttpContext context,
                                                  AppSettings settings,
                                                  Store accounts,
                                                  CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (!Trust.OriginValid(context, settings))
        {
            return Errors.OriginRejected();
        }

        if (!Trust.ApplicationSecretValid(context, settings) || Trust.SessionToken(context) is not { } session)
        {
            return Errors.Unauthorized();
        }

        string hash = Tokens.HashToken(session);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        async Task<IResult?> DenialAsync() => await accounts.ReadAdminAsync(hash, deadline.Token) switch
        {
            null => Errors.Unauthorized(),
            false => Results.StatusCode(403),
            true => null,
        };

        try
        {
            if (await DenialAsync() is { } denied)
            {
                return denied;
            }

            OperationalHealthStore? store = context.RequestServices.GetService<OperationalHealthStore>();
            if (store is null)
            {
                return Results.StatusCode(503);
            }

            AdminSnapshotResult result = await store.ReadAdminSnapshotAsync(context.Request.Query, settings.ApiSecret, hash, deadline.Token);
            if (result.Status == "unauthorized")
            {
                return Errors.Unauthorized();
            }

            if (result.Status == "forbidden")
            {
                return Results.StatusCode(403);
            }

            return result.Status == "ok" && result.Snapshot is { } snapshot
                ? Results.Json(snapshot)
                : Results.StatusCode(503);
        }
        catch (InvalidHealthQueryException)
        {
            return Errors.InvalidRequest();
        }
        catch (Exception)
        {
            // Never reflect provider, clock, binding, credential or query details.
            return Results.StatusCode(503);
        }
    }
}
