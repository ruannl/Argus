using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using argus.Server.Security;
using Npgsql;

namespace argus.Server.Http;

/// <summary>
/// The single shared finance/import guard. It proves the trusted frontend
/// caller, then independently authorizes the acting user's session, then
/// applies the dedicated finance rate-limit bucket. Import routes reuse this
/// exact chain so their authority cannot drift from the entity surface.
/// </summary>
public sealed class FinanceGuard(AppSettings settings, Store store, RateLimiter rateLimiter)
{
    public async Task<(FinanceAuthority? Authority, IResult? Failure)> AuthenticateAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!Trust.OriginValid(context, settings))
        {
            return (null, Errors.OriginRejected());
        }

        if (!Trust.ApplicationSecretValid(context, settings))
        {
            return (null, Errors.Unauthorized());
        }

        string? rawToken = Trust.SessionToken(context);
        if (rawToken is null)
        {
            return (null, Errors.Unauthorized());
        }

        string sessionHash = Tokens.HashToken(rawToken);
        var customerId = await store.ValidateAndTouchSessionAsync(sessionHash, cancellationToken);
        if (customerId is null)
        {
            return (null, Errors.Unauthorized());
        }

        var customer = await store.FindCustomerByIdAsync(customerId.Value, cancellationToken);
        if (customer is null || customer.EmailVerifiedAt is null || customer.SubscriberActivatedAt is null)
        {
            return (null, Errors.Unauthorized());
        }

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckFinanceIp(peerIp))
        {
            return (null, Errors.RateLimited());
        }

        OperationalHealthCustomer.Set(context, customerId.Value);

        return (new FinanceAuthority(customerId.Value, sessionHash), null);
    }

    /// <summary>
    /// Retries one idempotent read, including its guard and session touch, when
    /// a same-session request loses a PostgreSQL row race. The whole action is
    /// retried so a guard-time session touch failure is covered too. Only the
    /// transient subset is retried; query cancellation escapes to the caller's
    /// sanitized busy mapping.
    /// </summary>
    public static async Task<IResult> ReadWithRetryAsync(Func<Task<IResult>> action,
                                                         string operation,
                                                         ILogger logger,
                                                         CancellationToken cancellationToken)
    {
        const int MaxAttempts = 3;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception exception) when (
                attempt < MaxAttempts &&
                !cancellationToken.IsCancellationRequested &&
                PersistenceErrors.IsTransient(exception))
            {
                logger.LogWarning(
                    "finance_read_retry operation={Operation} attempt={Attempt} sql_state={SqlState}",
                    operation,
                    attempt,
                    PersistenceErrors.FindPostgresException(exception)?.SqlState);
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }
    }

    /// <summary>
    /// Converts an unexpected persistence failure into a sanitized log line
    /// plus the frozen 500 body. PostgreSQL exceptions are never logged whole:
    /// their Detail can echo user-supplied names or financial values.
    /// </summary>
    public static Task<IResult> GuardedAsync(Func<Task<IResult>> action, string operation, ILogger logger) =>
        GuardedAsync(action, operation, logger, context: null);

    internal static async Task<IResult> GuardedAsync(Func<Task<IResult>> action,
                                                    string operation,
                                                    ILogger logger,
                                                    HttpContext? context)
    {
        try
        {
            return await action();
        }
        catch (FinanceAuthorityException)
        {
            return Errors.Unauthorized();
        }
        catch (PostgresException exception)
        {
            logger.LogError("finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}", operation, "postgres", exception.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception) when (PersistenceErrors.FindPostgresException(exception) is { } postgres)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            logger.LogError("finance_operation_failed operation={Operation} error_class={ErrorClass} sql_state={SqlState}", operation, "postgres", postgres.SqlState);
            return Errors.Internal();
        }
        catch (Exception exception)
        {
            BackendObservation.MarkRequestCancellation(context, exception);
            logger.LogError("finance_operation_failed operation={Operation} error_class={ErrorClass}", operation, exception.GetType().Name);
            return Errors.Internal();
        }
    }
}
