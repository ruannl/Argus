using Microsoft.EntityFrameworkCore;

namespace argus.Server.Data;

/// <summary>
/// The only production schema apply entry. Read-only admission precedes EF
/// on the same physical connection and under the same advisory lock.
/// </summary>
public sealed class InitializationCoordinator(string databaseUrl, IInitializationFaultInjector faultInjector)
{
    public const int LockKey1 = 0x41524755;
    public const int LockKey2 = 0x53494E49;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        InitializationLease? lease = null;
        Exception? failure = null;
        try
        {
            lease = await InitializationLease.AcquireAsync(databaseUrl, faultInjector, cancellationToken);

            await RequireLockAsync(lease, cancellationToken);
            string schema = PersistenceOptions.ApplicationSchema(databaseUrl);
            bool complete = await BaselineTargetAdmission.ClassifyAsync(
                lease.Context, schema, MigrationCatalog.EfIds, DatabaseIdentity.Maintenance, allowInstall: true, cancellationToken, allowUpgrade: true);
            if (!lease.Context.Database.GetMigrations().SequenceEqual(MigrationCatalog.EfIds, StringComparer.Ordinal))
            {
                throw new BaselineAdmissionException(BaselineTargetAdmission.InvalidHistory);
            }

            if (!complete)
            {
                await RequireLockAsync(lease, cancellationToken);
                lease.TransactionInterceptor.Enabled = true;
                try
                {
                    if (!(await lease.Context.Database.GetAppliedMigrationsAsync(cancellationToken)).Any())
                    {
                        await lease.Context.Database.MigrateAsync(MigrationCatalog.InitialBaselineId, cancellationToken);
                        await RequireLockAsync(lease, cancellationToken);
                        await BaselineTargetAdmission.ClassifyAsync(lease.Context, schema, MigrationCatalog.EfIds, DatabaseIdentity.Maintenance, allowInstall: false, cancellationToken, allowUpgrade: true);
                        await RequireLockAsync(lease, cancellationToken);
                    }
                    await lease.Context.Database.MigrateAsync(cancellationToken);
                }
                finally
                {
                    lease.TransactionInterceptor.Enabled = false;
                }

                await RequireLockAsync(lease, cancellationToken);
                await BaselineTargetAdmission.ClassifyAsync(
                    lease.Context, schema, MigrationCatalog.EfIds, DatabaseIdentity.Maintenance, allowInstall: false, cancellationToken);
            }

            await SchemaValidator.ValidateBaselineCatalogAsync(lease.Context, cancellationToken);
            await RequireLockAsync(lease, cancellationToken);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
                if (lease.CleanupError is not null && failure is null)
                {
                    throw new InvalidOperationException(
                        "initialization completed but advisory-lock cleanup failed",
                        lease.CleanupError);
                }
            }
        }
    }

    public void Initialize() => InitializeAsync().GetAwaiter().GetResult();

    private static async Task RequireLockAsync(InitializationLease lease, CancellationToken cancellationToken)
    {
        if (lease.PhysicalConnectionClosed)
        {
            throw new InvalidOperationException("initialization PostgreSQL session closed during the lease");
        }

        if (!await lease.IsLockHeldAsync(cancellationToken))
        {
            throw new InvalidOperationException("initialization advisory lock is no longer held by the initializer session");
        }

        int backendPid = await lease.CurrentBackendPidAsync(cancellationToken);
        if (backendPid != lease.BackendPid)
        {
            throw new InvalidOperationException("initialization continued on a replacement PostgreSQL session");
        }
    }
}
