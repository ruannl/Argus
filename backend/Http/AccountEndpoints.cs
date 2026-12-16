using System.Text;
using argus.Server.Billing;
using argus.Server.Configuration;
using argus.Server.Data;
using argus.Server.Mail;
using argus.Server.OperationalHealth;
using argus.Server.Security;

namespace argus.Server.Http;

/// <summary>
/// The frozen account HTTP surface. Health, me, login, logout, register,
/// verify, resend, password-reset request and consume. Every account handler
/// requires the trusted-frontend proof first and then independently validates
/// the acting user's opaque session.
/// </summary>
public sealed class AccountApi(AppSettings settings,
                               Store store,
                               Policy policy,
                               RateLimiter rateLimiter,
                               IPwnedScreener pwned,
                               IMailer mailer,
                               ILoggerFactory loggerFactory)
{
    private static readonly Lazy<string> _dummyPasswordHash = new(() => PasswordHasher.Hash(Tokens.NewToken()));

    private readonly ILogger _audit = loggerFactory.CreateLogger("audit");
    private readonly ILogger _logger = loggerFactory.CreateLogger("account");

    // Test-only ordering seam. It is never set from a request or environment
    // and cannot grant authority; the production path does not wait here.
    private readonly Func<Guid, CancellationToken, Task>? _beforeSessionIssuanceForTests = null;

    public void Map(WebApplication app)
    {
        app.MapGet("/health", Health);
        app.MapGet("/v1/me", MeAsync).Observe("account.current");
        app.MapPost("/v1/login", LoginAsync).Observe("account.login");
        app.MapPost("/v1/logout", LogoutAsync).Observe("account.logout");
        app.MapPost("/v1/register", RegisterAsync).Observe("account.register");
        app.MapPost("/v1/verify", VerifyAsync).Observe("account.verify");
        app.MapPost("/v1/verification/resend", ResendVerificationAsync).Observe("account.resend_verification");
        app.MapPost("/v1/password/reset/request", RequestPasswordResetAsync).Observe("account.request_password_reset");
        app.MapPost("/v1/password/reset", ResetPasswordAsync).Observe("account.reset_password");
        app.MapPost("/v1/billing/webhook", BillingWebhookAsync).Observe("billing.webhook");
    }

    private IResult? Guard(HttpContext context)
    {
        if (!Trust.OriginValid(context, settings))
        {
            return Errors.OriginRejected();
        }

        return Trust.ApplicationSecretValid(context, settings) ? null : Errors.Unauthorized();
    }

    private IResult Health(HttpContext context) =>
        Trust.OriginValid(context, settings)
            ? Results.Json(new { status = "ok" })
            : Errors.OriginRejected();

    private async Task<IResult> MeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        string? rawToken = Trust.SessionToken(context);
        if (rawToken is null)
        {
            return Errors.Unauthorized();
        }

        var customerId = await store.ValidateAndTouchSessionAsync(Tokens.HashToken(rawToken), cancellationToken);
        if (customerId is null)
        {
            return Errors.Unauthorized();
        }

        var customer = await store.FindCustomerByIdAsync(customerId.Value, cancellationToken);
        if (customer is not null)
        {
            OperationalHealthCustomer.Set(context, customerId.Value);
        }

        return customer is null ? Errors.Unauthorized() : Results.Json(AccountResponse.From(customer));
    }

    private async Task<IResult> LoginAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<LoginRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return Errors.InvalidRequest();
        }

        var request = parsed.Value!;

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string? canonicalEmail = policy.CanonicalizeEmail(request.Email);
        string loginKey = canonicalEmail ?? StableKey(request.Email ?? string.Empty);
        if (!rateLimiter.CheckLogin(loginKey))
        {
            return Errors.RateLimited();
        }

        CustomerRecord? customer = null;
        Exception? lookupError = null;
        try
        {
            if (canonicalEmail is not null)
            {
                customer = await store.FindCustomerByEmailAsync(canonicalEmail, cancellationToken);
            }
        }
        catch (Exception exception)
        {
            lookupError = exception;
        }

        // Oversized passwords are replaced before hashing; the verify still runs
        // so an unknown email and a real one cost the same.
        string passwordForVerify =
            request.Password is not null && Encoding.UTF8.GetByteCount(request.Password) > 1024
                ? "\0"
                : request.Password ?? string.Empty;
        string hashToVerify = customer is { EmailVerifiedAt: not null } ? customer.PasswordHash : _dummyPasswordHash.Value;
        bool passwordMatches = PasswordHasher.Verify(passwordForVerify, hashToVerify);

        if (lookupError is not null)
        {
            _logger.LogError(lookupError, "login lookup failed");
            return Errors.Internal();
        }

        if (customer is null)
        {
            _audit.LogInformation("audit.login_failure reason={Reason}", "unknown_email");
            return Errors.InvalidCredentials();
        }

        if (customer.LockedUntil is { } lockedUntil && lockedUntil > DateTime.UtcNow)
        {
            _audit.LogInformation("audit.login_failure customer_id={CustomerId} reason={Reason}", customer.Id, "locked");
            return Errors.InvalidCredentials();
        }

        if (!passwordMatches || customer.EmailVerifiedAt is null || customer.SubscriberActivatedAt is null)
        {
            string reason = !passwordMatches ? "invalid_credentials" : "not_verified_or_active";
            _audit.LogInformation("audit.login_failure customer_id={CustomerId} reason={Reason}", customer.Id, reason);

            // Only accounts that can actually sign in accumulate lockout
            // failures; counting onboarding failures would let an attacker
            // pre-lock a victim.
            bool loginable = customer.EmailVerifiedAt is not null && customer.SubscriberActivatedAt is not null;
            if (loginable && await store.RecordFailedLoginAsync(customer.Id, cancellationToken))
            {
                _audit.LogWarning("audit.account_locked customer_id={CustomerId}", customer.Id);
                try
                {
                    await mailer.SendSuspiciousLoginAsync(customer.CanonicalEmail, cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "suspicious-login mailer step failed");
                }
            }
            return Errors.InvalidCredentials();
        }

        if (_beforeSessionIssuanceForTests is { } beforeIssuance)
        {
            await beforeIssuance(customer.Id, cancellationToken);
        }

        var issued = await store.CreateSessionForVerifiedHashAsync(customer.Id, hashToVerify, cancellationToken);
        if (issued is null)
        {
            _audit.LogInformation("audit.login_failure customer_id={CustomerId} reason={Reason}", customer.Id, "invalid_credentials");
            return Errors.InvalidCredentials();
        }
        var (token, expiresAt) = issued.Value;
        OperationalHealthCustomer.Set(context, customer.Id);
        _audit.LogInformation("audit.login_success customer_id={CustomerId}", customer.Id);

        return Results.Json(new LoginResponse(token, Timestamps.Format(expiresAt)), statusCode: 200);
    }

    private async Task<IResult> LogoutAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        string? rawToken = Trust.SessionToken(context);
        if (rawToken is null)
        {
            return Errors.Unauthorized();
        }

        var customerId = await store.RevokeSessionAsync(Tokens.HashToken(rawToken), cancellationToken);
        if (customerId is { } id)
        {
            OperationalHealthCustomer.Set(context, id);
            _audit.LogInformation("audit.logout customer_id={CustomerId}", id);
        }

        return Results.StatusCode(204);
    }

    private async Task<IResult> RegisterAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<RegisterRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return Errors.InvalidRequest();
        }

        var request = parsed.Value!;

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string? canonicalEmail = policy.CanonicalizeEmail(request.Email);
        if (canonicalEmail is null)
        {
            return Errors.InvalidRequest();
        }

        if (!rateLimiter.CheckEmail(canonicalEmail))
        {
            return Errors.RateLimited();
        }

        Task responseFloor = Task.Delay(ResendMailer.AntiEnumerationPadMs, CancellationToken.None);
        var (customerId, rawToken, created, verified) = (await store.IssueVerificationAsync(canonicalEmail, createIfMissing: true, cancellationToken))!.Value;
        if (rawToken is null)
        {
            await SafeMail(() => mailer.SendAlreadyRegisteredAsync(canonicalEmail, settings.FrontendUrl, cancellationToken));
            _audit.LogInformation("audit.register customer_id={CustomerId} outcome={Outcome}", customerId, verified ? "already_verified" : "not_eligible");
        }
        else
        {
            await SafeMail(() => mailer.SendVerificationAsync(canonicalEmail, rawToken, settings.FrontendUrl, cancellationToken));
            _audit.LogInformation("audit.register customer_id={CustomerId} outcome={Outcome}", customerId, created ? "created" : "token_rotated");
        }

        await responseFloor;
        return Results.Json(new { status = "accepted" }, statusCode: 202);
    }

    private async Task<IResult> ResendVerificationAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<ResendRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return Errors.InvalidRequest();
        }

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string? canonicalEmail = policy.CanonicalizeEmail(parsed.Value!.Email);
        if (canonicalEmail is null)
        {
            return Errors.InvalidRequest();
        }

        if (!rateLimiter.CheckEmail(canonicalEmail))
        {
            return Errors.RateLimited();
        }

        // Same response floor as the reset request: the unknown-email branch
        // performs no egress, so without it the two branches are separable by
        // timing. Mail delivery pads itself; this wait overlaps that pad.
        Task responseFloor = Task.Delay(ResendMailer.AntiEnumerationPadMs, CancellationToken.None);

        var issuance = await store.IssueVerificationAsync(canonicalEmail, createIfMissing: false, cancellationToken);
        if (issuance is { } existing)
        {
            await SafeMail(() => existing.RawToken is { } token
                ? mailer.SendVerificationAsync(canonicalEmail, token, settings.FrontendUrl, cancellationToken)
                : mailer.SendAlreadyRegisteredAsync(canonicalEmail, settings.FrontendUrl, cancellationToken));
        }
        // Unknown email: no egress, identical accepted response.

        await responseFloor;
        return Results.Json(new { status = "accepted" }, statusCode: 202);
    }

    private async Task<IResult> RequestPasswordResetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<PasswordResetRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return Errors.InvalidRequest();
        }

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string? canonicalEmail = policy.CanonicalizeEmail(parsed.Value!.Email);
        string rateLimitKey = canonicalEmail ?? StableKey(parsed.Value.Email ?? string.Empty);
        if (!rateLimiter.CheckResetRequest(rateLimitKey))
        {
            return Errors.RateLimited();
        }

        // The response floor starts before the lookup so both branches return at
        // the same time. Known accounts additionally await delivery, which has
        // its own anti-enumeration pad; the floor then overlaps that wait.
        Task responseFloor = Task.Delay(ResendMailer.AntiEnumerationPadMs, CancellationToken.None);

        if (canonicalEmail is not null)
        {
            var outcome = await store.RequestPasswordResetAsync(canonicalEmail, cancellationToken);
            if (outcome is ResetRequestOutcome.Issued issued)
            {
                _audit.LogInformation("audit.password_reset_requested customer_id={CustomerId}", issued.CustomerId);
                await SafeMail(() => mailer.SendPasswordResetAsync(issued.Recipient, issued.RawToken, settings.FrontendUrl, cancellationToken));
            }
            // Shade: unknown or unverified email gets no reset link.
        }

        await responseFloor;
        return Results.Json(new { status = "accepted" }, statusCode: 202);
    }

    private async Task<IResult> ResetPasswordAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<PasswordResetConsumeRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return parsed.UnknownField ? Errors.InvalidRequest() : Errors.InvalidToken();
        }

        var request = parsed.Value!;

        if (!Tokens.HasValidShape(request.Token))
        {
            return Errors.InvalidToken();
        }

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string tokenHash = Tokens.HashToken(request.Token!);
        if (!rateLimiter.CheckResetConsume(tokenHash))
        {
            return Errors.RateLimited();
        }

        string? passwordHash = await HashAcceptedPasswordAsync(request.Password, cancellationToken);
        if (passwordHash is null)
        {
            return Errors.InvalidRequest();
        }

        var customerId = await store.ConsumePasswordResetAsync(tokenHash, passwordHash, cancellationToken);
        if (customerId is null)
        {
            return Errors.InvalidToken();
        }

        OperationalHealthCustomer.Set(context, customerId.Value);
        _audit.LogInformation("audit.password_reset_consumed customer_id={CustomerId}", customerId.Value);

        return Results.Json(new { status = "reset" });
    }

    private async Task<IResult> VerifyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (Guard(context) is { } failure)
        {
            return failure;
        }

        var parsed = await JsonBody.ReadAsync<VerifyRequest>(context.Request, cancellationToken);
        if (!parsed.Parsed)
        {
            return parsed.UnknownField ? Errors.InvalidRequest() : Errors.InvalidToken();
        }

        var request = parsed.Value!;

        if (!Tokens.HasValidShape(request.Token))
        {
            return Errors.InvalidToken();
        }

        string? peerIp = context.Connection.RemoteIpAddress?.ToString();
        if (peerIp is not null && !rateLimiter.CheckIp(peerIp))
        {
            return Errors.RateLimited();
        }

        string tokenHash = Tokens.HashToken(request.Token!);
        if (!rateLimiter.CheckVerifyToken(tokenHash))
        {
            return Errors.RateLimited();
        }

        if (!await store.HasLiveVerificationTokenAsync(tokenHash, cancellationToken))
        {
            return Errors.InvalidToken();
        }

        string? passwordHash = await HashAcceptedPasswordAsync(request.Password, cancellationToken);
        if (passwordHash is null)
        {
            return Errors.InvalidRequest();
        }

        var customerId = await store.CompleteSignupAsync(tokenHash, passwordHash, cancellationToken);
        if (customerId is null)
        {
            return Errors.InvalidToken();
        }

        OperationalHealthCustomer.Set(context, customerId.Value);
        _audit.LogInformation("audit.verify customer_id={CustomerId}", customerId.Value);

        return Results.Json(new { status = "verified" });
    }

    /// <summary>
    /// Provider webhook. Authentication is the provider's own HMAC signature,
    /// not the application secret: providers call this URL directly, not
    /// through the frontend. Signature failure 401, malformed 400, apply
    /// failure 500, otherwise 200 with an empty body.
    /// </summary>
    private async Task<IResult> BillingWebhookAsync(HttpContext context, CancellationToken cancellationToken)
    {
        string body;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8))
        {
            body = await reader.ReadToEndAsync(cancellationToken);
        }

        string signature = context.Request.Headers[BillingEvents.WebhookSignatureHeader].ToString();
        if (!BillingEvents.VerifyWebhook(body, signature, settings.BillingWebhookSecret))
        {
            return Results.StatusCode(401);
        }

        if (!BillingEvents.TryParseEvent(body, out string? eventType, out var customerId, out var nextBillingAt))
        {
            return Results.StatusCode(400);
        }

        try
        {
            await store.ApplyBillingEventAsync(eventType, customerId, nextBillingAt, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "billing event apply failed");
            return Results.StatusCode(500);
        }

        _audit.LogInformation("audit.billing_event customer_id={CustomerId} event_kind={EventKind}", customerId, eventType);

        return Results.Ok();
    }

    private async Task<string?> HashAcceptedPasswordAsync(string? password, CancellationToken cancellationToken)
    {
        if (!policy.ValidatePassword(password))
        {
            return null;
        }

        bool? pwnedResult = await ScreenPasswordAsync(password!, cancellationToken);
        if (pwnedResult is true)
        {
            _audit.LogWarning("audit.password_pwned");
            return null;
        }
        if (pwnedResult is null)
        {
            _audit.LogWarning("audit.pwned_check_unavailable");
        }

        return PasswordHasher.Hash(password!);
    }

    private async Task<bool?> ScreenPasswordAsync(string password, CancellationToken cancellationToken)
    {
        try
        {
            return await pwned.IsPwnedAsync(password, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "pwned screening unavailable");
            return null;
        }
    }

    private async Task SafeMail(Func<Task> send)
    {
        try
        {
            await send();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "mailer step failed");
        }
    }

    /// <summary>
    /// Rate-limit keys use the canonical email when valid, else a bounded
    /// stable digest so oversized or malformed input cannot grow the buckets.
    /// </summary>
    private static string StableKey(string value)
    {
        string normalized = value.Trim().ToLowerInvariant();

        return Encoding.UTF8.GetByteCount(normalized) > 320 ? Tokens.HashToken(normalized) : normalized;
    }
}

public sealed record AccountResponse(Guid Id,
                                     string Email,
                                     bool EmailVerified,
                                     bool SubscriberActive,
                                     string? SubscriptionStartedAt,
                                     string? NextBillingAt,
                                     bool Lifetime,
                                     bool Admin)
{
    public static AccountResponse From(CustomerRecord customer) => new(
        customer.Id,
        customer.CanonicalEmail,
        customer.EmailVerifiedAt is not null,
        customer.SubscriberActivatedAt is not null,
        customer.SubscriberActivatedAt is { } started ? Timestamps.Format(started) : null,
        customer.NextBillingAt is { } next ? Timestamps.Format(next) : null,
        customer.IsLifetime,
        customer.IsAdmin);
}
