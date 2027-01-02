"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useMemo, useRef, useState } from "react";

import type {
  BudgetCategoryPlan,
  BudgetComparison,
  BudgetFlow,
  BudgetPlannedRow,
  BudgetReportResponse,
  BudgetRequestErrorKind,
  BudgetSnapshot,
  BudgetUnplannedRow,
  CategoryGroup,
  CategoryGroupSnapshot,
  SalaryCycleBoundary,
} from "@/lib/server/backend-client";
import { readBudgetPlanAction, saveBudgetPlanAction } from "@/lib/server/budget-actions";
import type { BudgetActionResult } from "@/lib/server/budget-actions";
import { formatMoney, isZeroAmount, normalizeAmount } from "@/lib/money-format";
import { reportingHref } from "@/lib/reporting-state";
import type { ReportingState } from "@/lib/reporting-state";

import { transactionHref } from "@/app/home/reporting-links";
import PlanChart from "./plan-chart";

const BUDGETS_PATH = "/budgets";

/**
 * Counts cross the budget wire as canonical decimal strings; compare them as
 * integers so a large count can never be rounded by Number.
 */
function countAtLeast(count: string, minimum: number): boolean {
  return BigInt(count) >= BigInt(minimum);
}

function countEquals(count: string, value: number): boolean {
  return BigInt(count) === BigInt(value);
}

/** Period and drill-down links stay on the Budgets page. */
function budgetsHref(
  state: ReportingState,
  overrides: Partial<ReportingState> = {},
  returnContext: string | null = null,
): string {
  const href = reportingHref(state, overrides, BUDGETS_PATH);
  if (!returnContext) {
    return href;
  }
  const separator = href.includes("?") ? "&" : "?";
  return `${href}${separator}overview_context=${encodeURIComponent(returnContext)}`;
}

type BudgetsSectionProps = {
  state: ReportingState;
  budget: BudgetReportResponse | null;
  categoryGroups?: CategoryGroupSnapshot | null;
  errorKind: BudgetRequestErrorKind | null;
  groupsUnavailable?: boolean;
  starts: SalaryCycleBoundary[];
  startsError: string | null;
  /** Validated navigation-only Overview address context; never a budget filter. */
  returnContext?: string | null;
};

function suggestionLabel(coveredMonths: string): string {
  if (BigInt(coveredMonths) >= BigInt(12)) {
    return "12-month average";
  }
  return BigInt(coveredMonths) === BigInt(1)
    ? "12-month average (based on 1 covered month)"
    : `12-month average (based on ${coveredMonths} covered months)`;
}

function Amount({ value }: { value: string }) {
  return <span className="tabular-nums">{formatMoney(value)}</span>;
}

function budgetErrorMessage(kind: BudgetRequestErrorKind | null): string {
  switch (kind) {
    case "rate_limited":
      return "Too many Budgets requests. Wait a few minutes, then retry. The rest of Overview is not affected.";
    case "invalid_request":
      return "The selected period is not valid for Budgets. Choose a supported period above.";
    case "request_too_large":
      return "That Budgets request was too large.";
    case "not_found":
      return "A selected salary cycle no longer exists. Choose another supported period.";
    case "budget_busy":
      return "The comparison is busy. Retry in a moment.";
    case "unauthorized":
      return "Your session expired. Sign in again.";
    default:
      return "Budget amounts could not be loaded. This is not an empty plan or zero spending.";
  }
}

function PeriodLine({ comparison }: { comparison: BudgetComparison }) {
  const period = comparison.period;
  const flags = [
    period.is_partial ? "Partial period" : null,
    period.is_future ? "Future period" : null,
    period.is_open_salary_cycle ? "Open cycle to date" : null,
    period.extends_beyond_today && !period.is_future ? "Extends beyond today" : null,
  ].filter((flag): flag is string => flag !== null);

  return (
    <p className="mt-1 text-sm text-muted">
      {period.mode === "custom" ? "Custom dates · " : ""}
      <strong className="font-semibold text-ink">{period.matched_period_label}</strong>:{" "}
      {period.start_date} to {period.end_date}
      {flags.length > 0 ? ` · ${flags.join(" · ")}` : ""}
    </p>
  );
}

function netLabel(net: string): string {
  return net.startsWith("-")
    ? `Net refund ${formatMoney(net.slice(1))}`
    : `${formatMoney(net)} net`;
}

function flowSummary(flow: BudgetFlow): string {
  const parts = [`${formatMoney(flow.money_out)} out`];
  if (!isZeroAmount(flow.money_in)) {
    parts.push(`${formatMoney(flow.money_in)} in`);
  }
  parts.push(netLabel(flow.net_spending));
  return parts.join(" · ");
}

function Difference({
  difference,
  comparison,
}: {
  difference: string;
  comparison: BudgetComparison;
}) {
  const partialCoverage = comparison.coverage.partial;
  const future = comparison.period.is_future;
  const open = comparison.period.is_partial || comparison.period.is_open_salary_cycle;

  if (future) {
    return (
      <span className="text-sm font-semibold text-muted">
        Plan less recorded activity {formatMoney(difference)} · future period, no final claim
      </span>
    );
  }
  if (partialCoverage) {
    return (
      <span className="text-sm font-semibold text-warning-ink">
        Plan less recorded activity {formatMoney(difference)} · statement coverage is incomplete
      </span>
    );
  }
  if (comparison.planned_rows.length === 0) {
    return <span className="text-sm font-semibold text-muted">No planned categories</span>;
  }
  if (isZeroAmount(difference)) {
    return (
      <span className="text-sm font-semibold text-success-ink">
        Matches plan{open ? " so far" : ""}
      </span>
    );
  }
  if (difference.startsWith("-")) {
    return (
      <span className="text-sm font-semibold text-warning-ink">
        Overspent by {formatMoney(difference.slice(1))}
        {open ? " so far" : ""}
      </span>
    );
  }
  return (
    <span className="text-sm font-semibold text-success-ink">
      Remaining {formatMoney(difference)}
      {open ? " so far" : ""}
    </span>
  );
}

function plannedName(
  plan: BudgetSnapshot,
  categoryId: string,
): { name: string; archived: boolean } {
  const category = plan.categories.find((row) => row.category_id === categoryId);
  return {
    name: category?.display_name ?? "Category",
    archived: category?.is_archived ?? false,
  };
}

function PlannedRow({
  row,
  plan,
  state,
  comparison,
}: {
  row: BudgetPlannedRow;
  plan: BudgetSnapshot;
  state: ReportingState;
  comparison: BudgetComparison;
}) {
  const category = plannedName(plan, row.category_id);
  const hasSuggestions = countAtLeast(row.suggestions.count, 1);

  return (
    <li className="rounded-[1.25rem] border border-line bg-page p-3">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h4 className="text-sm font-bold text-ink">
          {category.name}
          {category.archived ? " (archived)" : ""}
        </h4>
        <Difference comparison={comparison} difference={row.difference} />
      </div>
      <dl className="mt-2 grid gap-2 text-sm sm:grid-cols-3">
        <div>
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">Planned</dt>
          <dd className="mt-1 font-semibold text-ink">
            <Amount value={row.planned_amount} />
          </dd>
        </div>
        <div>
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">
            Recorded spending
          </dt>
          <dd className="mt-1 text-ink">{flowSummary(row.actual)}</dd>
          <dd className="mt-0.5 text-xs text-muted">
            {row.actual.count} confirmed{" "}
            {countEquals(row.actual.count, 1) ? "transaction" : "transactions"}. Money in is a
            refund included in this comparison.
          </dd>
        </div>
        <div>
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">
            Unconfirmed suggestions
          </dt>
          <dd className="mt-1 text-ink">
            {hasSuggestions ? (
              <>
                {netLabel(row.suggestions.net_spending)} · {row.suggestions.count}{" "}
                {countEquals(row.suggestions.count, 1) ? "transaction" : "transactions"}
              </>
            ) : (
              "None"
            )}
          </dd>
          {hasSuggestions ? (
            <dd className="mt-0.5 text-xs text-muted">
              Not in recorded spending. Confirming a suggestion moves it into the comparison.
            </dd>
          ) : null}
        </div>
      </dl>
      <div className="mt-2 flex flex-wrap gap-x-3 gap-y-1 text-xs">
        <Link
          className="font-semibold text-accent-text underline underline-offset-4"
          href={transactionHref(row.actual_filter, state, { surface: "budgets" })}
        >
          Open recorded transactions for {category.name}
        </Link>
        {hasSuggestions ? (
          <Link
            className="font-semibold text-accent-text underline underline-offset-4"
            href={transactionHref(row.suggestion_filter, state, { surface: "budgets" })}
          >
            Open suggested unconfirmed transactions for {category.name}
          </Link>
        ) : null}
      </div>
    </li>
  );
}

