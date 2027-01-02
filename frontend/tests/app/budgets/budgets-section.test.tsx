import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

const actions = vi.hoisted(() => ({
  read: vi.fn(),
  save: vi.fn(),
}));

vi.mock("@/lib/server/budget-actions", () => ({
  readBudgetPlanAction: actions.read,
  saveBudgetPlanAction: actions.save,
}));

import BudgetsSection from "@/app/budgets/budgets-section";
import type {
  BudgetFlow,
  BudgetReportResponse,
  BudgetSnapshot,
  CategoryGroupSnapshot,
  ReportFilterDescriptor,
} from "@/lib/server/backend-client";
import { testRouter } from "../../../vitest.setup";

const groceries = "22222222-2222-4222-8222-222222222222";
const travel = "33333333-3333-4333-8333-333333333333";
const health = "44444444-4444-4444-8444-444444444444";
const dining = "55555555-5555-4555-8555-555555555555";
const uncategorisedId = "00000000-0000-4000-8000-0000000000dd";

const plan: BudgetSnapshot = {
  currency: "ZAR",
  revision: "4",
  suggestion_covered_months: "12",
  categories: [
    {
      category_id: groceries,
      display_name: "Groceries",
      is_archived: false,
      planned_amount: "5000.00",
      suggested_amount: "1350.00",
    },
    {
      category_id: travel,
      display_name: "Travel",
      is_archived: false,
      planned_amount: "2000.00",
      suggested_amount: null,
    },
    {
      category_id: health,
      display_name: "Health",
      is_archived: true,
      planned_amount: "5000.00",
      suggested_amount: "800.00",
    },
    {
      category_id: dining,
      display_name: "Dining out",
      is_archived: false,
      planned_amount: null,
      suggested_amount: null,
    },
  ],
};

function flow(count: number, out: string, incoming: string, net: string): BudgetFlow {
  return { count: String(count), money_out: out, money_in: incoming, net_spending: net };
}

function descriptor(categoryId: string | null, confirmed: boolean | null): ReportFilterDescriptor {
  return {
    start_date: "2026-11-01",
    end_date: "2026-11-20",
    financial_account_id: null,
    category_id: categoryId,
    merchant_tag: null,
    category_kind: categoryId === uncategorisedId ? "Uncategorised" : "Expense",
    direction: null,
    visibility: "visible",
    calculation_scope: "included",
    excluded_category_ids: null,
    category_confirmed: confirmed,
  };
}

function budgetReport(overrides: Partial<BudgetReportResponse> = {}): BudgetReportResponse {
  return {
    status: "ready",
    plan,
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
        is_partial: true,
        is_open_salary_cycle: false,
        is_future: false,
        extends_beyond_today: false,
        cycle_start_id: null,
      },
      scope: "all_accounts",
      coverage: {
        total_days: 20,
        covered_days: 20,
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
      imported_row_count: "12",
      visible_row_count: "11",
      included_row_count: "9",
      planned_rows: [
        {
          category_id: groceries,
          planned_amount: "5000.00",
          actual: flow(2, "3600.00", "400.00", "3200.00"),
          suggestions: flow(1, "300.00", "0.00", "300.00"),
          difference: "1800.00",
          actual_filter: descriptor(groceries, true),
          suggestion_filter: descriptor(groceries, false),
        },
        {
          category_id: travel,
          planned_amount: "2000.00",
          actual: flow(1, "2500.00", "0.00", "2500.00"),
          suggestions: flow(0, "0.00", "0.00", "0.00"),
          difference: "-500.00",
          actual_filter: descriptor(travel, true),
          suggestion_filter: descriptor(travel, false),
        },
        {
          category_id: health,
          planned_amount: "5000.00",
          actual: flow(2, "200.00", "500.00", "-300.00"),
          suggestions: flow(0, "0.00", "0.00", "0.00"),
          difference: "5300.00",
          actual_filter: descriptor(health, true),
          suggestion_filter: descriptor(health, false),
        },
      ],
      planned_total: {
        planned_amount: "12000.00",
        actual: flow(5, "6300.00", "900.00", "5400.00"),
        difference: "6600.00",
      },
      unplanned_expense_rows: [
        {
          category_id: dining,
          actual: flow(1, "100.00", "0.00", "100.00"),
          suggestions: flow(0, "0.00", "0.00", "0.00"),
          actual_filter: descriptor(dining, true),
          suggestion_filter: descriptor(dining, false),
        },
      ],
      unplanned_expense_total: {
        actual: flow(1, "100.00", "0.00", "100.00"),
        suggestions: flow(0, "0.00", "0.00", "0.00"),
      },
      uncategorised: {
        recorded: flow(2, "50.00", "20.00", "30.00"),
        filter: descriptor(uncategorisedId, null),
      },
    },
    ...overrides,
  };
}

const state = {
  view: "overview" as const,
  mode: "calendar" as const,
  preset: "month_to_date" as const,
};

function renderSection(
  budget: BudgetReportResponse | null,
  errorKind: Parameters<typeof BudgetsSection>[0]["errorKind"] = null,
  categoryGroups: CategoryGroupSnapshot | null = null,
  groupsUnavailable = false,
) {
  return render(
    <BudgetsSection
      budget={budget}
      categoryGroups={categoryGroups}
      errorKind={errorKind}
      groupsUnavailable={groupsUnavailable}
      starts={[]}
      startsError={null}
      state={state}
    />,
  );
}

