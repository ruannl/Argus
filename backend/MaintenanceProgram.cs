using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.OperationalHealth;
using Microsoft.EntityFrameworkCore;

namespace argus.Server;

/// <summary>
/// The migrate and seed commands. They run offline against an explicitly
/// assumed owner session and never start routes, cleanup services or the
/// normal host configuration path.
/// </summary>
public static class MaintenanceProgram
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length == 0 || (args[0] == "operational-health" ? !OperationalHealthMaintenance.ValidArguments(args) : args.Length != 1))
            {
                Console.Error.WriteLine("maintenance requires exactly one command mode");
                return 1;
            }

            if (args[0] is "validate-runtime-database" or "probe-bootstrap-target" or "probe-bootstrap-login")
            {
                string url = Environment.GetEnvironmentVariable(Brand.EnvPrefix + "DATABASE_URL")
                    ?? throw new InvalidOperationException("an explicit database URL is required");
                if (args[0] is "probe-bootstrap-target" or "probe-bootstrap-login")
                {
                    await ProbeBootstrapTargetAsync(url, args[0] == "probe-bootstrap-target", cancellationToken);
                }
                else
                {
                    await RuntimeDatabaseValidator.ValidateAsync(url, cancellationToken);
                }

                return 0;
            }

            MaintenanceSettings settings = MaintenanceSettings.Load();
            switch (args[0])
            {
                case "operational-health":
                    return await OperationalHealthMaintenance.RunAsync(args, settings, cancellationToken);
                case "migrate":
                    await new InitializationCoordinator(settings.DatabaseUrl, NoopInitializationFaultInjector.Instance)
                        .InitializeAsync(cancellationToken);
                    break;
                case "seed":
                    await RuntimeDatabaseValidator.ValidateExistingAsync(settings.DatabaseUrl, DatabaseIdentity.Maintenance, cancellationToken);
                    using (ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder
                               .SetMinimumLevel(LogLevel.Information)
                               .AddSimpleConsole(options => options.SingleLine = true)))
                    {
                        await Seed.RunAsync(settings.DatabaseUrl, settings.SeedDevPassword, settings.SeedUserPassword,
                            loggerFactory.CreateLogger("seed"), cancellationToken);
                    }
                    break;
                case "validate-baseline":
                    await RuntimeDatabaseValidator.ValidateExistingAsync(settings.DatabaseUrl, DatabaseIdentity.Maintenance, cancellationToken);
                    break;
                case "inspect-bootstrap-baseline":
                    bool installed = await RuntimeDatabaseValidator.InspectBootstrapAsync(settings.DatabaseUrl, cancellationToken);
                    Console.WriteLine($"bootstrap-baseline {(installed ? "complete" : "empty")}");
                    break;
                default:
                    Console.Error.WriteLine("unknown database maintenance command");
                    return 1;
            }

            return 0;
        }
        catch (BaselineAdmissionException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.Error.WriteLine("database maintenance failed; check target, permissions, configuration and connectivity");
            return 1;
        }
    }

    internal static bool IsMode(string argument) => argument is
        "migrate" or "seed" or "validate-baseline" or "validate-runtime-database" or "inspect-bootstrap-baseline" or
        "probe-bootstrap-target" or "probe-bootstrap-login" or "operational-health";

    private static async Task ProbeBootstrapTargetAsync(string url, bool admin, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? address) || !address.IsLoopback)
        {
            throw new InvalidOperationException("development bootstrap requires a loopback database endpoint");
        }

        await using ArgusDbContext context = new(PersistenceOptions.Build(url, initializer: true));
        await context.Database.OpenConnectionAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync("SET search_path TO pg_catalog, pg_temp", cancellationToken);
        string destination = await context.Database.SqlQueryRaw<string>("""
            SELECT pg_catalog.current_database() || '|' || d.oid::text || '|' ||
                   COALESCE(n.oid::text, '-') || '|' || session_user || '|' || current_user AS "Value"
            FROM pg_catalog.pg_database d
            LEFT JOIN pg_catalog.pg_namespace n ON n.nspname = 'public'
            WHERE d.datname = pg_catalog.current_database()
            """).SingleAsync(cancellationToken);
        if (!admin)
        {
            Console.WriteLine($"bootstrap-login {destination}");
            return;
        }

        string cluster = await context.Database.SqlQueryRaw<string>(
            "SELECT system_identifier::text AS \"Value\" FROM pg_catalog.pg_control_system()").SingleAsync(cancellationToken);
        string schema = PersistenceOptions.ApplicationSchema(url);
        bool empty = await BaselineTargetAdmission.IsUnprovisionedTargetEmptyAsync(context, schema, cancellationToken);
        Console.WriteLine($"bootstrap-target {cluster}|{destination}|{(empty ? "empty" : "existing")}");
    }

    /// <summary>
    /// Requires the maintenance child to log in as the migrator and assume the
    /// owner role. A superuser, owner login or runtime login is rejected.
    /// </summary>
    public static async Task ValidateMaintenanceRoleAsync(string databaseUrl, CancellationToken cancellationToken = default)
    {
        await using ArgusDbContext context = new(PersistenceOptions.Build(databaseUrl, initializer: true));
        await context.Database.OpenConnectionAsync(cancellationToken);
        await context.Database.ExecuteSqlRawAsync("SET search_path TO pg_catalog, pg_temp", cancellationToken);
        await IsolationSchemaValidator.ValidateRolesAsync(context, DatabaseIdentity.Maintenance, cancellationToken);
    }
}