function UnplannedRow({
  row,
  plan,
  state,
  onAddToPlan,
  addPendingId,
  planLocked,
  editBusy,
}: {
  row: BudgetUnplannedRow;
  plan: BudgetSnapshot;
  state: ReportingState;
  onAddToPlan: (categoryId: string, name: string, amount: string) => void;
  addPendingId: string | null;
  planLocked: boolean;
  editBusy: boolean;
}) {
  const category = plannedName(plan, row.category_id);
  const hasSuggestions = countAtLeast(row.suggestions.count, 1);
  const suggested =
    plan.categories.find((item) => item.category_id === row.category_id)?.suggested_amount ?? null;
  const [amount, setAmount] = useState<string>(suggested ?? "");
  const inputId = `add-plan-amount-${row.category_id}`;
  const busy = addPendingId !== null || editBusy;
  const pending = addPendingId === row.category_id;

  return (
    <li className="rounded-xl border border-line bg-page p-3">
      <h4 className="text-sm font-semibold text-ink">
        {category.name}
        {category.archived ? " (archived)" : ""}
      </h4>
      <p className="mt-1 text-sm text-muted">
        Recorded {flowSummary(row.actual)} · {row.actual.count}{" "}
        {countEquals(row.actual.count, 1) ? "transaction" : "transactions"}
      </p>
      <p className="mt-0.5 text-sm text-muted">
        Suggestions{" "}
        {hasSuggestions
          ? `${netLabel(row.suggestions.net_spending)} · ${row.suggestions.count} unconfirmed`
          : "none"}
      </p>
      <div className="mt-1 flex flex-wrap gap-x-3 gap-y-1 text-xs">
        <Link
          className="font-semibold text-accent-text underline underline-offset-4"
          href={transactionHref(row.actual_filter, state, { surface: "budgets" })}
        >
          Open unplanned recorded transactions for {category.name}
        </Link>
        {hasSuggestions ? (
          <Link
            className="font-semibold text-accent-text underline underline-offset-4"
            href={transactionHref(row.suggestion_filter, state, { surface: "budgets" })}
          >
            Open unplanned suggestions for {category.name}
          </Link>
        ) : null}
      </div>
      <div className="mt-2 flex flex-wrap items-end gap-2">
        <label className="text-sm font-semibold text-ink" htmlFor={inputId}>
          Add to plan
        </label>
        <input
          aria-label={`New planned amount for ${category.name}`}
          autoComplete="off"
          className="min-h-10 w-full max-w-40 rounded-xl border border-line bg-surface px-3 text-sm text-ink tabular-nums disabled:opacity-60 sm:w-auto"
          disabled={planLocked || busy}
          id={inputId}
          inputMode="decimal"
          onChange={(event) => setAmount(event.target.value)}
          placeholder="Amount"
          value={amount}
        />
        <button
          aria-label={`Add ${category.name} to the standing plan`}
          className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page disabled:opacity-60"
          disabled={planLocked || busy}
          onClick={() => onAddToPlan(row.category_id, category.name, amount)}
          type="button"
        >
          {pending ? "Adding…" : "Add"}
        </button>
        {suggested !== null ? (
          <span className="text-xs text-muted">
            {suggestionLabel(plan.suggestion_covered_months)} {formatMoney(suggested)}
          </span>
        ) : null}
      </div>
    </li>
  );
}

function Coverage({
  comparison,
  state,
  returnContext,
}: {
  comparison: BudgetComparison;
  state: ReportingState;
  returnContext: string | null;
}) {
  const coverage = comparison.coverage;

  return (
    <div className="mt-4 rounded-[1.25rem] border border-line bg-page p-3">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <h3 className="text-sm font-bold text-ink">Combined statement coverage</h3>
        <p className="text-sm font-semibold text-muted">
          {coverage.covered_days} of {coverage.total_days} days
          {coverage.covered_percentage ? ` · ${coverage.covered_percentage}%` : ""}
        </p>
      </div>
      <p className="mt-1 text-xs leading-5 text-muted">
        The union of committed, non-hidden statement dates across all accounts for these exact
        dates. It is not proof that every account is covered.
      </p>
      {coverage.partial ? (
        <div className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-3">
          <p className="text-sm font-semibold text-warning-ink">
            Missing statement dates are not zero spending.
          </p>
          <ul className="mt-1 space-y-1 text-xs text-warning-ink">
            {coverage.gaps.items.map((gap) => (
              <li key={`budget-gap-${gap.start_date}-${gap.end_date}`}>
                {gap.start_date} to {gap.end_date} ({gap.days} {gap.days === 1 ? "day" : "days"})
              </li>
            ))}
            {coverage.gaps.items.length === 0 ? (
              <li>Coverage gaps exist; open the gap page.</li>
            ) : null}
          </ul>
          {coverage.gaps.has_more && coverage.gaps.next_page ? (
            <Link
              className="mt-2 inline-flex text-xs font-bold text-warning-ink underline underline-offset-4"
              href={budgetsHref(state, { coveragePage: coverage.gaps.next_page }, returnContext)}
            >
              More uncovered ranges
            </Link>
          ) : null}
        </div>
      ) : (
        <p className="mt-1 text-xs font-semibold text-success-ink">
          These exact dates are fully covered by statements.
        </p>
      )}
    </div>
  );
}

function InventoryNote({ comparison }: { comparison: BudgetComparison }) {
  const {
    imported_row_count: imported,
    visible_row_count: visible,
    included_row_count: included,
  } = comparison;

  let message: string;
  if (imported === "0") {
    message =
      "No imported transaction rows are recorded for these exact dates. That is not a claim that nothing was spent.";
  } else if (visible === "0") {
    message = `${imported} imported ${imported === "1" ? "row is" : "rows are"} hidden. Hidden rows are not zero spending and never enter recorded amounts.`;
  } else if (included === "0") {
    message = `${imported} imported ${imported === "1" ? "row is" : "rows are"} visible, but all are Transfer or Excluded. They never enter recorded planned spending.`;
  } else {
    message = `${imported} imported ${imported === "1" ? "row" : "rows"} · ${visible} visible · ${included} included in recorded spending. Hidden, Transfer and Excluded rows are excluded.`;
  }

  return (
    <p className="mt-3 rounded-xl border border-line bg-surface p-2 text-xs leading-5 text-muted">
      {message}
    </p>
  );
}

function PlannedTotalCard({ comparison }: { comparison: BudgetComparison }) {
  if (comparison.planned_rows.length === 0) {
    return null;
  }

  return (
    <section
      aria-labelledby="budget-planned-total-title"
      className="mt-3 rounded-[1.25rem] border border-line bg-surface p-4"
    >
      <h3 className="text-lg font-semibold text-ink" id="budget-planned-total-title">
        Planned total
      </h3>
      <dl className="mt-2 grid gap-4 sm:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)_minmax(0,1fr)] sm:items-end">
        <div className="min-w-0">
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">Planned</dt>
          <dd className="mt-1 text-3xl leading-none font-semibold tracking-[-0.04em] break-words text-ink tabular-nums sm:text-5xl">
            {formatMoney(comparison.planned_total.planned_amount)}
          </dd>
        </div>
        <div className="min-w-0">
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">Recorded</dt>
          <dd className="mt-1 text-base font-semibold text-ink">
            {flowSummary(comparison.planned_total.actual)}
          </dd>
        </div>
        <div className="min-w-0">
          <dt className="text-xs font-bold tracking-[0.1em] text-muted uppercase">Difference</dt>
          <dd className="mt-1 text-base">
            <Difference comparison={comparison} difference={comparison.planned_total.difference} />
          </dd>
        </div>
      </dl>
    </section>
  );
}

