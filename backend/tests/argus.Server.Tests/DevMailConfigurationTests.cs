#if DEBUG
using System.Collections;
using argus.Server.Configuration;

namespace argus.Server.Tests;

public sealed class DevMailConfigurationTests
{
    [Fact]
    public void LoadsLoopbackOutboxPathResolvedAgainstWorkingDirectory()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", ".dev-mail/outbox.jsonl");

        AppSettings settings = AppSettings.Load();

        Assert.Equal(Path.Combine(scope.WorkingDirectory, ".dev-mail", "outbox.jsonl"), settings.DevMailOutboxPath);
    }

    [Fact]
    public void LeavesOutboxDisabledWhenUnset()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("FRONTEND_URL", "http://localhost:3000");

        AppSettings settings = AppSettings.Load();

        Assert.Null(settings.DevMailOutboxPath);
    }

    [Fact]
    public void RejectsOutboxWithRealResendKey()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", ".dev-mail/outbox.jsonl");
        scope.Set("RESEND_API_KEY", "re_real_production_key_1234567890");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
        {
            AppSettings.Load();
        });

        Assert.Contains("ARGUS_DEV_MAIL_OUTBOX", exception.Message, StringComparison.Ordinal);
        Assert.Contains("placeholder", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsOutboxWithNonLoopbackFrontendOrigin()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", ".dev-mail/outbox.jsonl");
        scope.Set("FRONTEND_URL", "https://app.example.test");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
        {
            AppSettings.Load();
        });

        Assert.Contains("ARGUS_DEV_MAIL_OUTBOX", exception.Message, StringComparison.Ordinal);
        Assert.Contains("loopback", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsOutboxWithNonLocalDatabase()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", ".dev-mail/outbox.jsonl");
        scope.Set("DATABASE_URL", "postgres://argus_runtime:secret@db.example.test:5432/argus?sslmode=require");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
        {
            AppSettings.Load();
        });

        Assert.Contains("ARGUS_DEV_MAIL_OUTBOX", exception.Message, StringComparison.Ordinal);
        Assert.Contains("local", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsBlankOutboxPath()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", "   ");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
        {
            AppSettings.Load();
        });

        Assert.Contains("ARGUS_DEV_MAIL_OUTBOX", exception.Message, StringComparison.Ordinal);
        Assert.Contains("file path", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsDirectoryOutboxPath()
    {
        using ConfigurationScope scope = ConfigurationScope.Local();
        scope.Set("DEV_MAIL_OUTBOX", ".");

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
        {
            AppSettings.Load();
        });

        Assert.Contains("ARGUS_DEV_MAIL_OUTBOX", exception.Message, StringComparison.Ordinal);
        Assert.Contains("must name a file", exception.Message, StringComparison.Ordinal);
    }

    private sealed class ConfigurationScope : IDisposable
    {
        private readonly string? _originalDirectory;
        private readonly Dictionary<string, string?> _environment = new(StringComparer.Ordinal);

        private ConfigurationScope(string workingDirectory)
        {
            _originalDirectory = Directory.GetCurrentDirectory();
            WorkingDirectory = workingDirectory;
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string key = (string)entry.Key;
                if (!key.StartsWith("ARGUS_", StringComparison.Ordinal))
                {
                    continue;
                }

                _environment[key] = (string?)entry.Value;
                Environment.SetEnvironmentVariable(key, null);
            }
            Directory.SetCurrentDirectory(workingDirectory);
        }

        public string WorkingDirectory { get; }

        public static ConfigurationScope Local()
        {
            string directory = Path.Combine(Path.GetTempPath(), "argus-config-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var scope = new ConfigurationScope(directory);
            scope.Set("DATABASE_URL", "postgres://argus_runtime:secret@127.0.0.1:5432/argus?search_path=public");
            scope.Set("API_SECRET", "01234567890123456789012345678901");
            scope.Set("FRONTEND_URL", "http://127.0.0.1:3000");
            scope.Set("RESEND_API_KEY", AppSettings.DevelopmentResendApiKey);
            scope.Set("RESEND_FROM", "local@example.test");
            scope.Set("BILLING_WEBHOOK_SECRET", "01234567890123456789012345678901");

            return scope;
        }

        public void Set(string name, string value) => Environment.SetEnvironmentVariable("ARGUS_" + name, value);

        public void Dispose()
        {
            Directory.SetCurrentDirectory(_originalDirectory!);
            List<string> currentKeys = [];
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string key = (string)entry.Key;
                if (key.StartsWith("ARGUS_", StringComparison.Ordinal))
                {
                    currentKeys.Add(key);
                }
            }
            foreach (string key in currentKeys)
            {
                Environment.SetEnvironmentVariable(key, null);
            }
            foreach ((string key, string? value) in _environment)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
            if (Directory.Exists(WorkingDirectory))
            {
                Directory.Delete(WorkingDirectory, recursive: true);
            }
        }
    }
}
#endif
