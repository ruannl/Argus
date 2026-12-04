using System.Net;
using argus.Server.Configuration;
using argus.Server.Mail;
using Microsoft.Extensions.Logging;

namespace argus.Server.Tests;

public sealed class MailerPrivacyTests
{
    private const string CanaryRecipient = "canary-recipient@example.test";

    [Fact]
    public async Task RejectedDeliveryDoesNotLogTheRecipient()
    {
        CapturingLoggerProvider provider = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
        using HttpClient client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        ResendMailer mailer = new ResendMailer(Settings(), factory.CreateLogger<ResendMailer>(), client);

        await mailer.SendVerificationAsync(CanaryRecipient, "raw-token", "https://app.example.test");

        Assert.DoesNotContain(provider.Snapshot(), entry => entry.Contains(CanaryRecipient, StringComparison.Ordinal));
        Assert.Contains(provider.Snapshot(), entry => entry.Contains("mailer.resend_rejected", StringComparison.Ordinal) &&
                                                      entry.Contains("502", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeliveryExceptionDoesNotLogTheRecipient()
    {
        CapturingLoggerProvider provider = new CapturingLoggerProvider();
        using ILoggerFactory factory = LoggerFactory.Create(builder => builder.AddProvider(provider).SetMinimumLevel(LogLevel.Debug));
        using HttpClient client = new HttpClient(new ThrowingHandler(new HttpRequestException("connection refused")));
        ResendMailer mailer = new ResendMailer(Settings(), factory.CreateLogger<ResendMailer>(), client);

        await mailer.SendVerificationAsync(CanaryRecipient, "raw-token", "https://app.example.test");

        Assert.DoesNotContain(provider.Snapshot(), entry => entry.Contains(CanaryRecipient, StringComparison.Ordinal));
        Assert.Contains(provider.Snapshot(), entry => entry.Contains("mailer.resend_unavailable", StringComparison.Ordinal) &&
                                                      entry.Contains("HttpRequestException", StringComparison.Ordinal));
    }

    private static AppSettings Settings() => new()
    {
        DatabaseUrl = "postgres://postgres@127.0.0.1:5432/argus",
        Host = "127.0.0.1",
        Port = 3001,
        ApiSecret = new string('a', 32),
        FrontendUrl = "https://app.example.test",
        LogLevel = "info",
        LogFormat = "pretty",
        ResendApiKey = new string('b', 20),
        ResendFrom = "local@example.test",
        BillingWebhookSecret = new string('c', 32),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(error);
    }
}
