using System.Net;
using argus.Server.Budgets;
using argus.Server.Data;
using argus.Server.Goals;
using argus.Server.Imports;
using argus.Server.Mail;
using argus.Server.Reporting;
using argus.Server.Security;
using argus.Server.Transactions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace argus.Server.Tests;

public static class TestEnvironment
{
    public const string ApiSecret = "test-api-secret-0123456789abcdef";
    public const string FrontendUrl = "http://127.0.0.1:3000";
    public const string BillingSecret = "test-billing-secret-0123456789abcdef";
    public const string GoodPassword = "kit-isolation-passphrase-7Qv2!mango-cobalt";
    public const string ScreenedPassword = "kit-synthetic-breach-5Vm8!pear-indigo";

    /// <summary>
    /// Isolation tests need a verified disposable cluster, not just a database
    /// named argus_test. Without the launcher they fail, never skip.
    /// </summary>
    public static string RequireTestDatabaseUrl()
    {
        string? url = Environment.GetEnvironmentVariable("ARGUS_TEST_DATABASE_URL");
        using NpgsqlConnection connection = DisposableTestCluster.OpenVerifiedAdminAsync(url).GetAwaiter().GetResult();

        return url!;
    }

    private static readonly object _prepareGate = new();
    private static bool _publicPrepared;

    public static void Configure()
    {
        var url = RequireTestDatabaseUrl();
        string runtimeUrl;
        if (url.Contains("search_path=", StringComparison.Ordinal))
        {
            string schema = DatabaseRoleFixture.SchemaFromUrl(url);
            string databaseUrl = DatabaseRoleFixture.DatabaseFromSchemaUrl(url);
            DatabaseRoleFixture.EnsureAsync(databaseUrl).GetAwaiter().GetResult();
            runtimeUrl = DatabaseRoleFixture.RuntimeSchemaUrl(databaseUrl, schema);
        }
        else
        {
            lock (_prepareGate)
            {
                if (!_publicPrepared)
                {
                    PersistenceTestSupport.PreparePublicDatabaseAsync(url).GetAwaiter().GetResult();
                    _publicPrepared = true;
                }
            }

            runtimeUrl = DatabaseRoleFixture.WithSearchPath(DatabaseRoleFixture.RuntimeUrl(url), "public");
        }

        Set("DATABASE_URL", runtimeUrl);
        Set("API_SECRET", ApiSecret);
        Set("FRONTEND_URL", FrontendUrl);
        Set("RESEND_API_KEY", "test-placeholder-key-not-for-production");
        Set("RESEND_FROM", "local@example.test");
        Set("BILLING_WEBHOOK_SECRET", BillingSecret);
        Set("LOG_LEVEL", "info");
        Set("LOG_FORMAT", "json");

        // WebApplicationFactory builds a host per test class. Polling avoids
        // exhausting the OS inotify instance limit during a serialized run.
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");
    }

    private static void Set(string name, string value) =>
        Environment.SetEnvironmentVariable("ARGUS_" + name, value);
}

/// <summary>Captures outbound mail so tests can consume one-time tokens.</summary>
public sealed class CapturingMailer : IMailer
{
    private readonly object _gate = new();
    private readonly List<(string Kind, string Recipient, string Token)> _sent = [];

    public Task SendVerificationAsync(string recipient,
                                      string rawToken,
                                      string frontendUrl,
                                      CancellationToken cancellationToken = default)
    {
        Record("verification", recipient, rawToken);

        return Task.CompletedTask;
    }

    public Task SendPasswordResetAsync(string recipient,
                                       string rawToken,
                                       string frontendUrl,
                                       CancellationToken cancellationToken = default)
    {
        Record("reset", recipient, rawToken);

        return Task.CompletedTask;
    }

    public Task SendAlreadyRegisteredAsync(string recipient, string frontendUrl, CancellationToken cancellationToken = default)
    {
        Record("already-registered", recipient, string.Empty);

        return Task.CompletedTask;
    }

    public Task SendSuspiciousLoginAsync(string recipient, CancellationToken cancellationToken = default)
    {
        Record("suspicious-login", recipient, string.Empty);

        return Task.CompletedTask;
    }

    public string? LastToken(string kind, string recipient)
    {
        lock (_gate)
        {
            foreach (var item in Enumerable.Reverse(_sent))
            {
                if (item.Kind == kind && item.Recipient == recipient)
                {
                    return item.Token;
                }
            }
            return null;
        }
    }

    public int Count(string kind, string recipient)
    {
        lock (_gate)
        {
            return _sent.Count(item => item.Kind == kind && item.Recipient == recipient);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sent.Clear();
        }
    }

    private void Record(string kind, string recipient, string token)
    {
        lock (_gate)
        {
            _sent.Add((kind, recipient, token));
        }
    }
}

/// <summary>
/// Captures every formatted log line so tests can assert that user-supplied
/// entity names never reach application logs or audit events.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly List<string> _entries = [];

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void Dispose()
    {
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public bool Contains(string value)
    {
        lock (_gate)
        {
            return _entries.Any(entry => entry.Contains(value, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            return _entries.ToArray();
        }
    }

    internal void Record(string category,
                         LogLevel level,
                         string message,
                         Exception? exception)
    {
        lock (_gate)
        {
            _entries.Add(exception is null ? $"{level} {category}: {message}" : $"{level} {category}: {message} [{exception}]");
        }
    }

    private sealed class CapturingLogger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel,
                                EventId eventId,
                                TState state,
                                Exception? exception,
                                Func<TState, Exception?, string> formatter) =>
            provider.Record(category, logLevel, formatter(state, exception), exception);
    }
}

