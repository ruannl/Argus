#if DEBUG
using System.Text;
using System.Text.Json;
using argus.Server.Configuration;

namespace argus.Server.Mail;

/// <summary>
/// Local-development mail sink. Appends each outgoing account message to a
/// git-ignored JSON-lines outbox so verification and reset links can be opened
/// without a mailbox. AppSettings refuses to enable this sink unless the host
/// uses a loopback frontend origin, a local database and the development
/// Resend placeholder key.
/// </summary>
public sealed class DevOutboxMailer : IMailer
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly string _outboxPath;
    private readonly string _latestLinkPath;
    private readonly ILogger<DevOutboxMailer> _logger;
    private readonly int _padMs;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public DevOutboxMailer(AppSettings settings, ILogger<DevOutboxMailer> logger)
        : this(settings, logger, ResendMailer.AntiEnumerationPadMs)
    {
    }

    internal DevOutboxMailer(AppSettings settings, ILogger<DevOutboxMailer> logger, int padMs)
    {
        _outboxPath = settings.DevMailOutboxPath ?? throw new InvalidOperationException("ARGUS_DEV_MAIL_OUTBOX is not configured");
        _latestLinkPath = Path.Combine(Path.GetDirectoryName(_outboxPath) ?? string.Empty, "latest-link.txt");
        _logger = logger;
        _padMs = padMs;
    }

    public Task SendVerificationAsync(string recipient,
                                      string rawToken,
                                      string frontendUrl,
                                      CancellationToken cancellationToken = default) =>
        WriteAsync("verification", recipient, MailContent.Verification(frontendUrl, rawToken), cancellationToken);

    public Task SendPasswordResetAsync(string recipient,
                                       string rawToken,
                                       string frontendUrl,
                                       CancellationToken cancellationToken = default) =>
        WriteAsync("password_reset", recipient, MailContent.PasswordReset(frontendUrl, rawToken), cancellationToken);

    public Task SendAlreadyRegisteredAsync(string recipient, string frontendUrl, CancellationToken cancellationToken = default) =>
        WriteAsync("already_registered", recipient, MailContent.AlreadyRegistered(frontendUrl), cancellationToken);

    public Task SendSuspiciousLoginAsync(string recipient, CancellationToken cancellationToken = default) =>
        WriteAsync("suspicious_login", recipient, MailContent.SuspiciousLogin(), cancellationToken);

    private async Task WriteAsync(string kind, string recipient, MailContentMessage message, CancellationToken cancellationToken)
    {
        Task pad = Task.Delay(_padMs, CancellationToken.None);
        try
        {
            var entry = new DevOutboxEntry(DateTime.UtcNow, kind, recipient, message.Subject, message.Text, message.Html, message.Link);
            string line = JsonSerializer.Serialize(entry, _jsonOptions) + "\n";

            await _writeGate.WaitAsync(cancellationToken);
            try
            {
                EnsureDirectory();
                await WriteFileAsync(_outboxPath, line, FileMode.Append, cancellationToken);
                if (message.Link is not null && kind is "verification" or "password_reset")
                {
                    await WriteFileAsync(_latestLinkPath, message.Link + "\n", FileMode.Create, cancellationToken);
                }
            }
            finally
            {
                _writeGate.Release();
            }

            _logger.LogDebug("mailer.dev_outbox_written kind={Kind}", kind);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("mailer.dev_outbox_failed error_class={ErrorClass}", exception.GetType().Name);
        }
        finally
        {
            await pad;
        }
    }

    private void EnsureDirectory()
    {
        string? directory = Path.GetDirectoryName(_outboxPath);
        if (string.IsNullOrEmpty(directory) || Directory.Exists(directory))
        {
            return;
        }

        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task WriteFileAsync(string path, string content, FileMode mode, CancellationToken cancellationToken)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.Read,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var stream = new FileStream(path, options);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(content);
        // Intentional local-development capture: this type is compiled only in
        // Debug builds and AppSettings requires the development placeholder key,
        // a loopback frontend origin and a local database. The outbox file is
        // owner-only and git-ignored.
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private sealed record DevOutboxEntry(DateTime SentAt,
                                         string Kind,
                                         string To,
                                         string Subject,
                                         string Text,
                                         string Html,
                                         string? Link);
}
#endif
