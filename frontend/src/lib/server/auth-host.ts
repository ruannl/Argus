import "server-only";

export interface HostPolicy {
  frontendUrl: string | undefined;
  trustHost: string | undefined;
}

function firstHeaderValue(value: string | null): string | null {
  if (!value) {
    return null;
  }

  const first = value.split(",")[0]?.trim().toLowerCase();

  return first || null;
}

/** The exact host of the configured public frontend origin, when it parses. */
export function canonicalHost(frontendUrl: string | undefined): string | null {
  if (!frontendUrl) {
    return null;
  }

  try {
    return new URL(frontendUrl).host.toLowerCase();
  } catch {
    return null;
  }
}

/**
 * The host a request claims to target. A trusted proxy may report the public
 * host in X-Forwarded-Host; only the operator's explicit
 * ARGUS_AUTH_TRUST_HOST=true opts into reading that header, because a client
 * can forge it when no sanitising proxy sits in front.
 */
export function requestHost(headers: Headers, trustHost: string | undefined): string | null {
  const forwarded = trustHost === "true" ? firstHeaderValue(headers.get("x-forwarded-host")) : null;

  return forwarded ?? firstHeaderValue(headers.get("host"));
}

/**
 * Whether a request targets a host other than the configured public frontend
 * origin. The canonical origin is enforced in every mode; a missing or
 * unparseable ARGUS_FRONTEND_URL fails closed so a broken configuration never
 * widens the accepted hosts.
 */
export function isForeignHost(headers: Headers, policy: HostPolicy): boolean {
  const expected = canonicalHost(policy.frontendUrl);
  if (!expected) {
    return true;
  }

  return requestHost(headers, policy.trustHost) !== expected;
}
