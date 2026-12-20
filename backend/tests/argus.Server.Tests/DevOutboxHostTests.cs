#if DEBUG
using System.Net;
using System.Text;
using System.Text.Json;
using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace argus.Server.Tests;

public sealed class DevOutboxHostTests
{
    private const string ResetPassword = "kit-isolation-passphrase-7Qv2!mango-cobalt-reset";

    [Fact]
    public async Task SignupAndPasswordResetCompleteThroughTheLocalOutbox()
    {
        string email = $"outbox-{Guid.NewGuid():N}@example.test";
        string directory = Path.Combine(Path.GetTempPath(), "argus-outbox-host-" + Guid.NewGuid().ToString("N"));
        string outboxPath = Path.Combine(directory, "outbox.jsonl");
        string? previousOutbox = Environment.GetEnvironmentVariable("ARGUS_DEV_MAIL_OUTBOX");
        TestEnvironment.Configure();
        string? previousKey = Environment.GetEnvironmentVariable("ARGUS_RESEND_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("ARGUS_RESEND_API_KEY", AppSettings.DevelopmentResendApiKey);
            Environment.SetEnvironmentVariable("ARGUS_DEV_MAIL_OUTBOX", outboxPath);

            using var factory = new OutboxFactory();
            using HttpClient client = factory.CreateClient();

            HttpResponseMessage register = await client.SendAsync(PostJson("/v1/register", new { email }));
            Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

            JsonElement verification = await ReadOutboxEntryAsync(outboxPath, "verification", email);
            string verificationLink = verification.GetProperty("link").GetString()!;
            Assert.StartsWith($"{TestEnvironment.FrontendUrl}/verify?token=", verificationLink, StringComparison.Ordinal);
            string latestLinkPath = Path.Combine(directory, "latest-link.txt");
            Assert.Equal(verificationLink + "\n", await File.ReadAllTextAsync(latestLinkPath));
            string verificationToken = TokenFromLink(verificationLink);

            HttpResponseMessage verify = await client.SendAsync(PostJson("/v1/verify", new { token = verificationToken, password = TestEnvironment.GoodPassword }));
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);

            HttpResponseMessage login = await client.SendAsync(PostJson("/v1/login", new { email, password = TestEnvironment.GoodPassword }));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);

            HttpResponseMessage resetRequest = await client.SendAsync(PostJson("/v1/password/reset/request", new { email }));
            Assert.Equal(HttpStatusCode.Accepted, resetRequest.StatusCode);

            JsonElement reset = await ReadOutboxEntryAsync(outboxPath, "password_reset", email);
            string resetLink = reset.GetProperty("link").GetString()!;
            Assert.StartsWith($"{TestEnvironment.FrontendUrl}/reset?token=", resetLink, StringComparison.Ordinal);
            Assert.Equal(resetLink + "\n", await File.ReadAllTextAsync(latestLinkPath));
            string resetToken = TokenFromLink(resetLink);

            HttpResponseMessage resetPassword = await client.SendAsync(PostJson("/v1/password/reset", new { token = resetToken, password = ResetPassword }));
            Assert.Equal(HttpStatusCode.OK, resetPassword.StatusCode);

            HttpResponseMessage newLogin = await client.SendAsync(PostJson("/v1/login", new { email, password = ResetPassword }));
            Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);

            string logs = string.Join("\n", factory.LogCapture.Snapshot());
            Assert.DoesNotContain(email, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(verificationToken, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(resetToken, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(TestEnvironment.GoodPassword, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(ResetPassword, logs, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ARGUS_RESEND_API_KEY", previousKey);
            Environment.SetEnvironmentVariable("ARGUS_DEV_MAIL_OUTBOX", previousOutbox);
            await DeleteCustomerAsync(email);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static HttpRequestMessage PostJson(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(Brand.ApplicationSecretHeader, TestEnvironment.ApiSecret);
        request.Headers.Add("Origin", TestEnvironment.FrontendUrl);

        return request;
    }

    private static async Task<JsonElement> ReadOutboxEntryAsync(string path, string kind, string recipient)
    {
        string[] lines = await File.ReadAllLinesAsync(path);
        foreach (string line in lines)
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.GetProperty("kind").GetString() == kind && root.GetProperty("to").GetString() == recipient)
            {
                return root.Clone();
            }
        }

        throw new InvalidOperationException($"outbox entry not found: {kind}");
    }

    private static string TokenFromLink(string link)
    {
        Uri uri = new Uri(link);
        foreach (string pair in uri.Query.TrimStart('?').Split('&'))
        {
            int separator = pair.IndexOf('=');
            if (separator > 0 && pair[..separator] == "token")
            {
                return Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
        }

        throw new InvalidOperationException("link has no token");
    }

    private static async Task DeleteCustomerAsync(string email)
    {
        await using NpgsqlConnection connection = await DisposableTestCluster.OpenVerifiedAdminAsync(Environment.GetEnvironmentVariable("ARGUS_TEST_DATABASE_URL"));
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM sessions WHERE customer_id IN (SELECT id FROM customers WHERE canonical_email = @email);
            DELETE FROM email_verification_tokens WHERE customer_id IN (SELECT id FROM customers WHERE canonical_email = @email);
            DELETE FROM password_reset_tokens WHERE customer_id IN (SELECT id FROM customers WHERE canonical_email = @email);
            DELETE FROM customers WHERE canonical_email = @email;
            """;
        command.Parameters.AddWithValue("email", email);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class OutboxFactory : WebApplicationFactory<Program>
    {
        public CapturingLoggerProvider LogCapture { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPwnedScreener>();
                services.AddSingleton<IPwnedScreener>(new CleanPwnedScreener());
                services.AddSingleton<ILoggerProvider>(LogCapture);
                services.AddSingleton<IStartupFilter, TestRemoteIpStartupFilter>();
                foreach (ServiceDescriptor descriptor in services
                             .Where(item => item.ImplementationType == typeof(ImportCleanupService) ||
                                            item.ImplementationType == typeof(TransactionCleanupService))
                             .ToList())
                {
                    services.Remove(descriptor);
                }
            });
        }
    }

    private sealed class CleanPwnedScreener : IPwnedScreener
    {
        public Task<bool?> IsPwnedAsync(string password, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(false);
    }
}
#endif