function ComparisonBody({
  comparison,
  plan,
  state,
  onAddToPlan,
  addPendingId,
  planLocked,
  editBusy,
  returnContext,
}: {
  comparison: BudgetComparison;
  plan: BudgetSnapshot;
  state: ReportingState;
  onAddToPlan: (categoryId: string, name: string, amount: string) => void;
  addPendingId: string | null;
  planLocked: boolean;
  editBusy: boolean;
  returnContext: string | null;
}) {
  const uncategorised = comparison.uncategorised;

  return (
    <div className="mt-3">
      <div className="rounded-[1.25rem] border border-line bg-surface p-4">
        <div className="flex flex-wrap items-baseline justify-between gap-2">
          <h3 className="text-lg font-semibold text-ink">Planned categories</h3>
          <p className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
            All accounts · both money directions
          </p>
        </div>
        <p className="mt-1 text-xs leading-5 text-muted">
          Uses your current plan, even for past periods. Recorded spending is confirmed Expense
          money out minus money in.
        </p>

        {comparison.planned_rows.length === 0 ? (
          <p className="mt-3 rounded-xl border border-dashed border-line p-3 text-sm text-muted">
            No categories carry a planned amount yet. The standing plan is empty; activity outside a
            plan appears below.
          </p>
        ) : (
          <ul className="finance-budget-grid mt-3">
            {comparison.planned_rows.map((row) => (
              <PlannedRow
                comparison={comparison}
                key={row.category_id}
                plan={plan}
                row={row}
                state={state}
              />
            ))}
          </ul>
        )}
      </div>

      <div className="mt-3 rounded-[1.25rem] border border-line bg-surface p-4">
        <h3 className="text-lg font-semibold text-ink">Outside the plan</h3>
        <p className="mt-1 text-xs leading-5 text-muted">
          Expense activity in categories without a planned amount, and Uncategorised activity, is
          shown here. Neither is added to the planned total.
        </p>

        <h4 className="mt-3 text-sm font-bold text-ink">Unplanned Expense</h4>
        {comparison.unplanned_expense_rows.length === 0 ? (
          <p className="mt-1 text-sm text-muted">
            No recorded or suggested Expense activity outside the plan.
          </p>
        ) : (
          <ul className="finance-budget-grid mt-2">
            {comparison.unplanned_expense_rows.map((row) => (
              <UnplannedRow
                addPendingId={addPendingId}
                editBusy={editBusy}
                key={row.category_id}
                onAddToPlan={onAddToPlan}
                plan={plan}
                planLocked={planLocked}
                row={row}
                state={state}
              />
            ))}
          </ul>
        )}
        <p className="mt-2 text-sm text-muted">
          Unplanned recorded total: {flowSummary(comparison.unplanned_expense_total.actual)}.
          Suggestions:{" "}
          {countAtLeast(comparison.unplanned_expense_total.suggestions.count, 1)
            ? `${netLabel(comparison.unplanned_expense_total.suggestions.net_spending)} · ${comparison.unplanned_expense_total.suggestions.count} unconfirmed`
            : "none"}
          .
        </p>

        <h4 className="mt-4 text-sm font-bold text-ink">Uncategorised</h4>
        <p className="mt-1 text-sm text-muted">
          Recorded {flowSummary(uncategorised.recorded)} across both confirmations. This is the
          system bucket as recorded, not a refund attribution or an Expense assumption.
        </p>
        {uncategorised.filter ? (
          <Link
            className="mt-1 inline-flex text-xs font-semibold text-accent-text underline underline-offset-4"
            href={transactionHref(uncategorised.filter, state, { surface: "budgets" })}
          >
            Open uncategorised transactions
          </Link>
        ) : (
          <p className="mt-1 text-xs text-muted">
            The Uncategorised system bucket does not exist yet, so there is nothing to link.
          </p>
        )}
      </div>

      <Coverage comparison={comparison} returnContext={returnContext} state={state} />
      <InventoryNote comparison={comparison} />
    </div>
  );
}

const AMOUNT_INPUT_PATTERN = /^\d{1,16}(?:\.\d{1,2})?$/;

const MAX_WRITABLE_CENTS = BigInt("999999999999999999");

/** A derived average above the per-amount input bound is shown but not applicable. */
function isWritableAmount(value: string): boolean {
  if (!AMOUNT_INPUT_PATTERN.test(value)) {
    return false;
  }
  const [whole, fraction = ""] = value.split(".");
  const cents = BigInt(whole) * BigInt(100) + BigInt((fraction + "00").slice(0, 2));
  return cents > BigInt(0) && cents <= MAX_WRITABLE_CENTS;
}

function draftsFromSnapshot(snapshot: BudgetSnapshot): Record<string, string> {
  return Object.fromEntries(
    snapshot.categories.map((category) => [category.category_id, category.planned_amount ?? ""]),
  );
}

function sameAmount(left: string, right: string | null): boolean {
  if (right === null) {
    return false;
  }
  try {
    return normalizeAmount(left) === right;
  } catch {
    return false;
  }
}

function AvailableCategoryRow({
  category,
  groupName,
  suggestionName,
  locked,
  onAdd,
}: {
  category: BudgetCategoryPlan;
  groupName: string | null;
  suggestionName: string;
  locked: boolean;
  onAdd: (categoryId: string, amount: string, name: string) => void;
}) {
  const suggested =
    category.suggested_amount === null ? null : normalizeAmount(category.suggested_amount);
  const writableSuggested = suggested !== null && isWritableAmount(suggested) ? suggested : null;
  const [amount, setAmount] = useState<string>(writableSuggested ?? "");
  const inputId = `budget-add-amount-${category.category_id}`;
  const draft = amount.trim();
  const valid = AMOUNT_INPUT_PATTERN.test(draft) && !isZeroAmount(draft);

  return (
    <li className="flex flex-wrap items-end justify-between gap-2 rounded-xl border border-line bg-page p-2">
      <div className="min-w-0">
        <p className="text-sm font-semibold text-ink">
          {category.display_name}
          {category.is_archived ? " (archived)" : ""}
        </p>
        <p className="text-xs text-muted">
          {groupName ? `Group: ${groupName}` : "Ungrouped"}
          {suggested !== null ? (
            <>
              {" · "}
              {suggestionName} <span className="tabular-nums">{formatMoney(suggested)}</span>
              {writableSuggested === null ? " · above the per-amount limit" : ""}
            </>
          ) : (
            " · no suggested amount"
          )}
        </p>
      </div>
      <div className="flex flex-wrap items-end gap-2">
        <label className="sr-only" htmlFor={inputId}>
          Planned amount for {category.display_name}
        </label>
        <input
          aria-label={`Planned amount for ${category.display_name}`}
          autoComplete="off"
          className="min-h-9 w-full max-w-36 rounded-xl border border-line bg-surface px-3 text-sm text-ink tabular-nums disabled:opacity-60 sm:w-auto"
          disabled={locked}
          id={inputId}
          inputMode="decimal"
          onChange={(event) => setAmount(event.target.value)}
          placeholder="Amount"
          value={amount}
        />
        <button
          aria-label={`Add ${category.display_name} to budget`}
          className="min-h-9 rounded-full border border-line bg-page px-3 text-xs font-bold text-ink disabled:opacity-60"
          disabled={locked || !valid}
          onClick={() => {
            if (valid) {
              onAdd(category.category_id, normalizeAmount(draft), category.display_name);
            }
          }}
          type="button"
        >
          Add
        </button>
      </div>
    </li>
  );
}

