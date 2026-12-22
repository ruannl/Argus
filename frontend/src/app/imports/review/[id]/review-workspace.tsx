"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { Fragment, useEffect, useRef, useState } from "react";

import {
  EDITOR_ROW_CLASS,
  STATUS_PILL_CLASS,
  TABLE_CLASS,
  TABLE_HEAD_CLASS,
  TABLE_ROW_CLASS,
  TABLE_WRAPPER_CLASS,
  TD_CLASS,
  TH_CLASS,
} from "@/components/table-styles";
import { createMerchantTagAction } from "@/lib/server/finance-actions";
import {
  abandonImportReviewAction,
  commitImportReviewAction,
  patchImportReviewAction,
  queryImportReviewAction,
  refreshImportReviewAction,
} from "@/lib/server/import-actions";
import type { ImportActionResult } from "@/lib/server/import-actions";
import type {
  Category,
  ImportReviewDecision,
  ImportReviewDetail,
  ImportReviewRow,
  ImportReviewSummary,
  MerchantTag,
} from "@/lib/server/backend-client";

import { sortByDisplayName } from "@/lib/display-order";
import { IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS } from "@/lib/import-review-view";
import { suggestionEvidenceLabel } from "@/lib/suggestion-evidence";

import CommitRecovery from "./commit-recovery";
import {
  clearCommitTupleIfMatches,
  saveCommitTuple,
  useCommitTuple,
  type CommitTuple,
} from "./commit-tuple";
import { REVIEW_PAGE_SIZES } from "./review-page-sizes";

type ReviewWorkspaceProps = {
  review: ImportReviewDetail;
  categories: Category[];
  categoriesUnavailable: boolean;
  tags: MerchantTag[];
  pageSize: number;
  possibleOnly: boolean;
  excludePossible: boolean;
  repeatsInFile: boolean;
  untaggedOnly: boolean;
  sortDirection: "asc" | "desc";
};

type Message = { tone: "status" | "error"; text: string };
type ChooserMode = "idle" | "selection" | "row";
type SelectedRowLabel = {
  description: string;
  sourceLine: number;
  transactionDate: string | null;
};

/**
 * One category-only request updates at most this many rows. The backend
 * rejects larger decision lists, so selection and batch assignment stop here.
 */
const MAX_SELECTED_ROWS = 200;

const VALIDATION_MESSAGES: Record<string, string> = {
  invalid_date: "Date is invalid or unresolved.",
  date_outside_period: "Date is outside the confirmed statement period.",
  future_date: "Date is in the future.",
  century_required: "Choose the two-digit-year century.",
  invalid_amount: "Amount is invalid.",
  missing_amount: "No amount was found.",
  multiple_amounts: "More than one flow column is populated.",
  invalid_field_count: "Field count does not match the header.",
  empty_description: "Description is empty; the display fallback is not identity.",
  description_too_long: "Description is too long.",
  invalid_sign: "Amount sign conflicts with the selected direction.",
  identity_conflict: "Identity conflict.",
};

function suppressed(row: ImportReviewRow): boolean {
  return row.duplicate_state === "suppressed" || row.duplicate_state === "suppressed_within_file";
}

function possibleDuplicate(row: ImportReviewRow): boolean {
  return (
    !row.skip &&
    (row.near_candidate_total > 0 || row.duplicate_reasons.includes("stable_id_changed"))
  );
}

function blockingReason(row: ImportReviewRow): string | null {
  if (row.validation_codes.length > 0 && !row.skip) {
    return "Invalid row: mark it skipped or fix the source before importing.";
  }
  if (row.within_file_state === "pending" && !row.skip) {
    return "Repeated row: choose keep-all, skip-all, or a per-row decision.";
  }
  if (row.skip && row.override) {
    return "A skipped row cannot also be overridden.";
  }
  return null;
}

/**
 * A row can carry a deliberate category only when the import will use it as a
 * transaction. Skipped, suppressed-without-override and invalid rows cannot
 * contribute one, so batch selection never includes them.
 */
function categorisable(row: ImportReviewRow): boolean {
  return (
    !row.skip &&
    !(suppressed(row) && !row.override) &&
    row.within_file_state !== "pending" &&
    row.validation_codes.length === 0 &&
    row.transaction_date !== null &&
    row.amount !== null
  );
}

function decideRow(row: ImportReviewRow, decision: ImportReviewDecision): ImportReviewRow {
  if (decision.within_file_action) {
    if (row.within_file_group !== decision.within_file_group) {
      return row;
    }
    const skip = decision.within_file_action === "skip_all";
    return {
      ...row,
      skip,
      within_file_state: skip ? "skip" : "keep",
      override: skip ? false : row.override,
    };
  }
  if (row.row_id !== decision.row_id) {
    return row;
  }
  const selectedCategoryId = decision.reset_category_to_suggestion
    ? row.suggested_category_id
    : decision.selected_category_id !== undefined
      ? decision.selected_category_id
      : row.selected_category_id;
  const categoryDecided = decision.reset_category_to_suggestion
    ? false
    : decision.selected_category_id !== undefined
      ? true
      : row.category_decided;
  return {
    ...row,
    skip: decision.skip ?? row.skip,
    override: decision.override ?? row.override,
    within_file_state: decision.within_file_state ?? row.within_file_state,
    selected_tag_ids: decision.selected_tag_ids ?? row.selected_tag_ids,
    selected_category_id: selectedCategoryId,
    category_decided: categoryDecided,
  };
}

function nextUndecidedRowId(afterRowId: string, rows: ImportReviewRow[]): string | null {
  const index = rows.findIndex((row) => row.row_id === afterRowId);
  if (index < 0) return null;
  const next = rows.slice(index + 1).find((row) => categorisable(row) && !row.category_decided);
  return next?.row_id ?? null;
}

function reviewHref(
  reviewId: string,
  page: number,
  pageSize: number,
  sortDirection: "asc" | "desc",
  possibleOnly: boolean,
  excludePossible: boolean,
  repeatsInFile: boolean,
  untaggedOnly: boolean,
): string {
  const params = new URLSearchParams({
    page: String(page),
    page_size: String(pageSize),
    sort_direction: sortDirection,
  });
  if (possibleOnly) {
    params.set("duplicates", "possible");
  } else if (excludePossible) {
    params.set("duplicates", "exclude");
  }
  if (repeatsInFile) {
    params.set("repeats", "file");
  }
  if (untaggedOnly) {
    params.set("untagged", "true");
  }
  return `/imports/review/${reviewId}?${params.toString()}`;
}

