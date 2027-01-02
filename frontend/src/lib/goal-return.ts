/**
 * The only goal destination that may survive an absent-session sign-in round
 * trip. It carries a public goal locator, list status and list cursor — never
 * a name, amount, date input, customer id, session or secret.
 */

import { IMPORT_REVIEW_PAGE_SIZE_VALUES } from "@/lib/import-review-view";

const RECOVER_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const CURSOR_PATTERN = /^[A-Za-z0-9_-]{1,96}$/;
const DETAIL_PATH_PATTERN =
  /^\/goals\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const ALLOWED_KEYS = new Set(["recover", "status", "cursor"]);

export type GoalListStatus = "active" | "archived";

export function goalHref(input: {
  recover?: string | null;
  status?: GoalListStatus;
  cursor?: string | null;
}): string {
  const params = new URLSearchParams();
  if (input.recover) {
    params.set("recover", input.recover);
  }
  if (input.status === "archived") {
    params.set("status", "archived");
  }
  if (input.cursor) {
    params.set("cursor", input.cursor);
  }
  const query = params.toString();
  return query.length > 0 ? `/goals?${query}` : "/goals";
}

/**
 * A detail-page locator for a known goal and an optional uncertain entry
 * reference. Both values must be UUIDs; anything else falls back to the goal
 * list so a malformed value is never reflected into a path. A reversal
 * recovery carries the reversal identity plus the original entry it targets.
 */
export function goalDetailHref(
  goalId: string,
  recoverEntryId?: string | null,
  reverseEntryId?: string | null,
): string {
  if (!RECOVER_PATTERN.test(goalId)) {
    return "/goals";
  }
  const params = new URLSearchParams();
  if (recoverEntryId && RECOVER_PATTERN.test(recoverEntryId)) {
    params.set("recover", recoverEntryId.toLowerCase());
    if (reverseEntryId && RECOVER_PATTERN.test(reverseEntryId)) {
      params.set("reverse", reverseEntryId.toLowerCase());
    }
  }
  const query = params.toString();
  const path = `/goals/${goalId.toLowerCase()}`;
  return query.length > 0 ? `${path}?${query}` : path;
}

/**
 * Validates and canonicalizes a same-origin `/goals` return link. Anything
 * external, protocol-relative, malformed, repeated or carrying extra/private
 * fields returns null so callers fall back to their existing destination.
 */
export function parseGoalReturnPath(value: string | null | undefined): string | null {
  if (!value || value.length > 256 || !value.startsWith("/goals")) {
    return null;
  }
  if (
    value.startsWith("//") ||
    value.includes("\\") ||
    value.includes("#") ||
    value.includes("@")
  ) {
    return null;
  }

  let url: URL;
  try {
    url = new URL(value, "http://goal-return.invalid");
  } catch {
    return null;
  }
  if (url.origin !== "http://goal-return.invalid") {
    return null;
  }

  const detailMatch = DETAIL_PATH_PATTERN.exec(url.pathname);
  if (detailMatch) {
    const seenDetail = new Set<string>();
    for (const key of url.searchParams.keys()) {
      if ((key !== "recover" && key !== "reverse") || seenDetail.has(key)) {
        return null;
      }
      seenDetail.add(key);
    }
    const detailRecover = url.searchParams.get("recover");
    const detailReverse = url.searchParams.get("reverse");
    if (detailRecover !== null && !RECOVER_PATTERN.test(detailRecover)) {
      return null;
    }
    if (
      detailReverse !== null &&
      (detailRecover === null || !RECOVER_PATTERN.test(detailReverse))
    ) {
      return null;
    }
    return goalDetailHref(detailMatch[1], detailRecover, detailReverse);
  }

  if (url.pathname !== "/goals") {
    return null;
  }

  const seen = new Set<string>();
  for (const key of url.searchParams.keys()) {
    if (!ALLOWED_KEYS.has(key) || seen.has(key)) {
      return null;
    }
    seen.add(key);
  }

  const recover = url.searchParams.get("recover");
  if (recover !== null && !RECOVER_PATTERN.test(recover)) {
    return null;
  }

  const status = url.searchParams.get("status");
  if (status !== null && status !== "active" && status !== "archived") {
    return null;
  }

  const cursor = url.searchParams.get("cursor");
  if (cursor !== null && !CURSOR_PATTERN.test(cursor)) {
    return null;
  }

  return goalHref({
    recover: recover?.toLowerCase(),
    status: status === "archived" ? "archived" : "active",
    cursor,
  });
}

