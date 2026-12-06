import { createHash } from "node:crypto";

/**
 * Stable delivery identifier for a token. Two forms opened from the same link
 * share it, while different links cannot. It is derived rather than random so
 * reopening the same link does not invalidate an earlier tab, and the hash is
 * one-way so its appearance in the page cannot reveal the token.
 */
export function deliveryIdForToken(token: string): string {
  return createHash("sha256").update(token).digest("hex").slice(0, 32);
}
