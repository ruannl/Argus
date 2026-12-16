"use server";

import "server-only";
import { markOperationFailure, observeOperation } from "./operational-health/observations";

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import { getBudgetPlan, saveBudgetPlan } from "@/lib/server/backend-client";
import type { BudgetRequestErrorKind, BudgetSnapshot } from "@/lib/server/backend-client";

export type BudgetActionResult<T = unknown> = {
  ok: boolean;
  message: string;
  errorKind?: BudgetRequestErrorKind;
  value?: T;
};

const SESSION_EXPIRED_MESSAGE = "Your session has expired. Please sign in again.";

const ERROR_MESSAGES: Record<BudgetRequestErrorKind, string> = {
  invalid_request: "Enter a positive amount with at most two decimals, or clear the plan.",
  not_found: "One of those categories no longer exists. Reload the current plan.",
  request_too_large: "That plan update was too large to accept.",
  unauthorized: SESSION_EXPIRED_MESSAGE,
  rate_limited: "Too many plan requests. Wait a few minutes, then try again.",
  budget_version_conflict:
    "This plan changed in another tab. Reload the current amounts before trying again.",
  budget_category_ineligible: "That category can no longer carry a planned amount.",
  budget_busy: "The plan is busy. Try again in a moment.",
  unavailable: "The saved plan could not be loaded. This is not an empty plan.",
  unknown_outcome:
    "We could not confirm whether the plan was saved. Reload the current plan before trying again.",
};

function failure<T = unknown>(kind: BudgetRequestErrorKind): BudgetActionResult<T> {
  return { ok: false, message: ERROR_MESSAGES[kind], errorKind: kind };
}

async function sessionToken(): Promise<string | null> {
  try {
    const token = (await auth())?.user?.backendToken;
    return typeof token === "string" && token.length > 0 ? token : null;
  } catch {
    markOperationFailure();
    return null;
  }
}

export async function readBudgetPlanAction(): Promise<BudgetActionResult<BudgetSnapshot>> {
  return observeOperation("action.budgets.read", async () => {
    const token = await sessionToken();
    if (!token) {
      return failure("unauthorized");
    }

    const result = await getBudgetPlan(token);
    return result.ok
      ? { ok: true, message: "Current plan loaded.", value: result.value }
      : failure(result.kind);
  });
}

const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const AMOUNT_PATTERN = /^(?!0+(?:\.0{1,2})?$)\d{1,16}(?:\.\d{1,2})?$/;

type ParsedChange = { category_id: string; planned_amount: string | null };

function parseChanges(raw: FormDataEntryValue | null): ParsedChange[] | null {
  if (typeof raw !== "string") {
    return null;
  }
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return null;
  }
  if (!Array.isArray(parsed) || parsed.length < 1 || parsed.length > 100) {
    return null;
  }

  const seen = new Set<string>();
  const changes: ParsedChange[] = [];
  for (const item of parsed) {
    if (typeof item !== "object" || item === null || Array.isArray(item)) {
      return null;
    }
    const row = item as Record<string, unknown>;
    if (typeof row.category_id !== "string" || !UUID_PATTERN.test(row.category_id)) {
      return null;
    }
    if (seen.has(row.category_id)) {
      return null;
    }
    seen.add(row.category_id);
    if (row.planned_amount === null) {
      changes.push({ category_id: row.category_id, planned_amount: null });
      continue;
    }
    if (typeof row.planned_amount !== "string" || !AMOUNT_PATTERN.test(row.planned_amount)) {
      return null;
    }
    changes.push({ category_id: row.category_id, planned_amount: row.planned_amount });
  }

  return changes;
}

export async function saveBudgetPlanAction(
  formData: FormData,
): Promise<BudgetActionResult<BudgetSnapshot>> {
  return observeOperation("action.budgets.save", async () => {
    const revision = formData.get("expected_revision");
    const changes = parseChanges(formData.get("changes"));
    if (typeof revision !== "string" || !/^(0|[1-9]\d{0,18})$/.test(revision) || changes === null) {
      return failure("invalid_request");
    }

    const token = await sessionToken();
    if (!token) {
      return failure("unauthorized");
    }

    const result = await saveBudgetPlan(token, revision, changes);
    if (!result.ok) {
      return failure(result.kind);
    }

    revalidatePath("/home");
    revalidatePath("/settings");
    revalidatePath("/budgets");
    return {
      ok: true,
      message: "Plan saved.",
      value: result.value,
    };
  });
}
