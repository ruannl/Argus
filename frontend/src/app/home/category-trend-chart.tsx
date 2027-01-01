"use client";

import Link from "next/link";
import { useState } from "react";

import type {
  ReportCategoryTrend,
  ReportCategoryTrendCategory,
  ReportCategoryTrendChange,
  ReportCategoryTrendComparison,
  ReportCategoryTrendMonth,
} from "@/lib/server/backend-client";
import type { ReportingState } from "@/lib/reporting-state";
import {
  compareMoneyDescending,
  formatMoney,
  formatPercentage,
  isZeroAmount,
  sumMoney,
} from "@/lib/money-format";

import { transactionHref } from "./reporting-links";
import { TREND_RANGES, useTrendRange, type TrendRange } from "./trend-range";

function compactMoney(amount: string | null) {
  return amount === null ? "—" : formatMoney(amount).replace(/\.00$/, "");
}

function headlineChange(change?: ReportCategoryTrendChange) {
  if (change?.current_amount == null || change.prior_amount == null) return null;
  const percentage = formatPercentage(change.change_percentage);
  switch (change.state) {
    case "increase":
    case "decrease":
      return (
        percentage && `${change.state === "increase" ? "↑" : "↓"} ${percentage.replace(/^-/, "")}`
      );
    case "unchanged":
      return percentage;
    case "new_spending":
      return "New spending";
    case "no_spending":
      return "No spending";
    default:
      return null;
  }
}

type SelectedCategory = ReportCategoryTrendCategory & {
  selectedMonths: ReportCategoryTrendCategory["months"];
  selectedTotal: string;
  color: string;
};

const COVERAGE_LABELS: Record<ReportCategoryTrendMonth["coverage"], string> = {
  covered: "Covered",
  partial: "Partial coverage",
  uncovered: "No statement coverage",
};

/**
 * Eight distinguishable series colours, defined per theme in the finance
 * stylesheet. Categories beyond the eighth repeat the palette in a fixed
 * order; the legend, tooltips and table keep each category separately named.
 */
const SERIES_COLORS = [
  "var(--chart-1)",
  "var(--chart-2)",
  "var(--chart-3)",
  "var(--chart-4)",
  "var(--chart-5)",
  "var(--chart-6)",
  "var(--chart-7)",
  "var(--chart-8)",
];

function centsOf(value: string): bigint | null {
  const match = /^(-?)(\d+)(?:\.(\d{1,2}))?$/.exec(value.trim());
  if (!match) {
    return null;
  }
  const [, sign, whole, fraction = "0"] = match;
  const cents = BigInt(whole) * BigInt(100) + BigInt(fraction.padEnd(2, "0").slice(0, 2));

  return sign === "-" ? -cents : cents;
}

export function barHeight(amount: string, maximum: string): string {
  const value = centsOf(amount);
  const max = centsOf(maximum);
  if (value === null || max === null || max <= BigInt(0)) {
    return "0%";
  }
  const basisPoints = (value * BigInt(10_000)) / max;
  const clamped =
    basisPoints < BigInt(0)
      ? BigInt(0)
      : basisPoints > BigInt(10_000)
        ? BigInt(10_000)
        : basisPoints;

  return `${Number(clamped) / 100}%`;
}

function moneyFromCents(cents: bigint): string {
  const whole = cents / BigInt(100);
  const fraction = (cents % BigInt(100)).toString().padStart(2, "0");
  return formatMoney(`${whole}.${fraction}`);
}

function axisMoneyLabels(maximum: string): readonly [string, string, string] {
  const max = centsOf(maximum) ?? BigInt(0);
  const positive = max > BigInt(0) ? max : BigInt(0);
  const middle = (positive + BigInt(1)) / BigInt(2);
  return [moneyFromCents(positive), moneyFromCents(middle), formatMoney("0.00")];
}

function selectedCategories(trend: ReportCategoryTrend, monthCount: number): SelectedCategory[] {
  const offset = Math.max(0, trend.months.length - monthCount);
  return trend.categories
    .map((category, index) => {
      const selectedMonths = category.months.slice(offset);
      return {
        ...category,
        selectedMonths,
        selectedTotal: sumMoney(selectedMonths.map((month) => month.amount)),
        color: SERIES_COLORS[index % SERIES_COLORS.length],
      };
    })
    .filter((category) => category.selectedMonths.some((month) => month.count > 0));
}

