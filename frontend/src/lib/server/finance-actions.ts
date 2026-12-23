"use server";

import "server-only";
import { markOperationFailure, observeOperation } from "./operational-health/observations";

import { revalidatePath } from "next/cache";

import { formatMoney } from "@/lib/money-format";
import { auth } from "@/auth";
import {
  archiveCategory,
  archiveFinancialAccount,
  archiveMerchantTag,
  createCategory,
  createFinancialAccount,
  createMerchantTag,
  deleteCategory,
  deleteMerchantTag,
  getCategoryBudgetImpact,
  restoreCategory,
  restoreFinancialAccount,
  restoreMerchantTag,
  updateCategory,
  updateFinancialAccount,
  updateMerchantTag,
} from "@/lib/server/backend-client";
import type {
  Category,
  CategoryBudgetImpact,
  CategoryMutationResult,
  DeleteCategoryResult,
  FinanceRequestErrorKind,
  FinanceRequestResult,
  MerchantTag,
  UserCategoryKind,
} from "@/lib/server/backend-client";

export type FinanceActionResult<T = unknown> = {
  ok: boolean;
  message: string;
  errorKind?: FinanceRequestErrorKind;
  value?: T;
};

const SESSION_EXPIRED_MESSAGE = "Your session has expired. Please sign in again.";

const ERROR_MESSAGES: Record<FinanceRequestErrorKind, string> = {
  invalid_request: "That name or value could not be accepted.",
  unauthorized: SESSION_EXPIRED_MESSAGE,
  duplicate_name: "A category or tag with that name already exists.",
  system_category_immutable: "The Uncategorised system bucket cannot be changed.",
  kind_change_confirmation_required: "Confirm the category kind change before saving.",
  not_found: "That item no longer exists. Refresh the page and try again.",
  rate_limited: "Too many requests. Please try again in a few minutes.",
  request_too_large: "That request was too large to accept.",
  budget_version_conflict:
    "This plan changed in another tab. Reload the current amounts before trying again.",
  budget_category_ineligible: "That category can no longer carry a planned amount.",
  budget_impact_confirmation_required:
    "Review the current planned amount before changing or deleting this category.",
  budget_impact_changed:
    "The planned amount changed after you reviewed it. Load the current amount and confirm again.",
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

function failure<T = unknown>(kind: FinanceRequestErrorKind): FinanceActionResult<T> {
  return { ok: false, message: ERROR_MESSAGES[kind], errorKind: kind };
}

function success(message: string): FinanceActionResult {
  return { ok: true, message };
}

function revalidateWorkspace() {
  for (const path of ["/settings", "/home", "/transactions", "/imports", "/budgets"]) {
    revalidatePath(path);
  }
  revalidatePath("/home", "layout");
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

function formChecked(formData: FormData, name: string): boolean {
  const value = formData.get(name);
  return value === "true" || value === "on" || value === "1";
}

function isUserCategoryKind(value: string | null): value is UserCategoryKind {
  return value === "Expense" || value === "Income" || value === "Transfer" || value === "Excluded";
}

function isCategoryId(value: string): boolean {
  return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
}

async function withSession<T>(
  run: (token: string) => Promise<FinanceRequestResult<T>>,
  successMessage: string,
  includeValue = false,
  revalidate = true,
  write = true,
): Promise<FinanceActionResult<T>> {
  const token = await sessionToken();
  if (!token) {
    return { ok: false, message: SESSION_EXPIRED_MESSAGE, errorKind: "unauthorized" };
  }

  let result: FinanceRequestResult<T>;
  try {
    result = await run(token);
  } catch {
    // The browser lost the action's reply. A write may still have committed, so
    // it must stay visibly unconfirmed rather than become a generic failure.
    return failure<T>(write ? "unknown_outcome" : "unavailable");
  }

  if (!result.ok) {
    return failure<T>(result.kind);
  }

  if (revalidate) {
    try {
      revalidateWorkspace();
    } catch {
      // A known, validated mutation stays successful even when cache
      // revalidation fails; the returned state is the commit's canonical body.
    }
  }

  return includeValue
    ? { ok: true, message: successMessage, value: result.value }
    : { ok: true, message: successMessage };
}

// --- Financial accounts ----------------------------------------------------

export async function createAccountAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.accounts.create", async () => {
    const displayName = formString(formData, "display_name");
    if (displayName === null) {
      return failure("invalid_request");
    }

    const institution = formString(formData, "institution");
    const input =
      institution === null || institution.trim() === ""
        ? { display_name: displayName }
        : { display_name: displayName, institution };

    return withSession(
      (token) => createFinancialAccount(token, input),
      "Financial account created.",
    );
  });
}

export async function renameAccountAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.accounts.rename", async () => {
    const id = formString(formData, "id");
    const displayName = formString(formData, "display_name");
    if (!id || displayName === null) {
      return failure("invalid_request");
    }

    // Institution is deliberately omitted so the stored value is preserved.
    return withSession(
      (token) => updateFinancialAccount(token, id, { display_name: displayName }),
      "Financial account renamed.",
    );
  });
}

export async function updateAccountInstitutionAction(
  formData: FormData,
): Promise<FinanceActionResult> {
  return observeOperation("action.accounts.set_institution", async () => {
    const id = formString(formData, "id");
    const displayName = formString(formData, "display_name");
    const institution = formString(formData, "institution");
    if (!id || displayName === null || institution === null) {
      return failure("invalid_request");
    }

    // An empty institution field is an explicit clear.
    const value = institution.trim() === "" ? null : institution;

    return withSession(
      (token) =>
        updateFinancialAccount(token, id, { display_name: displayName, institution: value }),
      "Institution updated.",
    );
  });
}