const REVIEW_PATH_PATTERN =
  /^\/imports\/review\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i;
const REVIEW_ALLOWED_KEYS = new Set([
  "page",
  "page_size",
  "sort_direction",
  "duplicates",
  "comparison",
  "repeats",
  "untagged",
]);
const REVIEW_BASE = "http://review-return.invalid";

/**
 * Validates and canonicalizes a same-origin import-review link. The review
 * path carries only a public locator and the table's view options; anything
 * external, repeated, malformed or private returns null.
 */
export function parseReviewReturnPath(value: string | null | undefined): string | null {
  if (!value || value.length > 512 || !value.startsWith("/imports/review/")) {
    return null;
  }
  if (
    value.startsWith("//") ||
    value.includes("\\") ||
    value.includes("#") ||
    value.includes("@")
  ) {
    return null;
  }

  let url: URL;
  try {
    url = new URL(value, REVIEW_BASE);
  } catch {
    return null;
  }
  if (url.origin !== REVIEW_BASE) {
    return null;
  }

  const match = REVIEW_PATH_PATTERN.exec(url.pathname);
  if (!match) {
    return null;
  }

  const seen = new Set<string>();
  for (const key of url.searchParams.keys()) {
    if (!REVIEW_ALLOWED_KEYS.has(key) || seen.has(key)) {
      return null;
    }
    seen.add(key);
  }

  const page = url.searchParams.get("page");
  if (page !== null && !/^[1-9][0-9]{0,5}$/.test(page)) {
    return null;
  }
  const pageSize = url.searchParams.get("page_size");
  if (pageSize !== null && !IMPORT_REVIEW_PAGE_SIZE_VALUES.has(pageSize)) {
    return null;
  }
  const sortDirection = url.searchParams.get("sort_direction");
  if (sortDirection !== null && sortDirection !== "asc" && sortDirection !== "desc") {
    return null;
  }
  const duplicates = url.searchParams.get("duplicates");
  if (duplicates !== null && duplicates !== "possible" && duplicates !== "exclude") {
    return null;
  }
  const comparison = url.searchParams.get("comparison");
  if (comparison !== null && comparison !== "exclude") {
    return null;
  }
  const repeats = url.searchParams.get("repeats");
  if (repeats !== null && repeats !== "file") {
    return null;
  }
  const untagged = url.searchParams.get("untagged");
  if (untagged !== null && untagged !== "true") {
    return null;
  }

  const params = new URLSearchParams();
  if (page !== null) {
    params.set("page", String(Number.parseInt(page, 10)));
  }
  if (pageSize !== null) {
    params.set("page_size", pageSize);
  }
  if (sortDirection !== null) {
    params.set("sort_direction", sortDirection);
  }
  if (duplicates !== null) {
    params.set("duplicates", duplicates);
  }
  if (comparison !== null) {
    params.set("comparison", comparison);
  }
  if (repeats !== null) {
    params.set("repeats", repeats);
  }
  if (untagged !== null) {
    params.set("untagged", untagged);
  }

  const query = params.toString();
  return `/imports/review/${match[1].toLowerCase()}${query.length > 0 ? `?${query}` : ""}`;
}

/**
 * The sign-in destination for an absent session. Goal and import-review
 * return links are preserved; every other path keeps the existing `/login`.
 */
export function parseReturnPath(value: string | null | undefined): string | null {
  return parseReviewReturnPath(value) ?? parseGoalReturnPath(value);
}

export function loginPath(pathname: string, search: string): string {
  const reviewReturn = parseReviewReturnPath(`${pathname}${search}`);
  return reviewReturn === null
    ? goalLoginPath(pathname, search)
    : `/login?returnTo=${encodeURIComponent(reviewReturn)}`;
}

/**
 * The sign-in destination for an absent session. Only the validated goal
 * return link is attached; every other path keeps the existing `/login`.
 */
export function goalLoginPath(pathname: string, search: string): string {
  const goalReturn = parseGoalReturnPath(`${pathname}${search}`);

  return goalReturn === null ? "/login" : `/login?returnTo=${encodeURIComponent(goalReturn)}`;
}