function BudgetPlanEditor({
  plan,
  categoryGroups = null,
  groupsUnavailable = false,
  onSaved,
  locked = false,
  busy = false,
  onLockedChange,
  onPendingChange,
  onDirtyChange,
  onSaveHandle,
}: {
  plan: BudgetSnapshot;
  categoryGroups?: CategoryGroupSnapshot | null;
  groupsUnavailable?: boolean;
  onSaved: (snapshot: BudgetSnapshot) => void;
  locked?: boolean;
  busy?: boolean;
  onLockedChange?: (locked: boolean) => void;
  onPendingChange?: (pending: boolean) => void;
  onDirtyChange?: (dirty: boolean) => void;
  onSaveHandle?: (save: () => void) => void;
}) {
  const router = useRouter();
  const [snapshot, setSnapshot] = useState<BudgetSnapshot>(plan);
  const [drafts, setDrafts] = useState<Record<string, string>>(() => draftsFromSnapshot(plan));
  const [addedDrafts, setAddedDrafts] = useState<Set<string>>(() => new Set());
  const [cleared, setCleared] = useState<Set<string>>(() => new Set());
  const [open, setOpen] = useState(false);
  const externalAhead = BigInt(plan.revision) > BigInt(snapshot.revision);
  const [pending, setPending] = useState(false);
  const [writeLocked, setWriteLocked] = useState(false);
  const [lockKind, setLockKind] = useState<"unknown" | "conflict" | null>(null);
  const effectiveLocked = locked || busy || writeLocked;

  function lockWrites(value: boolean, reason: "unknown" | "conflict" | null = null) {
    setWriteLocked(value);
    setLockKind(value ? reason : null);
    onLockedChange?.(value);
  }
  const [status, setStatus] = useState<{
    kind: "idle" | "saved" | "error" | "unknown" | "conflict";
    message: string;
    focus: boolean;
  }>({ kind: "idle", message: "", focus: false });
  const errorRef = useRef<HTMLDivElement | null>(null);
  const editorId = "budget-plan-editor";

  const dirty = useMemo(() => {
    return snapshot.categories.some((category) => {
      const id = category.category_id;
      if (cleared.has(id)) {
        return category.planned_amount !== null;
      }
      const draft = drafts[id] ?? "";
      if (draft.trim() === "") {
        return addedDrafts.has(id);
      }
      return !sameAmount(draft, category.planned_amount);
    });
  }, [snapshot.categories, drafts, cleared, addedDrafts]);

  useEffect(() => {
    if ((status.kind === "error" || status.kind === "unknown") && status.focus) {
      errorRef.current?.focus();
    }
  }, [status]);

  useEffect(() => {
    onDirtyChange?.(dirty);
  }, [dirty, onDirtyChange]);

  // The comparison above the editor offers a save shortcut; it always calls the
  // latest save closure, including the current draft, revision and lock state.
  useEffect(() => {
    onSaveHandle?.(() => void save());
  });

  function resetDrafts(base: BudgetSnapshot) {
    setSnapshot(base);
    setDrafts(draftsFromSnapshot(base));
    setAddedDrafts(new Set());
    setCleared(new Set());
  }

  function changeDraft(categoryId: string, value: string) {
    if (effectiveLocked) {
      return;
    }
    setDrafts((current) => ({ ...current, [categoryId]: value }));
    setCleared((current) => {
      if (!current.has(categoryId)) {
        return current;
      }
      const next = new Set(current);
      next.delete(categoryId);
      return next;
    });
    setStatus({ kind: "idle", message: "", focus: false });
  }

  function clearAmount(categoryId: string) {
    if (effectiveLocked) {
      return;
    }
    setCleared((current) => new Set(current).add(categoryId));
    setDrafts((current) => ({ ...current, [categoryId]: "" }));
    setStatus({ kind: "idle", message: "", focus: false });
  }

  function undoClear(categoryId: string) {
    if (effectiveLocked) {
      return;
    }
    setCleared((current) => {
      const next = new Set(current);
      next.delete(categoryId);
      return next;
    });
    const saved = snapshot.categories.find((row) => row.category_id === categoryId);
    setDrafts((current) => ({ ...current, [categoryId]: saved?.planned_amount ?? "" }));
  }

  const configuredGroups: CategoryGroup[] = categoryGroups?.groups ?? [];
  const configuredGroupIds = new Set(configuredGroups.map((group) => group.id));
  const groupMembership = new Map(
    (categoryGroups?.categories ?? []).map((category) => [category.id, category.group_id]),
  );
  const groupById = new Map(configuredGroups.map((group) => [group.id, group]));

  function activeGroupMembers(groupId: string): BudgetCategoryPlan[] {
    return snapshot.categories.filter(
      (category) => !category.is_archived && groupMembership.get(category.category_id) === groupId,
    );
  }

  function categoryInPlan(category: BudgetCategoryPlan): boolean {
    if (cleared.has(category.category_id)) {
      return false;
    }
    return category.planned_amount !== null || addedDrafts.has(category.category_id);
  }

  function groupDraftState(groupId: string) {
    const activeMembers = activeGroupMembers(groupId);
    const allMembers = snapshot.categories.filter(
      (category) => groupMembership.get(category.category_id) === groupId,
    );
    const archivedMembers = allMembers.filter((category) => category.is_archived);
    const planned = activeMembers.filter(categoryInPlan);
    const blank = activeMembers.filter(
      (category) => !cleared.has(category.category_id) && !categoryInPlan(category),
    );
    const fillable = blank.filter((category) => writableSuggestion(category) !== null);
    const pendingRemoval = allMembers.filter((category) => cleared.has(category.category_id));
    const activePending = activeMembers.filter((category) => cleared.has(category.category_id));
    const archivedInBudget = archivedMembers.filter(
      (category) => !cleared.has(category.category_id) && categoryInPlan(category),
    );
    const archivedPending = archivedMembers.filter((category) => cleared.has(category.category_id));
    return {
      activeMembers,
      archivedMembers,
      planned,
      blank,
      fillable,
      pendingRemoval,
      activePending,
      archivedInBudget,
      archivedPending,
    };
  }

  function writableSuggestion(category: BudgetCategoryPlan): string | null {
    if (category.suggested_amount === null) {
      return null;
    }
    const normalized = normalizeAmount(category.suggested_amount);
    return isWritableAmount(normalized) ? normalized : null;
  }

  function addGroupToDrafts(groupId: string) {
    if (effectiveLocked) {
      return;
    }
    const group = groupById.get(groupId);
    if (!group) {
      return;
    }
    const { fillable, blank } = groupDraftState(groupId);
    if (fillable.length === 0) {
      setStatus({
        kind: "idle",
        message: `No unplanned suggested amounts remain in ${group.display_name}.`,
        focus: false,
      });
      return;
    }
    const nextDrafts = { ...drafts };
    const nextAdded = new Set(addedDrafts);
    for (const category of fillable) {
      nextDrafts[category.category_id] = writableSuggestion(category)!;
      nextAdded.add(category.category_id);
    }
    setDrafts(nextDrafts);
    setAddedDrafts(nextAdded);
    const missing = blank.length - fillable.length;
    const suggestionName = suggestionLabel(snapshot.suggestion_covered_months);
    const parts = [
      `${fillable.length} ${fillable.length === 1 ? "amount" : "amounts"} filled from the ${suggestionName}`,
      missing > 0
        ? `${missing} ${missing === 1 ? "category needs" : "categories need"} an amount`
        : null,
    ].filter((part): part is string => part !== null);
    setStatus({
      kind: "idle",
      message: `${group.display_name}: ${parts.join("; ")}. Nothing is saved until you save changed amounts.`,
      focus: false,
    });
  }

  function addCategoryToDrafts(categoryId: string, amount: string, name: string) {
    if (effectiveLocked) {
      return;
    }
    setDrafts((current) => ({ ...current, [categoryId]: amount }));
    setAddedDrafts((current) => {
      if (current.has(categoryId)) {
        return current;
      }
      const next = new Set(current);
      next.add(categoryId);
      return next;
    });
    setCleared((current) => {
      if (!current.has(categoryId)) {
        return current;
      }
      const next = new Set(current);
      next.delete(categoryId);
      return next;
    });
    setStatus({
      kind: "idle",
      message: `${name} added to drafts. Nothing is saved until you save changed amounts.`,
      focus: false,
    });
  }

  function removeDraftCategory(categoryId: string, name: string) {
    if (effectiveLocked) {
      return;
    }
    setAddedDrafts((current) => {
      if (!current.has(categoryId)) {
        return current;
      }
      const next = new Set(current);
      next.delete(categoryId);
      return next;
    });
    setDrafts((current) => ({ ...current, [categoryId]: "" }));
    setStatus({
      kind: "idle",
      message: `${name} removed from drafts.`,
      focus: false,
    });
  }

  function removeGroupFromDrafts(groupId: string) {
    if (effectiveLocked) {
      return;
    }
    const group = groupById.get(groupId);
    if (!group) {
      return;
    }
    const members = snapshot.categories.filter(
      (category) => groupMembership.get(category.category_id) === groupId,
    );
    const nextDrafts = { ...drafts };
    const nextAdded = new Set(addedDrafts);
    const nextCleared = new Set(cleared);
    let markedSaved = 0;
    let archivedMarked = 0;
    let clearedDrafts = 0;
    for (const category of members) {
      nextAdded.delete(category.category_id);
      if (category.planned_amount !== null) {
        if (!cleared.has(category.category_id)) {
          markedSaved += 1;
          if (category.is_archived) {
            archivedMarked += 1;
          }
        }
        nextCleared.add(category.category_id);
        nextDrafts[category.category_id] = "";
        continue;
      }
      if (
        !cleared.has(category.category_id) &&
        (drafts[category.category_id] ?? "").trim() !== ""
      ) {
        clearedDrafts += 1;
      }
      nextDrafts[category.category_id] = "";
    }
    setDrafts(nextDrafts);
    setAddedDrafts(nextAdded);
    setCleared(nextCleared);
    const savedPart =
      markedSaved > 0
        ? `${markedSaved} saved ${markedSaved === 1 ? "amount" : "amounts"} marked for removal${
            archivedMarked > 0 ? `, including ${archivedMarked} archived` : ""
          }`
        : null;
    const parts = [
      savedPart,
      clearedDrafts > 0
        ? `${clearedDrafts} unsaved ${clearedDrafts === 1 ? "draft" : "drafts"} cleared`
        : null,
    ].filter((part): part is string => part !== null);
    const message =
      markedSaved > 0
        ? `${group.display_name}: ${parts.join("; ")}. Save changed amounts to remove ${markedSaved === 1 ? "it" : "them"} from the plan, or Cancel to keep them.`
        : parts.length > 0
          ? `${group.display_name}: ${parts.join("; ")}.`
          : `${group.display_name}: no planned amounts to remove.`;
    setStatus({ kind: "idle", message, focus: false });
  }

  function buildChanges():
    | { ok: true; changes: { category_id: string; planned_amount: string | null }[] }
    | { ok: false; message: string } {
    const changes: { category_id: string; planned_amount: string | null }[] = [];
    for (const category of snapshot.categories) {
      const id = category.category_id;
      if (cleared.has(id)) {
        if (category.planned_amount !== null) {
          changes.push({ category_id: id, planned_amount: null });
        }
        continue;
      }

      const draft = (drafts[id] ?? "").trim();
      if (draft === "") {
        if (category.planned_amount !== null) {
          return {
            ok: false,
            message: `Use Clear to remove the planned amount for ${category.display_name}, or enter an amount.`,
          };
        }
        if (addedDrafts.has(id)) {
          return {
            ok: false,
            message: `Enter a positive amount for ${category.display_name} or remove it from the draft.`,
          };
        }
        continue;
      }
      if (!AMOUNT_INPUT_PATTERN.test(draft) || isZeroAmount(draft)) {
        return {
          ok: false,
          message: `Enter a positive amount for ${category.display_name} with at most two decimals.`,
        };
      }
      if (!sameAmount(draft, category.planned_amount)) {
        changes.push({ category_id: id, planned_amount: normalizeAmount(draft) });
      }
    }

    return { ok: true, changes };
  }

  async function save() {
    if (effectiveLocked) {
      return;
    }
    const built = buildChanges();
    if (!built.ok) {
      setStatus({ kind: "error", message: built.message, focus: true });
      return;
    }
    if (built.changes.length === 0) {
      setStatus({ kind: "idle", message: "No changes to save.", focus: false });
      return;
    }

    setPending(true);
    onPendingChange?.(true);
    const formData = new FormData();
    formData.set("expected_revision", snapshot.revision);
    formData.set("changes", JSON.stringify(built.changes));

    let result: BudgetActionResult<BudgetSnapshot>;
    try {
      result = await saveBudgetPlanAction(formData);
    } catch {
      result = {
        ok: false,
        message:
          "We could not confirm whether the plan was saved. Reload the current plan before trying again.",
        errorKind: "unknown_outcome",
      };
    }
    setPending(false);
    onPendingChange?.(false);

    if (result.ok && result.value) {
      resetDrafts(result.value);
      setStatus({ kind: "saved", message: result.message, focus: false });
      onSaved(result.value);
      router.refresh();
      return;
    }

    const kind = result.errorKind ?? "unavailable";
    if (kind === "unknown_outcome" || kind === "budget_version_conflict") {
      lockWrites(true, kind === "unknown_outcome" ? "unknown" : "conflict");
    }
    setStatus({
      kind:
        kind === "unknown_outcome"
          ? "unknown"
          : kind === "budget_version_conflict"
            ? "conflict"
            : "error",
      message: result.message,
      focus: true,
    });
  }

  async function reload() {
    setPending(true);
    onPendingChange?.(true);
    let result: BudgetActionResult<BudgetSnapshot>;
    try {
      result = await readBudgetPlanAction();
    } catch {
      result = {
        ok: false,
        message: "The current plan could not be read. The earlier save is still unconfirmed.",
        errorKind: "unavailable",
      };
    }
    setPending(false);
    onPendingChange?.(false);
    if (result.ok && result.value) {
      lockWrites(false);
      resetDrafts(result.value);
      onSaved(result.value);
      setStatus({ kind: "saved", message: "Current plan reloaded.", focus: false });
      router.refresh();
      return;
    }
    const lockedAs = effectiveLocked ? (lockKind ?? "unknown") : null;
    setStatus({
      kind:
        lockedAs === "conflict"
          ? "conflict"
          : lockedAs === "unknown" || result.errorKind === "unknown_outcome"
            ? "unknown"
            : "error",
      message:
        lockedAs === "conflict"
          ? `${result.message} Reload the current plan before saving again.`
          : lockedAs === "unknown"
            ? `${result.message} The earlier save is still unconfirmed; no further save is allowed until the current plan is read.`
            : result.message,
      focus: true,
    });
  }

  function newestBase(): BudgetSnapshot {
    return BigInt(plan.revision) >= BigInt(snapshot.revision) ? plan : snapshot;
  }

  function cancel() {
    resetDrafts(newestBase());
    if (!effectiveLocked) {
      setStatus({ kind: "idle", message: "", focus: false });
    }
    setOpen(false);
  }

  function renderCategoryRow(category: BudgetCategoryPlan) {
    const inputId = `budget-amount-${category.category_id}`;
    const isCleared = cleared.has(category.category_id);
    const saved = category.planned_amount;
    const draft = drafts[category.category_id] ?? "";
    const changed = isCleared ? saved !== null : draft.trim() !== "" && !sameAmount(draft, saved);
    const suggested =
      typeof category.suggested_amount === "string" ? category.suggested_amount : null;
    const suggestedValue = suggested === null ? null : normalizeAmount(suggested);
    const suggestionApplied = suggestedValue !== null && !isCleared && draft === suggestedValue;
    const partialSuggestionHistory = BigInt(snapshot.suggestion_covered_months) < BigInt(12);
    const isAddedDraft = addedDrafts.has(category.category_id);
    const groupId = groupMembership.get(category.category_id);
    const groupName = groupId ? (groupById.get(groupId)?.display_name ?? null) : null;
    return (
      <li className="rounded-xl border border-line bg-page p-3" key={category.category_id}>
        <div className="flex flex-wrap items-start justify-between gap-2">
          <div>
            <p className="text-sm font-semibold text-ink">
              {category.display_name}
              {category.is_archived ? " (archived)" : ""}
            </p>
            <p className="mt-0.5 text-xs text-muted">
              {groupName ? `${groupName} · ` : ""}
              {saved !== null ? `Saved ${formatMoney(saved)}` : "New amount"}
              {changed ? " · unsaved change" : ""}
            </p>
            {suggested !== null && (!suggestionApplied || partialSuggestionHistory) ? (
              <p className="mt-1 flex flex-wrap items-center gap-2 text-xs text-muted">
                <span>
                  {suggestionLabel(snapshot.suggestion_covered_months)}:{" "}
                  <span className="tabular-nums">{formatMoney(suggested)}</span>
                  {isWritableAmount(suggested) ? null : " · above the per-amount limit"}
                </span>
                {isWritableAmount(suggested) ? (
                  <button
                    aria-label={`Use the 12-month average for ${category.display_name}`}
                    className="min-h-8 rounded-full border border-line bg-surface px-2 text-xs font-bold text-ink disabled:opacity-60"
                    disabled={pending || effectiveLocked || suggestionApplied}
                    onClick={() => changeDraft(category.category_id, suggestedValue!)}
                    type="button"
                  >
                    Use
                  </button>
                ) : null}
              </p>
            ) : null}
          </div>
          {saved !== null ? (
            isCleared ? (
              <button
                className="min-h-9 rounded-full border border-line bg-surface px-3 text-xs font-bold text-ink"
                onClick={() => undoClear(category.category_id)}
                type="button"
              >
                Undo clear
              </button>
            ) : (
              <button
                className="min-h-9 rounded-full border border-line bg-surface px-3 text-xs font-bold text-ink"
                onClick={() => clearAmount(category.category_id)}
                type="button"
              >
                Clear {category.display_name}
              </button>
            )
          ) : isAddedDraft ? (
            <button
              aria-label={`Remove ${category.display_name} from draft`}
              className="min-h-9 rounded-full border border-line bg-surface px-3 text-xs font-bold text-ink"
              onClick={() => removeDraftCategory(category.category_id, category.display_name)}
              type="button"
            >
              Remove
            </button>
          ) : null}
        </div>
        <div className="mt-2 flex flex-wrap items-end gap-2">
          <label className="text-sm font-semibold text-ink" htmlFor={inputId}>
            Planned amount
          </label>
          <input
            aria-label={`Planned amount for ${category.display_name}`}
            autoComplete="off"
            className="min-h-10 w-full max-w-48 rounded-xl border border-line bg-surface px-3 text-sm text-ink tabular-nums disabled:opacity-60 sm:w-auto"
            disabled={isCleared || pending || effectiveLocked}
            id={inputId}
            inputMode="decimal"
            onChange={(event) => changeDraft(category.category_id, event.target.value)}
            placeholder={isCleared ? "Cleared — save to remove" : "Amount"}
            value={isCleared ? "" : draft}
          />
          {isCleared ? (
            <span className="text-xs font-semibold text-warning-ink">
              Will be removed when you save
            </span>
          ) : null}
        </div>
      </li>
    );
  }

  const inBudgetCategories = snapshot.categories.filter(
    (category) =>
      category.planned_amount !== null ||
      cleared.has(category.category_id) ||
      addedDrafts.has(category.category_id),
  );
  const inBudgetIds = new Set(inBudgetCategories.map((category) => category.category_id));
  const availableCategories = snapshot.categories.filter(
    (category) => !inBudgetIds.has(category.category_id),
  );
  const groupNameFor = (category: BudgetCategoryPlan): string | null => {
    const groupId = groupMembership.get(category.category_id);
    return groupId ? (groupById.get(groupId)?.display_name ?? null) : null;
  };
  const ungroupedSuggested = availableCategories.filter(
    (category) =>
      !category.is_archived &&
      !configuredGroupIds.has(groupMembership.get(category.category_id) ?? "") &&
      writableSuggestion(category) !== null,
  );
  const otherAvailable = availableCategories.filter(
    (category) => !category.is_archived && writableSuggestion(category) === null,
  );
  const archivedAvailable = availableCategories.filter((category) => category.is_archived);

  return (
    <div className="mt-3 rounded-[1.25rem] border border-line bg-surface p-4">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <h3 className="text-lg font-semibold text-ink">Standing plan</h3>
          <p className="mt-1 max-w-2xl text-xs leading-5 text-muted">
            One positive ZAR amount per Expense category. This is an intention, not a balance or a
            limit. Archived Expense categories stay editable. Suggestions use the previous 12
            complete calendar months divided by months covered by statements (at least 3). Plan
            revision {snapshot.revision}.
          </p>
        </div>
        <button
          aria-controls={editorId}
          aria-expanded={open}
          className="min-h-10 rounded-full border border-line bg-page px-4 text-sm font-bold text-ink"
          id="budget-plan-editor-toggle"
          onClick={() => {
            const next = !open;
            if (next && !dirty && plan.revision !== snapshot.revision) {
              resetDrafts(newestBase());
            }
            setOpen(next);
          }}
          type="button"
        >
          {open ? "Close editor" : "Edit plan"}
        </button>
      </div>

      {externalAhead ? (
        <div className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm text-warning-ink">
          <p>
            The saved plan changed elsewhere and is now at revision {plan.revision}. This editor
            still shows revision {snapshot.revision}.
            {dirty ? " Loading the current plan replaces your unsaved edits." : ""}
          </p>
          <button
            className="mt-2 min-h-10 rounded-full border border-warning-line bg-surface px-3 text-sm font-bold text-warning-ink"
            disabled={pending}
            onClick={() => void reload()}
            type="button"
          >
            Load current plan
          </button>
        </div>
      ) : null}

      <div
        aria-live="polite"
        className={
          status.kind === "saved"
            ? "mt-2 rounded-xl border border-success-line bg-success-soft p-2 text-sm text-success-ink"
            : status.kind === "idle" && status.message
              ? "mt-2 text-sm text-muted"
              : "sr-only"
        }
        role="status"
      >
        {status.kind === "saved" || status.kind === "idle" ? status.message : ""}
      </div>

      {status.kind === "error" || status.kind === "unknown" || status.kind === "conflict" ? (
        <div
          className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm text-warning-ink"
          ref={errorRef}
          role="alert"
          tabIndex={-1}
        >
          <p>{status.message}</p>
          <div className="mt-2 flex flex-wrap gap-2">
            <button
              className="min-h-10 rounded-full border border-warning-line bg-surface px-3 text-sm font-bold text-warning-ink"
              disabled={pending}
              onClick={() => void reload()}
              type="button"
            >
              Reload current plan
            </button>
            {status.kind === "unknown" ? (
              <span className="self-center text-xs">
                No further save is allowed until the current plan is read successfully.
              </span>
            ) : null}
            {status.kind === "conflict" ? (
              <span className="self-center text-xs">
                No further save is allowed until the current plan is loaded.
              </span>
            ) : null}
          </div>
        </div>
      ) : null}

      <div hidden={!open} id={editorId}>
        {open ? (
          <>
            {snapshot.categories.length === 0 ? (
              <p className="mt-3 rounded-xl border border-dashed border-line p-3 text-sm text-muted">
                No Expense categories exist yet.{" "}
                <Link
                  className="font-semibold text-accent-text underline underline-offset-4"
                  href="/settings"
                >
                  Create one in Settings
                </Link>
                .
              </p>
            ) : (
              <>
                <section aria-labelledby="budget-in-plan-title" className="mt-3">
                  <div className="flex flex-wrap items-baseline justify-between gap-2">
                    <h4 className="text-sm font-bold text-ink" id="budget-in-plan-title">
                      In your budget
                    </h4>
                    <p className="text-xs text-muted">
                      {inBudgetCategories.length}{" "}
                      {inBudgetCategories.length === 1 ? "category" : "categories"}
                    </p>
                  </div>
                  {inBudgetCategories.length === 0 ? (
                    <p className="mt-2 rounded-xl border border-dashed border-line p-3 text-sm text-muted">
                      Nothing is in your budget yet. Add an expense group or category below.
                    </p>
                  ) : (
                    <ul className="finance-budget-grid mt-2">
                      {inBudgetCategories.map(renderCategoryRow)}
                    </ul>
                  )}
                </section>

                <section aria-labelledby="budget-available-title" className="mt-4">
                  <div className="flex flex-wrap items-baseline justify-between gap-2">
                    <h4 className="text-sm font-bold text-ink" id="budget-available-title">
                      Available to add
                    </h4>
                    <p className="text-xs text-muted">
                      Nothing is saved until you save changed amounts
                    </p>
                  </div>
                  {configuredGroups.length > 0 ? (
                    <div className="mt-2 rounded-xl border border-line bg-page p-3">
                      <h5 className="text-xs font-bold tracking-[0.1em] text-muted uppercase">
                        Expense groups
                      </h5>
                      <p className="mt-1 text-xs leading-5 text-muted">
                        Configured groups come first. Add group fills suggested amounts for its
                        active unplanned categories; Remove from plan clears the group&apos;s
                        amounts in drafts for you to save or cancel.
                      </p>
                      <ul className="mt-2 space-y-2">
                        {configuredGroups.map((group) => {
                          const {
                            activeMembers,
                            planned,
                            blank,
                            fillable,
                            pendingRemoval,
                            activePending,
                            archivedInBudget,
                            archivedPending,
                          } = groupDraftState(group.id);
                          const canAdd = pendingRemoval.length === 0 && fillable.length > 0;
                          const canRemove = pendingRemoval.length === 0 && planned.length > 0;
                          const parts: string[] = [];
                          if (activeMembers.length === 0) {
                            parts.push("No active categories in this group");
                          } else {
                            if (planned.length > 0) {
                              parts.push(`${planned.length} in budget`);
                            }
                            if (activePending.length > 0) {
                              parts.push(`${activePending.length} pending removal`);
                            }
                            if (blank.length > 0) {
                              parts.push(`${blank.length} available`);
                            }
                          }
                          if (archivedInBudget.length > 0) {
                            parts.push(
                              `${archivedInBudget.length} archived ${
                                archivedInBudget.length === 1 ? "amount" : "amounts"
                              } also in budget`,
                            );
                          }
                          if (archivedPending.length > 0) {
                            parts.push(`${archivedPending.length} archived pending removal`);
                          }
                          if (parts.length === 0) {
                            parts.push("No active categories in this group");
                          }
                          const statusText = parts.join(" · ");
                          return (
                            <li
                              className="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-line bg-surface p-2"
                              key={group.id}
                            >
                              <div>
                                <p className="text-sm font-semibold text-ink">
                                  {group.display_name}
                                </p>
                                <p className="text-xs text-muted">{statusText}</p>
                              </div>
                              {canAdd ? (
                                <button
                                  aria-label={`Add ${group.display_name} group to drafts`}
                                  className="min-h-9 rounded-full border border-line bg-page px-3 text-xs font-bold text-ink disabled:opacity-60"
                                  disabled={pending || effectiveLocked}
                                  onClick={() => addGroupToDrafts(group.id)}
                                  type="button"
                                >
                                  Add group
                                </button>
                              ) : canRemove ? (
                                <button
                                  aria-label={`Remove ${group.display_name} group from plan`}
                                  className="min-h-9 rounded-full border border-line bg-page px-3 text-xs font-bold text-ink disabled:opacity-60"
                                  disabled={pending || effectiveLocked}
                                  onClick={() => removeGroupFromDrafts(group.id)}
                                  type="button"
                                >
                                  Remove from plan
                                </button>
                              ) : null}
                            </li>
                          );
                        })}
                      </ul>
                    </div>
                  ) : null}
                  {groupsUnavailable ? (
                    <p className="mt-2 rounded-xl border border-warning-line bg-warning-soft p-2 text-xs leading-5 text-warning-ink">
                      Expense groups could not be loaded. Categories remain editable individually.
                    </p>
                  ) : null}
                  {ungroupedSuggested.length > 0 ? (
                    <div className="mt-2">
                      <h5 className="text-xs font-bold tracking-[0.1em] text-muted uppercase">
                        Suggested categories
                      </h5>
                      <ul className="finance-budget-grid mt-2">
                        {ungroupedSuggested.map((category) => (
                          <AvailableCategoryRow
                            category={category}
                            groupName={groupNameFor(category)}
                            key={category.category_id}
                            locked={pending || effectiveLocked}
                            onAdd={addCategoryToDrafts}
                            suggestionName={suggestionLabel(snapshot.suggestion_covered_months)}
                          />
                        ))}
                      </ul>
                    </div>
                  ) : null}
                  {otherAvailable.length > 0 || archivedAvailable.length > 0 ? (
                    <details className="mt-2 rounded-xl border border-line bg-page p-3">
                      <summary className="cursor-pointer text-sm font-semibold text-ink">
                        Other categories ({otherAvailable.length + archivedAvailable.length})
                      </summary>
                      <p className="mt-1 text-xs text-muted">
                        Categories without a usable 12-month suggestion, and archived categories.
                        Enter an amount and choose Add to include one in the budget drafts.
                      </p>
                      {otherAvailable.length > 0 ? (
                        <ul className="finance-budget-grid mt-2">
                          {otherAvailable.map((category) => (
                            <AvailableCategoryRow
                              category={category}
                              groupName={groupNameFor(category)}
                              key={category.category_id}
                              locked={pending || effectiveLocked}
                              onAdd={addCategoryToDrafts}
                              suggestionName={suggestionLabel(snapshot.suggestion_covered_months)}
                            />
                          ))}
                        </ul>
                      ) : null}
                      {archivedAvailable.length > 0 ? (
                        <>
                          <h5 className="mt-3 text-xs font-bold tracking-[0.1em] text-muted uppercase">
                            Archived categories
                          </h5>
                          <ul className="finance-budget-grid mt-2">
                            {archivedAvailable.map((category) => (
                              <AvailableCategoryRow
                                category={category}
                                groupName={groupNameFor(category)}
                                key={category.category_id}
                                locked={pending || effectiveLocked}
                                onAdd={addCategoryToDrafts}
                                suggestionName={suggestionLabel(snapshot.suggestion_covered_months)}
                              />
                            ))}
                          </ul>
                        </>
                      ) : null}
                    </details>
                  ) : null}
                  {availableCategories.length === 0 ? (
                    <p className="mt-2 rounded-xl border border-dashed border-line p-3 text-sm text-muted">
                      Every Expense category already has a planned amount. Use Remove from plan or
                      clear an amount to make a category available again.
                    </p>
                  ) : null}
                </section>
              </>
            )}

            <div className="mt-3 flex flex-wrap items-center gap-2">
              <button
                className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page disabled:opacity-60"
                disabled={pending || effectiveLocked || snapshot.categories.length === 0}
                onClick={() => void save()}
                type="button"
              >
                {pending ? "Saving…" : "Save changed amounts"}
              </button>
              <button
                className="min-h-10 rounded-full border border-line bg-page px-4 text-sm font-bold text-ink"
                disabled={pending}
                onClick={cancel}
                type="button"
              >
                Cancel
              </button>
              <span className="text-xs text-muted">
                {dirty ? "Unsaved changes." : "No unsaved changes."} A save is one atomic update.
              </span>
            </div>
          </>
        ) : null}
      </div>
    </div>
  );
}

