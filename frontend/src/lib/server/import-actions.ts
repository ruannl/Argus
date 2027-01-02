"use server";

import "server-only";

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import {
  markOperation,
  markOperationFailure,
  observeOperation,
} from "./operational-health/observations";
import { IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS } from "@/lib/import-review-view";
import {
  abandonImportReview,
  commitImportReview,
  deleteImportStatement,
  getImportReviewOwnership,
  patchImportReview,
  queryImportReview,
  queryImportCandidates,
  refreshImportReview,
  setImportVisibility,
} from "@/lib/server/backend-client";
import type {
  ImportErrorKind,
  ImportRequestResult,
  ImportReviewDecision,
  ImportReviewDetail,
  ImportReviewQuery,
  ImportReviewSummary,
  ImportStatementSummary,
} from "@/lib/server/backend-client";

export type ImportReviewQueryResult =
  | { ok: true; review: ImportReviewDetail }
  | {
      ok: false;
      message: string;
      errorKind?: ImportErrorKind;
      authRequired?: boolean;
    };

export type ImportActionResult = {
  ok: boolean;
  message: string;
  errorKind?: ImportErrorKind;
  existingImportIds?: string[];
  review?: ImportReviewSummary;
  statement?: ImportStatementSummary;
  statementId?: string;
  replayed?: boolean;
  deletedTransactionCount?: number;
  /**
   * The action could not run because the backend session was missing. This is
   * not a result from the import itself, so callers must not read it as a
   * failed or committed import.
   */
  authRequired?: boolean;
  /**
   * A commit check returned the ordinary not-found response, but the current
   * sign-in cannot read the review either. The response therefore cannot
   * prove that this attempt did not create an import, and the exact recovery
   * record must be kept.
   */
  ownershipUnverified?: boolean;
};

const SESSION_EXPIRED_MESSAGE = "Your session has expired. Please sign in again.";

const ERROR_MESSAGES: Record<ImportErrorKind, string> = {
  invalid_request: "That request could not be accepted. Refresh the review and try again.",
  file_too_large: "That statement is larger than the 10 MB limit.",
  unsupported_format:
    "That file type is not supported. Use an FNB CSV/ZIP, a Standard Bank PDF, an FNB Private Wealth Credit Card PDF, an FNB Fusion Private Wealth Cheque PDF, or a mapped CSV.",
  unsupported_encoding: "That CSV is not valid UTF-8. Re-export it as UTF-8 and try again.",
  unsafe_archive: "That archive is unsafe or contains something other than one root-level CSV.",
  encrypted_pdf:
    "That PDF requires a password or uses unsupported protection. No records were changed.",
  text_pdf_required:
    "That PDF is not a supported text-based statement. Scanned or image-only PDFs, and unrecognised images, are outside the MVP.",
  unsupported_layout: "That statement layout is not recognised. No records were changed.",
  budget_facility_unsupported:
    "That statement includes Budget Facility activity, which is not supported. No records were changed.",
  processing_limit: "That statement exceeds a processing limit. No records were changed.",
  format_confirmation_required: "Confirm the format mapping and statement dates before continuing.",
  pdf_import_deferred:
    "PDF import is not available in this build. Use an FNB CSV/ZIP or a mapped CSV.",
  import_busy: "Another statement is being processed. Try again in a moment.",
  not_found: "That item no longer exists. Refresh the page and try again.",
  review_expired: "That review has expired. Upload the statement again to prepare a new review.",
  import_deleted: "That import was deleted. Its old operation cannot be replayed.",
  review_stale: "The account changed while you reviewed. Refresh the review before committing.",
  version_conflict: "The review changed in another tab. Refresh before saving.",
  statement_repeat:
    "This statement was already imported. Explicitly confirm the repeat to continue.",
  idempotency_conflict: "That operation was already used for different content.",
  account_archived: "That financial account is archived. Restore it in Settings before importing.",
  identity_conflict: "An identity check failed. No records were changed.",
  tag_unavailable: "A selected tag was deleted or archived. Choose it again or remove it.",
  category_unavailable:
    "A selected category was deleted, archived, or is not selectable. Choose it again or clear it.",
  no_included_rows:
    "Nothing is included. Skip invalid rows only after including at least one valid row.",
  invalid_rows: "Invalid rows must be marked as skipped before committing.",
  duplicate_decision_required:
    "Resolve every repeated-row group, uncertain description match or CSV/PDF comparison decision before committing.",
  description_decision_required:
    "Rows without a readable description need a keep-without-description decision or must be skipped before committing.",
  rate_limited: "Too many import requests. Try again in a few minutes.",
  unavailable: "Something went wrong. Please try again later.",
};

