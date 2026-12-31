"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { Fragment, useCallback, useEffect, useRef, useState } from "react";

import AppShell from "@/components/app-shell";
import {
  EDITOR_ROW_CLASS,
  TABLE_CLASS,
  TABLE_HEAD_CLASS,
  TABLE_ROW_CLASS,
  TABLE_WRAPPER_CLASS,
  TD_CLASS,
  TH_CLASS,
} from "@/components/table-styles";
import {
  abandonOperationAction,
  applyOperationAction,
  loadOperationAction,
  loadTransactionAction,
  prepareTransactionsAction,
  queryTransactionsAction,
  saveTransactionAction,
} from "@/lib/server/transaction-actions";
import type {
  Category,
  CurrentAccount,
  FinancialAccount,
  MerchantTag,
  TransactionCategoryRef,
  TransactionDetail,
  TransactionErrorDetails,
  TransactionFilters,
  TransactionOperation,
  TransactionPage,
  TransactionPrepareInput,
  TransactionRow,
  TransactionTagRef,
} from "@/lib/server/backend-client";

import { accountFilterLabel } from "@/lib/account-label";
import { formatCategoryLabel } from "@/lib/category-label";
import { sortByDisplayName } from "@/lib/display-order";
import { suggestionEvidenceLabel } from "@/lib/suggestion-evidence";
import { formatMoney } from "@/lib/money-format";

import { visibleTags } from "./classification-order";
import TransactionDetailView from "./transaction-detail";
import TransactionInlineEditor from "./transaction-inline-editor";
import type { TransactionRowSuggestions } from "./transaction-inline-editor";

const MULTI_ACCOUNT_VALUE = "__multiple_accounts__";

export type TransactionsInitialQuery = {
  filters: TransactionFilters;
  page: number;
  pageSize: number;
  sortBy: "date" | "amount" | "description";
  sortDirection: "asc" | "desc";
};

type TransactionsWorkspaceProps = {
  account: CurrentAccount;
  accounts: FinancialAccount[];
  categories: Category[];
  tags: MerchantTag[];
  inventoryFailed: boolean;
  initialQuery: TransactionsInitialQuery;
  initialPage: TransactionPage | null;
  initialError: string | null;
  initialOperationId: string | null;
  overviewHref?: string | null;
  overviewLabel?: string | null;
  overviewContext?: string | null;
};

type Message = { tone: "status" | "error"; text: string; details?: TransactionErrorDetails };

type SelectionEntry = { id: string; version: number };

type PendingPreparation = {
  input: TransactionPrepareInput;
  intent: number;
};

function omitEmptyFilters(filters: TransactionFilters): TransactionFilters {
  const next: TransactionFilters = {};
  if (filters.search?.trim()) next.search = filters.search.trim();
  if (filters.start_date) next.start_date = filters.start_date;
  if (filters.end_date) next.end_date = filters.end_date;
  if (filters.financial_account_ids?.length) {
    next.financial_account_ids = [...new Set(filters.financial_account_ids)].sort();
  } else if (filters.financial_account_id) {
    next.financial_account_id = filters.financial_account_id;
  }
  if (filters.statement_import_id) next.statement_import_id = filters.statement_import_id;
  if (filters.category_id) next.category_id = filters.category_id;
  if (filters.merchant_tag) next.merchant_tag = filters.merchant_tag;
  if (filters.category_confirmed !== undefined)
    next.category_confirmed = filters.category_confirmed;
  if (filters.category_kind) next.category_kind = filters.category_kind;
  if (filters.direction) next.direction = filters.direction;
  if (filters.visibility) next.visibility = filters.visibility;
  if (filters.calculation_scope) next.calculation_scope = filters.calculation_scope;
  if (filters.excluded_category_ids?.length) {
    next.excluded_category_ids = [...filters.excluded_category_ids].sort();
  }
  return next;
}

function formatTimestamp(value: string): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }
  return new Intl.DateTimeFormat(undefined, {
    dateStyle: "medium",
    timeStyle: "short",
  }).format(date);
}

function amountLabel(row: TransactionRow): string {
  return `${row.amount} ${row.currency}`;
}

// Tags and the single classification share one shape so their height and
// padding stay consistent in the row, in either theme. The narrowest screens
// keep px-2: wider padding overflows the 320px reflowed record layout.
const CLASSIFICATION_CHIP_CLASS = "rounded-full border px-2 py-1 font-semibold sm:px-2.5";

function activeCategories(categories: Category[]): Category[] {
  return sortByDisplayName(categories.filter((category) => !category.is_archived));
}

function activeTags(tags: MerchantTag[]): MerchantTag[] {
  return sortByDisplayName(tags.filter((tag) => !tag.is_archived));
}

function hiddenBadge(row: TransactionRow): string | null {
  switch (row.hidden_reason) {
    case "individual":
      return "Hidden individually";
    case "statement":
      return "Hidden by statement";
    case "both":
      return "Hidden individually and by statement";
    default:
      return null;
  }
}

