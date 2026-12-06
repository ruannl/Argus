import { PRODUCT_SLUG } from "@/lib/brand";

/**
 * Verification and password-reset links carry one-time bearer tokens. The
 * token must never reach the rendered page: Next.js includes the request URL
 * in its inlined router payload, so a `?token=` value would be printed inside
 * the HTML. The proxy moves the token into a path-scoped HttpOnly cookie and
 * redirects with only a non-secret delivery identifier.
 *
 * One cookie per flow means multiple links share the same cookie slot. The
 * landing page only renders a form when its delivery matches that cookie.
 * The server action checks the match again because the cookie can change
 * between rendering and submission.
 */
export const ACCOUNT_TOKEN_PATTERN = /^[0-9a-f]{64}$/;
export const ACCOUNT_DELIVERY_ID_PATTERN = /^[0-9a-f]{32}$/;
export const ACCOUNT_DELIVERY_QUERY = "delivery";

export const ACCOUNT_LINK_CHANGED_MESSAGE =
  "This form no longer matches the link in this browser. Open the link again.";

export type AccountTokenFlow = "verify" | "reset";

export type TokenDelivery = { token: string; deliveryId: string };

export type AccountTokenPageProps = {
  searchParams: Promise<{ [ACCOUNT_DELIVERY_QUERY]?: string | string[] }>;
};

const FLOW_PATH: Record<AccountTokenFlow, string> = {
  verify: "/verify",
  reset: "/reset",
};

// Match the backend token lifetimes so a link that is still valid can still be
// completed after the page has been open for a while.
const FLOW_TTL_SECONDS: Record<AccountTokenFlow, number> = {
  verify: 24 * 60 * 60,
  reset: 60 * 60,
};

export function accountTokenPath(flow: AccountTokenFlow): string {
  return FLOW_PATH[flow];
}

export function accountTokenCookieName(flow: AccountTokenFlow): string {
  return `${PRODUCT_SLUG}-${flow}-token`;
}

export function accountTokenCookieOptions(flow: AccountTokenFlow) {
  return {
    httpOnly: true,
    sameSite: "lax" as const,
    path: FLOW_PATH[flow],
    secure: process.env.NODE_ENV === "production",
    maxAge: FLOW_TTL_SECONDS[flow],
  };
}

/** Maps a token-consuming page path to its flow, or null for every other path. */
export function accountTokenFlow(pathname: string): AccountTokenFlow | null {
  if (pathname === FLOW_PATH.verify) {
    return "verify";
  }
  if (pathname === FLOW_PATH.reset) {
    return "reset";
  }
  return null;
}

export type DeliveredToken = { flow: AccountTokenFlow; token: string | null };

/**
 * Reads a single token from the delivery query string. Malformed or repeated
 * values yield `token: null` so the proxy can redirect to the invalid-link
 * state without passing any of those values to the page.
 */
export function takeDeliveredToken(pathname: string, search: string): DeliveredToken | null {
  const flow = accountTokenFlow(pathname);
  if (flow === null) {
    return null;
  }

  const tokens = new URLSearchParams(search).getAll("token");
  if (tokens.length === 0) {
    return null;
  }

  const [token] = tokens;
  return { flow, token: tokens.length === 1 && ACCOUNT_TOKEN_PATTERN.test(token) ? token : null };
}

/** Cookie value format: `<deliveryId>:<token>`. The delivery id is not secret. */
export function encodeAccountTokenCookie(deliveryId: string, token: string): string {
  return `${deliveryId}:${token}`;
}

export function decodeAccountTokenCookie(value: string | undefined): TokenDelivery | null {
  if (!value) {
    return null;
  }

  const separator = value.indexOf(":");
  if (separator < 0) {
    return null;
  }

  const deliveryId = value.slice(0, separator);
  const token = value.slice(separator + 1);
  if (!ACCOUNT_DELIVERY_ID_PATTERN.test(deliveryId) || !ACCOUNT_TOKEN_PATTERN.test(token)) {
    return null;
  }

  return { token, deliveryId };
}

/** The page may expose the matching identifier, never the token itself. */
export function matchingAccountDeliveryId(
  reference: string | string[] | undefined,
  cookieValue: string | undefined,
): string | null {
  if (typeof reference !== "string") {
    return null;
  }

  return decodeAccountTokenCookie(cookieValue)?.deliveryId === reference ? reference : null;
}
