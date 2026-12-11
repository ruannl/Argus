"use client";

import { Fragment, useState } from "react";

import { sortByDisplayName } from "@/lib/display-order";
import { formatMoney } from "@/lib/money-format";
import type {
  Category,
  CategoryBudgetImpact,
  CategoryKind,
  UserCategoryKind,
} from "@/lib/server/backend-client";
import {
  archiveCategoryAction,
  createCategoryAction,
  deleteCategoryAction,
  getCategoryBudgetImpactAction,
  restoreCategoryAction,
  updateCategoryAction,
} from "@/lib/server/finance-actions";
import type { FinanceActionResult } from "@/lib/server/finance-actions";

import { publishCategoryMutationNotice } from "./category-mutation-notice";
import {
  BUTTON_CLASS,
  COMPACT_BUTTON_CLASS,
  COMPACT_ROW_CLASS,
  COMPACT_TABLE_CLASS,
  COMPACT_TD_CLASS,
  COMPACT_TH_CLASS,
  EDITOR_ROW_CLASS,
  EMPTY_STATE_CLASS,
  FIELD_CLASS,
  FILTER_LABEL_CLASS,
  LABEL_CLASS,
  PRIMARY_BUTTON_CLASS,
  STATUS_PILL_CLASS,
  STATUS_TD_CLASS,
  STATUS_TH_CLASS,
  TABLE_WRAPPER_CLASS,
} from "./settings-ui";
import { SettingsTablePager, useTablePage } from "./settings-table";
import StatusIcon from "./status-icon";

const USER_KINDS: UserCategoryKind[] = ["Expense", "Income", "Transfer", "Excluded"];

const KIND_CLASS: Record<CategoryKind, string> = {
  Expense: "bg-warning-soft text-warning-text",
  Income: "bg-success-soft text-success-ink",
  Transfer: "bg-accent-soft text-accent-soft-ink",
  Excluded: "bg-elevated text-muted",
  Uncategorised: "bg-accent-soft text-accent-soft-ink",
};

type ImpactState = "idle" | "loading" | "loaded" | "error";

