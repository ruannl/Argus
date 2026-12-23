using System.Net.Http.Headers;
using System.Text;
using argus.Server.Configuration;

namespace argus.Server.Mail;

public interface IMailer
{
    Task SendVerificationAsync(string recipient,
                               string rawToken,
                               string frontendUrl,
                               CancellationToken cancellationToken = default);

    Task SendPasswordResetAsync(string recipient,
                                string rawToken,
                                string frontendUrl,
                                CancellationToken cancellationToken = default);

    Task SendAlreadyRegisteredAsync(string recipient, string frontendUrl, CancellationToken cancellationToken = default);

    Task SendSuspiciousLoginAsync(string recipient, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resend delivery over HTTPS. Every step pads to a fixed floor so mail
/// latency does not become an account-existence oracle, and a short network
/// timeout keeps a slow provider from holding a request open. Delivery
/// failures are logged, never surfaced to the caller: the account flows stay
/// non-enumerating.
/// </summary>
public sealed class ResendMailer : IMailer
{
    private const string Endpoint = "https://api.resend.com/emails";
    internal const int AntiEnumerationPadMs = 750;
    private const int NetworkTimeoutMs = 2000;

    private static readonly HttpClient _sharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly AppSettings _settings;
    private readonly ILogger<ResendMailer> _logger;
    private readonly HttpClient _client;

    public ResendMailer(AppSettings settings, ILogger<ResendMailer> logger)
        : this(settings, logger, _sharedClient)
    {
    }

    internal ResendMailer(AppSettings settings, ILogger<ResendMailer> logger, HttpClient client)
    {
        _settings = settings;
        _logger = logger;
        _client = client;
    }

    public Task SendVerificationAsync(string recipient,
                                      string rawToken,
                                      string frontendUrl,
                                      CancellationToken cancellationToken = default)
    {
        MailContentMessage message = MailContent.Verification(frontendUrl, rawToken);

        return SendAsync(recipient, message.Subject, message.Text, message.Html, cancellationToken);
    }

    public Task SendPasswordResetAsync(string recipient,
                                       string rawToken,
                                       string frontendUrl,
                                       CancellationToken cancellationToken = default)
    {
        MailContentMessage message = MailContent.PasswordReset(frontendUrl, rawToken);

        return SendAsync(recipient, message.Subject, message.Text, message.Html, cancellationToken);
    }

    public Task SendAlreadyRegisteredAsync(string recipient, string frontendUrl, CancellationToken cancellationToken = default)
    {
        MailContentMessage message = MailContent.AlreadyRegistered(frontendUrl);

        return SendAsync(recipient, message.Subject, message.Text, message.Html, cancellationToken);
    }

    public Task SendSuspiciousLoginAsync(string recipient, CancellationToken cancellationToken = default)
    {
        MailContentMessage message = MailContent.SuspiciousLogin();

        return SendAsync(recipient, message.Subject, message.Text, message.Html, cancellationToken);
    }

    private async Task SendAsync(string recipient,
                                 string subject,
                                 string text,
                                 string html,
                                 CancellationToken cancellationToken)
    {
        var pad = Task.Delay(AntiEnumerationPadMs, CancellationToken.None);
        try
        {
            string payload = System.Text.Json.JsonSerializer.Serialize(new { from = _settings.ResendFrom, to = new[] { recipient }, subject, text, html, });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(NetworkTimeoutMs);

            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ResendApiKey);

            using var response = await _client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                // The recipient is account data; a rejected delivery is
                // identified by status alone so mail logs stay non-identifying.
                _logger.LogWarning("mailer.resend_rejected status={Status}", (int)response.StatusCode);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning("mailer.resend_unavailable error_class={ErrorClass}", exception.GetType().Name);
        }
        finally
        {
            await pad;
        }
    }
}
