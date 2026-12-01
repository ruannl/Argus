import Link from "next/link";

import type {
  BudgetComparison,
  BudgetReportResponse,
  BudgetRequestErrorKind,
} from "@/lib/server/backend-client";
import { formatMoney, isZeroAmount } from "@/lib/money-format";
import { encodeOverviewContext } from "@/lib/reporting-state";
import type { ReportingState } from "@/lib/reporting-state";

type BudgetSummaryCardProps = {
  budget: BudgetReportResponse | null;
  errorKind: BudgetRequestErrorKind | null;
  state: ReportingState;
};

function statusLabel(comparison: BudgetComparison): string {
  const difference = comparison.planned_total.difference;
  const open = comparison.period.is_partial || comparison.period.is_open_salary_cycle;
  if (comparison.period.is_future) {
    return `Plan less recorded activity ${formatMoney(difference)} · future period, no final claim`;
  }
  if (comparison.coverage.partial) {
    return `Plan less recorded activity ${formatMoney(difference)} · coverage incomplete`;
  }
  if (comparison.planned_rows.length === 0) {
    return "No planned categories yet";
  }
  if (isZeroAmount(difference)) {
    return open ? "Matches plan so far" : "Matches plan";
  }
  if (difference.startsWith("-")) {
    return `Overspent by ${formatMoney(difference.slice(1))}${open ? " so far" : ""}`;
  }
  return `Remaining ${formatMoney(difference)}${open ? " so far" : ""}`;
}

function recordedLabel(comparison: BudgetComparison): string {
  const net = comparison.planned_total.actual.net_spending;
  return net.startsWith("-")
    ? `Net refund ${formatMoney(net.slice(1))}`
    : `${formatMoney(net)} net`;
}

/** Carry the summarized period and a navigation-only return context. */
function cardHref(budget: BudgetReportResponse, state: ReportingState): string {
  if (!budget.comparison) {
    return "/budgets";
  }
  const period = budget.comparison.period;
  const params = new URLSearchParams();
  params.set("mode", period.mode);
  if (period.mode === "salary_cycle" && period.cycle_start_id) {
    params.set("cycle_start_id", period.cycle_start_id);
  }
  if (period.mode === "calendar" && period.preset) {
    params.set("preset", period.preset);
    if (period.preset === "month") {
      params.set("month", period.start_date.slice(0, 7));
    }
  }
  if (period.mode === "custom") {
    params.set("start_date", period.start_date);
    params.set("end_date", period.end_date);
  }
  try {
    params.set("overview_context", encodeOverviewContext(state, "home"));
  } catch {
    // A context too large for the address stays omitted; navigation still works.
  }
  return `/budgets?${params.toString()}`;
}

/**
 * Compact entry point on the Overview. It shows only the planned total and the
 * recorded net for the selected period; the plan editor and the full comparison
 * live on the Budgets page.
 */
export default function BudgetSummaryCard({ budget, errorKind, state }: BudgetSummaryCardProps) {
  return (
    <section
      aria-labelledby="budget-summary-title"
      className="mt-5 rounded-[1.5rem] border border-line bg-surface p-4 card-shadow"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-lg font-semibold text-ink" id="budget-summary-title">
          Budgets
        </h2>
        <Link
          className="rounded-full border border-line bg-page px-4 py-2 text-sm font-bold text-ink"
          href={budget ? cardHref(budget, state) : "/budgets"}
        >
          Open Budgets
        </Link>
      </div>

      {budget === null ? (
        <p className="mt-2 text-sm leading-6 text-muted" role="alert">
          {errorKind === "rate_limited"
            ? "Budget amounts could not be refreshed because of rate limiting."
            : "Budget amounts could not be loaded."}{" "}
          The Overview report is unaffected. Open Budgets to retry; missing amounts are never shown
          as an empty plan or zero spending.
        </p>
      ) : budget.status === "unsupported_period" ? (
        <p className="mt-2 text-sm leading-6 text-muted">
          This period cannot be compared in Budgets. Open Budgets and choose a supported period.
        </p>
      ) : budget.comparison === null ? (
        <p className="mt-2 text-sm leading-6 text-muted">
          {budget.plan.categories.some((category) => category.planned_amount !== null)
            ? "Only the saved standing plan is available right now."
            : "No standing plan amounts are saved yet."}{" "}
          Open Budgets to review or edit the plan.
        </p>
      ) : (
        <>
          <p className="mt-1 text-sm text-muted">
            <strong className="font-semibold text-ink">
              {budget.comparison.period.matched_period_label}
            </strong>
            : {budget.comparison.period.start_date} to {budget.comparison.period.end_date}
          </p>
          <dl className="mt-3 flex flex-wrap gap-x-8 gap-y-2">
            <div>
              <dt className="text-xs font-bold tracking-[0.14em] text-muted uppercase">Planned</dt>
              <dd className="mt-0.5 text-lg font-semibold text-ink tabular-nums">
                {formatMoney(budget.comparison.planned_total.planned_amount)}
              </dd>
            </div>
            <div>
              <dt className="text-xs font-bold tracking-[0.14em] text-muted uppercase">Recorded</dt>
              <dd className="mt-0.5 text-lg font-semibold text-ink tabular-nums">
                {recordedLabel(budget.comparison)}
              </dd>
            </div>
            <div>
              <dt className="text-xs font-bold tracking-[0.14em] text-muted uppercase">
                Difference
              </dt>
              <dd className="mt-0.5 text-lg font-semibold text-ink">
                {statusLabel(budget.comparison)}
              </dd>
            </div>
          </dl>
          <p className="mt-2 text-xs leading-5 text-muted">
            All accounts · net of refunds · the full editor and category detail live in Budgets.
          </p>
        </>
      )}
    </section>
  );
}