function CategoryRow({
  category,
  locked,
  onResult,
}: {
  category: Category;
  locked: boolean;
  onResult: (result: FinanceActionResult, categoryId: string, categoryName: string) => void;
}) {
  const initialKind: UserCategoryKind =
    category.kind === "Uncategorised" ? "Expense" : category.kind;
  const [editing, setEditing] = useState(false);
  const [selectedKind, setSelectedKind] = useState<UserCategoryKind>(initialKind);
  const [deleteOpen, setDeleteOpen] = useState(false);
  const [impact, setImpact] = useState<CategoryBudgetImpact | null>(null);
  const [impactState, setImpactState] = useState<ImpactState>("idle");
  const [impactError, setImpactError] = useState<string | null>(null);
  const kindChanged = selectedKind !== category.kind;
  const leavingExpense = category.kind === "Expense" && selectedKind !== "Expense";
  const nameId = `category-name-${category.id}`;
  const kindId = `category-kind-${category.id}`;
  const confirmId = `category-confirm-${category.id}`;
  const editorId = `category-editor-${category.id}`;

  /** A rejected browser-to-server action reply may still have committed. */
  async function runCategoryAction(
    action: (formData: FormData) => Promise<FinanceActionResult>,
    formData: FormData,
  ): Promise<FinanceActionResult> {
    try {
      return await action(formData);
    } catch {
      return {
        ok: false,
        errorKind: "unknown_outcome",
        message:
          "We could not confirm whether that change was saved. Reload the current values before trying again.",
      };
    }
  }

  async function loadImpact() {
    setImpactState("loading");
    setImpactError(null);
    let result: FinanceActionResult<CategoryBudgetImpact> | undefined;
    try {
      result = await getCategoryBudgetImpactAction(category.id);
    } catch {
      result = {
        ok: false,
        errorKind: "unavailable",
        message: "The saved plan amount could not be loaded.",
      };
    }
    if (result?.ok && result.value) {
      setImpact(result.value);
      setImpactState("loaded");
      return;
    }

    setImpact(null);
    setImpactState("error");
    setImpactError(result?.message ?? "The saved plan amount could not be loaded.");
  }

  function clearImpact() {
    setImpact(null);
    setImpactState("idle");
    setImpactError(null);
  }

  function handleKindChange(next: UserCategoryKind) {
    setSelectedKind(next);
    clearImpact();
    if (category.kind === "Expense" && next !== "Expense") {
      void loadImpact();
    }
  }

  function reportResult(result: FinanceActionResult) {
    onResult(result, category.id, category.display_name);
  }

  async function submitCategory(formData: FormData) {
    const result = await runCategoryAction(updateCategoryAction, formData);
    if (
      !result.ok &&
      (result.errorKind === "budget_impact_changed" ||
        result.errorKind === "budget_impact_confirmation_required")
    ) {
      clearImpact();
      void loadImpact();
    }
    reportResult(result);
  }

  async function submitDelete(formData: FormData) {
    const result = await runCategoryAction(deleteCategoryAction, formData);
    if (
      !result.ok &&
      (result.errorKind === "budget_impact_changed" ||
        result.errorKind === "budget_impact_confirmation_required")
    ) {
      clearImpact();
      void loadImpact();
    }
    reportResult(result);
  }

  function impactNotice() {
    if (impactState === "loading") {
      return (
        <p
          aria-live="polite"
          className="mt-3 rounded-2xl border border-warning-line bg-warning-soft px-4 py-3 text-sm text-warning-ink"
        >
          Loading the current planned amount…
        </p>
      );
    }
    if (impactState === "error") {
      return (
        <div className="mt-3 rounded-2xl border border-warning-line bg-warning-soft px-4 py-3 text-sm leading-6 text-warning-ink">
          <p>{impactError}</p>
          <button
            className={`${BUTTON_CLASS} mt-2`}
            onClick={() => void loadImpact()}
            type="button"
          >
            Refresh amount
          </button>
        </div>
      );
    }
    if (impactState !== "loaded" || impact === null) {
      return null;
    }

    return (
      <div className="mt-3 rounded-2xl border border-warning-line bg-warning-soft px-4 py-3 text-sm leading-6 text-warning-ink">
        {impact.planned_amount ? (
          <p>
            The current planned amount is <strong>{formatMoney(impact.planned_amount)}</strong>. It
            will be removed with this category change and cannot be restored automatically.
          </p>
        ) : (
          <p>No planned amount is saved for this category.</p>
        )}
        <button className={`${BUTTON_CLASS} mt-2`} onClick={() => void loadImpact()} type="button">
          Refresh amount
        </button>
      </div>
    );
  }

  const lockedNotice = locked ? (
    <div
      className="mt-3 rounded-2xl border border-warning-line bg-warning-soft px-4 py-3 text-sm leading-6 text-warning-ink"
      role="alert"
    >
      <p>
        We could not confirm whether the last category change was saved. No further change is
        allowed until the current category and plan are read again.
      </p>
      <a className={`${BUTTON_CLASS} mt-2 inline-flex`} href="/settings?tab=categories">
        Reload settings
      </a>
    </div>
  ) : null;

  return (
    <Fragment>
      <tr className={COMPACT_ROW_CLASS}>
        <td data-label="Status" className={STATUS_TD_CLASS}>
          <StatusIcon active={!category.is_archived} />
        </td>
        <td data-label="Category" className={COMPACT_TD_CLASS}>
          <p className="text-xs font-semibold text-ink">{category.display_name}</p>
        </td>
        <td data-label="Kind" className={COMPACT_TD_CLASS}>
          <span className={`${STATUS_PILL_CLASS} ${KIND_CLASS[category.kind]}`}>
            {category.kind}
          </span>
        </td>
        <td
          data-label="Transactions"
          className={`${COMPACT_TD_CLASS} text-xs text-muted tabular-nums`}
        >
          {category.transaction_count}{" "}
          {category.transaction_count === 1 ? "transaction" : "transactions"}
        </td>
        <td data-label="Actions" className={COMPACT_TD_CLASS}>
          <div className="flex flex-wrap justify-end gap-1.5">
            <button
              aria-controls={editorId}
              aria-expanded={editing}
              aria-label={`${editing ? "Close" : "Edit"} ${category.display_name}`}
              className={COMPACT_BUTTON_CLASS}
              onClick={() => setEditing((current) => !current)}
              type="button"
            >
              {editing ? "Close" : "Edit"}
            </button>
            <form
              action={async (formData) => {
                reportResult(
                  await runCategoryAction(
                    category.is_archived ? restoreCategoryAction : archiveCategoryAction,
                    formData,
                  ),
                );
              }}
            >
              <input name="id" type="hidden" value={category.id} />
              <button
                aria-label={`${category.is_archived ? "Restore" : "Archive"} ${category.display_name}`}
                className={COMPACT_BUTTON_CLASS}
                disabled={locked}
                type="submit"
              >
                {category.is_archived ? "Restore" : "Archive"}
              </button>
            </form>
          </div>
          {locked ? (
            <p className="mt-2 text-xs leading-5 text-warning-ink" role="alert">
              The last change is unconfirmed. Reload settings before any retry.
            </p>
          ) : null}
        </td>
      </tr>

      <tr className={EDITOR_ROW_CLASS} hidden={!editing} id={editorId}>
        <td className="px-4 py-4" colSpan={5}>
          {lockedNotice}
          <form action={submitCategory}>
            <div className="grid gap-4 sm:grid-cols-2">
              <div>
                <label className={LABEL_CLASS} htmlFor={nameId}>
                  Rename {category.display_name}
                </label>
                <input
                  className={FIELD_CLASS}
                  defaultValue={category.display_name}
                  id={nameId}
                  name="display_name"
                  required
                />
              </div>
              <div>
                <label className={LABEL_CLASS} htmlFor={kindId}>
                  Kind for {category.display_name}
                </label>
                <select
                  className={FIELD_CLASS}
                  id={kindId}
                  name="kind"
                  onChange={(event) => handleKindChange(event.target.value as UserCategoryKind)}
                  value={selectedKind}
                >
                  {USER_KINDS.map((kind) => (
                    <option key={kind} value={kind}>
                      {kind}
                    </option>
                  ))}
                </select>
              </div>
            </div>

            {kindChanged ? (
              <div className="mt-4 rounded-2xl border border-warning-line bg-warning-soft p-4 text-sm leading-6 text-warning-ink">
                <p className="font-semibold">Changing the kind affects your totals</p>
                <p className="mt-1">
                  Money in, Money out, and Net include or exclude this category&apos;s transactions
                  based on its kind. The transactions themselves are not changed.
                </p>
                <label className="mt-3 flex items-start gap-2 font-semibold" htmlFor={confirmId}>
                  <input
                    className="mt-1"
                    id={confirmId}
                    name="confirm_kind_change"
                    type="checkbox"
                    value="true"
                  />
                  I understand and want to change the kind.
                </label>
              </div>
            ) : null}

            {leavingExpense ? impactNotice() : null}

            <input name="id" type="hidden" value={category.id} />
            <input
              name="budget_impact"
              type="hidden"
              value={leavingExpense && impact ? impact.confirmation : ""}
            />
            <button
              className={`${BUTTON_CLASS} mt-4`}
              disabled={locked || (leavingExpense && impactState !== "loaded")}
              type="submit"
            >
              Save category
            </button>
          </form>

          <details
            className="mt-4 rounded-2xl border border-warning-line bg-warning-soft p-4"
            onToggle={(event) => {
              const open = event.currentTarget.open;
              setDeleteOpen(open);
              if (open) {
                void loadImpact();
              } else {
                clearImpact();
              }
            }}
          >
            <summary className="cursor-pointer text-sm font-bold text-warning-ink">
              Delete category
            </summary>
            <p className="mt-3 text-sm leading-6 text-warning-ink">
              Deleting this category moves {category.transaction_count}{" "}
              {category.transaction_count === 1 ? "transaction" : "transactions"} to Uncategorised.
              No transactions are deleted.
            </p>
            {deleteOpen ? impactNotice() : null}
            <form action={submitDelete} className="mt-3">
              <input name="id" type="hidden" value={category.id} />
              <input name="budget_impact" type="hidden" value={impact ? impact.confirmation : ""} />
              <button
                className={BUTTON_CLASS}
                disabled={locked || impactState !== "loaded"}
                type="submit"
              >
                Confirm delete category
              </button>
            </form>
          </details>
        </td>
      </tr>
    </Fragment>
  );
}

