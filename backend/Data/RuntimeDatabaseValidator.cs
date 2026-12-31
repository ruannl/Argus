using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace argus.Server.Data;

/// <summary>
/// Read-only startup validation for the normal web host. It never opens an
/// owner session or changes schema, rows or privileges.
/// </summary>
public static class RuntimeDatabaseValidator
{
    public static Task ValidateAsync(string databaseUrl, CancellationToken cancellationToken = default) =>
        ValidateExistingAsync(databaseUrl, DatabaseIdentity.Runtime, cancellationToken);

    internal static async Task ValidateExistingAsync(string databaseUrl,
                                                     DatabaseIdentity identity,
                                                     CancellationToken cancellationToken)
    {
        await InspectAsync(databaseUrl, identity, allowEmpty: false, cancellationToken);
    }

    internal static Task<bool> InspectBootstrapAsync(string databaseUrl, CancellationToken cancellationToken) =>
        InspectAsync(databaseUrl, DatabaseIdentity.Maintenance, allowEmpty: true, cancellationToken);

    private static async Task<bool> InspectAsync(string databaseUrl,
                                                 DatabaseIdentity identity,
                                                 bool allowEmpty,
                                                 CancellationToken cancellationToken)
    {
        await using ArgusDbContext context = new(PersistenceOptions.Build(databaseUrl, initializer: true));
        await context.Database.OpenConnectionAsync(cancellationToken);
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        bool complete = await BaselineTargetAdmission.ClassifyAsync(
            context, PersistenceOptions.ApplicationSchema(databaseUrl), MigrationCatalog.EfIds, identity, allowEmpty, cancellationToken);
        if (complete)
        {
            await SchemaValidator.ValidateBaselineCatalogAsync(context, cancellationToken);
        }

        return complete;
    }
}
