import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import BudgetSummaryCard from "@/app/home/budget-summary-card";
import type { BudgetReportResponse } from "@/lib/server/backend-client";
import type { ReportingState } from "@/lib/reporting-state";

const state: ReportingState = {
  view: "summary",
  mode: "calendar",
  preset: "month_to_date",
};

function flow(count: string, out: string, incoming: string, net: string) {
  return { count, money_out: out, money_in: incoming, net_spending: net };
}

function report({
  partial = false,
  future = false,
  plannedRows = true,
  difference = "1800.00",
  net = "3200.00",
}: {
  partial?: boolean;
  future?: boolean;
  plannedRows?: boolean;
  difference?: string;
  net?: string;
} = {}): BudgetReportResponse {
  const zero = flow("0", "0.00", "0.00", "0.00");
  return {
    status: "ready",
    plan: { currency: "ZAR", revision: "4", suggestion_covered_months: "12", categories: [] },
    as_of: "2026-11-20T10:00:00Z",
    today: "2026-11-20",
    time_zone: "Africa/Johannesburg",
    rejection_reason: null,
    comparison: {
      period: {
        mode: "calendar",
        preset: "month_to_date",
        matched_period_label: "Month to date",
        start_date: "2026-11-01",
        end_date: "2026-11-20",
        is_partial: !future,
        is_open_salary_cycle: false,
        is_future: future,
        extends_beyond_today: future,
        cycle_start_id: null,
      },
      scope: "all_accounts",
      coverage: {
        total_days: 20,
        covered_days: partial || future ? 10 : 20,
        covered_percentage: partial || future ? "50.0" : "100.0",
        partial,
        gaps: {
          items: [],
          total: 0,
          page: 1,
          page_size: 25,
          has_more: false,
          next_page: null,
          gap_days: 0,
        },
      },
      imported_row_count: "1",
      visible_row_count: "1",
      included_row_count: "1",
      planned_rows: plannedRows
        ? [
            {
              category_id: "22222222-2222-4222-8222-222222222222",
              planned_amount: "5000.00",
              actual: flow("2", "3600.00", "400.00", net),
              suggestions: zero,
              difference,
              actual_filter: {} as never,
              suggestion_filter: {} as never,
            },
          ]
        : [],
      planned_total: {
        planned_amount: plannedRows ? "5000.00" : "0.00",
        actual: flow("2", "3600.00", "400.00", net),
        difference,
      },
      unplanned_expense_rows: [],
      unplanned_expense_total: { actual: zero, suggestions: zero },
      uncategorised: { recorded: zero, filter: null },
    },
  } as unknown as BudgetReportResponse;
}

describe("Overview Budgets card", () => {
  it("labels a completed comparison and a net refund truthfully", () => {
    render(Summary(report({ difference: "1800.00", net: "3200.00" })));
    expect(screen.getByText("Remaining R 1 800.00 so far")).toBeInTheDocument();
    expect(screen.getByText("R 3 200.00 net")).toBeInTheDocument();
  });

  it("shows a net refund instead of a negative recorded total", () => {
    render(Summary(report({ difference: "5300.00", net: "-300.00" })));
    expect(screen.getByText("Net refund R 300.00")).toBeInTheDocument();
    expect(screen.getByText("Remaining R 5 300.00 so far")).toBeInTheDocument();
  });

  it("uses a neutral difference with its amount when coverage is incomplete", () => {
    render(Summary(report({ partial: true, difference: "1800.00" })));
    expect(
      screen.getByText("Plan less recorded activity R 1 800.00 · coverage incomplete"),
    ).toBeInTheDocument();
    expect(screen.queryByText(/Remaining/)).not.toBeInTheDocument();
  });

  it("does not turn a future period into a remaining claim", () => {
    render(Summary(report({ future: true, difference: "1800.00" })));
    expect(
      screen.getByText("Plan less recorded activity R 1 800.00 · future period, no final claim"),
    ).toBeInTheDocument();
    expect(screen.queryByText(/Remaining/)).not.toBeInTheDocument();
  });

  it("makes no conclusion for an empty plan", () => {
    render(Summary(report({ plannedRows: false, difference: "0.00" })));
    expect(screen.getByText("No planned categories yet")).toBeInTheDocument();
    expect(screen.queryByText(/Matches plan/)).not.toBeInTheDocument();
  });

  it("links to the summarized period with a navigation-only return context", () => {
    render(Summary(report()));
    const href = screen.getByRole("link", { name: "Open Budgets" }).getAttribute("href") ?? "";
    expect(href.startsWith("/budgets?mode=calendar&preset=month_to_date")).toBe(true);
    expect(href).toContain("overview_context=");
  });
});

function Summary(budget: BudgetReportResponse) {
  return <BudgetSummaryCard budget={budget} errorKind={null} state={state} />;
}
