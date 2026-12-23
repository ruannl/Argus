using Npgsql;

namespace argus.Server.Data;

/// <summary>
/// Finds PostgreSQL errors through EF's wrapping exceptions so public error
/// translation and sanitized logging can keep their existing semantics.
/// </summary>
public static class PersistenceErrors
{
    public static PostgresException? FindPostgresException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }

    public static bool IsRetryable(Exception exception) =>
        FindPostgresException(exception)?.SqlState is
            PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.DeadlockDetected or
            PostgresErrorCodes.LockNotAvailable or
            PostgresErrorCodes.QueryCanceled;

    /// <summary>
    /// The transient subset that an idempotent read may safely retry. Query
    /// cancellation is excluded: it may be the caller's cancellation or a
    /// statement budget breach, not a row-race that a fresh attempt resolves.
    /// </summary>
    public static bool IsTransient(Exception exception) =>
        FindPostgresException(exception)?.SqlState is
            PostgresErrorCodes.SerializationFailure or
            PostgresErrorCodes.DeadlockDetected or
            PostgresErrorCodes.LockNotAvailable;

    public static bool IsUniqueViolation(Exception exception) =>
        FindPostgresException(exception)?.SqlState == PostgresErrorCodes.UniqueViolation;

    public static bool IsCheckViolation(Exception exception) =>
        FindPostgresException(exception)?.SqlState == PostgresErrorCodes.CheckViolation;
}