function BudgetChoicesHidden({ state }: { state: ReportingState }) {
  return (
    <>
      {state.view !== "overview" ? <input name="view" type="hidden" value={state.view} /> : null}
      {state.accounts && state.accounts.length > 0 ? (
        <input name="account" type="hidden" value={state.accounts.join(",")} />
      ) : null}
      {state.category ? <input name="category" type="hidden" value={state.category} /> : null}
      {state.merchantTag ? (
        <input name="merchant_tag" type="hidden" value={state.merchantTag} />
      ) : null}
      {state.direction ? <input name="direction" type="hidden" value={state.direction} /> : null}
    </>
  );
}

function SupportedPeriodChoices({
  budget,
  state,
  starts,
  startsError,
  returnContext,
}: {
  budget: BudgetReportResponse;
  state: ReportingState;
  starts: SalaryCycleBoundary[];
  startsError: string | null;
  returnContext: string | null;
}) {
  return (
    <div className="mt-3 rounded-xl border border-warning-line bg-warning-soft p-3">
      <p className="text-sm font-semibold text-warning-ink">
        Budgets compares one supported period at a time. Choose a supported period; your other
        Overview filters are kept and do not enter this comparison.
      </p>
      <div className="mt-2 flex flex-wrap gap-2">
        {starts.length > 0 ? (
          <Link
            className="min-h-10 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
            href={budgetsHref(
              state,
              {
                mode: "salary_cycle",
                cycleStartId: starts[0]?.id,
                preset: undefined,
                month: undefined,
                start: undefined,
                end: undefined,
                coveragePage: undefined,
              },
              returnContext,
            )}
          >
            Latest salary cycle
          </Link>
        ) : null}
        <Link
          className="min-h-10 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
          href={budgetsHref(
            state,
            {
              mode: "calendar",
              preset: "month_to_date",
              month: undefined,
              start: undefined,
              end: undefined,
              cycleStartId: undefined,
              coveragePage: undefined,
            },
            returnContext,
          )}
        >
          Month to date
        </Link>
        <Link
          className="min-h-10 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
          href={budgetsHref(
            state,
            {
              mode: "calendar",
              preset: "previous_month",
              month: undefined,
              start: undefined,
              end: undefined,
              cycleStartId: undefined,
              coveragePage: undefined,
            },
            returnContext,
          )}
        >
          Previous month
        </Link>
      </div>
      <form action="/budgets" className="mt-3 flex flex-wrap items-end gap-2" method="get">
        <input name="mode" type="hidden" value="calendar" />
        <input name="preset" type="hidden" value="month" />
        {returnContext ? (
          <input name="overview_context" type="hidden" value={returnContext} />
        ) : null}
        <BudgetChoicesHidden state={state} />
        <label className="text-sm font-semibold text-warning-ink" htmlFor="budget-month-choice">
          Named calendar month
        </label>
        <input
          className="min-h-10 rounded-xl border border-warning-line bg-surface px-3 text-sm text-ink"
          defaultValue={budget.today.slice(0, 7)}
          id="budget-month-choice"
          name="month"
          type="month"
        />
        <button
          className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page"
          type="submit"
        >
          Use month
        </button>
      </form>
      {starts.length > 0 ? (
        <form action="/budgets" className="mt-2 flex flex-wrap items-end gap-2" method="get">
          <input name="mode" type="hidden" value="salary_cycle" />
          {returnContext ? (
            <input name="overview_context" type="hidden" value={returnContext} />
          ) : null}
          <BudgetChoicesHidden state={state} />
          <label className="text-sm font-semibold text-warning-ink" htmlFor="budget-cycle-choice">
            Confirmed salary start
          </label>
          <select
            className="min-h-10 rounded-xl border border-warning-line bg-surface px-3 text-sm text-ink"
            defaultValue={state.cycleStartId ?? starts[0]?.id}
            id="budget-cycle-choice"
            name="cycle_start_id"
          >
            {starts.map((start, index) => (
              <option key={start.id} value={start.id}>
                {start.start_date}
                {index === 0 ? " (latest)" : ""}
              </option>
            ))}
          </select>
          <button
            className="min-h-10 rounded-full border border-warning-line bg-surface px-4 text-sm font-bold text-warning-ink"
            type="submit"
          >
            View cycle
          </button>
        </form>
      ) : null}
      {startsError ? (
        <p className="mt-2 text-xs text-warning-ink" role="status">
          {startsError}
        </p>
      ) : null}
    </div>
  );
}

