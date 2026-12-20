#if DEBUG
using System.Text.Json;
using argus.Server.Configuration;
using argus.Server.Mail;
using Microsoft.Extensions.Logging;

namespace argus.Server.Tests;

public sealed class DevOutboxMailerTests
{
    private const string CanaryRecipient = "canary-recipient@example.test";
    private const string CanaryToken = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task WritesVerificationAndResetLinksAsPrivateJsonLines()
    {
        string directory = Path.Combine(Path.GetTempPath(), "argus-outbox-" + Guid.NewGuid().ToString("N"));
        string outboxPath = Path.Combine(directory, "outbox.jsonl");
        CapturingLoggerProvider provider = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
        try
        {
            AppSettings settings = Settings(outboxPath);
            DevOutboxMailer mailer = new DevOutboxMailer(settings, factory.CreateLogger<DevOutboxMailer>(), padMs: 0);

            await mailer.SendVerificationAsync(CanaryRecipient, CanaryToken, settings.FrontendUrl);
            await mailer.SendPasswordResetAsync(CanaryRecipient, CanaryToken, settings.FrontendUrl);
            await mailer.SendAlreadyRegisteredAsync(CanaryRecipient, settings.FrontendUrl);
            await mailer.SendSuspiciousLoginAsync(CanaryRecipient);

            string[] lines = await File.ReadAllLinesAsync(outboxPath);
            Assert.Equal(4, lines.Length);

            using JsonDocument verification = JsonDocument.Parse(lines[0]);
            JsonElement verificationRoot = verification.RootElement;
            Assert.Equal("verification", verificationRoot.GetProperty("kind").GetString());
            Assert.Equal(CanaryRecipient, verificationRoot.GetProperty("to").GetString());
            Assert.Equal("Verify your email address", verificationRoot.GetProperty("subject").GetString());
            Assert.Equal($"{settings.FrontendUrl}/verify?token={CanaryToken}", verificationRoot.GetProperty("link").GetString());
            Assert.Contains($"/verify?token={CanaryToken}", verificationRoot.GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(verificationRoot.GetProperty("sent_at").GetString()));

            using JsonDocument reset = JsonDocument.Parse(lines[1]);
            JsonElement resetRoot = reset.RootElement;
            Assert.Equal("password_reset", resetRoot.GetProperty("kind").GetString());
            Assert.Equal($"{settings.FrontendUrl}/reset?token={CanaryToken}", resetRoot.GetProperty("link").GetString());
            Assert.Equal("Reset your password", resetRoot.GetProperty("subject").GetString());

            using JsonDocument alreadyRegistered = JsonDocument.Parse(lines[2]);
            JsonElement alreadyRoot = alreadyRegistered.RootElement;
            Assert.Equal("already_registered", alreadyRoot.GetProperty("kind").GetString());
            Assert.Equal($"{settings.FrontendUrl}/login", alreadyRoot.GetProperty("link").GetString());

            using JsonDocument suspiciousLogin = JsonDocument.Parse(lines[3]);
            Assert.Equal("suspicious_login", suspiciousLogin.RootElement.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, suspiciousLogin.RootElement.GetProperty("link").ValueKind);

            string latestLinkPath = Path.Combine(directory, "latest-link.txt");
            Assert.Equal($"{settings.FrontendUrl}/reset?token={CanaryToken}\n", await File.ReadAllTextAsync(latestLinkPath));

            Assert.Contains(provider.Snapshot(), entry => entry.Contains("mailer.dev_outbox_written", StringComparison.Ordinal));
            Assert.DoesNotContain(provider.Snapshot(), entry => entry.Contains(CanaryRecipient, StringComparison.Ordinal) ||
                                                                entry.Contains(CanaryToken, StringComparison.Ordinal));

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(outboxPath));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(latestLinkPath));
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WriteFailureLogsOnlyTheErrorClass()
    {
        string directory = Path.Combine(Path.GetTempPath(), "argus-outbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        CapturingLoggerProvider provider = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
        try
        {
            AppSettings settings = Settings(directory);
            DevOutboxMailer mailer = new DevOutboxMailer(settings, factory.CreateLogger<DevOutboxMailer>(), padMs: 0);

            await mailer.SendVerificationAsync(CanaryRecipient, CanaryToken, settings.FrontendUrl);

            Assert.Contains(provider.Snapshot(), entry => entry.Contains("mailer.dev_outbox_failed", StringComparison.Ordinal) &&
                                                          entry.Contains("error_class=", StringComparison.Ordinal));
            Assert.DoesNotContain(provider.Snapshot(), entry => entry.Contains(CanaryRecipient, StringComparison.Ordinal) ||
                                                                entry.Contains(CanaryToken, StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static AppSettings Settings(string outboxPath) => new()
    {
        DatabaseUrl = "postgres://postgres@127.0.0.1:5432/argus",
        Host = "127.0.0.1",
        Port = 3001,
        ApiSecret = new string('a', 32),
        FrontendUrl = "http://127.0.0.1:3000",
        LogLevel = "info",
        LogFormat = "pretty",
        ResendApiKey = AppSettings.DevelopmentResendApiKey,
        ResendFrom = "local@example.test",
        DevMailOutboxPath = outboxPath,
        BillingWebhookSecret = new string('c', 32),
    };
}
#endif