export async function archiveAccountAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.accounts.archive", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession(
      (token) => archiveFinancialAccount(token, id),
      "Financial account archived.",
    );
  });
}

export async function restoreAccountAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.accounts.restore", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession(
      (token) => restoreFinancialAccount(token, id),
      "Financial account restored.",
    );
  });
}

// --- Categories ------------------------------------------------------------

export async function createCategoryAction(
  formData: FormData,
): Promise<FinanceActionResult<Category>> {
  return observeOperation("action.categories.create", async () => {
    const displayName = formString(formData, "display_name");
    const kind = formString(formData, "kind");
    if (displayName === null || !isUserCategoryKind(kind)) {
      return failure<Category>("invalid_request");
    }

    return withSession(
      (token) => createCategory(token, { display_name: displayName, kind }),
      "Category created.",
      true,
    );
  });
}

export async function getCategoryBudgetImpactAction(
  categoryId: string,
): Promise<FinanceActionResult<CategoryBudgetImpact>> {
  return observeOperation("action.categories.budget_impact", async () => {
    if (!isCategoryId(categoryId)) {
      return failure<CategoryBudgetImpact>("invalid_request");
    }

    return withSession(
      (token) => getCategoryBudgetImpact(token, categoryId),
      "Plan amount loaded.",
      true,
      false,
      false,
    );
  });
}

export async function updateCategoryAction(
  formData: FormData,
): Promise<FinanceActionResult<CategoryMutationResult>> {
  return observeOperation("action.categories.update", async () => {
    const id = formString(formData, "id");
    const displayName = formString(formData, "display_name");
    const kind = formString(formData, "kind");
    if (!id || displayName === null || !isUserCategoryKind(kind)) {
      return failure<CategoryMutationResult>("invalid_request");
    }

    const budgetImpact = formString(formData, "budget_impact");
    const result = await withSession(
      (token) =>
        updateCategory(
          token,
          id,
          {
            display_name: displayName,
            kind,
            confirm_kind_change: formChecked(formData, "confirm_kind_change"),
          },
          budgetImpact,
        ),
      "Category updated.",
      true,
    );

    if (!result.ok) {
      return result;
    }
    if (result.value?.removed_planned_amount) {
      result.message = `Category updated. ${formatMoney(result.value.removed_planned_amount)} planned amount removed.`;
    }

    return { ok: true, message: result.message };
  });
}

export async function archiveCategoryAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.categories.archive", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession((token) => archiveCategory(token, id), "Category archived.");
  });
}

export async function restoreCategoryAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.categories.restore", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession((token) => restoreCategory(token, id), "Category restored.");
  });
}

export async function deleteCategoryAction(
  formData: FormData,
): Promise<FinanceActionResult<DeleteCategoryResult>> {
  return observeOperation("action.categories.delete", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure<DeleteCategoryResult>("invalid_request");
    }

    const budgetImpact = formString(formData, "budget_impact");
    const result = await withSession(
      (token) => deleteCategory(token, id, budgetImpact),
      "Category deleted.",
      true,
    );

    if (!result.ok) {
      return result;
    }
    if (result.value) {
      const count = result.value.reassigned_transaction_count;
      const moved = `${count} ${count === 1 ? "transaction" : "transactions"} moved to Uncategorised.`;
      result.message = result.value.removed_planned_amount
        ? `${moved} ${formatMoney(result.value.removed_planned_amount)} planned amount removed.`
        : moved;
    }

    return { ok: true, message: result.message };
  });
}

// --- Merchant tags ---------------------------------------------------------

export async function createMerchantTagAction(
  formData: FormData,
): Promise<FinanceActionResult<MerchantTag>> {
  return observeOperation("action.merchant_tags.create", async () => {
    const displayName = formString(formData, "display_name");
    if (displayName === null) {
      return failure<MerchantTag>("invalid_request");
    }
    return withSession((token) => createMerchantTag(token, displayName), "Tag created.", true);
  });
}

export async function updateMerchantTagAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.merchant_tags.update", async () => {
    const id = formString(formData, "id");
    const displayName = formString(formData, "display_name");
    if (!id || displayName === null) {
      return failure("invalid_request");
    }
    return withSession((token) => updateMerchantTag(token, id, displayName), "Tag renamed.");
  });
}

export async function archiveMerchantTagAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.merchant_tags.archive", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession((token) => archiveMerchantTag(token, id), "Tag archived.");
  });
}

export async function restoreMerchantTagAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.merchant_tags.restore", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }
    return withSession((token) => restoreMerchantTag(token, id), "Tag restored.");
  });
}

export async function deleteMerchantTagAction(formData: FormData): Promise<FinanceActionResult> {
  return observeOperation("action.merchant_tags.delete", async () => {
    const id = formString(formData, "id");
    if (!id) {
      return failure("invalid_request");
    }

    const token = await sessionToken();
    if (!token) {
      markOperationFailure("unauthorized");
      return { ok: false, message: SESSION_EXPIRED_MESSAGE, errorKind: "unavailable" };
    }

    try {
      const result = await deleteMerchantTag(token, id);
      if (!result.ok) {
        return failure(result.kind);
      }
      revalidateWorkspace();
      const count = result.value.unassigned_transaction_count;
      return success(`Tag removed from ${count} ${count === 1 ? "transaction" : "transactions"}.`);
    } catch {
      return failure("unavailable");
    }
  });
}