function rangeLabel(range: TrendRange, salaryCycles: boolean): string {
  return `${range} ${salaryCycles ? "salary cycles" : "months"}`;
}

function categoryLabel(category: SelectedCategory): string {
  return category.is_archived ? `${category.display_name} (archived)` : category.display_name;
}

const SHORT_MONTHS = [
  "Jan",
  "Feb",
  "Mar",
  "Apr",
  "May",
  "Jun",
  "Jul",
  "Aug",
  "Sep",
  "Oct",
  "Nov",
  "Dec",
] as const;

function periodRange(start: string, end: string): string {
  const parts = (value: string) => {
    const [year, month, day] = value.split("-").map(Number);
    return { year, month, day };
  };
  const from = parts(start);
  const to = parts(end);
  const startMonth = SHORT_MONTHS[from.month - 1];
  const endMonth = SHORT_MONTHS[to.month - 1];
  if (from.year === to.year && from.month === to.month) {
    return `${from.day}–${to.day} ${endMonth} ${to.year}`;
  }
  if (from.year === to.year) {
    return `${from.day} ${startMonth} – ${to.day} ${endMonth} ${to.year}`;
  }
  return `${from.day} ${startMonth} ${from.year} – ${to.day} ${endMonth} ${to.year}`;
}

function ComparisonHeading({ comparison }: { comparison?: ReportCategoryTrendComparison }) {
  if (!comparison) {
    return <span>No comparison available</span>;
  }
  const { current_period: current, prior_period: prior } = comparison;
  if (!prior) {
    return (
      <span>
        {comparison.unavailable_reason === "insufficient_salary_boundaries"
          ? "No previous confirmed cycle"
          : "No previous period to compare"}
      </span>
    );
  }

  const missingFrom =
    comparison.current_coverage !== "covered" && comparison.prior_coverage !== "covered"
      ? "both periods"
      : comparison.current_coverage !== "covered"
        ? "the current period"
        : "the previous period";
  return (
    <>
      <span className="block">{`vs ${periodRange(prior.start_date, prior.end_date)}`}</span>
      {current?.is_partial ? (
        <>
          <span className="block">{`To date: ${periodRange(current.start_date, current.end_date)}`}</span>
          {current.is_open_salary_cycle ? (
            <span className="block">Open cycle through today vs full previous cycle.</span>
          ) : (
            <span className="block">
              {comparison.shorter_prior
                ? "Previous month capped at its last day."
                : "Same elapsed days"}
            </span>
          )}
        </>
      ) : null}
      {comparison.availability === "incomplete_coverage" ? (
        <span className="block font-medium text-ink">{`Missing coverage: ${missingFrom}`}</span>
      ) : comparison.unavailable_reason === "no_prior_data" ? (
        <span className="block font-medium text-ink">
          No included transactions in the previous period.
        </span>
      ) : null}
    </>
  );
}

function ChangeValue({
  change,
  comparison,
}: {
  change?: ReportCategoryTrendChange;
  comparison?: ReportCategoryTrendComparison;
}) {
  // Old backend responses can omit either new object. Do not derive a substitute
  // from the full-period amounts, which may use different dates.
  const state =
    !change || !comparison
      ? "unavailable"
      : comparison.availability === "available"
        ? change.state
        : comparison.availability;
  const percentage = formatPercentage(change?.change_percentage ?? null);
  const current = centsOf(change?.current_amount ?? "");
  const prior = centsOf(change?.prior_amount ?? "");
  if (
    percentage !== null &&
    current !== null &&
    prior !== null &&
    (state === "increase" || state === "decrease")
  ) {
    const increased = state === "increase";
    const difference = moneyFromCents(current > prior ? current - prior : prior - current);
    return (
      <span
        className={`whitespace-nowrap font-semibold ${increased ? "text-chart-in" : "text-chart-out"}`}
      >
        <span className="sr-only">{increased ? "Spending increased" : "Spending decreased"} </span>
        <span aria-hidden="true">{increased ? "↑" : "↓"}</span> {difference} (
        <span>{`${increased ? "+" : "−"}${percentage.replace(/^-/, "")}`}</span>)
      </span>
    );
  }
  if (percentage !== null && state === "unchanged") {
    return (
      <span className="font-semibold text-ink">
        <span className="sr-only">Spending unchanged </span>
        {formatMoney("0.00")} (<span>{percentage}</span>)
      </span>
    );
  }

  if (state === "new_spending" || state === "no_spending") {
    return (
      <span className="font-medium text-ink">
        {state === "new_spending" ? "New spending" : "No spending"}
      </span>
    );
  }

  return (
    <span className="text-muted">
      <span aria-hidden="true">—</span>
      <span className="sr-only">No comparison available; see period heading</span>
    </span>
  );
}

