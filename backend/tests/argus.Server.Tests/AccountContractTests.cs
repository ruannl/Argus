using System.Diagnostics;
using System.Net;
using System.Text.Json;
using argus.Server.Security;
using Npgsql;

namespace argus.Server.Tests;

public sealed class AccountContractTests(KitFactory factory) : ApiTestBase(factory)
{
    [Fact]
    public async Task Health_ReturnsOk_And_RejectsWrongOrigin()
    {
        var ok = await SendAsync(Get("/health"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("ok", (await BodyAsync(ok)).GetProperty("status").GetString());

        var rejected = await SendAsync(Get("/health", origin: "http://evil.test"));
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.Equal(string.Empty, await rejected.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AccountEndpoints_RequireTheApplicationSecret()
    {
        var missing = await SendAsync(Get("/v1/me", secret: null));
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("unauthorized", await ErrorKindAsync(missing));

        var wrong = await SendAsync(Get("/v1/me", secret: "wrong-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        var register = await SendAsync(Post("/v1/register", Json(new { email = UniqueEmail() }), secret: null));
        Assert.Equal(HttpStatusCode.Unauthorized, register.StatusCode);

        var verify = await SendAsync(Post("/v1/verify", Json(new { token = Tokens.NewToken(), password = TestEnvironment.GoodPassword }), secret: null));
        Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
    }

    [Fact]
    public async Task Me_ReturnsExactSnakeCaseFields_AndRejectsRevokedSession()
    {
        var email = UniqueEmail();
        var session = await RegisterVerifyLoginAsync(email);

        var me = await SendAsync(Get("/v1/me", session: session));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var body = await BodyAsync(me);

        var names = body.EnumerateObject().Select(property => property.Name).OrderBy(name => name).ToArray();
        Assert.Equal(["admin", "email", "email_verified", "id", "lifetime", "next_billing_at", "subscriber_active", "subscription_started_at"], names);
        Assert.Equal(email, body.GetProperty("email").GetString());
        Assert.True(body.GetProperty("email_verified").GetBoolean());
        Assert.True(body.GetProperty("subscriber_active").GetBoolean());
        Assert.False(body.GetProperty("admin").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("next_billing_at").ValueKind);

        var logout = await SendAsync(Post("/v1/logout", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(string.Empty, await logout.Content.ReadAsStringAsync());

        var afterLogout = await SendAsync(Get("/v1/me", session: session));
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);

        var logoutAgain = await SendAsync(Post("/v1/logout", string.Empty, session: session));
        Assert.Equal(HttpStatusCode.NoContent, logoutAgain.StatusCode);
    }

    [Fact]
    public async Task Register_IsNonEnumerating_Idempotent_AndRejectsUnknownFields()
    {
        var email = UniqueEmail();
        var first = await SendAsync(Post("/v1/register", Json(new { email })));
        var second = await SendAsync(Post("/v1/register", Json(new { email })));
        Assert.Equal(string.Empty, await StringScalarAsync("SELECT password_hash FROM customers"));
        string token = Factory.Mailer.LastToken("verification", email)!;
        await VerifyAsync(token);
        var existing = await SendAsync(Post("/v1/register", Json(new { email })));

        foreach (HttpResponseMessage response in new[] { first, second, existing })
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal("""{"status":"accepted"}""", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, Factory.Mailer.Count("verification", email));
        Assert.Equal(1, Factory.Mailer.Count("already-registered", email));
        Assert.Equal(1, await CountRowsAsync("customers"));

        using HttpResponseMessage login = await SendAsync(Post("/v1/login", Json(new { email, password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var unknown = await SendAsync(Post("/v1/register", Json(new { email = UniqueEmail(), extra = 1 })));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(unknown));
    }

    [Fact]
    public async Task PendingPrivilegedAccountsReceiveNoVerificationLink()
    {
        string adminEmail = UniqueEmail();
        string lifetimeEmail = UniqueEmail();
        string existingHash = PasswordHasher.Hash(TestEnvironment.GoodPassword);
        await using (NpgsqlConnection connection = await Factory.CreateDb().OpenAsync())
        {
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO customers (id, canonical_email, password_hash, is_admin, is_lifetime, created_at, updated_at)
                VALUES (@admin_id, @admin_email, @hash, TRUE, FALSE, NOW(), NOW()),
                       (@lifetime_id, @lifetime_email, @hash, FALSE, TRUE, NOW(), NOW());
                """;
            command.Parameters.AddWithValue("admin_id", Guid.NewGuid());
            command.Parameters.AddWithValue("admin_email", adminEmail);
            command.Parameters.AddWithValue("lifetime_id", Guid.NewGuid());
            command.Parameters.AddWithValue("lifetime_email", lifetimeEmail);
            command.Parameters.AddWithValue("hash", existingHash);
            await command.ExecuteNonQueryAsync();
        }

        foreach (string email in new[] { adminEmail, lifetimeEmail })
        {
            using HttpResponseMessage register = await SendAsync(Post("/v1/register", Json(new { email })));
            Assert.Equal(HttpStatusCode.Accepted, register.StatusCode);

            using HttpResponseMessage resend = await SendAsync(Post("/v1/verification/resend", Json(new { email })));
            Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);
        }

        // No link is issued, so no issued token can fail completion later.
        Assert.Equal(0, await CountWhereAsync("email_verification_tokens", "TRUE"));
        Assert.Equal(0, await CountWhereAsync("customers", "email_verified_at IS NOT NULL OR subscriber_activated_at IS NOT NULL"));
        foreach (string email in new[] { adminEmail, lifetimeEmail })
        {
            Assert.Equal(0, Factory.Mailer.Count("verification", email));
            Assert.Equal(2, Factory.Mailer.Count("already-registered", email));
        }

        Assert.Equal(2, Factory.LogCapture.Snapshot().Count(line =>
            line.Contains("audit.register", StringComparison.Ordinal) &&
            line.Contains("outcome=not_eligible", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Register_RejectsPasswordsAndInvalidEmail()
    {
        var legacyRequest = await SendAsync(Post("/v1/register", Json(new { email = UniqueEmail(), password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.BadRequest, legacyRequest.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(legacyRequest));

        var badEmail = await SendAsync(Post("/v1/register", Json(new { email = "not-an-email" })));
        Assert.Equal(HttpStatusCode.BadRequest, badEmail.StatusCode);
        Assert.Equal(0, await CountRowsAsync("customers"));
    }

    [Fact]
    public async Task Verify_Activates_RejectsReplay_AndParseErrors()
    {
        var email = UniqueEmail();
        var token = await RegisterAsync(email);

        var unknownField = await SendAsync(Post("/v1/verify", Json(new { token, extra = "x" })));
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(unknownField));

        var missing = await SendAsync(Post("/v1/verify", "{}"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("invalid_token", await ErrorKindAsync(missing));

        var malformed = await SendAsync(Post("/v1/verify", Json(new { token = "abc" })));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("invalid_token", await ErrorKindAsync(malformed));

        string password = TestEnvironment.GoodPassword;
        var verified = await SendAsync(Post("/v1/verify", Json(new { token, password })));
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        Assert.Equal("verified", (await BodyAsync(verified)).GetProperty("status").GetString());

        var replay = await SendAsync(Post("/v1/verify", Json(new { token, password })));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal("invalid_token", await ErrorKindAsync(replay));
    }

    [Fact]
    public async Task PendingLegacyAccountCannotActivateUntilTheMailboxOwnerChoosesAPassword()
    {
        string email = UniqueEmail();
        string token = Tokens.NewToken();
        const string priorPassword = "legacy-signup-passphrase-7Wj4!citron-maple";
        Guid customerId = Guid.NewGuid();
        await using (NpgsqlConnection connection = await Factory.CreateDb().OpenAsync())
        {
            await using NpgsqlCommand command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO customers (id, canonical_email, password_hash, created_at, updated_at)
                VALUES (@customer_id, @email, @password_hash, NOW(), NOW());
                INSERT INTO email_verification_tokens (id, customer_id, token_hash, expires_at, created_at)
                VALUES (@token_id, @customer_id, @token_hash, NOW() + INTERVAL '1 hour', NOW());
                """;
            command.Parameters.AddWithValue("customer_id", customerId);
            command.Parameters.AddWithValue("email", email);
            command.Parameters.AddWithValue("password_hash", PasswordHasher.Hash(priorPassword));
            command.Parameters.AddWithValue("token_id", Guid.NewGuid());
            command.Parameters.AddWithValue("token_hash", Tokens.HashToken(token));
            await command.ExecuteNonQueryAsync();
        }

        using HttpResponseMessage tokenOnly = await SendAsync(Post("/v1/verify", Json(new { token })));
        Assert.Equal(HttpStatusCode.BadRequest, tokenOnly.StatusCode);
        Assert.Equal(0, await CountWhereAsync("customers", "email_verified_at IS NOT NULL OR subscriber_activated_at IS NOT NULL"));
        Assert.Equal(0, await CountWhereAsync("email_verification_tokens", "consumed_at IS NOT NULL"));

        string password = TestEnvironment.GoodPassword;
        using HttpResponseMessage completed = await SendAsync(Post("/v1/verify", Json(new { token, password })));
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        using HttpResponseMessage priorLogin = await SendAsync(Post("/v1/login", Json(new { email, password = priorPassword })));
        Assert.Equal(HttpStatusCode.Unauthorized, priorLogin.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorKindAsync(priorLogin));

        using HttpResponseMessage verifiedLogin = await SendAsync(Post("/v1/login", Json(new { email, password })));
        Assert.Equal(HttpStatusCode.OK, verifiedLogin.StatusCode);
    }

    [Fact]
    public async Task Verify_RejectsWeakAndScreenedPasswordsWithoutConsumingTheLink()
    {
        string token = await RegisterAsync(UniqueEmail());
        foreach (string password in new[] { "short", "Password123", TestEnvironment.ScreenedPassword })
        {
            using HttpResponseMessage rejected = await SendAsync(Post("/v1/verify", Json(new { token, password })));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("invalid_request", await ErrorKindAsync(rejected));
        }

        Assert.Equal(0, await CountWhereAsync("email_verification_tokens", "consumed_at IS NOT NULL"));
        await VerifyAsync(token);
    }

    [Fact]
    public async Task Verify_RejectsUnknownAndExpiredLinksBeforePasswordScreening()
    {
        string expired = await RegisterAsync(UniqueEmail());
        await ExecuteSqlAsync("UPDATE email_verification_tokens SET expires_at = NOW() - INTERVAL '1 minute'");

        foreach (string token in new[] { Tokens.NewToken(), expired })
        {
            using HttpResponseMessage rejected = await SendAsync(Post("/v1/verify", Json(new { token, password = TestEnvironment.ScreenedPassword })));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("invalid_token", await ErrorKindAsync(rejected));
        }

        Assert.Equal(0, await CountWhereAsync("email_verification_tokens", "consumed_at IS NOT NULL"));
        Assert.Equal(0, await CountWhereAsync("customers", "email_verified_at IS NOT NULL"));
    }

    [Fact]
    public async Task ResendInvalidatesTheOldLinkAndConcurrentVerificationInstallsOnlyOnePassword()
    {
        string email = UniqueEmail();
        string originalToken = await RegisterAsync(email);
        using HttpResponseMessage resend = await SendAsync(Post("/v1/verification/resend", Json(new { email })));
        Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);
        string token = Factory.Mailer.LastToken("verification", email)!;
        Assert.NotEqual(originalToken, token);

        string password = TestEnvironment.GoodPassword;
        using HttpResponseMessage rotated = await SendAsync(Post("/v1/verify", Json(new { token = originalToken, password })));
        Assert.Equal("invalid_token", await ErrorKindAsync(rotated));

        const string otherPassword = "different-setup-passphrase-4Hp9!opal-cabin";
        HttpResponseMessage[] results = await Task.WhenAll(
            SendAsync(Post("/v1/verify", Json(new { token, password }))),
            SendAsync(Post("/v1/verify", Json(new { token, password = otherPassword }))));
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        HttpResponseMessage rejected = Assert.Single(results, response => response.StatusCode == HttpStatusCode.BadRequest);
        Assert.Equal("invalid_token", await ErrorKindAsync(rejected));
        string installedHash = (await StringScalarAsync("SELECT password_hash FROM customers"))!;
        Assert.Equal(results[0].StatusCode == HttpStatusCode.OK, PasswordHasher.Verify(password, installedHash));
        Assert.Equal(results[1].StatusCode == HttpStatusCode.OK, PasswordHasher.Verify(otherPassword, installedHash));
    }

    [Fact]
    public async Task Login_FailsBeforeVerification_SucceedsAfter()
    {
        var email = UniqueEmail();
        var verificationToken = await RegisterAsync(email);

        var before = await SendAsync(Post("/v1/login", Json(new { email, password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.Unauthorized, before.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorKindAsync(before));

        await VerifyAsync(verificationToken);

        var after = await SendAsync(Post("/v1/login", Json(new { email, password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        var body = await BodyAsync(after);
        Assert.Equal(64, body.GetProperty("token").GetString()!.Length);
        Assert.True(DateTime.TryParse(body.GetProperty("expires_at").GetString(), out _));

        var wrongPassword = await SendAsync(Post("/v1/login", Json(new { email, password = "definitely-wrong-password" })));
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorKindAsync(wrongPassword));

        var unknownEmail = await SendAsync(Post("/v1/login", Json(new { email = UniqueEmail(), password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.Unauthorized, unknownEmail.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorKindAsync(unknownEmail));

        var unknownField = await SendAsync(Post("/v1/login", Json(new { email, password = TestEnvironment.GoodPassword, extra = 1 })));
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(unknownField));
    }

    [Fact]
    public async Task Login_Lockout_AfterFiveFailures()
    {
        var email = UniqueEmail();
        await RegisterVerifyLoginAsync(email);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failure = await SendAsync(Post("/v1/login", Json(new { email, password = "definitely-wrong-password" })));
            Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        }

        // The lock rejects the correct password before any session is minted.
        var locked = await SendAsync(
            Post("/v1/login", Json(new { email, password = TestEnvironment.GoodPassword })));
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("invalid_credentials", await ErrorKindAsync(locked));

        var db = Factory.CreateDb();
        await using var connection = await db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT locked_until FROM customers WHERE canonical_email = @email";
        command.Parameters.AddWithValue("email", email);
        var lockedUntil = await command.ExecuteScalarAsync();
        Assert.NotNull(lockedUntil);
        Assert.True((DateTime)lockedUntil! > DateTime.UtcNow);
    }

    [Fact]
    public async Task ExpiredAndIdleSessions_AreRejected()
    {
        var expiredEmail = UniqueEmail();
        var expiredSession = await RegisterVerifyLoginAsync(expiredEmail);
        await ExecuteSqlAsync("UPDATE sessions SET expires_at = NOW() - INTERVAL '1 minute'");
        var expired = await SendAsync(Get("/v1/me", session: expiredSession));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

        var idleEmail = UniqueEmail();
        var idleSession = await RegisterVerifyLoginAsync(idleEmail);
        await ExecuteSqlAsync("UPDATE sessions SET last_seen_at = NOW() - INTERVAL '31 minutes'");
        var idle = await SendAsync(Get("/v1/me", session: idleSession));
        Assert.Equal(HttpStatusCode.Unauthorized, idle.StatusCode);
    }

    [Fact]
    public async Task RevocationWinningAgainstADueSessionTouchDoesNotReturnAccountData()
    {
        string email = UniqueEmail();
        string session = await RegisterVerifyLoginAsync(email);
        string tokenHash = Tokens.HashToken(session);

        var db = Factory.CreateDb();
        await using NpgsqlConnection blocker = await db.OpenAsync();
        await using NpgsqlTransaction revocation = await blocker.BeginTransactionAsync();
        await using (NpgsqlCommand revoke = blocker.CreateCommand())
        {
            revoke.Transaction = revocation;
            revoke.CommandText = "UPDATE sessions SET revoked_at = clock_timestamp() WHERE token_hash = @hash";
            revoke.Parameters.AddWithValue("hash", tokenHash);
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
        }

        Task<HttpResponseMessage> pending = SendAsync(Get("/v1/me", session: session));
        Stopwatch wait = Stopwatch.StartNew();
        long blocked = 0;
        while (wait.Elapsed < TimeSpan.FromSeconds(5))
        {
            blocked = await ScalarAsync($"""
                SELECT COUNT(*) FROM pg_stat_activity a
                WHERE a.wait_event_type = 'Lock'
                  AND EXISTS (
                      SELECT 1 FROM pg_stat_activity b
                      WHERE b.pid = {blocker.ProcessID} AND b.pid = ANY(pg_blocking_pids(a.pid))
                  )
                """);
            if (blocked > 0)
            {
                break;
            }

            await Task.Delay(25);
        }

        Assert.True(blocked > 0, "the account request did not block on the revocation row lock");
        await revocation.CommitAsync();
        HttpResponseMessage response = await pending;

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain(email, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1L, await ScalarAsync($"SELECT COUNT(*) FROM sessions WHERE token_hash = '{tokenHash}' AND revoked_at IS NOT NULL"));
    }

    [Fact]
    public async Task PasswordReset_Request_UsesTheSameResponseFloorForKnownAndUnknownEmails()
    {
        var email = UniqueEmail();
        await RegisterVerifyLoginAsync(email);
        var unknownEmail = UniqueEmail();

        var known = Stopwatch.StartNew();
        var knownResponse = await SendAsync(Post("/v1/password/reset/request", Json(new { email })));
        known.Stop();

        var unknown = Stopwatch.StartNew();
        var unknownResponse = await SendAsync(Post("/v1/password/reset/request", Json(new { email = unknownEmail })));
        unknown.Stop();

        Assert.Equal(HttpStatusCode.Accepted, knownResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknownResponse.StatusCode);
        Assert.True(unknown.ElapsedMilliseconds >= 600,
                    $"unknown-email response returned in {unknown.ElapsedMilliseconds} ms, below the response floor");
        Assert.True(Math.Abs(known.ElapsedMilliseconds - unknown.ElapsedMilliseconds) <= 400,
                    $"known {known.ElapsedMilliseconds} ms vs unknown {unknown.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task PasswordReset_IsNonEnumerating_ConsumesToken_AndRevokesSessions()
    {
        var email = UniqueEmail();
        var oldSession = await RegisterVerifyLoginAsync(email);

        var unknownEmail = UniqueEmail();
        var shade = await SendAsync(Post("/v1/password/reset/request", Json(new { email = unknownEmail })));
        Assert.Equal(HttpStatusCode.Accepted, shade.StatusCode);
        Assert.Null(Factory.Mailer.LastToken("reset", unknownEmail));

        var request = await SendAsync(Post("/v1/password/reset/request", Json(new { email })));
        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        var resetToken = Factory.Mailer.LastToken("reset", email);
        Assert.False(string.IsNullOrEmpty(resetToken));

        var unknownField = await SendAsync(Post("/v1/password/reset", Json(new { token = resetToken, password = TestEnvironment.GoodPassword, extra = 1 })));
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(unknownField));

        var weak = await SendAsync(Post("/v1/password/reset", Json(new { token = resetToken, password = "short" })));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal("invalid_request", await ErrorKindAsync(weak));

        var newPassword = "kit-reset-passphrase-9Xw4!cobalt-lantern";
        var reset = await SendAsync(Post("/v1/password/reset", Json(new { token = resetToken, password = newPassword })));
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal("reset", (await BodyAsync(reset)).GetProperty("status").GetString());

        var revoked = await SendAsync(Get("/v1/me", session: oldSession));
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

        var replay = await SendAsync(Post("/v1/password/reset", Json(new { token = resetToken, password = newPassword })));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal("invalid_token", await ErrorKindAsync(replay));

        var login = await SendAsync(Post("/v1/login", Json(new { email, password = newPassword })));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public async Task ConcurrentRegister_CreatesExactlyOneCustomer()
    {
        var email = UniqueEmail();
        var responses = await Task.WhenAll(SendAsync(Post("/v1/register", Json(new { email }))), SendAsync(Post("/v1/register", Json(new { email }))));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.Accepted, response.StatusCode));
        Assert.Equal(1, await CountRowsAsync("customers"));
        Assert.Equal(1, await CountWhereAsync("email_verification_tokens", "consumed_at IS NULL"));
    }

    [Fact]
    public async Task RegisterPerEmailRateLimit_Returns429()
    {
        var email = UniqueEmail();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var accepted = await SendAsync(Post("/v1/register", Json(new { email })));
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }

        var limited = await SendAsync(Post("/v1/register", Json(new { email })));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limited", await ErrorKindAsync(limited));
    }
}
