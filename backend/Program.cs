using System.Diagnostics;
using System.Text.Json;
using argus.Server;
using argus.Server.Budgets;
using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.Goals;
using argus.Server.Http;
using argus.Server.Imports;
using argus.Server.Mail;
using argus.Server.OperationalHealth;
using argus.Server.Reporting;
using argus.Server.Security;
using argus.Server.Transactions;
using Microsoft.EntityFrameworkCore;

// The PDF parser child must run before configuration, migrations, logging, or
// web services are loaded. It reads only its bounded stdin frame and writes
// bounded sanitized JSON to stdout.
if (args.Contains("--parse-statement-pdf", StringComparer.Ordinal))
{
    if (args.Any(MaintenanceProgram.IsMode))
    {
        Console.Error.WriteLine("cannot mix PDF parser and database maintenance modes");
        return 1;
    }

    // The runner terminates this child by process group when a descendant
    // outlives a timed-out or abnormal root and keeps an inherited pipe open.
    argus.Server.Imports.ParserProcessIsolation.JoinOwnProcessGroup();
    return await argus.Server.Imports.PdfParserChild.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.OpenStandardError());
}

// Maintenance commands never load the normal runtime configuration, build the
// web host or start routes/cleanup services.
if (args.Any(MaintenanceProgram.IsMode))
{
    return await MaintenanceProgram.RunAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

AppSettings settings;
try
{
    settings = AppSettings.Load();
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

builder.Logging.ClearProviders();
if (settings.LogFormat == "json")
{
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.UseUtcTimestamp = true;
        options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    });
}
else
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
}
builder.Logging.SetMinimumLevel(settings.LogLevel switch
{
    "trace" => LogLevel.Trace,
    "debug" => LogLevel.Debug,
    "warn" => LogLevel.Warning,
    "error" => LogLevel.Error,
    _ => LogLevel.Information,
});

// Framework database errors can carry provider primary text in several
// categories, including Update and Query. Suppress the entire EF logging
// namespace at the host boundary; application and audit logs remain.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);

// The framework request logger prints the full request URL, including query
// values. Query values are excluded from logs; the application's structured
// http_request line records method, path, status and elapsed time without the
// query string. Keep framework warnings and errors.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);

builder.WebHost.UseUrls($"http://{settings.Host}:{settings.Port}");

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
});
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(settings.FrontendUrl)
    .WithMethods("GET", "POST", "PATCH", "DELETE")
    .WithHeaders(Brand.ApplicationSecretHeader, Brand.SessionHeader, Brand.FrontendOriginHeader, Brand.BudgetImpactHeader)));

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);

OperationalHealthSettings operationalHealth = OperationalHealthSettings.FromAppSettings(settings);
builder.Services.AddSingleton(operationalHealth);
builder.Services.AddSingleton<IOperationalHealthClock, OperationalHealthProcessClock>();
if (operationalHealth.AnyEnabled)
{
    builder.Services.AddSingleton(provider =>
        new OperationalHealthStore(settings.DatabaseUrl, OperationalHealthNames.Schema, operationalHealth.Deployment)
        {
            Clock = provider.GetRequiredService<IOperationalHealthClock>(),
        });
}
if (operationalHealth.CollectorEnabled)
{
    builder.Services.AddSingleton(provider => new OperationalHealthCollector(
        operationalHealth,
        provider.GetRequiredService<OperationalHealthStore>(),
        provider.GetRequiredService<IOperationalHealthClock>(),
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("operational_health")));
}
if (operationalHealth.BackendEnabled)
{
    builder.Services.AddSingleton<OperationalHealthObservations>();
    builder.Services.AddSingleton(new OperationalHealthProbes(settings.DatabaseUrl, settings.OperationalHealthPingOrigin, settings.Port));
    builder.Services.AddHostedService(provider => new OperationalHealthHostedService(
        operationalHealth,
        provider.GetRequiredService<OperationalHealthStore>(),
        provider.GetRequiredService<IOperationalHealthClock>(),
        provider.GetRequiredService<OperationalHealthObservations>(),
        provider.GetRequiredService<OperationalHealthProbes>(),
        provider.GetRequiredService<ILogger<OperationalHealthHostedService>>()));
}
builder.Services.AddSingleton<IInitializationFaultInjector>(NoopInitializationFaultInjector.Instance);
builder.Services.AddPooledDbContextFactory<ArgusDbContext>(options => PersistenceOptions.Configure(options, PersistenceOptions.BuildConnectionString(settings.DatabaseUrl)));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<FinanceStore>();
builder.Services.AddSingleton<CategoryGroupStore>();
builder.Services.AddSingleton<Policy>();
builder.Services.AddSingleton<RateLimiter>();
builder.Services.AddSingleton<FinanceGuard>();
builder.Services.AddSingleton<IPwnedScreener, HibpScreener>();
MailerRegistration.AddAccountMailer(builder.Services, settings.DevMailOutboxPath);
builder.Services.AddSingleton<AccountApi>();
builder.Services.AddSingleton<FinanceApi>();
builder.Services.AddSingleton<CategoryGroupApi>();
builder.Services.AddSingleton<argus.Server.Imports.ParserAdmission>();
builder.Services.AddSingleton<argus.Server.Imports.PdfParserRunner>(provider =>
    new argus.Server.Imports.PdfParserRunner(admission: provider.GetRequiredService<argus.Server.Imports.ParserAdmission>()));
