# Security relaxations

This file records deliberate deviations from the OWASP ASVS 5.0.0 Level 2
reference used by Thread #9. A relaxation is a recorded risk decision, not a
claim that the risk is eliminated or that the product is certified.

## ASVS 6.3.3 — password-only authentication

**Reference.** ASVS 5.0.0 requirement 6.3.3 expects authentication to require
multiple factors, or a documented relaxation with comprehensive compensating
mitigations.

**Decision.** Argus authenticates customers with a password only. Initial email
verification is not treated as a second authentication factor. This is accepted
as a residual risk for the current release. Multi-factor authentication is
separate product scope and is not claimed.

**Compensating controls.**

- Passwords are hashed with Argon2id.
- A 12-character minimum is enforced, and the supplied password is rejected
  when it appears in a common-password deny list.
- Passwords are screened against Have I Been Pwned. When screening is
  unavailable, the bundled offline deny list is used and the outage is logged.
  The bundled list is a fallback, not a substitute for the live check.
- Five consecutive failed logins lock the account for a period
  (`AccountContractTests.Login_Lockout_AfterFiveFailures`).
- Login, registration and recovery endpoints are rate-limited.
- Sessions are opaque, stored hashed, and expire after both an idle and an
  absolute limit. A password reset revokes existing sessions.
- Wrong-password and unknown-email response bodies are indistinguishable, and
  the recovery request path applies a shared response floor that reduces, but
  does not eliminate, timing differences.
- The session cookie is `HttpOnly`, `SameSite=Lax` and `Secure` in production.
- Authenticated finance calls are authorized by the application secret and an
  opaque session token; the backend never treats a browser cookie alone as
  authorization.
- A request that carries an `Origin` header must match the configured frontend
  origin, and a mismatch is rejected. A request without an `Origin` header is
  not authenticated by that check alone.
- Public registration, verification and recovery paths accept unauthenticated
  requests by design. They are bounded by rate limits, single-use tokens and
  the shared response floor rather than by a session.

**Rationale.** Password-only authentication is retained because multi-factor
authentication is separate product scope and has not been authorised. The
operator accepted this residual risk on 2026-11-13 as the disposition for
Thread #9 finding 5. This document records that acceptance; it does not claim
the ASVS reference is met.

**Residual risk.** A stolen password can reach a customer's financial records
without a second factor. The controls above raise the cost of guessing,
credential stuffing and reuse, but they do not replace a second factor.

**Review trigger.** Revisit before a public-launch decision, when multi-factor
authentication is scoped, or when a material change invalidates a cited
control. Owner: Thread #9, public-launch security readiness.