describe("Overview Budgets section", () => {
  beforeEach(() => {
    actions.read.mockReset();
    actions.save.mockReset();
    testRouter.refresh.mockReset();
  });

  it("labels the all-account comparison and shows exact recorded, refund and over/under values", () => {
    renderSection(budgetReport());

    expect(screen.getByRole("heading", { name: "Budgets" })).toBeInTheDocument();
    expect(screen.getAllByText("All accounts · both money directions").length).toBeGreaterThan(0);
    expect(screen.getByText(/Uses your current plan, even for past periods/)).toBeInTheDocument();
    expect(screen.getByText(/Month to date/)).toBeInTheDocument();
    expect(screen.getByText(/2026-11-01 to 2026-11-20/)).toBeInTheDocument();
    expect(screen.getByText(/Partial period/)).toBeInTheDocument();

    const groceriesRow = screen
      .getByRole("heading", { level: 4, name: "Groceries" })
      .closest("li")!;
    expect(within(groceriesRow).getByText("Remaining R 1 800.00 so far")).toBeInTheDocument();
    expect(within(groceriesRow).getByText(/R 3 600\.00 out/)).toBeInTheDocument();
    expect(within(groceriesRow).getByText(/R 400\.00 in/)).toBeInTheDocument();
    expect(within(groceriesRow).getByText("300.00", { exact: false })).toBeInTheDocument();
    expect(
      within(groceriesRow).getByRole("link", {
        name: "Open suggested unconfirmed transactions for Groceries",
      }),
    ).toBeInTheDocument();

    const travelRow = screen.getByRole("heading", { level: 4, name: "Travel" }).closest("li")!;
    expect(within(travelRow).getByText("Overspent by R 500.00 so far")).toBeInTheDocument();

    const healthRow = screen
      .getByRole("heading", { level: 4, name: "Health (archived)" })
      .closest("li")!;
    expect(within(healthRow).getByText(/R 200\.00 out/)).toBeInTheDocument();
    expect(within(healthRow).getByText(/R 500\.00 in/)).toBeInTheDocument();
    expect(within(healthRow).getByText(/Net refund R 300\.00/)).toBeInTheDocument();
    expect(within(healthRow).getByText("Remaining R 5 300.00 so far")).toBeInTheDocument();

    expect(screen.getByText(/Unplanned recorded total: R 100\.00 out/)).toBeInTheDocument();
    expect(screen.getByText(/12 imported rows · 11 visible · 9 included/)).toBeInTheDocument();
    expect(
      screen.getByRole("link", { name: "Open uncategorised transactions" }),
    ).toBeInTheDocument();
  });

  it("shows an average above the writable limit without offering Use", async () => {
    const user = userEvent.setup();
    const base = budgetReport();
    const report = {
      ...base,
      plan: {
        ...base.plan,
        categories: base.plan.categories.map((category) =>
          category.category_id === groceries
            ? { ...category, suggested_amount: "12345678901234567890.00" }
            : category,
        ),
      },
    };
    renderSection(report);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));

    expect(screen.getByText(/above the per-amount limit/)).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Use the 12-month average for Groceries" }),
    ).not.toBeInTheDocument();
  });

  it("moves the collapsed plan editor above an empty plan comparison", () => {
    const emptyPlan: BudgetSnapshot = {
      ...plan,
      categories: plan.categories.map((category) => ({ ...category, planned_amount: null })),
    };
    const base = budgetReport();
    const report: BudgetReportResponse = {
      ...base,
      plan: emptyPlan,
      comparison: {
        ...base.comparison!,
        planned_rows: [],
        planned_total: {
          planned_amount: "0.00",
          actual: flow(0, "0.00", "0.00", "0.00"),
          difference: "0.00",
        },
      },
    };
    renderSection(report);

    const standingPlan = screen.getByRole("heading", { name: "Standing plan" });
    const plannedCategories = screen.getByRole("heading", { name: "Planned categories" });
    expect(
      standingPlan.compareDocumentPosition(plannedCategories) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(screen.getByRole("button", { name: "Edit plan" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Save changed amounts" })).not.toBeInTheDocument();
  });

  it("keeps the plan editor above the comparison after the first save and when closed", async () => {
    const user = userEvent.setup();
    const emptyPlan: BudgetSnapshot = {
      ...plan,
      categories: plan.categories.map((category) => ({ ...category, planned_amount: null })),
    };
    const base = budgetReport();
    const report: BudgetReportResponse = {
      ...base,
      plan: emptyPlan,
      comparison: {
        ...base.comparison!,
        planned_rows: [],
        planned_total: {
          planned_amount: "0.00",
          actual: flow(0, "0.00", "0.00", "0.00"),
          difference: "0.00",
        },
      },
    };
    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...emptyPlan,
        revision: "5",
        categories: emptyPlan.categories.map((category) =>
          category.category_id === groceries
            ? { ...category, planned_amount: "4500.00" }
            : category,
        ),
      },
    });
    renderSection(report);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "4500");
    await user.click(screen.getByRole("button", { name: "Add Groceries to budget" }));
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));
    expect(await screen.findByText("Plan saved.")).toBeInTheDocument();

    const standingOpen = screen.getByRole("heading", { name: "Standing plan" });
    const alert = screen.getByText("The current plan differs from this comparison.");
    expect(
      standingOpen.compareDocumentPosition(alert) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(screen.getByRole("button", { name: "Close editor" })).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Close editor" }));
    const standingClosed = screen.getByRole("heading", { name: "Standing plan" });
    const alertAfter = screen.getByText("The current plan differs from this comparison.");
    expect(
      standingClosed.compareDocumentPosition(alertAfter) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  });

  it("keeps the plan editor above the comparison when the plan is not empty", () => {
    renderSection(budgetReport());

    const standingPlan = screen.getByRole("heading", { name: "Standing plan" });
    const plannedCategories = screen.getByRole("heading", { name: "Planned categories" });
    expect(
      standingPlan.compareDocumentPosition(plannedCategories) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  });

  it("lists configured expense groups first and fills group drafts from suggestions without saving", async () => {
    const user = userEvent.setup();
    const everyday = "66666666-6666-4666-8666-666666666666";
    const housing = "77777777-7777-4777-8777-777777777777";
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      categories: report.plan.categories.map((row) =>
        row.category_id === dining ? { ...row, suggested_amount: "900.00" } : row,
      ),
    };
    const categoryGroups: CategoryGroupSnapshot = {
      revision: "3",
      groups: [
        { id: everyday, display_name: "Everyday" },
        { id: housing, display_name: "Housing" },
      ],
      categories: [
        { id: dining, display_name: "Dining out", is_archived: false, group_id: everyday },
        { id: travel, display_name: "Travel", is_archived: false, group_id: everyday },
        { id: health, display_name: "Health", is_archived: true, group_id: everyday },
        { id: groceries, display_name: "Groceries", is_archived: false, group_id: null },
      ],
      suggested_groups: [],
    };
    renderSection(report, null, categoryGroups);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));

    expect(screen.getByRole("heading", { name: "In your budget" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Available to add" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "Expense groups" })).toBeInTheDocument();
    expect(screen.getByText("Everyday")).toBeInTheDocument();
    expect(screen.getByText("No active categories in this group")).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Add Housing group to drafts" }),
    ).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Add Everyday group to drafts" })).toBeEnabled();

    await user.click(screen.getByRole("button", { name: "Add Everyday group to drafts" }));

    expect(screen.getByLabelText("Planned amount for Dining out")).toHaveValue("900.00");
    expect(screen.getByLabelText("Planned amount for Travel")).toHaveValue("2000.00");
    expect(
      screen.getByText(
        /Everyday: 1 amount filled from the 12-month average\. Nothing is saved until you save changed amounts\./,
      ),
    ).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Add Everyday group to drafts" }),
    ).not.toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Remove Everyday group from plan" }),
    ).toBeInTheDocument();
    expect(actions.save).not.toHaveBeenCalled();
  });

  it("shows Remove from plan for a partially suggested group and clears its drafts", async () => {
    const user = userEvent.setup();
    const housing = "77777777-7777-4777-8777-777777777777";
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      categories: report.plan.categories.map((row) => {
        if (row.category_id === dining) {
          return { ...row, suggested_amount: "900.00" };
        }
        if (row.category_id === travel) {
          return { ...row, planned_amount: null, suggested_amount: null };
        }
        return row;
      }),
    };
    const categoryGroups: CategoryGroupSnapshot = {
      revision: "3",
      groups: [{ id: housing, display_name: "Housing" }],
      categories: [
        { id: groceries, display_name: "Groceries", is_archived: false, group_id: housing },
        { id: dining, display_name: "Dining out", is_archived: false, group_id: housing },
        { id: travel, display_name: "Travel", is_archived: false, group_id: housing },
      ],
      suggested_groups: [],
    };
    renderSection(report, null, categoryGroups);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    await user.click(screen.getByRole("button", { name: "Add Housing group to drafts" }));

    expect(screen.getByLabelText("Planned amount for Dining out")).toHaveValue("900.00");
    expect(
      screen.getByText(
        /Housing: 1 amount filled from the 12-month average; 1 category needs an amount/,
      ),
    ).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Add Housing group to drafts" }),
    ).not.toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Remove Housing group from plan" }),
    ).toBeInTheDocument();
    expect(screen.getByText("Other categories (1)")).toBeInTheDocument();
    await user.click(screen.getByText("Other categories (1)"));
    expect(screen.getByLabelText("Planned amount for Travel")).toHaveValue("");
    expect(screen.getByText(/no suggested amount/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Remove Housing group from plan" }));

    expect(screen.getByLabelText("Planned amount for Groceries")).toHaveValue("");
    expect(screen.queryByLabelText("Planned amount for Dining out")).not.toBeInTheDocument();
    expect(
      screen.getByText(/Housing: 1 saved amount marked for removal; 1 unsaved draft cleared/),
    ).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Remove Housing group from plan" }),
    ).not.toBeInTheDocument();

    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...report.plan,
        revision: "5",
        categories: report.plan.categories.map((row) =>
          row.category_id === groceries ? { ...row, planned_amount: null } : row,
        ),
      },
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));
    const data = actions.save.mock.calls[0][0] as FormData;
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: null },
    ]);
  });

  it("moves a suggested ungrouped category from Available to add into In your budget drafts", async () => {
    const user = userEvent.setup();
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      categories: report.plan.categories.map((row) =>
        row.category_id === dining ? { ...row, suggested_amount: "900.00" } : row,
      ),
    };
    renderSection(report);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    expect(screen.getByText("In your budget")).toBeInTheDocument();
    const addInput = screen.getByLabelText("Planned amount for Dining out");
    expect(addInput).toHaveValue("900.00");
    expect(screen.queryByText(/12-month average R 900\.00/)).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Add Dining out to budget" }));

    const plannedInput = screen.getByLabelText("Planned amount for Dining out");
    expect(plannedInput).toHaveValue("900.00");
    expect(screen.getByText(/Dining out added to drafts/)).toBeInTheDocument();
    expect(screen.getByRole("heading", { name: "In your budget" })).toBeInTheDocument();
    expect(screen.queryByText(/12-month average: R 900\.00/)).not.toBeInTheDocument();
  });

  it("keeps a group-added draft mounted when its amount is cleared and retyped, and refuses saving it empty", async () => {
    const user = userEvent.setup();
    const everyday = "66666666-6666-4666-8666-666666666666";
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      suggestion_covered_months: "3",
      categories: report.plan.categories.map((row) => {
        if (row.category_id === dining) {
          return { ...row, suggested_amount: "900.00" };
        }
        if (row.category_id === travel) {
          return { ...row, planned_amount: null, suggested_amount: "800.00" };
        }
        return row;
      }),
    };
    const categoryGroups: CategoryGroupSnapshot = {
      revision: "3",
      groups: [{ id: everyday, display_name: "Everyday" }],
      categories: [
        { id: dining, display_name: "Dining out", is_archived: false, group_id: everyday },
        { id: travel, display_name: "Travel", is_archived: false, group_id: everyday },
      ],
      suggested_groups: [],
    };
    renderSection(report, null, categoryGroups);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    await user.click(screen.getByRole("button", { name: "Add Everyday group to drafts" }));

    expect(
      screen.getByText(
        /Everyday: 2 amounts filled from the 12-month average \(based on 3 covered months\)\. Nothing is saved until you save changed amounts\./,
      ),
    ).toBeInTheDocument();
    const diningInput = screen.getByLabelText("Planned amount for Dining out");
    const travelInput = screen.getByLabelText("Planned amount for Travel");
    expect(diningInput).toHaveValue("900.00");
    expect(travelInput).toHaveValue("800.00");

    await user.clear(diningInput);
    expect(screen.getByLabelText("Planned amount for Dining out")).toBe(diningInput);
    expect(diningInput).toHaveValue("");
    expect(diningInput).toHaveFocus();

    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));
    expect(actions.save).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent(
      /Enter a positive amount for Dining out or remove it from the draft/,
    );

    await user.type(diningInput, "750");
    expect(diningInput).toHaveValue("750");
    expect(travelInput).toHaveValue("800.00");

    await user.click(screen.getByRole("button", { name: "Remove Dining out from draft" }));
    expect(screen.queryByLabelText("Planned amount for Dining out")).not.toBeInTheDocument();
    expect(screen.getByLabelText("Planned amount for Travel")).toHaveValue("800.00");
    expect(screen.getByText("Dining out removed from drafts.")).toBeInTheDocument();
  });

  it("discloses archived group amounts and suppresses group actions while any member removal is pending", async () => {
    const user = userEvent.setup();
    const mixed = "77777777-7777-4777-8777-777777777777";
    const categoryGroups: CategoryGroupSnapshot = {
      revision: "3",
      groups: [{ id: mixed, display_name: "Mixed" }],
      categories: [
        { id: groceries, display_name: "Groceries", is_archived: false, group_id: mixed },
        { id: health, display_name: "Health", is_archived: true, group_id: mixed },
      ],
      suggested_groups: [],
    };
    renderSection(budgetReport(), null, categoryGroups);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    expect(screen.getByText("1 in budget · 1 archived amount also in budget")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Remove Mixed group from plan" }));
    expect(
      screen.getByText(/Mixed: 2 saved amounts marked for removal, including 1 archived/),
    ).toBeInTheDocument();
    expect(screen.getByText("1 pending removal · 1 archived pending removal")).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Remove Mixed group from plan" }),
    ).not.toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Add Mixed group to drafts" }),
    ).not.toBeInTheDocument();

    const groceriesRow = screen.getByLabelText("Planned amount for Groceries").closest("li")!;
    const healthRow = screen.getByLabelText("Planned amount for Health").closest("li")!;
    await user.click(within(groceriesRow).getByRole("button", { name: "Undo clear" }));
    expect(
      screen.queryByRole("button", { name: "Remove Mixed group from plan" }),
    ).not.toBeInTheDocument();

    await user.click(within(healthRow).getByRole("button", { name: "Undo clear" }));
    expect(screen.getByText("1 in budget · 1 archived amount also in budget")).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Remove Mixed group from plan" }),
    ).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Remove Mixed group from plan" }));
    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...plan,
        revision: "5",
        categories: plan.categories.map((row) =>
          row.category_id === groceries || row.category_id === health
            ? { ...row, planned_amount: null }
            : row,
        ),
      },
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));
    const data = actions.save.mock.calls[0][0] as FormData;
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: null },
      { category_id: health, planned_amount: null },
    ]);
  });

  it("falls back to alphabetical category editing when expense groups cannot be loaded", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport(), null, null, true);

    await user.click(screen.getByRole("button", { name: "Edit plan" }));

    expect(screen.getByText(/Expense groups could not be loaded/)).toBeInTheDocument();
    expect(screen.getByLabelText("Planned amount for Groceries")).toBeInTheDocument();
  });

  it("labels a 12-month average with the covered month count when fewer than twelve are covered", async () => {
    const user = userEvent.setup();
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      suggestion_covered_months: "9",
      categories: report.plan.categories.map((row) =>
        row.category_id === dining ? { ...row, suggested_amount: "900.00" } : row,
      ),
    };
    renderSection(report);

    expect(
      screen.getByText("12-month average (based on 9 covered months) R 900.00"),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    expect(
      screen.getByText(/Ungrouped · 12-month average \(based on 9 covered months\)/),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("Planned amount for Dining out")).toHaveValue("900.00");
    expect(
      screen.getAllByText(/12-month average \(based on 9 covered months\):/).length,
    ).toBeGreaterThan(0);
    await user.click(screen.getByRole("button", { name: "Add Dining out to budget" }));
    const diningRow = screen.getByLabelText("Planned amount for Dining out").closest("li")!;
    expect(
      within(diningRow).getByText(/12-month average \(based on 9 covered months\):/),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("Planned amount for Dining out")).toHaveValue("900.00");
  });

  it("charts planned against recorded for every planned category", () => {
    const { container } = renderSection(budgetReport());

    expect(screen.getByRole("heading", { name: "Planned versus recorded" })).toBeInTheDocument();
    expect(screen.getByText(/Planned R 5 000\.00 · Recorded R 3 200\.00/)).toBeInTheDocument();
    expect(screen.getByText(/Planned R 2 000\.00 · Recorded R 2 500\.00/)).toBeInTheDocument();
    expect(screen.getByText(/Recorded Net refund R 300\.00/)).toBeInTheDocument();
    // Only Travel spent more than its plan, so only it extends past the bar.
    expect(container.querySelectorAll(".budget-bar-over")).toHaveLength(1);
    expect(container.querySelectorAll(".budget-bar-track")).toHaveLength(3);
  });

  it("names the shared bar scale so a change to the largest planned amount is visible", () => {
    const first = renderSection(budgetReport());
    expect(screen.getByText(/Scale R 5 000\.00/)).toBeInTheDocument();
    first.unmount();

    const raised = budgetReport();
    raised.comparison!.planned_rows = raised.comparison!.planned_rows.map((row) =>
      row.category_id === groceries ? { ...row, planned_amount: "9000.00" } : row,
    );
    renderSection(raised);

    expect(screen.getByText(/Scale R 9 000\.00/)).toBeInTheDocument();
  });

  it("says the comparison shows the saved plan while an edit is unsaved and saves from there", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    expect(screen.queryByText(/This comparison shows the saved plan/)).not.toBeInTheDocument();

    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "4500");

    expect(screen.getByText(/This comparison shows the saved plan/)).toBeInTheDocument();

    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...plan,
        revision: "5",
        categories: plan.categories.map((row) =>
          row.category_id === groceries ? { ...row, planned_amount: "4500.00" } : row,
        ),
      },
    });
    await user.click(screen.getByRole("button", { name: "Save plan changes" }));

    expect(actions.save).toHaveBeenCalledTimes(1);
    const data = actions.save.mock.calls[0][0] as FormData;
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: "4500.00" },
    ]);
    expect(await screen.findByText("Plan saved.")).toBeInTheDocument();
    expect(screen.queryByText(/This comparison shows the saved plan/)).not.toBeInTheDocument();
  });

  it("colours the plan bar green while covered and red once exceeded", () => {
    const { container } = renderSection(budgetReport());
    const chartRows = Array.from(container.querySelectorAll("li")).filter((row) =>
      row.querySelector(".budget-bar-track"),
    );
    const groceries = chartRows.find((row) => row.textContent?.includes("Groceries"));
    const travel = chartRows.find((row) => row.textContent?.includes("Travel"));
    expect(groceries).toBeDefined();
    expect(travel).toBeDefined();

    expect(groceries!.querySelector(".budget-bar-actual-under")).not.toBeNull();
    expect(groceries!.querySelector(".budget-bar-actual-match")).toBeNull();
    expect(groceries!.querySelector(".budget-bar-over")).toBeNull();

    // Travel is over plan: the covered part stays green and only the excess is red.
    expect(travel!.querySelector(".budget-bar-actual-under")).not.toBeNull();
    expect(travel!.querySelector(".budget-bar-actual-match")).toBeNull();
    expect(travel!.querySelector(".budget-bar-over")).not.toBeNull();
  });

  it("turns the bar blue when recorded spending matches the plan exactly", () => {
    const report = budgetReport();
    const travelRow = report.comparison!.planned_rows.find((row) => row.category_id === travel)!;
    travelRow.actual = flow(1, "2000.00", "0.00", "2000.00");
    const { container } = renderSection(report);
    const chartRows = Array.from(container.querySelectorAll("li")).filter((row) =>
      row.querySelector(".budget-bar-track"),
    );
    const travelChart = chartRows.find((row) => row.textContent?.includes("Travel"));

    expect(travelChart).toBeDefined();
    expect(travelChart!.querySelector(".budget-bar-actual-match")).not.toBeNull();
    expect(travelChart!.querySelector(".budget-bar-over")).toBeNull();
  });

  it("orders the planned total, the chart and the planned categories as separate items", () => {
    renderSection(budgetReport());

    const titles = screen
      .getAllByRole("heading", { level: 3 })
      .map((heading) => heading.textContent ?? "");
    expect(titles.indexOf("Planned total")).toBeGreaterThanOrEqual(0);
    expect(titles.indexOf("Planned total")).toBeLessThan(titles.indexOf("Planned versus recorded"));
    expect(titles.indexOf("Planned versus recorded")).toBeLessThan(
      titles.indexOf("Planned categories"),
    );
    const total = screen.getByRole("region", { name: "Planned total" });
    expect(within(total).getByText("R 12 000.00")).toBeInTheDocument();
    expect(
      within(total).getByText(/R 6 300\.00 out · R 900\.00 in · R 5 400\.00 net/),
    ).toBeInTheDocument();
  });

  it("offers the chart values as an accessible table", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByText("View planned versus recorded as a table"));

    const table = screen.getByRole("table", {
      name: /Planned versus recorded, with the same values/,
    });
    const groceriesRow = within(table).getByRole("row", { name: /Groceries/ });
    expect(within(groceriesRow).getByText("R 5 000.00")).toBeInTheDocument();
    expect(within(groceriesRow).getByText("R 3 200.00")).toBeInTheDocument();
    expect(within(groceriesRow).getByText("R 1 800.00")).toBeInTheDocument();
  });

  it("groups chart bars and the disclosure table by configured Expense groups", async () => {
    const user = userEvent.setup();
    const essentials = "88888888-8888-4888-8888-888888888888";
    const housing = "99999999-9999-4999-8999-999999999999";
    const report = budgetReport();
    const travelRow = report.comparison!.planned_rows.find((row) => row.category_id === travel)!;
    travelRow.actual = flow(1, "5000.00", "0.00", "5000.00");
    travelRow.difference = "-3000.00";
    const categoryGroups: CategoryGroupSnapshot = {
      revision: "3",
      groups: [
        { id: essentials, display_name: "Essentials" },
        { id: housing, display_name: "Housing" },
      ],
      categories: [
        { id: groceries, display_name: "Groceries", is_archived: false, group_id: essentials },
        { id: travel, display_name: "Travel", is_archived: false, group_id: essentials },
        { id: health, display_name: "Health", is_archived: true, group_id: null },
      ],
      suggested_groups: [],
    };
    const { container } = renderSection(report, null, categoryGroups);

    const chartRows = Array.from(container.querySelectorAll("li")).filter((row) =>
      row.querySelector(".budget-bar-track"),
    );
    expect(chartRows).toHaveLength(2);
    expect(chartRows[0].textContent).toContain("Essentials (group)");
    expect(chartRows[0].textContent).toContain("Planned R 7 000.00 · Recorded R 8 200.00");
    expect(chartRows[0].querySelector(".budget-bar-over")).not.toBeNull();
    expect(chartRows[1].textContent).toContain("Health (archived)");
    expect(chartRows[1].textContent).not.toContain("Groceries");
    expect(screen.getByText("Scale R 8 200.00")).toBeInTheDocument();
    expect(screen.queryByText(/Housing/)).not.toBeInTheDocument();

    await user.click(screen.getByText("View planned versus recorded as a table"));
    const table = screen.getByRole("table", {
      name: /Planned versus recorded, with the same values/,
    });
    const groupRow = within(table).getByRole("row", { name: /Essentials \(group\)/ });
    expect(within(groupRow).getByText("R 7 000.00")).toBeInTheDocument();
    expect(within(groupRow).getByText("R 8 200.00")).toBeInTheDocument();
    expect(within(groupRow).getByText("-R 1 200.00")).toBeInTheDocument();
    const groceriesRow = within(table).getByRole("row", { name: /Essentials group: Groceries/ });
    expect(within(groceriesRow).getByText("R 5 000.00")).toBeInTheDocument();
    expect(within(groceriesRow).getByText("R 3 200.00")).toBeInTheDocument();
    expect(within(groceriesRow).getByText("R 1 800.00")).toBeInTheDocument();
    const travelTableRow = within(table).getByRole("row", { name: /Essentials group: Travel/ });
    expect(within(travelTableRow).getByText("R 2 000.00")).toBeInTheDocument();
    expect(within(travelTableRow).getByText("R 5 000.00")).toBeInTheDocument();
    expect(within(travelTableRow).getByText("-R 3 000.00")).toBeInTheDocument();
    expect(within(table).queryByRole("row", { name: /Housing/ })).not.toBeInTheDocument();
  });

  it("omits the chart when no category carries a planned amount", () => {
    const report = budgetReport();
    report.comparison!.planned_rows = [];
    report.comparison!.planned_total = {
      planned_amount: "0.00",
      actual: flow(0, "0.00", "0.00", "0.00"),
      difference: "0.00",
    };
    renderSection(report);

    expect(
      screen.queryByRole("heading", { name: "Planned versus recorded" }),
    ).not.toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Planned total" })).not.toBeInTheDocument();
  });

  it("keeps the recorded and suggested links exact and outside Overview filters", () => {
    renderSection(budgetReport());
    const row = screen.getByRole("heading", { level: 4, name: "Groceries" }).closest("li")!;
    const link = within(row).getByRole("link", {
      name: "Open recorded transactions for Groceries",
    });
    const href = link.getAttribute("href") ?? "";

    expect(href).toContain("start_date=2026-11-01");
    expect(href).toContain("end_date=2026-11-20");
    expect(href).toContain(`category_id=${groceries}`);
    expect(href).toContain("category_kind=Expense");
    expect(href).toContain("category_confirmed=true");
    const params = new URL(href, "http://frontend.test").searchParams;
    expect(params.has("financial_account_id")).toBe(false);
    expect(params.has("merchant_tag")).toBe(false);
    expect(params.has("direction")).toBe(false);

    const suggested = within(row)
      .getByRole("link", { name: "Open suggested unconfirmed transactions for Groceries" })
      .getAttribute("href");
    expect(suggested).toContain("category_confirmed=false");
  });

  it("uses a neutral difference when statement coverage is incomplete", () => {
    const report = budgetReport();
    report.comparison!.coverage = {
      ...report.comparison!.coverage,
      partial: true,
      covered_days: 10,
      covered_percentage: "50.0",
      gaps: {
        items: [{ start_date: "2026-11-11", end_date: "2026-11-20", days: 10 }],
        total: 1,
        page: 1,
        page_size: 25,
        has_more: false,
        next_page: null,
        gap_days: 10,
      },
    };

    renderSection(report);

    expect(screen.getAllByText(/Plan less recorded activity R 1 800\.00/).length).toBeGreaterThan(
      0,
    );
    expect(screen.queryByText(/Remaining R 1 800\.00/)).not.toBeInTheDocument();
    expect(screen.getByText(/2026-11-11 to 2026-11-20/)).toBeInTheDocument();
    expect(screen.getByText(/10 of 20 days/)).toBeInTheDocument();
  });

  it("pages Budget coverage gaps on the Budgets page only", () => {
    const report = budgetReport();
    report.comparison!.coverage = {
      ...report.comparison!.coverage,
      partial: true,
      covered_days: 10,
      covered_percentage: "50.0",
      gaps: {
        items: [{ start_date: "2026-11-11", end_date: "2026-11-20", days: 10 }],
        total: 30,
        page: 1,
        page_size: 25,
        has_more: true,
        next_page: 2,
        gap_days: 30,
      },
    };

    // The Budgets page strips Overview filters before this component renders;
    // the gap page therefore carries only the Budgets period.
    renderSection(report);

    const more = screen.getByRole("link", { name: "More uncovered ranges" });
    const href = more.getAttribute("href") ?? "";
    expect(href.startsWith("/budgets?")).toBe(true);
    expect(href).toContain("coverage_page=2");
    expect(href).toContain("mode=calendar");
    expect(href).not.toContain("account=");
    expect(href).not.toContain("category=");
    expect(href).not.toContain("direction=");
  });

  it("does not turn a future period into an elapsed zero-spending claim", () => {
    const report = budgetReport();
    report.comparison!.period = {
      ...report.comparison!.period,
      matched_period_label: "December 2026",
      start_date: "2026-12-01",
      end_date: "2026-12-31",
      is_partial: false,
      is_future: true,
      extends_beyond_today: true,
    };

    renderSection(report);

    expect(screen.getByText(/Future period/)).toBeInTheDocument();
    expect(screen.getAllByText(/future period, no final claim/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/Plan less recorded activity R 1 800\.00/).length).toBeGreaterThan(
      0,
    );
    expect(screen.queryByText(/Remaining R 1 800\.00/)).not.toBeInTheDocument();
  });

  it("makes no plan conclusion for a genuinely empty plan", () => {
    const report = budgetReport();
    report.comparison!.planned_rows = [];
    report.comparison!.planned_total = {
      planned_amount: "0.00",
      actual: flow(0, "0.00", "0.00", "0.00"),
      difference: "0.00",
    };

    renderSection(report);

    expect(screen.getByText(/No categories carry a planned amount yet/)).toBeInTheDocument();
    expect(screen.queryByText(/Matches plan/)).not.toBeInTheDocument();
    expect(screen.queryByText(/^Remaining/)).not.toBeInTheDocument();
    expect(screen.queryByText(/Overspent by/)).not.toBeInTheDocument();
  });

  it("labels an exact custom selection as Custom dates", () => {
    const report = budgetReport();
    report.comparison!.period = {
      ...report.comparison!.period,
      mode: "custom",
      preset: null,
      matched_period_label: "Month to date",
      start_date: "2026-11-01",
      end_date: "2026-11-20",
    };

    renderSection(report);

    expect(screen.getByText(/Custom dates ·/)).toBeInTheDocument();
    expect(screen.getByText(/Month to date/)).toBeInTheDocument();
  });

  it("keeps the standing plan editable for an unsupported period and offers supported choices", () => {
    renderSection({
      ...budgetReport(),
      status: "unsupported_period",
      rejection_reason: "custom_not_single_period",
      comparison: null,
    });

    expect(screen.getByText("This period cannot be compared")).toBeInTheDocument();
    expect(screen.getByText(/do not exactly equal a supported/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Edit plan" })).toBeInTheDocument();
    expect(screen.queryByText("Planned categories")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Month to date" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=month_to_date",
    );
    expect(screen.getByRole("link", { name: "Previous month" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=previous_month",
    );
  });

  it("distinguishes no imported rows and hidden-only rows from zero spending", () => {
    const empty = budgetReport();
    empty.comparison!.imported_row_count = "0";
    empty.comparison!.visible_row_count = "0";
    empty.comparison!.included_row_count = "0";
    const { unmount } = renderSection(empty);
    expect(
      screen.getByText(/No imported transaction rows are recorded for these exact dates/),
    ).toBeInTheDocument();
    unmount();

    const hidden = budgetReport();
    hidden.comparison!.imported_row_count = "2";
    hidden.comparison!.visible_row_count = "0";
    hidden.comparison!.included_row_count = "0";
    renderSection(hidden);
    expect(
      screen.getByText(/2 imported rows are hidden. Hidden rows are not zero spending/),
    ).toBeInTheDocument();
    expect(
      screen.queryByText(/Only Transfer or Excluded|all are Transfer or Excluded/),
    ).not.toBeInTheDocument();
  });

  it("preserves unrelated Overview filters when choosing a supported period", () => {
    const account = "77777777-7777-4777-8777-777777777777";
    const category = "88888888-8888-4888-8888-888888888888";
    render(
      <BudgetsSection
        budget={{
          ...budgetReport(),
          status: "unsupported_period",
          rejection_reason: "custom_not_single_period",
          comparison: null,
        }}
        errorKind={null}
        starts={[]}
        startsError={null}
        state={{
          view: "categories",
          mode: "custom",
          start: "2026-11-01",
          end: "2026-11-10",
          accounts: [account],
          category,
          merchantTag: "untagged",
          direction: "out",
        }}
      />,
    );

    const form = screen.getByLabelText("Named calendar month").closest("form")!;
    expect(within(form).getByDisplayValue(account)).toHaveAttribute("name", "account");
    expect(within(form).getByDisplayValue(category)).toHaveAttribute("name", "category");
    expect(within(form).getByDisplayValue("untagged")).toHaveAttribute("name", "merchant_tag");
    expect(within(form).getByDisplayValue("out")).toHaveAttribute("name", "direction");
    expect(within(form).getByDisplayValue("categories")).toHaveAttribute("name", "view");
    expect(within(form).queryByDisplayValue("2026-11-01")).not.toBeInTheDocument();
  });

  it("recovers the saved plan without inventing comparison values", async () => {
    const user = userEvent.setup();
    actions.read.mockResolvedValue({ ok: true, message: "Current plan loaded.", value: plan });
    renderSection(null, "unavailable");

    await user.click(screen.getByRole("button", { name: "Load plan without comparison" }));

    expect(actions.read).toHaveBeenCalledTimes(1);
    expect(await screen.findByText("Standing plan")).toBeInTheDocument();
    expect(screen.getByText(/Only the saved standing plan is shown/)).toBeInTheDocument();
    expect(screen.queryByText("Planned categories")).not.toBeInTheDocument();
    expect(screen.queryByText(/recorded spending:/)).not.toBeInTheDocument();
  });

  it("shows an unavailable budget as a failure, never as an empty plan or zero", () => {
    renderSection(null, "unavailable");

    expect(screen.getByText(/Budget amounts could not be loaded/)).toBeInTheDocument();
    expect(screen.getByText(/never shown as an empty plan or zero spending/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Retry Budgets" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=month_to_date",
    );
    expect(screen.queryByText("Standing plan")).not.toBeInTheDocument();
  });

  it("saves one changed amount atomically and hides the stale comparison until refresh", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "4500");

    const nextPlan: BudgetSnapshot = {
      ...plan,
      revision: "5",
      categories: plan.categories.map((row) =>
        row.category_id === groceries ? { ...row, planned_amount: "4500.00" } : row,
      ),
    };
    actions.save.mockResolvedValue({ ok: true, message: "Plan saved.", value: nextPlan });

    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    expect(actions.save).toHaveBeenCalledTimes(1);
    const data = actions.save.mock.calls[0][0] as FormData;
    expect(data.get("expected_revision")).toBe("4");
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: "4500.00" },
    ]);
    expect(await screen.findByText("Plan saved.")).toBeInTheDocument();
    expect(screen.getByText(/The current plan differs from this comparison/)).toBeInTheDocument();
    expect(screen.queryByText(/R 3 600\.00 out/)).not.toBeInTheDocument();
    expect(testRouter.refresh).toHaveBeenCalled();
  });

  it("offers the 12-month average and applies it only when chosen", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));

    const input = screen.getByLabelText("Planned amount for Groceries");
    expect(input).toHaveValue("5000.00");
    expect(screen.getByText("R 1 350.00")).toBeInTheDocument();
    expect(screen.queryByText(/· unsaved change/)).not.toBeInTheDocument();

    await user.click(
      screen.getByRole("button", { name: "Use the 12-month average for Groceries" }),
    );

    expect(input).toHaveValue("1350.00");
    expect(screen.getByText(/· unsaved change/)).toBeInTheDocument();

    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...plan,
        revision: "5",
        categories: plan.categories.map((row) =>
          row.category_id === groceries ? { ...row, planned_amount: "1350.00" } : row,
        ),
      },
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    const data = actions.save.mock.calls[0][0] as FormData;
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: "1350.00" },
    ]);
  });

  it("prefills an unplanned category with its 12-month average and adds it in one save", async () => {
    const user = userEvent.setup();
    const report = budgetReport();
    report.plan = {
      ...report.plan,
      categories: report.plan.categories.map((row) =>
        row.category_id === dining ? { ...row, suggested_amount: "900.00" } : row,
      ),
    };
    renderSection(report);

    const input = screen.getByLabelText("New planned amount for Dining out");
    expect(input).toHaveValue("900.00");
    expect(screen.getByText("12-month average R 900.00")).toBeInTheDocument();

    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: {
        ...report.plan,
        revision: "5",
        categories: report.plan.categories.map((row) =>
          row.category_id === dining ? { ...row, planned_amount: "900.00" } : row,
        ),
      },
    });
    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    const data = actions.save.mock.calls[0][0] as FormData;
    expect(data.get("expected_revision")).toBe("4");
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: dining, planned_amount: "900.00" },
    ]);
    expect(await screen.findByText("Dining out added to the standing plan.")).toBeInTheDocument();
    expect(screen.getByText(/the current plan differs from this comparison/i)).toBeInTheDocument();
  });

  it("rejects a non-positive row amount without saving", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    const input = screen.getByLabelText("New planned amount for Dining out");
    await user.clear(input);
    await user.type(input, "0");
    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    expect(actions.save).not.toHaveBeenCalled();
    expect(screen.getByText(/Enter a positive amount for Dining out/)).toBeInTheDocument();
  });

  it("locks row adds after a stale save until the current plan is reloaded", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    actions.save.mockResolvedValue({
      ok: false,
      message: "This plan changed in another tab. Reload the current amounts before trying again.",
      errorKind: "budget_version_conflict",
    });
    await user.type(screen.getByLabelText("New planned amount for Dining out"), "700");

    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    expect(screen.getByText(/changed in another tab/)).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Add Dining out to the standing plan" }),
    ).toBeDisabled();

    actions.read.mockResolvedValue({ ok: true, message: "Current plan loaded.", value: plan });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));

    expect(await screen.findByText("Current plan reloaded.")).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Add Dining out to the standing plan" }),
    ).toBeEnabled();
  });

  it("treats a lost row response as unconfirmed until the plan is read again", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    actions.save.mockRejectedValue(new Error("network down"));
    await user.type(screen.getByLabelText("New planned amount for Dining out"), "700");

    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    expect(screen.getByText(/could not confirm whether the plan was saved/)).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Add Dining out to the standing plan" }),
    ).toBeDisabled();

    actions.read.mockResolvedValue({ ok: true, message: "Current plan loaded.", value: plan });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));
    expect(
      screen.getByRole("button", { name: "Add Dining out to the standing plan" }),
    ).toBeEnabled();
  });

  it("requires an explicit Clear before removing a saved amount", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    expect(actions.save).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent(
      "Use Clear to remove the planned amount for Groceries",
    );

    await user.click(screen.getByRole("button", { name: "Clear Groceries" }));
    actions.save.mockResolvedValue({
      ok: true,
      message: "Plan saved.",
      value: { ...plan, revision: "5" },
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    const data = actions.save.mock.calls[0][0] as FormData;
    expect(JSON.parse(String(data.get("changes")))).toEqual([
      { category_id: groceries, planned_amount: null },
    ]);
  });

  it("rejects a malformed amount and focuses the error summary", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "12.345");
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    expect(actions.save).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent(/at most two decimals/);
    expect(screen.getByRole("alert")).toHaveFocus();
  });

  it("locks the editor after a stale save until the current plan is loaded", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "4600");

    actions.save.mockResolvedValue({
      ok: false,
      errorKind: "budget_version_conflict",
      message: "This plan changed in another tab. Reload the current amounts before trying again.",
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    expect(screen.getByRole("alert")).toHaveTextContent(/changed in another tab/);
    const saveButton = screen.getByRole("button", { name: "Save changed amounts" });
    expect(saveButton).toBeDisabled();
    await user.click(saveButton);
    expect(actions.save).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText("Planned amount for Groceries")).toBeDisabled();

    actions.read.mockResolvedValue({ ok: true, message: "Current plan loaded.", value: plan });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));
    expect(await screen.findByText("Current plan reloaded.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save changed amounts" })).toBeEnabled();
  });

  it("does not start an Add-to-plan write while the editor save is pending", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    await user.clear(screen.getByLabelText("Planned amount for Groceries"));
    await user.type(screen.getByLabelText("Planned amount for Groceries"), "4600");

    let resolveSave: (value: Awaited<ReturnType<typeof actions.save>>) => void = () => {};
    actions.save.mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveSave = resolve;
        }) as never,
    );
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    const addButton = screen.getByRole("button", {
      name: "Add Dining out to the standing plan",
    });
    expect(addButton).toBeDisabled();
    expect(actions.save).toHaveBeenCalledTimes(1);

    resolveSave({ ok: true, message: "Plan saved.", value: { ...plan, revision: "5" } });
    await screen.findByText("Plan saved.");
    // A successful save hides the now-stale comparison, including its rows.
    expect(screen.getByText("The current plan differs from this comparison.")).toBeInTheDocument();
    expect(actions.save).toHaveBeenCalledTimes(1);
  });

  it("does not start the editor while an Add-to-plan write is pending", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    await user.click(screen.getByRole("button", { name: "Edit plan" }));

    let resolveAdd: (value: Awaited<ReturnType<typeof actions.save>>) => void = () => {};
    actions.save.mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveAdd = resolve;
        }) as never,
    );
    await user.type(screen.getByLabelText("New planned amount for Dining out"), "700");
    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    const saveButton = screen.getByRole("button", { name: "Save changed amounts" });
    expect(saveButton).toBeDisabled();
    expect(screen.getByLabelText("Planned amount for Groceries")).toBeDisabled();
    expect(actions.save).toHaveBeenCalledTimes(1);

    resolveAdd({ ok: true, message: "Plan saved.", value: { ...plan, revision: "5" } });
    await screen.findByText(/added to the standing plan/);
    expect(saveButton).toBeEnabled();
  });

  it("keeps row adds locked after a lost reply until the canonical plan is read", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    actions.save.mockRejectedValue(new Error("network down"));
    await user.type(screen.getByLabelText("New planned amount for Dining out"), "700");
    await user.click(screen.getByRole("button", { name: "Add Dining out to the standing plan" }));

    const addButton = screen.getByRole("button", {
      name: "Add Dining out to the standing plan",
    });
    expect(screen.getByText(/could not confirm whether the plan was saved/)).toBeInTheDocument();
    expect(addButton).toBeDisabled();
    expect(screen.getByRole("button", { name: "Save changed amounts" })).toBeDisabled();

    actions.read.mockResolvedValue({ ok: true, message: "Current plan loaded.", value: plan });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));
    expect(await screen.findByText("Current plan reloaded.")).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Add Dining out to the standing plan" }),
    ).toBeEnabled();
    expect(screen.getByRole("button", { name: "Save changed amounts" })).toBeEnabled();
  });

  it("does not claim the plan was saved when a reload finds a newer revision", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());
    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    await user.clear(screen.getByLabelText("Planned amount for Groceries"));
    await user.type(screen.getByLabelText("Planned amount for Groceries"), "4600");
    actions.save.mockResolvedValue({
      ok: false,
      errorKind: "budget_version_conflict",
      message: "This plan changed in another tab. Reload the current amounts before trying again.",
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    actions.read.mockResolvedValue({
      ok: true,
      message: "Current plan loaded.",
      value: { ...plan, revision: "6" },
    });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));
    expect(await screen.findByText("Current plan reloaded.")).toBeInTheDocument();
    expect(screen.getByText("The current plan differs from this comparison.")).toBeInTheDocument();
    expect(screen.queryByText(/The plan was saved/)).not.toBeInTheDocument();
  });

  it("keeps an uncertain write explicit and reloads the canonical plan before retrying", async () => {
    const user = userEvent.setup();
    renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const input = screen.getByLabelText("Planned amount for Groceries");
    await user.clear(input);
    await user.type(input, "4600");

    actions.save.mockResolvedValue({
      ok: false,
      errorKind: "unknown_outcome",
      message:
        "We could not confirm whether the plan was saved. Reload the current plan before trying again.",
    });
    await user.click(screen.getByRole("button", { name: "Save changed amounts" }));

    expect(screen.getByRole("alert")).toHaveTextContent(/could not confirm/);
    expect(
      screen.getByText(/No further save is allowed until the current plan is read/),
    ).toBeInTheDocument();
    const saveButton = screen.getByRole("button", { name: "Save changed amounts" });
    expect(saveButton).toBeDisabled();
    await user.click(saveButton);
    expect(actions.save).toHaveBeenCalledTimes(1);
    expect(screen.getByLabelText("Planned amount for Groceries")).toBeDisabled();

    actions.read.mockResolvedValue({
      ok: false,
      kind: "unavailable",
      message: "The saved plan could not be read.",
    });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));
    expect(screen.getByRole("alert")).toHaveTextContent(/still unconfirmed/);
    expect(saveButton).toBeDisabled();

    actions.read.mockResolvedValue({
      ok: true,
      message: "Current plan loaded.",
      value: { ...plan, revision: "6" },
    });
    await user.click(screen.getByRole("button", { name: "Reload current plan" }));

    expect(actions.read).toHaveBeenCalledTimes(2);
    expect(screen.getByText("Current plan reloaded.")).toBeInTheDocument();
    expect(screen.getByText(/revision 6/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save changed amounts" })).toBeEnabled();
  });

  it("warns when the saved plan advanced elsewhere instead of overwriting quietly", async () => {
    const user = userEvent.setup();
    const { rerender } = renderSection(budgetReport());

    await user.click(screen.getByRole("button", { name: "Edit plan" }));
    const updated = budgetReport({
      plan: {
        ...plan,
        revision: "5",
        categories: plan.categories.map((row) =>
          row.category_id === groceries ? { ...row, planned_amount: "5200.00" } : row,
        ),
      },
    });

    rerender(
      <BudgetsSection
        budget={updated}
        errorKind={null}
        starts={[]}
        startsError={null}
        state={state}
      />,
    );

    expect(screen.getByText(/The saved plan changed elsewhere/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Load current plan" })).toBeInTheDocument();
  });
});
