"use server";

import "server-only";
import { markOperationFailure, observeOperation } from "./operational-health/observations";

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import {
  applySuggestedCategoryGroup,
  createCategoryGroup,
  deleteCategoryGroup,
  listCategoryGroups,
  renameCategoryGroup,
  setCategoryGroupMembership,
} from "@/lib/server/backend-client";
import type {
  CategoryGroupSnapshot,
  FinanceRequestErrorKind,
  FinanceRequestResult,
} from "@/lib/server/backend-client";

export type CategoryGroupActionResult = {
  ok: boolean;
  message: string;
  errorKind?: FinanceRequestErrorKind;
  value?: CategoryGroupSnapshot;
};

const SESSION_EXPIRED_MESSAGE = "Your session has expired. Please sign in again.";
const MAX_SIGNED_BIGINT = BigInt("9223372036854775807");

const ERROR_MESSAGES: Record<FinanceRequestErrorKind, string> = {
  invalid_request: "That group name or value could not be accepted.",
  unauthorized: SESSION_EXPIRED_MESSAGE,
  duplicate_name: "A category or tag with that name already exists.",
  system_category_immutable: "The Uncategorised system bucket cannot be changed.",
  kind_change_confirmation_required: "Confirm the category kind change before saving.",
  not_found: "That group or category no longer exists. Reload the current configuration.",
  rate_limited: "Too many requests. Please try again in a few minutes.",
  request_too_large: "That request was too large to accept.",
  budget_version_conflict: "This plan changed in another tab. Reload the current amounts.",
  budget_category_ineligible: "That category can no longer carry a planned amount.",
  budget_impact_confirmation_required:
    "Review the current planned amount before changing this category.",
  budget_impact_changed: "The planned amount changed after you reviewed it.",
  budget_busy: "The plan is busy. Please try again.",
  category_group_version_conflict:
    "The expense groups changed in another tab. Reload the current configuration before trying again.",
  duplicate_group_name: "A group with that name already exists.",
  category_group_category_ineligible:
    "That category is not an Expense category, so it cannot join an expense group.",
  category_group_busy: "The group editor is busy. Please try again.",
  unknown_outcome:
    "We could not confirm whether that change was saved. Reload the current configuration before trying again.",
  unavailable: "Something went wrong. Please try again later.",
};

function failure(kind: FinanceRequestErrorKind): CategoryGroupActionResult {
  return { ok: false, message: ERROR_MESSAGES[kind], errorKind: kind };
}

async function sessionToken(): Promise<string | null> {
  try {
    return (await auth())?.user?.backendToken ?? null;
  } catch {
    markOperationFailure();
    return null;
  }
}

function formString(formData: FormData, name: string): string | null {
  const value = formData.get(name);
  return typeof value === "string" ? value : null;
}

function isCanonicalUuid(value: string | null): value is string {
  return (
    value !== null && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)
  );
}

function isCanonicalRevision(value: string | null): value is string {
  return (
    value !== null && /^(0|[1-9][0-9]{0,18})$/.test(value) && BigInt(value) <= MAX_SIGNED_BIGINT
  );
}

function revalidateWorkspace() {
  for (const path of ["/settings", "/home", "/transactions", "/imports", "/budgets"]) {
    revalidatePath(path);
  }
  revalidatePath("/home", "layout");
}

async function run(
  operation: (token: string) => Promise<FinanceRequestResult<CategoryGroupSnapshot>>,
  successMessage: string,
  write: boolean,
): Promise<CategoryGroupActionResult> {
  const token = await sessionToken();
  if (!token) {
    return { ok: false, message: SESSION_EXPIRED_MESSAGE, errorKind: "unauthorized" };
  }

  let result: FinanceRequestResult<CategoryGroupSnapshot>;
  try {
    result = await operation(token);
  } catch {
    // The browser lost the action's reply. A write may still have committed,
    // so it must stay visibly unconfirmed rather than become a generic failure.
    return failure(write ? "unknown_outcome" : "unavailable");
  }

  if (!result.ok) {
    return failure(result.kind);
  }

  if (write) {
    try {
      revalidateWorkspace();
    } catch {
      // A known, validated mutation stays successful even when cache
      // revalidation fails; the returned snapshot is the commit's canonical body.
    }
  }

  return { ok: true, message: successMessage, value: result.value };
}

export async function reloadCategoryGroupsAction(): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.reload", () =>
    run((token) => listCategoryGroups(token), "Groups loaded.", false),
  );
}

export async function createCategoryGroupAction(
  formData: FormData,
): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.create", async () => {
    const displayName = formString(formData, "display_name");
    const expectedRevision = formString(formData, "expected_revision");
    if (displayName === null || !isCanonicalRevision(expectedRevision)) {
      return failure("invalid_request");
    }

    return run(
      (token) =>
        createCategoryGroup(token, {
          display_name: displayName,
          expected_revision: expectedRevision,
        }),
      "Expense group created.",
      true,
    );
  });
}

export async function renameCategoryGroupAction(
  formData: FormData,
): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.rename", async () => {
    const id = formString(formData, "id");
    const displayName = formString(formData, "display_name");
    const expectedRevision = formString(formData, "expected_revision");
    if (!isCanonicalUuid(id) || displayName === null || !isCanonicalRevision(expectedRevision)) {
      return failure("invalid_request");
    }

    return run(
      (token) =>
        renameCategoryGroup(token, id, {
          display_name: displayName,
          expected_revision: expectedRevision,
        }),
      "Expense group renamed.",
      true,
    );
  });
}

export async function deleteCategoryGroupAction(
  formData: FormData,
): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.delete", async () => {
    const id = formString(formData, "id");
    const expectedRevision = formString(formData, "expected_revision");
    if (!isCanonicalUuid(id) || !isCanonicalRevision(expectedRevision)) {
      return failure("invalid_request");
    }

    return run(
      (token) => deleteCategoryGroup(token, id, expectedRevision),
      "Expense group removed. Its categories are now ungrouped.",
      true,
    );
  });
}

export async function applySuggestedCategoryGroupAction(
  formData: FormData,
): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.apply_suggested", async () => {
    const displayName = formString(formData, "display_name");
    const expectedRevision = formString(formData, "expected_revision");
    if (displayName === null || !isCanonicalRevision(expectedRevision)) {
      return failure("invalid_request");
    }

    return run(
      (token) =>
        applySuggestedCategoryGroup(token, {
          display_name: displayName,
          expected_revision: expectedRevision,
        }),
      "Suggested expense group added. Existing groups and customized categories were left alone.",
      true,
    );
  });
}

export async function setCategoryGroupMembershipAction(
  formData: FormData,
): Promise<CategoryGroupActionResult> {
  return observeOperation("action.category_groups.set_membership", async () => {
    const categoryId = formString(formData, "category_id");
    const groupId = formString(formData, "group_id");
    const expectedRevision = formString(formData, "expected_revision");
    if (
      !isCanonicalUuid(categoryId) ||
      groupId === null ||
      !isCanonicalRevision(expectedRevision) ||
      (groupId !== "" && !isCanonicalUuid(groupId))
    ) {
      return failure("invalid_request");
    }

    return run(
      (token) =>
        setCategoryGroupMembership(token, categoryId, {
          group_id: groupId === "" ? null : groupId,
          expected_revision: expectedRevision,
        }),
      groupId === "" ? "Category removed from its group." : "Category moved to the group.",
      true,
    );
  });
}