builder.Services.AddSingleton<argus.Server.Imports.IImportFaultInjector>(argus.Server.Imports.NoopImportFaultInjector.Instance);
builder.Services.AddSingleton<IImportReviewReadObserver>(NoopImportReviewReadObserver.Instance);
builder.Services.AddSingleton<StatementImportStore>();
builder.Services.AddSingleton<StatementImportApi>();
builder.Services.AddSingleton<TransactionStore>();
builder.Services.AddSingleton<TransactionApi>();
builder.Services.AddSingleton<SalaryCycleStore>();
builder.Services.AddSingleton<SalaryCycleApi>();
builder.Services.AddSingleton<IGoalFaultInjector>(NoopGoalFaultInjector.Instance);
builder.Services.AddSingleton<GoalStore>();
builder.Services.AddSingleton<GoalApi>();
builder.Services.AddSingleton<IBudgetFaultInjector>(NoopBudgetFaultInjector.Instance);
builder.Services.AddSingleton<BudgetStore>();
builder.Services.AddSingleton<BudgetApi>();
builder.Services.AddSingleton<IReportFaultInjector>(NoopReportFaultInjector.Instance);
builder.Services.AddSingleton<ReportStore>();
builder.Services.AddSingleton<ReportApi>();
builder.Services.AddSingleton<ITransactionFaultInjector>(NoopTransactionFaultInjector.Instance);
builder.Services.AddHostedService<TransactionCleanupService>();
builder.Services.AddHostedService<ImportCleanupService>();

var app = builder.Build();

app.UseExceptionHandler(handler => handler.Run(async context =>
{
    context.Response.StatusCode = 500;
    context.Response.ContentType = "application/json";
    await context.Response.WriteAsync("{\"error\":\"internal_server_error\"}");
}));

app.UseCors();

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/v1/finance/imports") ||
        context.Request.Path.StartsWithSegments("/v1/finance/transactions") ||
        context.Request.Path.StartsWithSegments("/v1/finance/reports") ||
        context.Request.Path.StartsWithSegments("/v1/finance/salary-cycles") ||
        context.Request.Path.StartsWithSegments("/v1/finance/goals") ||
        context.Request.Path.StartsWithSegments("/v1/finance/budgets") ||
        context.Request.Path.StartsWithSegments("/v1/finance/categories") ||
        context.Request.Path.StartsWithSegments("/v1/finance/category-groups"))
    {
        context.Response.Headers.CacheControl = "no-store";
    }
    await next();
});

app.Use(async (context, next) =>
{
    string requestId = context.Request.Headers["X-Request-Id"].ToString();
    if (string.IsNullOrEmpty(requestId))
    {
        requestId = Guid.NewGuid().ToString("N");
    }
    context.Response.Headers["X-Request-Id"] = requestId;

    var stopwatch = Stopwatch.StartNew();
    await next();
    app.Logger.LogInformation("http_request method={Method} path={Path} status={Status} elapsed_ms={ElapsedMs}", context.Request.Method, context.Request.Path.Value, context.Response.StatusCode, stopwatch.ElapsedMilliseconds);
});

if (operationalHealth.BackendEnabled)
{
    OperationalHealthObservations observations = app.Services.GetRequiredService<OperationalHealthObservations>();
    app.Use((context, next) => OperationalHealthRest.ObserveAsync(context, next, settings, observations));
    app.MapGet(OperationalHealthNames.PingPath, app.Services.GetRequiredService<OperationalHealthProbes>().Ping);
}

try
{
    await RuntimeDatabaseValidator.ValidateAsync(settings.DatabaseUrl);
}
catch (BaselineAdmissionException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}
catch (Exception exception) when (exception is not OperationCanceledException)
{
    Console.Error.WriteLine("database startup refused; check runtime database configuration and connectivity");
    return 1;
}

app.Services.GetRequiredService<AccountApi>().Map(app);
app.MapGet("/v1/admin/operational-health", OperationalHealthReadEndpoints.ReadAsync);
app.Services.GetRequiredService<FinanceApi>().Map(app);
app.Services.GetRequiredService<CategoryGroupApi>().Map(app);
app.Services.GetRequiredService<StatementImportApi>().Map(app);
app.Services.GetRequiredService<TransactionApi>().Map(app);
app.Services.GetRequiredService<SalaryCycleApi>().Map(app);
app.Services.GetRequiredService<GoalApi>().Map(app);
app.Services.GetRequiredService<BudgetApi>().Map(app);
app.Services.GetRequiredService<ReportApi>().Map(app);

if (operationalHealth.CollectorEnabled)
{
    app.Services.GetRequiredService<OperationalHealthCollector>().Map(app);
}

app.Run();
return 0;

public partial class Program { }