function UnsupportedPanel({
  budget,
  state,
  starts,
  startsError,
  returnContext,
}: {
  budget: BudgetReportResponse;
  state: ReportingState;
  starts: SalaryCycleBoundary[];
  startsError: string | null;
  returnContext: string | null;
}) {
  const reason =
    budget.rejection_reason === "multi_month"
      ? "Three- and six-month ranges span several periods and cannot be compared with one standing plan. They are not split, prorated or clipped."
      : "Those custom dates do not exactly equal a supported open or closed salary cycle, the current month to date, or a full calendar month. Nothing was snapped or adjusted.";

  return (
    <div className="mt-3 rounded-[1.25rem] border border-warning-line bg-warning-soft p-4">
      <h3 className="text-lg font-semibold text-warning-ink">This period cannot be compared</h3>
      <p className="mt-1 text-sm leading-6 text-warning-ink">{reason}</p>
      <p className="mt-1 text-sm leading-6 text-warning-ink">
        Your standing plan is still available and editable.
      </p>
      <SupportedPeriodChoices
        budget={budget}
        returnContext={returnContext}
        starts={starts}
        startsError={startsError}
        state={state}
      />
    </div>
  );
}

function BudgetsHeader() {
  return (
    <div className="flex flex-wrap items-start justify-between gap-2">
      <div>
        <h2 className="text-xl font-semibold tracking-[-0.02em] text-ink" id="budgets-title">
          Budgets
        </h2>
        <p className="mt-1 max-w-2xl text-sm leading-6 text-muted">
          Your standing plan against recorded Expense activity. It is an intention, not a balance,
          forecast or limit.
        </p>
      </div>
      <p className="rounded-full border border-line bg-page px-3 py-1 text-xs font-semibold text-muted">
        All accounts · both money directions
      </p>
    </div>
  );
}

