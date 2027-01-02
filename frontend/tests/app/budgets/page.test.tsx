import { render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
  signOut: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  listCategories: vi.fn(),
  listCategoryGroups: vi.fn(),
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
  loadSalaryStarts: vi.fn(),
}));

vi.mock("@/lib/server/budget-actions", () => ({
  readBudgetPlanAction: vi.fn(),
  saveBudgetPlanAction: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

import BudgetsPage from "@/app/budgets/page";
import { auth } from "@/auth";
import { getCurrentAccount, listCategories, listCategoryGroups } from "@/lib/server/backend-client";
import type { BudgetReportResponse, ReportFilterDescriptor } from "@/lib/server/backend-client";
import { loadBudgetForState, loadSalaryStarts } from "@/lib/server/reporting";
import { encodeOverviewContext } from "@/lib/reporting-state";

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

const categoryId = "44444444-4444-4444-4444-444444444444";

function descriptor(confirmed: boolean): ReportFilterDescriptor {
  return {
    start_date: "2026-11-01",
    end_date: "2026-11-15",
    financial_account_id: null,
    category_id: categoryId,
    merchant_tag: null,
    category_kind: "Expense",
    direction: null,
    visibility: "visible",
    calculation_scope: "included",
    excluded_category_ids: null,
    category_confirmed: confirmed,
  };
}

function readyBudget(): BudgetReportResponse {
  const flow = { count: "0", money_out: "0.00", money_in: "0.00", net_spending: "0.00" };
  return {
    status: "ready",
    plan: {
      currency: "ZAR",
      revision: "4",
      suggestion_covered_months: "12",
      categories: [
        {
          category_id: categoryId,
          display_name: "Groceries",
          is_archived: false,
          planned_amount: "5000.00",
          suggested_amount: "1200.00",
        },
      ],
    },
    as_of: "2026-11-15T10:00:00Z",
    today: "2026-11-15",
    time_zone: "Africa/Johannesburg",
    rejection_reason: null,
    comparison: {
      period: {
        mode: "calendar",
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
      scope: "all_accounts",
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
          category_id: categoryId,
          planned_amount: "5000.00",
          actual: { count: "1", money_out: "175.00", money_in: "0.00", net_spending: "175.00" },
          suggestions: flow,
          difference: "4825.00",
          actual_filter: descriptor(true),
          suggestion_filter: descriptor(false),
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

function signedIn() {
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00.000Z",
    authenticated: true,
    user: { backendToken: "backend-token" },
  } as never);
  vi.mocked(getCurrentAccount).mockResolvedValue(account);
  vi.mocked(listCategories).mockResolvedValue({ ok: true, value: { categories: [] } });
  vi.mocked(listCategoryGroups).mockResolvedValue({
    ok: true,
    value: { revision: "0", groups: [], categories: [], suggested_groups: [] },
  });
  vi.mocked(loadSalaryStarts).mockResolvedValue({ ok: true, starts: [] });
  vi.mocked(loadBudgetForState).mockResolvedValue({ ok: true, value: readyBudget() });
}

async function renderPage(params: Record<string, string | string[] | undefined> = {}) {
  return BudgetsPage({ searchParams: Promise.resolve(params) });
}

describe("Budgets page", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(listCategories).mockReset();
    vi.mocked(listCategoryGroups).mockReset();
    vi.mocked(loadBudgetForState).mockReset();
    vi.mocked(loadSalaryStarts).mockReset();
    signedIn();
  });

  it("renders the comparison, the period controls and the plan editor", async () => {
    render(await renderPage());

    expect(screen.getByRole("heading", { level: 1, name: "Budgets" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Month to date" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=month_to_date",
    );
    expect(screen.getByRole("link", { name: "Previous month" })).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Last 3 months" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Last 6 months" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Last 12 months" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Edit plan" })).toBeInTheDocument();
    expect(screen.getAllByText(/R 175\.00 out/).length).toBeGreaterThan(0);
    expect(listCategoryGroups).toHaveBeenCalledWith("backend-token");
    expect(loadBudgetForState).toHaveBeenCalledWith("backend-token", {
      view: "overview",
      mode: "salary_cycle",
    });
  });

  it("hides the period picker until the plan has a planned amount", async () => {
    const emptyPlan = readyBudget();
    emptyPlan.plan = {
      ...emptyPlan.plan,
      categories: emptyPlan.plan.categories.map((category) => ({
        ...category,
        planned_amount: null,
      })),
    };
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: true, value: emptyPlan });
    render(await renderPage());

    expect(screen.queryByRole("link", { name: "Month to date" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Previous month" })).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Manage salary cycles" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Edit plan" })).toBeInTheDocument();
  });

  it("drops Overview account and tag filters that never enter the comparison", async () => {
    const accountId = "00000000-0000-0000-0000-0000000000aa";
    render(
      await renderPage({
        account: accountId,
        category: categoryId,
        merchant_tag: "untagged",
        direction: "out",
        mode: "calendar",
        preset: "previous_month",
      }),
    );

    expect(loadBudgetForState).toHaveBeenCalledWith("backend-token", {
      view: "overview",
      mode: "calendar",
      preset: "previous_month",
    });
    expect(screen.getByRole("link", { name: "Month to date" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=month_to_date",
    );
    expect(screen.queryByText(/^Account:/)).not.toBeInTheDocument();
  });

  it("rejects malformed options instead of broadening to a default comparison", async () => {
    render(await renderPage({ mode: "not-a-mode" }));

    expect(screen.getByText("Budgets options are invalid")).toBeInTheDocument();
    expect(loadBudgetForState).not.toHaveBeenCalled();
  });

  it("keeps the plan recoverable when the comparison read fails", async () => {
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: false, kind: "unavailable" });
    render(await renderPage());

    expect(screen.getByText(/Budget amounts could not be loaded/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Retry Budgets" })).toHaveAttribute("href", "/budgets");
  });

  it("keeps the Overview return context navigation-only", async () => {
    const context = encodeOverviewContext(
      {
        view: "categories",
        mode: "calendar",
        preset: "previous_month",
        accounts: ["00000000-0000-4000-8000-0000000000aa"],
        category: categoryId,
        merchantTag: "untagged",
        direction: "out",
      },
      "home",
    );
    render(
      await renderPage({
        mode: "calendar",
        preset: "month_to_date",
        overview_context: context,
      }),
    );

    expect(loadBudgetForState).toHaveBeenCalledWith("backend-token", {
      view: "overview",
      mode: "calendar",
      preset: "month_to_date",
    });
    const overview = screen.getByRole("link", { name: "Overview" });
    for (const part of [
      "mode=calendar",
      "preset=previous_month",
      "view=categories",
      "account=00000000-0000-4000-8000-0000000000aa",
      `category=${categoryId}`,
      "merchant_tag=untagged",
      "direction=out",
    ]) {
      expect(overview.getAttribute("href")).toContain(part);
    }
    expect(screen.getByRole("link", { name: "Month to date" }).getAttribute("href")).toContain(
      "overview_context=",
    );
  });

  it("suppresses the page when the category inventory read is denied", async () => {
    vi.mocked(listCategories).mockResolvedValue({ ok: false, kind: "unauthorized" });
    render(await renderPage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    expect(screen.queryByRole("heading", { level: 2, name: "Budgets" })).not.toBeInTheDocument();
    expect(loadBudgetForState).not.toHaveBeenCalled();
  });

  it("shows the expired-session child when the budget read proves the session expired", async () => {
    vi.mocked(loadBudgetForState).mockResolvedValue({ ok: false, kind: "unauthorized" });
    render(await renderPage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    expect(screen.queryByText("R 5 000.00")).not.toBeInTheDocument();
  });
});