export default function TransactionsWorkspace({
  account,
  accounts,
  categories,
  tags,
  inventoryFailed,
  initialQuery,
  initialPage,
  initialError,
  initialOperationId,
  overviewHref = null,
  overviewLabel = null,
  overviewContext = null,
}: TransactionsWorkspaceProps) {
  const router = useRouter();
  const [categoryList, setCategoryList] = useState(categories);
  const [tagList, setTagList] = useState(tags);
  const [filters, setFilters] = useState<TransactionFilters>(initialQuery.filters);
  const [page, setPage] = useState(initialQuery.page);
  const [pageSize, setPageSize] = useState(initialQuery.pageSize);
  const [sortBy, setSortBy] = useState<TransactionsInitialQuery["sortBy"]>(initialQuery.sortBy);
  const [sortDirection, setSortDirection] = useState<TransactionsInitialQuery["sortDirection"]>(
    initialQuery.sortDirection,
  );
  const [searchInput, setSearchInput] = useState("");
  const [data, setData] = useState<TransactionPage | null>(initialPage);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string | null>(initialError);
  const [message, setMessage] = useState<Message | null>(null);

  const [selection, setSelection] = useState<Map<string, SelectionEntry>>(new Map());
  const [allMatching, setAllMatching] = useState(false);
  const [bulkCategoryId, setBulkCategoryId] = useState("");
  const [bulkAddTagIds, setBulkAddTagIds] = useState<string[]>([]);
  const [bulkRemoveTagIds, setBulkRemoveTagIds] = useState<string[]>([]);
  const [bulkHidden, setBulkHidden] = useState<boolean | null>(null);
  const [bulkConfirmCategory, setBulkConfirmCategory] = useState(false);

  const [prepared, setPrepared] = useState<TransactionOperation | null>(null);
  const [recovery, setRecovery] = useState<TransactionOperation | null>(null);
  const [recoveryLoading, setRecoveryLoading] = useState(initialOperationId !== null);
  const [operationId, setOperationId] = useState<string | null>(initialOperationId);
  const [pendingPreparation, setPendingPreparation] = useState<PendingPreparation | null>(null);
  const [knownRejection, setKnownRejection] = useState(false);
  const [terminalStatus, setTerminalStatus] = useState<"Abandoned" | "Expired" | null>(null);
  const [terminalOperationId, setTerminalOperationId] = useState<string | null>(null);
  const [captureContext, setCaptureContext] = useState<{
    listCount: number | null;
    filters: TransactionFilters;
  } | null>(null);
  const [busy, setBusy] = useState(false);
  const [bulkExpanded, setBulkExpanded] = useState(false);

  const handleCategoryCreated = useCallback((category: Category) => {
    setCategoryList((current) =>
      current.some((item) => item.id === category.id) ? current : [...current, category],
    );
  }, []);

  const handleTagCreated = useCallback((tag: MerchantTag) => {
    setTagList((current) =>
      current.some((item) => item.id === tag.id) ? current : [...current, tag],
    );
  }, []);

  const [inlineEditorId, setInlineEditorId] = useState<string | null>(null);
  // Mirrors `inlineEditorId` so the toggle can decide and load suggestions in
  // the event handler. Side effects inside a state updater run during render,
  // which makes Next's router update while React is rendering.
  const inlineEditorIdRef = useRef<string | null>(null);
  const [inlineSuggestions, setInlineSuggestions] = useState<{
    id: string | null;
    value: TransactionRowSuggestions | null;
    failed: boolean;
  }>({ id: null, value: null, failed: false });
  const inlineSuggestionsRef = useRef<{
    id: string | null;
    value: TransactionRowSuggestions | null;
    failed: boolean;
  }>({ id: null, value: null, failed: false });
  const [confirmingRowId, setConfirmingRowId] = useState<string | null>(null);
  const [addingSuggestionKey, setAddingSuggestionKey] = useState<string | null>(null);
  const [acceptingCategoryRowId, setAcceptingCategoryRowId] = useState<string | null>(null);
  const [inlineSavingRowId, setInlineSavingRowId] = useState<string | null>(null);
  const [detailId, setDetailId] = useState<string | null>(null);
  const [detail, setDetail] = useState<TransactionDetail | null>(null);
  const [detailError, setDetailError] = useState<string | null>(null);
  const [detailLoading, setDetailLoading] = useState(false);

  const generationRef = useRef(0);
  const intentRef = useRef(0);
  const applyingRef = useRef(false);
  const operationIdRef = useRef<string | null>(initialOperationId);
  const busyOwnerRef = useRef(0);
  const statusGenerationRef = useRef(0);
  const viewRef = useRef<TransactionsInitialQuery>(initialQuery);
  const detailOriginRef = useRef<HTMLElement | null>(null);
  const detailRequestRef = useRef(0);
  const drawerRef = useRef<HTMLDivElement | null>(null);
  const selectPageRef = useRef<HTMLInputElement | null>(null);
  const confirmationRef = useRef<HTMLElement | null>(null);

  const canAssignCategories = !inventoryFailed;
  const rows = data?.transactions ?? [];
  const selectionCount = selection.size;
  const selectedOnPage = rows.filter((row) => selection.has(row.id)).length;
  const allPageSelected = rows.length > 0 && selectedOnPage === rows.length;
  const somePageSelected = selectedOnPage > 0 && !allPageSelected;
  const hasBulkAction =
    bulkCategoryId !== "" ||
    bulkAddTagIds.length > 0 ||
    bulkRemoveTagIds.length > 0 ||
    bulkHidden !== null ||
    bulkConfirmCategory;
  const canPrepare = hasBulkAction && (allMatching || selectionCount > 0) && !busy && !operationId;

  const selectionLabel = allMatching
    ? prepared
      ? `${prepared.selected_count} transactions captured for this confirmation.`
      : `${data?.filtered_total ?? 0} transactions match the current filters (captured at the moment you review the change).`
    : `${selectionCount} transaction${selectionCount === 1 ? "" : "s"} selected.`;

  useEffect(() => {
    if (selectPageRef.current) {
      selectPageRef.current.indeterminate = somePageSelected;
    }
  }, [somePageSelected]);

  useEffect(() => {
    if (!prepared) {
      return;
    }
    confirmationRef.current?.scrollIntoView?.({ behavior: "smooth", block: "start" });
    confirmationRef.current?.focus();
  }, [prepared]);

  const syncUrl = useCallback(
    (
      nextFilters: TransactionFilters,
      nextPage: number,
      nextPageSize: number,
      nextSortBy: string,
      nextSortDirection: string,
      operationId: string | null,
    ) => {
      const params = new URLSearchParams();
      const clean = omitEmptyFilters(nextFilters);
      for (const key of [
        "start_date",
        "end_date",
        "financial_account_id",
        "statement_import_id",
        "category_id",
        "merchant_tag",
        "category_confirmed",
        "category_kind",
        "direction",
        "visibility",
        "calculation_scope",
      ] as const) {
        const value = clean[key];
        if (value !== undefined) {
          params.set(key, String(value));
        }
      }
      if (clean.financial_account_ids?.length) {
        params.set("financial_account_ids", [...clean.financial_account_ids].sort().join(","));
      }
      if (clean.excluded_category_ids?.length) {
        params.set("excluded_category_ids", [...clean.excluded_category_ids].sort().join(","));
      }
      if (overviewContext) {
        params.set("overview_context", overviewContext);
      }
      params.set("page", String(nextPage));
      params.set("page_size", String(nextPageSize));
      params.set("sort_by", nextSortBy);
      params.set("sort_direction", nextSortDirection);
      // Normal view changes must not discard an unresolved operation. The
      // caller clears the ref only after the user acknowledges its outcome.
      const retainedOperationId = operationId ?? operationIdRef.current;
      if (retainedOperationId) {
        params.set("operation_id", retainedOperationId);
      }
      window.history.replaceState(null, "", `/transactions?${params.toString()}`);
    },
    [overviewContext],
  );

  useEffect(() => {
    if (!initialOperationId) {
      return;
    }
    let cancelled = false;
    void loadOperationAction(initialOperationId)
      .then((result) => {
        if (cancelled) {
          return;
        }
        setRecoveryLoading(false);
        if (!result.ok) {
          setMessage({
            tone: "error",
            text:
              result.kind === "not_found"
                ? "The operation was not found yet. Its outcome remains unresolved; check status again."
                : result.message,
          });
          return;
        }
        const operation = result.value;
        if (operation.status === "Applied") {
          resumeAfterApplied(operation);
        } else if (operation.status === "Prepared") {
          setRecovery(operation);
        } else {
          setTerminalStatus(operation.status);
          setTerminalOperationId(operation.operation_id);
        }
      })
      .catch(() => {
        if (!cancelled) {
          setRecoveryLoading(false);
          setMessage({
            tone: "error",
            text: "Operation status is unavailable. Check status again.",
          });
        }
      });
    return () => {
      cancelled = true;
    };
    // resumeAfterApplied is a hoisted declaration that reads live refs and
    // stable setters. Adding it here would rerun the initial load every render.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initialOperationId]);

  const runQuery = useCallback(
    async (
      nextFilters: TransactionFilters,
      nextPage: number,
      nextPageSize: number,
      nextSortBy: string,
      nextSortDirection: string,
    ) => {
      const generation = ++generationRef.current;
      setLoading(true);
      setLoadError(null);

      const clean = omitEmptyFilters(nextFilters);
      if (nextFilters.search?.trim()) {
        clean.search = nextFilters.search.trim();
      }

      let requestPage = nextPage;
      try {
        for (let attempt = 0; attempt < 2; attempt++) {
          const result = await queryTransactionsAction({
            filters: clean,
            page: requestPage,
            page_size: nextPageSize,
            sort_by: nextSortBy as "date" | "amount" | "description",
            sort_direction: nextSortDirection as "asc" | "desc",
          });
          if (generation !== generationRef.current) {
            return;
          }
          if (!result.ok) {
            setLoadError(result.message);
            return;
          }
          if (
            result.value.transactions.length === 0 &&
            result.value.filtered_total > 0 &&
            requestPage > 1
          ) {
            // The last page emptied after an edit; move back to a valid page
            // rather than showing a misleading empty page.
            requestPage = Math.max(
              1,
              Math.ceil(result.value.filtered_total / result.value.page_size),
            );
            if (requestPage !== nextPage) {
              viewRef.current = { ...viewRef.current, page: requestPage };
              setPage(requestPage);
              syncUrl(nextFilters, requestPage, nextPageSize, nextSortBy, nextSortDirection, null);
              continue;
            }
          }
          setData(result.value);
          return;
        }
      } catch {
        if (generation === generationRef.current) {
          setLoadError("Something went wrong while loading transactions. Retry the view.");
        }
      } finally {
        if (generation === generationRef.current) {
          setLoading(false);
        }
      }
    },
    [syncUrl],
  );

  const invalidateConfirmation = useCallback(() => {
    // A changed view invalidates the old confirmation, not its durable
    // operation identity. Keep it recoverable until its outcome is known.
    intentRef.current += 1;
    if (prepared) {
      setRecovery(prepared);
      setPrepared(null);
    }
  }, [prepared]);

  const clearSelection = useCallback(() => {
    invalidateConfirmation();
    setSelection(new Map());
    setAllMatching(false);
  }, [invalidateConfirmation]);

  const changeFilters = useCallback(
    (partial: Partial<TransactionFilters>) => {
      const next = { ...filters, ...partial };
      if (partial.search !== undefined && partial.search.trim() === "") {
        delete next.search;
      }
      viewRef.current = { ...viewRef.current, filters: next, page: 1 };
      setFilters(next);
      setPage(1);
      setSearchInput(next.search ?? "");
      clearSelection();
      syncUrl(next, 1, pageSize, sortBy, sortDirection, null);
      void runQuery(next, 1, pageSize, sortBy, sortDirection);
    },
    [clearSelection, filters, pageSize, runQuery, sortBy, sortDirection, syncUrl],
  );

  const resetFilters = useCallback(() => {
    const next: TransactionFilters = {};
    viewRef.current = { ...viewRef.current, filters: next, page: 1 };
    setFilters(next);
    setPage(1);
    setSearchInput("");
    clearSelection();
    syncUrl(next, 1, pageSize, sortBy, sortDirection, null);
    void runQuery(next, 1, pageSize, sortBy, sortDirection);
  }, [clearSelection, pageSize, runQuery, sortBy, sortDirection, syncUrl]);

  function changePage(nextPage: number) {
    if (nextPage < 1) {
      return;
    }
    viewRef.current = { ...viewRef.current, page: nextPage };
    setPage(nextPage);
    syncUrl(filters, nextPage, pageSize, sortBy, sortDirection, null);
    void runQuery(filters, nextPage, pageSize, sortBy, sortDirection);
  }

  function toggleRow(row: TransactionRow) {
    invalidateConfirmation();
    setAllMatching(false);
    setSelection((current) => {
      const next = new Map(current);
      if (next.has(row.id)) {
        next.delete(row.id);
      } else {
        next.set(row.id, { id: row.id, version: row.version });
      }
      return next;
    });
    setMessage(null);
  }

  function togglePage() {
    invalidateConfirmation();
    setAllMatching(false);
    setSelection((current) => {
      const next = new Map(current);
      if (allPageSelected) {
        for (const row of rows) {
          next.delete(row.id);
        }
      } else {
        for (const row of rows) {
          next.set(row.id, { id: row.id, version: row.version });
        }
      }
      return next;
    });
  }

  function toggleAllMatching() {
    invalidateConfirmation();
    setSelection(new Map());
    setAllMatching((current) => !current);
    setMessage(null);
  }

  function resetBulkControls() {
    setBulkCategoryId("");
    setBulkAddTagIds([]);
    setBulkRemoveTagIds([]);
    setBulkHidden(null);
    setBulkConfirmCategory(false);
  }

  function syncCurrentUrl() {
    const current = viewRef.current;
    syncUrl(
      current.filters,
      current.page,
      current.pageSize,
      current.sortBy,
      current.sortDirection,
      null,
    );
  }

  function rememberOperation(id: string) {
    // Any status request for an earlier operation is now obsolete. Its result
    // must never replace the recovery state of this operation.
    statusGenerationRef.current += 1;
    setRecoveryLoading(false);
    operationIdRef.current = id;
    setOperationId(id);
    syncCurrentUrl();
  }

  function acknowledgeOutcome() {
    const currentId = operationIdRef.current;
    const displayedId =
      terminalOperationId ??
      recovery?.operation_id ??
      prepared?.operation_id ??
      pendingPreparation?.input.operation_id ??
      null;
    const matchesCurrent = displayedId === null ? currentId === null : displayedId === currentId;

    // Invalidate any in-flight status request for the acknowledged outcome.
    statusGenerationRef.current += 1;
    setTerminalStatus(null);
    setTerminalOperationId(null);
    setRecovery(null);
    setPrepared(null);
    setMessage(null);

    if (matchesCurrent) {
      setPendingPreparation(null);
      setKnownRejection(false);
      setCaptureContext(null);
      operationIdRef.current = null;
      setOperationId(null);
    } else {
      // The acknowledged outcome belonged to a different operation. Keep the
      // current operation's retry input and recovery identity intact.
    }
    syncCurrentUrl();
  }

  function refreshCurrentView() {
    const current = viewRef.current;
    void runQuery(
      current.filters,
      current.page,
      current.pageSize,
      current.sortBy,
      current.sortDirection,
    );
  }

  function resumeAfterApplied(result: { changed_count: number; unchanged_count: number }) {
    // A known-applied outcome needs no acknowledgement click. Clear the
    // operation identity and bulk controls so the next change can be prepared
    // immediately, and keep a short status message instead of a receipt panel.
    statusGenerationRef.current += 1;
    operationIdRef.current = null;
    setOperationId(null);
    setPrepared(null);
    setRecovery(null);
    setPendingPreparation(null);
    setTerminalStatus(null);
    setTerminalOperationId(null);
    setSelection(new Map());
    setAllMatching(false);
    setKnownRejection(false);
    setCaptureContext(null);
    resetBulkControls();
    setMessage({
      tone: "status",
      text: `Bulk change applied: ${result.changed_count} changed and ${result.unchanged_count} already matched.`,
    });
    syncCurrentUrl();
    refreshCurrentView();
  }

  async function checkOperationStatus(id: string) {
    const request = ++statusGenerationRef.current;
    setRecoveryLoading(true);
    try {
      const result = await loadOperationAction(id);
      if (request !== statusGenerationRef.current || operationIdRef.current !== id) {
        // A newer status request or a different operation owns the recovery
        // state now. This result must not replace it.
        return;
      }
      if (!result.ok) {
        setMessage({
          tone: "error",
          text:
            result.kind === "not_found"
              ? "The operation was not found yet. Its outcome remains unresolved; check status again."
              : result.message,
        });
        return;
      }
      if (result.value.status === "Applied") {
        resumeAfterApplied(result.value);
      } else if (result.value.status === "Prepared") {
        setPrepared(null);
        setRecovery(result.value);
        setTerminalStatus(null);
        setTerminalOperationId(null);
        setMessage(null);
      } else {
        setPrepared(null);
        setRecovery(null);
        setPendingPreparation(null);
        setTerminalStatus(result.value.status);
        setTerminalOperationId(result.value.operation_id);
      }
    } catch {
      if (request === statusGenerationRef.current && operationIdRef.current === id) {
        setMessage({ tone: "error", text: "Operation status is unavailable. Check status again." });
      }
    } finally {
      if (request === statusGenerationRef.current) {
        setRecoveryLoading(false);
      }
    }
  }

  async function sendPreparation(pending: PendingPreparation) {
    // A retry or new preparation supersedes any status read already in flight.
    statusGenerationRef.current += 1;
    setRecoveryLoading(false);
    const owner = ++busyOwnerRef.current;
    setBusy(true);
    setMessage(null);
    setKnownRejection(false);
    try {
      const result = await prepareTransactionsAction(pending.input);
      if (!result.ok) {
        setMessage({ tone: "error", text: result.message, details: result.details });
        setKnownRejection(
          [
            "invalid_request",
            "empty_selection",
            "category_unavailable",
            "tag_unavailable",
            "tag_limit_exceeded",
            "selection_too_large",
            "request_too_large",
            "parent_hidden",
            "selection_stale",
            "classification_changed",
          ].includes(result.kind),
        );
        return;
      }
      const operation = result.value.operation;
      if (operation.operation_id !== pending.input.operation_id) {
        setMessage({
          tone: "error",
          text: "The preparation response could not be matched. Check operation status.",
        });
        return;
      }
      setPendingPreparation(null);
      if (operation.status === "Applied") {
        resumeAfterApplied(operation);
      } else if (operation.status === "Prepared") {
        setTerminalStatus(null);
        setTerminalOperationId(null);
        if (pending.intent === intentRef.current) {
          setPrepared(operation);
          setRecovery(null);
        } else {
          // The view changed while preparation was in flight. Do not revive
          // its confirmation; keep the operation available for safe abandon.
          setPrepared(null);
          setRecovery(operation);
        }
      } else {
        setPrepared(null);
        setRecovery(null);
        setTerminalStatus(operation.status);
        setTerminalOperationId(operation.operation_id);
      }
    } catch {
      setMessage({
        tone: "error",
        text: "The preparation outcome is uncertain. Check status or retry the same operation.",
      });
    } finally {
      if (owner === busyOwnerRef.current) {
        setBusy(false);
      }
    }
  }

  async function prepareBulkChange() {
    if (!hasBulkAction) {
      setMessage({
        tone: "error",
        text: "Choose a category, tag change, hide/restore, or category confirmation first.",
      });
      return;
    }
    if (!allMatching && selectionCount === 0) {
      setMessage({ tone: "error", text: "Select at least one transaction first." });
      return;
    }

    const changes: {
      category_id?: string;
      add_tag_ids?: string[];
      remove_tag_ids?: string[];
      is_hidden_by_user?: boolean;
      confirm_category?: boolean;
    } = {};
    if (bulkCategoryId) changes.category_id = bulkCategoryId;
    if (bulkAddTagIds.length > 0) changes.add_tag_ids = bulkAddTagIds;
    if (bulkRemoveTagIds.length > 0) changes.remove_tag_ids = bulkRemoveTagIds;
    if (bulkHidden !== null) changes.is_hidden_by_user = bulkHidden;
    if (bulkConfirmCategory) changes.confirm_category = true;

    if (operationIdRef.current) {
      setMessage({
        tone: "error",
        text: "Resolve the existing operation before preparing another.",
      });
      return;
    }

    const id = crypto.randomUUID();
    const input: TransactionPrepareInput = {
      operation_id: id,
      selection: allMatching
        ? { mode: "all_matching", filters: omitEmptyFilters(filters) }
        : {
            mode: "explicit",
            transactions: Array.from(selection.values()).map((entry) => ({
              id: entry.id,
              expected_version: entry.version,
            })),
          },
      changes,
    };
    const pending = { input, intent: ++intentRef.current };
    setPendingPreparation(pending);
    setCaptureContext({
      listCount: data?.filtered_total ?? null,
      filters: omitEmptyFilters(filters),
    });
    setRecovery(null);
    rememberOperation(id);
    await sendPreparation(pending);
  }

  async function applyPrepared() {
    if (!prepared || !prepared.confirmation_hash) {
      return;
    }
    const operation = prepared;
    statusGenerationRef.current += 1;
    setRecoveryLoading(false);
    const intent = intentRef.current;
    const owner = ++busyOwnerRef.current;
    setBusy(true);
    setMessage(null);
    applyingRef.current = true;
    try {
      const result = await applyOperationAction(
        operation.operation_id,
        operation.confirmation_hash!,
        operation.selected_count,
      );
      if (!result.ok) {
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          const statusRequest = ++statusGenerationRef.current;
          const recovered = await loadOperationAction(operation.operation_id);
          if (
            statusRequest !== statusGenerationRef.current ||
            operationIdRef.current !== operation.operation_id
          ) {
            // A newer operation/status owns recovery now; do not install an
            // obsolete apply result over it.
            return;
          }
          if (recovered.ok) {
            const recoveredOperation = recovered.value;
            if (recoveredOperation.status === "Applied") {
              resumeAfterApplied(recoveredOperation);
              return;
            }
            if (recoveredOperation.status === "Prepared") {
              setTerminalStatus(null);
              setTerminalOperationId(null);
              if (intent === intentRef.current) {
                setPrepared(recoveredOperation);
              } else {
                setPrepared(null);
                setRecovery(recoveredOperation);
              }
            } else {
              setPrepared(null);
              setRecovery(null);
              setTerminalStatus(recoveredOperation.status);
              setTerminalOperationId(recoveredOperation.operation_id);
              setMessage({
                tone: "status",
                text:
                  recoveredOperation.status === "Expired"
                    ? "Status confirms the operation expired without applying."
                    : "Status confirms the operation was abandoned without applying.",
              });
              return;
            }
          }
          setMessage({
            tone: "error",
            text: "The apply outcome is uncertain. Keep this operation and check its status; do not create a replacement.",
          });
          return;
        }
        setMessage({ tone: "error", text: result.message, details: result.details });
        if (result.kind === "selection_stale" || result.kind === "classification_changed") {
          setPrepared(null);
          setRecovery(operation);
          setTerminalStatus(null);
          setTerminalOperationId(null);
          refreshCurrentView();
        } else if (result.kind === "operation_expired" || result.kind === "operation_abandoned") {
          setPrepared(null);
          setRecovery(null);
          setTerminalStatus(result.kind === "operation_expired" ? "Expired" : "Abandoned");
          setTerminalOperationId(operation.operation_id);
        }
        return;
      }
      resumeAfterApplied(result.value);
    } catch {
      setMessage({
        tone: "error",
        text: "The apply outcome is uncertain. Check status before retrying; never substitute a new version.",
      });
    } finally {
      applyingRef.current = false;
      if (owner === busyOwnerRef.current) {
        setBusy(false);
      }
    }
  }

  async function abandonTrackedOperation(id: string) {
    if (applyingRef.current) {
      return;
    }
    // This deliberate terminal action supersedes any pending status read for
    // the same operation; a late status must not overwrite its result.
    statusGenerationRef.current += 1;
    setRecoveryLoading(false);
    const owner = ++busyOwnerRef.current;
    setBusy(true);
    setMessage(null);
    try {
      const result = await abandonOperationAction(id);
      if (operationIdRef.current !== id) {
        return;
      }
      if (!result.ok) {
        setMessage({ tone: "error", text: result.message, details: result.details });
        return;
      }
      if (result.value.status === "Applied") {
        resumeAfterApplied(result.value);
      } else if (result.value.status === "Abandoned" || result.value.status === "Expired") {
        setPrepared(null);
        setRecovery(null);
        setPendingPreparation(null);
        setTerminalStatus(result.value.status);
        setTerminalOperationId(id);
        setMessage({
          tone: "status",
          text:
            result.value.status === "Abandoned"
              ? "The operation was abandoned before applying."
              : "The operation expired before applying.",
        });
      } else {
        setMessage({
          tone: "error",
          text: "The operation outcome is unresolved. Check its status again.",
        });
      }
    } catch {
      if (operationIdRef.current === id) {
        setMessage({
          tone: "error",
          text: "The abandon outcome is uncertain. Check operation status again.",
        });
      }
    } finally {
      if (owner === busyOwnerRef.current) {
        setBusy(false);
      }
    }
  }

  async function cancelConfirmation() {
    if (prepared) {
      await abandonTrackedOperation(prepared.operation_id);
    }
  }

  async function abandonRecovered() {
    if (recovery) {
      await abandonTrackedOperation(recovery.operation_id);
    }
  }

  const openDetail = useCallback(async (id: string, origin: HTMLElement | null) => {
    const request = ++detailRequestRef.current;
    detailOriginRef.current = origin;
    setDetailId(id);
    setDetail(null);
    setDetailError(null);
    setDetailLoading(true);
    try {
      const result = await loadTransactionAction(id);
      if (request !== detailRequestRef.current) {
        return;
      }
      if (result.ok) {
        setDetail(result.value);
      } else {
        setDetailError(result.message);
      }
    } catch {
      if (request === detailRequestRef.current) {
        setDetailError("Something went wrong while loading that transaction.");
      }
    } finally {
      if (request === detailRequestRef.current) {
        setDetailLoading(false);
      }
    }
  }, []);

  // Loads one row's tag suggestions for the inline editor without opening the
  // detail drawer. A failed read is reported so the editor shows an honest
  // message instead of claiming there are no suggestions.
  const loadRowSuggestions = useCallback(async (id: string) => {
    let failed = false;
    let value: TransactionRowSuggestions | null = null;
    try {
      const result = await loadTransactionAction(id);
      if (result.ok) {
        value = {
          tags: result.value.suggested_tags,
          category: result.value.suggested_category ?? null,
          hasMore: result.value.has_more_suggestions,
          tagEvidence: result.value.suggested_tag_evidence ?? {},
          categoryEvidence: result.value.suggested_category_evidence ?? null,
        };
      } else {
        failed = true;
      }
    } catch {
      failed = true;
    }
    // A late answer for a row whose editor was closed or replaced is dropped.
    if (inlineSuggestionsRef.current.id !== id) {
      return;
    }
    setInlineSuggestions({ id, value, failed });
  }, []);

  const toggleInlineEditor = useCallback(
    (id: string) => {
      const isOpen = inlineEditorIdRef.current === id;
      inlineEditorIdRef.current = isOpen ? null : id;
      setInlineEditorId(inlineEditorIdRef.current);
      if (isOpen) {
        inlineSuggestionsRef.current = { id: null, value: null, failed: false };
        setInlineSuggestions({ id: null, value: null, failed: false });
        return;
      }
      inlineSuggestionsRef.current = { id, value: null, failed: false };
      setInlineSuggestions({ id, value: null, failed: false });
      void loadRowSuggestions(id);
    },
    [loadRowSuggestions],
  );

  // The row chip accepts the advisory category in one save, mirroring the
  // suggested-tag chip. The inline editor stays available for any other change.
  async function acceptRowSuggestedCategory(row: TransactionRow, category: TransactionCategoryRef) {
    if (
      inventoryFailed ||
      loading ||
      addingSuggestionKey !== null ||
      confirmingRowId !== null ||
      acceptingCategoryRowId !== null ||
      inlineSavingRowId !== null
    ) {
      return;
    }
    setAcceptingCategoryRowId(row.id);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: row.version,
        changes: { category_id: category.id },
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          handleRowStale(
            row.id,
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed before the suggested category could be applied. The list refresh was requested.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          handleRowStale(
            row.id,
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The suggested-category save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage({ tone: "error", text: result.message });
        return;
      }
      setMessage({
        tone: "status",
        text: `Suggested category “${category.display_name}” accepted.`,
      });
      handleRowSaved(result.value.transaction);
    } catch {
      handleRowStale(
        row.id,
        "The suggested-category save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setAcceptingCategoryRowId(null);
    }
  }

  const closeDetail = useCallback(() => {
    detailRequestRef.current += 1;
    setDetailId(null);
    setDetail(null);
    setDetailError(null);
    setDetailLoading(false);
    const origin = detailOriginRef.current;
    detailOriginRef.current = null;
    if (origin) {
      origin.focus();
    }
  }, []);

  useEffect(() => {
    if (detailId) {
      drawerRef.current?.focus();
    }
  }, [detailId]);

  const refreshList = useCallback(() => {
    void runQuery(filters, page, pageSize, sortBy, sortDirection);
  }, [filters, page, pageSize, runQuery, sortBy, sortDirection]);

  // A saved edit changes that row's version. Drop it from the checked set so a
  // later bulk preparation cannot send the pre-edit version, invalidate an
  // executable confirmation built from the old values, and reload the view.
  const reloadRow = useCallback(
    (id: string) => {
      invalidateConfirmation();
      setSelection((current) => {
        if (!current.has(id)) {
          return current;
        }
        const next = new Map(current);
        next.delete(id);
        return next;
      });
      // The edit may finish after the user changed filters, page or sort. Use
      // the live view rather than this callback's render-time closure so the
      // reload cannot install old-filter rows under the new controls.
      const current = viewRef.current;
      void runQuery(
        current.filters,
        current.page,
        current.pageSize,
        current.sortBy,
        current.sortDirection,
      );
    },
    [invalidateConfirmation, runQuery],
  );

  const handleRowSaved = useCallback(
    (saved: TransactionRow, closeEditor = false) => {
      // Install the authoritative saved row before reloading. Without this the
      // inline editor briefly compares its saved base version with the old
      // row prop and flashes a stale-draft warning after every successful save.
      setData((current) =>
        current
          ? {
              ...current,
              transactions: current.transactions.map((row) => (row.id === saved.id ? saved : row)),
            }
          : current,
      );
      if (closeEditor && inlineEditorIdRef.current === saved.id) {
        inlineEditorIdRef.current = null;
        setInlineEditorId(null);
        inlineSuggestionsRef.current = { id: null, value: null, failed: false };
        setInlineSuggestions({ id: null, value: null, failed: false });
        setMessage({ tone: "status", text: "Inline change saved." });
      } else if (inlineEditorIdRef.current === saved.id) {
        // Suggested-tag acceptance and confirmation keep the editor open;
        // re-read the advisory suggestions so the classification proposal is
        // current while the editor stays available.
        void loadRowSuggestions(saved.id);
      }
      reloadRow(saved.id);
    },
    [loadRowSuggestions, reloadRow],
  );

  // A stale or uncertain single edit retires its draft, tells the user why, and
  // refreshes the authoritative row before any retry can be attempted.
  const handleRowStale = useCallback(
    (id: string, text: string) => {
      inlineSuggestionsRef.current = { id: null, value: null, failed: false };
      setInlineSuggestions({ id: null, value: null, failed: false });
      if (inlineEditorIdRef.current === id) {
        inlineEditorIdRef.current = null;
        setInlineEditorId(null);
      }
      setMessage({ tone: "error", text });
      reloadRow(id);
    },
    [reloadRow],
  );

  async function confirmRowCategory(row: TransactionRow) {
    if (
      inventoryFailed ||
      loading ||
      confirmingRowId !== null ||
      addingSuggestionKey !== null ||
      acceptingCategoryRowId !== null ||
      inlineSavingRowId !== null
    ) {
      return;
    }
    setConfirmingRowId(row.id);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: row.version,
        changes: { confirm_category: true },
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          handleRowStale(
            row.id,
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed before it could be confirmed. The list refresh was requested.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          handleRowStale(
            row.id,
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The confirmation outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage({ tone: "error", text: result.message });
        return;
      }
      setMessage({ tone: "status", text: "Category confirmed." });
      handleRowSaved(result.value.transaction);
    } catch {
      handleRowStale(
        row.id,
        "The confirmation outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setConfirmingRowId(null);
    }
  }

  async function acceptRowSuggestedTag(row: TransactionRow, tag: TransactionTagRef) {
    const key = `${row.id}:${tag.id}`;
    if (
      inventoryFailed ||
      loading ||
      addingSuggestionKey !== null ||
      confirmingRowId !== null ||
      acceptingCategoryRowId !== null ||
      inlineSavingRowId !== null
    ) {
      return;
    }
    setAddingSuggestionKey(key);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: row.version,
        changes: { add_tag_ids: [tag.id] },
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          handleRowStale(
            row.id,
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed before the suggested tag could be added. The list refresh was requested.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          handleRowStale(
            row.id,
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The suggested-tag save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage({ tone: "error", text: result.message });
        return;
      }
      setMessage({ tone: "status", text: `Suggested tag “${tag.display_name}” added.` });
      handleRowSaved(result.value.transaction);
    } catch {
      handleRowStale(
        row.id,
        "The suggested-tag save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setAddingSuggestionKey(null);
    }
  }

  const totalPages = data
    ? Math.max(1, Math.ceil(data.filtered_total / Math.max(1, data.page_size)))
    : 1;
  const visibility = filters.visibility ?? "visible";
  const statementFilter = filters.statement_import_id
    ? (data?.transactions.find((row) => row.statement_import.id === filters.statement_import_id)
        ?.statement_import ?? null)
    : null;

  const suggestionsByTransaction = new Map(
    (data?.suggestions ?? []).map((suggestion) => [suggestion.transaction_id, suggestion]),
  );
  function suggestedTagsFor(row: TransactionRow): TransactionTagRef[] {
    const suggestion = suggestionsByTransaction.get(row.id);
    if (!suggestion) {
      return [];
    }
    const assigned = new Set(row.merchant_tags.map((tag) => tag.id));
    return suggestion.suggested_tags.filter((tag) => !assigned.has(tag.id)).slice(0, 3);
  }
  function suggestedTagEvidenceFor(row: TransactionRow, tagId: string): string | null {
    return suggestionEvidenceLabel(
      suggestionsByTransaction.get(row.id)?.suggested_tag_evidence?.[tagId],
    );
  }
  function suggestedCategoryFor(row: TransactionRow): TransactionCategoryRef | null {
    const suggestion = suggestionsByTransaction.get(row.id)?.suggested_category ?? null;
    if (
      !suggestion ||
      suggestion.is_archived ||
      suggestion.id === row.category.id ||
      (row.category_confirmed && row.category.kind !== "Uncategorised")
    ) {
      return null;
    }
    return suggestion;
  }
  function suggestedCategoryEvidenceFor(row: TransactionRow): string | null {
    return suggestionEvidenceLabel(
      suggestionsByTransaction.get(row.id)?.suggested_category_evidence,
    );
  }

  const preparedAction = prepared?.action ?? null;

  return (
    <AppShell
      account={account}
      activeNav="transactions"
      description="Search, filter, classify, and hide imported transactions. Counts describe rows, never financial totals."
      title="Transactions"
      transactionHealth={data?.transaction_health ?? null}
    >
      {overviewHref ? (
        <Link
          className="mt-4 inline-flex text-sm font-semibold text-accent-text underline underline-offset-4"
          href={overviewHref}
        >
          {overviewLabel ?? "Back to Overview"}
        </Link>
      ) : null}
      {data ? (
        <section
          className="finance-summary finance-money-strip mt-4 rounded-[1.25rem] border border-line bg-surface p-4 card-shadow"
          aria-label="Filtered list money summary"
        >
          <div className="flex flex-wrap items-baseline gap-x-5 gap-y-2 text-sm">
            <span className="text-muted">
              Money in{" "}
              <strong className="font-semibold text-ink">
                {formatMoney(data.money_totals.money_in)}
              </strong>
            </span>
            <span className="text-muted">
              Money out{" "}
              <strong className="font-semibold text-ink">
                {formatMoney(data.money_totals.money_out)}
              </strong>
            </span>
            <span className="text-muted">
              Net{" "}
              <strong className="font-semibold text-ink">
                {formatMoney(data.money_totals.net)}
              </strong>
            </span>
            <span className="text-muted">{data.money_totals.included_count} included rows</span>
          </div>
          <p className="mt-1 text-xs leading-5 text-muted">
            Headline money is visible included rows only. Transfers (
            {data.money_totals.transfers.count}, {formatMoney(data.money_totals.transfers.absolute)}
            ) and excluded rows ({data.money_totals.excluded.count},{" "}
            {formatMoney(data.money_totals.excluded.absolute)}) are separate diagnostics and never
            added to Net. A hidden-only list has zero included money.
          </p>
        </section>
      ) : null}
      {inventoryFailed ? (
        <div
          className="mt-6 rounded-2xl border border-warning-line bg-warning-soft px-5 py-4 text-sm font-semibold text-warning-ink"
          role="alert"
        >
          <p>
            Some accounts, categories, or tags could not be loaded. Classification controls are
            disabled until the page is refreshed. The list still loads when available.
          </p>
          <button
            className="mt-2 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
            onClick={() => router.refresh()}
            type="button"
          >
            Retry inventory
          </button>
        </div>
      ) : null}

      {loadError ? (
        <section className="mt-6 rounded-2xl border border-warning-line bg-warning-soft p-5">
          <h2 className="text-lg font-semibold text-warning-ink">Transactions could not load</h2>
          <p className="mt-2 text-sm text-warning-ink" role="alert">
            {loadError}
          </p>
          <div className="mt-3 flex flex-wrap gap-2">
            <button
              className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              onClick={refreshList}
              type="button"
            >
              Retry
            </button>
            <Link
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              href="/transactions"
            >
              Clear filters
            </Link>
          </div>
        </section>
      ) : null}

      {message ? (
        <p
          className={
            message.tone === "error"
              ? "mt-4 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
              : "mt-4 rounded-xl border border-line bg-elevated p-3 text-sm font-semibold text-ink"
          }
          role={message.tone === "error" ? "alert" : "status"}
        >
          {message.text}
          {message.details?.statements?.length ? (
            <span className="mt-1 block font-normal">
              Restore{" "}
              {message.details.statements.map((statement, index) => (
                <span key={statement.id}>
                  {index > 0 ? ", " : ""}
                  <Link className="underline underline-offset-4" href={`/imports/${statement.id}`}>
                    {statement.statement_label}
                  </Link>
                </span>
              ))}{" "}
              in Imports first.
            </span>
          ) : null}
        </p>
      ) : null}

      <section aria-labelledby="filters-title" className="finance-unboxed mt-5">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="text-lg font-bold text-ink" id="filters-title">
            Find transactions
          </h2>
          <div className="flex flex-wrap items-center gap-2">
            <span className="text-xs font-semibold text-muted">
              Search stays in memory and request bodies; it never enters the URL.
            </span>
            <button
              className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
              disabled={Object.keys(omitEmptyFilters(filters)).length === 0}
              onClick={resetFilters}
              type="button"
            >
              Reset filters
            </button>
          </div>
        </div>

        <form
          className="finance-search-form mt-4 flex flex-wrap items-end gap-2"
          onSubmit={(event) => {
            event.preventDefault();
            changeFilters({ search: searchInput });
          }}
        >
          <label className="min-w-[14rem] flex-1 text-sm font-semibold text-ink">
            Search description or tag
            <input
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) => setSearchInput(event.target.value)}
              placeholder="One literal substring"
              type="search"
              value={searchInput}
            />
          </label>
          <button
            className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
            type="submit"
          >
            Search
          </button>
          <button
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
            disabled={searchInput === "" && !filters.search}
            onClick={() => {
              setSearchInput("");
              if (filters.search) {
                changeFilters({ search: "" });
              }
            }}
            type="button"
          >
            Clear search
          </button>
        </form>

        <div className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-4 2xl:grid-cols-8">
          <label className="text-sm font-semibold text-ink">
            From date
            <input
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) => changeFilters({ start_date: event.target.value || undefined })}
              type="date"
              value={filters.start_date ?? ""}
            />
          </label>
          <label className="text-sm font-semibold text-ink">
            To date
            <input
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) => changeFilters({ end_date: event.target.value || undefined })}
              type="date"
              value={filters.end_date ?? ""}
            />
          </label>
          <label className="text-sm font-semibold text-ink">
            Account
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              disabled={inventoryFailed}
              onChange={(event) => {
                if (event.target.value === MULTI_ACCOUNT_VALUE) {
                  return;
                }
                changeFilters({
                  financial_account_id: event.target.value || undefined,
                  financial_account_ids: undefined,
                });
              }}
              value={
                (filters.financial_account_ids?.length ?? 0) > 0
                  ? MULTI_ACCOUNT_VALUE
                  : (filters.financial_account_id ?? "")
              }
            >
              <option value="">All accounts</option>
              {(filters.financial_account_ids?.length ?? 0) > 0 ? (
                <option disabled value={MULTI_ACCOUNT_VALUE}>
                  {(filters.financial_account_ids?.length ?? 0) === 1
                    ? "1 account selected"
                    : `${filters.financial_account_ids?.length} accounts selected`}
                </option>
              ) : null}
              {accounts.map((item) => (
                <option key={item.id} value={item.id}>
                  {accountFilterLabel(item)}
                  {item.is_archived ? " (archived)" : ""}
                </option>
              ))}
            </select>
          </label>
          <label className="text-sm font-semibold text-ink">
            Category
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              disabled={inventoryFailed}
              onChange={(event) => changeFilters({ category_id: event.target.value || undefined })}
              value={filters.category_id ?? ""}
            >
              <option value="">All categories</option>
              {sortByDisplayName(categoryList).map((category) => (
                <option key={category.id} value={category.id}>
                  {formatCategoryLabel(category)}
                </option>
              ))}
            </select>
          </label>
          <label className="text-sm font-semibold text-ink">
            Tag
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              disabled={inventoryFailed}
              onChange={(event) => changeFilters({ merchant_tag: event.target.value || undefined })}
              value={filters.merchant_tag ?? ""}
            >
              <option value="">Any tag</option>
              <option value="untagged">Untagged</option>
              {visibleTags(tagList).map((tag) => (
                <option key={tag.id} value={tag.id}>
                  {tag.display_name}
                  {tag.is_archived ? " — archived" : ""}
                </option>
              ))}
            </select>
          </label>
          <label className="text-sm font-semibold text-ink">
            Category kind
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) =>
                changeFilters({
                  category_kind: (event.target.value || undefined) as
                    TransactionFilters["category_kind"] | undefined,
                })
              }
              value={filters.category_kind ?? ""}
            >
              <option value="">Any kind</option>
              <option value="Income">Income</option>
              <option value="Expense">Expense</option>
              <option value="Transfer">Transfer</option>
              <option value="Excluded">Excluded</option>
              <option value="Uncategorised">Uncategorised</option>
            </select>
          </label>
          <label className="text-sm font-semibold text-ink">
            Direction
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) =>
                changeFilters({
                  direction: (event.target.value || undefined) as
                    TransactionFilters["direction"] | undefined,
                })
              }
              value={filters.direction ?? ""}
            >
              <option value="">Any direction</option>
              <option value="in">Money in</option>
              <option value="out">Money out</option>
              <option value="zero">Zero value</option>
            </select>
          </label>
          <label className="text-sm font-semibold text-ink">
            Sort
            <select
              className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
              onChange={(event) => {
                const [nextSort, nextDirection] = event.target.value.split(":");
                viewRef.current = {
                  ...viewRef.current,
                  page: 1,
                  sortBy: nextSort as TransactionsInitialQuery["sortBy"],
                  sortDirection: nextDirection as TransactionsInitialQuery["sortDirection"],
                };
                setSortBy(nextSort as TransactionsInitialQuery["sortBy"]);
                setSortDirection(nextDirection as TransactionsInitialQuery["sortDirection"]);
                setPage(1);
                clearSelection();
                syncUrl(filters, 1, pageSize, nextSort, nextDirection, null);
                void runQuery(filters, 1, pageSize, nextSort, nextDirection);
              }}
              value={`${sortBy}:${sortDirection}`}
            >
              <option value="date:desc">Newest date first</option>
              <option value="date:asc">Oldest date first</option>
              <option value="amount:desc">Largest amount first</option>
              <option value="amount:asc">Smallest amount first</option>
              <option value="description:asc">Description A–Z</option>
              <option value="description:desc">Description Z–A</option>
            </select>
          </label>
        </div>

        {filters.statement_import_id ? (
          <p className="mt-3 text-sm text-muted">
            Showing{" "}
            {statementFilter ? (
              <Link
                className="underline underline-offset-4"
                href={`/imports/${statementFilter.id}`}
              >
                {statementFilter.statement_label}
              </Link>
            ) : (
              "the selected statement"
            )}
            .{" "}
            <button
              className="font-semibold text-ink underline underline-offset-4"
              onClick={() => changeFilters({ statement_import_id: undefined })}
              type="button"
            >
              Clear statement filter
            </button>
          </p>
        ) : null}

        <div
          className="mt-4 flex flex-wrap items-center gap-2"
          role="group"
          aria-label="Visibility"
        >
          {(["visible", "hidden", "all"] as const).map((value) => (
            <button
              aria-pressed={visibility === value}
              className={
                visibility === value
                  ? "rounded-full bg-ink px-4 py-2 text-sm font-bold text-page"
                  : "rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              }
              key={value}
              onClick={() => changeFilters({ visibility: value })}
              type="button"
            >
              {value === "visible" ? "Visible" : value === "hidden" ? "Hidden" : "All"}
            </button>
          ))}
          <button
            aria-pressed={filters.category_confirmed === false}
            className={
              filters.category_confirmed === false
                ? "rounded-full border border-suggestion-line bg-suggestion-soft px-4 py-2 text-sm font-bold text-suggestion-ink"
                : "rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            }
            onClick={() =>
              changeFilters({
                category_confirmed: filters.category_confirmed === false ? undefined : false,
              })
            }
            type="button"
          >
            Suggested or unconfirmed
          </button>
          <div className="ml-auto flex flex-wrap items-center gap-3">
            {data ? (
              <p className="text-sm text-muted">
                {data.filtered_total} {data.filtered_total === 1 ? "transaction" : "transactions"}{" "}
                filtered
              </p>
            ) : null}
            <label className="text-sm font-semibold text-ink">
              Page size
              <select
                className="ml-2 rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
                onChange={(event) => {
                  const nextSize = Number(event.target.value);
                  viewRef.current = { ...viewRef.current, page: 1, pageSize: nextSize };
                  setPageSize(nextSize);
                  setPage(1);
                  clearSelection();
                  syncUrl(filters, 1, nextSize, sortBy, sortDirection, null);
                  void runQuery(filters, 1, nextSize, sortBy, sortDirection);
                }}
                value={pageSize}
              >
                <option value={25}>25</option>
                <option value={50}>50</option>
                <option value={100}>100</option>
              </select>
            </label>
          </div>
        </div>
      </section>

      {data ? (
        <>
          <section
            aria-labelledby="bulk-title"
            className="mt-6 rounded-2xl border border-line bg-page p-4"
          >
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <h3 className="text-sm font-bold text-ink" id="bulk-title">
                  Bulk classification and visibility
                </h3>
                <p className="mt-1 text-sm text-muted" role="status">
                  {selectionLabel}{" "}
                  {allMatching
                    ? "Later matches are not included. The confirmation captures this exact scope."
                    : "Selections persist across pages but not across filter changes."}
                </p>
              </div>
              <div className="flex flex-wrap items-center gap-3">
                <label className="flex items-center gap-2 text-sm font-semibold text-ink">
                  <input
                    checked={allPageSelected}
                    disabled={rows.length === 0 || loading}
                    onChange={togglePage}
                    ref={selectPageRef}
                    type="checkbox"
                  />
                  Select this page
                </label>
                <button
                  aria-controls="bulk-edit-content"
                  aria-expanded={bulkExpanded}
                  className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                  onClick={() => setBulkExpanded((current) => !current)}
                  type="button"
                >
                  {bulkExpanded ? "Hide bulk edit" : "Show bulk edit"}
                </button>
              </div>
            </div>
            {operationId ? (
              <p
                className="mt-2 rounded-xl border border-warning-line bg-warning-soft px-3 py-2 text-xs font-semibold text-warning-ink"
                role="status"
              >
                Bulk changes are paused until the pending operation is resolved. Use the
                confirmation or recovery panel below to apply or abandon it.
              </p>
            ) : null}
            <div hidden={!bulkExpanded} id="bulk-edit-content">
              <div className="mt-3 flex flex-wrap gap-2">
                <button
                  className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                  disabled={rows.length === 0 || allMatching}
                  onClick={toggleAllMatching}
                  type="button"
                >
                  Select all matching filters
                </button>
                <button
                  className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                  disabled={!allMatching && selectionCount === 0}
                  onClick={() => clearSelection()}
                  type="button"
                >
                  Clear selection
                </button>
              </div>

              <div className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
                <label className="text-sm font-semibold text-ink">
                  Set category
                  <select
                    className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
                    disabled={
                      !canAssignCategories || busy || operationId !== null || bulkConfirmCategory
                    }
                    onChange={(event) => setBulkCategoryId(event.target.value)}
                    value={bulkCategoryId}
                  >
                    <option value="">Keep category</option>
                    {activeCategories(categoryList).map((category) => (
                      <option key={category.id} value={category.id}>
                        {formatCategoryLabel(category)}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="text-sm font-semibold text-ink">
                  Add tags
                  <select
                    className="mt-1 h-24 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
                    disabled={
                      !canAssignCategories || busy || operationId !== null || bulkConfirmCategory
                    }
                    multiple
                    onChange={(event) =>
                      setBulkAddTagIds(
                        Array.from(event.target.selectedOptions, (option) => option.value),
                      )
                    }
                    value={bulkAddTagIds}
                  >
                    {activeTags(tagList).map((tag) => (
                      <option key={tag.id} value={tag.id}>
                        {tag.display_name}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="text-sm font-semibold text-ink">
                  Remove tags
                  <select
                    className="mt-1 h-24 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
                    disabled={
                      !canAssignCategories || busy || operationId !== null || bulkConfirmCategory
                    }
                    multiple
                    onChange={(event) =>
                      setBulkRemoveTagIds(
                        Array.from(event.target.selectedOptions, (option) => option.value),
                      )
                    }
                    value={bulkRemoveTagIds}
                  >
                    {visibleTags(tagList).map((tag) => (
                      <option key={tag.id} value={tag.id}>
                        {tag.display_name}
                        {tag.is_archived ? " — archived" : ""}
                      </option>
                    ))}
                  </select>
                </label>
                <div className="text-sm font-semibold text-ink">
                  Visibility
                  <div className="mt-1 flex flex-wrap gap-2">
                    <button
                      aria-pressed={bulkHidden === true}
                      className={
                        bulkHidden === true
                          ? "rounded-full bg-ink px-4 py-2 text-sm font-bold text-page"
                          : "rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                      }
                      disabled={busy || operationId !== null || bulkConfirmCategory}
                      onClick={() => setBulkHidden((current) => (current === true ? null : true))}
                      type="button"
                    >
                      Hide
                    </button>
                    <button
                      aria-pressed={bulkHidden === false}
                      className={
                        bulkHidden === false
                          ? "rounded-full bg-ink px-4 py-2 text-sm font-bold text-page"
                          : "rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                      }
                      disabled={busy || operationId !== null || bulkConfirmCategory}
                      onClick={() => setBulkHidden((current) => (current === false ? null : false))}
                      type="button"
                    >
                      Restore
                    </button>
                  </div>
                  <p className="mt-1 text-xs font-normal text-muted">
                    Restore refuses wholly when any selected transaction has a hidden parent
                    statement.
                  </p>
                </div>
                <div className="text-sm font-semibold text-ink">
                  Category confirmation
                  <div className="mt-1">
                    <button
                      aria-pressed={bulkConfirmCategory}
                      className={
                        bulkConfirmCategory
                          ? "rounded-full border border-suggestion-line bg-suggestion-soft px-4 py-2 text-sm font-bold text-suggestion-ink"
                          : "rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                      }
                      disabled={busy || operationId !== null}
                      onClick={() => {
                        setBulkConfirmCategory((current) => !current);
                        setBulkCategoryId("");
                        setBulkAddTagIds([]);
                        setBulkRemoveTagIds([]);
                        setBulkHidden(null);
                      }}
                      type="button"
                    >
                      Confirm category only
                    </button>
                  </div>
                  <p className="mt-1 text-xs font-normal text-muted">
                    Confirms the current category without changing it. It cannot be combined with
                    another bulk change.
                  </p>
                </div>
              </div>

              <div className="mt-4 flex flex-wrap items-center gap-2">
                <button
                  className="rounded-full bg-ink px-5 py-2.5 text-sm font-bold text-page disabled:opacity-60"
                  disabled={!canPrepare}
                  onClick={() => void prepareBulkChange()}
                  type="button"
                >
                  Review change
                </button>
                <button
                  className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                  disabled={busy}
                  onClick={resetBulkControls}
                  type="button"
                >
                  Reset change
                </button>
                <span className="text-xs text-muted">
                  Selected count = changed + already matching; nothing is written until Apply.
                </span>
              </div>
            </div>
          </section>

          <section
            aria-labelledby="list-title"
            className="mt-6 rounded-[2rem] border border-line bg-surface p-5 card-shadow sm:p-6"
          >
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div>
                <h2 className="text-lg font-bold text-ink" id="list-title">
                  Matching transactions
                </h2>
                <p className="mt-1 text-sm text-muted" role="status">
                  {data.matching_visible_count} visible and {data.matching_hidden_count} hidden
                  match these filters; showing {data.filtered_total}{" "}
                  {visibility === "all"
                    ? "rows"
                    : visibility === "hidden"
                      ? "hidden rows"
                      : "visible rows"}{" "}
                  of {data.matching_total}. Page {data.page} of {totalPages}.
                  {data.inventory_count === 0 ? " Your workspace has no transactions yet." : ""}
                </p>
              </div>
              {loading ? (
                <span className="text-sm text-muted" role="status">
                  Refreshing…
                </span>
              ) : null}
            </div>

            {data.filtered_total === 0 ? (
              <div className="mt-4 rounded-2xl border border-line bg-page p-5">
                {data.inventory_count === 0 ? (
                  <>
                    <h3 className="text-lg font-semibold text-ink">No transactions yet</h3>
                    <p className="mt-2 text-sm leading-6 text-muted">
                      Transactions appear after a statement import. Create a ZAR account, categories
                      and tags in{" "}
                      <Link className="underline underline-offset-4" href="/settings">
                        Settings
                      </Link>
                      , then import a statement in{" "}
                      <Link className="underline underline-offset-4" href="/imports">
                        Imports
                      </Link>
                      .
                    </p>
                  </>
                ) : visibility === "visible" && data.matching_hidden_count > 0 ? (
                  <>
                    <h3 className="text-lg font-semibold text-ink">All matching rows are hidden</h3>
                    <p className="mt-2 text-sm leading-6 text-muted">
                      {data.matching_hidden_count} hidden transaction
                      {data.matching_hidden_count === 1 ? "" : "s"} match these filters.
                    </p>
                    <button
                      className="mt-3 rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                      onClick={() => changeFilters({ visibility: "hidden" })}
                      type="button"
                    >
                      Open the Hidden view
                    </button>
                  </>
                ) : (
                  <>
                    <h3 className="text-lg font-semibold text-ink">No matching transactions</h3>
                    <p className="mt-2 text-sm leading-6 text-muted">
                      Your filters matched no rows on this page view. Counts above are the truthful
                      totals; page numbers are not totals.
                    </p>
                    <Link
                      className="mt-3 inline-flex rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                      href="/transactions"
                    >
                      Clear filters
                    </Link>
                  </>
                )}
              </div>
            ) : (
              <div className={`${TABLE_WRAPPER_CLASS} mt-4`}>
                <table
                  role="table"
                  aria-label="Matching transactions"
                  className={`${TABLE_CLASS} min-w-[60rem]`}
                >
                  {/* Budget width toward the fields that need it: Description, Classification,
                      Amount and Actions. Date, Account, Institution and Tags hold short values. */}
                  <colgroup>
                    <col className="w-[4%]" />
                    <col className="w-[11%]" />
                    <col className="w-[13%]" />
                    <col className="w-[9%]" />
                    <col className="w-[10%]" />
                    <col className="w-[12%]" />
                    <col className="w-[15%]" />
                    <col className="w-[14%]" />
                    <col className="w-[12%]" />
                  </colgroup>
                  <thead className={TABLE_HEAD_CLASS}>
                    <tr>
                      <th className={TH_CLASS} scope="col">
                        <span className="sr-only">Select</span>
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Date
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Description
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Account
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Institution
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Tags
                      </th>
                      <th className={TH_CLASS} scope="col">
                        Classification
                      </th>
                      <th className={`${TH_CLASS} text-right`} scope="col">
                        Amount
                      </th>
                      <th className={`${TH_CLASS} text-right`} scope="col">
                        Actions
                      </th>
                    </tr>
                  </thead>
                  <tbody>
                    {rows.map((row) => {
                      const badge = hiddenBadge(row);
                      const categorySuggestion = suggestedCategoryFor(row);
                      const categorySuggestionEvidence = suggestedCategoryEvidenceFor(row);
                      const isSelected = selection.has(row.id);
                      return (
                        <Fragment key={row.id}>
                          <tr className={TABLE_ROW_CLASS}>
                            <td data-label="Select" className={TD_CLASS}>
                              <input
                                aria-label={`Select transaction ${row.description || "no description"} on ${row.transaction_date} for ${amountLabel(row)}`}
                                checked={isSelected}
                                disabled={loading}
                                onChange={() => toggleRow(row)}
                                type="checkbox"
                              />
                            </td>
                            <td
                              data-label="Date"
                              className={`${TD_CLASS} whitespace-nowrap text-muted`}
                            >
                              {row.transaction_date}
                            </td>
                            <td data-label="Description" className={TD_CLASS}>
                              <button
                                className="block w-full text-left text-sm font-semibold text-ink hover:underline"
                                onClick={(event) => void openDetail(row.id, event.currentTarget)}
                                type="button"
                              >
                                {row.description.trim() === "" ? "No description" : row.description}
                              </button>
                              <span className="mt-0.5 block text-xs text-muted">
                                Version {row.version}
                              </span>
                            </td>
                            <td data-label="Account" className={`${TD_CLASS} text-muted`}>
                              {row.financial_account.display_name}
                              {row.financial_account.is_archived ? " (archived)" : ""}
                            </td>
                            <td data-label="Institution" className={`${TD_CLASS} text-muted`}>
                              {row.financial_account.institution ?? "—"}
                            </td>
                            <td data-label="Tags" className={TD_CLASS}>
                              <div className="flex flex-wrap items-center gap-1.5 text-xs">
                                {row.merchant_tags.length === 0 &&
                                suggestedTagsFor(row).length === 0 ? (
                                  <span className="text-muted">No tags</span>
                                ) : (
                                  sortByDisplayName(row.merchant_tags).map((tag) => (
                                    <span
                                      className={`${CLASSIFICATION_CHIP_CLASS} border-success-line bg-page text-ink`}
                                      key={tag.id}
                                    >
                                      {tag.display_name}
                                      {tag.is_archived ? " (archived)" : ""}
                                    </span>
                                  ))
                                )}
                                {suggestedTagsFor(row).map((tag) => {
                                  const key = `${row.id}:${tag.id}`;
                                  const adding = addingSuggestionKey === key;
                                  const evidence = suggestedTagEvidenceFor(row, tag.id);
                                  return (
                                    <span
                                      className="inline-flex max-w-full flex-col items-start gap-0.5"
                                      key={tag.id}
                                    >
                                      <button
                                        aria-label={`Add suggested tag ${tag.display_name} for ${row.description || "this transaction"}`}
                                        className={`${CLASSIFICATION_CHIP_CLASS} suggested-tag-chip border-dashed border-suggestion-line bg-suggestion-soft text-suggestion-ink disabled:opacity-60`}
                                        disabled={
                                          inventoryFailed ||
                                          loading ||
                                          addingSuggestionKey !== null ||
                                          confirmingRowId !== null ||
                                          acceptingCategoryRowId !== null ||
                                          inlineSavingRowId !== null
                                        }
                                        onClick={() => void acceptRowSuggestedTag(row, tag)}
                                        title="Add this suggested tag. The inline editor stays available for other changes."
                                        type="button"
                                      >
                                        {adding ? "Adding…" : `Suggested: ${tag.display_name}`}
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
                            </td>
                            <td data-label="Classification" className={TD_CLASS}>
                              <div className="flex flex-wrap gap-1.5 text-xs">
                                <span
                                  data-confirmed={
                                    row.category_confirmed && row.category.kind !== "Uncategorised"
                                      ? "true"
                                      : "false"
                                  }
                                  className={
                                    !row.category_confirmed
                                      ? `${CLASSIFICATION_CHIP_CLASS} border-dashed border-warning-line bg-surface text-ink`
                                      : row.category.kind === "Uncategorised"
                                        ? `${CLASSIFICATION_CHIP_CLASS} border-warning-line bg-surface text-ink`
                                        : `${CLASSIFICATION_CHIP_CLASS} border-success-line bg-page text-ink`
                                  }
                                  title={
                                    row.category_confirmed && row.category.kind !== "Uncategorised"
                                      ? "Confirmed"
                                      : undefined
                                  }
                                >
                                  {row.category.kind === "Uncategorised"
                                    ? row.category.display_name
                                    : `${row.category.display_name} (${row.category.kind})`}
                                </span>
                                {row.category_confirmed && row.category.kind !== "Uncategorised" ? (
                                  <span className="sr-only">Confirmed</span>
                                ) : null}
                                {categorySuggestion ? (
                                  <span className="inline-flex max-w-full flex-col items-start gap-0.5">
                                    <button
                                      aria-label={`Accept suggested category ${categorySuggestion.display_name} for ${row.description || "this transaction"}`}
                                      className={`${CLASSIFICATION_CHIP_CLASS} suggested-category-chip border-dashed border-suggestion-line bg-suggestion-soft text-suggestion-ink disabled:opacity-60`}
                                      disabled={
                                        inventoryFailed ||
                                        loading ||
                                        addingSuggestionKey !== null ||
                                        confirmingRowId !== null ||
                                        acceptingCategoryRowId !== null ||
                                        inlineSavingRowId !== null
                                      }
                                      onClick={() =>
                                        void acceptRowSuggestedCategory(row, categorySuggestion)
                                      }
                                      title="Accept this suggested category. The inline editor stays available for other changes."
                                      type="button"
                                    >
                                      {acceptingCategoryRowId === row.id
                                        ? "Accepting…"
                                        : `Suggested: ${categorySuggestion.display_name}`}
                                    </button>
                                    {categorySuggestionEvidence ? (
                                      <span className="text-[10px] leading-4 font-medium text-muted">
                                        {categorySuggestionEvidence}
                                      </span>
                                    ) : null}
                                  </span>
                                ) : null}
                                {!row.category_confirmed &&
                                row.category.kind !== "Uncategorised" ? (
                                  <button
                                    aria-label={`Confirm category ${row.category.display_name} for ${row.description || "this transaction"}`}
                                    className={`${CLASSIFICATION_CHIP_CLASS} category-confirm-button border-suggestion-line bg-suggestion-soft text-suggestion-ink`}
                                    disabled={
                                      inventoryFailed ||
                                      loading ||
                                      confirmingRowId !== null ||
                                      addingSuggestionKey !== null ||
                                      acceptingCategoryRowId !== null ||
                                      inlineSavingRowId !== null
                                    }
                                    onClick={() => void confirmRowCategory(row)}
                                    title="Confirm this category. The inline editor stays available for other changes."
                                    type="button"
                                  >
                                    {confirmingRowId === row.id ? "Confirming…" : "Unconfirmed"}
                                  </button>
                                ) : null}
                                {row.category.is_archived ? (
                                  <span
                                    className={`${CLASSIFICATION_CHIP_CLASS} border-line bg-elevated text-muted`}
                                  >
                                    Archived category
                                  </span>
                                ) : null}
                                {badge ? (
                                  <span
                                    className={`${CLASSIFICATION_CHIP_CLASS} border-warning-line bg-warning-soft text-warning-ink`}
                                  >
                                    {badge}
                                  </span>
                                ) : null}
                              </div>
                            </td>
                            <td
                              data-label="Amount"
                              className={`${TD_CLASS} text-right font-mono text-sm font-semibold whitespace-nowrap tabular-nums text-ink`}
                            >
                              {amountLabel(row)}
                            </td>
                            <td data-label="Actions" className={TD_CLASS}>
                              <div className="flex justify-end">
                                <button
                                  aria-controls={`inline-editor-${row.id}`}
                                  aria-expanded={inlineEditorId === row.id}
                                  className="rounded-full border border-line px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-50"
                                  disabled={
                                    inventoryFailed ||
                                    inlineSavingRowId === row.id ||
                                    acceptingCategoryRowId !== null ||
                                    confirmingRowId !== null ||
                                    addingSuggestionKey !== null
                                  }
                                  onClick={() => toggleInlineEditor(row.id)}
                                  type="button"
                                >
                                  {inlineEditorId === row.id
                                    ? "Close inline editor"
                                    : "Edit inline"}
                                </button>
                              </div>
                            </td>
                          </tr>
                          {inlineEditorId === row.id ? (
                            <tr className={EDITOR_ROW_CLASS} id={`inline-editor-${row.id}`}>
                              <td className="px-4 py-4" colSpan={9}>
                                <TransactionInlineEditor
                                  actionsDisabled={
                                    inlineSavingRowId !== row.id &&
                                    (acceptingCategoryRowId !== null ||
                                      confirmingRowId !== null ||
                                      addingSuggestionKey !== null)
                                  }
                                  categories={categoryList}
                                  classificationDisabled={inventoryFailed}
                                  onBusyChange={(busy) =>
                                    setInlineSavingRowId((current) =>
                                      busy ? row.id : current === row.id ? null : current,
                                    )
                                  }
                                  onCategoryCreated={handleCategoryCreated}
                                  onTagCreated={handleTagCreated}
                                  onSaved={(saved, closeEditor) =>
                                    handleRowSaved(saved, closeEditor)
                                  }
                                  onStale={(text) => handleRowStale(row.id, text)}
                                  row={row}
                                  suggestions={
                                    inlineSuggestions.id === row.id && !inlineSuggestions.failed
                                      ? inlineSuggestions.value
                                      : null
                                  }
                                  tags={tagList}
                                />
                                {inlineSuggestions.id === row.id && inlineSuggestions.failed ? (
                                  <p className="mt-1 px-3 text-xs text-muted">
                                    Suggestions could not be loaded. Assigned tags and categories
                                    can still be changed in the editor above.
                                  </p>
                                ) : null}
                              </td>
                            </tr>
                          ) : null}
                        </Fragment>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            )}

            <nav aria-label="Transaction pages" className="mt-4 flex flex-wrap items-center gap-2">
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
                disabled={data.page <= 1 || loading}
                onClick={() => changePage(data.page - 1)}
                type="button"
              >
                Previous
              </button>
              <span className="text-sm text-muted">
                Page {data.page} of {totalPages}
              </span>
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-50"
                disabled={data.page >= totalPages || loading}
                onClick={() => changePage(data.page + 1)}
                type="button"
              >
                Next
              </button>
            </nav>
          </section>
        </>
      ) : null}

      {prepared ? (
        <section
          aria-labelledby="confirmation-title"
          className="mt-6 rounded-[2rem] border border-accent-soft-line bg-accent-soft p-5 sm:p-6"
          ref={confirmationRef}
          tabIndex={-1}
        >
          <h2 className="text-lg font-bold text-accent-soft-ink" id="confirmation-title">
            Confirm this change
          </h2>
          <p className="mt-2 text-sm leading-6 text-accent-soft-ink">
            {prepared.selection_mode === "all_matching"
              ? `${prepared.selected_count} transactions selected across all pages as of `
              : `${prepared.selected_count} explicitly selected transaction${prepared.selected_count === 1 ? "" : "s"} as of `}
            {formatTimestamp(prepared.captured_at)}. Later matches are not included.{" "}
            {prepared.changed_count} will change and {prepared.unchanged_count} already match.
            Expires {formatTimestamp(prepared.expires_at)}.
          </p>
          {prepared.selection_mode === "all_matching" && captureContext ? (
            <div className="mt-2 text-sm text-accent-soft-ink">
              <p>
                Captured filters:{" "}
                {Object.entries(captureContext.filters).length === 0
                  ? "all visible transactions"
                  : Object.entries(captureContext.filters)
                      .map(([key, value]) => `${key.replaceAll("_", " ")}: ${value}`)
                      .join(" · ")}
              </p>
              {captureContext.listCount !== null &&
              captureContext.listCount !== prepared.selected_count ? (
                <p className="mt-1 font-semibold">
                  The earlier list showed {captureContext.listCount}; the saved scope now contains{" "}
                  {prepared.selected_count}. Review this updated count before applying.
                </p>
              ) : null}
            </div>
          ) : null}
          <p className="mt-2 text-sm text-accent-soft-ink">
            Action:{" "}
            {preparedAction?.category ? `category “${preparedAction.category.display_name}”; ` : ""}
            {preparedAction?.confirm_category ? "confirm the current category; " : ""}
            {preparedAction?.add_tags.length
              ? `add ${sortByDisplayName(preparedAction.add_tags)
                  .map((tag) => tag.display_name)
                  .join(", ")}; `
              : ""}
            {preparedAction?.remove_tags.length
              ? `remove ${sortByDisplayName(preparedAction.remove_tags)
                  .map((tag) => tag.display_name)
                  .join(", ")}; `
              : ""}
            {preparedAction?.is_hidden_by_user === true
              ? "hide these records (duplicate protection stays)."
              : preparedAction?.is_hidden_by_user === false
                ? "restore these records individually."
                : ""}
          </p>
          {preparedAction?.stale ? (
            <p className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
              A chosen category or tag changed after this confirmation was prepared. Apply will
              refuse; cancel and prepare again.
            </p>
          ) : null}
          <div className="mt-4 flex flex-wrap gap-2">
            <button
              className="rounded-full bg-ink px-5 py-2.5 text-sm font-bold text-page disabled:opacity-60"
              disabled={busy || preparedAction?.stale === true}
              onClick={() => void applyPrepared()}
              type="button"
            >
              Apply change
            </button>
            <button
              className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
              disabled={busy}
              onClick={() => void cancelConfirmation()}
              type="button"
            >
              Cancel and abandon
            </button>
          </div>
        </section>
      ) : null}

      {recoveryLoading ? (
        <p className="mt-6 text-sm text-muted" role="status">
          Resolving the saved confirmation…
        </p>
      ) : null}

      {operationId && !prepared && !recovery && !terminalStatus ? (
        <section
          aria-labelledby="unresolved-operation-title"
          className="mt-6 rounded-[2rem] border border-warning-line bg-warning-soft p-5 sm:p-6"
        >
          <h2 className="text-lg font-bold text-warning-ink" id="unresolved-operation-title">
            Operation status unresolved
          </h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink">
            The operation identity is retained. A temporary missing or unavailable status does not
            prove that an in-flight preparation was cancelled.
          </p>
          <div className="mt-4 flex flex-wrap gap-2">
            <button
              className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
              disabled={busy || recoveryLoading}
              onClick={() => void checkOperationStatus(operationId)}
              type="button"
            >
              Check operation status
            </button>
            {pendingPreparation ? (
              <button
                className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
                disabled={busy || recoveryLoading}
                onClick={() => void sendPreparation(pendingPreparation)}
                type="button"
              >
                Retry same preparation
              </button>
            ) : null}
            {knownRejection ? (
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                disabled={busy || recoveryLoading}
                onClick={acknowledgeOutcome}
                type="button"
              >
                Acknowledge rejection
              </button>
            ) : null}
          </div>
        </section>
      ) : null}

      {recovery ? (
        <section
          aria-labelledby="recovery-title"
          className="mt-6 rounded-[2rem] border border-warning-line bg-warning-soft p-5 sm:p-6"
        >
          <h2 className="text-lg font-bold text-warning-ink" id="recovery-title">
            Recovered confirmation
          </h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink">
            A previously prepared operation is still pending: {recovery.selected_count} selected,{" "}
            {recovery.changed_count} would change, {recovery.unchanged_count} already match. Expires{" "}
            {formatTimestamp(recovery.expires_at)}. The original private search and filter context
            is not current or cannot be reconstructed after reload, so this screen does not apply
            it.
          </p>
          {recovery.action?.stale ? (
            <p className="mt-2 text-sm font-semibold text-warning-ink">
              A chosen category or tag has since changed; applying would be refused anyway.
            </p>
          ) : null}
          <div className="mt-4 flex flex-wrap gap-2">
            <button
              className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              disabled={busy}
              onClick={() => void abandonRecovered()}
              type="button"
            >
              Abandon and prepare again
            </button>
            <button
              className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
              disabled={busy || recoveryLoading}
              onClick={() => void checkOperationStatus(recovery.operation_id)}
              type="button"
            >
              Check operation status
            </button>
          </div>
        </section>
      ) : null}

      {terminalStatus ? (
        <section
          aria-labelledby="terminal-operation-title"
          className="mt-6 rounded-[2rem] border border-line bg-elevated p-5 sm:p-6"
        >
          <h2 className="text-lg font-bold text-ink" id="terminal-operation-title">
            {terminalStatus === "Expired" ? "Operation expired" : "Operation abandoned"}
          </h2>
          <p className="mt-2 text-sm text-muted">
            The saved operation is terminal and did not apply. Acknowledge this outcome before
            starting a new preparation.
          </p>
          <button
            className="mt-3 rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            onClick={acknowledgeOutcome}
            type="button"
          >
            Acknowledge outcome
          </button>
        </section>
      ) : null}

      {detailId ? (
        <div className="fixed inset-0 z-40 flex items-stretch justify-end bg-ink/40">
          <button
            aria-label="Close transaction detail"
            className="absolute inset-0 cursor-default"
            onClick={closeDetail}
            type="button"
          />
          <div
            aria-label="Transaction detail drawer"
            aria-modal="true"
            className="finance-drawer relative z-10 h-full w-full max-w-2xl overflow-y-auto bg-page p-4 shadow-2xl focus:outline-none sm:p-6"
            onKeyDown={(event) => {
              if (event.key === "Escape") {
                event.preventDefault();
                closeDetail();
                return;
              }
              if (event.key !== "Tab") {
                return;
              }
              const panel = drawerRef.current;
              if (!panel) {
                return;
              }
              const focusable = Array.from(
                panel.querySelectorAll<HTMLElement>(
                  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])',
                ),
              );
              if (focusable.length === 0) {
                event.preventDefault();
                panel.focus();
                return;
              }
              const first = focusable[0];
              const last = focusable[focusable.length - 1];
              const active = document.activeElement;
              if (event.shiftKey) {
                if (
                  active === first ||
                  active === panel ||
                  active === null ||
                  !panel.contains(active)
                ) {
                  event.preventDefault();
                  last.focus();
                }
                return;
              }
              if (active === last) {
                event.preventDefault();
                first.focus();
              }
            }}
            ref={drawerRef}
            role="dialog"
            tabIndex={-1}
          >
            {detailLoading ? (
              <p className="text-sm text-muted" role="status">
                Loading transaction detail…
              </p>
            ) : null}
            {detailError ? (
              <div className="rounded-2xl border border-warning-line bg-warning-soft p-4">
                <p className="text-sm font-semibold text-warning-ink" role="alert">
                  {detailError}
                </p>
                <Link
                  className="mt-3 inline-flex rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                  href="/transactions"
                >
                  Back to transactions
                </Link>
              </div>
            ) : null}
            {detail ? (
              <TransactionDetailView
                categories={categoryList}
                classificationDisabled={inventoryFailed}
                initialDetail={detail}
                key={detail.transaction.id}
                onCategoryCreated={handleCategoryCreated}
                onClose={closeDetail}
                onSaved={(saved) => handleRowSaved(saved)}
                onUnavailable={() => {
                  setDetail(null);
                  setDetailError(
                    "This transaction no longer exists in your workspace. It may have been deleted with its statement.",
                  );
                }}
                onTagCreated={handleTagCreated}
                tags={tagList}
              />
            ) : null}
          </div>
        </div>
      ) : null}
    </AppShell>
  );
}
