"use client";

import { useState } from "react";

import { saveTransactionAction } from "@/lib/server/transaction-actions";
import type {
  Category,
  MerchantTag,
  TransactionCategoryRef,
  TransactionRow,
  TransactionTagRef,
} from "@/lib/server/backend-client";

import { formatCategoryLabel } from "@/lib/category-label";
import { sortByDisplayName } from "@/lib/display-order";
import { suggestionEvidenceLabel, type SuggestionEvidence } from "@/lib/suggestion-evidence";

import { CreateCategoryForm, CreateTagForm } from "./classification-create-forms";

export type TransactionRowSuggestions = {
  tags: TransactionTagRef[];
  category: TransactionCategoryRef | null;
  hasMore: boolean;
  tagEvidence?: Record<string, SuggestionEvidence>;
  categoryEvidence?: SuggestionEvidence | null;
};

type TransactionInlineEditorProps = {
  row: TransactionRow;
  categories: Category[];
  tags: MerchantTag[];
  classificationDisabled?: boolean;
  /** Another row action is in flight; keep this draft inert until it settles. */
  actionsDisabled?: boolean;
  /** Tells the list that this editor has a save or suggestion in flight. */
  onBusyChange?: (busy: boolean) => void;
  /**
   * Suggestions for this row: null while they load, empty lists when there
   * are none. They stay proposals until the user accepts one.
   */
  suggestions?: TransactionRowSuggestions | null;
  onCategoryCreated?: (category: Category) => void;
  onTagCreated?: (tag: MerchantTag) => void;
  onSaved: (transaction: TransactionRow, closeEditor?: boolean) => void;
  onStale: (message: string) => void;
};

