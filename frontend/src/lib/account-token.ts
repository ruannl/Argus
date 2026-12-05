import { PRODUCT_SLUG } from "@/lib/brand";

/**
 * Verification and password-reset links carry one-time bearer tokens. The
 * token must never reach the rendered page: Next.js includes the request URL
 * in its inlined router payload, so a `?token=` value would be printed inside
 * the HTML. The proxy moves the token into a path-scoped HttpOnly cookie and
 * redirects to the clean page URL instead.
 */
export const ACCOUNT_TOKEN_PATTERN = /^[0-9a-f]{64}$/;

export type AccountTokenFlow = "verify" | "reset";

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
 * Reads a token from the delivery query string. A present but malformed value
 * yields `token: null` so the caller can still redirect it away; the page then
 * shows its invalid-link state without ever receiving the value.
 */
export function takeDeliveredToken(pathname: string, search: string): DeliveredToken | null {
  const flow = accountTokenFlow(pathname);
  if (flow === null) {
    return null;
  }

  const token = new URLSearchParams(search).get("token");
  if (token === null) {
    return null;
  }

  return { flow, token: ACCOUNT_TOKEN_PATTERN.test(token) ? token : null };
}