function failure(kind: ImportErrorKind, existingImportIds?: string[]): ImportActionResult {
  return {
    ok: false,
    message: ERROR_MESSAGES[kind],
    errorKind: kind,
    existingImportIds,
  };
}

function sessionExpired(): ImportActionResult {
  return {
    ...failure("unavailable"),
    message: SESSION_EXPIRED_MESSAGE,
    authRequired: true,
  };
}

function failureFrom(result: ImportRequestResult<unknown>): ImportActionResult {
  if (result.ok) return failure("unavailable");
  if (result.authRequired) return sessionExpired();
  return failure(result.kind, result.existingImportIds);
}

function revalidateWorkspace() {
  for (const path of ["/imports", "/home", "/transactions", "/settings", "/budgets"]) {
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

function validReviewQuery(query: ImportReviewQuery): boolean {
  if (query.pending_only !== undefined && typeof query.pending_only !== "boolean") return false;
  if ("candidate_row_id" in query || "expected_review_version" in query) return false;
  if (query.page !== undefined && (!Number.isSafeInteger(query.page) || query.page < 1)) {
    return false;
  }
  if (
    query.page_size !== undefined &&
    (!Number.isSafeInteger(query.page_size) || query.page_size < 1 || query.page_size > 200)
  ) {
    return false;
  }
  if (
    query.sort_direction !== undefined &&
    query.sort_direction !== "asc" &&
    query.sort_direction !== "desc"
  ) {
    return false;
  }
  if (
    query.duplicates !== undefined &&
    query.duplicates !== "possible" &&
    query.duplicates !== "exclude"
  ) {
    return false;
  }
  if (query.comparison !== undefined && query.comparison !== "exclude") {
    return false;
  }
  if (query.repeats !== undefined && query.repeats !== "file") {
    return false;
  }
  if (query.untagged !== undefined && typeof query.untagged !== "boolean") {
    return false;
  }
  if (
    query.description !== undefined &&
    (typeof query.description !== "string" ||
      query.description.includes("\0") ||
      Array.from(query.description).length > IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS)
  ) {
    return false;
  }
  return true;
}

export async function queryImportCandidatesAction(
  reviewId: string,
  rowId: string,
  version: number,
  page: number,
) {
  return observeOperation("action.imports.query_review", async () => {
    if (
      !Number.isSafeInteger(page) ||
      page < 1 ||
      page > 4000 ||
      !Number.isSafeInteger(version) ||
      version < 1 ||
      ![reviewId, rowId].every((id) => typeof id === "string" && /^[0-9a-f-]{36}$/i.test(id))
    )
      return failure("invalid_request");
    const token = await sessionToken();
    if (!token) return sessionExpired();
    try {
      const result = await queryImportCandidates(token, reviewId, rowId, version, page);
      if (!result.ok) return failureFrom(result);
      return { ok: true as const, candidates: result.value };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function queryImportReviewAction(
  reviewId: string,
  query: ImportReviewQuery,
): Promise<ImportReviewQueryResult> {
  return observeOperation("action.imports.query_review", async () => {
    if (!validReviewQuery(query)) {
      return { ok: false, message: ERROR_MESSAGES.invalid_request, errorKind: "invalid_request" };
    }
    const token = await sessionToken();
    if (!token) {
      return {
        ok: false,
        message: SESSION_EXPIRED_MESSAGE,
        errorKind: "unavailable",
        authRequired: true,
      };
    }
    try {
      const result = await queryImportReview(token, reviewId, query);
      if (!result.ok) {
        if (result.authRequired) {
          return {
            ok: false,
            message: SESSION_EXPIRED_MESSAGE,
            errorKind: "unavailable",
            authRequired: true,
          };
        }
        return { ok: false, message: ERROR_MESSAGES[result.kind], errorKind: result.kind };
      }
      return { ok: true, review: result.value };
    } catch {
      return { ok: false, message: ERROR_MESSAGES.unavailable, errorKind: "unavailable" };
    }
  });
}

export async function patchImportReviewAction(
  reviewId: string,
  expectedReviewVersion: number,
  decisions: ImportReviewDecision[],
  statementOverride?: boolean,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.update_review", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await patchImportReview(
        token,
        reviewId,
        expectedReviewVersion,
        decisions,
        statementOverride,
      );
      if (!result.ok) return failureFrom(result);
      // The review route is force-dynamic and the workspace applies the
      // returned review state in place. Calling revalidatePath here makes
      // Next.js re-render the entire route after every row change, fetching
      // five extra backend responses per decision and exhausting the finance
      // rate-limit budget during a large statement review.
      return { ok: true, message: "Review updated.", review: result.value };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function refreshImportReviewAction(
  reviewId: string,
  expectedReviewVersion: number,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.refresh_review", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await refreshImportReview(token, reviewId, expectedReviewVersion);
      if (!result.ok) return failureFrom(result);
      return {
        ok: true,
        message: "Duplicates refreshed. Confirm the updated review before committing.",
        review: result.value,
      };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function commitImportReviewAction(
  reviewId: string,
  expectedReviewVersion: number,
  confirmedSummaryHash: string,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.commit", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await commitImportReview(
        token,
        reviewId,
        expectedReviewVersion,
        confirmedSummaryHash,
      );
      if (!result.ok) {
        if (result.kind === "not_found") {
          const ownership = await getImportReviewOwnership(token, reviewId);
          if (ownership === "ambiguous") {
            markOperation({ outcome: "unknown_completion" });
            return { ...failure("not_found"), ownershipUnverified: true };
          }
        }
        return failureFrom(result);
      }
      revalidateWorkspace();
      return {
        ok: true,
        message: result.value.replayed
          ? "This import was already committed. Showing the existing statement."
          : "Statement imported.",
        statementId: result.value.statement.id,
        statement: result.value.statement,
        replayed: result.value.replayed,
      };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function abandonImportReviewAction(
  reviewId: string,
  expectedReviewVersion: number,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.abandon", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await abandonImportReview(token, reviewId, expectedReviewVersion);
      if (!result.ok) return failureFrom(result);
      revalidateWorkspace();
      return {
        ok: true,
        message: result.value.committed
          ? "This review was already committed. Showing the existing statement."
          : "Review abandoned. No import was created.",
        statementId: result.value.statement?.id,
        statement: result.value.statement ?? undefined,
      };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function setImportVisibilityAction(
  statementId: string,
  hidden: boolean,
  expectedVersion: number,
  expectedTransactionCount: number,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.set_visibility", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await setImportVisibility(
        token,
        statementId,
        hidden,
        expectedVersion,
        expectedTransactionCount,
      );
      if (!result.ok) return failureFrom(result);
      revalidateWorkspace();
      return {
        ok: true,
        message: hidden ? "Statement hidden." : "Statement restored.",
        statement: result.value,
      };
    } catch {
      return failure("unavailable");
    }
  });
}

export async function deleteImportStatementAction(
  statementId: string,
  expectedVersion: number,
  expectedTransactionCount: number,
): Promise<ImportActionResult> {
  return observeOperation("action.imports.delete", async () => {
    const token = await sessionToken();
    if (!token) {
      return sessionExpired();
    }
    try {
      const result = await deleteImportStatement(
        token,
        statementId,
        expectedVersion,
        expectedTransactionCount,
      );
      if (!result.ok) return failureFrom(result);
      revalidateWorkspace();
      return {
        ok: true,
        message: `Statement deleted with ${result.value.deleted_transaction_count} transaction${
          result.value.deleted_transaction_count === 1 ? "" : "s"
        }.`,
        statementId,
        deletedTransactionCount: result.value.deleted_transaction_count,
      };
    } catch {
      return failure("unavailable");
    }
  });
}
