using System.Net;

namespace argus.Server.Mail;

/// <summary>
/// Builds the account mail used by every delivery channel. Resend and the
/// local development outbox share this text so captured links match the
/// messages real recipients receive.
/// </summary>
internal sealed record MailContentMessage(string Subject,
                                           string Text,
                                           string Html,
                                           string? Link);

internal static class MailContent
{
    public static string VerificationLink(string frontendUrl, string rawToken) =>
        $"{frontendUrl.TrimEnd('/')}/verify?token={Uri.EscapeDataString(rawToken)}";

    public static string PasswordResetLink(string frontendUrl, string rawToken) =>
        $"{frontendUrl.TrimEnd('/')}/reset?token={Uri.EscapeDataString(rawToken)}";

    public static string LoginLink(string frontendUrl) =>
        $"{frontendUrl.TrimEnd('/')}/login";

    public static MailContentMessage Verification(string frontendUrl, string rawToken)
    {
        string link = VerificationLink(frontendUrl, rawToken);

        return new MailContentMessage(
            "Verify your email address",
            $"Open this link to choose your password and verify your email address:\n\n{link}\n\nIf you did not request an account, you can ignore this message.",
            $"<p>Open this link to choose your password and verify your email address:</p><p><a href=\"{WebUtility.HtmlEncode(link)}\">Set password and verify email</a></p><p>If you did not request an account, you can ignore this message.</p>",
            link);
    }

    public static MailContentMessage PasswordReset(string frontendUrl, string rawToken)
    {
        string link = PasswordResetLink(frontendUrl, rawToken);

        return new MailContentMessage(
            "Reset your password",
            $"Use this link to choose a new password. It expires in one hour:\n\n{link}\n\nIf you did not request a reset, you can ignore this message.",
            $"<p>Use this link to choose a new password. It expires in one hour:</p><p><a href=\"{WebUtility.HtmlEncode(link)}\">Reset password</a></p><p>If you did not request a reset, you can ignore this message.</p>",
            link);
    }

    public static MailContentMessage AlreadyRegistered(string frontendUrl)
    {
        string link = LoginLink(frontendUrl);

        return new MailContentMessage(
            "Your account is already set up",
            $"An account already exists for this address. Sign in here:\n\n{link}",
            $"<p>An account already exists for this address. <a href=\"{WebUtility.HtmlEncode(link)}\">Sign in</a>.</p>",
            link);
    }

    public static MailContentMessage SuspiciousLogin() =>
        new MailContentMessage(
            "Suspicious sign-in attempts on your account",
            "We locked your account for a short time after several failed sign-in attempts. If this was not you, reset your password.",
            "<p>We locked your account for a short time after several failed sign-in attempts.</p><p>If this was not you, reset your password.</p>",
            null);
}