function sliceAmount(amount: string, coverage: ReportCategoryTrendComparison["current_coverage"]) {
  return coverage !== "covered" && isZeroAmount(amount)
    ? "No recorded amount"
    : formatMoney(amount);
}

function PeriodChange({
  comparison,
  change,
  label,
  firstDisplayed,
}: {
  comparison?: ReportCategoryTrendComparison;
  change?: ReportCategoryTrendChange;
  label: string;
  firstDisplayed: boolean;
}) {
  const current = change?.current_amount;
  const prior = change?.prior_amount;
  const isMatchedMonth =
    comparison?.current_period?.mode === "calendar" && comparison.current_period.is_partial;

  return (
    <div className="mt-1">
      <ChangeValue change={change} comparison={comparison} />
      {(firstDisplayed || isMatchedMonth) &&
      comparison?.prior_period &&
      current != null &&
      prior != null ? (
        <details className="mt-1 text-muted">
          <summary className="cursor-pointer underline underline-offset-2">
            Compared amounts<span className="sr-only"> for {label}</span>
          </summary>
          <dl className="mt-1">
            <dt>Current slice</dt>
            <dd className="font-semibold whitespace-nowrap text-ink">
              {sliceAmount(current, comparison.current_coverage)}
            </dd>
            <dt>Previous slice</dt>
            <dd className="font-semibold whitespace-nowrap text-ink">
              {sliceAmount(prior, comparison.prior_coverage)}
            </dd>
          </dl>
        </details>
      ) : null}
    </div>
  );
}