export default function CategoriesSection({
  categories,
  customerId,
}: {
  categories: Category[];
  customerId: string;
}) {
  const system = categories.find((category) => category.is_system);
  const editable = sortByDisplayName(categories.filter((category) => !category.is_system));
  // The unconfirmed-write lock lives here, keyed by category ID, so filtering
  // or paging a row out never discards it. It is cleared only by a fresh
  // Settings read (a reload), which replaces this component's state.
  const [lockedCategoryIds, setLockedCategoryIds] = useState<ReadonlySet<string>>(
    () => new Set<string>(),
  );
  const [query, setQuery] = useState("");
  const [kindFilter, setKindFilter] = useState("all");
  const [statusFilter, setStatusFilter] = useState("all");
  const filtered = editable.filter((category) => {
    const search = query.trim().toLowerCase();
    if (search && !category.display_name.toLowerCase().includes(search)) {
      return false;
    }
    if (kindFilter !== "all" && category.kind !== kindFilter) {
      return false;
    }
    if (statusFilter === "active" && category.is_archived) {
      return false;
    }
    if (statusFilter === "archived" && !category.is_archived) {
      return false;
    }
    return true;
  });
  const table = useTablePage(filtered);

  function handleResult(result: FinanceActionResult, categoryId: string, categoryName: string) {
    if (!result.ok && result.errorKind === "unknown_outcome") {
      setLockedCategoryIds((current) => {
        if (current.has(categoryId)) {
          return current;
        }
        const next = new Set(current);
        next.add(categoryId);
        return next;
      });
    }
    publishCategoryMutationNotice(customerId, {
      ...result,
      message: `${categoryName}: ${result.message}`,
    });
  }

  return (
    <section aria-labelledby="settings-categories-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-categories-title"
      >
        Categories
      </h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">
        The default set is seeded once per workspace. Renames and deletions are kept, and the system
        Uncategorised bucket can never be removed.
      </p>

      {system ? (
        <div className="mt-5 flex flex-wrap items-center justify-between gap-3 rounded-2xl border border-accent-soft-line bg-accent-soft px-4 py-3">
          <div>
            <p className="text-sm font-semibold text-ink">{system.display_name}</p>
            <p className="mt-0.5 text-sm text-muted">
              System bucket — cannot be deleted. {system.transaction_count}{" "}
              {system.transaction_count === 1 ? "transaction" : "transactions"}.
            </p>
          </div>
          <span className={`${STATUS_PILL_CLASS} bg-surface text-accent-soft-ink`}>
            {system.kind}
          </span>
        </div>
      ) : null}

      <form
        action={async (formData) => {
          handleResult(await createCategoryAction(formData), "", "New category");
        }}
        className="finance-unboxed mt-5 flex flex-wrap items-end gap-3"
      >
        <div className="min-w-[12rem] flex-1">
          <label className={LABEL_CLASS} htmlFor="new-category-name">
            Category name
          </label>
          <input
            className={FIELD_CLASS}
            id="new-category-name"
            name="display_name"
            placeholder="e.g. Pet care"
            required
          />
        </div>
        <div className="min-w-[10rem]">
          <label className={LABEL_CLASS} htmlFor="new-category-kind">
            Kind
          </label>
          <select className={FIELD_CLASS} defaultValue="Expense" id="new-category-kind" name="kind">
            {USER_KINDS.map((kind) => (
              <option key={kind} value={kind}>
                {kind}
              </option>
            ))}
          </select>
        </div>
        <button className={PRIMARY_BUTTON_CLASS} type="submit">
          Add category
        </button>
      </form>

      {editable.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No categories yet.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[12rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="categories-search">
                Search categories
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="categories-search"
                onChange={(event) => {
                  setQuery(event.target.value);
                  table.resetPage();
                }}
                placeholder="Filter by category name"
                type="search"
                value={query}
              />
            </div>
            <div>
              <label className={FILTER_LABEL_CLASS} htmlFor="categories-kind-filter">
                Filter by kind
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="categories-kind-filter"
                onChange={(event) => {
                  setKindFilter(event.target.value);
                  table.resetPage();
                }}
                value={kindFilter}
              >
                <option value="all">All kinds</option>
                {USER_KINDS.map((kind) => (
                  <option key={kind} value={kind}>
                    {kind}
                  </option>
                ))}
              </select>
            </div>
            <div>
              <label className={FILTER_LABEL_CLASS} htmlFor="categories-status-filter">
                Filter by status
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="categories-status-filter"
                onChange={(event) => {
                  setStatusFilter(event.target.value);
                  table.resetPage();
                }}
                value={statusFilter}
              >
                <option value="all">All statuses</option>
                <option value="active">Active</option>
                <option value="archived">Archived</option>
              </select>
            </div>
          </div>
          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Categories"
              className={`${COMPACT_TABLE_CLASS} min-w-[44rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={STATUS_TH_CLASS} scope="col">
                    <span className="sr-only">Status</span>
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Category
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Kind
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Transactions
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {table.visible.map((category) => (
                  <CategoryRow
                    category={category}
                    key={category.id}
                    locked={lockedCategoryIds.has(category.id)}
                    onResult={handleResult}
                  />
                ))}
              </tbody>
            </table>
            {table.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">No categories match these filters.</p>
            ) : null}
          </div>
          <SettingsTablePager
            end={table.end}
            label="categories"
            onPage={table.setPage}
            onPageSize={table.setPageSize}
            page={table.page}
            pageCount={table.pageCount}
            pageSize={table.pageSize}
            start={table.start}
            total={filtered.length}
          />
        </>
      )}
    </section>
  );
}
