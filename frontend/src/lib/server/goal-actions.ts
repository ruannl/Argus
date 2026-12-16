"use server";

import "server-only";
import { markOperationFailure, observeOperation } from "./operational-health/observations";

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import {
  canonicalGoalAmount,
  hasGoalErrors,
  isGoalDate,
  normalizeGoalName,
  validateGoalDraft,
  validateGoalEntryDraft,
} from "@/lib/goal-contract";
import type {
  Goal,
  GoalDraft,
  GoalEntry,
  GoalEntryDraft,
  GoalEntryFieldErrors,
  GoalEntryPage,
  GoalFieldErrors,
} from "@/lib/goal-contract";
import {
  addGoalEntry,
  archiveGoal,
  createGoal,
  getGoal,
  listGoalEntries,
  restoreGoal,
  reverseGoalEntry,
  updateGoal,
} from "@/lib/server/backend-client";
import type { GoalRequestErrorKind } from "@/lib/server/backend-client";

export type GoalActionFailureKind = GoalRequestErrorKind | "invalid_input";

export type GoalActionResult<T> =
  | { ok: true; value: T }
  | {
      ok: false;
      kind: GoalActionFailureKind;
      message: string;
      fieldErrors?: GoalFieldErrors | GoalEntryFieldErrors;
    };

const MESSAGES: Record<GoalActionFailureKind, string> = {
  invalid_input: "Check the highlighted fields.",
  invalid_request: "That goal request was invalid. Review the values and try again.",
  not_found: "That goal is no longer visible in your workspace.",
  version_conflict:
    "This goal changed since you opened it. Retrieve the stored values before retrying.",
  goal_exists:
    "A goal with this reference already exists. Retrieve the stored values instead of creating another.",
  goal_archived: "Restore this goal before editing it or adding movements.",
  goal_busy: "The goal save is busy. Retrieve the stored values before retrying.",
  entry_exists:
    "That movement reference already exists. Retrieve the timeline instead of retrying.",
  entry_already_reversed: "That movement has already been reversed.",
  insufficient_set_aside:
    "That withdrawal or reserve-funded payment is larger than the money still set aside.",
  refund_exceeds_paid: "That refund is larger than the net costs already paid.",
  reversal_invalid: "That movement cannot be reversed as requested.",
  request_too_large: "That request was too large.",
  rate_limited: "Too many goal requests. Wait a few minutes before retrying.",
  unauthorized: "Your session has expired. Sign in again.",
  unavailable: "The goal could not be loaded. That does not prove your session expired.",
  unknown_outcome: "The save outcome is uncertain. Retrieve stored values before trying again.",
};

const GOAL_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const VERSION_PATTERN = /^[1-9]\d{0,18}$/;
const LONG_MAX = BigInt("9223372036854775807");

function failure<T>(
  kind: GoalActionFailureKind,
  fieldErrors?: GoalFieldErrors | GoalEntryFieldErrors,
): GoalActionResult<T> {
  return { ok: false, kind, message: MESSAGES[kind], fieldErrors };
}

function invalid<T>(fieldErrors?: GoalFieldErrors | GoalEntryFieldErrors): GoalActionResult<T> {
  return failure("invalid_input", fieldErrors);
}

async function token(): Promise<string | null> {
  try {
    return (await auth())?.user?.backendToken ?? null;
  } catch {
    markOperationFailure();
    return null;
  }
}

function isGoalId(value: unknown): value is string {
  return typeof value === "string" && GOAL_ID_PATTERN.test(value);
}

function isVersion(value: unknown): value is string {
  return typeof value === "string" && VERSION_PATTERN.test(value) && BigInt(value) <= LONG_MAX;
}

function isDraft(value: unknown): value is GoalDraft {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return false;
  }
  const draft = value as Record<string, unknown>;
  return (
    typeof draft.goal_kind === "string" &&
    typeof draft.name === "string" &&
    typeof draft.target_amount === "string" &&
    typeof draft.target_date === "string" &&
    typeof draft.set_aside_amount === "string" &&
    typeof draft.paid_amount === "string"
  );
}

