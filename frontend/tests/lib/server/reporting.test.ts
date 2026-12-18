import { describe, expect, it } from "vitest";

import { budgetQueryForState, reportQueryForState } from "@/lib/server/reporting";

describe("report request builder", () => {
  it("forwards detail pagination and inclusive filters", () => {
    const query = reportQueryForState(
      {
        view: "summary",
        mode: "custom",
        start: "2025-01-01",
        end: "2025-01-31",
        accounts: ["11111111-1111-1111-1111-111111111111"],
        category: "22222222-2222-2222-2222-222222222222",
        direction: "out",
        transactionsPage: 2,
      },
      { view: "category", focus: { categoryId: "22222222-2222-2222-2222-222222222222" } },
    );

    expect(query.view).toBe("category");
    expect(query.period).toEqual({
      mode: "custom",
      start_date: "2025-01-01",
      end_date: "2025-01-31",
    });
    expect(query.filters).toEqual({
      financial_account_id: "11111111-1111-1111-1111-111111111111",
      category_id: "22222222-2222-2222-2222-222222222222",
      direction: "out",
    });
    expect(query.transactions_page).toBe(2);
  });

  it("sends multiple sorted accounts as one financial_account_ids filter", () => {
    const accountA = "11111111-1111-1111-1111-111111111111";
    const accountB = "22222222-2222-2222-2222-222222222222";
    const query = reportQueryForState({
      view: "overview",
      mode: "salary_cycle",
      accounts: [accountB, accountA],
    });

    expect(query.filters).toEqual({ financial_account_ids: [accountA, accountB] });
  });

  it("derives only the budget period and coverage page from Overview state", () => {
    const query = budgetQueryForState({
      view: "categories",
      mode: "calendar",
      preset: "month_to_date",
      accounts: ["11111111-1111-1111-1111-111111111111"],
      category: "22222222-2222-2222-2222-222222222222",
      merchantTag: "untagged",
      direction: "out",
      transactionsPage: 3,
      tagInPage: 2,
      tagOutPage: 4,
      coveragePage: 2,
      comparisonCoveragePage: 5,
      categoryChangesPage: 6,
    });

    expect(query).toEqual({
      period: { mode: "calendar", preset: "month_to_date" },
      coverage_page: 2,
    });
    expect(query).not.toHaveProperty("filters");
    expect(query).not.toHaveProperty("view");
    expect(query).not.toHaveProperty("transactions_page");
    expect(query).not.toHaveProperty("tag_in_page");
    expect(query).not.toHaveProperty("comparison_coverage_page");
  });

  it("keeps the selected salary, named month and custom boundaries for Budgets", () => {
    expect(
      budgetQueryForState({
        view: "summary",
        mode: "salary_cycle",
        cycleStartId: "11111111-1111-1111-1111-111111111111",
      }).period,
    ).toEqual({
      mode: "salary_cycle",
      cycle_start_id: "11111111-1111-1111-1111-111111111111",
    });

    expect(
      budgetQueryForState({ view: "summary", mode: "calendar", preset: "month", month: "2026-10" })
        .period,
    ).toEqual({ mode: "calendar", preset: "month", month: "2026-10" });

    expect(
      budgetQueryForState({
        view: "summary",
        mode: "custom",
        start: "2026-11-01",
        end: "2026-11-20",
      }).period,
    ).toEqual({ mode: "custom", start_date: "2026-11-01", end_date: "2026-11-20" });
  });
});
