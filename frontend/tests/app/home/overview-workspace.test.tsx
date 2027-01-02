import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/budget-actions", () => ({
  readBudgetPlanAction: vi.fn(),
  saveBudgetPlanAction: vi.fn(),
}));

import OverviewWorkspace from "@/app/home/overview-workspace";
import type { Category, FinancialAccount, ReportResponse } from "@/lib/server/backend-client";

const descriptor = {
  start_date: "2026-10-01",
  end_date: "2026-10-31",
  financial_account_id: null,
  category_id: null,
  merchant_tag: null,
  category_kind: null,
  direction: "out",
  visibility: "visible",
  calculation_scope: "included",
  excluded_category_ids: null,
};

const report = {
  status: "ready",
  as_of: "2026-11-15T10:00:00Z",
  today: "2026-11-15",
  timezone: "Africa/Johannesburg",
  sequence_revision: "1",
  view: "overview",
  period_mode: "calendar",
  period: {
    mode: "calendar",
    preset: "month",
    label: "October 2026",
    start_date: "2026-10-01",
    end_date: "2026-10-31",
    is_partial: false,
    is_future: false,
    is_open_salary_cycle: false,
    cycle_start_id: null,
    note: null,
  },
  comparison: null,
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
  current: {
    money: {
      money_in: "0.00",
      money_out: "300.00",
      net: "-300.00",
      included_count: 3,
      zero_count: 0,
    },
    money_in_descriptor: descriptor,
    money_out_descriptor: descriptor,
    net_descriptor: descriptor,
    uncategorised_in_descriptor: descriptor,
    uncategorised_out_descriptor: descriptor,
    unconfirmed_descriptor: descriptor,
    uncategorised_count: 0,
    uncategorised_money_in: "0.00",
    uncategorised_money_out: "0.00",
    categorised_coverage_percentage: "100.0",
    unconfirmed_category_count: 0,
    tagged_count: 0,
    untagged_count: 3,
    untagged_money_in: "0.00",
    untagged_money_out: "300.00",
    tag_coverage_percentage: null,
    transfers: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
    excluded: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
    hidden: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
    hidden_descriptor: descriptor,
    transfers_descriptor: descriptor,
    excluded_descriptor: descriptor,
  },
  prior: null,
  categories: {
    money_in: {
      ranks: [],
      uncategorised: null,
      other: {
        amount: "0.00",
        count: 0,
        excluded_category_ids: [],
        prior_amount: null,
        change_percentage: null,
        descriptor,
      },
      other_ranks: [],
    },
    money_out: {
      ranks: [
        {
          id: "11111111-1111-1111-1111-111111111111",
          display_name: "Groceries",
          kind: "Expense",
          is_archived: false,
          amount: "100.00",
          count: 1,
          share: "33.3",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
      ],
      uncategorised: null,
      other: {
        amount: "200.00",
        count: 2,
        excluded_category_ids: [],
        prior_amount: null,
        change_percentage: null,
        descriptor,
      },
      other_ranks: [
        {
          id: "22222222-2222-2222-2222-222222222222",
          display_name: "Medical and insurance",
          kind: "Expense",
          is_archived: false,
          amount: "150.00",
          count: 1,
          share: "50.0",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
        {
          id: "33333333-3333-3333-3333-333333333333",
          display_name: "Subscriptions",
          kind: "Expense",
          is_archived: false,
          amount: "50.00",
          count: 1,
          share: "16.7",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
      ],
    },
  },
  tags: {
    money_in: {
      ranks: [],
      untagged: { amount: "0.00", count: 0, descriptor },
      other: {
        direction: "in",
        items: [],
        total: 0,
        page: 1,
        page_size: 25,
        has_more: false,
        next_page: null,
      },
      all_ranks: [],
    },
    money_out: {
      ranks: [],
      untagged: { amount: "5.00", count: 1, descriptor },
      other: {
        direction: "out",
        items: [],
        total: 0,
        page: 1,
        page_size: 25,
        has_more: false,
        next_page: null,
      },
      all_ranks: [
        {
          id: "44444444-4444-4444-4444-444444444444",
          display_name: "Tag low 10",
          is_archived: false,
          amount: "10.00",
          count: 1,
          share: "10.0",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
        {
          id: "55555555-5555-5555-5555-555555555555",
          display_name: "Tag high 70",
          is_archived: false,
          amount: "70.00",
          count: 1,
          share: "70.0",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
        {
          id: "66666666-6666-6666-6666-666666666666",
          display_name: "Tag mid 30",
          is_archived: false,
          amount: "30.00",
          count: 1,
          share: "30.0",
          prior_amount: null,
          change_percentage: null,
          descriptor,
        },
      ],
    },
    overlap_disclosure: true,
  },
  trend: null,
  category_trend: null,
  coverage: null,
  focus_group: null,
  transactions: null,
  category_changes: null,
  setup: null,
  policy_labels: [],
} as unknown as ReportResponse;

describe("overview category breakdown", () => {
  it("groups Money out rows behind a keyboard disclosure without changing the headline", async () => {
    const fuelId = "77777777-7777-4777-8777-777777777777";
    const parkingId = "88888888-8888-4888-8888-888888888888";
    const groceriesId = "99999999-9999-4999-8999-999999999999";
    const groupedReport = {
      ...report,
      current: {
        ...report.current,
        money: {
          money_in: "0.00",
          money_out: "300.00",
          net: "-300.00",
          included_count: 4,
          zero_count: 0,
        },
      },
      expense_group_breakdown: {
        groups: [
          {
            id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
            display_name: "Transport",
            amount: "100.00",
            prior_amount: "80.00",
            categories: [
              {
                id: fuelId,
                display_name: "Fuel",
                is_archived: false,
                amount: "90.00",
                count: 1,
                prior_amount: "60.00",
                prior_count: 1,
                descriptor: { ...descriptor, category_id: fuelId },
              },
              {
                id: parkingId,
                display_name: "Parking and tolls",
                is_archived: true,
                amount: "10.00",
                count: 1,
                prior_amount: "20.00",
                prior_count: 1,
                descriptor: { ...descriptor, category_id: parkingId },
              },
            ],
          },
        ],
        ungrouped: [
          {
            id: groceriesId,
            display_name: "Groceries",
            is_archived: false,
            amount: "200.00",
            count: 2,
            prior_amount: "150.00",
            prior_count: 2,
            descriptor: { ...descriptor, category_id: groceriesId },
          },
        ],
      },
    } as unknown as ReportResponse;
    const user = userEvent.setup();

    render(
      <OverviewWorkspace
        accounts={[]}
        categories={[]}
        error={null}
        report={groupedReport}
        starts={[]}
        state={{
          view: "categories",
          mode: "calendar",
          preset: "month",
          month: "2026-10",
        }}
        tags={[]}
      />,
    );

    expect(screen.getByRole("heading", { name: "Money in by category" })).toBeInTheDocument();
    expect(screen.getByText(/Money out by expense group/)).toBeInTheDocument();
    expect(screen.getAllByText(/prior/).length).toBeGreaterThan(0);

    const card = screen.getByText(/Money out by expense group/).closest("div");
    expect(card).not.toBeNull();
    // Named groups come before ungrouped rows even when an ungrouped category
    // has the larger current amount.
    expect(card!.querySelector("ul")?.firstElementChild?.textContent).toContain("Transport");
    const disclosure = card!.querySelector("details")!;
    const summary = disclosure.querySelector("summary")!;
    expect(disclosure.open).toBe(false);

    summary.focus();
    expect(document.activeElement).toBe(summary);
    await user.click(summary);
    expect(disclosure.open).toBe(true);
    expect(screen.getAllByText("Fuel").length).toBeGreaterThan(0);
    expect(screen.getAllByText(/Parking and tolls/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/R 90\.00/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/R 200\.00/).length).toBeGreaterThan(0);

    const categoryLink = screen.getAllByRole("link", { name: /Fuel/ })[0];
    expect(categoryLink.getAttribute("href")).toContain(
      "category=77777777-7777-4777-8777-777777777777",
    );
    await user.click(screen.getByText("View money out by group as a table"));
    expect(screen.getByRole("rowheader", { name: "Fuel in group Transport" })).toBeInTheDocument();
    expect(
      screen.getByRole("rowheader", {
        name: "Parking and tolls (archived) in group Transport",
      }),
    ).toBeInTheDocument();
    expect(screen.getByText(/Groups use current membership/)).toBeInTheDocument();
  });

  it("lists a prior-only group above ungrouped current spending", async () => {
    const housingId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const electricityId = "77777777-7777-4777-8777-777777777777";
    const groceriesId = "99999999-9999-4999-8999-999999999999";
    const priorOnlyReport = {
      ...report,
      current: {
        ...report.current,
        money: {
          money_in: "0.00",
          money_out: "200.00",
          net: "-200.00",
          included_count: 2,
          zero_count: 0,
        },
      },
      expense_group_breakdown: {
        groups: [
          {
            id: housingId,
            display_name: "Housing",
            amount: "0.00",
            prior_amount: "9024.00",
            categories: [
              {
                id: electricityId,
                display_name: "Electricity",
                is_archived: false,
                amount: "0.00",
                count: 0,
                prior_amount: "9024.00",
                prior_count: 1,
                descriptor: null,
              },
            ],
          },
        ],
        ungrouped: [
          {
            id: groceriesId,
            display_name: "Groceries",
            is_archived: false,
            amount: "200.00",
            count: 2,
            prior_amount: null,
            prior_count: null,
            descriptor: { ...descriptor, category_id: groceriesId },
          },
        ],
      },
    } as unknown as ReportResponse;
    const user = userEvent.setup();

    render(
      <OverviewWorkspace
        accounts={[]}
        categories={[]}
        error={null}
        report={priorOnlyReport}
        starts={[]}
        state={{
          view: "categories",
          mode: "calendar",
          preset: "month",
          month: "2026-12",
        }}
        tags={[]}
      />,
    );

    const card = screen.getByText(/Money out by expense group/).closest("div")!;
    const list = card.querySelector("ul")!;
    expect(list.firstElementChild?.textContent).toContain("Housing");
    expect(list.lastElementChild?.textContent).toContain("Groceries");

    await user.click(list.querySelector("summary")!);
    expect(screen.getAllByText("Electricity").length).toBeGreaterThan(0);
    expect(screen.getAllByText(/prior/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/R 9 024\.00/).length).toBeGreaterThan(0);
  });

  it("shows grouped Money out on Categories when the report carries a group projection", () => {
    const grouped = {
      ...report,
      expense_group_breakdown: {
        groups: [
          {
            id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
            display_name: "Transport",
            amount: "100.00",
            prior_amount: null,
            categories: [
              {
                id: "77777777-7777-4777-8777-777777777777",
                display_name: "Fuel",
                is_archived: false,
                amount: "100.00",
                count: 1,
                prior_amount: null,
                prior_count: null,
                descriptor,
              },
            ],
          },
        ],
        ungrouped: [],
      },
    } as unknown as ReportResponse;

    render(
      <OverviewWorkspace
        accounts={[]}
        categories={[]}
        error={null}
        report={grouped}
        starts={[]}
        state={{
          view: "categories",
          mode: "calendar",
          preset: "month",
          month: "2026-10",
        }}
        tags={[]}
      />,
    );

    expect(screen.getByRole("heading", { name: "Money out by expense group" })).toBeInTheDocument();
    expect(
      screen.queryByRole("heading", { name: "Money out by category" }),
    ).not.toBeInTheDocument();
    expect(screen.getAllByText("Fuel").length).toBeGreaterThan(0);
  });

  it("keeps the flat Money out ordering on Categories when no group projection is returned", () => {
    render(
      <OverviewWorkspace
        accounts={[]}
        categories={[]}
        error={null}
        report={report}
        starts={[]}
        state={{
          view: "categories",
          mode: "calendar",
          preset: "month",
          month: "2026-10",
        }}
        tags={[]}
      />,
    );

    expect(screen.queryByText("Other categories in detail")).not.toBeInTheDocument();
    expect(screen.queryByText("Other categories")).not.toBeInTheDocument();
    expect(screen.getAllByText("Medical and insurance").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Groceries").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Subscriptions").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 150.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 100.00").length).toBeGreaterThan(0);
    expect(screen.getAllByText("R 50.00").length).toBeGreaterThan(0);

    const medical = screen.getAllByText("Medical and insurance")[0];
    const groceries = screen.getAllByText("Groceries")[0];
    const subscriptions = screen.getAllByText("Subscriptions")[0];
    const follows = (later: Element, earlier: Element) =>
      Boolean(later.compareDocumentPosition(earlier) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(follows(medical, groceries)).toBe(true);
    expect(follows(groceries, subscriptions)).toBe(true);
  });

  it("lists merchant tags in descending amount order on Tags with the overlap disclosure", () => {
    render(
      <OverviewWorkspace
        accounts={[]}
        categories={[]}
        error={null}
        report={report}
        starts={[]}
        state={{
          view: "tags",
          mode: "calendar",
          preset: "month",
          month: "2026-10",
        }}
        tags={[]}
      />,
    );

    expect(screen.getByRole("heading", { name: "Merchant tags" })).toBeInTheDocument();
    expect(screen.queryByText("Other tags")).not.toBeInTheDocument();
    const high = screen.getAllByText("Tag high 70")[0];
    const mid = screen.getAllByText("Tag mid 30")[0];
    const low = screen.getAllByText("Tag low 10")[0];
    const follows = (later: Element, earlier: Element) =>
      Boolean(later.compareDocumentPosition(earlier) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(follows(high, mid)).toBe(true);
    expect(follows(mid, low)).toBe(true);
  });

  const activeAccount: FinancialAccount = {
    id: "66666666-6666-4666-8666-666666666666",
    display_name: "Cheque account",
    institution: "Example Bank",
    currency: "ZAR",
    is_archived: false,
    transaction_count: 0,
    created_at: "2026-11-01T00:00:00Z",
    updated_at: "2026-11-01T00:00:00Z",
  };
  const starterCategories: Category[] = [
    {
      id: "77777777-7777-4777-8777-777777777777",
      display_name: "Uncategorised",
      kind: "Uncategorised",
      is_system: true,
      is_default: true,
      is_archived: false,
      transaction_count: 0,
      created_at: "2026-11-01T00:00:00Z",
      updated_at: "2026-11-01T00:00:00Z",
    },
    {
      id: "88888888-8888-4888-8888-888888888888",
      display_name: "Groceries",
      kind: "Expense",
      is_system: false,
      is_default: true,
      is_archived: false,
      transaction_count: 0,
      created_at: "2026-11-01T00:00:00Z",
      updated_at: "2026-11-01T00:00:00Z",
    },
    {
      id: "99999999-9999-4999-8999-999999999999",
      display_name: "Transport",
      kind: "Expense",
      is_system: false,
      is_default: true,
      is_archived: false,
      transaction_count: 0,
      created_at: "2026-11-01T00:00:00Z",
      updated_at: "2026-11-01T00:00:00Z",
    },
  ];
  const emptyReport = {
    ...report,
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
      inventory_empty: true,
      message: "Import a statement first, then confirm a salary receipt date.",
      alternatives: ["calendar", "custom"],
    },
  } as unknown as ReportResponse;

  it("guides an empty workspace through its first account, import, categories and tags", () => {
    render(
      <OverviewWorkspace
        accounts={[]}
        categories={starterCategories}
        error={null}
        report={emptyReport}
        starts={[]}
        state={{
          view: "overview",
          mode: "salary_cycle",
        }}
        tags={[]}
      />,
    );

    expect(
      screen.getByRole("heading", { name: "Set up your Zargus workspace" }),
    ).toBeInTheDocument();
    expect(screen.getByText(/Every account uses South African rand \(ZAR\)/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Add an account" })).toHaveAttribute(
      "href",
      "/settings?tab=accounts",
    );
    expect(screen.getByRole("link", { name: "Import a statement" })).toHaveAttribute(
      "href",
      "/imports",
    );
    expect(screen.getByRole("link", { name: "Review categories" })).toHaveAttribute(
      "href",
      "/settings?tab=categories",
    );
    expect(screen.getByRole("link", { name: "Manage tags" })).toHaveAttribute(
      "href",
      "/settings?tab=merchant-tags",
    );
    expect(screen.getByText(/Your workspace starts with 2 default categories/)).toBeInTheDocument();
    expect(screen.getByText(/Merchant tags are optional and start empty/)).toBeInTheDocument();
    expect(screen.queryByText("Set up salary-cycle reporting")).not.toBeInTheDocument();
  });

  it("marks the account step done and prompts the first import once an account exists", () => {
    render(
      <OverviewWorkspace
        accounts={[activeAccount]}
        categories={starterCategories}
        error={null}
        report={emptyReport}
        starts={[]}
        state={{
          view: "overview",
          mode: "salary_cycle",
        }}
        tags={[]}
      />,
    );

    expect(
      screen.getByRole("heading", { name: "Set up your Zargus workspace" }),
    ).toBeInTheDocument();
    expect(screen.getByText("Done")).toBeInTheDocument();
    expect(screen.getByText("Next")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Manage accounts" })).toHaveAttribute(
      "href",
      "/settings?tab=accounts",
    );
  });

  it("hides getting-started guidance once an account and imported transactions exist", () => {
    render(
      <OverviewWorkspace
        accounts={[activeAccount]}
        categories={starterCategories}
        error={null}
        report={report}
        starts={[]}
        state={{
          view: "overview",
          mode: "calendar",
          preset: "month",
          month: "2026-10",
        }}
        tags={[]}
      />,
    );

    expect(
      screen.queryByRole("heading", { name: "Set up your Zargus workspace" }),
    ).not.toBeInTheDocument();
  });
});