export default function BudgetsSection({
  state,
  budget,
  categoryGroups = null,
  errorKind,
  groupsUnavailable = false,
  starts,
  startsError,
  returnContext = null,
}: BudgetsSectionProps) {
  const router = useRouter();
  const [savedRevision, setSavedRevision] = useState<string | null>(null);
  const [recoveredPlan, setRecoveredPlan] = useState<BudgetSnapshot | null>(null);
  const [recoveryPending, setRecoveryPending] = useState(false);
  const [recoveryMessage, setRecoveryMessage] = useState<string | null>(null);
  const [canonicalPlan, setCanonicalPlan] = useState<BudgetSnapshot | null>(null);
  const [addPendingId, setAddPendingId] = useState<string | null>(null);
  const [addNotice, setAddNotice] = useState<{
    kind: "saved" | "error" | "locked";
    message: string;
  } | null>(null);
  const [planLocked, setPlanLocked] = useState(false);
  const [editorPending, setEditorPending] = useState(false);
  const [planDirty, setPlanDirty] = useState(false);
  const savePlanRef = useRef<(() => void) | null>(null);
  const [reloadPending, setReloadPending] = useState(false);
  const currentPlan = canonicalPlan ?? recoveredPlan ?? budget?.plan ?? null;
  const comparisonStale =
    budget !== null &&
    savedRevision !== null &&
    BigInt(savedRevision) > BigInt(budget.plan.revision);

  async function addToPlan(categoryId: string, name: string, rawAmount: string) {
    const plan = currentPlan;
    if (!plan || planLocked || addPendingId !== null || editorPending) {
      return;
    }
    const draft = rawAmount.trim();
    if (!AMOUNT_INPUT_PATTERN.test(draft) || isZeroAmount(draft)) {
      setAddNotice({
        kind: "error",
        message: `Enter a positive amount for ${name} with at most two decimals.`,
      });
      return;
    }

    setAddPendingId(categoryId);
    setAddNotice(null);
    const formData = new FormData();
    formData.set("expected_revision", plan.revision);
    formData.set(
      "changes",
      JSON.stringify([{ category_id: categoryId, planned_amount: normalizeAmount(draft) }]),
    );

    let result: BudgetActionResult<BudgetSnapshot>;
    try {
      result = await saveBudgetPlanAction(formData);
    } catch {
      result = {
        ok: false,
        message:
          "We could not confirm whether the plan was saved. Reload the current plan before trying again.",
        errorKind: "unknown_outcome",
      };
    }
    setAddPendingId(null);

    if (result.ok && result.value) {
      setCanonicalPlan(result.value);
      setSavedRevision(result.value.revision);
      setAddNotice({ kind: "saved", message: `${name} added to the standing plan.` });
      router.refresh();
      return;
    }

    const kind = result.errorKind ?? "unavailable";
    if (kind === "unknown_outcome" || kind === "budget_version_conflict") {
      setPlanLocked(true);
      setAddNotice({ kind: "locked", message: result.message });
      return;
    }
    setAddNotice({ kind: "error", message: result.message });
  }

  async function reloadPlan() {
    setReloadPending(true);
    try {
      const result = await readBudgetPlanAction();
      if (result.ok && result.value) {
        setCanonicalPlan(result.value);
        setSavedRevision(result.value.revision);
        setPlanLocked(false);
        setAddNotice({ kind: "saved", message: "Current plan reloaded." });
        router.refresh();
        return;
      }
      setAddNotice({ kind: "locked", message: result.message });
    } catch {
      setAddNotice({
        kind: "locked",
        message: "The current plan could not be read. Reload before trying again.",
      });
    } finally {
      setReloadPending(false);
    }
  }

  const planEditor =
    budget !== null ? (
      <>
        {budget.plan.categories.length === 0 ? (
          <p className="mt-3 rounded-xl border border-dashed border-line p-3 text-sm text-muted">
            No Expense categories exist, so there is nothing to plan yet.{" "}
            <Link
              className="font-semibold text-accent-text underline underline-offset-4"
              href="/settings"
            >
              Create an Expense category in Settings
            </Link>
            .
          </p>
        ) : null}
        <BudgetPlanEditor
          busy={addPendingId !== null}
          categoryGroups={categoryGroups}
          groupsUnavailable={groupsUnavailable}
          locked={planLocked}
          onDirtyChange={setPlanDirty}
          onLockedChange={setPlanLocked}
          onPendingChange={setEditorPending}
          onSaveHandle={(save) => {
            savePlanRef.current = save;
          }}
          onSaved={(snapshot) => {
            setCanonicalPlan(snapshot);
            setSavedRevision(snapshot.revision);
          }}
          plan={currentPlan ?? budget.plan}
        />
      </>
    ) : null;

  return (
    <section
      aria-labelledby="budgets-title"
      className="mt-5 rounded-[1.75rem] border border-line bg-surface p-4 card-shadow sm:p-5"
    >
      <BudgetsHeader />

      {budget === null ? (
        <div className="mt-3 rounded-xl border border-warning-line bg-warning-soft p-3">
          <p className="text-sm leading-6 text-warning-ink" role="alert">
            {budgetErrorMessage(errorKind)}
          </p>
          <p className="mt-1 text-xs leading-5 text-warning-ink">
            The existing Overview report and its filters are retained and unaffected. Missing budget
            data is never shown as an empty plan or zero spending.
          </p>
          <div className="mt-2 flex flex-wrap items-center gap-2">
            <Link
              className="inline-flex min-h-10 items-center rounded-full border border-warning-line bg-surface px-4 text-sm font-bold text-warning-ink"
              href={budgetsHref(state)}
            >
              Retry Budgets
            </Link>
            {recoveredPlan === null ? (
              <button
                className="min-h-10 rounded-full border border-warning-line bg-surface px-4 text-sm font-bold text-warning-ink disabled:opacity-60"
                disabled={recoveryPending}
                onClick={async () => {
                  setRecoveryPending(true);
                  setRecoveryMessage(null);
                  try {
                    const result = await readBudgetPlanAction();
                    if (result.ok && result.value) {
                      setRecoveredPlan(result.value);
                      return;
                    }
                    setRecoveryMessage(result.message);
                  } catch {
                    setRecoveryMessage(
                      "The saved plan could not be read. This is not an empty plan.",
                    );
                  } finally {
                    setRecoveryPending(false);
                  }
                }}
                type="button"
              >
                {recoveryPending ? "Loading plan…" : "Load plan without comparison"}
              </button>
            ) : null}
          </div>
          {recoveryMessage ? (
            <p className="mt-2 text-sm text-warning-ink" role="alert">
              {recoveryMessage}
            </p>
          ) : null}
          {recoveredPlan ? (
            <>
              <p className="mt-3 rounded-xl border border-warning-line bg-surface p-2 text-xs leading-5 text-warning-ink">
                Only the saved standing plan is shown. No comparison, recorded spending or coverage
                values are available for this read.
              </p>
              <BudgetPlanEditor
                categoryGroups={categoryGroups}
                groupsUnavailable={groupsUnavailable}
                onSaved={setRecoveredPlan}
                plan={recoveredPlan}
              />
            </>
          ) : null}
        </div>
      ) : (
        <>
          {budget.status === "unsupported_period" ? (
            <>
              {planEditor}
              <UnsupportedPanel
                budget={budget}
                returnContext={returnContext}
                starts={starts}
                startsError={startsError}
                state={state}
              />
            </>
          ) : (
            <>
              {planEditor}
              <PeriodLine comparison={budget.comparison!} />
              {state.accounts?.length || state.category || state.merchantTag || state.direction ? (
                <p className="mt-1 rounded-xl border border-line bg-page p-2 text-xs leading-5 text-muted">
                  Overview filters are active, but they do not affect this comparison or its
                  transaction links.
                </p>
              ) : null}
              {addNotice ? (
                <div
                  className={
                    addNotice.kind === "saved"
                      ? "mt-3 rounded-xl border border-line bg-page p-2 text-xs leading-5 text-muted"
                      : "mt-3 rounded-xl border border-warning-line bg-warning-soft p-2 text-xs leading-5 text-warning-ink"
                  }
                  role={addNotice.kind === "saved" ? "status" : "alert"}
                >
                  <p>{addNotice.message}</p>
                  {addNotice.kind === "locked" ? (
                    <button
                      className="mt-1 min-h-9 rounded-full border border-warning-line bg-surface px-3 text-xs font-bold text-warning-ink disabled:opacity-60"
                      disabled={reloadPending}
                      onClick={() => void reloadPlan()}
                      type="button"
                    >
                      {reloadPending ? "Reloading…" : "Reload current plan"}
                    </button>
                  ) : null}
                </div>
              ) : null}
              {comparisonStale ? (
                <div
                  className="mt-3 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm leading-6 text-warning-ink"
                  role="alert"
                >
                  <p className="font-semibold">The current plan differs from this comparison.</p>
                  <p className="mt-1">
                    Amounts are hidden rather than blending different plans; a reloaded read is not
                    a report that an earlier save succeeded.{" "}
                    <Link
                      className="font-bold underline underline-offset-4"
                      href={budgetsHref(state)}
                    >
                      Reload the comparison
                    </Link>
                    .
                  </p>
                </div>
              ) : (
                <>
                  {planDirty ? (
                    <div className="mt-3 rounded-xl border border-warning-line bg-warning-soft p-3 text-sm leading-6 text-warning-ink">
                      <p role="status">
                        This comparison shows the saved plan. You have unsaved plan changes in the
                        standing plan editor; save them to update the chart, totals and difference.
                      </p>
                      <button
                        className="mt-2 min-h-10 rounded-full border border-warning-line bg-surface px-3 text-sm font-bold text-warning-ink disabled:opacity-60"
                        disabled={editorPending || planLocked || addPendingId !== null}
                        onClick={() => savePlanRef.current?.()}
                        type="button"
                      >
                        {editorPending ? "Saving…" : "Save plan changes"}
                      </button>
                    </div>
                  ) : null}
                  <PlannedTotalCard comparison={budget.comparison!} />
                  <PlanChart
                    categoryGroups={categoryGroups}
                    comparison={budget.comparison!}
                    plan={currentPlan ?? budget.plan}
                  />
                  <ComparisonBody
                    addPendingId={addPendingId}
                    comparison={budget.comparison!}
                    editBusy={editorPending}
                    onAddToPlan={(categoryId, name, amount) =>
                      void addToPlan(categoryId, name, amount)
                    }
                    plan={currentPlan ?? budget.plan}
                    planLocked={planLocked}
                    returnContext={returnContext}
                    state={state}
                  />
                </>
              )}
            </>
          )}
        </>
      )}
    </section>
  );
}
