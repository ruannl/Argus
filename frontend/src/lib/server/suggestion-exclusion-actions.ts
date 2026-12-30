"use server";

import "server-only";
import { markOperationFailure, observeOperation } from "./operational-health/observations";

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import {
  createSuggestionExclusion,
  deleteSuggestionExclusion,
  updateSuggestionExclusion,
} from "@/lib/server/backend-client";
import type {
  FinanceRequestErrorKind,
  FinanceRequestResult,
  SuggestionExclusion,
  SuggestionExclusionInput,
} from "@/lib/server/backend-client";

export type SuggestionExclusionActionResult<T = unknown> = {
  ok: boolean;
  message: string;
  errorKind?: FinanceRequestErrorKind;
  value?: T;
};

const SESSION_EXPIRED_MESSAGE = "Your session has expired. Please sign in again.";

const ERROR_MESSAGES: Record<FinanceRequestErrorKind, string> = {
  invalid_request:
    "That keyword could not be accepted. Use letters or numbers up to 80 characters.",
  unauthorized: SESSION_EXPIRED_MESSAGE,
  duplicate_name: "That keyword is already ignored.",
  system_category_immutable: "The Uncategorised system bucket cannot be changed.",
  kind_change_confirmation_required: "Confirm the category kind change before saving.",
  not_found: "That ignored keyword no longer exists. Refresh the page and try again.",
  rate_limited: "Too many requests. Please try again in a few minutes.",
  request_too_large: "That request was too large to accept.",
  budget_version_conflict: "This plan changed in another tab. Reload the current amounts.",
  budget_category_ineligible: "That category can no longer carry a planned amount.",
  budget_impact_confirmation_required:
    "Review the current planned amount before changing this category.",
  budget_impact_changed:
    "The planned amount changed after you reviewed it. Load it and confirm again.",
  budget_busy: "The plan is busy. Please try again.",
  category_group_version_conflict:
    "The expense groups changed in another tab. Reload the current configuration.",
  duplicate_group_name: "A group with that name already exists.",
  category_group_category_ineligible:
    "That category is not an Expense category, so it cannot join an expense group.",
  category_group_busy: "The group editor is busy. Please try again.",
  unknown_outcome:
    "We could not confirm whether that change was saved. Reload the current values before trying again.",
  unavailable: "Something went wrong. Please try again later.",
};

function failure<T = unknown>(kind: FinanceRequestErrorKind): SuggestionExclusionActionResult<T> {
  return { ok: false, message: ERROR_MESSAGES[kind], errorKind: kind };
}

async function sessionToken(): Promise<string | null> {
  try {
    const token = (await auth())?.user?.backendToken ?? null;
    if (!token) markOperationFailure("unauthorized");
    return token;
  } catch {
    markOperationFailure();
    return null;
  }
}

function formString(formData: FormData, name: string): string | null {
  const value = formData.get(name);
  return typeof value === "string" ? value : null;
}

function exclusionInput(formData: FormData): SuggestionExclusionInput | null {
  const keyword = formString(formData, "keyword");
  if (keyword === null) {
    return null;
  }

  return { keyword };
}

function revalidateSuggestions() {
  for (const path of ["/settings", "/transactions", "/imports"]) {
    revalidatePath(path);
  }
}

async function withExclusionSession<T>(
  run: (token: string) => Promise<FinanceRequestResult<T>>,
  successMessage: string,
  includeValue = false,
): Promise<SuggestionExclusionActionResult<T>> {
  const token = await sessionToken();
  if (!token) {
    markOperationFailure("unauthorized");
    return { ok: false, message: SESSION_EXPIRED_MESSAGE, errorKind: "unavailable" };
  }

  try {
    const result = await run(token);
    if (!result.ok) {
      return failure<T>(result.kind);
    }
    revalidateSuggestions();
    return includeValue
      ? { ok: true, message: successMessage, value: result.value }
      : { ok: true, message: successMessage };
  } catch {
    return failure<T>("unavailable");
  }
}

export async function createSuggestionExclusionAction(
  formData: FormData,
): Promise<SuggestionExclusionActionResult<SuggestionExclusion>> {
  return observeOperation("action.suggestion_exclusions.create", async () => {
    const input = exclusionInput(formData);
    if (input === null) {
      return failure<SuggestionExclusion>("invalid_request");
    }

    return withExclusionSession(
      (token) => createSuggestionExclusion(token, input),
      "Ignored keyword added.",
      true,
    );
  });
}

export async function updateSuggestionExclusionAction(
  formData: FormData,
): Promise<SuggestionExclusionActionResult<SuggestionExclusion>> {
  return observeOperation("action.suggestion_exclusions.update", async () => {
    const id = formString(formData, "id");
    const input = exclusionInput(formData);
    if (!id || input === null) {
      return failure<SuggestionExclusion>("invalid_request");
    }

    return withExclusionSession(
      (token) => updateSuggestionExclusion(token, id, input),
      "Ignored keyword updated.",
      true,
    );
  });
}

export async function deleteSuggestionExclusionAction(
  formData: FormData,
): Promise<SuggestionExclusionActionResult> {
  return observeOperation("action.suggestion_exclusions.delete", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }

    return withExclusionSession(
      (token) => deleteSuggestionExclusion(token, id),
      "Ignored keyword removed.",
    );
  });
}