/// <summary>
/// The in-memory test server has no peer address, so finance rate limiting
/// would never run. Give finance requests a loopback address (or the address
/// named by <c>X-Test-Remote-Ip</c>) without changing account-endpoint behaviour.
/// </summary>
public sealed class TestRemoteIpStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (context.Request.Path.StartsWithSegments("/v1/finance"))
            {
                var header = context.Request.Headers["X-Test-Remote-Ip"].ToString();
                context.Connection.RemoteIpAddress = IPAddress.TryParse(header, out var address) ? address : IPAddress.Loopback;
            }
            await nextMiddleware();
        });
        next(app);
    };
}

public sealed class KitFactory : WebApplicationFactory<Program>
{
    public CapturingMailer Mailer { get; } = new();

    public CapturingLoggerProvider LogCapture { get; } = new();

    public KitFactory() : this(null, null, null)
    {
    }

    internal KitFactory(IImportFaultInjector? faultInjector) : this(faultInjector, null, null)
    {
    }

    internal KitFactory(IImportFaultInjector? faultInjector, ITransactionFaultInjector? transactionFaultInjector)
        : this(faultInjector, transactionFaultInjector, null)
    {
    }

    internal KitFactory(IImportFaultInjector? faultInjector,
                        ITransactionFaultInjector? transactionFaultInjector,
                        IReportFaultInjector? reportFaultInjector,
                        IGoalFaultInjector? goalFaultInjector = null,
                        IBudgetFaultInjector? budgetFaultInjector = null,
                        IImportReviewReadObserver? reviewReadObserver = null)
    {
        FaultInjector = faultInjector;
        TransactionFaultInjector = transactionFaultInjector;
        ReportFaultInjector = reportFaultInjector;
        GoalFaultInjector = goalFaultInjector;
        BudgetFaultInjector = budgetFaultInjector;
        ReviewReadObserver = reviewReadObserver;
        TestEnvironment.Configure();
    }

    public IImportFaultInjector? FaultInjector { get; }

    public ITransactionFaultInjector? TransactionFaultInjector { get; }

    public IReportFaultInjector? ReportFaultInjector { get; }

    public IGoalFaultInjector? GoalFaultInjector { get; }

    public IBudgetFaultInjector? BudgetFaultInjector { get; }

    public IImportReviewReadObserver? ReviewReadObserver { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IMailer>();
            services.AddSingleton<IMailer>(Mailer);
            services.RemoveAll<IPwnedScreener>();
            services.AddSingleton<IPwnedScreener>(new SyntheticPwnedScreener());
            services.AddSingleton<ILoggerProvider>(LogCapture);
            services.AddSingleton<IStartupFilter, TestRemoteIpStartupFilter>();
            services.AddSingleton<IImportFaultInjector>(FaultInjector ?? NoopImportFaultInjector.Instance);
            services.RemoveAll<ITransactionFaultInjector>();
            services.AddSingleton<ITransactionFaultInjector>(TransactionFaultInjector ?? NoopTransactionFaultInjector.Instance);
            services.RemoveAll<IReportFaultInjector>();
            services.AddSingleton<IReportFaultInjector>(ReportFaultInjector ?? NoopReportFaultInjector.Instance);
            services.RemoveAll<IGoalFaultInjector>();
            services.AddSingleton<IGoalFaultInjector>(GoalFaultInjector ?? NoopGoalFaultInjector.Instance);
            services.RemoveAll<IBudgetFaultInjector>();
            services.AddSingleton<IBudgetFaultInjector>(BudgetFaultInjector ?? NoopBudgetFaultInjector.Instance);
            services.RemoveAll<IImportReviewReadObserver>();
            services.AddSingleton<IImportReviewReadObserver>(
                ReviewReadObserver ?? NoopImportReviewReadObserver.Instance);

            // Background cleanup runs immediately on host start. Sharing one
            // database with parallel resets would let it fight a TRUNCATE, so
            // tests exercise the cleanup stores directly instead.
            foreach (ServiceDescriptor descriptor in services
                         .Where(item => item.ImplementationType == typeof(ImportCleanupService) ||
                                        item.ImplementationType == typeof(TransactionCleanupService))
                         .ToList())
            {
                services.Remove(descriptor);
            }
        });
    }

    public TestDatabase CreateDb() => new(TestEnvironment.RequireTestDatabaseUrl());

    internal WebApplicationFactory<Program> WithReportingDate(DateOnly date) =>
        WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // Keep the reporting clock fixed without changing salary management,
            // authentication, imports or other services that read the real clock.
            services.RemoveAll<ReportStore>();
            services.AddSingleton(provider =>
                ActivatorUtilities.CreateInstance<ReportStore>(provider, new FixedReportingClock(date)));
        }));

    private sealed class FixedReportingClock(DateOnly date) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    // Exercise both screening outcomes without sending test password
    // prefixes to a third-party service from the API fixtures.
    private sealed class SyntheticPwnedScreener : IPwnedScreener
    {
        public Task<bool?> IsPwnedAsync(string password, CancellationToken cancellationToken = default) =>
            Task.FromResult<bool?>(password == TestEnvironment.ScreenedPassword);
    }
}

/// <summary>
/// Test-only direct connection helper. Production code never opens a raw
/// connection; harnesses need one for setup, independent observers and fault
/// fixtures.
/// </summary>
public sealed class TestDatabase(string databaseUrl)
{
    private readonly string _connectionString = PersistenceOptions.BuildConnectionString(databaseUrl);

    public NpgsqlConnection Connect() => new(_connectionString);

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        NpgsqlConnection connection = Connect();
        await connection.OpenAsync(cancellationToken);

        return connection;
    }
}
