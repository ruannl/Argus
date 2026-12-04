import "server-only";

export interface HostPolicy {
  frontendUrl: string | undefined;
  trustHost: string | undefined;
}

export interface CanonicalOrigin {
  scheme: "http" | "https";
  host: string;
}

/** The scheme and host of the configured public frontend origin, when valid. */
export function canonicalOrigin(frontendUrl: string | undefined): CanonicalOrigin | null {
  if (!frontendUrl) {
    return null;
  }

  try {
    const url = new URL(frontendUrl);
    if (url.protocol !== "http:" && url.protocol !== "https:") {
      return null;
    }

    return {
      scheme: url.protocol.slice(0, -1) as "http" | "https",
      host: url.host.toLowerCase(),
    };
  } catch {
    return null;
  }
}

/**
 * Exactly one RFC 3986 authority. A comma, whitespace, userinfo, path, query,
 * fragment or backslash makes the value ambiguous or malformed, and an
 * ambiguous authority is never accepted.
 */
function singleAuthority(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  if (!trimmed || /[\s,/?#@\\]/.test(trimmed)) {
    return null;
  }

  return trimmed.toLowerCase();
}

/**
 * The authority a request claims to target. A trusted proxy may report the
 * public host in X-Forwarded-Host; only the operator's explicit
 * ARGUS_AUTH_TRUST_HOST=true opts into reading it. A forwarded header that is
 * present but not a single authority is rejected rather than silently falling
 * back to Host, because the contracted proxy must supply one sanitised value.
 */
export function requestAuthority(headers: Headers, trustHost: string | undefined): string | null {
  if (trustHost === "true") {
    const forwarded = headers.get("x-forwarded-host");
    if (forwarded !== null) {
      return singleAuthority(forwarded);
    }
  }

  return singleAuthority(headers.get("host"));
}

/**
 * Whether a request targets a host other than the configured public frontend
 * origin. The canonical origin is enforced in every mode. A missing or
 * unparseable ARGUS_FRONTEND_URL, a malformed or ambiguous authority, and a
 * different effective port all fail closed.
 */
export function isForeignHost(headers: Headers, policy: HostPolicy): boolean {
  const canonical = canonicalOrigin(policy.frontendUrl);
  if (!canonical) {
    return true;
  }

  const authority = requestAuthority(headers, policy.trustHost);
  if (!authority) {
    return true;
  }

  try {
    // Parsing with the canonical scheme normalises the effective port, so an
    // explicit :443 or :80 is the same host as the default port while any
    // other port remains part of the comparison.
    const parsed = new URL(`${canonical.scheme}://${authority}`);

    return parsed.host.toLowerCase() !== canonical.host;
  } catch {
    return true;
  }
}
