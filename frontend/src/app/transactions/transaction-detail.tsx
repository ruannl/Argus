"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useState } from "react";

import { loadTransactionAction, saveTransactionAction } from "@/lib/server/transaction-actions";
import type { TransactionActionResult } from "@/lib/server/transaction-actions";
import type {
  Category,
  MerchantTag,
  TransactionDetail,
  TransactionErrorDetails,
  TransactionRow,
} from "@/lib/server/backend-client";

import { formatCategoryLabel } from "@/lib/category-label";
import { sortByDisplayName } from "@/lib/display-order";
import { suggestionEvidenceLabel } from "@/lib/suggestion-evidence";

import { CreateCategoryForm, CreateTagForm } from "./classification-create-forms";

type TransactionDetailViewProps = {
  initialDetail: TransactionDetail;
  categories: Category[];
  tags: MerchantTag[];
  classificationDisabled?: boolean;
  onCategoryCreated?: (category: Category) => void;
  onTagCreated?: (tag: MerchantTag) => void;
  onClose?: () => void;
  onSaved?: (transaction: TransactionRow) => void;
  onUnavailable?: () => void;
  standalone?: boolean;
};

type Message = { tone: "status" | "error"; text: string; details?: TransactionErrorDetails };

function tagLabel(tag: MerchantTag): string {
  return tag.is_archived ? `${tag.display_name} — archived` : tag.display_name;
}

function hiddenExplanation(reason: TransactionDetail["transaction"]["hidden_reason"]): string {
  switch (reason) {
    case "statement":
      return "Hidden because its parent statement is hidden.";
    case "individual":
      return "Hidden individually by you.";
    case "both":
      return "Hidden both individually and because its parent statement is hidden.";
    default:
      return "Visible. Hidden transactions stay available under the Hidden view.";
  }
}