export default function CategoryTrendChart({
  trend,
  state,
}: {
  trend: ReportCategoryTrend;
  state: ReportingState;
}) {
  const { range, setRange } = useTrendRange();
  const [tip, setTip] = useState<number | null>(null);
  const [focusId, setFocusId] = useState<string | null>(null);
  const salaryCycles = state.mode === "salary_cycle";
  const monthCount = Math.min(range, trend.months.length);
  const months = trend.months.slice(-monthCount);
  const available = selectedCategories(trend, monthCount);
  const focused = available.find((category) => category.id === focusId);
  const categories = focused ? [focused] : available;
  const totals = months.map((month, index) => {
    const cells = categories.map((category) => category.selectedMonths[index]);
    return month.coverage !== "covered" && !cells.some((cell) => cell.count > 0)
      ? null
      : sumMoney(cells.map((cell) => cell.amount));
  });
  const values = categories.flatMap((category) =>
    category.selectedMonths.map((cell) => cell.amount),
  );
  const maximum = values.reduce<string>(
    (max, value) => (value && compareMoneyDescending(value, max) < 0 ? value : max),
    "0.00",
  );
  const columnWidth = Math.max(salaryCycles ? 7 : 3, categories.length * 0.65);
  const hasData = categories.length > 0;
  const axisLabels = axisMoneyLabels(maximum);
  const latest = months[months.length - 1];
  const change = focused ? focused.selectedMonths.at(-1)?.change : latest?.total_change;
  const delta = latest?.comparison?.availability === "available" ? headlineChange(change) : null;
  const prior = latest?.comparison?.prior_period;
  const complete = months.every((month) => month.coverage === "covered");
  const scope = focused ? categoryLabel(focused) : "All categories";
  const periodAmounts = (index: number) =>
    categories.map((category) => {
      const cell = category.selectedMonths[index];
      return {
        category,
        amount:
          !cell.count && months[index].coverage !== "covered" ? "—" : formatMoney(cell.amount),
      };
    });

  return (
    <section
      aria-labelledby="category-trend-title"
      className="spending-card mt-5 border border-line bg-surface text-ink"
    >
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-semibold text-ink" id="category-trend-title">
            Category spending trend
          </h2>
          <p className="mt-1 text-[13px] leading-5 text-muted">
            {state.accounts?.length ? "Selected accounts" : "All accounts"}
            {latest && ` · ${months.length > 1 ? `${months[0].label} – ` : ""}${latest.label}`}
            {latest && (complete ? " · Complete statements" : " · Incomplete statements")}
          </p>
        </div>
        <div aria-label="Category trend range" className="spending-switch" role="group">
          {TREND_RANGES.map((option) => (
            <button
              aria-pressed={range === option}
              aria-label={rangeLabel(option, salaryCycles)}
              key={option}
              onClick={() => setRange(option)}
              type="button"
            >
              <span>
                {option} <span className="spending-unit">{salaryCycles ? "cycles" : "months"}</span>
                <span className="spending-short-unit">{salaryCycles ? "cyc" : "mo"}</span>
              </span>
            </button>
          ))}
        </div>
      </div>

      {hasData ? (
        <>
          <div className="spending-toolbar border-t border-line">
            <div aria-live="polite">
              <p className="text-[13px] text-muted">
                {latest.label} spending{latest.is_partial ? " to date" : ""} · {scope}
              </p>
              <div className="flex flex-wrap items-center gap-x-2.5 gap-y-1">
                <strong className="text-[clamp(25px,3vw,30px)] tracking-[-0.04em] tabular-nums">
                  {compactMoney(totals[months.length - 1])}
                </strong>
                {delta && prior ? (
                  <>
                    <span className="spending-delta">{delta}</span>
                    <span className="text-[13px] text-muted">
                      vs <span>{periodRange(prior.start_date, prior.end_date)}</span>
                    </span>
                  </>
                ) : latest.coverage !== "covered" ? (
                  <span className="text-[13px] text-muted">{COVERAGE_LABELS[latest.coverage]}</span>
                ) : null}
              </div>
            </div>
          </div>
          <div className="spending-layout">
            <div className="relative min-w-0">
              <div
                className="overflow-x-auto py-4"
                role="region"
                aria-label={`Grouped spending chart: ${scope}`}
                tabIndex={0}
              >
                <div style={{ minWidth: `${months.length * columnWidth + 4}rem` }}>
                  <div className="flex items-start gap-2">
                    <div
                      aria-hidden="true"
                      className="relative h-[250px] shrink-0 text-right text-[11px] leading-none text-muted tabular-nums"
                      style={{ minWidth: `${axisLabels[0].length}ch` }}
                    >
                      <span className="chart-axis-label absolute top-0 right-0 -translate-y-1/2">
                        {axisLabels[0]}
                      </span>
                      <span className="chart-axis-label absolute top-1/2 right-0 -translate-y-1/2">
                        {axisLabels[1]}
                      </span>
                      <span className="chart-axis-label absolute right-0 bottom-0 translate-y-1/2">
                        {axisLabels[2]}
                      </span>
                    </div>
                    <div className="relative min-w-0 flex-1">
                      <div className="pointer-events-none absolute inset-x-0 top-0 h-[250px] opacity-15">
                        <span className="chart-axis-line absolute inset-x-0 top-0" />
                        <span className="absolute inset-x-0 top-1/4 border-t border-dashed border-ink" />
                        <span className="chart-axis-line absolute inset-x-0 top-1/2" />
                        <span className="absolute inset-x-0 top-3/4 border-t border-dashed border-ink" />
                        <span className="chart-axis-line absolute inset-x-0 top-full" />
                      </div>
                      <div
                        className="relative grid items-start"
                        style={{ gridTemplateColumns: `repeat(${months.length}, minmax(0, 1fr))` }}
                      >
                        {months.map((month, monthIndex) => (
                          <div key={month.start_date} className="relative">
                            <button
                              type="button"
                              className="spending-target absolute inset-0 z-10 w-full"
                              aria-label={`${month.label}: ${periodAmounts(monthIndex)
                                .map(
                                  ({ category, amount }) => `${categoryLabel(category)} ${amount}`,
                                )
                                .join(
                                  ", ",
                                )}. Total ${compactMoney(totals[monthIndex])}. ${COVERAGE_LABELS[month.coverage]}`}
                              onMouseEnter={() => setTip(monthIndex)}
                              onMouseLeave={() => setTip(null)}
                              onFocus={() => setTip(monthIndex)}
                              onBlur={() => setTip(null)}
                              onClick={() => setTip(monthIndex)}
                              onKeyDown={(event) => {
                                if (event.key === "Escape") setTip(null);
                              }}
                            />
                            <div
                              aria-hidden="true"
                              className="mx-auto flex h-[250px] w-[68%] items-end justify-center gap-[2px]"
                            >
                              {categories.map((category) => {
                                const cell = category.selectedMonths[monthIndex];
                                return (
                                  <span
                                    className="max-w-[26px] flex-1 rounded-t-[5px]"
                                    key={`${category.id}-${month.start_date}`}
                                    style={{
                                      backgroundColor: category.color,
                                      height: barHeight(cell.amount, maximum),
                                    }}
                                    title={`${month.label} · ${categoryLabel(category)}: ${formatMoney(cell.amount)}`}
                                  />
                                );
                              })}
                            </div>
                            <p
                              aria-hidden="true"
                              className="mt-3 px-1 text-center text-[11px] leading-4 text-muted"
                            >
                              {salaryCycles ? month.label : month.label.replace(/ \d{4}$/, "")}
                              {month.coverage !== "covered" ? " *" : ""}
                            </p>
                          </div>
                        ))}
                      </div>
                    </div>
                  </div>
                </div>
              </div>
              {tip !== null && months[tip] && (
                <div
                  role="tooltip"
                  className={`spending-tip ${tip < months.length / 2 ? "right-0" : "left-0"}`}
                >
                  <strong>
                    {months[tip].label} · {COVERAGE_LABELS[months[tip].coverage]}
                  </strong>
                  {periodAmounts(tip)
                    .slice(0, 6)
                    .map(({ category, amount }) => (
                      <div key={category.id} className="mt-2 flex items-center gap-2">
                        <span
                          className="size-2.5 shrink-0 rounded-[3px]"
                          style={{ backgroundColor: category.color }}
                        />
                        <span className="truncate">{categoryLabel(category)}</span>
                        <span className="ml-auto shrink-0">{amount}</span>
                      </div>
                    ))}
                  {categories.length > 6 && (
                    <p className="mt-2 text-muted">+ {categories.length - 6} more in breakdown</p>
                  )}
                  <div className="mt-2 flex justify-between border-t border-line pt-2 font-semibold">
                    Total <span>{totals[tip] === null ? "—" : formatMoney(totals[tip])}</span>
                  </div>
                </div>
              )}
            </div>
            <div role="group" aria-label="Focus category" className="spending-key">
              <div className="col-span-full mb-2 flex flex-wrap items-center justify-between gap-1">
                <h3 className="font-semibold tracking-tight">
                  {months.length}-{salaryCycles ? "cycle" : "month"} totals
                </h3>
                {focused ? (
                  <button
                    type="button"
                    className="text-accent-text"
                    onClick={() => setFocusId(null)}
                  >
                    All categories
                  </button>
                ) : (
                  <span className="text-[13px] text-muted">Select to isolate</span>
                )}
              </div>
              <div className="spending-list">
                {available.map((category) => (
                  <button
                    type="button"
                    aria-pressed={focused?.id === category.id}
                    onClick={() => setFocusId(focused?.id === category.id ? null : category.id)}
                    className="spending-item"
                    key={`legend-${category.id}`}
                  >
                    <span
                      aria-hidden="true"
                      className="h-2.5 w-2.5 shrink-0 rounded-sm"
                      style={{ backgroundColor: category.color }}
                    />
                    <span>{categoryLabel(category)}</span>
                    <span className="ml-auto font-semibold tabular-nums">
                      {compactMoney(category.selectedTotal)}
                    </span>
                  </button>
                ))}
              </div>
            </div>
          </div>

          <details className="mt-6 border-t border-line pt-3">
            <summary className="cursor-pointer p-1.5 text-[13px] font-semibold text-accent-text">
              Detailed breakdown
            </summary>
            <p className="mt-2 text-xs leading-5 text-muted">
              Included Money out uses only the account filter. Missing statement dates are not zero
              spending. Below each amount, change compares that period with the one before it. Green
              up means spending increased; red down means it decreased. A dash means no comparison;
              see the explanation at the top of that column.
            </p>
            <div
              aria-label="Scrollable category spending table"
              className="spending-scroll mt-2 overflow-x-auto focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-accent-text"
              role="region"
              tabIndex={0}
            >
              <table className="spending-breakdown w-full caption-bottom text-left text-xs">
                <caption className="sr-only">
                  Included Money out by category and {salaryCycles ? "salary cycle" : "month"}, with
                  exact ZAR values, statement coverage and change from the previous period.
                </caption>
                <thead>
                  <tr className="text-muted">
                    <th scope="col">Category</th>
                    {months.map((month) => (
                      <th className="text-right" key={month.start_date} scope="col">
                        {month.label}
                        {month.is_partial ? " · partial" : ""}
                      </th>
                    ))}
                    <th className="text-right" scope="col">
                      Total
                    </th>
                  </tr>
                  <tr className="text-muted">
                    <th className="font-normal" scope="col">
                      Coverage
                    </th>
                    {months.map((month) => (
                      <th
                        className="px-1 text-right font-normal"
                        key={`coverage-${month.start_date}`}
                        scope="col"
                      >
                        {COVERAGE_LABELS[month.coverage]}
                      </th>
                    ))}
                    <th className="text-right font-normal" scope="col">
                      —
                    </th>
                  </tr>
                  <tr className="text-muted">
                    <th className="py-1 pr-3 font-normal align-top" scope="row">
                      Change vs previous period
                    </th>
                    {months.map((month) => (
                      <th
                        className="px-2 py-1 text-right font-normal align-top"
                        key={`comparison-${month.start_date}`}
                        scope="col"
                      >
                        <ComparisonHeading comparison={month.comparison} />
                      </th>
                    ))}
                    <th className="text-right font-normal" scope="col">
                      —
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {categories.map((category) => (
                    <tr className="border-t border-line" key={`table-${category.id}`}>
                      <th className="py-1 pr-3 font-semibold text-ink" scope="row">
                        {categoryLabel(category)}
                      </th>
                      {category.selectedMonths.map((month, index) => (
                        <td
                          className="px-2 py-1 text-right tabular-nums align-top"
                          key={`${category.id}-${month.descriptor.start_date}`}
                        >
                          <div className="category-trend-exact-amount">
                            {month.count > 0 ? (
                              <Link
                                className="underline underline-offset-4"
                                href={transactionHref(month.descriptor, state)}
                              >
                                {formatMoney(month.amount)}
                              </Link>
                            ) : months[index].coverage === "covered" ? (
                              formatMoney(month.amount)
                            ) : (
                              "—"
                            )}
                          </div>
                          <PeriodChange
                            change={month.change}
                            comparison={months[index]?.comparison}
                            firstDisplayed={index === 0}
                            label={`${categoryLabel(category)}, ${months[index]?.label}`}
                          />
                        </td>
                      ))}
                      <td className="category-trend-exact-amount py-1 pl-2 text-right font-semibold tabular-nums text-ink">
                        {formatMoney(category.selectedTotal)}
                      </td>
                    </tr>
                  ))}
                </tbody>
                {!focused && (
                  <tfoot>
                    <tr className="border-t border-line">
                      <th scope="row" className="py-2 text-ink">
                        Total recorded
                      </th>
                      {months.map((month, index) => (
                        <td
                          key={month.start_date}
                          className="px-2 py-2 text-right align-top tabular-nums"
                        >
                          <div className="category-trend-exact-amount font-semibold">
                            {totals[index] === null ? "—" : formatMoney(totals[index])}
                          </div>
                          <PeriodChange
                            comparison={month.comparison}
                            change={month.total_change}
                            firstDisplayed={index === 0}
                            label={`Total, ${month.label}`}
                          />
                        </td>
                      ))}
                      <td className="category-trend-exact-amount pl-2 text-right font-semibold tabular-nums">
                        {formatMoney(
                          sumMoney(categories.map((category) => category.selectedTotal)),
                        )}
                      </td>
                    </tr>
                  </tfoot>
                )}
              </table>
            </div>
          </details>
        </>
      ) : (
        <p className="mt-3 rounded-xl border border-dashed border-line bg-page p-3 text-sm text-muted">
          No recorded included Money out in the last {rangeLabel(range, salaryCycles)}. An absent
          bar is not a claim of zero spending where statement coverage is missing.
        </p>
      )}
      {!complete && (
        <div className="mt-2 flex flex-wrap gap-x-3 text-xs text-muted">
          {months
            .filter((month) => month.coverage !== "covered")
            .map((month) => (
              <span key={month.start_date}>
                *{" "}
                <span>
                  {month.label}: {COVERAGE_LABELS[month.coverage]}
                </span>
              </span>
            ))}
        </div>
      )}
    </section>
  );
}