export default function ReviewWorkspace({
  review,
  categories,
  categoriesUnavailable,
  tags,
  pageSize,
  possibleOnly,
  excludePossible,
  repeatsInFile,
  untaggedOnly,
  sortDirection,
}: ReviewWorkspaceProps) {
  const router = useRouter();
  const [summary, setSummary] = useState(review.summary);
  const [version, setVersion] = useState(summary.version);
  const [hash, setHash] = useState(summary.summary_hash);
  const [rows, setRows] = useState(review.page.rows);
  const [viewTotal, setViewTotal] = useState(review.page.total);
  const [viewPage, setViewPage] = useState(review.page.page);
  const [viewPageSize, setViewPageSize] = useState(review.page.page_size);
  const [descriptionInput, setDescriptionInput] = useState("");
  const [descriptionFilter, setDescriptionFilter] = useState("");
  const [tagList, setTagList] = useState(tags);
  const categoryList = categories;
  const categoriesById = new Map(categoryList.map((category) => [category.id, category]));
  const assignableCategories = sortByDisplayName(
    categoryList.filter((category) => !category.is_archived && category.kind !== "Uncategorised"),
  );
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<Message | null>(null);
  const [repeat, setRepeat] = useState<string[] | null>(null);
  const [confirmAbandon, setConfirmAbandon] = useState(false);
  const [expandedRowId, setExpandedRowId] = useState<string | null>(null);
  const [selectedRowIds, setSelectedRowIds] = useState<string[]>([]);
  const [selectedLabels, setSelectedLabels] = useState<Record<string, SelectedRowLabel>>({});
  const [chooserMode, setChooserMode] = useState<ChooserMode>("idle");
  const [activeRowId, setActiveRowId] = useState<string | null>(null);
  const [memoryTuple, setMemoryTuple] = useState<CommitTuple | null>(null);
  const [mutationBlocked, setMutationBlocked] = useState(false);
  const [authRequired, setAuthRequired] = useState(false);
  const viewKey = `${review.summary.id}:${review.page.page}:${review.page.page_size}:${sortDirection}:${possibleOnly}:${excludePossible}:${repeatsInFile}:${untaggedOnly}`;
  // The rows, page metadata, version and hash are adopted together. A view
  // change is read-only until a coherent read for the requested view arrives.
  const [adoptedViewKey, setAdoptedViewKey] = useState(viewKey);
  const viewPending = adoptedViewKey !== viewKey;
  const commitRecord = useCommitTuple(summary.id);
  const pendingCommit =
    memoryTuple !== null || commitRecord.state === "found" || commitRecord.state === "invalid";
  const inFlightRef = useRef(false);
  const versionRef = useRef(version);
  const hashRef = useRef(hash);
  const reviewIdRef = useRef(summary.id);
  const viewKeyRef = useRef<string | null>(viewKey);
  const adoptedViewKeyRef = useRef(viewKey);
  const staleRefreshRef = useRef<string | null>(null);
  const targetingInvalidRef = useRef(false);
  const chooserRef = useRef<HTMLElement | null>(null);
  const activationStartRef = useRef<string | null>(null);
  const suppressClickRef = useRef(false);
  const tagsById = new Map(tagList.map((tag) => [tag.id, tag]));
  const totalPages = Math.max(1, Math.ceil(viewTotal / viewPageSize));
  const invalidUnskipped = summary.invalid_unskipped_count > 0;
  const pendingGroups = summary.within_file_pending_count > 0;
  const hasReviewedOutcome = summary.imported_count > 0 || summary.suppressed_count > 0;
  const includedCount = summary.imported_count;
  const activeRow =
    chooserMode === "row" ? (rows.find((row) => row.row_id === activeRowId) ?? null) : null;
  const activeRowNumber =
    activeRow === null
      ? null
      : (viewPage - 1) * viewPageSize +
        rows.findIndex((row) => row.row_id === activeRow.row_id) +
        1;
  const selectionTarget = chooserMode === "selection" && selectedRowIds.length > 0;
  const chooserTargetLabel = selectionTarget
    ? `${selectedRowIds.length} selected row${selectedRowIds.length === 1 ? "" : "s"}`
    : activeRow !== null && activeRowNumber !== null
      ? `row ${activeRowNumber}`
      : null;
  const offScreenSelectedCount = selectedRowIds.filter(
    (rowId) => !rows.some((row) => row.row_id === rowId),
  ).length;
  const signInReturnTo = reviewHref(
    summary.id,
    review.page.page,
    pageSize,
    sortDirection,
    possibleOnly,
    excludePossible,
    repeatsInFile,
    untaggedOnly,
  );
  const canCommit =
    !busy &&
    !pendingCommit &&
    !mutationBlocked &&
    !viewPending &&
    !invalidUnskipped &&
    !pendingGroups &&
    hasReviewedOutcome;
  const commitBlockers: string[] = [];
  if (pendingCommit) {
    commitBlockers.push(
      "An earlier commit attempt has no confirmed result. Check it above before starting another.",
    );
  }
  if (invalidUnskipped) {
    commitBlockers.push(
      `${summary.invalid_unskipped_count} invalid row${
        summary.invalid_unskipped_count === 1 ? "" : "s"
      } must be marked as skipped before committing.`,
    );
  }
  if (pendingGroups) {
    commitBlockers.push(
      `${summary.within_file_pending_count} repeated-row group${
        summary.within_file_pending_count === 1 ? "" : "s"
      } still need${
        summary.within_file_pending_count === 1 ? "s" : ""
      } a decision. Open Details on a row marked "Repeats in file" and choose keep all, skip all, or skip this row only.`,
    );
  }
  if (!hasReviewedOutcome) {
    commitBlockers.push(
      "Nothing will be imported yet. Include at least one valid row, or keep a suppressed row included, before committing.",
    );
  }

  // The review page keeps one client owner across page, sort and filter
  // changes. The confirmed version wins; a newer version invalidates any
  // targeting made against the previous version, and a current read is the
  // only thing that clears a blocked mutation state. Rows, page metadata,
  // version and hash are adopted as one snapshot: while the requested view
  // has no coherent read, every category control stays inert.
  useEffect(() => {
    const viewChanged = adoptedViewKeyRef.current !== viewKey;
    // The requested view is tracked even when its read is rejected, so a
    // delayed acknowledgement cannot advance the chooser onto a hidden row.
    viewKeyRef.current = viewKey;

    const incomingVersion = review.summary.version;
    if (review.summary.id !== reviewIdRef.current) {
      // A different review never inherits selection, focus or recovery state.
      reviewIdRef.current = review.summary.id;
      versionRef.current = incomingVersion;
      hashRef.current = review.summary.summary_hash;
      adoptedViewKeyRef.current = viewKey;
      setAdoptedViewKey(viewKey);
      setSummary(review.summary);
      setVersion(incomingVersion);
      setHash(review.summary.summary_hash);
      setRows(review.page.rows);
      setViewTotal(review.page.total);
      setViewPage(review.page.page);
      setViewPageSize(review.page.page_size);
      setDescriptionInput("");
      setDescriptionFilter("");
      setMemoryTuple(null);
      setMutationBlocked(false);
      setAuthRequired(false);
      setChooserMode("idle");
      setActiveRowId(null);
      setSelectedRowIds([]);
      setSelectedLabels({});
      setMessage(null);
      targetingInvalidRef.current = false;
      staleRefreshRef.current = null;
      return;
    }

    if (incomingVersion < versionRef.current) {
      // A newer confirmed state already exists locally. Keep the confirmed
      // rows and make the mismatched view read-only until a coherent read
      // succeeds; do not let a late page response enable stale controls.
      if (viewChanged && staleRefreshRef.current !== viewKey) {
        staleRefreshRef.current = viewKey;
        router.refresh();
      }
      return;
    }

    const versionChanged = incomingVersion > versionRef.current;
    const targetingInvalid = targetingInvalidRef.current;
    versionRef.current = incomingVersion;
    hashRef.current = review.summary.summary_hash;
    adoptedViewKeyRef.current = viewKey;
    setAdoptedViewKey(viewKey);
    staleRefreshRef.current = null;
    targetingInvalidRef.current = false;
    setSummary(review.summary);
    setVersion(incomingVersion);
    setHash(review.summary.summary_hash);
    setRows(review.page.rows);
    setViewTotal(review.page.total);
    setViewPage(review.page.page);
    setViewPageSize(review.page.page_size);
    setDescriptionInput("");
    setDescriptionFilter("");
    setMutationBlocked(false);
    setAuthRequired(false);

    if (viewChanged) {
      setChooserMode((current) => (current === "row" ? "idle" : current));
      setActiveRowId(null);
    }
    if (targetingInvalid || versionChanged) {
      setChooserMode("idle");
      setActiveRowId(null);
      setSelectedRowIds([]);
      setSelectedLabels({});
      setMessage({
        tone: "status",
        text: targetingInvalid
          ? "The earlier change was not confirmed. Select rows or a row again before saving a category."
          : "The review changed. Select rows again before applying a category.",
      });
    } else {
      setActiveRowId((current) =>
        current !== null && !review.page.rows.some((row) => row.row_id === current)
          ? null
          : current,
      );
    }
  }, [review, viewKey, router]);

  // A failed category inventory makes any category targeting unusable. Retire
  // the quick target and batch so the customer deliberately chooses again once
  // the list is available.
  const previousCategoriesUnavailableRef = useRef(categoriesUnavailable);
  useEffect(() => {
    if (categoriesUnavailable && !previousCategoriesUnavailableRef.current) {
      targetingInvalidRef.current = true;
      setChooserMode("idle");
      setActiveRowId(null);
      setSelectedRowIds([]);
      setSelectedLabels({});
      setMessage({
        tone: "error",
        text: "Category choices could not be loaded. Select rows or a row again after the review reloads.",
      });
    }
    previousCategoriesUnavailableRef.current = categoriesUnavailable;
  }, [categoriesUnavailable]);

  async function run(
    action: () => Promise<ImportActionResult>,
    onSuccess?: (result: ImportActionResult) => void,
    refreshAfter = false,
    requiresReview = false,
  ): Promise<ImportActionResult | null> {
    if (inFlightRef.current) return null;
    inFlightRef.current = true;
    setBusy(true);
    setMessage(null);
    try {
      const result = await action();

      if (result.ok && requiresReview && !result.review) {
        targetingInvalidRef.current = true;
        setMessage({
          tone: "error",
          text: "The review response was incomplete, so the current state is unknown. Reload the review before editing or committing.",
        });
        setMutationBlocked(true);
        return result;
      }

      let applied = true;
      if (result.ok && result.review) {
        if (result.review.id !== reviewIdRef.current) {
          targetingInvalidRef.current = true;
          setMessage({
            tone: "error",
            text: "The response did not describe this review. Reload before editing or committing.",
          });
          setMutationBlocked(true);
          return result;
        }
        if (result.review.version < versionRef.current) {
          // A newer read is already on screen. The older acknowledgement is
          // not allowed to replace it or to apply its decision over it.
          applied = false;
          setMessage({
            tone: "status",
            text: "A newer review state was already loaded; the earlier response was not applied.",
          });
        } else {
          if (
            result.review.version === versionRef.current &&
            result.review.summary_hash !== hashRef.current
          ) {
            targetingInvalidRef.current = true;
            setMessage({
              tone: "error",
              text: "The review response did not match the displayed state. Reload before editing or committing.",
            });
            setMutationBlocked(true);
            return result;
          }
          const gap = result.review.version > versionRef.current + 1;
          versionRef.current = result.review.version;
          hashRef.current = result.review.summary_hash;
          setSummary(result.review);
          setVersion(result.review.version);
          setHash(result.review.summary_hash);
          setMessage({ tone: result.ok ? "status" : "error", text: result.message });
          if (gap) {
            targetingInvalidRef.current = true;
            setMutationBlocked(true);
            setMessage({
              tone: "error",
              text: "The review changed in another tab. Reload it before editing or committing.",
            });
            router.refresh();
          }
        }
      } else {
        setMessage({ tone: result.ok ? "status" : "error", text: result.message });
      }

      if (!result.ok && result.errorKind === "statement_repeat") {
        setRepeat(result.existingImportIds ?? []);
      }
      if (result.ok && applied) {
        // A successful mutation changes the review version. Targeting made
        // against the previous version must be deliberately recreated.
        setSelectedRowIds([]);
        setSelectedLabels({});
        setChooserMode("idle");
        setActiveRowId(null);
        onSuccess?.(result);
        if (refreshAfter) {
          router.refresh();
        }
      }
      return result;
    } catch {
      targetingInvalidRef.current = true;
      setMessage({
        tone: "error",
        text: "That change could not be confirmed; it may still have been saved. Reload the review before editing or committing. No automatic retry was made.",
      });
      setMutationBlocked(true);
      return null;
    } finally {
      inFlightRef.current = false;
      setBusy(false);
    }
  }

  async function queryDescriptionView(
    targetPage: number,
    nextFilter: string,
    options?: { preserveMessage?: boolean },
  ): Promise<void> {
    if (inFlightRef.current || viewPending) return;
    const trimmed = nextFilter.trim();
    if (Array.from(trimmed).length > IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS) {
      setMessage({
        tone: "error",
        text: `Description filter must be ${IMPORT_REVIEW_DESCRIPTION_FILTER_MAX_SCALARS} characters or fewer.`,
      });
      return;
    }
    inFlightRef.current = true;
    setBusy(true);
    if (!options?.preserveMessage) {
      setMessage(null);
    }
    try {
      const result = await queryImportReviewAction(reviewIdRef.current, {
        page: targetPage,
        page_size: pageSize,
        sort_direction: sortDirection,
        ...(possibleOnly
          ? { duplicates: "possible" as const }
          : excludePossible
            ? { duplicates: "exclude" as const }
            : {}),
        ...(repeatsInFile ? { repeats: "file" as const } : {}),
        ...(untaggedOnly ? { untagged: true } : {}),
        ...(trimmed ? { description: trimmed } : {}),
      });
      if (!result.ok) {
        if (result.authRequired) {
          targetingInvalidRef.current = true;
          setAuthRequired(true);
          setMutationBlocked(true);
          setMessage({
            tone: "error",
            text: "Your session expired; the description filter could not be applied. Sign in again, then reload the review.",
          });
          return;
        }
        setMessage({ tone: "error", text: result.message });
        return;
      }
      const detail = result.review;
      if (detail.summary.id !== reviewIdRef.current) {
        setMessage({
          tone: "error",
          text: "The response did not describe this review. Reload before editing or committing.",
        });
        setMutationBlocked(true);
        return;
      }
      if (detail.summary.version < versionRef.current) {
        setMessage({
          tone: "status",
          text: "A newer review state was already loaded; the filtered rows were not applied.",
        });
        return;
      }
      const versionChanged = detail.summary.version !== versionRef.current;
      versionRef.current = detail.summary.version;
      hashRef.current = detail.summary.summary_hash;
      setSummary(detail.summary);
      setVersion(detail.summary.version);
      setHash(detail.summary.summary_hash);
      setAuthRequired(false);
      if (versionChanged) {
        targetingInvalidRef.current = false;
        setSelectedRowIds([]);
        setSelectedLabels({});
        setMessage({
          tone: "status",
          text: "The review changed. Select rows again before applying a category.",
        });
      }
      setRows(detail.page.rows);
      setViewPage(detail.page.page);
      setViewTotal(detail.page.total);
      setViewPageSize(detail.page.page_size);
      setDescriptionFilter(trimmed);
      setDescriptionInput(trimmed);
      setChooserMode((current) => (current === "row" ? "idle" : current));
      setActiveRowId(null);
    } catch {
      setMessage({
        tone: "error",
        text: "The description filter could not be loaded. Your review changes are unchanged; try again or reload the review.",
      });
    } finally {
      inFlightRef.current = false;
      setBusy(false);
    }
  }

  async function clearDescriptionFilter() {
    if (inFlightRef.current || viewPending) return;
    if (descriptionFilter === "") {
      setDescriptionInput("");
      return;
    }
    await queryDescriptionView(review.page.page, "");
  }

  /**
   * Applies a successful decision to the visible rows. The review page used to
   * re-fetch the whole review after every decision, which doubled the finance
   * requests and could exhaust the finance IP budget during a large review.
   */
  function applyDecision(decision: ImportReviewDecision) {
    setRows((current) =>
      current
        .map((row) => decideRow(row, decision))
        .filter((row) => {
          if (possibleOnly && row.skip) {
            return false;
          }
          if (untaggedOnly && row.selected_tag_ids.length > 0) {
            return false;
          }
          return true;
        }),
    );
  }

  /**
   * A definite refusal means the write did not happen. An unavailable reply
   * means the write may still arrive, so the page keeps the confirmed version
   * and never resubmits automatically.
   */
  function handlePatchFailure(result: ImportActionResult) {
    if (result.authRequired) {
      targetingInvalidRef.current = true;
      setAuthRequired(true);
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "Your session expired; the change was not saved. Sign in again, then reload the review before editing or committing.",
      });
      return;
    }
    if (!result.errorKind || result.errorKind === "unavailable") {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "That change could not be confirmed; it may still have been saved. The latest review state is unknown, so editing and commit are stopped until a reload succeeds. No automatic retry was made.",
      });
      return;
    }
    if (result.errorKind === "version_conflict" || result.errorKind === "review_stale") {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The review changed before this change could be saved. Reload it to see the current state before editing or committing.",
      });
      return;
    }
    if (result.errorKind === "category_unavailable") {
      setMessage({
        tone: "error",
        text: "That category is no longer available. The change was not saved; choose another category or clear it.",
      });
      return;
    }
    setMessage({ tone: "error", text: result.message });
  }

  function patch(
    decision: ImportReviewDecision,
    statementOverride?: boolean,
    options?: {
      successMessage?: string;
      advanceFrom?: string;
      membershipChange?: boolean;
    },
  ) {
    if (inFlightRef.current || viewPending) return;
    const expectedVersion = versionRef.current;
    const viewKeyAtStart = viewKeyRef.current;
    const refreshAfter = (possibleOnly || untaggedOnly) && options?.membershipChange !== false;
    const localRefresh = refreshAfter && descriptionFilter !== "";
    void run(
      () => patchImportReviewAction(summary.id, expectedVersion, [decision], statementOverride),
      () => {
        applyDecision(decision);
        if (options?.advanceFrom && viewKeyRef.current === viewKeyAtStart) {
          const nextId = nextUndecidedRowId(
            options.advanceFrom,
            rows.map((row) => decideRow(row, decision)),
          );
          if (nextId !== null && rows.some((row) => row.row_id === nextId)) {
            setActiveRowId(nextId);
            setChooserMode("row");
          } else {
            setActiveRowId(null);
            setChooserMode("idle");
          }
        }
        if (options?.successMessage) {
          setMessage({ tone: "status", text: options.successMessage });
        }
      },
      // Only changes that can alter filter membership need a new read. A
      // validated category-only acknowledgement is authoritative for its
      // rows and cannot change either filter.
      refreshAfter && !localRefresh,
      true,
    ).then((result) => {
      if (result && !result.ok) {
        handlePatchFailure(result);
      } else if (result?.ok && localRefresh) {
        void queryDescriptionView(viewPage, descriptionFilter, { preserveMessage: true });
      }
    });
  }

  function patchMany(decisions: ImportReviewDecision[], successMessage: string) {
    if (inFlightRef.current || viewPending || decisions.length === 0) return;
    if (decisions.length > MAX_SELECTED_ROWS) {
      setMessage({
        tone: "error",
        text: `Choose at most ${MAX_SELECTED_ROWS} rows for one category.`,
      });
      return;
    }
    const expectedVersion = versionRef.current;
    void run(
      () => patchImportReviewAction(summary.id, expectedVersion, decisions, undefined),
      () => {
        for (const decision of decisions) {
          applyDecision(decision);
        }
        setSelectedRowIds([]);
        setSelectedLabels({});
        setChooserMode("idle");
        setMessage({ tone: "status", text: successMessage });
      },
      false,
      true,
    ).then((result) => {
      if (result && !result.ok) {
        handlePatchFailure(result);
      }
    });
  }

  function toggleRowSelection(row: ImportReviewRow) {
    if (busy || mutationBlocked || viewPending || !categorisable(row)) return;
    if (selectedRowIds.includes(row.row_id)) {
      const next = selectedRowIds.filter((id) => id !== row.row_id);
      setSelectedRowIds(next);
      setSelectedLabels((current) => {
        const copy = { ...current };
        delete copy[row.row_id];
        return copy;
      });
      if (next.length === 0 && chooserMode === "selection") {
        setChooserMode("idle");
      }
      return;
    }
    if (selectedRowIds.length >= MAX_SELECTED_ROWS) {
      setMessage({
        tone: "error",
        text: `Choose at most ${MAX_SELECTED_ROWS} rows for one category.`,
      });
      return;
    }
    setSelectedRowIds((current) => [...current, row.row_id]);
    setSelectedLabels((current) => ({
      ...current,
      [row.row_id]: {
        description: row.description,
        sourceLine: row.source_line,
        transactionDate: row.transaction_date,
      },
    }));
    setChooserMode("selection");
  }

  function removeSelectedById(rowId: string) {
    const next = selectedRowIds.filter((id) => id !== rowId);
    setSelectedRowIds(next);
    setSelectedLabels((current) => {
      const copy = { ...current };
      delete copy[rowId];
      return copy;
    });
    if (next.length === 0 && chooserMode === "selection") {
      setChooserMode("idle");
    }
  }

  function selectEligibleOnPage() {
    if (busy || mutationBlocked || viewPending) return;
    const eligible = rows.filter(categorisable).map((row) => row.row_id);
    const missing = eligible.filter((id) => !selectedRowIds.includes(id));
    if (selectedRowIds.length + missing.length > MAX_SELECTED_ROWS) {
      setMessage({
        tone: "error",
        text: `This page has ${missing.length} more eligible row${
          missing.length === 1 ? "" : "s"
        }; selecting all would exceed ${MAX_SELECTED_ROWS}. Select rows individually or clear the selection.`,
      });
      return;
    }
    setSelectedRowIds([...selectedRowIds, ...missing]);
    setSelectedLabels((current) => {
      const copy = { ...current };
      for (const row of rows) {
        if (missing.includes(row.row_id)) {
          copy[row.row_id] = {
            description: row.description,
            sourceLine: row.source_line,
            transactionDate: row.transaction_date,
          };
        }
      }
      return copy;
    });
    setChooserMode(selectedRowIds.length + missing.length > 0 ? "selection" : "idle");
  }

  function clearSelection() {
    setSelectedRowIds([]);
    setSelectedLabels({});
    setChooserMode("idle");
  }

  function openChooser(row: ImportReviewRow) {
    if (viewPending) return;
    if (!categorisable(row)) {
      setMessage({
        tone: "error",
        text: "That row will not be imported, so it has no category to save.",
      });
      return;
    }
    setChooserMode("row");
    setActiveRowId(row.row_id);
    chooserRef.current?.focus();
  }

  function assignCategory(category: Category, event?: React.MouseEvent<HTMLButtonElement>) {
    if (busy || categoriesUnavailable || mutationBlocked || viewPending || inFlightRef.current) {
      return;
    }
    if (suppressClickRef.current) {
      suppressClickRef.current = false;
      return;
    }
    if (event !== undefined && event.detail > 1) {
      activationStartRef.current = null;
      return;
    }
    const currentTarget = selectionTarget ? "selection" : (activeRow?.row_id ?? null);
    const startedOn = activationStartRef.current;
    activationStartRef.current = null;
    if (startedOn !== null && startedOn !== currentTarget) {
      return;
    }
    if (selectionTarget) {
      const visible = new Map(rows.map((row) => [row.row_id, row]));
      const targets = selectedRowIds.filter((rowId) => {
        const row = visible.get(rowId);
        return row === undefined || categorisable(row);
      });
      if (targets.length === 0) {
        setSelectedRowIds([]);
        setChooserMode("idle");
        setMessage({
          tone: "error",
          text: "The selected rows cannot be imported, so no category was saved.",
        });
        return;
      }
      if (targets.length !== selectedRowIds.length) {
        setSelectedRowIds(targets);
        setSelectedLabels((current) => {
          const copy: Record<string, SelectedRowLabel> = {};
          for (const id of targets) {
            if (current[id] !== undefined) copy[id] = current[id];
          }
          return copy;
        });
      }
      patchMany(
        targets.map((rowId) => ({
          row_id: rowId,
          selected_category_id: category.id,
        })),
        `Category saved for ${targets.length} selected row${targets.length === 1 ? "" : "s"}.`,
      );
      return;
    }
    if (activeRow === null || activeRowNumber === null) return;
    if (!categorisable(activeRow)) {
      setActiveRowId(null);
      setChooserMode("idle");
      return;
    }
    patch({ row_id: activeRow.row_id, selected_category_id: category.id }, undefined, {
      advanceFrom: activeRow.row_id,
      membershipChange: false,
      successMessage: `Category saved for row ${activeRowNumber}. The quick chooser is ready for the next undecided row.`,
    });
  }

  function acceptSuggestion(row: ImportReviewRow) {
    // The control displays this exact suggestion UUID; send that snapshot even
    // when the row's current selection or a newer view differs.
    const suggestionId = row.suggested_category_id;
    if (!suggestionId || row.category_decided || busy || mutationBlocked || viewPending) return;
    if (!categorisable(row)) return;
    const suggestionCategory = categoriesById.get(suggestionId);
    if (
      suggestionCategory === undefined ||
      suggestionCategory.is_archived ||
      suggestionCategory.kind === "Uncategorised"
    ) {
      return;
    }
    patch({ row_id: row.row_id, selected_category_id: suggestionId }, undefined, {
      membershipChange: false,
      successMessage: "Category decision saved for the import.",
    });
  }

  function toggleSkip(row: ImportReviewRow) {
    const next = !row.skip;
    const decision: ImportReviewDecision = {
      row_id: row.row_id,
      skip: next,
      // Unticking a suppressed duplicate is the customer's explicit include
      // decision; ticking it again clears that override.
      override: next ? false : suppressed(row),
    };
    if (row.within_file_group) {
      decision.within_file_state = next ? "skip" : "keep";
    }
    patch(decision);
  }

  function toggleOverride(row: ImportReviewRow) {
    patch({ row_id: row.row_id, override: !row.override });
  }

  function groupDecision(row: ImportReviewRow, action: "keep_all" | "skip_all") {
    if (!row.within_file_group) return;
    patch({
      row_id: row.row_id,
      within_file_group: row.within_file_group,
      within_file_action: action,
    });
  }

  function addTag(row: ImportReviewRow, tagId: string) {
    if (row.selected_tag_ids.includes(tagId)) return;
    patch({ row_id: row.row_id, selected_tag_ids: [...row.selected_tag_ids, tagId] });
  }

  function removeTag(row: ImportReviewRow, tagId: string) {
    patch({
      row_id: row.row_id,
      selected_tag_ids: row.selected_tag_ids.filter((id) => id !== tagId),
    });
  }

  function changeCategory(row: ImportReviewRow, categoryId: string) {
    patch({ row_id: row.row_id, selected_category_id: categoryId }, undefined, {
      membershipChange: false,
    });
  }

  function clearCategory(row: ImportReviewRow) {
    patch({ row_id: row.row_id, selected_category_id: null }, undefined, {
      membershipChange: false,
    });
  }

  function restoreSuggestedCategory(row: ImportReviewRow) {
    patch({ row_id: row.row_id, reset_category_to_suggestion: true }, undefined, {
      membershipChange: false,
    });
  }

  function categoryLabel(row: ImportReviewRow): string {
    if (!row.selected_category_id) {
      return "Uncategorised";
    }
    const category = categoriesById.get(row.selected_category_id);
    if (!category) {
      return categoriesUnavailable ? "Category list unavailable" : "Unavailable category";
    }
    return `${category.display_name} (${category.kind})${category.is_archived ? " — archived" : ""}`;
  }

  function handleCommitFailure(result: ImportActionResult, tuple: CommitTuple) {
    if (result.authRequired) {
      targetingInvalidRef.current = true;
      setAuthRequired(true);
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "Your session expired before the commit result could be confirmed. Sign in again; the attempt is kept in this tab for checking. Do not upload the statement again.",
      });
      return;
    }
    if (!result.errorKind || result.errorKind === "unavailable") {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The commit result could not be confirmed; it may still have completed. The attempt is kept in this tab. Check the earlier commit before doing anything else, and do not upload the statement again.",
      });
      return;
    }
    if (result.ownershipUnverified) {
      // A different signed-in customer can receive the same ordinary
      // not-found response as an unknown operation. That cannot prove this
      // attempt did not commit, so the exact record must survive.
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "This sign-in cannot prove the earlier commit attempt. The attempt is kept in this tab. If you started it as a different customer, sign in as that customer and check again; otherwise check Imports. Do not upload the statement again.",
      });
      return;
    }
    if (result.errorKind === "rate_limited" || result.errorKind === "import_busy") {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The commit check could not run, so the earlier attempt is still unconfirmed. The attempt is kept in this tab; check it again later. Do not upload the statement again.",
      });
      return;
    }

    clearCommitTupleIfMatches(tuple);
    setMemoryTuple(null);

    if (result.errorKind === "version_conflict" || result.errorKind === "review_stale") {
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The review changed before this commit could be saved. Reload it to see the current state; no import was created by this attempt.",
      });
      return;
    }
    if (result.errorKind === "statement_repeat") {
      setRepeat(result.existingImportIds ?? []);
      setMessage({ tone: "error", text: result.message });
      return;
    }
    if (result.errorKind === "not_found") {
      setMessage({
        tone: "error",
        text: "No committed receipt was found for this review, so this attempt did not create an import. Check Imports if you expected a different result.",
      });
      return;
    }
    if (result.errorKind === "import_deleted") {
      setMessage({
        tone: "error",
        text: "An import for this review was committed and then deleted. This browser cannot prove that it was this exact attempt; no new import was created.",
      });
      return;
    }
    if (result.errorKind === "idempotency_conflict") {
      setMessage({
        tone: "error",
        text: "A different commit attempt was confirmed for this review. This attempt did not create an import. Open Imports to see the result.",
      });
      return;
    }
    if (result.errorKind === "review_expired") {
      setMessage({
        tone: "error",
        text: "The review expired without a commit being recorded. No import was created by this attempt.",
      });
      return;
    }
    setMessage({ tone: "error", text: result.message });
  }

  async function startCommit(expectedVersion: number, confirmedSummaryHash: string) {
    if (inFlightRef.current || viewPending) return;
    inFlightRef.current = true;

    const tuple: CommitTuple = {
      reviewId: summary.id,
      expectedVersion,
      confirmedSummaryHash,
    };
    // The exact tuple is saved before the request; a blocked or unreadable
    // store falls back to mounted-page memory without overwriting a record.
    const save = saveCommitTuple(tuple);
    if (save === "existing" || save === "unreadable") {
      inFlightRef.current = false;
      setMessage({
        tone: "error",
        text:
          save === "existing"
            ? "An earlier commit attempt is stored in this tab. Check it above before starting another commit."
            : "The stored commit recovery record cannot be read, so another attempt cannot safely replace it. Check Imports before starting a new review.",
      });
      return;
    }

    setMemoryTuple(tuple);
    setBusy(true);
    setMessage(null);
    try {
      const result = await commitImportReviewAction(
        summary.id,
        expectedVersion,
        confirmedSummaryHash,
      );
      if (result.ok && result.statementId) {
        clearCommitTupleIfMatches(tuple);
        setMemoryTuple(null);
        router.push(`/imports/${result.statementId}`);
        return;
      }
      handleCommitFailure(result, tuple);
    } catch {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The commit result could not be confirmed; it may still have completed. The attempt is kept in this tab. Check the earlier commit before doing anything else, and do not upload the statement again.",
      });
    } finally {
      inFlightRef.current = false;
      setBusy(false);
    }
  }

  async function commit() {
    await startCommit(versionRef.current, hashRef.current);
  }

  async function confirmRepeat() {
    if (inFlightRef.current || viewPending) return;
    inFlightRef.current = true;
    setBusy(true);
    setMessage(null);
    let patchedSummary: ImportReviewSummary | null = null;
    try {
      const expectedVersion = versionRef.current;
      const expectedHash = hashRef.current;
      const patched = await patchImportReviewAction(summary.id, expectedVersion, [], true);
      if (!patched.ok || !patched.review) {
        if (patched.authRequired) {
          targetingInvalidRef.current = true;
          setAuthRequired(true);
          setMutationBlocked(true);
          setMessage({
            tone: "error",
            text: "Your session expired before the repeat confirmation could run. No import was attempted. Sign in again, then reload the review before confirming again.",
          });
        } else if (!patched.errorKind || patched.errorKind === "unavailable") {
          targetingInvalidRef.current = true;
          setMutationBlocked(true);
          setMessage({
            tone: "error",
            text: "The repeat confirmation could not be confirmed; no import was attempted. Reload the review and check whether the override is active before confirming again. No automatic retry was made.",
          });
        } else if (
          patched.errorKind === "version_conflict" ||
          patched.errorKind === "review_stale"
        ) {
          targetingInvalidRef.current = true;
          setMutationBlocked(true);
          setMessage({
            tone: "error",
            text: "The review changed before the repeat confirmation could be saved. Reload it before confirming again; no import was attempted.",
          });
        } else {
          setMessage({ tone: "error", text: patched.message });
        }
        return;
      }
      const acknowledged = patched.review;
      if (acknowledged.id !== reviewIdRef.current) {
        targetingInvalidRef.current = true;
        setMutationBlocked(true);
        setMessage({
          tone: "error",
          text: "The repeat confirmation response did not describe this review. Reload before confirming again.",
        });
        return;
      }
      if (versionRef.current !== expectedVersion || hashRef.current !== expectedHash) {
        // A newer read was adopted while this override was in flight. Its
        // acknowledgement cannot replace that read or start a commit.
        targetingInvalidRef.current = true;
        setMutationBlocked(true);
        setMessage({
          tone: "error",
          text: "The review changed while the repeat confirmation was in progress. Reload it before confirming again.",
        });
        return;
      }
      if (acknowledged.version <= expectedVersion) {
        targetingInvalidRef.current = true;
        setMutationBlocked(true);
        setMessage({
          tone: "error",
          text: "The repeat confirmation did not produce a new review version, so the override is unconfirmed. Reload before confirming again.",
        });
        return;
      }
      if (acknowledged.version > expectedVersion + 1) {
        targetingInvalidRef.current = true;
        setMutationBlocked(true);
        setMessage({
          tone: "error",
          text: "The review changed in another tab before the repeat confirmation completed. Reload it before confirming again.",
        });
        router.refresh();
        return;
      }
      if (!acknowledged.statement_override) {
        targetingInvalidRef.current = true;
        setMutationBlocked(true);
        setMessage({
          tone: "error",
          text: "The repeat override is not active, so no import was attempted. Reload the review before confirming again.",
        });
        return;
      }
      patchedSummary = acknowledged;
      versionRef.current = acknowledged.version;
      hashRef.current = acknowledged.summary_hash;
      setSummary(acknowledged);
      setVersion(acknowledged.version);
      setHash(acknowledged.summary_hash);
      setSelectedRowIds([]);
      setSelectedLabels({});
      setChooserMode("idle");
      setActiveRowId(null);
    } catch {
      targetingInvalidRef.current = true;
      setMutationBlocked(true);
      setMessage({
        tone: "error",
        text: "The repeat confirmation could not be confirmed; no import was attempted. Reload the review and check whether the override is active before confirming again. No automatic retry was made.",
      });
      return;
    } finally {
      inFlightRef.current = false;
      setBusy(false);
    }

    if (patchedSummary !== null) {
      // The override changed the review, so the exact attempt is the one
      // returned by that confirmed patch, never the pre-override version.
      await startCommit(patchedSummary.version, patchedSummary.summary_hash);
    }
  }

  async function refreshDuplicates() {
    const localRefresh = descriptionFilter !== "";
    const result = await run(
      () => refreshImportReviewAction(summary.id, versionRef.current),
      undefined,
      !localRefresh,
      true,
    );
    if (result && !result.ok) {
      handlePatchFailure(result);
    } else if (result?.ok && localRefresh) {
      await queryDescriptionView(viewPage, descriptionFilter, { preserveMessage: true });
    }
  }

  async function abandon() {
    setConfirmAbandon(false);
    const result = await run(() => abandonImportReviewAction(summary.id, version));
    if (result?.ok) {
      router.push("/imports");
    }
  }

  return (
    <div className="mt-8 space-y-6">
      <section className="grid grid-cols-2 gap-px overflow-hidden rounded-2xl border border-line bg-line sm:grid-cols-4">
        {[
          ["Total rows", summary.total_rows],
          ["Included", summary.imported_count],
          ["Suppressed", summary.suppressed_count],
          ["Skipped", summary.skipped_count],
        ].map(([label, value]) => (
          <div className="bg-surface px-4 py-3" key={String(label)}>
            <p className="text-xs font-semibold tracking-[0.12em] text-muted uppercase">{label}</p>
            <p className="mt-1 font-mono text-xl font-semibold tabular-nums text-ink">{value}</p>
          </div>
        ))}
      </section>

      <section className="rounded-2xl border border-line bg-surface p-4 text-sm text-muted">
        <p className="font-semibold text-ink">
          {summary.start_date ?? "Unknown start"} to {summary.end_date ?? "Unknown end"} ·{" "}
          {summary.source_kind}
        </p>
        <p className="mt-1">
          Review version {version} · {summary.categorised_count} of {summary.imported_count}{" "}
          included rows categorised · {summary.possible_duplicate_count} possible duplicate
          {summary.possible_duplicate_count === 1 ? "" : "s"} · {summary.exact_override_count} exact
          override
          {summary.exact_override_count === 1 ? "" : "s"} · expires{" "}
          <time dateTime={summary.expires_at} suppressHydrationWarning>
            {new Date(summary.expires_at).toLocaleString()}
          </time>
        </p>
        <p className="mt-1">
          Accept a suggestion to confirm it. Committing an untouched suggestion does not confirm it;
          you can still change or defer it in Transactions after import.
        </p>
      </section>

      {categoriesUnavailable ? (
        <p
          className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
          role="alert"
        >
          Categories could not be loaded. Category choices are disabled until this page reloads; a
          selected category is not missing merely because this list failed.
        </p>
      ) : null}

      {message ? (
        <p
          className={
            message.tone === "error"
              ? "rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
              : "rounded-xl border border-line bg-elevated p-3 text-sm font-semibold text-ink"
          }
          role={message.tone === "error" ? "alert" : "status"}
        >
          {message.text}
        </p>
      ) : null}

      <CommitRecovery
        currentTuple={memoryTuple}
        disabled={busy}
        onSettled={() => setMemoryTuple(null)}
        onStatementRepeat={(existingImportIds) => setRepeat(existingImportIds)}
        reviewId={summary.id}
        signInReturnTo={signInReturnTo}
      />

      {viewPending ? (
        <p
          className="rounded-xl border border-line bg-elevated p-3 text-sm font-semibold text-ink"
          role="status"
        >
          This page is still loading the selected view. Editing and commit stay paused until the
          review rows and page match.{" "}
          <button
            className="font-bold underline underline-offset-4"
            onClick={() => {
              staleRefreshRef.current = null;
              router.refresh();
            }}
            type="button"
          >
            Reload review
          </button>
        </p>
      ) : null}

      {mutationBlocked ? (
        <p
          className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
          role="alert"
        >
          The latest review state is unknown, so editing and commit are stopped.{" "}
          <button
            className="font-bold underline underline-offset-4"
            onClick={() => router.refresh()}
            type="button"
          >
            Reload review
          </button>{" "}
          and check the result before changing or committing anything.
        </p>
      ) : null}

      {authRequired ? (
        <p className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
          <Link
            className="font-bold underline underline-offset-4"
            href={`/login?returnTo=${encodeURIComponent(signInReturnTo)}`}
          >
            Sign in again
          </Link>{" "}
          to check the current review. Do not upload the statement again.
        </p>
      ) : null}

      {summary.statement_override ? (
        <p className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
          A repeat-statement override is active for this review.
        </p>
      ) : null}

      {invalidUnskipped ? (
        <p className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
          Invalid rows must be marked as skipped before committing.
        </p>
      ) : null}
      {pendingGroups ? (
        <p className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
          Every repeated-row group needs a keep-all, skip-all, or per-row decision.
        </p>
      ) : null}

      <section aria-labelledby="review-rows-title">
        <fieldset
          aria-busy={viewPending}
          className="m-0 min-w-0 border-0 p-0"
          disabled={pendingCommit || mutationBlocked || viewPending}
        >
          <div className="flex flex-wrap items-end justify-between gap-2">
            <h2 className="text-lg font-bold text-ink" id="review-rows-title">
              Review rows
            </h2>
            <div className="flex flex-wrap items-center gap-3">
              <p className="text-xs text-muted">
                Expand details for raw source values, duplicate evidence, and group decisions.
              </p>
              <label className="flex items-center gap-2 text-xs font-semibold text-ink">
                <input
                  checked={possibleOnly}
                  disabled={busy}
                  onChange={(event) =>
                    router.push(
                      reviewHref(
                        summary.id,
                        1,
                        pageSize,
                        sortDirection,
                        event.target.checked,
                        event.target.checked ? false : excludePossible,
                        repeatsInFile,
                        untaggedOnly,
                      ),
                    )
                  }
                  type="checkbox"
                />
                Possible duplicates only ({summary.possible_duplicate_count})
              </label>
              <label className="flex items-center gap-2 text-xs font-semibold text-ink">
                <input
                  checked={excludePossible}
                  disabled={busy}
                  onChange={(event) =>
                    router.push(
                      reviewHref(
                        summary.id,
                        1,
                        pageSize,
                        sortDirection,
                        event.target.checked ? false : possibleOnly,
                        event.target.checked,
                        repeatsInFile,
                        untaggedOnly,
                      ),
                    )
                  }
                  type="checkbox"
                />
                Exclude duplicates
              </label>
              <label className="flex items-center gap-2 text-xs font-semibold text-ink">
                <input
                  checked={repeatsInFile}
                  disabled={busy}
                  onChange={(event) =>
                    router.push(
                      reviewHref(
                        summary.id,
                        1,
                        pageSize,
                        sortDirection,
                        possibleOnly,
                        excludePossible,
                        event.target.checked,
                        untaggedOnly,
                      ),
                    )
                  }
                  type="checkbox"
                />
                Repeats in file only
              </label>
              <label className="flex items-center gap-2 text-xs font-semibold text-ink">
                <input
                  checked={untaggedOnly}
                  disabled={busy}
                  onChange={(event) =>
                    router.push(
                      reviewHref(
                        summary.id,
                        1,
                        pageSize,
                        sortDirection,
                        possibleOnly,
                        excludePossible,
                        repeatsInFile,
                        event.target.checked,
                      ),
                    )
                  }
                  type="checkbox"
                />
                No tags only
              </label>
            </div>
          </div>

          <form
            className="mt-4 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-3"
            onSubmit={(event) => {
              event.preventDefault();
              const trimmed = descriptionInput.trim();
              if (trimmed === "" && descriptionFilter === "") return;
              void queryDescriptionView(1, trimmed);
            }}
          >
            <label
              className="min-w-[14rem] flex-1 text-xs font-semibold text-ink"
              htmlFor="review-description-filter"
            >
              Filter description
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-3 py-1.5 text-sm font-normal text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                disabled={busy || pendingCommit || mutationBlocked || viewPending}
                id="review-description-filter"
                onChange={(event) => setDescriptionInput(event.target.value)}
                placeholder="One literal substring"
                type="search"
                value={descriptionInput}
              />
            </label>
            <button
              className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
              disabled={
                busy ||
                pendingCommit ||
                mutationBlocked ||
                viewPending ||
                (descriptionInput.trim() === "" && descriptionFilter === "")
              }
              type="submit"
            >
              Filter
            </button>
            {descriptionFilter !== "" ? (
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
                disabled={busy || pendingCommit || mutationBlocked || viewPending}
                onClick={() => void clearDescriptionFilter()}
                type="button"
              >
                Clear description filter
              </button>
            ) : null}
            <p className="w-full text-xs text-muted" role="status">
              {descriptionFilter !== ""
                ? `Showing ${viewTotal} row${viewTotal === 1 ? "" : "s"} whose description contains “${descriptionFilter}”. This filter stays off the URL; changing sort, page size or another filter clears it.`
                : "Filter rows by a case-insensitive literal substring. The text stays in this page only and is not added to the URL."}
            </p>
          </form>

          <nav aria-label="Review pages" className="mt-4 flex flex-wrap items-center gap-2">
            {Array.from({ length: totalPages }, (_, index) => index + 1).map((pageNumber) => {
              const pageClass =
                pageNumber === viewPage
                  ? "rounded-full bg-ink px-3 py-1.5 text-xs font-bold text-page"
                  : "rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink";
              if (descriptionFilter !== "") {
                return (
                  <button
                    aria-current={pageNumber === viewPage ? "page" : undefined}
                    className={`${pageClass} disabled:opacity-60`}
                    disabled={busy || pendingCommit || mutationBlocked || viewPending}
                    key={pageNumber}
                    onClick={() => void queryDescriptionView(pageNumber, descriptionFilter)}
                    type="button"
                  >
                    {pageNumber}
                  </button>
                );
              }
              return (
                <Link
                  aria-current={pageNumber === viewPage ? "page" : undefined}
                  className={pageClass}
                  href={reviewHref(
                    summary.id,
                    pageNumber,
                    pageSize,
                    sortDirection,
                    possibleOnly,
                    excludePossible,
                    repeatsInFile,
                    untaggedOnly,
                  )}
                  key={pageNumber}
                >
                  {pageNumber}
                </Link>
              );
            })}
            <span className="text-xs text-muted">
              {includedCount} row{includedCount === 1 ? "" : "s"} currently included across the
              review.
            </span>
            <label className="ml-auto flex items-center gap-2 text-xs font-semibold text-ink">
              Sort by date
              <select
                className="rounded-lg border border-line bg-surface px-2 py-1.5 text-sm font-normal text-ink"
                disabled={busy}
                onChange={(event) =>
                  router.push(
                    reviewHref(
                      summary.id,
                      1,
                      pageSize,
                      event.target.value as "asc" | "desc",
                      possibleOnly,
                      excludePossible,
                      repeatsInFile,
                      untaggedOnly,
                    ),
                  )
                }
                value={sortDirection}
              >
                <option value="asc">Oldest first</option>
                <option value="desc">Newest first</option>
              </select>
            </label>
            <label className="flex items-center gap-2 text-xs font-semibold text-ink">
              Rows per page
              <select
                className="rounded-lg border border-line bg-surface px-2 py-1.5 text-sm font-normal text-ink"
                disabled={busy}
                onChange={(event) =>
                  router.push(
                    reviewHref(
                      summary.id,
                      1,
                      Number.parseInt(event.target.value, 10),
                      sortDirection,
                      possibleOnly,
                      excludePossible,
                      repeatsInFile,
                      untaggedOnly,
                    ),
                  )
                }
                value={pageSize}
              >
                {REVIEW_PAGE_SIZES.map((size) => (
                  <option key={size} value={size}>
                    {size}
                  </option>
                ))}
              </select>
            </label>
          </nav>

          <section
            aria-label="Quick category"
            className="mt-4 rounded-2xl border border-line bg-surface p-4"
            ref={chooserRef}
            tabIndex={-1}
          >
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <h3 className="text-sm font-bold text-ink">Quick category</h3>
                <p className="mt-1 max-w-2xl text-xs text-muted">
                  {selectionTarget
                    ? `${selectedRowIds.length} selected row${
                        selectedRowIds.length === 1 ? "" : "s"
                      } across the review. Choose one category to save it for exactly those rows.`
                    : activeRow !== null && activeRowNumber !== null
                      ? `Row ${activeRowNumber} — ${activeRow.description}. Choose a category; the chooser stays ready for the next undecided row on this page.`
                      : "Select rows with the checkboxes, or choose Quick choose on a row. Selecting or focusing a row does not save a category."}
                </p>
                {selectedRowIds.length > 0 ? (
                  <p className="mt-1 text-xs font-semibold text-ink">
                    {selectedRowIds.length} of {MAX_SELECTED_ROWS} rows selected
                    {offScreenSelectedCount > 0 ? `, ${offScreenSelectedCount} off this page` : ""}.
                    Explicit selections stay selected when you change page, sort or filter, until
                    the review version changes.
                  </p>
                ) : null}
                {selectedRowIds.length > 0 ? (
                  <details className="mt-2 text-xs">
                    <summary className="cursor-pointer font-semibold text-ink">
                      Inspect selected rows
                    </summary>
                    <ul className="mt-2 space-y-1">
                      {selectedRowIds.map((rowId) => {
                        const onPage = rows.some((row) => row.row_id === rowId);
                        const label = selectedLabels[rowId];
                        return (
                          <li className="flex flex-wrap items-center gap-2" key={rowId}>
                            <span className="font-semibold text-ink">
                              {label?.description ?? `Selected row ${rowId.slice(0, 8)}`}
                            </span>
                            {label ? (
                              <span className="text-muted">
                                line {label.sourceLine}
                                {label.transactionDate ? ` · ${label.transactionDate}` : ""}
                              </span>
                            ) : null}
                            <span className="text-muted">
                              {onPage ? "on this page" : "off this page"}
                            </span>
                            <button
                              aria-label={`Deselect ${label?.description ?? rowId}`}
                              className="text-muted underline underline-offset-2 disabled:opacity-60"
                              disabled={busy || mutationBlocked || viewPending}
                              onClick={() => removeSelectedById(rowId)}
                              type="button"
                            >
                              Deselect
                            </button>
                          </li>
                        );
                      })}
                    </ul>
                  </details>
                ) : null}
              </div>
              <div className="flex flex-wrap gap-2">
                <button
                  className="rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
                  disabled={busy || mutationBlocked}
                  onClick={selectEligibleOnPage}
                  type="button"
                >
                  Select eligible on this page
                </button>
                {selectedRowIds.length > 0 ? (
                  <button
                    className="rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
                    disabled={busy || mutationBlocked}
                    onClick={clearSelection}
                    type="button"
                  >
                    Clear selection
                  </button>
                ) : null}
              </div>
            </div>
            <div
              aria-label="Quick category choices"
              className="mt-3 flex flex-wrap gap-2"
              role="group"
            >
              {assignableCategories.map((category) => (
                <button
                  aria-label={
                    chooserTargetLabel === null
                      ? `Assign ${category.display_name} to the chosen rows`
                      : `Assign ${category.display_name} to ${chooserTargetLabel}`
                  }
                  className="rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1.5 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                  disabled={
                    busy || mutationBlocked || categoriesUnavailable || chooserTargetLabel === null
                  }
                  key={category.id}
                  onClick={(event) => assignCategory(category, event)}
                  onKeyDown={(event) => {
                    if (event.repeat) {
                      event.preventDefault();
                      suppressClickRef.current = true;
                      activationStartRef.current = null;
                      return;
                    }
                    // A fresh non-repeat key gesture starts a new activation;
                    // a suppression left by a repeat keydown without a click
                    // must not swallow this one.
                    suppressClickRef.current = false;
                    activationStartRef.current = selectionTarget
                      ? "selection"
                      : (activeRow?.row_id ?? null);
                  }}
                  onPointerDown={() => {
                    suppressClickRef.current = false;
                    activationStartRef.current = selectionTarget
                      ? "selection"
                      : (activeRow?.row_id ?? null);
                  }}
                  type="button"
                >
                  {category.display_name}
                </button>
              ))}
              {assignableCategories.length === 0 && !categoriesUnavailable ? (
                <p className="text-xs font-semibold text-muted">
                  No assignable categories are available for this review.
                </p>
              ) : null}
              {categoriesUnavailable ? (
                <p className="text-xs font-semibold text-warning-ink">
                  Category choices are disabled because the category list failed to load.
                </p>
              ) : null}
            </div>
          </section>

          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Import review rows"
              className={`${TABLE_CLASS} finance-review-record-table min-w-[58rem] table-fixed`}
            >
              <colgroup>
                {/* The widths total 70rem so Select, Category, Status and Actions
                  all stay inside the desktop frame; the table stacks at 70rem
                  and below. */}
                <col className="w-[4rem]" />
                <col className="w-[4.5rem]" />
                <col className="w-[6rem]" />
                <col className="w-[20rem]" />
                <col className="w-[6rem]" />
                <col className="w-[8.5rem]" />
                <col className="w-[10rem]" />
                <col className="w-[5.5rem]" />
                <col className="w-[5.5rem]" />
              </colgroup>
              <thead className={TABLE_HEAD_CLASS}>
                <tr>
                  <th className={TH_CLASS} scope="col">
                    Select
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Row
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Date
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Description
                  </th>
                  <th className={`${TH_CLASS} text-right`} scope="col">
                    Amount
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Tags
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Category
                  </th>
                  <th className={TH_CLASS} scope="col">
                    Status
                  </th>
                  <th className={`${TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {rows.length === 0 ? (
                  <tr>
                    <td className="px-4 py-6 text-sm text-muted" colSpan={9}>
                      No rows match this filter.
                    </td>
                  </tr>
                ) : null}
                {rows.map((row, index) => {
                  const rowNumber = (viewPage - 1) * viewPageSize + index + 1;
                  const suggestions = row.suggested_tag_ids
                    .filter((id) => !row.selected_tag_ids.includes(id))
                    .map((id) => tagsById.get(id))
                    .filter((tag): tag is MerchantTag => tag !== undefined && !tag.is_archived);
                  const selected = row.selected_tag_ids.map((id) => ({
                    id,
                    tag: tagsById.get(id),
                  }));
                  const missingSelected = selected.filter((entry) => entry.tag === undefined);
                  const selectedCategory = row.selected_category_id
                    ? categoriesById.get(row.selected_category_id)
                    : undefined;
                  const categoryMissing =
                    !categoriesUnavailable &&
                    row.selected_category_id !== null &&
                    !selectedCategory;
                  const isExpanded = expandedRowId === row.row_id;
                  const detailId = `review-row-detail-${row.row_id}`;
                  const blocking = blockingReason(row);
                  const canCategorise = categorisable(row);
                  const suggestionCategory = row.suggested_category_id
                    ? categoriesById.get(row.suggested_category_id)
                    : undefined;
                  const suggestionAvailable =
                    suggestionCategory !== undefined &&
                    !suggestionCategory.is_archived &&
                    suggestionCategory.kind !== "Uncategorised";
                  const suggestionName = suggestionCategory?.display_name ?? "suggested category";
                  const categoryEvidence = suggestionEvidenceLabel(row.suggested_category_evidence);
                  const tagEvidenceByTag = row.suggested_tag_evidence ?? {};

                  return (
                    <Fragment key={row.row_id}>
                      <tr
                        className={
                          blocking ? `${TABLE_ROW_CLASS} bg-warning-soft/40` : TABLE_ROW_CLASS
                        }
                      >
                        <td data-label="Select" className={TD_CLASS}>
                          <input
                            aria-label={`Select row ${rowNumber}`}
                            checked={selectedRowIds.includes(row.row_id)}
                            disabled={busy || !canCategorise}
                            onChange={() => toggleRowSelection(row)}
                            type="checkbox"
                          />
                        </td>
                        <td data-label="Row" className={TD_CLASS}>
                          <p className="font-semibold text-ink">Row {rowNumber}</p>
                          <p className="mt-0.5 text-xs text-muted">
                            {row.source_page !== null ? `Page ${row.source_page} · ` : ""}Line{" "}
                            {row.source_line}
                          </p>
                        </td>
                        <td
                          data-label="Date"
                          className={`${TD_CLASS} whitespace-nowrap text-muted`}
                        >
                          {row.transaction_date ?? "Date unresolved"}
                        </td>
                        <td data-label="Description" className={TD_CLASS}>
                          <p className="whitespace-normal break-words text-sm font-semibold text-ink">
                            {row.description}
                          </p>
                        </td>
                        <td
                          data-label="Amount (ZAR)"
                          className={`${TD_CLASS} text-right font-mono font-semibold whitespace-nowrap tabular-nums text-ink`}
                        >
                          {row.amount ?? "—"}
                        </td>
                        <td data-label="Tags" className={`${TD_CLASS} max-w-sm`}>
                          <div className="flex flex-wrap gap-1.5 text-xs">
                            {selected.map(({ id, tag }) => (
                              <span
                                className="inline-flex max-w-full flex-wrap items-center gap-2 rounded-full border border-success-line bg-page px-2 py-1 font-semibold break-words text-ink"
                                key={id}
                              >
                                {tag ? tag.display_name : `Unavailable tag ${id.slice(0, 8)}`}
                                {tag?.is_archived ? " (archived)" : ""}
                                <button
                                  className="text-muted underline underline-offset-2"
                                  disabled={busy}
                                  onClick={() => removeTag(row, id)}
                                  type="button"
                                >
                                  Remove
                                </button>
                              </span>
                            ))}
                            {selected.length === 0 ? (
                              <span className="font-semibold text-warning-text">
                                No tags selected.
                              </span>
                            ) : null}
                          </div>

                          {suggestions.length > 0 ? (
                            <div className="mt-2 flex flex-wrap items-start gap-1.5 text-xs">
                              <span className="font-semibold text-muted">Suggestions:</span>
                              {suggestions.map((tag) => {
                                const evidence = suggestionEvidenceLabel(tagEvidenceByTag[tag.id]);
                                return (
                                  <span
                                    className="inline-flex max-w-full flex-col items-start gap-0.5"
                                    key={tag.id}
                                  >
                                    <button
                                      className="max-w-full rounded-full border border-suggestion-line bg-suggestion-soft px-2 py-1 font-semibold break-words text-suggestion-ink disabled:opacity-60"
                                      disabled={busy}
                                      onClick={() => addTag(row, tag.id)}
                                      type="button"
                                    >
                                      Add {tag.display_name}
                                    </button>
                                    {evidence ? (
                                      <span className="text-[10px] leading-4 font-medium text-muted">
                                        {evidence}
                                      </span>
                                    ) : null}
                                  </span>
                                );
                              })}
                            </div>
                          ) : null}

                          {missingSelected.length > 0 ? (
                            <p className="mt-2 text-xs font-semibold text-warning-ink">
                              A selected tag is no longer available. Remove it or choose another
                              before committing.
                            </p>
                          ) : null}

                          <label className="mt-2 grid max-w-[13rem] gap-1 text-xs font-semibold text-ink">
                            Choose another tag
                            <select
                              className="w-full rounded-lg border border-line bg-page px-2 py-1.5 text-sm font-normal text-ink"
                              disabled={busy}
                              onChange={(event) => {
                                if (event.target.value) addTag(row, event.target.value);
                                event.target.value = "";
                              }}
                              value=""
                            >
                              <option value="">Select a tag…</option>
                              {tags
                                .filter(
                                  (tag) =>
                                    !tag.is_archived && !row.selected_tag_ids.includes(tag.id),
                                )
                                .map((tag) => (
                                  <option key={tag.id} value={tag.id}>
                                    {tag.display_name}
                                  </option>
                                ))}
                            </select>
                          </label>

                          <form
                            action={async (formData) => {
                              const result = await createMerchantTagAction(formData);
                              if (!result.ok || !result.value) {
                                setMessage({ tone: "error", text: result.message });
                                return;
                              }
                              setTagList((current) =>
                                current.some((tag) => tag.id === result.value!.id)
                                  ? current
                                  : [...current, result.value!],
                              );
                              addTag(row, result.value.id);
                            }}
                            className="mt-2 grid max-w-[13rem] gap-2"
                          >
                            <label className="grid min-w-0 gap-1 text-xs font-semibold text-ink">
                              New tag
                              <input
                                aria-label={`New tag name for row ${rowNumber}`}
                                className="rounded-lg border border-line bg-page px-2 py-1.5 text-sm font-normal text-ink"
                                disabled={busy}
                                name="display_name"
                                placeholder="e.g. Landlord"
                                required
                              />
                            </label>
                            <button
                              aria-label={`Create and add a tag for row ${rowNumber}`}
                              className="w-fit rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
                              disabled={busy}
                              type="submit"
                            >
                              Create and add
                            </button>
                          </form>
                        </td>
                        <td data-label="Category" className={TD_CLASS}>
                          <div className="flex flex-col gap-2 text-xs">
                            <div className="flex flex-wrap items-center gap-1.5">
                              <span
                                className={
                                  row.selected_category_id === null
                                    ? "rounded-full border border-warning-line bg-surface px-2 py-1 font-semibold text-ink"
                                    : row.category_decided
                                      ? "rounded-full border border-line bg-page px-2 py-1 font-semibold text-ink"
                                      : "rounded-full border border-suggestion-line bg-suggestion-soft px-2 py-1 font-semibold text-suggestion-ink"
                                }
                              >
                                {categoryLabel(row)}
                              </span>
                              {!row.category_decided && row.selected_category_id !== null ? (
                                <>
                                  <span className="font-semibold text-suggestion-ink">
                                    {categoryEvidence
                                      ? `Suggested · ${categoryEvidence}`
                                      : "Suggested from your history or alias"}
                                  </span>
                                  <span className="font-semibold text-muted">Not confirmed</span>
                                </>
                              ) : null}
                              {row.category_decided && row.selected_category_id !== null ? (
                                <span className="font-semibold text-muted">Saved for import</span>
                              ) : null}
                              {!row.category_decided && row.selected_category_id === null ? (
                                <span className="font-semibold text-muted">
                                  No category evidence
                                </span>
                              ) : null}
                              {row.category_decided && row.selected_category_id === null ? (
                                <span className="font-semibold text-muted">Cleared</span>
                              ) : null}
                              {categoryMissing ? (
                                <span className="font-semibold text-warning-ink">
                                  Unavailable — choose again or clear
                                </span>
                              ) : null}
                            </div>
                            {row.suggested_category_id !== null &&
                            !row.category_decided &&
                            suggestionAvailable &&
                            canCategorise ? (
                              <button
                                aria-label={`Accept ${suggestionName} for row ${rowNumber}`}
                                className="w-fit rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1.5 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                                disabled={busy || categoriesUnavailable || mutationBlocked}
                                onClick={() => acceptSuggestion(row)}
                                type="button"
                              >
                                Accept {suggestionName}
                              </button>
                            ) : null}
                            {row.suggested_category_id !== null &&
                            !row.category_decided &&
                            !suggestionAvailable &&
                            !categoriesUnavailable ? (
                              <span className="font-semibold text-warning-ink">
                                Suggestion unavailable — choose a category
                              </span>
                            ) : null}
                            <select
                              aria-label={`Category for row ${rowNumber}`}
                              className="w-full rounded-lg border border-line bg-page px-2 py-1.5 text-xs font-normal text-ink"
                              disabled={busy || categoriesUnavailable}
                              onChange={(event) => {
                                if (event.target.value) {
                                  changeCategory(row, event.target.value);
                                }
                              }}
                              value={row.selected_category_id ?? ""}
                            >
                              <option value="" disabled>
                                Choose a category…
                              </option>
                              {selectedCategory ? (
                                <option value={selectedCategory.id}>
                                  {selectedCategory.display_name} ({selectedCategory.kind})
                                  {selectedCategory.is_archived ? " — archived" : ""}
                                </option>
                              ) : null}
                              {categoryMissing ? (
                                <option value={row.selected_category_id!}>
                                  Unavailable category
                                </option>
                              ) : null}
                              {assignableCategories.map((category) => (
                                <option key={category.id} value={category.id}>
                                  {category.display_name} ({category.kind})
                                </option>
                              ))}
                            </select>
                            <div className="flex flex-wrap gap-2">
                              <button
                                aria-label={`Choose category for row ${rowNumber}`}
                                className="rounded-full border border-line px-2 py-1 text-xs font-bold text-ink disabled:opacity-60"
                                disabled={busy || categoriesUnavailable || !canCategorise}
                                onClick={() => openChooser(row)}
                                type="button"
                              >
                                Quick choose
                              </button>
                              <button
                                className="rounded-full border border-line px-2 py-1 text-xs font-bold text-ink disabled:opacity-60"
                                disabled={
                                  busy || categoriesUnavailable || row.selected_category_id === null
                                }
                                onClick={() => clearCategory(row)}
                                type="button"
                              >
                                Clear
                              </button>
                              {row.category_decided ? (
                                <button
                                  className="rounded-full border border-suggestion-line bg-suggestion-soft px-2 py-1 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                                  disabled={busy || categoriesUnavailable}
                                  onClick={() => restoreSuggestedCategory(row)}
                                  type="button"
                                >
                                  Restore suggestion
                                </button>
                              ) : null}
                            </div>
                          </div>
                        </td>
                        <td data-label="Status" className={TD_CLASS}>
                          <div className="flex flex-wrap gap-1.5 text-xs">
                            {blocking ? (
                              <span
                                className={`${STATUS_PILL_CLASS} border border-warning-line bg-warning-soft font-bold text-warning-ink`}
                                title={blocking}
                              >
                                Blocks import
                              </span>
                            ) : null}
                            {row.skip ? (
                              <span className={`${STATUS_PILL_CLASS} bg-elevated text-muted`}>
                                Skipped
                              </span>
                            ) : null}
                            {row.override ? (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-warning-soft text-warning-ink`}
                              >
                                Override active
                              </span>
                            ) : null}
                            {suppressed(row) ? (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-warning-soft text-warning-ink`}
                              >
                                Suppressed duplicate
                              </span>
                            ) : row.duplicate_state === "within_file" ? (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-warning-soft text-warning-ink`}
                              >
                                Repeats in file
                              </span>
                            ) : null}
                            {possibleDuplicate(row) ? (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-warning-soft text-warning-ink`}
                              >
                                Possible duplicate
                              </span>
                            ) : null}
                            {row.validation_codes.map((code) => (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-warning-soft text-warning-ink`}
                                key={code}
                                title={code}
                              >
                                {VALIDATION_MESSAGES[code] ?? code}
                              </span>
                            ))}
                            {row.warnings.map((warning) => (
                              <span
                                className={`${STATUS_PILL_CLASS} bg-elevated text-muted`}
                                key={warning}
                                title={warning}
                              >
                                {VALIDATION_MESSAGES[warning] ?? warning}
                              </span>
                            ))}
                            {row.skip ||
                            row.override ||
                            suppressed(row) ||
                            row.duplicate_state === "within_file" ||
                            row.validation_codes.length > 0 ||
                            row.warnings.length > 0 ? null : (
                              <span className="text-muted">OK</span>
                            )}
                          </div>
                        </td>
                        <td data-label="Actions" className={TD_CLASS}>
                          <div className="flex flex-col items-end gap-2">
                            <label className="inline-flex items-center gap-2 text-xs font-semibold text-ink">
                              <input
                                aria-label={`Skip row ${rowNumber}`}
                                checked={row.skip}
                                disabled={busy}
                                onChange={() => toggleSkip(row)}
                                type="checkbox"
                              />
                              Skip row
                            </label>
                            {suppressed(row) ? (
                              <button
                                className={
                                  row.override
                                    ? "rounded-full border border-warning-line bg-warning-soft px-3 py-1.5 text-xs font-bold text-warning-ink"
                                    : "rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink"
                                }
                                disabled={busy || row.skip}
                                onClick={() => toggleOverride(row)}
                                type="button"
                              >
                                {row.override ? "Override active" : "Include anyway"}
                              </button>
                            ) : null}
                            <button
                              aria-controls={detailId}
                              aria-expanded={isExpanded}
                              aria-label={`${isExpanded ? "Hide" : "Show"} details for row ${rowNumber}`}
                              className="rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink"
                              onClick={() =>
                                setExpandedRowId((current) =>
                                  current === row.row_id ? null : row.row_id,
                                )
                              }
                              type="button"
                            >
                              {isExpanded ? "Hide details" : "Details"}
                            </button>
                          </div>
                        </td>
                      </tr>

                      <tr className={EDITOR_ROW_CLASS} hidden={!isExpanded} id={detailId}>
                        <td className="px-4 py-4" colSpan={9}>
                          <div className="grid gap-4 lg:grid-cols-2">
                            <div>
                              <p className="text-xs font-semibold tracking-[0.12em] text-muted uppercase">
                                Source values · physical line {row.source_line}
                              </p>
                              <dl className="mt-2 grid gap-1 text-xs sm:grid-cols-2">
                                {Object.entries(row.raw_values)
                                  .filter(([, value]) => value !== null && value !== "")
                                  .map(([name, value]) => (
                                    <div className="break-words" key={name}>
                                      <dt className="inline font-semibold">{name}: </dt>
                                      <dd className="inline font-mono">{value}</dd>
                                    </div>
                                  ))}
                              </dl>
                            </div>

                            <div className="space-y-3">
                              {row.duplicate_reasons.length > 0 ? (
                                <div className="rounded-xl border border-line bg-surface p-3 text-sm">
                                  <p className="font-semibold text-ink">
                                    {suppressed(row)
                                      ? "Matches an existing occurrence"
                                      : "Possible duplicate warning"}
                                  </p>
                                  <p className="mt-1 text-muted">
                                    {row.duplicate_reasons.join(" · ")}
                                  </p>
                                  {row.matching_import_ids.length > 0 ? (
                                    <p className="mt-1 flex flex-wrap gap-2 text-xs">
                                      {row.matching_import_ids.map((id) => (
                                        <Link
                                          className="font-semibold text-accent-text underline underline-offset-4"
                                          href={`/imports/${id}`}
                                          key={id}
                                        >
                                          matching import
                                        </Link>
                                      ))}
                                    </p>
                                  ) : null}
                                  {row.near_candidates.length > 0 ? (
                                    <ul className="mt-2 space-y-1 text-xs text-muted">
                                      {row.near_candidates.map((candidate) => (
                                        <li key={`${candidate.candidate_id}-${candidate.source}`}>
                                          {candidate.transaction_date} · {candidate.amount} ·{" "}
                                          {candidate.description} · {candidate.reasons.join(", ")} ·{" "}
                                          {Math.round(candidate.similarity * 100)}%
                                          {candidate.import_id ? (
                                            <>
                                              {" "}
                                              ·{" "}
                                              <Link
                                                className="font-semibold text-accent-text underline underline-offset-4"
                                                href={`/imports/${candidate.import_id}`}
                                              >
                                                view import
                                              </Link>
                                            </>
                                          ) : null}
                                        </li>
                                      ))}
                                      {row.near_candidate_total > row.near_candidates.length ? (
                                        <li>
                                          {row.near_candidate_total - row.near_candidates.length}{" "}
                                          more candidate(s)
                                        </li>
                                      ) : null}
                                    </ul>
                                  ) : null}
                                </div>
                              ) : null}

                              {row.within_file_group && row.within_file_state === "pending" ? (
                                <div className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm">
                                  <p className="font-semibold text-warning-ink">
                                    This row repeats within the file. Decide the group before
                                    committing.
                                  </p>
                                  <div className="mt-2 flex flex-wrap gap-2">
                                    <button
                                      className="rounded-full border border-line bg-surface px-3 py-1.5 text-xs font-bold text-ink"
                                      disabled={busy}
                                      onClick={() => groupDecision(row, "keep_all")}
                                      type="button"
                                    >
                                      Keep all in group
                                    </button>
                                    <button
                                      className="rounded-full border border-line bg-surface px-3 py-1.5 text-xs font-bold text-ink"
                                      disabled={busy}
                                      onClick={() => groupDecision(row, "skip_all")}
                                      type="button"
                                    >
                                      Skip all in group
                                    </button>
                                    <button
                                      className="rounded-full border border-line bg-surface px-3 py-1.5 text-xs font-bold text-ink"
                                      disabled={busy}
                                      onClick={() => toggleSkip(row)}
                                      type="button"
                                    >
                                      Skip this row only
                                    </button>
                                  </div>
                                </div>
                              ) : null}
                            </div>
                          </div>
                        </td>
                      </tr>
                    </Fragment>
                  );
                })}
              </tbody>
            </table>
          </div>
        </fieldset>
      </section>

      {repeat ? (
        <section className="rounded-2xl border border-warning-line bg-warning-soft p-4">
          <h2 className="text-lg font-semibold text-warning-ink">
            This statement was already imported
          </h2>
          <p className="mt-2 max-w-2xl text-sm leading-6 text-warning-ink">
            The duplicate rows are protected. Only confirm a repeat if you deliberately want a
            second statement with fresh occurrence slots.
          </p>
          {repeat.length > 0 ? (
            <p className="mt-2 flex flex-wrap gap-2 text-xs">
              {repeat.map((id) => (
                <Link
                  className="font-semibold text-warning-ink underline underline-offset-4"
                  href={`/imports/${id}`}
                  key={id}
                >
                  existing import
                </Link>
              ))}
            </p>
          ) : null}
          <div className="mt-3 flex flex-wrap gap-2">
            <button
              className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              disabled={busy || pendingCommit || mutationBlocked || viewPending}
              onClick={confirmRepeat}
              type="button"
            >
              Confirm repeat and import
            </button>
            <button
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              disabled={busy}
              onClick={() => setRepeat(null)}
              type="button"
            >
              Cancel
            </button>
          </div>
        </section>
      ) : null}

      <section className="finance-review-actions rounded-2xl border border-line bg-surface p-4 card-shadow">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div className="text-sm text-muted">
            <p className="font-semibold text-ink">
              {summary.imported_count} included · {summary.skipped_count} skipped ·{" "}
              {summary.suppressed_count} suppressed
            </p>
            <p className="mt-1">
              Invalid rows and repeated groups must be resolved across every page.
            </p>
          </div>
          <div className="flex flex-wrap gap-2">
            <button
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              disabled={busy || pendingCommit || mutationBlocked || viewPending}
              onClick={() => void refreshDuplicates()}
              type="button"
            >
              Refresh duplicates
            </button>
            <button
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              disabled={busy || pendingCommit || mutationBlocked || viewPending}
              onClick={() => setConfirmAbandon(true)}
              type="button"
            >
              Abandon review
            </button>
            <button
              className="primary-link rounded-full px-5 py-2 text-sm font-bold disabled:opacity-60"
              disabled={!canCommit}
              onClick={commit}
              type="button"
            >
              {busy ? "Working…" : "Commit import"}
            </button>
          </div>
        </div>
        {!busy && commitBlockers.length > 0 ? (
          <div className="mt-3 space-y-2" role="status">
            {commitBlockers.map((blocker) => (
              <p
                className="rounded-xl border border-warning-line bg-warning-soft px-3 py-2 text-sm font-semibold text-warning-ink"
                key={blocker}
              >
                {blocker}
              </p>
            ))}
          </div>
        ) : null}
      </section>

      {confirmAbandon ? (
        <section className="rounded-2xl border border-warning-line bg-warning-soft p-4">
          <h2 className="text-lg font-semibold text-warning-ink">Abandon this review?</h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink">
            Prepared payloads are purged. No import is created and the action cannot be undone.
          </p>
          <div className="mt-3 flex flex-wrap gap-2">
            <button
              className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              disabled={busy || pendingCommit || mutationBlocked || viewPending}
              onClick={abandon}
              type="button"
            >
              Abandon review
            </button>
            <button
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              disabled={busy}
              onClick={() => setConfirmAbandon(false)}
              type="button"
            >
              Keep review
            </button>
          </div>
        </section>
      ) : null}
    </div>
  );
}