export default function TransactionDetailView({
  initialDetail,
  categories,
  tags,
  classificationDisabled = false,
  onCategoryCreated,
  onTagCreated,
  onClose,
  onSaved,
  onUnavailable,
  standalone = false,
}: TransactionDetailViewProps) {
  const router = useRouter();
  const [detail, setDetail] = useState(initialDetail);
  const transaction = detail.transaction;
  const [categoryList, setCategoryList] = useState(categories);
  const [tagList, setTagList] = useState(tags);
  const [categoryId, setCategoryId] = useState(transaction.category.id);
  const [addIds, setAddIds] = useState<string[]>([]);
  const [removeIds, setRemoveIds] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<Message | null>(null);
  const [confirmVisibility, setConfirmVisibility] = useState(false);
  const [requiresReload, setRequiresReload] = useState(false);
  const [unavailable, setUnavailable] = useState(false);

  const activeCategories = sortByDisplayName(
    categoryList.filter(
      (category) => !category.is_archived || category.id === transaction.category.id,
    ),
  );
  const assignedIds = new Set(transaction.merchant_tags.map((tag) => tag.id));
  const removableIds = new Set(
    transaction.merchant_tags.filter((tag) => !removeIds.includes(tag.id)).map((tag) => tag.id),
  );
  const activeAddOptions = sortByDisplayName(
    tagList.filter(
      (tag) => !tag.is_archived && !assignedIds.has(tag.id) && !addIds.includes(tag.id),
    ),
  );

  const retireUnavailable = useCallback(() => {
    if (onUnavailable) {
      onUnavailable();
    } else {
      setUnavailable(true);
    }
  }, [onUnavailable]);

  const refreshDetail = useCallback(async () => {
    const refreshed = await loadTransactionAction(transaction.id);
    if (refreshed.ok) {
      setDetail(refreshed.value);
      setCategoryId(refreshed.value.transaction.category.id);
      setAddIds([]);
      setRemoveIds([]);
      setRequiresReload(false);
    } else if (refreshed.kind === "not_found") {
      retireUnavailable();
    } else {
      setRequiresReload(true);
    }
    return refreshed;
  }, [retireUnavailable, transaction.id]);

  const handleFailure = useCallback(
    async (result: Extract<TransactionActionResult<unknown>, { ok: false }>) => {
      if (result.kind === "not_found") {
        retireUnavailable();
        return;
      }
      if (
        result.kind === "version_conflict" ||
        result.kind === "selection_stale" ||
        result.kind === "unavailable"
      ) {
        const refreshed = await refreshDetail();
        if (refreshed.ok) {
          setMessage({
            tone: "error",
            text:
              result.kind === "unavailable"
                ? "The save outcome is uncertain. The latest saved state has been loaded; check it before retrying."
                : result.message,
            details: result.details,
          });
        } else if (refreshed.kind !== "not_found") {
          setMessage({
            tone: "error",
            text: "The save could not be confirmed and the latest values could not be reloaded. Further saves are disabled until this transaction reloads.",
            details: result.details,
          });
        }
        return;
      }
      setMessage({ tone: "error", text: result.message, details: result.details });
    },
    [refreshDetail, retireUnavailable],
  );

  async function reloadCurrentDetail() {
    setBusy(true);
    setMessage(null);
    try {
      const refreshed = await refreshDetail();
      if (refreshed.ok) {
        setMessage({ tone: "status", text: "Latest transaction values loaded." });
      } else if (refreshed.kind !== "not_found") {
        setMessage({
          tone: "error",
          text: "The transaction still could not be reloaded. Retry in a moment.",
        });
      }
    } finally {
      setBusy(false);
    }
  }

  async function saveMetadata(
    changes: {
      category_id?: string;
      add_tag_ids?: string[];
      remove_tag_ids?: string[];
      is_hidden_by_user?: boolean;
      confirm_category?: boolean;
    },
    successText: string,
  ) {
    setBusy(true);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: transaction.id,
        expected_version: transaction.version,
        changes,
        confirm: changes.is_hidden_by_user !== undefined ? true : undefined,
      });
      if (!result.ok) {
        await handleFailure(result);
        return false;
      }
      // Install the authoritative mutation result before asking for the rest
      // of the detail, so a failed refresh cannot make a completed save look
      // like it never happened.
      const savedTransaction = result.value.transaction;
      setDetail((current) => ({ ...current, transaction: savedTransaction }));
      setCategoryId(savedTransaction.category.id);
      setAddIds([]);
      setRemoveIds([]);
      const refreshed = await refreshDetail();
      onSaved?.(savedTransaction);
      if (standalone) {
        router.refresh();
      }
      if (refreshed.ok) {
        setMessage({ tone: "status", text: successText });
        return true;
      }
      if (refreshed.kind === "not_found") {
        retireUnavailable();
        return false;
      }
      setMessage({
        tone: "status",
        text: `${successText} The rest of this detail could not be refreshed, so suggestions may be stale. Further saves are disabled until this transaction reloads.`,
      });
      return true;
    } catch {
      const refreshed = await refreshDetail();
      if (refreshed.ok) {
        setMessage({
          tone: "error",
          text: "The save outcome is uncertain. The latest saved state has been loaded; check it before retrying.",
        });
      } else if (refreshed.kind === "not_found") {
        retireUnavailable();
      } else {
        setMessage({
          tone: "error",
          text: "The save outcome is uncertain and the latest state could not be reloaded. Further saves are disabled until this transaction reloads.",
        });
      }
      return false;
    } finally {
      setBusy(false);
      setConfirmVisibility(false);
    }
  }

  async function saveSelectedChanges() {
    const changes: {
      category_id?: string;
      add_tag_ids?: string[];
      remove_tag_ids?: string[];
    } = {};
    if (categoryId !== transaction.category.id) {
      changes.category_id = categoryId;
    }
    if (addIds.length > 0) {
      changes.add_tag_ids = addIds;
    }
    if (removeIds.length > 0) {
      changes.remove_tag_ids = removeIds;
    }
    if (Object.keys(changes).length === 0) {
      setMessage({ tone: "status", text: "No classification changes are selected." });
      return;
    }
    await saveMetadata(changes, "Transaction classification saved.");
  }

  async function confirmCurrentCategory() {
    await saveMetadata({ confirm_category: true }, "Category confirmed.");
  }

  function stageSuggestedCategory() {
    const suggested = detail.suggested_category;
    if (!suggested) {
      return;
    }
    setCategoryId(suggested.id);
    setMessage({
      tone: "status",
      text: `Suggested category “${suggested.display_name}” selected. Save classification to apply it.`,
    });
  }

  function handleTagCreated(tag: MerchantTag) {
    setTagList((current) =>
      current.some((item) => item.id === tag.id) ? current : [...current, tag],
    );
    onTagCreated?.(tag);
    setAddIds((current) => (current.includes(tag.id) ? current : [...current, tag.id]));
    setMessage({
      tone: "status",
      text: `Tag “${tag.display_name}” created and added. Save classification to apply it.`,
    });
  }

  function handleCategoryCreated(category: Category) {
    setCategoryList((current) =>
      current.some((item) => item.id === category.id) ? current : [...current, category],
    );
    onCategoryCreated?.(category);
    setCategoryId(category.id);
    setMessage({
      tone: "status",
      text: `Category “${category.display_name}” created and selected. Save classification to apply it.`,
    });
  }

  function focusCategoryPicker() {
    document.getElementById("detail-category")?.focus();
  }

  async function acceptSuggestion(tagId: string) {
    const tag = detail.suggested_tags.find((suggestion) => suggestion.id === tagId);
    await saveMetadata(
      { add_tag_ids: [tagId] },
      tag ? `Suggested tag “${tag.display_name}” added.` : "Suggested tag added.",
    );
  }

  async function toggleHidden() {
    const nextHidden = !transaction.is_hidden_by_user;
    await saveMetadata(
      { is_hidden_by_user: nextHidden },
      nextHidden ? "Transaction hidden." : "Transaction restored.",
    );
  }

  if (unavailable) {
    return (
      <section
        aria-labelledby="transaction-unavailable-title"
        className="rounded-[2rem] border border-warning-line bg-warning-soft p-5 sm:p-7"
      >
        <h2 className="text-xl font-semibold text-warning-ink" id="transaction-unavailable-title">
          Transaction no longer available
        </h2>
        <p className="mt-2 text-sm leading-6 text-warning-ink">
          This transaction no longer exists in your workspace. It may have been deleted with its
          statement; there is no source to edit or recreate.
        </p>
        <div className="mt-4 flex flex-wrap gap-2">
          {onClose ? (
            <button
              autoFocus
              className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
              onClick={onClose}
              type="button"
            >
              Close detail
            </button>
          ) : null}
          <Link
            className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
            href="/transactions"
          >
            Back to transactions
          </Link>
        </div>
      </section>
    );
  }

  const suggestedCategoryEvidence = suggestionEvidenceLabel(detail.suggested_category_evidence);
  const suggestedTagEvidence = detail.suggested_tag_evidence ?? {};
  const suggestedCategoryNote = suggestedCategoryEvidence
    ? ` — ${suggestedCategoryEvidence}`
    : " from your history or alias";

  return (
    <section
      aria-labelledby="transaction-detail-title"
      className={
        standalone
          ? "mt-8 rounded-[2rem] border border-line bg-surface p-6 card-shadow sm:p-8"
          : "rounded-[2rem] border border-line bg-surface p-5 card-shadow sm:p-7"
      }
    >
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <p className="text-xs font-semibold tracking-[0.14em] text-accent-text uppercase">
            Transaction detail
          </p>
          <h2
            className="mt-2 text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink"
            id="transaction-detail-title"
            tabIndex={-1}
          >
            {transaction.description.trim() === "" ? "No description" : transaction.description}
          </h2>
          <p className="mt-1 text-sm text-muted">
            {transaction.transaction_date} · version {transaction.version} ·{" "}
            {transaction.direction === "in"
              ? "money in"
              : transaction.direction === "out"
                ? "money out"
                : "zero value"}
          </p>
        </div>
        {onClose ? (
          <button
            autoFocus
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            onClick={onClose}
            type="button"
          >
            Close detail
          </button>
        ) : (
          <Link
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            href="/transactions"
          >
            Back to transactions
          </Link>
        )}
      </div>

      <dl className="mt-6 grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <div className="rounded-xl border border-line bg-page p-3">
          <dt className="text-xs font-semibold tracking-[0.1em] text-muted uppercase">Amount</dt>
          <dd className="mt-1 font-mono text-xl font-semibold tabular-nums text-ink">
            {transaction.amount} {transaction.currency}
          </dd>
        </div>
        <div className="rounded-xl border border-line bg-page p-3">
          <dt className="text-xs font-semibold tracking-[0.1em] text-muted uppercase">Account</dt>
          <dd className="mt-1 text-sm font-semibold text-ink">
            {transaction.financial_account.display_name}
            {transaction.financial_account.is_archived ? " (archived)" : ""}
          </dd>
        </div>
        <div className="rounded-xl border border-line bg-page p-3">
          <dt className="text-xs font-semibold tracking-[0.1em] text-muted uppercase">Statement</dt>
          <dd className="mt-1 text-sm font-semibold text-ink">
            <Link
              className="underline underline-offset-4"
              href={`/imports/${transaction.statement_import.id}`}
            >
              {transaction.statement_import.statement_label}
            </Link>
            {transaction.statement_import.is_hidden ? " (hidden)" : ""}
          </dd>
        </div>
        <div className="rounded-xl border border-line bg-page p-3">
          <dt className="text-xs font-semibold tracking-[0.1em] text-muted uppercase">
            Source position
          </dt>
          <dd className="mt-1 text-sm font-semibold text-ink">
            Row {detail.source_row_number}
            {detail.source_page !== null ? ` · page ${detail.source_page}` : ""}
          </dd>
        </div>
      </dl>

      <p className="mt-4 rounded-xl border border-line bg-elevated px-4 py-3 text-sm leading-6 text-muted">
        Imported date, description, amount, account and statement identity are read-only. Only
        category, tags, and your individual hide flag can change.{" "}
        {hiddenExplanation(transaction.hidden_reason)}
      </p>

      {message ? (
        <div
          className={
            message.tone === "error"
              ? "mt-4 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
              : "mt-4 rounded-xl border border-line bg-elevated p-3 text-sm font-semibold text-ink"
          }
          role={message.tone === "error" ? "alert" : "status"}
        >
          <p>{message.text}</p>
          {message.details?.statements?.length ? (
            <ul className="mt-2 space-y-1 font-normal">
              {message.details.statements.map((statement) => (
                <li key={statement.id}>
                  Restore{" "}
                  <Link className="underline underline-offset-4" href={`/imports/${statement.id}`}>
                    {statement.statement_label}
                  </Link>{" "}
                  in Imports first.
                </li>
              ))}
            </ul>
          ) : null}
        </div>
      ) : null}

      {requiresReload ? (
        <div
          className="mt-4 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
          role="alert"
        >
          <p>
            The latest values could not be reloaded. Further saves are disabled until this
            transaction reloads.
          </p>
          <button
            className="mt-2 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={busy}
            onClick={() => void reloadCurrentDetail()}
            type="button"
          >
            Reload transaction
          </button>
        </div>
      ) : null}

      {!transaction.category_confirmed && detail.suggested_category ? (
        <section
          aria-labelledby="suggested-category-title"
          className="mt-4 rounded-2xl border border-suggestion-line bg-suggestion-soft p-4"
        >
          <h3 className="text-sm font-bold text-suggestion-ink" id="suggested-category-title">
            Suggested category, not yet confirmed
          </h3>
          <p className="mt-1 text-sm leading-6 text-suggestion-ink">
            {detail.suggested_category.id === transaction.category.id
              ? `“${detail.suggested_category.display_name}” is suggested${suggestedCategoryNote}. Confirm it or choose another category.`
              : `“${detail.suggested_category.display_name}” is suggested${suggestedCategoryNote}, while this transaction is categorised as “${transaction.category.display_name}”. Use the suggestion, confirm the current category, or choose another.`}
          </p>
          <div className="mt-3 flex flex-wrap gap-2">
            {detail.suggested_category.id !== transaction.category.id ? (
              <button
                className="rounded-full border border-suggestion-line bg-surface px-3 py-1.5 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                disabled={busy || classificationDisabled || requiresReload}
                onClick={stageSuggestedCategory}
                type="button"
              >
                Use suggestion
              </button>
            ) : null}
            <button
              className="rounded-full border border-suggestion-line bg-surface px-3 py-1.5 text-xs font-bold text-suggestion-ink disabled:opacity-60"
              disabled={busy || classificationDisabled || requiresReload}
              onClick={() => void confirmCurrentCategory()}
              type="button"
            >
              Confirm current
            </button>
            <button
              className="rounded-full border border-line bg-surface px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
              disabled={busy || classificationDisabled || requiresReload}
              onClick={focusCategoryPicker}
              type="button"
            >
              Change
            </button>
          </div>
        </section>
      ) : null}

      <fieldset
        className="mt-6 rounded-2xl border border-line p-4"
        disabled={busy || classificationDisabled || requiresReload}
      >
        <legend className="px-2 text-sm font-bold text-ink">Classification</legend>
        {classificationDisabled ? (
          <p
            className="mb-3 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
            role="alert"
          >
            Categories or tags did not load, so classification choices may be incomplete. Refresh
            the page before editing.
          </p>
        ) : null}
        <div className="grid gap-4 lg:grid-cols-2">
          <div>
            <label className="text-sm font-semibold text-ink" htmlFor="detail-category">
              Category
              <select
                className="mt-1 w-full rounded-xl border border-line bg-page px-3 py-2 text-sm text-ink"
                id="detail-category"
                onChange={(event) => setCategoryId(event.target.value)}
                value={categoryId}
              >
                {activeCategories.map((category) => (
                  <option key={category.id} value={category.id}>
                    {formatCategoryLabel(category)}
                  </option>
                ))}
              </select>
            </label>
            {transaction.category_confirmed &&
            detail.suggested_category &&
            detail.suggested_category.id !== categoryId &&
            transaction.category.kind === "Uncategorised" ? (
              <button
                className="mt-2 inline-flex items-center rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1.5 text-xs font-semibold text-suggestion-ink"
                onClick={stageSuggestedCategory}
                type="button"
              >
                Suggested: {detail.suggested_category.display_name}
                {suggestedCategoryEvidence ? ` · ${suggestedCategoryEvidence}` : ""}
              </button>
            ) : null}
            <CreateCategoryForm
              defaultKind={transaction.direction === "in" ? "Income" : "Expense"}
              disabled={busy || classificationDisabled || requiresReload}
              labelContext={
                transaction.description.trim() === "" ? "this transaction" : transaction.description
              }
              onBusyChange={setBusy}
              onCreated={handleCategoryCreated}
              onError={(text) => setMessage({ tone: "error", text })}
            />
          </div>

          <div>
            <p className="text-sm font-semibold text-ink">Assigned tags</p>
            <div className="mt-1 flex flex-wrap gap-2">
              {transaction.merchant_tags.length === 0 ? (
                <span className="text-sm text-muted">No tags assigned.</span>
              ) : null}
              {sortByDisplayName(transaction.merchant_tags).map((tag) => {
                const markedForRemoval = removeIds.includes(tag.id);
                return (
                  <span
                    className={
                      markedForRemoval
                        ? "rounded-full border border-warning-line bg-warning-soft px-3 py-1 text-xs font-semibold text-warning-ink line-through"
                        : "rounded-full border border-line bg-page px-3 py-1 text-xs font-semibold text-ink"
                    }
                    key={tag.id}
                  >
                    {tag.display_name}
                    {tag.is_archived ? " (archived)" : ""}
                    <button
                      aria-label={
                        markedForRemoval
                          ? `Keep tag ${tag.display_name}`
                          : `Remove tag ${tag.display_name}`
                      }
                      className="ml-2 underline underline-offset-2"
                      onClick={() =>
                        setRemoveIds((current) =>
                          markedForRemoval
                            ? current.filter((id) => id !== tag.id)
                            : [...current, tag.id],
                        )
                      }
                      type="button"
                    >
                      {markedForRemoval ? "Undo" : "Remove"}
                    </button>
                  </span>
                );
              })}
            </div>
            {removableIds.size === 0 && transaction.merchant_tags.length > 0 ? (
              <p className="mt-1 text-xs text-muted">
                All currently assigned tags are marked for removal.
              </p>
            ) : null}
          </div>
        </div>

        <div className="mt-4">
          <p className="text-sm font-semibold text-ink">Add active tags</p>
          <div className="mt-2 flex max-h-40 flex-wrap gap-2 overflow-y-auto">
            {activeAddOptions.length === 0 ? (
              <span className="text-sm text-muted">
                No more active tags are available. Create or restore tags in{" "}
                <Link className="underline underline-offset-4" href="/settings">
                  Settings
                </Link>
                .
              </span>
            ) : null}
            {activeAddOptions.map((tag) => (
              <button
                className="rounded-full border border-line px-3 py-1 text-xs font-semibold text-ink"
                key={tag.id}
                onClick={() => setAddIds((current) => [...current, tag.id])}
                type="button"
              >
                Add {tagLabel(tag)}
              </button>
            ))}
          </div>
          {addIds.length > 0 ? (
            <div className="mt-2 flex flex-wrap items-center gap-2 text-xs text-muted">
              <span>Pending additions:</span>
              {addIds.map((id) => {
                const tag = tagList.find((candidate) => candidate.id === id);
                return (
                  <span
                    className="rounded-full border border-accent-soft-line bg-accent-soft px-2 py-1 font-semibold text-accent-soft-ink"
                    key={id}
                  >
                    {tag?.display_name ?? id}
                    <button
                      aria-label={`Remove pending tag ${tag?.display_name ?? id}`}
                      className="ml-2 underline underline-offset-2 disabled:opacity-60"
                      disabled={busy || classificationDisabled || requiresReload}
                      onClick={() =>
                        setAddIds((current) => current.filter((candidate) => candidate !== id))
                      }
                      type="button"
                    >
                      Remove
                    </button>
                  </span>
                );
              })}
            </div>
          ) : null}
          <CreateTagForm
            disabled={busy || classificationDisabled || requiresReload}
            labelContext={
              transaction.description.trim() === "" ? "this transaction" : transaction.description
            }
            onBusyChange={setBusy}
            onCreated={handleTagCreated}
            onError={(text) => setMessage({ tone: "error", text })}
          />
        </div>

        <div className="mt-4 flex flex-wrap gap-2">
          <button
            className="finance-primary rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
            disabled={busy || requiresReload}
            onClick={() => void saveSelectedChanges()}
            type="button"
          >
            Save classification
          </button>
          <button
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            disabled={busy || requiresReload}
            onClick={() => {
              setCategoryId(transaction.category.id);
              setAddIds([]);
              setRemoveIds([]);
            }}
            type="button"
          >
            Reset selection
          </button>
        </div>
      </fieldset>

      <section aria-labelledby="suggestions-title" className="mt-6">
        <h3 className="text-sm font-bold text-ink" id="suggestions-title">
          Suggested tags
        </h3>
        <p className="mt-1 text-sm text-muted">
          Suggestions come from your aliases, history, and active tags for this description. Nothing
          is applied until you accept it.
        </p>
        <div className="mt-2 flex flex-wrap gap-2">
          {detail.suggested_tags.length === 0 ? (
            <span className="text-sm text-muted">No suggestions for this description.</span>
          ) : null}
          {detail.suggested_tags
            .filter((tag) => !tag.is_archived)
            .map((tag) => {
              const evidence = suggestionEvidenceLabel(suggestedTagEvidence[tag.id]);
              return (
                <span className="inline-flex max-w-full flex-col items-start gap-0.5" key={tag.id}>
                  <button
                    className="rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                    disabled={busy || classificationDisabled || requiresReload}
                    onClick={() => void acceptSuggestion(tag.id)}
                    type="button"
                  >
                    Suggested: {tag.display_name} — add
                  </button>
                  {evidence ? (
                    <span className="text-[10px] leading-4 font-medium text-muted">{evidence}</span>
                  ) : null}
                </span>
              );
            })}
        </div>
        {detail.has_more_suggestions ? (
          <p className="mt-2 text-xs text-muted">
            More suggestions exist; assigning or removing a tag refreshes this list.
          </p>
        ) : null}
      </section>

      <section aria-labelledby="visibility-title" className="mt-6">
        <h3 className="text-sm font-bold text-ink" id="visibility-title">
          Visibility
        </h3>
        <p className="mt-1 text-sm text-muted">
          Hiding keeps the record and duplicate protection. Restoring clears only your individual
          flag. The statement layer stays authoritative.
        </p>
        {transaction.statement_import.is_hidden ? (
          <p className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink">
            This statement is hidden. Restore{" "}
            <Link
              className="underline underline-offset-4"
              href={`/imports/${transaction.statement_import.id}`}
            >
              {transaction.statement_import.statement_label}
            </Link>{" "}
            in Imports before restoring this transaction individually.
          </p>
        ) : null}
        {confirmVisibility ? (
          <div className="mt-3 rounded-2xl border border-line bg-elevated p-3">
            <p className="text-sm font-semibold text-ink">
              {transaction.is_hidden_by_user
                ? "Restore this transaction?"
                : "Hide this transaction?"}
            </p>
            <p className="mt-1 text-sm text-muted">
              {transaction.is_hidden_by_user
                ? "Only your individual hide flag is cleared. The parent statement and other transactions are unchanged."
                : "The record, amount and duplicate identity stay; it leaves the default visible list."}
            </p>
            <div className="mt-2 flex flex-wrap gap-2">
              <button
                className="rounded-full border border-line bg-surface px-4 py-2 text-sm font-bold text-ink"
                disabled={busy || requiresReload}
                onClick={() => void toggleHidden()}
                type="button"
              >
                {transaction.is_hidden_by_user ? "Restore transaction" : "Hide transaction"}
              </button>
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
                onClick={() => setConfirmVisibility(false)}
                type="button"
              >
                Cancel
              </button>
            </div>
          </div>
        ) : (
          <button
            className="mt-3 rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
            disabled={
              busy ||
              requiresReload ||
              (transaction.statement_import.is_hidden && transaction.is_hidden_by_user)
            }
            onClick={() => setConfirmVisibility(true)}
            type="button"
          >
            {transaction.is_hidden_by_user ? "Restore transaction…" : "Hide transaction…"}
          </button>
        )}
      </section>
    </section>
  );
}