function canonicalDraft(draft: GoalDraft): {
  goal_kind: GoalDraft["goal_kind"];
  name: string;
  target_amount: string;
  target_date: string | null;
  opening_date: string | null;
  amounts: { set_aside_amount: string; paid_amount: string };
} | null {
  const errors = validateGoalDraft(draft);
  if (hasGoalErrors(errors)) {
    return null;
  }

  const name = normalizeGoalName(draft.name);
  const target = canonicalGoalAmount(draft.target_amount);
  const setAside = canonicalGoalAmount(draft.set_aside_amount);
  const paid = canonicalGoalAmount(draft.paid_amount);
  if (name === null || target === null || setAside === null || paid === null) {
    return null;
  }

  const targetDate = draft.target_date.trim();
  const openingDate = draft.opening_date?.trim() ?? "";
  return {
    goal_kind: draft.goal_kind,
    name,
    target_amount: target,
    target_date: targetDate.length > 0 ? targetDate : null,
    opening_date: openingDate.length > 0 ? openingDate : null,
    amounts: { set_aside_amount: setAside, paid_amount: paid },
  };
}

function draftErrors(draft: GoalDraft): GoalFieldErrors | undefined {
  const errors = validateGoalDraft(draft);
  return hasGoalErrors(errors) ? errors : undefined;
}

function mapFailure(
  result: { ok: true; value: Goal } | { ok: false; kind: GoalRequestErrorKind },
): GoalActionResult<Goal> {
  return result.ok ? result : failure(result.kind);
}

function mapEntryFailure(
  result:
    | { ok: true; value: { goal: Goal; entry: GoalEntry } }
    | { ok: false; kind: GoalRequestErrorKind },
): GoalActionResult<{ goal: Goal; entry: GoalEntry }> {
  return result.ok ? result : failure(result.kind);
}

function refreshGoals(): void {
  try {
    revalidatePath("/goals");
  } catch {
    // A completed write remains successful even if cache invalidation fails.
  }
}

