import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

const preferences = new Map<string, string>();
vi.mock("next/headers", () => ({
  cookies: async () => ({ get: (key: string) => ({ value: preferences.get(key) }) }),
}));

vi.mock("@/auth", () => ({
  auth: vi.fn(),
  signOut: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  listSalaryCycles: vi.fn(),
  AccountReadError: class AccountReadError extends Error {
    kind: string;
    constructor(kind: string) {
      super("Account check failed.");
      this.kind = kind;
    }
  },
}));

vi.mock("@/lib/server/reporting", () => ({
  loadBudgetForState: vi.fn(),
  loadReportPage: vi.fn(),
  loadSalaryStarts: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import HomePage from "@/app/home/page";
import { tabSummaryCookieName } from "@/app/home/view-summaries";
import { PRODUCT_SLUG } from "@/lib/brand";
import { auth } from "@/auth";
import { AccountReadError, getCurrentAccount } from "@/lib/server/backend-client";
import type {
  ReportCategoryTrendChange,
  ReportCategoryTrendMonth,
  ReportFilterDescriptor,
  ReportResponse,
} from "@/lib/server/backend-client";
import { loadBudgetForState, loadReportPage, loadSalaryStarts } from "@/lib/server/reporting";
import { endSessionAction } from "@/lib/server/account-actions";

const account = {
  id: "account-id",
  email: "customer@example.test",
  email_verified: true,
  subscriber_active: true,
  subscription_started_at: "2030-01-01T00:00:00Z",
  next_billing_at: "2030-02-01T00:00:00Z",
  lifetime: false,
  admin: false,
};

function signedIn(admin = false) {
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00.000Z",
    authenticated: true,
    user: { backendToken: "backend-token" },
  } as never);
  vi.mocked(getCurrentAccount).mockResolvedValue({ ...account, admin });
  vi.mocked(loadSalaryStarts).mockResolvedValue({
    ok: true,
    starts: [
      {
        id: "00000000-0000-0000-0000-000000000001",
        start_date: "2026-11-01",
        created_at: "2026-11-01T00:00:00Z",
      },
    ],
  });
  vi.mocked(loadBudgetForState).mockResolvedValue({ ok: false, kind: "unavailable" });
}

function descriptor(overrides: Partial<ReportFilterDescriptor> = {}): ReportFilterDescriptor {
  return {
    start_date: "2026-11-01",
    end_date: "2026-11-15",
    financial_account_id: null,
    category_id: null,
    merchant_tag: null,
    category_kind: null,
    direction: "out",
    visibility: "visible",
    calculation_scope: "included",
    excluded_category_ids: null,
    ...overrides,
  } as ReportFilterDescriptor;
}

const TREND_MONTHS = [
  ["2026-06-01", "2026-06-30", "Jun 2026", false, "covered"],
  ["2026-07-01", "2026-07-31", "Jul 2026", false, "covered"],
  ["2026-08-01", "2026-08-31", "Aug 2026", false, "covered"],
  ["2026-09-01", "2026-09-30", "Sep 2026", false, "covered"],
  ["2026-10-01", "2026-10-31", "Oct 2026", false, "covered"],
  ["2026-11-01", "2026-11-15", "Nov 2026", true, "partial"],
] as const;

const trendAccountId = "99999999-9999-4999-8999-999999999999";

function trendCell(
  categoryId: string,
  startDate: string,
  endDate: string,
  amount: string,
  count: number,
) {
  return {
    amount,
    count,
    descriptor: descriptor({
      start_date: startDate,
      end_date: endDate,
      financial_account_id: trendAccountId,
      category_id: categoryId,
      direction: "out",
    }),
  };
}

function categoryTrendFixture(): NonNullable<ReportResponse["category_trend"]> {
  const groceries = "44444444-4444-4444-4444-444444444444";
  const transport = "88888888-8888-4888-8888-888888888888";
  const groceryAmounts = ["600.00", "700.00", "800.00", "900.00", "1000.00", "175.00"];
  const transportAmounts = ["100.00", "0.00", "200.00", "0.00", "50.00", "0.00"];
  const mayPeriod = {
    mode: "calendar" as const,
    preset: "month",
    label: "May 2026",
    start_date: "2026-05-01",
    end_date: "2026-05-31",
    is_partial: false,
    is_future: false,
    is_open_salary_cycle: false,
    cycle_start_id: null,
    note: null,
  };
  const months: ReportCategoryTrendMonth[] = TREND_MONTHS.map(
    ([startDate, endDate, label, isPartial, coverage], index) => {
      const previous = index === 0 ? mayPeriod : undefined;
      const priorStart = previous?.start_date ?? TREND_MONTHS[index - 1][0];
      const priorEnd = isPartial
        ? "2026-10-15"
        : (previous?.end_date ?? TREND_MONTHS[index - 1][1]);

      return {
        start_date: startDate,
        end_date: endDate,
        label,
        is_partial: isPartial,
        coverage,
        comparison: {
          current_period: {
            ...mayPeriod,
            preset: isPartial ? "month_to_date" : "month",
            label: isPartial ? "Month to date" : label,
            start_date: startDate,
            end_date: endDate,
            is_partial: isPartial,
          },
          prior_period: {
            ...mayPeriod,
            preset: isPartial ? "month_to_date" : "month",
            label: isPartial ? "Same period last month" : "Previous calendar month",
            start_date: priorStart,
            end_date: priorEnd,
          },
          label: isPartial ? "Same period last month" : "Previous calendar month",
          shorter_prior: false,
          current_coverage: coverage,
          prior_coverage: "covered",
          has_prior_included_data: true,
          availability: isPartial ? "incomplete_coverage" : "available",
          unavailable_reason: null,
        },
      };
    },
  );
  const change = (
    currentAmount: string,
    priorAmount: string,
    state: ReportCategoryTrendChange["state"],
    percentage: string | null,
  ) => ({
    current_amount: currentAmount,
    prior_amount: priorAmount,
    state,
    change_percentage: percentage,
  });
  const groceryChanges: ReportCategoryTrendChange[] = [
    change("600.00", "550.00", "increase", "9.1"),
    change("700.00", "600.00", "increase", "16.7"),
    change("800.00", "700.00", "increase", "14.3"),
    change("900.00", "800.00", "increase", "12.5"),
    change("1000.00", "900.00", "increase", "11.1"),
    change("175.00", "100.00", "incomplete_coverage", null),
  ];
  const transportChanges: ReportCategoryTrendChange[] = [
    change("100.00", "80.00", "increase", "25.0"),
    change("0.00", "100.00", "decrease", "-100.0"),
    change("200.00", "0.00", "new_spending", null),
    change("0.00", "200.00", "decrease", "-100.0"),
    change("50.00", "0.00", "new_spending", null),
    change("0.00", "50.00", "incomplete_coverage", null),
  ];

  return {
    months,
    latest_comparison: months[5].comparison,
    categories: [
      {
        id: groceries,
        display_name: "Groceries",
        kind: "Expense",
        is_archived: false,
        money_out: "4175.00",
        count: 6,
        latest_change: groceryChanges[5],
        months: TREND_MONTHS.map(([startDate, endDate], index) => ({
          ...trendCell(groceries, startDate, endDate, groceryAmounts[index], 1),
          change: groceryChanges[index],
        })),
      },
      {
        id: transport,
        display_name: "Transport",
        kind: "Expense",
        is_archived: false,
        money_out: "350.00",
        count: 3,
        latest_change: transportChanges[5],
        months: TREND_MONTHS.map(([startDate, endDate], index) => ({
          ...trendCell(
            transport,
            startDate,
            endDate,
            transportAmounts[index],
            transportAmounts[index] === "0.00" ? 0 : 1,
          ),
          change: transportChanges[index],
        })),
      },
    ],
  };
}

function readyReport(overrides: Partial<ReportResponse> = {}): ReportResponse {
  const totals = {
    money: {
      money_in: "1000.00",
      money_out: "200.00",
      net: "800.00",
      included_count: 3,
      zero_count: 0,
    },
    money_in_descriptor: descriptor({ direction: "in" }),
    money_out_descriptor: descriptor({ direction: "out" }),
    net_descriptor: descriptor({ direction: null }),
    uncategorised_in_descriptor: descriptor({
      category_id: "33333333-3333-3333-3333-333333333333",
      direction: "in",
    }),
    uncategorised_out_descriptor: descriptor({
      category_id: "33333333-3333-3333-3333-333333333333",
      direction: "out",
    }),
    unconfirmed_descriptor: descriptor({ category_confirmed: false }),
    uncategorised_count: 1,
    uncategorised_money_in: "0.00",
    uncategorised_money_out: "25.00",
    categorised_coverage_percentage: "87.5",
    unconfirmed_category_count: 0,
    tagged_count: 1,
    untagged_count: 2,
    untagged_money_in: "1000.00",
    untagged_money_out: "25.00",
    tag_coverage_percentage: "33.3",
    transfers: { count: 1, money_in: "0.00", money_out: "50.00", absolute: "50.00" },
    excluded: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
    hidden: { count: 2, money_in: "0.00", money_out: "30.00", absolute: "30.00" },
    hidden_descriptor: descriptor({ visibility: "hidden", calculation_scope: null }),
    transfers_descriptor: descriptor({ category_kind: "Transfer", calculation_scope: null }),
    excluded_descriptor: descriptor({ category_kind: "Excluded", calculation_scope: null }),
  };

  return {
    status: "ready",
    as_of: "2026-11-15T10:00:00Z",
    today: "2026-11-15",
    timezone: "Africa/Johannesburg",
    sequence_revision: "2",
    view: "overview",
    period_mode: "salary_cycle",
    period: {
      mode: "salary_cycle",
      preset: null,
      label: "Salary cycle to date",
      start_date: "2026-11-01",
      end_date: "2026-11-15",
      is_partial: true,
      is_future: false,
      is_open_salary_cycle: true,
      cycle_start_id: "11111111-1111-1111-1111-111111111111",
      note: null,
    },
    comparison: {
      period: {
        mode: "salary_cycle",
        preset: null,
        label: "Same elapsed days as previous cycle",
        start_date: "2026-10-01",
        end_date: "2026-10-14",
        is_partial: false,
        is_future: false,
        is_open_salary_cycle: false,
        cycle_start_id: null,
        note: null,
      },
      label: "Same elapsed days as previous cycle",
      shorter_prior: false,
      unavailable_reason: null,
      has_included_data: true,
    },
    focus: {
      kind: "overview",
      category_id: null,
      category_name: null,
      category_kind: null,
      category_archived: null,
      merchant_tag_id: null,
      merchant_tag_name: null,
      merchant_tag_archived: null,
      untagged: false,
      financial_account_id: null,
      financial_account_name: null,
      financial_account_archived: null,
      direction: null,
    },
    current: totals as never,
    prior: totals as never,
    categories: {
      money_in: {
        ranks: [
          {
            id: "22222222-2222-2222-2222-222222222222",
            display_name: "Salary",
            kind: "Income",
            is_archived: false,
            amount: "1000.00",
            count: 1,
            share: "100.0",
            prior_amount: "900.00",
            change_percentage: "11.1",
            descriptor: descriptor({
              category_id: "22222222-2222-2222-2222-222222222222",
              direction: "in",
            }),
          },
        ],
        uncategorised: {
          id: "33333333-3333-3333-3333-333333333333",
          display_name: "Uncategorised",
          kind: "Uncategorised",
          is_archived: false,
          amount: "0.00",
          count: 0,
          share: "0.0",
          prior_amount: "0.00",
          change_percentage: null,
          descriptor: descriptor({
            category_id: "33333333-3333-3333-3333-333333333333",
            direction: "in",
          }),
        },
        other: {
          amount: "0.00",
          count: 0,
          excluded_category_ids: [],
          prior_amount: "0.00",
          change_percentage: null,
          descriptor: descriptor({ direction: "in" }),
        },
      },
      money_out: {
        ranks: [
          {
            id: "44444444-4444-4444-4444-444444444444",
            display_name: "Groceries",
            kind: "Expense",
            is_archived: false,
            amount: "175.00",
            count: 1,
            share: "87.5",
            prior_amount: "150.00",
            change_percentage: "16.7",
            descriptor: descriptor({
              category_id: "44444444-4444-4444-4444-444444444444",
              direction: "out",
            }),
          },
        ],
        uncategorised: {
          id: "33333333-3333-3333-3333-333333333333",
          display_name: "Uncategorised",
          kind: "Uncategorised",
          is_archived: false,
          amount: "25.00",
          count: 1,
          share: "12.5",
          prior_amount: "0.00",
          change_percentage: null,
          descriptor: descriptor({
            category_id: "33333333-3333-3333-3333-333333333333",
            direction: "out",
          }),
        },
        other: {
          amount: "0.00",
          count: 0,
          excluded_category_ids: [],
          prior_amount: "0.00",
          change_percentage: null,
          descriptor: descriptor({ direction: "out" }),
        },
      },
    },
    tags: {
      money_in: {
        ranks: [],
        untagged: { amount: "1000.00", count: 1, descriptor: descriptor({ direction: "in" }) },
        other: {
          direction: "in",
          items: [],
          total: 0,
          page: 1,
          page_size: 25,
          has_more: false,
          next_page: null,
        },
      },
      money_out: {
        ranks: [
          {
            id: "55555555-5555-5555-5555-555555555555",
            display_name: "Grocer",
            is_archived: false,
            amount: "175.00",
            count: 1,
            share: "87.5",
            prior_amount: null,
            change_percentage: null,
            descriptor: descriptor({
              merchant_tag: "55555555-5555-5555-5555-555555555555",
              direction: "out",
            }),
          },
        ],
        untagged: { amount: "25.00", count: 1, descriptor: descriptor({ direction: "out" }) },
        other: {
          direction: "out",
          items: [
            {
              id: "66666666-6666-6666-6666-666666666666",
              display_name: "Corner shop",
              is_archived: false,
              amount: "10.00",
              count: 1,
              share: "5.0",
              prior_amount: null,
              change_percentage: null,
              descriptor: descriptor({
                merchant_tag: "66666666-6666-6666-6666-666666666666",
                direction: "out",
              }),
            },
          ],
          total: 1,
          page: 1,
          page_size: 25,
          has_more: false,
          next_page: null,
        },
      },
      overlap_disclosure: true,
    },
    trend: [
      {
        start_date: "2026-11-01",
        end_date: "2026-11-07",
        label: "2026-11-01 – 2026-11-07",
        granularity: "week",
        money_in: "1000.00",
        money_out: "200.00",
        money_in_share: "100.0",
        money_out_share: "20.0",
        count: 3,
        coverage: "covered",
        money_in_descriptor: descriptor({ direction: "in" }),
        money_out_descriptor: descriptor({ direction: "out" }),
      },
    ],
    category_trend: categoryTrendFixture(),
    coverage: {
      current: {
        total_days: 15,
        covered_days: 15,
        covered_percentage: "100.0",
        partial: false,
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
      prior: null,
    },
    focus_group: null,
    transactions: null,
    category_changes: null,
    setup: null,
    policy_labels: ["Net is Money in minus Money out."],
    transaction_health: { total: 6, attention: 1, unconfirmed: 0, uncategorised: 1 },
    ...overrides,
  };
}

function readyBudget() {
  const flow = { count: "0", money_out: "0.00", money_in: "0.00", net_spending: "0.00" };
  return {
    status: "ready" as const,
    plan: {
      currency: "ZAR" as const,
      revision: "4",
      suggestion_covered_months: "12",
      categories: [
        {
          category_id: "44444444-4444-4444-4444-444444444444",
          display_name: "Groceries",
          is_archived: false,
          planned_amount: "5000.00",
          suggested_amount: null,
        },
      ],
    },
    as_of: "2026-11-15T10:00:00Z",
    today: "2026-11-15",
    time_zone: "Africa/Johannesburg",
    rejection_reason: null,
    comparison: {
      period: {
        mode: "calendar" as const,
        preset: "month_to_date",
        matched_period_label: "Month to date",
        start_date: "2026-11-01",
        end_date: "2026-11-15",
        is_partial: true,
        is_open_salary_cycle: false,
        is_future: false,
        extends_beyond_today: false,
        cycle_start_id: null,
      },
      scope: "all_accounts" as const,
      coverage: {
        total_days: 15,
        covered_days: 15,
        covered_percentage: "100.0",
        partial: false,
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
      planned_rows: [
        {
          category_id: "44444444-4444-4444-4444-444444444444",
          planned_amount: "5000.00",
          actual: { count: "1", money_out: "175.00", money_in: "0.00", net_spending: "175.00" },
          suggestions: flow,
          difference: "4825.00",
          actual_filter: descriptor({
            category_id: "44444444-4444-4444-4444-444444444444",
            category_confirmed: true,
          }),
          suggestion_filter: descriptor({
            category_id: "44444444-4444-4444-4444-444444444444",
            category_confirmed: false,
          }),
        },
      ],
      planned_total: {
        planned_amount: "5000.00",
        actual: { count: "1", money_out: "175.00", money_in: "0.00", net_spending: "175.00" },
        difference: "4825.00",
      },
      unplanned_expense_rows: [],
      unplanned_expense_total: { actual: flow, suggestions: flow },
      uncategorised: { recorded: flow, filter: null },
    },
  };
}

function setupReport(): ReportResponse {
  return readyReport({
    status: "setup_required",
    period: null,
    comparison: null,
    current: null,
    prior: null,
    categories: null,
    tags: null,
    trend: null,
    category_trend: null,
    coverage: null,
    transaction_health: null,
    setup: {
      reason: "no_salary_boundaries",
      inventory_empty: false,
      message: "Confirm a salary receipt date to start salary-cycle reporting.",
      alternatives: ["calendar", "custom"],
    },
  });
}

describe("home page", () => {
  beforeEach(() => {
    preferences.clear();
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(loadBudgetForState).mockReset();
    vi.mocked(loadSalaryStarts).mockReset();
    vi.mocked(loadReportPage).mockReset();
    vi.mocked(endSessionAction).mockReset();
    vi.mocked(redirect).mockReset();
  });

  it("renders the Overview tab with category trend, section tabs and persistent navigation", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage());

    expect(getCurrentAccount).toHaveBeenCalledWith("backend-token");
    expect(screen.getByRole("heading", { level: 1, name: "Overview" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Category spending trend" })).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Selected period" })).toHaveTextContent(
      /Salary cycle to date: 01 Nov 2026 to 15 Nov 2026 · Partial period · Open cycle to date/,
    );
    expect(screen.getByRole("link", { name: "Last 12 months" })).toHaveAttribute(
      "href",
      "/home?mode=calendar&preset=last_twelve_months",
    );
    expect(screen.getByRole("link", { name: "Manage salary cycles" })).toHaveAttribute(
      "href",
      "/home/cycles",
    );

    const views = screen.getByRole("navigation", { name: "Overview views" });
    for (const label of ["Overview", "Summary", "Categories", "Tags", "Trends", "Diagnostics"]) {
      expect(within(views).getByRole("link", { name: label })).toBeInTheDocument();
    }
    expect(within(views).getByRole("link", { name: "Overview" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(within(views).queryByRole("link", { name: "Charts" })).not.toBeInTheDocument();
    expect(within(views).queryByRole("link", { name: "Salary cycles" })).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Period totals" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Open Budgets" })).not.toBeInTheDocument();

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Overview" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(within(nav).getByRole("link", { name: "Transactions" })).toHaveAttribute(
      "href",
      "/transactions",
    );
    expect(within(nav).getByRole("link", { name: "Imports" })).toHaveAttribute("href", "/imports");
    expect(within(nav).getByRole("link", { name: "Settings" })).toHaveAttribute(
      "href",
      "/settings",
    );
    expect(
      screen.getByRole("img", {
        name: /83% complete\. 1 of 6 visible transactions need attention/,
      }),
    ).toHaveTextContent("83%");

    expect(screen.queryByText("customer@example.test")).not.toBeInTheDocument();
    expect(redirect).not.toHaveBeenCalled();
  });

  it("shows a short summary between the tabs and content for each Overview tab", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    const expectedContent: Record<string, RegExp> = {
      overview: /spending across categories/i,
      summary: /Money in, Money out, Net/,
      categories: /broken down by category/i,
      tags: /merchant tag/i,
      trends: /time buckets/i,
      diagnostics: /hidden, transfer and excluded/i,
    };
    const labels: Record<string, string> = {
      overview: "Overview",
      summary: "Summary",
      categories: "Categories",
      tags: "Tags",
      trends: "Trends",
      diagnostics: "Diagnostics",
    };

    for (const view of Object.keys(expectedContent) as Array<keyof typeof expectedContent>) {
      const { unmount } = render(await HomePage({ searchParams: Promise.resolve({ view }) }));
      const tabNav = screen.getByRole("navigation", { name: "Overview views" });
      const summary = screen.getByRole("region", { name: `${labels[view]} tab summary` });
      const period = screen.getByRole("region", { name: "Selected period" });

      expect(summary).toHaveTextContent(expectedContent[view]);
      expect(summary).toHaveTextContent(/see/i);
      expect(summary).toHaveTextContent(/open|switch|adjust|expand|read/i);
      expect(
        within(summary).getByRole("button", { name: `Dismiss ${labels[view]} summary` }),
      ).toBeInTheDocument();
      expect(tabNav.compareDocumentPosition(summary) & Node.DOCUMENT_POSITION_FOLLOWING).toBe(
        Node.DOCUMENT_POSITION_FOLLOWING,
      );
      expect(summary.compareDocumentPosition(period) & Node.DOCUMENT_POSITION_FOLLOWING).toBe(
        Node.DOCUMENT_POSITION_FOLLOWING,
      );
      unmount();
    }
  });

  it("lets the user dismiss a tab summary and remembers it for that tab", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });
    const user = userEvent.setup();
    const cookieName = tabSummaryCookieName(account.id, "overview");
    window.history.replaceState(null, "", "/home");

    const first = render(await HomePage());
    const summary = screen.getByRole("region", { name: "Overview tab summary" });
    await user.click(within(summary).getByRole("button", { name: "Dismiss Overview summary" }));

    expect(screen.queryByRole("region", { name: "Overview tab summary" })).not.toBeInTheDocument();
    expect(document.cookie).toContain(`${cookieName}=1`);
    first.unmount();

    preferences.set(cookieName, "1");
    const dismissed = render(await HomePage());
    expect(screen.queryByRole("region", { name: "Overview tab summary" })).not.toBeInTheDocument();
    dismissed.unmount();

    const other = render(await HomePage({ searchParams: Promise.resolve({ view: "categories" }) }));
    expect(screen.getByRole("region", { name: "Categories tab summary" })).toBeInTheDocument();
    other.unmount();

    document.cookie = `${cookieName}=; Max-Age=0; Path=/home`;
    window.history.replaceState(null, "", "/");
  });

  it("shows the account institution in the active filter chip", async () => {
    signedIn();
    const accountId = "11111111-1111-1111-1111-111111111111";
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: {
        accounts: [
          {
            id: accountId,
            display_name: "Cheque",
            institution: "Example Bank",
            currency: "ZAR",
            is_archived: false,
            transaction_count: 1,
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
        ],
        categories: [],
        tags: [],
      },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ account: accountId }) }));

    expect(
      screen.getByRole("link", { name: /Account: Cheque — Example Bank/ }),
    ).toBeInTheDocument();
  });

  it("shows one removable chip per selected account and preserves the selection", async () => {
    signedIn();
    const accountA = "11111111-1111-1111-1111-111111111111";
    const accountB = "22222222-2222-2222-2222-222222222222";
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: {
        accounts: [
          {
            id: accountA,
            display_name: "Cheque",
            institution: "Example Bank",
            currency: "ZAR",
            is_archived: false,
            transaction_count: 1,
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
          {
            id: accountB,
            display_name: "Savings",
            institution: null,
            currency: "ZAR",
            is_archived: false,
            transaction_count: 1,
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
        ],
        categories: [],
        tags: [],
      },
      report: readyReport(),
    });

    render(
      await HomePage({
        searchParams: Promise.resolve({ account: `${accountB},${accountA}` }),
      }),
    );

    expect(loadReportPage).toHaveBeenCalledWith("backend-token", account, {
      view: "overview",
      mode: "salary_cycle",
      accounts: [accountA, accountB],
    });
    expect(screen.getByRole("checkbox", { name: "Cheque — Example Bank" })).toBeChecked();
    expect(screen.getByRole("checkbox", { name: "Savings" })).toBeChecked();
    const firstChip = screen.getByRole("link", { name: "Account: Cheque — Example Bank ×" });
    const secondChip = screen.getByRole("link", { name: "Account: Savings ×" });
    expect(
      new URL(firstChip.getAttribute("href") ?? "", "http://localhost").searchParams.get("account"),
    ).toBe(accountB);
    expect(
      new URL(secondChip.getAttribute("href") ?? "", "http://localhost").searchParams.get(
        "account",
      ),
    ).toBe(accountA);
  });

  it("renders Summary with totals, budgets, coverage, comparison and metric definitions", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "summary" }) }));

    const nav = screen.getByRole("navigation", { name: "Overview views" });
    expect(within(nav).getByRole("link", { name: "Summary" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(within(nav).getByRole("link", { name: "Overview" })).not.toHaveAttribute("aria-current");
    const periodPanel = screen.getByRole("region", { name: "Selected period" });
    expect(periodPanel).toHaveTextContent(
      /Salary cycle to date: 01 Nov 2026 to 15 Nov 2026 · Partial period · Open cycle to date/,
    );
    const dateInput = screen.getByLabelText("Calendar month");
    const accountFilter = screen.getByRole("group", { name: "Account" });
    expect(dateInput.compareDocumentPosition(periodPanel) & Node.DOCUMENT_POSITION_FOLLOWING).toBe(
      Node.DOCUMENT_POSITION_FOLLOWING,
    );
    expect(
      periodPanel.compareDocumentPosition(accountFilter) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    expect(screen.getByRole("region", { name: "Period totals" })).toBeInTheDocument();
    expect(screen.getAllByText("Money in").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 1 000.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 800.00").length).toBeGreaterThan(0);
    expect(screen.getByRole("heading", { name: "Budgets" })).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: "Combined statement coverage" }),
    ).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Comparison" })).toBeInTheDocument();
    expect(screen.getByText("Metric dictionary and data policy")).toBeInTheDocument();
    expect(
      screen.queryByRole("region", { name: "Category spending trend" }),
    ).not.toBeInTheDocument();
  });

  it("renders Trends with the money in and out line chart and table alternative", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "trends" }) }));

    const nav = screen.getByRole("navigation", { name: "Overview views" });
    expect(within(nav).getByRole("link", { name: "Trends" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    const trend = screen.getByRole("region", { name: "Trend" });
    const chart = screen.getByRole("region", { name: "Trend line chart" });
    expect(trend).toBeInTheDocument();
    expect(chart.querySelectorAll("line[data-average]")).toHaveLength(2);
    expect(chart.querySelectorAll('span[data-average-total="true"]')).toHaveLength(2);
    expect(chart).toHaveTextContent("In R 1 000.00");
    expect(chart).toHaveTextContent("Out R 200.00");
    expect(within(trend).getByText("Money in average: R 1 000.00")).toBeInTheDocument();
    expect(within(trend).getByText("Money out average: R 200.00")).toBeInTheDocument();
    expect(within(trend).getByText("Averages over 1 complete week")).toBeInTheDocument();
    expect(screen.getByText("Trend as a table")).toBeInTheDocument();
    expect(
      screen.queryByRole("region", { name: "Category spending trend" }),
    ).not.toBeInTheDocument();
  });

  it("renders Tags with merchant tag rankings and overlap disclosure", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "tags" }) }));

    expect(screen.getByRole("heading", { name: "Merchant tags" })).toBeInTheDocument();
    expect(screen.getAllByText("Corner shop").length).toBeGreaterThan(0);
    expect(screen.getByText(/tag amounts can overlap/i)).toBeInTheDocument();
  });

  it("renders Diagnostics with hidden, transfer and excluded sections", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "diagnostics" }) }));

    expect(
      screen.getByRole("region", { name: "Hidden, transfer and excluded diagnostics" }),
    ).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Hidden transactions" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Transfers" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Excluded" })).toBeInTheDocument();
  });

  it("draws a proportional bar for every category in the breakdown on Categories", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "categories" }) }));

    const breakdown = screen.getByRole("region", { name: "Category breakdown" });
    expect(breakdown.querySelectorAll(".category-share-track")).toHaveLength(4);
    expect(breakdown.querySelectorAll(".category-share-fill")).toHaveLength(4);
  });

  it("explains the shared trend scale and the real length of each bucket", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ view: "trends" }) }));

    const trend = screen.getByRole("region", { name: "Trend" });

    expect(within(trend).getByText(/Lines share one scale from zero/)).toBeInTheDocument();
    expect(within(trend).getByText("2026-11-01 – 2026-11-07 · 7 days")).toBeInTheDocument();
    expect(within(trend).getByText("R 0.00")).toBeInTheDocument();
    expect(within(trend).getAllByText("Money out").length).toBeGreaterThan(0);
  });

  it("defaults the category trend to the latest three salary cycles and keeps each category separate", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage());

    const trend = screen.getByRole("region", { name: "Category spending trend" });
    expect(within(trend).getByRole("button", { name: "3 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(within(trend).getByRole("button", { name: "2 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "false",
    );

    const table = within(trend).getByRole("table", {
      name: /Included Money out by category and salary cycle/,
    });
    expect(within(table).getByRole("columnheader", { name: "Sep 2026" })).toBeInTheDocument();
    expect(within(table).getByRole("columnheader", { name: "Oct 2026" })).toBeInTheDocument();
    expect(
      within(table).getByRole("columnheader", { name: "Nov 2026 · partial" }),
    ).toBeInTheDocument();
    expect(within(table).queryByRole("columnheader", { name: "Aug 2026" })).not.toBeInTheDocument();
    expect(within(table).getByRole("rowheader", { name: "Groceries" })).toBeInTheDocument();
    expect(within(table).getByRole("rowheader", { name: "Transport" })).toBeInTheDocument();
    expect(within(table).getByRole("cell", { name: "R 2 075.00" })).toBeInTheDocument();
  });

  it("switches the category trend between two, three and six salary cycles with exact drill-down values", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    const user = userEvent.setup();
    render(await HomePage());

    const trend = screen.getByRole("region", { name: "Category spending trend" });
    const table = within(trend).getByRole("table", {
      name: /Included Money out by category and salary cycle/,
    });

    await user.click(within(trend).getByRole("button", { name: "2 salary cycles" }));
    expect(within(trend).getByRole("button", { name: "2 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(within(table).queryByRole("columnheader", { name: "Sep 2026" })).not.toBeInTheDocument();
    expect(within(table).getByRole("columnheader", { name: "Oct 2026" })).toBeInTheDocument();
    expect(within(table).getByRole("rowheader", { name: "Transport" })).toBeInTheDocument();

    const groceriesRow = within(table).getByRole("row", { name: /Groceries/ });
    const octoberLink = within(groceriesRow).getByRole("link", { name: "R 1 000.00" });
    const href = octoberLink.getAttribute("href") ?? "";
    expect(href).toContain("start_date=2026-10-01");
    expect(href).toContain("end_date=2026-10-31");
    expect(href).toContain("financial_account_id=99999999-9999-4999-8999-999999999999");
    expect(href).toContain("category_id=44444444-4444-4444-4444-444444444444");
    expect(href).toContain("direction=out");
    expect(href).toContain("calculation_scope=included");

    await user.click(within(trend).getByRole("button", { name: "6 salary cycles" }));
    expect(within(trend).getByRole("button", { name: "6 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(within(table).getByRole("columnheader", { name: "Jun 2026" })).toBeInTheDocument();
    expect(within(table).getByRole("cell", { name: "R 4 175.00" })).toBeInTheDocument();
  });

  it("switches the main trend between recent salary-cycle counts on Trends", async () => {
    signedIn();
    const cycleTrend = [
      {
        start_date: "2026-08-25",
        end_date: "2026-09-24",
        label: "25 Aug – 24 Sep 2026",
        granularity: "salary_cycle" as const,
        money_in: "0.00",
        money_out: "100.00",
        money_in_share: null,
        money_out_share: "100.0",
        count: 1,
        coverage: "covered" as const,
        money_in_descriptor: descriptor({ direction: "in" }),
        money_out_descriptor: descriptor({ direction: "out" }),
      },
      {
        start_date: "2026-09-25",
        end_date: "2026-10-24",
        label: "25 Sep – 24 Oct 2026",
        granularity: "salary_cycle" as const,
        money_in: "0.00",
        money_out: "200.00",
        money_in_share: null,
        money_out_share: "100.0",
        count: 2,
        coverage: "covered" as const,
        money_in_descriptor: descriptor({ direction: "in" }),
        money_out_descriptor: descriptor({ direction: "out" }),
      },
      {
        start_date: "2026-10-25",
        end_date: "2026-11-15",
        label: "25 Oct – 15 Nov 2026",
        granularity: "salary_cycle" as const,
        money_in: "0.00",
        money_out: "300.00",
        money_in_share: null,
        money_out_share: "100.0",
        count: 3,
        coverage: "covered" as const,
        money_in_descriptor: descriptor({ direction: "in" }),
        money_out_descriptor: descriptor({ direction: "out" }),
      },
    ];
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport({ salary_cycle_trend: cycleTrend }),
    });

    const user = userEvent.setup();
    render(await HomePage({ searchParams: Promise.resolve({ view: "trends" }) }));

    const trend = screen.getByRole("region", { name: "Trend" });
    expect(within(trend).getByText("25 Aug – 24 Sep 2026 · 31 days")).toBeInTheDocument();
    expect(within(trend).getByText(/Showing the latest 3 cycles\./)).toBeInTheDocument();
    expect(within(trend).getByRole("button", { name: "3 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    expect(within(trend).getByRole("button", { name: "12 salary cycles" })).toHaveAttribute(
      "aria-pressed",
      "false",
    );

    await user.click(within(trend).getByRole("button", { name: "2 salary cycles" }));

    expect(within(trend).getByText("25 Sep – 24 Oct 2026 · 30 days")).toBeInTheDocument();
    expect(within(trend).queryByText("25 Aug – 24 Sep 2026 · 31 days")).not.toBeInTheDocument();
    expect(within(trend).getByText(/Showing the latest 2 cycles\./)).toBeInTheDocument();
  });

  it("keeps the category trend honest when the selected range has no recorded spending", async () => {
    const fixture = categoryTrendFixture();
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport({
        category_trend: { ...fixture, categories: [] },
      }),
    });

    render(await HomePage());

    const trend = screen.getByRole("region", { name: "Category spending trend" });
    expect(within(trend).getByText("Nov 2026: Partial coverage")).toBeInTheDocument();
    expect(
      within(trend).getByText(/No recorded included Money out in the last 3 salary cycles/),
    ).toBeInTheDocument();
    expect(
      within(trend).getByText(
        /An absent bar is not a claim of zero spending where statement coverage is missing/,
      ),
    ).toBeInTheDocument();
  });

  it.each([
    [
      "mode=calendar&preset=month&month=2026-03",
      { mode: "calendar", preset: "month", month: "2026-03" },
    ],
    [
      "mode=custom&start_date=2026-02-01&end_date=2026-02-15",
      { mode: "custom", start: "2026-02-01", end: "2026-02-15" },
    ],
    [
      "cycle_start_id=00000000-0000-0000-0000-000000000001&mode=salary_cycle",
      { mode: "salary_cycle", cycleStartId: "00000000-0000-0000-0000-000000000001" },
    ],
    [
      "cycle_start_id=00000000-0000-0000-0000-000000000002&mode=salary_cycle",
      { mode: "salary_cycle" },
    ],
    ["mode=calendar&preset=previous_month&direction=out", { mode: "salary_cycle" }],
    ["mode=calendar&preset=month&month=2026-13", { mode: "salary_cycle" }],
  ])("restores only valid period fields on Categories: %s", async (value, period) => {
    signedIn();
    preferences.set(`${PRODUCT_SLUG}-home-period-${account.id}`, value);
    vi.mocked(loadReportPage).mockResolvedValue({ ok: false, kind: "unavailable" });
    await HomePage({ searchParams: Promise.resolve({ view: "categories" }) });
    expect(loadReportPage).toHaveBeenCalledWith("backend-token", account, {
      view: "categories",
      ...period,
    });
  });

  it("starts without cycles on Month to date and offers optional categories before import", async () => {
    signedIn();
    preferences.set(`${PRODUCT_SLUG}-home-period-other`, "mode=calendar&preset=previous_month");
    vi.mocked(loadSalaryStarts).mockResolvedValue({ ok: true, starts: [] });
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport({ status: "no_data", period_mode: "calendar" }),
    });
    render(await HomePage());
    const expected = { view: "overview", mode: "calendar", preset: "month_to_date" };
    expect(loadReportPage).toHaveBeenCalledWith("backend-token", account, expected);
    expect(loadBudgetForState).toHaveBeenCalledWith("backend-token", expected);
    const steps = within(screen.getByRole("region", { name: "Set up your Zargus workspace" }));
    expect(screen.getByRole("link", { name: "Zargus" })).toHaveAttribute("href", "/home");
    expect(steps.getAllByRole("heading", { level: 3 }).map((node) => node.textContent)).toEqual([
      "1. Add a financial account",
      "2. Review categories and tags",
      "3. Import a statement",
    ]);
    expect(steps.getByText("Optional")).toBeVisible();
    expect(screen.getByRole("link", { name: "Salary cycle" })).toHaveAttribute(
      "href",
      "/home?mode=salary_cycle",
    );
  });

  it("shows salary setup with Calendar and Custom alternatives, never invented dates", async () => {
    signedIn();
    vi.mocked(loadSalaryStarts).mockResolvedValue({ ok: true, starts: [] });
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: setupReport(),
    });

    render(await HomePage({ searchParams: Promise.resolve({ mode: "salary_cycle" }) }));

    expect(screen.getByText("Set up salary-cycle reporting")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Use calendar month to date" })).toHaveAttribute(
      "href",
      "/home?mode=calendar&preset=month_to_date",
    );
    expect(screen.getByRole("link", { name: "Use custom dates" })).toBeInTheDocument();
    expect(loadReportPage).toHaveBeenCalledWith("backend-token", account, {
      view: "overview",
      mode: "salary_cycle",
    });
  });

  it("renders a successful Budgets comparison when the ordinary report fails", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({ ok: false, kind: "unavailable" });
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: true, value: readyBudget() });

    render(await HomePage());

    expect(screen.getByText("Overview unavailable")).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Budgets" })).toBeInTheDocument();
    expect(screen.getAllByText("R 5 000.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText(/R 175\.00/).length).toBeGreaterThan(0);
    expect(screen.getByRole("link", { name: "Open Budgets" })).toHaveAttribute(
      "href",
      expect.stringMatching(/^\/budgets\?mode=/),
    );
    expect(screen.getByRole("link", { name: "Month to date" })).toHaveAttribute(
      "href",
      "/home?mode=calendar&preset=month_to_date",
    );
    expect(loadBudgetForState).toHaveBeenCalledWith("backend-token", {
      view: "overview",
      mode: "salary_cycle",
    });
  });

  it("keeps a working Overview when only Budgets is unavailable", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: false, kind: "rate_limited" });

    render(await HomePage({ searchParams: Promise.resolve({ view: "summary" }) }));

    expect(screen.getAllByText("Money in").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 1 000.00").length).toBeGreaterThan(0);
    expect(
      screen.getByText(/Budget amounts could not be refreshed because of rate limiting/),
    ).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open Budgets" })).toHaveAttribute("href", "/budgets");
  });

  it("suppresses finance data when the salary-cycle read proves the session expired", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: true, value: readyBudget() });
    vi.mocked(loadSalaryStarts).mockResolvedValue({ ok: false, kind: "unauthorized" });

    render(await HomePage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    expect(screen.queryByText("Money in")).not.toBeInTheDocument();
    expect(screen.queryByText("Budgets")).not.toBeInTheDocument();
  });

  it("suppresses both surfaces when the budget read proves the session expired", async () => {
    signedIn();
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: false, kind: "unauthorized" });

    render(await HomePage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    expect(screen.queryByText("Money in")).not.toBeInTheDocument();
    expect(screen.queryByText("Budgets")).not.toBeInTheDocument();
  });

  it("shows the expired-session child only for a confirmed unauthorized account read", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "dead-backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockRejectedValue(new AccountReadError("unauthorized"));

    render(await HomePage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    expect(screen.queryByText("customer@example.test")).not.toBeInTheDocument();
    await waitFor(() => expect(endSessionAction).toHaveBeenCalledTimes(1));
  });

  it("offers retry without signing out when the account read is unavailable", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockRejectedValue(new AccountReadError("unavailable"));

    render(await HomePage());

    expect(screen.getByText("Overview unavailable")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry account check" })).toBeInTheDocument();
    expect(endSessionAction).not.toHaveBeenCalled();
  });

  it("rejects malformed or repeated URL options without broadening the report", async () => {
    signedIn();

    render(await HomePage({ searchParams: Promise.resolve({ view: ["summary", "summary"] }) }));

    expect(screen.getByText("Overview options are invalid")).toBeInTheDocument();
    expect(loadReportPage).not.toHaveBeenCalled();
    expect(loadBudgetForState).not.toHaveBeenCalled();
  });

  it("redirects to login when no backend session exists", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    render(await HomePage());

    expect(redirect).toHaveBeenCalledWith("/login");
  });

  it("shows an admin link only for admin accounts", async () => {
    signedIn(true);
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account: { ...account, admin: true },
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage());

    expect(screen.getByRole("link", { name: "Admin" })).toHaveAttribute("href", "/admin");
  });

  it("hides the admin link for non-admin accounts", async () => {
    signedIn(false);
    vi.mocked(loadReportPage).mockResolvedValue({
      ok: true,
      account,
      inventory: { accounts: [], categories: [], tags: [] },
      report: readyReport(),
    });

    render(await HomePage());

    expect(screen.queryByRole("link", { name: "Admin" })).not.toBeInTheDocument();
  });
});
