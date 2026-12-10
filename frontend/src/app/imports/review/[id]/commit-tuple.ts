/**
 * The exact identity of one commit attempt: the review, the expected review
 * version and the confirmed summary hash. The backend derives its replay
 * digest from those three values, so this tuple is the only proof a later
 * reload may use to check or retry the same attempt.
 *
 * The record is deliberately a single opaque token per review. It never holds
 * a category choice, a row id, a statement id or any other recovery state.
 */

import { useSyncExternalStore } from "react";

import { PRODUCT_SLUG } from "@/lib/brand";

export type CommitTuple = {
  reviewId: string;
  expectedVersion: number;
  confirmedSummaryHash: string;
};

export type CommitTupleRead =
  | { state: "none" }
  | { state: "invalid" }
  | { state: "unavailable" }
  | { state: "found"; tuple: CommitTuple };

const KEY_PREFIX = `${PRODUCT_SLUG}.import-review.commit.`;
const HASH_PATTERN = /^[0-9A-Za-z_-]{1,128}$/;
const NONE_SNAPSHOT = "\u0000none";
const UNAVAILABLE_SNAPSHOT = "\u0000unavailable";

const listeners = new Map<string, Set<() => void>>();

export function commitTupleKey(reviewId: string): string {
  return `${KEY_PREFIX}${reviewId}`;
}

function sessionStorageOrNull(): Storage | null {
  try {
    return typeof window === "undefined" ? null : window.sessionStorage;
  } catch {
    return null;
  }
}

function encodeToken(version: number, hash: string): string {
  const bytes = new TextEncoder().encode(JSON.stringify([version, hash]));
  let binary = "";
  for (const byte of bytes) {
    binary += String.fromCharCode(byte);
  }
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function decodeToken(
  token: string,
): { expectedVersion: number; confirmedSummaryHash: string } | null {
  if (token.length === 0 || token.length > 512) return null;
  let parsed: unknown;
  try {
    const padded = token.replace(/-/g, "+").replace(/_/g, "/");
    const binary = atob(padded.padEnd(Math.ceil(padded.length / 4) * 4, "="));
    const bytes = Uint8Array.from(binary, (character) => character.charCodeAt(0));
    parsed = JSON.parse(new TextDecoder().decode(bytes));
  } catch {
    return null;
  }
  if (!Array.isArray(parsed) || parsed.length !== 2) return null;
  const [version, hash] = parsed as unknown[];
  if (
    typeof version !== "number" ||
    !Number.isSafeInteger(version) ||
    version < 1 ||
    typeof hash !== "string" ||
    !HASH_PATTERN.test(hash)
  ) {
    return null;
  }
  return { expectedVersion: version, confirmedSummaryHash: hash };
}

function snapshotFor(reviewId: string): string {
  const store = sessionStorageOrNull();
  if (store === null) return UNAVAILABLE_SNAPSHOT;
  try {
    return store.getItem(commitTupleKey(reviewId)) ?? NONE_SNAPSHOT;
  } catch {
    return UNAVAILABLE_SNAPSHOT;
  }
}

function parseSnapshot(reviewId: string, raw: string): CommitTupleRead {
  if (raw === NONE_SNAPSHOT) return { state: "none" };
  if (raw === UNAVAILABLE_SNAPSHOT) return { state: "unavailable" };
  const decoded = decodeToken(raw);
  if (decoded === null) return { state: "invalid" };
  return { state: "found", tuple: { reviewId, ...decoded } };
}

function emit(reviewId: string) {
  const subscribed = listeners.get(reviewId);
  if (subscribed === undefined) return;
  for (const listener of [...subscribed]) {
    listener();
  }
}

export function subscribeCommitTuple(reviewId: string, listener: () => void): () => void {
  const subscribed = listeners.get(reviewId) ?? new Set<() => void>();
  subscribed.add(listener);
  listeners.set(reviewId, subscribed);
  return () => {
    subscribed.delete(listener);
    if (subscribed.size === 0) {
      listeners.delete(reviewId);
    }
  };
}

/** Reads the current record without subscribing to later changes. */
export function readCommitTuple(reviewId: string): CommitTupleRead {
  return parseSnapshot(reviewId, snapshotFor(reviewId));
}

/**
 * Subscribes a client component to the one opaque attempt record. The server
 * snapshot is always empty so hydration cannot render customer storage.
 */
export function useCommitTuple(reviewId: string): CommitTupleRead {
  const raw = useSyncExternalStore(
    (listener) => subscribeCommitTuple(reviewId, listener),
    () => snapshotFor(reviewId),
    () => NONE_SNAPSHOT,
  );
  return parseSnapshot(reviewId, raw);
}

export type CommitTupleSave = "saved" | "memory" | "existing" | "unreadable";

/**
 * Saves the tuple before the request. `memory` means storage is unavailable,
 * so the caller keeps the tuple in mounted-page memory. `existing` means a
 * different attempt is already stored and must be checked first. `unreadable`
 * means a stored record exists but cannot be validated, so it is never
 * overwritten.
 */
export function saveCommitTuple(tuple: CommitTuple): CommitTupleSave {
  const store = sessionStorageOrNull();
  if (store === null) return "memory";

  let existing: string | null;
  try {
    existing = store.getItem(commitTupleKey(tuple.reviewId));
  } catch {
    // A read error may hide an earlier attempt, so do not write over it.
    return "memory";
  }

  if (existing !== null) {
    const decoded = decodeToken(existing);
    if (decoded === null) return "unreadable";
    if (
      decoded.expectedVersion !== tuple.expectedVersion ||
      decoded.confirmedSummaryHash !== tuple.confirmedSummaryHash
    ) {
      return "existing";
    }
    return "saved";
  }

  try {
    store.setItem(
      commitTupleKey(tuple.reviewId),
      encodeToken(tuple.expectedVersion, tuple.confirmedSummaryHash),
    );
    emit(tuple.reviewId);
    return "saved";
  } catch {
    return "memory";
  }
}

export function clearCommitTuple(reviewId: string): boolean {
  const store = sessionStorageOrNull();
  if (store === null) return false;
  try {
    store.removeItem(commitTupleKey(reviewId));
    emit(reviewId);
    return true;
  } catch {
    return false;
  }
}

/**
 * Removes the stored record only when it still describes the exact attempt
 * that was just settled. A definitive answer for one attempt must never erase
 * a different record that replaced it.
 */
export function clearCommitTupleIfMatches(tuple: CommitTuple): boolean {
  const current = readCommitTuple(tuple.reviewId);
  if (current.state !== "found") return false;
  if (
    current.tuple.expectedVersion !== tuple.expectedVersion ||
    current.tuple.confirmedSummaryHash !== tuple.confirmedSummaryHash
  ) {
    return false;
  }
  return clearCommitTuple(tuple.reviewId);
}