export async function createGoalAction(input: {
  id: string;
  draft: GoalDraft;
}): Promise<GoalActionResult<Goal>> {
  return observeOperation("action.goals.create", async () => {
    if (!isGoalId(input?.id) || !isDraft(input?.draft)) {
      return invalid({ name: "This goal reference or draft is invalid. Start again." });
    }

    const canonical = canonicalDraft(input.draft);
    if (canonical === null) {
      return failure("invalid_input", draftErrors(input.draft));
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    try {
      const result = await createGoal(sessionToken, {
        id: input.id,
        goal_kind: canonical.goal_kind,
        name: canonical.name,
        target_amount: canonical.target_amount,
        target_date: canonical.target_date,
        opening: {
          ...canonical.amounts,
          occurred_on: canonical.opening_date ?? new Date().toISOString().slice(0, 10),
        },
      });
      if (result.ok) {
        refreshGoals();
      }
      return mapFailure(result);
    } catch {
      return failure("unknown_outcome");
    }
  });
}

export async function updateGoalMetadataAction(input: {
  id: string;
  expectedVersion: string;
  draft: GoalDraft;
}): Promise<GoalActionResult<Goal>> {
  return observeOperation("action.goals.update", async () => {
    if (!isGoalId(input?.id) || !isVersion(input.expectedVersion) || !isDraft(input?.draft)) {
      return failure("invalid_input");
    }

    const canonical = canonicalDraft(input.draft);
    if (canonical === null) {
      return failure("invalid_input", draftErrors(input.draft));
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    try {
      const result = await updateGoal(sessionToken, input.id, {
        name: canonical.name,
        target_amount: canonical.target_amount,
        target_date: canonical.target_date,
        expected_version: input.expectedVersion,
      });
      if (result.ok) {
        refreshGoals();
      }
      return mapFailure(result);
    } catch {
      return failure("unknown_outcome");
    }
  });
}

export async function addGoalEntryAction(input: {
  goalId: string;
  entryId: string;
  expectedVersion: string;
  draft: GoalEntryDraft;
  goalKind: GoalDraft["goal_kind"];
}): Promise<GoalActionResult<{ goal: Goal; entry: GoalEntry }>> {
  return observeOperation("action.goals.append_entry", async () => {
    if (
      !isGoalId(input?.goalId) ||
      !isGoalId(input.entryId) ||
      !isVersion(input.expectedVersion) ||
      (input.goalKind !== "reserve" && input.goalKind !== "planned_expense")
    ) {
      return failure("invalid_input");
    }

    const errors = validateGoalEntryDraft(input.draft, input.goalKind);
    if (hasGoalErrors(errors)) {
      return failure("invalid_input", errors);
    }

    const amount = canonicalGoalAmount(input.draft.amount);
    if (amount === null || !isGoalDate(input.draft.occurred_on)) {
      return failure("invalid_input", errors);
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    const note = input.draft.note.trim();
    try {
      const result = await addGoalEntry(sessionToken, input.goalId, {
        id: input.entryId,
        kind: input.draft.kind,
        amount,
        source:
          input.draft.kind === "paid_cost" ? (input.draft.source as "reserve" | "outside") : null,
        refund_retained:
          input.draft.kind === "refund" ? input.draft.refund_retained === "true" : null,
        occurred_on: input.draft.occurred_on,
        note: note.length > 0 ? note : null,
        expected_version: input.expectedVersion,
      });
      if (result.ok) {
        refreshGoals();
      }
      return mapEntryFailure(result);
    } catch {
      return failure("unknown_outcome");
    }
  });
}

export async function reverseGoalEntryAction(input: {
  goalId: string;
  entryId: string;
  reversalId: string;
  expectedVersion: string;
  occurredOn: string;
  note: string;
}): Promise<GoalActionResult<{ goal: Goal; entry: GoalEntry }>> {
  return observeOperation("action.goals.reverse_entry", async () => {
    if (
      !isGoalId(input?.goalId) ||
      !isGoalId(input.entryId) ||
      !isGoalId(input.reversalId) ||
      !isVersion(input.expectedVersion) ||
      !isGoalDate(input.occurredOn)
    ) {
      return failure("invalid_input");
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    const note = input.note.trim();
    try {
      const result = await reverseGoalEntry(sessionToken, input.goalId, input.entryId, {
        id: input.reversalId,
        occurred_on: input.occurredOn,
        note: note.length > 0 ? note : null,
        expected_version: input.expectedVersion,
      });
      if (result.ok) {
        refreshGoals();
      }
      return mapEntryFailure(result);
    } catch {
      return failure("unknown_outcome");
    }
  });
}

export async function archiveGoalAction(input: {
  id: string;
  expectedVersion: string;
}): Promise<GoalActionResult<Goal>> {
  return observeOperation("action.goals.archive", () => lifecycle(input, archiveGoal));
}

export async function restoreGoalAction(input: {
  id: string;
  expectedVersion: string;
}): Promise<GoalActionResult<Goal>> {
  return observeOperation("action.goals.restore", () => lifecycle(input, restoreGoal));
}

async function lifecycle(
  input: { id: string; expectedVersion: string },
  call: (
    sessionToken: string,
    id: string,
    expectedVersion: string,
  ) => Promise<{ ok: true; value: Goal } | { ok: false; kind: GoalRequestErrorKind }>,
): Promise<GoalActionResult<Goal>> {
  if (!isGoalId(input?.id) || !isVersion(input.expectedVersion)) {
    return failure("invalid_input");
  }

  const sessionToken = await token();
  if (!sessionToken) {
    return failure("unauthorized");
  }

  try {
    const result = await call(sessionToken, input.id, input.expectedVersion);
    if (result.ok) {
      refreshGoals();
    }
    return mapFailure(result);
  } catch {
    return failure("unknown_outcome");
  }
}

export async function loadGoalAction(id: string): Promise<GoalActionResult<Goal>> {
  return observeOperation("action.goals.load", async () => {
    if (!isGoalId(id)) {
      return failure("invalid_input");
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    try {
      return mapFailure(await getGoal(sessionToken, id));
    } catch {
      return failure("unavailable");
    }
  });
}

export async function loadGoalEntriesAction(
  goalId: string,
  cursor: string | null = null,
): Promise<GoalActionResult<GoalEntryPage>> {
  return observeOperation("action.goals.load_entries", async () => {
    if (!isGoalId(goalId)) {
      return failure("invalid_input");
    }

    const sessionToken = await token();
    if (!sessionToken) {
      return failure("unauthorized");
    }

    try {
      const result = await listGoalEntries(sessionToken, goalId, cursor);
      return result.ok ? result : failure(result.kind);
    } catch {
      return failure("unavailable");
    }
  });
}