export default function TransactionInlineEditor({
  row,
  categories,
  tags,
  classificationDisabled = false,
  actionsDisabled = false,
  onBusyChange,
  suggestions = null,
  onCategoryCreated,
  onTagCreated,
  onSaved,
  onStale,
}: TransactionInlineEditorProps) {
  const [categoryId, setCategoryId] = useState(row.category.id);
  const [addIds, setAddIds] = useState<string[]>([]);
  const [removeIds, setRemoveIds] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [acceptingId, setAcceptingId] = useState<string | null>(null);
  // The draft belongs to the row version it was opened from. A background
  // refresh must never pair this draft's category with a newer row version.
  const [base, setBase] = useState({
    version: row.version,
    categoryId: row.category.id,
  });
  const draftIsStale = row.version !== base.version;
  const controlsDisabled =
    busy || acceptingId !== null || draftIsStale || classificationDisabled || actionsDisabled;

  const assignable = sortByDisplayName(
    categories.filter((category) => !category.is_archived || category.id === row.category.id),
  );
  const assignedIds = new Set(row.merchant_tags.map((tag) => tag.id));
  // Selected additions stay in the option list so the multi-select keeps
  // showing them and the user can deselect them before saving.
  const addOptions = sortByDisplayName(
    tags.filter((tag) => !tag.is_archived && !assignedIds.has(tag.id)),
  );
  const visibleSuggestions = (suggestions?.tags ?? [])
    .filter(
      (suggestion) =>
        !suggestion.is_archived &&
        !assignedIds.has(suggestion.id) &&
        !addIds.includes(suggestion.id),
    )
    .slice(0, 8);
  const suggestedCategory = suggestions?.category ?? null;
  const suggestedCategoryEvidence = suggestionEvidenceLabel(suggestions?.categoryEvidence);
  const suggestedTagEvidence = suggestions?.tagEvidence ?? {};
  // Mirror the detail rule: offer a category only while the row is
  // unconfirmed or still Uncategorised, and only when the suggestion is an
  // active category that differs from the current selection.
  const categorySuggestion =
    suggestedCategory &&
    !suggestedCategory.is_archived &&
    (!row.category_confirmed || row.category.kind === "Uncategorised") &&
    suggestedCategory.id !== categoryId &&
    assignable.some((category) => category.id === suggestedCategory.id)
      ? suggestedCategory
      : null;

  function stageSuggestedCategory() {
    if (!categorySuggestion) {
      return;
    }
    setCategoryId(categorySuggestion.id);
    setMessage(
      `Suggested category “${categorySuggestion.display_name}” selected. Save inline changes to apply it.`,
    );
  }

  const draftHasChanges =
    categoryId !== base.categoryId || addIds.length > 0 || removeIds.length > 0;

  function handleTagCreated(tag: MerchantTag) {
    onTagCreated?.(tag);
    setAddIds((current) => (current.includes(tag.id) ? current : [...current, tag.id]));
    setMessage(`Tag “${tag.display_name}” created and added. Save inline changes to apply it.`);
  }

  function handleCategoryCreated(category: Category) {
    onCategoryCreated?.(category);
    setCategoryId(category.id);
    setMessage(
      `Category “${category.display_name}” created and selected. Save inline changes to apply it.`,
    );
  }

  function handleCreateBusy(creating: boolean) {
    setBusy(creating);
    onBusyChange?.(creating);
  }

  function clearDraft() {
    if (controlsDisabled) {
      return;
    }
    setCategoryId(base.categoryId);
    setAddIds([]);
    setRemoveIds([]);
    setMessage("Inline changes cleared.");
  }

  async function acceptSuggestion(tag: TransactionTagRef) {
    if (controlsDisabled || acceptingId !== null) {
      return;
    }
    setAcceptingId(tag.id);
    onBusyChange?.(true);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: base.version,
        changes: { add_tag_ids: [tag.id] },
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          onStale(
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed while you were editing. The editor was closed; reopen it after the list refreshes.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          onStale(
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The suggested-tag save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage(result.message);
        return;
      }
      setBase({
        version: result.value.transaction.version,
        categoryId: result.value.transaction.category.id,
      });
      setAddIds([]);
      setMessage(`Suggested tag “${tag.display_name}” added.`);
      onSaved(result.value.transaction);
    } catch {
      onStale(
        "The suggested-tag save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setAcceptingId(null);
      onBusyChange?.(false);
    }
  }

  async function save() {
    if (actionsDisabled) {
      setMessage(
        "Another change is still being saved. Wait for it to finish, then save this edit.",
      );
      return;
    }
    if (classificationDisabled) {
      setMessage("Classification options are unavailable until the page inventory is reloaded.");
      return;
    }
    if (draftIsStale) {
      setMessage(
        "This transaction changed while you were editing. Reopen the inline editor to review the latest values before saving.",
      );
      return;
    }
    const changes: {
      category_id?: string;
      add_tag_ids?: string[];
      remove_tag_ids?: string[];
    } = {};
    if (categoryId !== base.categoryId) {
      changes.category_id = categoryId;
    }
    if (addIds.length > 0) {
      changes.add_tag_ids = addIds;
    }
    if (removeIds.length > 0) {
      changes.remove_tag_ids = removeIds;
    }
    if (Object.keys(changes).length === 0) {
      setMessage("No inline changes are selected.");
      return;
    }

    setBusy(true);
    onBusyChange?.(true);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: base.version,
        changes,
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          onStale(
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed while you were editing. The editor was closed; reopen it after the list refreshes.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          onStale(
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The inline save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage(result.message);
        return;
      }
      setBase({
        version: result.value.transaction.version,
        categoryId: result.value.transaction.category.id,
      });
      setMessage("Inline change saved.");
      setAddIds([]);
      setRemoveIds([]);
      onSaved(result.value.transaction, true);
    } catch {
      onStale(
        "The inline save outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setBusy(false);
      onBusyChange?.(false);
    }
  }

  async function confirmCategory() {
    if (classificationDisabled || actionsDisabled || draftIsStale || row.category_confirmed) {
      return;
    }
    setBusy(true);
    onBusyChange?.(true);
    setMessage(null);
    try {
      const result = await saveTransactionAction({
        id: row.id,
        expected_version: row.version,
        changes: { confirm_category: true },
      });
      if (!result.ok) {
        if (result.kind === "version_conflict" || result.kind === "not_found") {
          onStale(
            result.kind === "not_found"
              ? "That transaction no longer exists in your workspace. The list refresh was requested."
              : "This transaction changed while you were editing. The editor was closed; reopen it after the list refreshes.",
          );
          return;
        }
        if (result.kind === "unavailable" || result.kind === "unauthorized") {
          onStale(
            result.kind === "unauthorized"
              ? "Your session expired. Sign in again before retrying."
              : "The confirmation outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
          );
          return;
        }
        setMessage(result.message);
        return;
      }
      setBase({
        version: result.value.transaction.version,
        categoryId: result.value.transaction.category.id,
      });
      setMessage("Category confirmed.");
      onSaved(result.value.transaction);
    } catch {
      onStale(
        "The confirmation outcome is uncertain. The list refresh was requested; check the saved value before retrying.",
      );
    } finally {
      setBusy(false);
      onBusyChange?.(false);
    }
  }

  return (
    <div className="mt-3 rounded-xl border border-line bg-surface p-3">
      <div className="grid gap-3 sm:grid-cols-2">
        <div className="flex flex-col gap-3">
          <label className="text-xs font-semibold text-ink">
            Add tags inline for {row.description || "this transaction"}
            <select
              className="mt-1 h-20 w-full rounded-lg border border-line bg-page px-2 py-1.5 text-sm text-ink"
              disabled={controlsDisabled}
              multiple
              onChange={(event) =>
                setAddIds(Array.from(event.target.selectedOptions, (option) => option.value))
              }
              value={addIds}
            >
              {addOptions.map((tag) => (
                <option key={tag.id} value={tag.id}>
                  {tag.display_name}
                </option>
              ))}
            </select>
          </label>
          {suggestions !== null ? (
            <section aria-labelledby={`inline-suggestions-${row.id}`}>
              <h4
                className="text-xs font-semibold text-suggestion-ink"
                id={`inline-suggestions-${row.id}`}
              >
                Suggested tags for {row.description || "this transaction"}
              </h4>
              <p className="mt-1 text-xs leading-5 text-muted">
                Suggestions come from your aliases, history, and active tags for this description.
                Nothing is applied until you accept it.
              </p>
              {suggestions.tags.length === 0 ? (
                <p className="mt-1 text-xs text-muted">No suggestions for this description.</p>
              ) : visibleSuggestions.length === 0 ? (
                <p className="mt-1 text-xs text-muted">
                  Every suggested tag is already assigned or selected.
                </p>
              ) : (
                <div className="mt-1 flex flex-wrap items-start gap-2">
                  {visibleSuggestions.map((suggestion) => {
                    const evidence = suggestionEvidenceLabel(suggestedTagEvidence[suggestion.id]);
                    return (
                      <span
                        className="inline-flex max-w-full flex-col items-start gap-0.5"
                        key={suggestion.id}
                      >
                        <button
                          aria-label={`Add suggested tag ${suggestion.display_name}`}
                          className="inline-suggestion-chip rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                          disabled={controlsDisabled || acceptingId !== null}
                          onClick={() => void acceptSuggestion(suggestion)}
                          type="button"
                        >
                          {acceptingId === suggestion.id
                            ? "Adding…"
                            : `Suggested: ${suggestion.display_name}`}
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
              )}
              {suggestions.hasMore ? (
                <p className="mt-1 text-xs text-muted">
                  More suggestions exist; assigning or removing a tag refreshes this list.
                </p>
              ) : null}
            </section>
          ) : null}
          {row.merchant_tags.length > 0 ? (
            <fieldset disabled={controlsDisabled}>
              <legend className="text-xs font-semibold text-ink">
                Remove assigned tags inline
              </legend>
              <div className="mt-1 flex flex-wrap gap-2">
                {sortByDisplayName(row.merchant_tags).map((tag) => {
                  const marked = removeIds.includes(tag.id);
                  return (
                    <label className="flex items-center gap-1 text-xs text-ink" key={tag.id}>
                      <input
                        checked={marked}
                        onChange={() =>
                          setRemoveIds((current) =>
                            marked ? current.filter((id) => id !== tag.id) : [...current, tag.id],
                          )
                        }
                        type="checkbox"
                      />
                      {tag.display_name}
                      {tag.is_archived ? " (archived)" : ""}
                    </label>
                  );
                })}
              </div>
            </fieldset>
          ) : null}
          <CreateTagForm
            disabled={controlsDisabled}
            labelContext={row.description || "this transaction"}
            onBusyChange={handleCreateBusy}
            onCreated={handleTagCreated}
            onError={setMessage}
          />
        </div>
        <div className="flex flex-col gap-3">
          <label className="text-xs font-semibold text-ink">
            Inline category for {row.description || "this transaction"}
            <select
              className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1.5 text-sm text-ink"
              disabled={controlsDisabled}
              onChange={(event) => setCategoryId(event.target.value)}
              value={categoryId}
            >
              {assignable.map((category) => (
                <option key={category.id} value={category.id}>
                  {formatCategoryLabel(category)}
                </option>
              ))}
            </select>
            {!row.category_confirmed &&
            row.category.kind !== "Uncategorised" &&
            categoryId === row.category.id ? (
              <button
                className="mt-2 rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1.5 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                disabled={controlsDisabled}
                onClick={() => void confirmCategory()}
                type="button"
              >
                Confirm category
              </button>
            ) : null}
          </label>
          {categorySuggestion ? (
            <section aria-labelledby={`inline-category-suggestion-${row.id}`}>
              <h4
                className="text-xs font-semibold text-suggestion-ink"
                id={`inline-category-suggestion-${row.id}`}
              >
                Suggested classification for {row.description || "this transaction"}
              </h4>
              <p className="mt-1 text-xs leading-5 text-muted">
                {suggestedCategoryEvidence
                  ? `“${categorySuggestion.display_name}” is suggested (${suggestedCategoryEvidence}). Nothing is applied until you save the inline change.`
                  : `“${categorySuggestion.display_name}” comes from your aliases or history. Nothing is applied until you save the inline change.`}
              </p>
              <div className="mt-1 flex flex-wrap items-start gap-2">
                <span className="inline-flex max-w-full flex-col items-start gap-0.5">
                  <button
                    aria-label={`Use suggested category ${categorySuggestion.display_name}`}
                    className="inline-suggestion-chip rounded-full border border-suggestion-line bg-suggestion-soft px-3 py-1 text-xs font-bold text-suggestion-ink disabled:opacity-60"
                    disabled={controlsDisabled}
                    onClick={stageSuggestedCategory}
                    type="button"
                  >
                    Suggested: {formatCategoryLabel(categorySuggestion)}
                  </button>
                  {suggestedCategoryEvidence ? (
                    <span className="text-[10px] leading-4 font-medium text-muted">
                      {suggestedCategoryEvidence}
                    </span>
                  ) : null}
                </span>
              </div>
            </section>
          ) : null}
          <CreateCategoryForm
            defaultKind={row.direction === "in" ? "Income" : "Expense"}
            disabled={controlsDisabled}
            labelContext={row.description || "this transaction"}
            onBusyChange={handleCreateBusy}
            onCreated={handleCategoryCreated}
            onError={setMessage}
          />
        </div>
      </div>
      {classificationDisabled ? (
        <p
          className="mt-2 rounded-lg border border-warning-line bg-warning-soft p-2 text-xs font-semibold text-warning-ink"
          role="alert"
        >
          Categories or tags did not load, so this editor is disabled. Use Retry inventory before
          editing.
        </p>
      ) : null}
      {draftIsStale ? (
        <p
          className="mt-2 rounded-lg border border-warning-line bg-warning-soft p-2 text-xs font-semibold text-warning-ink"
          role="alert"
        >
          This transaction changed elsewhere while you were editing. Close and reopen the inline
          editor to review the latest values before saving.
        </p>
      ) : null}
      <div className="mt-2 flex flex-wrap items-center gap-2">
        {message ? (
          <span className="text-xs font-semibold text-muted" role="status">
            {message}
          </span>
        ) : null}
        <button
          className="ml-auto rounded-full border border-line bg-page px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
          disabled={controlsDisabled || !draftHasChanges}
          onClick={clearDraft}
          type="button"
        >
          Clear inline changes
        </button>
        <button
          className="rounded-full border border-line bg-page px-3 py-1.5 text-xs font-bold text-ink disabled:opacity-60"
          disabled={controlsDisabled}
          onClick={() => void save()}
          type="button"
        >
          Save inline changes
        </button>
      </div>
    </div>
  );
}
