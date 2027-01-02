import Link from "next/link";

import type {
  Category,
  FinancialAccount,
  MerchantTag,
  ReportResponse,
  SalaryCycleBoundary,
} from "@/lib/server/backend-client";
import { canonicalAccountIds, reportingHref } from "@/lib/reporting-state";
import { accountFilterLabel } from "@/lib/account-label";
import FilterForm from "./filter-form";
import { cyclesHref } from "./reporting-links";
import type { ReportingState } from "@/lib/reporting-state";

type PeriodControlsProps = {
  state: ReportingState;
  report: ReportResponse | null;
  today: string;
  accounts: FinancialAccount[];
  categories: Category[];
  tags: MerchantTag[];
  starts: SalaryCycleBoundary[];
  basePath?: string;
  showFilters?: boolean;
  /** Hide Last 3/6/12-month shortcuts on surfaces such as Budgets that reject multi-month periods. */
  showMultiMonthPresets?: boolean;
  /** Extra validated navigation-only address parameters to carry on choices. */
  preserve?: Record<string, string>;
};

function HiddenPeriod({
  state,
  includePeriod = true,
  includeCustomDates = true,
  includeCycleStart = true,
}: {
  state: ReportingState;
  includePeriod?: boolean;
  includeCustomDates?: boolean;
  includeCycleStart?: boolean;
}) {
  return (
    <>
      {includePeriod && state.mode !== "salary_cycle" ? (
        <input name="mode" type="hidden" value={state.mode} />
      ) : null}
      {includePeriod && state.mode === "calendar" && state.preset ? (
        <input name="preset" type="hidden" value={state.preset} />
      ) : null}
      {includePeriod && state.mode === "calendar" && state.preset === "month" && state.month ? (
        <input name="month" type="hidden" value={state.month} />
      ) : null}
      {includePeriod && state.mode === "custom" && includeCustomDates ? (
        <>
          <input name="start_date" type="hidden" value={state.start} />
          <input name="end_date" type="hidden" value={state.end} />
        </>
      ) : null}
      {includePeriod && state.mode === "salary_cycle" && state.cycleStartId && includeCycleStart ? (
        <input name="cycle_start_id" type="hidden" value={state.cycleStartId} />
      ) : null}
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

function withPreserve(href: string, preserve?: Record<string, string>): string {
  if (!preserve || Object.keys(preserve).length === 0) {
    return href;
  }
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(preserve)) {
    params.set(key, value);
  }
  const separator = href.includes("?") ? "&" : "?";
  return `${href}${separator}${params.toString()}`;
}

function PreservedInputs({ preserve }: { preserve?: Record<string, string> }) {
  if (!preserve) {
    return null;
  }
  return (
    <>
      {Object.entries(preserve).map(([name, value]) => (
        <input key={name} name={name} type="hidden" value={value} />
      ))}
    </>
  );
}

const PRESETS = [
  ["month_to_date", "Month to date"],
  ["previous_month", "Previous month"],
  ["last_three_months", "Last 3 months"],
  ["last_six_months", "Last 6 months"],
  ["last_twelve_months", "Last 12 months"],
] as const;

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

function longDate(value: string): string {
  const [year, month, day] = value.split("-");
  const monthLabel = SHORT_MONTHS[Number(month) - 1];
  if (!year || !monthLabel || !day) {
    return value;
  }
  return `${day.padStart(2, "0")} ${monthLabel} ${year}`;
}

function PeriodHeading({ report }: { report: ReportResponse }) {
  const period = report.period;
  if (!period) {
    return null;
  }
  return (
    <section
      className="rounded-[1.25rem] border border-line bg-surface p-3"
      aria-label="Selected period"
    >
      <p className="text-sm font-semibold text-ink">
        {period.label}: {longDate(period.start_date)} to {longDate(period.end_date)}
        {period.is_partial ? " · Partial period" : ""}
        {period.is_future ? " · Future period" : ""}
        {period.is_open_salary_cycle ? " · Open cycle to date" : ""}
      </p>
      {period.note ? <p className="mt-1 text-xs text-muted">{period.note}</p> : null}
    </section>
  );
}

export default function PeriodControls({
  state,
  report,
  today,
  accounts,
  categories,
  tags,
  starts,
  basePath = "/home",
  showFilters = true,
  showMultiMonthPresets = true,
  preserve,
}: PeriodControlsProps) {
  const activeAccounts = canonicalAccountIds(state.accounts).map((id) => ({
    id,
    account: accounts.find((item) => item.id === id),
  }));
  const activeCategory = categories.find((category) => category.id === state.category);
  const activeTag = tags.find((tag) => tag.id === state.merchantTag);
  const visiblePresets = showMultiMonthPresets
    ? PRESETS
    : PRESETS.filter(([preset]) => preset === "month_to_date" || preset === "previous_month");

  return (
    <section aria-labelledby="period-controls-title" className="mt-6 space-y-4">
      <h2 className="sr-only" id="period-controls-title">
        Reporting period and filters
      </h2>

      <div className="finance-unboxed">
        <div className="flex flex-wrap items-center gap-2">
          <span className="text-xs font-bold tracking-[0.14em] text-muted uppercase">Period</span>
          <Link
            aria-current={state.mode === "salary_cycle" ? "page" : undefined}
            className={
              state.mode === "salary_cycle"
                ? "rounded-full bg-ink px-4 py-2 text-sm font-semibold text-page"
                : "rounded-full border border-line px-4 py-2 text-sm font-semibold text-ink transition hover:bg-elevated"
            }
            href={withPreserve(
              reportingHref(
                {
                  ...state,
                  mode: "salary_cycle",
                  preset: undefined,
                  month: undefined,
                  start: undefined,
                  end: undefined,
                },
                {},
                basePath,
              ),
              basePath === "/home" ? { ...preserve, mode: "salary_cycle" } : preserve,
            )}
          >
            Salary cycle
          </Link>
          {visiblePresets.map(([preset, label]) => (
            <Link
              aria-current={
                state.mode === "calendar" && state.preset === preset ? "page" : undefined
              }
              className={
                state.mode === "calendar" && state.preset === preset
                  ? "rounded-full bg-ink px-4 py-2 text-sm font-semibold text-page"
                  : "rounded-full border border-line px-4 py-2 text-sm font-semibold text-ink transition hover:bg-elevated"
              }
              href={withPreserve(
                reportingHref(
                  {
                    ...state,
                    mode: "calendar",
                    preset,
                    month: undefined,
                    start: undefined,
                    end: undefined,
                    cycleStartId: undefined,
                  },
                  {},
                  basePath,
                ),
                preserve,
              )}
              key={preset}
            >
              {label}
            </Link>
          ))}
          <Link
            className="ml-auto inline-flex items-center gap-1.5 rounded-full border border-accent-soft-line bg-accent-soft px-3 py-2 text-xs font-semibold text-accent-soft-ink transition hover:border-accent-text"
            href={cyclesHref(state)}
          >
            Manage salary cycles
          </Link>
        </div>
        <form action={basePath} className="mt-3 flex flex-wrap items-end gap-2" method="get">
          <HiddenPeriod includePeriod={false} state={state} />
          <PreservedInputs preserve={preserve} />
          <input name="mode" type="hidden" value="calendar" />
          <input name="preset" type="hidden" value="month" />
          <label className="text-sm font-semibold text-ink" htmlFor="calendar-month-select">
            Calendar month
          </label>
          <input
            className="min-h-10 rounded-xl border border-line bg-page px-3 text-sm text-ink"
            defaultValue={
              state.mode === "calendar" && state.preset === "month"
                ? state.month
                : today.slice(0, 7)
            }
            id="calendar-month-select"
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

        {state.mode === "salary_cycle" && starts.length > 0 ? (
          <form action={basePath} className="mt-3 flex flex-wrap items-end gap-2" method="get">
            <HiddenPeriod includeCycleStart={false} state={state} />
            <PreservedInputs preserve={preserve} />
            <label className="text-sm font-semibold text-ink" htmlFor="cycle-start-select">
              Confirmed start
            </label>
            <select
              className="min-h-10 rounded-xl border border-line bg-page px-3 text-sm text-ink"
              defaultValue={state.cycleStartId ?? starts[0]?.id}
              id="cycle-start-select"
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
              className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page"
              type="submit"
            >
              View cycle
            </button>
          </form>
        ) : null}

        {state.mode === "custom" || state.mode === "calendar" ? (
          <form action={basePath} className="mt-3 flex flex-wrap items-end gap-2" method="get">
            <HiddenPeriod includePeriod={false} state={state} />
            <PreservedInputs preserve={preserve} />
            <input name="mode" type="hidden" value="custom" />
            <label className="text-sm font-semibold text-ink" htmlFor="custom-start">
              Start
            </label>
            <input
              className="min-h-10 rounded-xl border border-line bg-page px-3 text-sm text-ink"
              defaultValue={state.start ?? report?.period?.start_date ?? today}
              id="custom-start"
              name="start_date"
              type="date"
            />
            <label className="text-sm font-semibold text-ink" htmlFor="custom-end">
              End
            </label>
            <input
              className="min-h-10 rounded-xl border border-line bg-page px-3 text-sm text-ink"
              defaultValue={state.end ?? report?.period?.end_date ?? today}
              id="custom-end"
              name="end_date"
              type="date"
            />
            <button
              className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page"
              type="submit"
            >
              Use dates
            </button>
          </form>
        ) : null}
      </div>

      {report ? <PeriodHeading report={report} /> : null}

      {showFilters && report ? (
        <FilterForm
          accounts={accounts}
          categories={categories}
          key={[
            state.accounts?.join(",") ?? "",
            state.category ?? "",
            state.merchantTag ?? "",
            state.direction ?? "",
          ].join("|")}
          state={state}
          tags={tags}
        />
      ) : null}

      <div className="flex flex-wrap gap-2" aria-label="Active filters">
        {activeAccounts.map(({ id, account: activeAccount }) => {
          const remainingAccounts = activeAccounts
            .map((entry) => entry.id)
            .filter((accountId) => accountId !== id);
          return (
            <Link
              className="rounded-full border border-accent-soft-line bg-accent-soft px-3 py-1 text-xs font-semibold text-accent-soft-ink"
              href={withPreserve(
                reportingHref(
                  {
                    ...state,
                    accounts: remainingAccounts.length > 0 ? remainingAccounts : undefined,
                  },
                  {},
                  basePath,
                ),
                preserve,
              )}
              key={id}
            >
              Account: {activeAccount ? accountFilterLabel(activeAccount) : id} ×
            </Link>
          );
        })}
        {activeCategory ? (
          <Link
            className="rounded-full border border-accent-soft-line bg-accent-soft px-3 py-1 text-xs font-semibold text-accent-soft-ink"
            href={withPreserve(
              reportingHref({ ...state, category: undefined }, {}, basePath),
              preserve,
            )}
          >
            Category: {activeCategory.display_name} ×
          </Link>
        ) : null}
        {state.merchantTag ? (
          <Link
            className="rounded-full border border-accent-soft-line bg-accent-soft px-3 py-1 text-xs font-semibold text-accent-soft-ink"
            href={withPreserve(
              reportingHref({ ...state, merchantTag: undefined }, {}, basePath),
              preserve,
            )}
          >
            Tag: {activeTag?.display_name ?? "Untagged"} ×
          </Link>
        ) : null}
        {state.direction ? (
          <Link
            className="rounded-full border border-accent-soft-line bg-accent-soft px-3 py-1 text-xs font-semibold text-accent-soft-ink"
            href={withPreserve(
              reportingHref({ ...state, direction: undefined }, {}, basePath),
              preserve,
            )}
          >
            Direction: {state.direction} ×
          </Link>
        ) : null}
      </div>
    </section>
  );
}
