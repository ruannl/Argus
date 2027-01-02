/**
 * Synthetic presentation fixture, NOT an authorization or finance integration test.
 * No database, real credentials, customer records, uploads or external services.
 * Runs only on loopback with an explicit test application/session token.
 */
import { createServer } from "node:http";
import type {
  BudgetReportResponse,
  BudgetSnapshot,
  CategoryGroupSnapshot,
  TransactionPage,
  ImportReviewDetail,
  ReportResponse,
  ReportFilterDescriptor,
  ReportCategoryBreakdown,
  ReportCategoryRank,
  ReportExpenseGroupBreakdown,
} from "../../../src/lib/server/backend-client";
import type { Goal, GoalEntry } from "../../../src/lib/goal-contract";

export const ids = {
  account: "11111111-1111-4111-8111-111111111111",
  accountB: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
  accountArchived: "cccccccc-cccc-4ccc-8ccc-cccccccccccc",
  category: "22222222-2222-4222-8222-222222222222",
  tag: "33333333-3333-4333-8333-333333333333",
  transaction: "44444444-4444-4444-8444-444444444444",
  statement: "55555555-5555-4555-8555-555555555555",
  review: "66666666-6666-4666-8666-666666666666",
  ownerStatement: "55555555-5555-4555-8555-555555555556",
  correctedStatement: "88888888-8888-4888-8888-888888888889",
};
const date = "2026-11-01T00:00:00Z";
const future = "2099-11-22T00:00:00Z";
const times = { created_at: date, updated_at: date };
const category = {
  id: ids.category,
  display_name: "Household essentials and groceries",
  kind: "Expense" as const,
  is_system: false,
  is_default: false,
  is_archived: false,
  transaction_count: 2,
  ...times,
};
let categoryState = { ...category, kind: category.kind as string };
let categoryDeleted = false;
let suggestionExclusions: {
  id: string;
  keyword: string;
  created_at: string;
  updated_at: string;
}[] = [];
let budgetAmount: string | null = "5000.00";
let budgetRevision = 1;

const groupCategoryIds = {
  fuel: "aaaaaaa1-aaaa-4aaa-8aaa-aaaaaaaaaaa1",
  parking: "aaaaaaa2-aaaa-4aaa-8aaa-aaaaaaaaaaa2",
  groceries: "aaaaaaa3-aaaa-4aaa-8aaa-aaaaaaaaaaa3",
  internet: "aaaaaaa4-aaaa-4aaa-8aaa-aaaaaaaaaaa4",
  phone: "aaaaaaa5-aaaa-4aaa-8aaa-aaaaaaaaaaa5",
  childcare: "aaaaaaa6-aaaa-4aaa-8aaa-aaaaaaaaaaa6",
  pets: "aaaaaaa7-aaaa-4aaa-8aaa-aaaaaaaaaaa7",
  homeSecurity: "aaaaaaa8-aaaa-4aaa-8aaa-aaaaaaaaaaa8",
  debtRepayments: "aaaaaaa9-aaaa-4aaa-8aaa-aaaaaaaaaaa9",
};

const groupCategories = [
  { id: groupCategoryIds.fuel, display_name: "Fuel", is_archived: false },
  { id: groupCategoryIds.parking, display_name: "Parking and tolls", is_archived: false },
  { id: groupCategoryIds.groceries, display_name: "Groceries", is_archived: false },
  { id: groupCategoryIds.internet, display_name: "Internet", is_archived: false },
  { id: groupCategoryIds.phone, display_name: "Phone / mobile", is_archived: false },
  { id: groupCategoryIds.childcare, display_name: "Childcare", is_archived: false },
  { id: groupCategoryIds.pets, display_name: "Pets", is_archived: false },
  { id: groupCategoryIds.homeSecurity, display_name: "Home security", is_archived: false },
  { id: groupCategoryIds.debtRepayments, display_name: "Debt repayments", is_archived: false },
];

const groupAmounts: Record<string, string> = {
  [groupCategoryIds.fuel]: "900.00",
  [groupCategoryIds.parking]: "100.00",
  [groupCategoryIds.groceries]: "200.00",
  [groupCategoryIds.internet]: "0.00",
  [groupCategoryIds.phone]: "0.00",
  [groupCategoryIds.childcare]: "0.00",
  [groupCategoryIds.pets]: "0.00",
  [groupCategoryIds.homeSecurity]: "0.00",
  [groupCategoryIds.debtRepayments]: "0.00",
};

let groups: Array<{ id: string; display_name: string }> = [];
let groupMemberships = new Map<string, string>();
let groupRevision = 0;

const suggestedGroupDefinitions = [
  {
    display_name: "Transport",
    categories: ["Fuel", "Public transport and rides", "Vehicle maintenance", "Parking and tolls"],
  },
  { display_name: "Health", categories: ["Medical aid", "Medical insurance", "Medical expenses"] },
  { display_name: "Insurance", categories: ["Short-term insurance", "Life and funeral cover"] },
  { display_name: "Connectivity", categories: ["Internet", "Phone / mobile"] },
  {
    display_name: "Everyday",
    categories: [
      "Groceries",
      "Dining out",
      "Clothing",
      "Personal care",
      "Household goods",
      "Childcare",
      "Pets",
      "Home security",
      "Education",
      "Entertainment",
      "Subscriptions",
      "Travel",
      "Gifts and donations",
    ],
  },
  {
    display_name: "Admin",
    categories: ["Debt repayments", "Bank fees and charges", "Other expenses"],
  },
];

function categoryGroupSnapshot(): CategoryGroupSnapshot {
  return {
    revision: String(groupRevision),
    groups: groups.map((group) => ({ ...group })),
    categories: groupCategories.map((row) => ({
      ...row,
      group_id: groupMemberships.get(row.id) ?? null,
    })),
    suggested_groups: suggestedGroupDefinitions.map((group) => ({
      ...group,
      already_exists: groups.some(
        (existing) => existing.display_name.toLowerCase() === group.display_name.toLowerCase(),
      ),
    })),
  };
}

function expenseGroupBreakdown(): ReportExpenseGroupBreakdown | undefined {
  const contributingGroups = groups
    .map((group) => {
      const members = groupCategories
        .filter((row) => groupMemberships.get(row.id) === group.id)
        .filter((row) => groupAmounts[row.id] !== "0.00")
        .map((row) => ({
          ...row,
          amount: groupAmounts[row.id],
          count: 1,
          prior_amount: null,
          prior_count: null,
          descriptor: { ...descriptor, category_id: row.id, direction: "out" as const },
        }));
      const total = members.reduce((sum, row) => sum + Number(row.amount), 0);
      return {
        id: group.id,
        display_name: group.display_name,
        amount: total.toFixed(2),
        prior_amount: null,
        categories: members,
      };
    })
    .filter((group) => group.categories.length > 0);
  if (contributingGroups.length === 0) {
    return undefined;
  }
  const ungrouped = groupCategories
    .filter((row) => !groupMemberships.has(row.id))
    .filter((row) => groupAmounts[row.id] !== "0.00")
    .map((row) => ({
      ...row,
      amount: groupAmounts[row.id],
      count: 1,
      prior_amount: null,
      prior_count: null,
      descriptor: { ...descriptor, category_id: row.id, direction: "out" as const },
    }));

  return { groups: contributingGroups, ungrouped };
}
const tag = {
  id: ids.tag,
  display_name: "Synthetic corner shop",
  is_archived: false,
  transaction_count: 1,
  ...times,
};
const financialAccount = {
  id: ids.account,
  display_name: "Synthetic everyday account",
  institution: "Example institution",
  currency: "ZAR",
  is_archived: false,
  transaction_count: 2,
  ...times,
};
const financialAccountB = {
  id: ids.accountB,
  display_name: "Synthetic savings account",
  institution: null,
  currency: "ZAR",
  is_archived: false,
  transaction_count: 0,
  ...times,
};
const financialAccountArchived = {
  id: ids.accountArchived,
  display_name: "Synthetic archive account",
  institution: "Old institution",
  currency: "ZAR",
  is_archived: true,
  transaction_count: 0,
  ...times,
};
const transaction = {
  id: ids.transaction,
  version: 1,
  transaction_date: "2026-11-03",
  description: "Synthetic groceries — monthly household purchase",
  amount: "-1234.56",
  currency: "ZAR" as const,
  direction: "out" as const,
  financial_account: {
    id: ids.account,
    display_name: financialAccount.display_name,
    institution: financialAccount.institution,
    is_archived: false,
  },
  category,
  category_confirmed: true,
  merchant_tags: [tag],
  statement_import: {
    id: ids.statement,
    statement_label: "Synthetic November statement",
    source_type: "fnb_csv",
    is_hidden: false,
  },
  is_hidden_by_user: false,
  effective_hidden: false,
  hidden_reason: "none" as const,
};
const diagnostic = { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" };
const money = {
  money_in: "0.00",
  money_out: "1234.56",
  net: "-1234.56",
  included_count: 2,
  transfers: diagnostic,
  excluded: diagnostic,
};
const transactions: TransactionPage = {
  transactions: [
    transaction,
    {
      ...transaction,
      id: "77777777-7777-4777-8777-777777777777",
      description: "Synthetic unconfirmed zero-value record",
      amount: "0.00",
      direction: "zero",
      category_confirmed: false,
      merchant_tags: [],
    },
  ],
  inventory_count: 2,
  matching_visible_count: 2,
  matching_hidden_count: 0,
  matching_total: 2,
  filtered_total: 2,
  page: 1,
  page_size: 25,
  sort_by: "date",
  sort_direction: "desc",
  money_totals: money,
  suggestions: [
    {
      transaction_id: transaction.id,
      suggested_tags: [
        {
          id: "tag-synthetic-row-suggestion",
          display_name: "Synthetic row suggestion",
          is_archived: false,
        },
      ],
      has_more_suggestions: false,
    },
  ],
  transaction_health: { total: 2, attention: 1, unconfirmed: 1, uncategorised: 0 },
};
const statement = {
  id: ids.statement,
  financial_account_id: ids.account,
  source_type: "fnb_csv",
  statement_label: transaction.statement_import.statement_label,
  source_filename: "synthetic-november-statement.csv",
  start_date: "2026-11-01",
  end_date: "2026-11-21",
  total_rows: 2,
  imported_count: 2,
  suppressed_count: 0,
  skipped_count: 0,
  possible_duplicate_count: 0,
  exact_override_count: 0,
  statement_override_count: 0,
  is_hidden: false,
  version: 1,
  live_hidden_count: 0,
  ...times,
};
const review: ImportReviewDetail = {
  summary: {
    id: ids.review,
    financial_account_id: ids.account,
    source_kind: "fnb_csv",
    start_date: "2026-11-01",
    end_date: "2026-11-21",
    version: 1,
    status: "Prepared",
    expires_at: future,
    total_rows: 1,
    imported_count: 1,
    suppressed_count: 0,
    skipped_count: 0,
    invalid_unskipped_count: 1,
    within_file_pending_count: 0,
    possible_duplicate_count: 0,
    exact_override_count: 0,
    categorised_count: 0,
    statement_override: false,
    statement_override_count: 0,
    summary_hash: "synthetic-review-hash",
  },
  page: {
    page: 1,
    page_size: 25,
    total: 1,
    rows: [
      {
        row_id: "row-1",
        source_line: 2,
        source_page: null,
        source_row_number: 1,
        raw_values: {
          date: "2026/11/03",
          amount: "invalid",
          description: "Synthetic invalid amount",
        },
        transaction_date: "2026-11-03",
        description: "Synthetic invalid amount",
        amount: null,
        validation_codes: ["invalid_amount"],
        warnings: [],
        duplicate_state: "none",
        duplicate_reasons: [],
        matching_import_ids: [],
        near_candidates: [],
        near_candidate_total: 0,
        within_file_group: null,
        within_file_state: "none",
        skip: false,
        override: false,
        suggested_tag_ids: [ids.tag],
        selected_tag_ids: [],
        suggested_tag_evidence: {
          [ids.tag]: { kind: "tag_name", used_count: null, total_count: null },
        },
        suggested_category_id: ids.category,
        suggested_category_evidence: { kind: "alias", used_count: null, total_count: null },
        selected_category_id: ids.category,
        category_decided: false,
      },
    ],
  },
};
const descriptor: ReportFilterDescriptor = {
  start_date: "2026-11-01",
  end_date: "2026-11-21",
  financial_account_id: null,
  category_id: null,
  merchant_tag: null,
  category_kind: null,
  category_confirmed: null,
  direction: null,
  visibility: "visible",
  calculation_scope: "included",
  excluded_category_ids: null,
};

const trendMonthStarts = [
  ["2026-06-01", "2026-06-30", "Jun 2026", false, "covered"],
  ["2026-07-01", "2026-07-31", "Jul 2026", false, "covered"],
  ["2026-08-01", "2026-08-31", "Aug 2026", false, "covered"],
  ["2026-09-01", "2026-09-30", "Sep 2026", false, "covered"],
  ["2026-10-01", "2026-10-31", "Oct 2026", false, "covered"],
  ["2026-11-01", "2026-11-21", "Nov 2026", true, "partial"],
] as const;

type CategoryTrend = NonNullable<ReportResponse["category_trend"]>;
type CategoryTrendCell = CategoryTrend["categories"][number]["months"][number];

type TrendChange = CategoryTrendCell["change"];
type TrendMonth = CategoryTrend["months"][number];

function fixtureTrendCell(
  categoryId: string,
  month: (typeof trendMonthStarts)[number],
  amount: string,
  count: number,
  change: TrendChange,
): CategoryTrendCell {
  return {
    amount,
    count,
    change,
    descriptor: {
      ...descriptor,
      start_date: month[0],
      end_date: month[1],
      financial_account_id: ids.account,
      category_id: categoryId,
      direction: "out",
    },
  };
}

const change = (
  currentAmount: string,
  priorAmount: string,
  state: TrendChange["state"],
  percentage: string | null,
): TrendChange => ({
  current_amount: currentAmount,
  prior_amount: priorAmount,
  state,
  change_percentage: percentage,
});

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

const trendMonths: TrendMonth[] = trendMonthStarts.map(
  ([start_date, end_date, label, is_partial, coverage], index) => {
    const previous = index === 0 ? mayPeriod : undefined;
    const priorStart = previous?.start_date ?? trendMonthStarts[index - 1][0];
    const priorEnd = is_partial
      ? "2026-10-21"
      : (previous?.end_date ?? trendMonthStarts[index - 1][1]);

    return {
      start_date,
      end_date,
      label,
      is_partial,
      coverage,
      comparison: {
        current_period: {
          ...mayPeriod,
          preset: is_partial ? "month_to_date" : "month",
          label: is_partial ? "Month to date" : label,
          start_date,
          end_date,
          is_partial,
        },
        prior_period: {
          ...mayPeriod,
          preset: is_partial ? "month_to_date" : "month",
          label: is_partial ? "Same period last month" : "Previous calendar month",
          start_date: priorStart,
          end_date: priorEnd,
        },
        label: is_partial ? "Same period last month" : "Previous calendar month",
        shorter_prior: false,
        current_coverage: coverage,
        prior_coverage: "covered",
        has_prior_included_data: true,
        availability: is_partial ? "incomplete_coverage" : "available",
        unavailable_reason: null,
      },
    };
  },
);

const groceryChanges: TrendChange[] = [
  change("600.00", "550.00", "increase", "9.1"),
  change("700.00", "600.00", "increase", "16.7"),
  change("800.00", "700.00", "increase", "14.3"),
  change("900.00", "800.00", "increase", "12.5"),
  change("1000.00", "900.00", "increase", "11.1"),
  change("175.00", "100.00", "incomplete_coverage", null),
];

const transportChanges: TrendChange[] = [
  change("100.00", "80.00", "increase", "25.0"),
  change("0.00", "100.00", "decrease", "-100.0"),
  change("200.00", "0.00", "new_spending", null),
  change("0.00", "200.00", "decrease", "-100.0"),
  change("50.00", "0.00", "new_spending", null),
  change("0.00", "50.00", "incomplete_coverage", null),
];

const categoryTrend: CategoryTrend = {
  months: trendMonths,
  latest_comparison: trendMonths[5].comparison,
  categories: [
    {
      id: ids.category,
      display_name: category.display_name,
      kind: "Expense",
      is_archived: false,
      money_out: "4175.00",
      count: 6,
      latest_change: groceryChanges[5],
      months: ["600.00", "700.00", "800.00", "900.00", "1000.00", "175.00"].map((amount, index) =>
        fixtureTrendCell(ids.category, trendMonthStarts[index], amount, 1, groceryChanges[index]),
      ),
    },
    {
      id: "99999999-9999-4999-8999-999999999999",
      display_name: "Synthetic transport",
      kind: "Expense",
      is_archived: false,
      money_out: "350.00",
      count: 3,
      latest_change: transportChanges[5],
      months: ["100.00", "0.00", "200.00", "0.00", "50.00", "0.00"].map((amount, index) =>
        fixtureTrendCell(
          "99999999-9999-4999-8999-999999999999",
          trendMonthStarts[index],
          amount,
          amount === "0.00" ? 0 : 1,
          transportChanges[index],
        ),
      ),
    },
  ],
};

const availableCategoryTrend: CategoryTrend = {
  ...categoryTrend,
  months: categoryTrend.months.map((month, index) =>
    index === categoryTrend.months.length - 1
      ? {
          ...month,
          coverage: "covered",
          total_change: change("175.00", "150.00", "increase", "16.7"),
          comparison: {
            ...month.comparison,
            current_coverage: "covered",
            availability: "available",
          },
        }
      : month,
  ),
  latest_comparison: {
    ...categoryTrend.latest_comparison,
    current_coverage: "covered",
    availability: "available",
  },
  categories: [
    {
      ...categoryTrend.categories[0],
      latest_change: change("175.00", "100.00", "increase", "75.0"),
      months: categoryTrend.categories[0].months.map((cell, index) =>
        index === 5 ? { ...cell, change: change("175.00", "100.00", "increase", "75.0") } : cell,
      ),
    },
    {
      ...categoryTrend.categories[1],
      display_name: "Synthetic transport and longer-distance household travel expenses",
      is_archived: true,
      latest_change: change("0.00", "50.00", "decrease", "-100.0"),
      months: categoryTrend.categories[1].months.map((cell, index) =>
        index === 5 ? { ...cell, change: change("0.00", "50.00", "decrease", "-100.0") } : cell,
      ),
    },
  ],
};

const emptyOtherCategories = (direction: "in" | "out") => ({
  amount: "0.00",
  count: 0,
  excluded_category_ids: [] as string[],
  prior_amount: null,
  change_percentage: null,
  descriptor: { ...descriptor, direction },
});

const categoryRank = (
  id: string,
  displayName: string,
  amount: string,
  share: string,
): ReportCategoryRank => ({
  id,
  display_name: displayName,
  kind: "Expense",
  is_archived: false,
  amount,
  count: 1,
  share,
  prior_amount: null,
  change_percentage: null,
  descriptor: { ...descriptor, category_id: id, direction: "out" },
});

const categories: ReportCategoryBreakdown = {
  money_in: {
    ranks: [],
    uncategorised: null,
    other: emptyOtherCategories("in"),
  },
  money_out: {
    ranks: [
      categoryRank(ids.category, category.display_name, "1000.00", "81.0"),
      categoryRank("99999999-9999-4999-8999-999999999999", "Synthetic transport", "234.56", "19.0"),
    ],
    uncategorised: null,
    other: emptyOtherCategories("out"),
  },
};

const report: ReportResponse = {
  status: "ready",
  as_of: date,
  today: "2026-11-21",
  timezone: "Africa/Johannesburg",
  sequence_revision: "0",
  view: "overview",
  period_mode: "calendar",
  period: {
    mode: "calendar",
    preset: "month_to_date",
    label: "November to date",
    start_date: "2026-11-01",
    end_date: "2026-11-21",
    is_partial: true,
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
    money: { ...money, zero_count: 1 },
    money_in_descriptor: { ...descriptor, direction: "in" },
    money_out_descriptor: { ...descriptor, direction: "out" },
    net_descriptor: descriptor,
    uncategorised_in_descriptor: descriptor,
    uncategorised_out_descriptor: descriptor,
    unconfirmed_descriptor: { ...descriptor, category_confirmed: false },
    uncategorised_count: 0,
    uncategorised_money_in: "0.00",
    uncategorised_money_out: "0.00",
    categorised_coverage_percentage: "100.0",
    unconfirmed_category_count: 1,
    tagged_count: 1,
    untagged_count: 1,
    untagged_money_in: "0.00",
    untagged_money_out: "0.00",
    tag_coverage_percentage: "100.0",
    transfers: diagnostic,
    excluded: diagnostic,
    hidden: diagnostic,
    hidden_descriptor: { ...descriptor, visibility: "hidden", calculation_scope: null },
    transfers_descriptor: { ...descriptor, category_kind: "Transfer", calculation_scope: null },
    excluded_descriptor: { ...descriptor, category_kind: "Excluded", calculation_scope: null },
  },
  prior: null,
  categories,
  tags: null,
  trend: [
    {
      start_date: "2026-11-01",
      end_date: "2026-11-21",
      label: "November to date",
      granularity: "month",
      money_in: "0.00",
      money_out: "1234.56",
      money_in_share: "0.0",
      money_out_share: "100.0",
      count: 2,
      coverage: "partial",
      money_in_descriptor: { ...descriptor, direction: "in" },
      money_out_descriptor: { ...descriptor, direction: "out" },
    },
  ],
  category_trend: categoryTrend,
  coverage: {
    current: {
      total_days: 21,
      covered_days: 20,
      covered_percentage: "95.2",
      partial: true,
      gaps: {
        items: [{ start_date: "2026-11-21", end_date: "2026-11-21", days: 1 }],
        total: 1,
        page: 1,
        page_size: 25,
        has_more: false,
        next_page: null,
        gap_days: 1,
      },
    },
    prior: null,
  },
  focus_group: null,
  transactions: null,
  category_changes: null,
  setup: null,
  policy_labels: [],
  transaction_health: { total: 2, attention: 1, unconfirmed: 1, uncategorised: 0 },
};

const fullCoverage = {
  total_days: 21,
  covered_days: 21,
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
};

const zeroFlow = { count: "0", money_out: "0.00", money_in: "0.00", net_spending: "0.00" };

function categoryGroupReport(): ReportResponse {
  const breakdown = expenseGroupBreakdown();
  const ranks = groupCategories.map((row, index) =>
    categoryRank(
      row.id,
      row.display_name,
      groupAmounts[row.id],
      ["75.0", "8.3", "16.7"][index] ?? "0.0",
    ),
  );

  return {
    ...report,
    current: {
      ...report.current!,
      money: {
        money_in: "0.00",
        money_out: "1200.00",
        net: "-1200.00",
        included_count: 3,
        zero_count: 0,
      },
      uncategorised_money_out: "0.00",
      uncategorised_count: 0,
      untagged_money_out: "1200.00",
      untagged_count: 3,
      tagged_count: 0,
      transfers: diagnostic,
      excluded: diagnostic,
      hidden: diagnostic,
    },
    prior: null,
    comparison: null,
    categories: {
      money_in: { ranks: [], uncategorised: null, other: emptyOtherCategories("in") },
      money_out: { ranks, uncategorised: null, other: emptyOtherCategories("out") },
    },
    focus_group: null,
    ...(breakdown ? { expense_group_breakdown: breakdown } : {}),
  };
}

function budgetSnapshot(): BudgetSnapshot {
  const eligible = !categoryDeleted && categoryState.kind === "Expense";
  return {
    currency: "ZAR",
    revision: String(budgetRevision),
    suggestion_covered_months: "12",
    categories: eligible
      ? [
          {
            category_id: category.id,
            display_name: categoryState.display_name,
            is_archived: false,
            planned_amount: budgetAmount,
            suggested_amount: "1200.00",
          },
        ]
      : [],
  };
}

function exactDifference(amount: string, recorded: string): string {
  const toCents = (value: string) => {
    const [whole, fraction = ""] = value.split(".");
    return BigInt(whole) * BigInt(100) + BigInt((fraction + "00").slice(0, 2));
  };
  const cents = toCents(amount) - toCents(recorded);
  const negative = cents < BigInt(0);
  const magnitude = negative ? -cents : cents;
  const whole = magnitude / BigInt(100);
  const fraction = (magnitude % BigInt(100)).toString().padStart(2, "0");
  return `${negative ? "-" : ""}${whole}.${fraction}`;
}

function budgetComparison(): BudgetReportResponse["comparison"] {
  const plan = budgetSnapshot();
  const planned = plan.categories[0];
  const actual = planned
    ? { count: "2", money_out: "1000.00", money_in: "0.00", net_spending: "1000.00" }
    : zeroFlow;
  const difference = planned && budgetAmount ? exactDifference(budgetAmount, "1000.00") : "0.00";

  return {
    period: {
      mode: "calendar",
      preset: "month_to_date",
      matched_period_label: "Month to date",
      start_date: "2026-11-01",
      end_date: "2026-11-21",
      is_partial: true,
      is_open_salary_cycle: false,
      is_future: false,
      extends_beyond_today: false,
      cycle_start_id: null,
    },
    scope: "all_accounts",
    coverage: fullCoverage,
    imported_row_count: "2",
    visible_row_count: "2",
    included_row_count: "2",
    planned_rows: planned
      ? [
          {
            category_id: planned.category_id,
            planned_amount: planned.planned_amount ?? "0.00",
            actual,
            suggestions: zeroFlow,
            difference,
            actual_filter: {
              ...descriptor,
              category_id: planned.category_id,
              category_kind: "Expense",
              category_confirmed: true,
            },
            suggestion_filter: {
              ...descriptor,
              category_id: planned.category_id,
              category_kind: "Expense",
              category_confirmed: false,
            },
          },
        ]
      : [],
    planned_total: {
      planned_amount: planned?.planned_amount ?? "0.00",
      actual: planned ? actual : zeroFlow,
      difference: planned ? difference : "0.00",
    },
    unplanned_expense_rows: [],
    unplanned_expense_total: { actual: zeroFlow, suggestions: zeroFlow },
    uncategorised: { recorded: zeroFlow, filter: null },
  };
}

function budgetReport(): BudgetReportResponse {
  return {
    status: "ready",
    plan: budgetSnapshot(),
    as_of: date,
    today: "2026-11-21",
    time_zone: "Africa/Johannesburg",
    rejection_reason: null,
    comparison: budgetComparison(),
  };
}

if (process.argv[1]?.endsWith("fixture-backend.ts")) {
  let scenario = "ready";
  let matched = false;
  let correction = { matched: false, separate: false, repeat: false, committed: false, version: 1 };
  const correctionPeriod = { start_date: "2026-05-01", end_date: "2026-05-31" };
  let operation: Record<string, unknown> | null = null;
  const goals = new Map<string, Goal>();
  const ledger = new Map<string, GoalEntry[]>();

  const centsOf = (value: string): bigint => {
    const match = /^(\d{1,16})(?:\.(\d{1,2}))?$/.exec(value);
    if (!match) throw new Error("invalid fixture amount");
    return BigInt(match[1]) * BigInt(100) + BigInt(((match[2] ?? "") + "00").slice(0, 2));
  };
  const money = (value: bigint): string =>
    `${value / BigInt(100)}.${(value % BigInt(100)).toString().padStart(2, "0")}`;
  const timestamp = () => new Date().toISOString();
  const entriesOf = (goalId: string): GoalEntry[] => ledger.get(goalId) ?? [];
  const effect = (entry: GoalEntry) => {
    const amount = centsOf(entry.amount);
    if (entry.kind === "contribution") return [amount, BigInt(0)];
    if (entry.kind === "withdrawal") return [-amount, BigInt(0)];
    if (entry.kind === "paid_cost")
      return [entry.source === "reserve" ? -amount : BigInt(0), amount];
    if (entry.kind === "refund") return [entry.refund_retained ? amount : BigInt(0), -amount];
    return [BigInt(0), BigInt(0)];
  };
  const goalView = (row: Goal): Goal => {
    const entries = entriesOf(row.id);
    let setAside = BigInt(0);
    let paid = BigInt(0);
    for (const entry of entries.filter((item) => item.kind !== "reversal")) {
      const [s, p] = effect(entry);
      setAside += s;
      paid += p;
    }
    for (const entry of entries.filter((item) => item.kind === "reversal")) {
      const original = entries.find((item) => item.id === entry.reverses_entry_id);
      if (original) {
        const [s, p] = effect(original);
        setAside -= s;
        paid -= p;
      }
    }
    const target = centsOf(row.target_amount);
    const progress = setAside + paid;
    return {
      ...row,
      set_aside_amount: money(setAside),
      paid_amount: money(paid),
      progress_amount: money(progress),
      remaining_amount: money(target > progress ? target - progress : BigInt(0)),
      target_reached: progress >= target,
      last_recorded_at: entries.length > 0 ? entries[entries.length - 1].recorded_at : null,
    };
  };
  const addEntry = (goalId: string, input: Record<string, unknown>): GoalEntry => {
    const entry: GoalEntry = {
      id: String(input.id),
      kind: input.kind as GoalEntry["kind"],
      amount: money(centsOf(String(input.amount))),
      source: (input.source as GoalEntry["source"]) ?? null,
      refund_retained: (input.refund_retained as boolean | null) ?? null,
      occurred_on: String(input.occurred_on),
      note: (input.note as string | null) ?? null,
      reverses_entry_id: (input.reverses_entry_id as string | null) ?? null,
      reversed: false,
      recorded_at: timestamp(),
    };
    ledger.set(goalId, [...entriesOf(goalId), entry]);
    return entry;
  };

  const server = createServer(async (req, res) => {
    const url = new URL(req.url ?? "/", "http://127.0.0.1:3211");
    const send = (value: unknown, status = 200) => {
      res.writeHead(status, { "Content-Type": "application/json" });
      res.end(JSON.stringify(value));
    };
    if (url.pathname === "/health") return send({ status: "fixture" });
    let raw = "";
    for await (const chunk of req) raw += chunk;
    const contentType = String(req.headers["content-type"] ?? "");
    const isMultipart = contentType.startsWith("multipart/form-data");
    const body = raw && !isMultipart ? JSON.parse(raw) : {};
    if (url.pathname === "/__scenario" && req.method === "POST") {
      scenario = body.scenario;
      matched = false;
      correction = { matched: false, separate: false, repeat: false, committed: false, version: 1 };
      operation = null;
      goals.clear();
      ledger.clear();
      categoryState = { ...category, kind: category.kind as string };
      categoryDeleted = false;
      budgetAmount = "5000.00";
      budgetRevision = 1;
      groups = [];
      groupMemberships = new Map();
      groupRevision = 0;
      suggestionExclusions = [];
      return send({ scenario });
    }
    if (
      req.headers[`x-${process.env.ARGUS_FIXTURE_HEADER_TOKEN}-application-secret`] !==
      "synthetic-only-application-placeholder"
    )
      return send({ error: "unauthorized" }, 401);
    if (
      url.pathname === "/v1/login" &&
      body.email === "synthetic@example.test" &&
      body.password === "Synthetic-only-password1!"
    )
      return send({ token: "synthetic-only-session", expires_at: future });
    if (
      req.headers[`x-${process.env.ARGUS_FIXTURE_HEADER_TOKEN}-session`] !==
      "synthetic-only-session"
    )
      return send({ error: "unauthorized" }, 401);
    const path = url.pathname;
    const correcting = scenario === "comparison-correct";
    const sampleDate = correcting ? "2026-05-05" : "2026-04-01";
    const sampleText = correcting ? "TIDE SNACK POS AB" : "ARROW CAFE 31/03";
    const sampleAmount = correcting ? "-9.00" : "-39.00";
    if (isMultipart && path === "/v1/finance/imports/inspect" && req.method === "POST")
      return send({
        detected_source_kind: "standard_bank_pdf",
        limits: {
          max_file_bytes: 10_000_000,
          max_data_rows: 20_000,
          max_pdf_pages: 200,
          max_description_scalars: 4096,
        },
        proposed_start_date: correcting ? correctionPeriod.start_date : "2026-03-01",
        proposed_end_date: correcting ? correctionPeriod.end_date : "2026-04-30",
        mapping: {},
        required_confirmations: [],
        warnings: [],
        preview: [
          {
            row_id: "77777777-7777-4777-8777-777777777771",
            source_line: 2,
            source_page: 1,
            source_row_number: 1,
            raw_values: {
              date: sampleDate,
              description: sampleText,
              amount: sampleAmount,
            },
            transaction_date: sampleDate,
            description: sampleText,
            amount: sampleAmount,
            validation_codes: [],
            warnings: [],
          },
        ],
        preview_truncated: false,
        can_prepare: true,
        previous_imports: [],
      });
    if (isMultipart && path === "/v1/finance/imports/reviews" && req.method === "POST") {
      if (
        scenario !== "comparison-correct" ||
        !raw.includes(`"correction":{"id":"${ids.statement}","version":1}`)
      )
        return send({ error: "review_stale" }, 409);
      correction = { matched: false, separate: false, repeat: false, committed: false, version: 1 };
      return send(
        {
          summary: {
            ...review.summary,
            source_kind: "standard_bank_pdf",
            source_filename: "later.pdf",
            ...correctionPeriod,
            version: 1,
            summary_hash: "a".repeat(64),
            invalid_unskipped_count: 0,
            total_rows: 2,
            imported_count: 2,
            suppressed_count: 0,
            skipped_count: 0,
            reconciliation: {
              candidates: 2,
              singles: 2,
              ambiguous: 0,
              pairs: 2,
              pending: 2,
              exact: 0,
              confirmed: 0,
            },
          },
          page: {
            page: 1,
            page_size: 25,
            total: 1,
            rows: [
              {
                ...review.page.rows[0],
                row_id: "77777777-7777-4777-8777-777777777771",
                source_row_number: 1,
                raw_values: {},
                description: "ARROW CAFE 31/03",
                transaction_date: "2026-04-01",
                amount: "-39.00",
                validation_codes: [],
                warnings: [],
                reconciliation: {
                  total: 1,
                  action: null,
                  target: null,
                  previous: "match",
                  previous_target: ids.transaction,
                  previous_support: ids.statement,
                  correction: { id: ids.statement, version: 1 },
                  pending: "previous",
                  reasons: ["incoming_date_clue"],
                },
              },
            ],
          },
        },
        201,
      );
    }
    if (path === "/v1/logout" && req.method === "POST") {
      res.writeHead(204);
      res.end();
      return;
    }
    if (path === "/v1/me") {
      if (scenario === "account-error") return send({ error: "unavailable" }, 503);
      return send({
        id: "synthetic-customer",
        email: "synthetic@example.test",
        email_verified: true,
        subscriber_active: true,
        subscription_started_at: date,
        next_billing_at: null,
        lifetime: false,
        admin: true,
      });
    }
    if (path === "/v1/finance/accounts")
      return send(
        req.method === "POST"
          ? { ...financialAccount, display_name: body.display_name }
          : { accounts: [financialAccount, financialAccountB, financialAccountArchived] },
      );
    if (path === "/v1/finance/categories")
      return scenario === "partial"
        ? send({ error: "unavailable" }, 503)
        : send({ categories: categoryDeleted ? [] : [categoryState] });
    if (path === "/v1/finance/category-groups" && req.method === "GET")
      return send(categoryGroupSnapshot());
    if (path === "/v1/finance/category-groups" && req.method === "POST") {
      const revision = String(body.expected_revision);
      if (revision !== String(groupRevision))
        return send({ error: "category_group_version_conflict" }, 409);
      const name = String(body.display_name ?? "").trim();
      if (!name) return send({ error: "invalid_request" }, 400);
      if (groups.some((group) => group.display_name.toLowerCase() === name.toLowerCase()))
        return send({ error: "duplicate_group_name" }, 409);
      groups.push({ id: crypto.randomUUID(), display_name: name });
      groupRevision += 1;
      return send(categoryGroupSnapshot(), 201);
    }
    if (path.startsWith("/v1/finance/category-groups/memberships/") && req.method === "PATCH") {
      const categoryId = path.slice("/v1/finance/category-groups/memberships/".length);
      if (!groupCategories.some((row) => row.id === categoryId))
        return send({ error: "not_found" }, 404);
      if (String(body.expected_revision) !== String(groupRevision))
        return send({ error: "category_group_version_conflict" }, 409);
      const groupId = body.group_id === null ? null : String(body.group_id);
      if (groupId !== null && !groups.some((group) => group.id === groupId))
        return send({ error: "not_found" }, 404);
      const current = groupMemberships.get(categoryId) ?? null;
      if (current !== groupId) {
        if (groupId === null) groupMemberships.delete(categoryId);
        else groupMemberships.set(categoryId, groupId);
        groupRevision += 1;
      }
      return send(categoryGroupSnapshot());
    }
    if (path === "/v1/finance/category-groups/suggested" && req.method === "POST") {
      if (String(body.expected_revision) !== String(groupRevision))
        return send({ error: "category_group_version_conflict" }, 409);
      const requested = String(body.display_name ?? "")
        .trim()
        .toLowerCase();
      const suggestion = suggestedGroupDefinitions.find(
        (item) => item.display_name.toLowerCase() === requested,
      );
      if (!suggestion) return send({ error: "invalid_request" }, 400);
      if (
        !groups.some(
          (group) => group.display_name.toLowerCase() === suggestion.display_name.toLowerCase(),
        )
      ) {
        const groupId = crypto.randomUUID();
        groups.push({ id: groupId, display_name: suggestion.display_name });
        for (const categoryName of suggestion.categories) {
          const category = groupCategories.find(
            (row) => row.display_name.toLowerCase() === categoryName.toLowerCase(),
          );
          if (category && !groupMemberships.has(category.id)) {
            groupMemberships.set(category.id, groupId);
          }
        }
        groupRevision += 1;
      }
      return send(categoryGroupSnapshot());
    }
    if (path.startsWith("/v1/finance/category-groups/")) {
      const groupId = path.slice("/v1/finance/category-groups/".length);
      const group = groups.find((item) => item.id === groupId);
      if (!group) return send({ error: "not_found" }, 404);
      if (String(body.expected_revision) !== String(groupRevision))
        return send({ error: "category_group_version_conflict" }, 409);
      if (req.method === "PATCH") {
        const name = String(body.display_name ?? "").trim();
        if (!name) return send({ error: "invalid_request" }, 400);
        if (
          groups.some(
            (item) => item.id !== groupId && item.display_name.toLowerCase() === name.toLowerCase(),
          )
        )
          return send({ error: "duplicate_group_name" }, 409);
        group.display_name = name;
        groupRevision += 1;
        return send(categoryGroupSnapshot());
      }
      if (req.method === "DELETE") {
        groups = groups.filter((item) => item.id !== groupId);
        for (const [categoryId, assigned] of groupMemberships.entries()) {
          if (assigned === groupId) groupMemberships.delete(categoryId);
        }
        groupRevision += 1;
        return send(categoryGroupSnapshot());
      }
    }
    if (path === `/v1/finance/categories/${ids.category}/budget-impact`) {
      if (categoryDeleted) return send({ error: "not_found" }, 404);
      return send({
        category: categoryState,
        planned_amount: budgetAmount,
        confirmation: `${ids.category}:${budgetAmount ? budgetRevision : "none"}`,
      });
    }
    if (path === `/v1/finance/categories/${ids.category}` && req.method === "PATCH") {
      const kind = String(body.kind);
      const removed = categoryState.kind === "Expense" && kind !== "Expense" ? budgetAmount : null;
      if (removed) {
        budgetAmount = null;
        budgetRevision += 1;
      }
      categoryState = {
        ...categoryState,
        display_name: String(body.display_name),
        kind,
        updated_at: timestamp(),
      };
      return send({ ...categoryState, removed_planned_amount: removed });
    }
    if (path === `/v1/finance/categories/${ids.category}` && req.method === "DELETE") {
      const removed = budgetAmount;
      budgetAmount = null;
      categoryDeleted = true;
      return send({
        deleted: true,
        reassigned_transaction_count: category.transaction_count,
        uncategorised_category_id: "00000000-0000-4000-8000-0000000000dd",
        removed_planned_amount: removed,
      });
    }
    if (path === "/v1/finance/merchant-tags") return send({ merchant_tags: [tag] });
    if (path === "/v1/finance/merchant-aliases")
      return send({
        merchant_aliases: [
          {
            id: ids.tag,
            display_alias: "synthetic grocer",
            merchant_tag_id: ids.tag,
            tag_display_name: tag.display_name,
            category_id: ids.category,
            category_display_name: category.display_name,
            ...times,
          },
        ],
      });
    if (path === "/v1/finance/suggestion-exclusions") {
      if (req.method === "GET")
        return send({
          suggestion_exclusions: suggestionExclusions,
          built_in_keywords: [
            "account",
            "card",
            "cash",
            "credit",
            "debit",
            "fee",
            "payment",
            "pos",
            "purchase",
            "transfer",
          ],
        });
      if (req.method === "POST") {
        const keyword = String(body.keyword ?? "")
          .trim()
          .replace(/\s+/g, " ");
        const normalized = keyword
          .toLowerCase()
          .replace(/[^a-z0-9]+/g, " ")
          .trim()
          .split(" ")
          .filter((token) => token.length > 1)
          .join(" ");
        if (!normalized) return send({ error: "invalid_request" }, 400);
        if (
          suggestionExclusions.some(
            (item) =>
              item.keyword
                .toLowerCase()
                .replace(/[^a-z0-9]+/g, " ")
                .trim()
                .split(" ")
                .filter((token) => token.length > 1)
                .join(" ") === normalized,
          )
        ) {
          return send({ error: "duplicate_name" }, 409);
        }
        const entry = {
          id: crypto.randomUUID(),
          keyword,
          created_at: timestamp(),
          updated_at: timestamp(),
        };
        suggestionExclusions.push(entry);
        return send(entry, 201);
      }
    }
    if (path.startsWith("/v1/finance/suggestion-exclusions/")) {
      const id = path.slice("/v1/finance/suggestion-exclusions/".length);
      const index = suggestionExclusions.findIndex((item) => item.id === id);
      if (index < 0) return send({ error: "not_found" }, 404);
      if (req.method === "PATCH") {
        const keyword = String(body.keyword ?? "")
          .trim()
          .replace(/\s+/g, " ");
        if (!keyword.replace(/[^a-zA-Z0-9]/g, "")) return send({ error: "invalid_request" }, 400);
        suggestionExclusions[index] = {
          ...suggestionExclusions[index],
          keyword,
          updated_at: timestamp(),
        };
        return send(suggestionExclusions[index]);
      }
      if (req.method === "DELETE") {
        suggestionExclusions.splice(index, 1);
        return send({ deleted: true });
      }
    }
    if (path === "/v1/finance/goals" && req.method === "GET") {
      const status = url.searchParams.get("status") === "archived" ? "archived" : "active";
      const items = [...goals.values()]
        .map(goalView)
        .filter((goal) => (status === "archived" ? goal.is_archived : !goal.is_archived));
      return send({ items, next_cursor: null });
    }
    if (path === "/v1/finance/goals" && req.method === "POST") {
      try {
        const id = String(body.id);
        if (!/^[0-9a-f-]{36}$/i.test(id)) return send({ error: "invalid_request" }, 400);
        if (goals.has(id)) return send({ error: "goal_exists" }, 409);
        const stamp = timestamp();
        const target = centsOf(String(body.target_amount));
        const row: Goal = {
          id,
          goal_kind: body.goal_kind as Goal["goal_kind"],
          name: String(body.name),
          currency: "ZAR",
          target_amount: money(target),
          target_date: (body.target_date as string | null) ?? null,
          set_aside_amount: "0.00",
          paid_amount: "0.00",
          progress_amount: "0.00",
          remaining_amount: money(target),
          target_reached: false,
          last_recorded_at: null,
          is_archived: false,
          archived_at: null,
          version: "1",
          created_at: stamp,
          updated_at: stamp,
        };
        goals.set(id, row);
        ledger.set(id, []);
        const opening = body.opening as Record<string, unknown> | null;
        if (opening?.set_aside_amount && centsOf(String(opening.set_aside_amount)) > BigInt(0)) {
          addEntry(id, {
            id: crypto.randomUUID(),
            kind: "contribution",
            amount: opening.set_aside_amount,
            occurred_on: opening.occurred_on,
          });
        }
        if (opening?.paid_amount && centsOf(String(opening.paid_amount)) > BigInt(0)) {
          addEntry(id, {
            id: crypto.randomUUID(),
            kind: "paid_cost",
            amount: opening.paid_amount,
            source: "outside",
            occurred_on: opening.occurred_on,
          });
        }
        const view = goalView(row);
        goals.set(id, view);
        if (scenario === "goal-unknown") {
          res.destroy();
          return;
        }
        return send(view, 201);
      } catch {
        return send({ error: "invalid_request" }, 400);
      }
    }
    if (path.startsWith("/v1/finance/goals/")) {
      const remainder = path.slice("/v1/finance/goals/".length);
      const [id, action, entryId, subaction] = remainder.split("/");
      const row = goals.get(id);
      if (!row) return send({ error: "not_found" }, 404);

      if (action === "entries" && req.method === "GET") {
        const items = entriesOf(id).map((entry) => ({
          ...entry,
          reversed: entriesOf(id).some((other) => other.reverses_entry_id === entry.id),
        }));
        return send({ items, next_cursor: null });
      }
      if (action === "entries" && !entryId && req.method === "POST") {
        if (scenario === "goal-conflict" || row.version !== String(body.expected_version))
          return send({ error: "version_conflict" }, 409);
        if (row.is_archived) return send({ error: "goal_archived" }, 409);
        if (!/^[0-9a-f-]{36}$/i.test(String(body.id)))
          return send({ error: "invalid_request" }, 400);
        if (entriesOf(id).some((entry) => entry.id === String(body.id)))
          return send({ error: "entry_exists" }, 409);
        const entry = addEntry(id, { ...body, occurred_on: body.occurred_on });
        const next = {
          ...row,
          version: String(BigInt(row.version) + BigInt(1)),
          updated_at: timestamp(),
        };
        goals.set(id, goalView(next));
        return send({ goal: goalView(next), entry }, 201);
      }
      if (action === "entries" && entryId && subaction === "reverse" && req.method === "POST") {
        if (row.version !== String(body.expected_version))
          return send({ error: "version_conflict" }, 409);
        if (row.is_archived) return send({ error: "goal_archived" }, 409);
        const original = entriesOf(id).find((entry) => entry.id === entryId);
        if (!original) return send({ error: "not_found" }, 404);
        if (entriesOf(id).some((entry) => entry.reverses_entry_id === entryId))
          return send({ error: "entry_already_reversed" }, 409);
        const entry = addEntry(id, {
          id: body.id,
          kind: "reversal",
          amount: original.amount,
          occurred_on: body.occurred_on,
          reverses_entry_id: entryId,
        });
        const next = {
          ...row,
          version: String(BigInt(row.version) + BigInt(1)),
          updated_at: timestamp(),
        };
        goals.set(id, goalView(next));
        return send({ goal: goalView(next), entry }, 201);
      }
      if (action === "archive" || action === "restore") {
        if (row.version !== String(body.expected_version))
          return send({ error: "version_conflict" }, 409);
        const archived = action === "archive";
        if (row.is_archived === archived) return send(goalView(row));
        const next = {
          ...row,
          is_archived: archived,
          archived_at: archived ? timestamp() : null,
          updated_at: timestamp(),
          version: String(BigInt(row.version) + BigInt(1)),
        };
        goals.set(id, next);
        return send(goalView(next));
      }

      if (req.method === "GET") return send(goalView(row));
      if (req.method === "PATCH") {
        if (scenario === "goal-conflict" || row.version !== String(body.expected_version))
          return send({ error: "version_conflict" }, 409);
        if (row.is_archived) return send({ error: "goal_archived" }, 409);
        const next = {
          ...row,
          name: String(body.name),
          target_amount: String(body.target_amount),
          target_date: (body.target_date as string | null) ?? null,
          updated_at: timestamp(),
          version: String(BigInt(row.version) + BigInt(1)),
        } satisfies Goal;
        goals.set(id, next);
        return send(goalView(next));
      }
    }
    if (path === "/v1/finance/budgets" && req.method === "GET") {
      if (scenario === "budget-read-error") return send({ error: "unavailable" }, 503);
      return send(budgetSnapshot());
    }
    if (path === "/v1/finance/budgets" && req.method === "PATCH") {
      if (scenario === "budget-conflict") return send({ error: "budget_version_conflict" }, 409);
      if (scenario === "budget-unknown") return send({ error: "internal_server_error" }, 500);
      if (String(body.expected_revision) !== String(budgetRevision))
        return send({ error: "budget_version_conflict" }, 409);
      const changes = Array.isArray(body.changes) ? body.changes : [];
      for (const change of changes) {
        if (!change || typeof change !== "object") return send({ error: "invalid_request" }, 400);
        const amount = (change as { planned_amount?: unknown }).planned_amount;
        if (amount === null) {
          budgetAmount = null;
        } else if (typeof amount === "string" && /^\d+(?:\.\d{1,2})?$/.test(amount)) {
          budgetAmount = Number(amount).toFixed(2);
        } else {
          return send({ error: "invalid_request" }, 400);
        }
      }
      if (changes.length > 0) budgetRevision += 1;
      return send(budgetSnapshot());
    }
    if (path === "/v1/finance/budgets/query" && req.method === "POST") {
      if (scenario === "budget-error") return send({ error: "unavailable" }, 503);
      if (scenario === "budget-unsupported")
        return send({
          ...budgetReport(),
          status: "unsupported_period",
          rejection_reason: "custom_not_single_period",
          comparison: null,
        });
      return send(budgetReport());
    }
    if (path === "/v1/finance/salary-cycles")
      return send({ revision: "0", starts: [], next_before_date: null });
    if (path === "/v1/finance/reports/query") {
      if (scenario === "category-cycles") {
        const cycle = (index: number) => {
          const start_date = new Date(Date.UTC(2026, index, 21)).toISOString().slice(0, 10);
          const end_date = new Date(Date.UTC(2026, index + 1, 20)).toISOString().slice(0, 10);
          const label =
            new Date(start_date).toLocaleDateString("en-GB", {
              day: "numeric",
              month: "short",
              timeZone: "UTC",
            }) +
            " – " +
            new Date(end_date).toLocaleDateString("en-GB", {
              day: "numeric",
              month: "short",
              year: "numeric",
              timeZone: "UTC",
            });
          return { ...mayPeriod, mode: "salary_cycle", preset: null, start_date, end_date, label };
        };
        const months = Array.from({ length: 12 }, (_, index) => {
          const partial = index === 11;
          const base = trendMonths[partial ? 5 : 0];
          const current = { ...cycle(index), is_partial: partial, is_open_salary_cycle: partial };
          return {
            ...base,
            ...current,
            comparison: {
              ...base.comparison,
              current_period: current,
              prior_period: cycle(index - 1),
            },
          };
        });
        const utilities = {
          ...categoryTrend.categories[0],
          display_name: "Utilities",
          months: months.map((month, index) => ({
            ...categoryTrend.categories[0].months[0],
            amount: "7108.00",
            change:
              index === 11
                ? change("7108.00", "7108.00", "incomplete_coverage", null)
                : change("7108.00", "3750.00", "increase", "89.5"),
            descriptor: {
              ...categoryTrend.categories[0].months[0].descriptor,
              start_date: month.start_date,
              end_date: month.end_date,
            },
          })),
        };
        return send({
          ...report,
          category_trend: { ...categoryTrend, months, categories: [utilities] },
        });
      }
      if (scenario === "category-year") {
        const monthly = [520, 430, 650, 380, 740, 860, 540, 470, 690, 1000, 790, 610];
        const trend = monthly.map((amount, index) => {
          const start_date = `2026-${String(index + 1).padStart(2, "0")}-01`;
          const end_date = new Date(Date.UTC(2026, index + 1, 0)).toISOString().slice(0, 10);
          const label = new Date(start_date).toLocaleDateString("en-GB", {
            month: "long",
            year: "numeric",
            timeZone: "UTC",
          });
          const scope = { ...descriptor, start_date, end_date, category_id: ids.category };
          return {
            ...report.trend![0],
            start_date,
            end_date,
            label,
            coverage: "covered",
            money_out: amount.toFixed(2),
            money_out_share: (amount / 10).toFixed(1),
            money_in_descriptor: { ...scope, direction: "in" },
            money_out_descriptor: { ...scope, direction: "out" },
          };
        });
        return send({
          ...report,
          view: "category",
          today: "2027-01-01",
          trend,
          period: {
            ...report.period,
            preset: "last_twelve_months",
            label: "Last twelve months",
            start_date: trend[0].start_date,
            end_date: trend[11].end_date,
            is_partial: false,
          },
          focus: {
            ...report.focus,
            kind: "category",
            category_id: ids.category,
            category_name: category.display_name,
            direction: "out",
          },
        });
      }
      if (scenario === "long-category-list") {
        const sample = categoryTrend.categories[0];
        const categories = Array.from({ length: 18 }, (_, index) => {
          const id = `22222222-2222-4222-8222-${String(index + 1).padStart(12, "0")}`;
          return {
            ...sample,
            id,
            display_name: `Household essentials and groceries ${index + 1}`,
            months: sample.months.map((cell) => ({
              ...cell,
              descriptor: { ...cell.descriptor, category_id: id },
            })),
          };
        });
        return send({ ...report, category_trend: { ...categoryTrend, categories } });
      }
      if (scenario === "category-groups") return send(categoryGroupReport());
      if (scenario !== "category-change" || !report.coverage) return send(report);

      return send({
        ...report,
        category_trend: availableCategoryTrend,
        trend: report.trend?.map((bucket) => ({ ...bucket, coverage: "covered" })) ?? null,
        coverage: {
          ...report.coverage,
          current: {
            ...report.coverage.current,
            covered_days: 21,
            covered_percentage: "100.0",
            partial: false,
            gaps: { ...report.coverage.current.gaps, items: [], total: 0, gap_days: 0 },
          },
        },
      });
    }
    if (path === "/v1/finance/transactions/health") {
      if (scenario === "error") return send({ error: "unavailable" }, 503);
      if (scenario === "empty")
        return send({ total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 });
      return send(transactions.transaction_health);
    }
    if (path === "/v1/finance/transactions/query") {
      if (scenario === "pending") await new Promise((resolve) => setTimeout(resolve, 1500));
      if (scenario === "error") return send({ error: "unavailable" }, 503);
      if (scenario === "empty")
        return send({
          ...transactions,
          transactions: [],
          filtered_total: 0,
          inventory_count: 0,
          matching_total: 0,
          matching_visible_count: 0,
          transaction_health: { total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 },
        });
      return send(transactions);
    }
    if (path === "/v1/finance/transactions/operations/prepare") {
      operation = {
        operation_id: body.operation_id,
        status: "Prepared",
        selection_mode: "explicit",
        captured_at: date,
        expires_at: future,
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
        confirmation_hash: "synthetic-hash",
        applied_at: null,
        terminal_at: null,
        action: {
          category: null,
          add_tags: [],
          remove_tags: [],
          is_hidden_by_user: true,
          confirm_category: null,
          stale: false,
        },
      };
      return send({ operation, created: true });
    }
    if (path.includes("/transactions/operations/"))
      return operation ? send(operation) : send({ error: "not_found" }, 404);
    if (path.startsWith("/v1/finance/transactions/")) {
      if (req.method === "PATCH" && scenario === "conflict")
        return send({ error: "version_conflict" }, 409);
      return send({
        transaction,
        source_page: null,
        source_row_number: 1,
        suggested_tags: [
          {
            id: "88888888-8888-4888-8888-888888888888",
            display_name: "Synthetic suggested tag",
            is_archived: false,
          },
        ],
        has_more_suggestions: false,
      });
    }
    if (
      scenario.startsWith("comparison-") &&
      path.startsWith(`/v1/finance/imports/reviews/${ids.review}`)
    ) {
      type FixtureRow = ImportReviewDetail["page"]["rows"][number];
      type FixtureChoice = NonNullable<FixtureRow["reconciliation"]>;
      const reverse = scenario === "comparison-pdf" || scenario === "comparison-p-pdf";
      const control = scenario.startsWith("comparison-control");
      const ambiguous = scenario === "comparison-ambiguous";
      const shared = scenario === "comparison-shared";
      const offpage = scenario === "comparison-offpage";
      const pDefault = scenario.startsWith("comparison-p-");
      const labels = scenario === "comparison-labels";
      const changed = scenario === "comparison-changed";
      const row1Id = "77777777-7777-4777-8777-777777777771";
      const row2Id = "77777777-7777-4777-8777-777777777772";
      const row3Id = "77777777-7777-4777-8777-777777777773";
      const row4Id = "77777777-7777-4777-8777-777777777774";
      const row5Id = "77777777-7777-4777-8777-777777777775";
      if (req.method === "PATCH") {
        const decision = body.decisions?.[0];
        if (correcting) {
          if (body.expected_review_version !== correction.version)
            return send({ error: "version_conflict" }, 409);
          if (
            decision?.row_id === row1Id &&
            decision.reconciliation_action === "match" &&
            decision.match_target === ids.transaction
          ) {
            correction.matched = true;
          } else if (decision?.row_id === row2Id && decision.reconciliation_action === "separate") {
            correction.separate = true;
          } else if (
            body.statement_override === true &&
            correction.matched &&
            correction.separate &&
            body.decisions?.length === 0
          ) {
            correction.repeat = true;
          } else {
            return send({ error: "invalid_request" }, 400);
          }
          correction.version += 1;
        } else if (
          decision?.reconciliation_action === "match" &&
          decision.match_target === ids.transaction
        ) {
          matched = true;
        }
      }
      const reason = changed
        ? "adjacent_text"
        : reverse
          ? "existing_date_clue"
          : "incoming_date_clue";
      const cluedDescription = reverse ? "ARROW CAFE" : "ARROW CAFE 31/03";
      const cluedDate = reverse ? "2026-03-31" : "2026-04-01";
      const baseRow = review.page.rows[0];
      const choice = (overrides: Partial<FixtureChoice> = {}): FixtureChoice => ({
        total: control ? 0 : 1,
        action: null,
        target: null,
        previous: null,
        previous_target: null,
        previous_support: null,
        correction: null,
        pending: null,
        reasons: control ? [] : [reason],
        ...overrides,
      });
      const makeRow = (
        rowId: string,
        rowNumber: number,
        description: string,
        transactionDate: string,
        amount: string,
        overrides: Partial<FixtureRow> & { reconciliation?: FixtureChoice } = {},
      ): FixtureRow => ({
        ...baseRow,
        row_id: rowId,
        source_row_number: rowNumber,
        raw_values: {},
        description,
        transaction_date: transactionDate,
        amount,
        validation_codes: [],
        warnings: [],
        duplicate_state: "none",
        duplicate_reasons: [],
        matching_import_ids: [],
        near_candidates: [],
        near_candidate_total: 0,
        within_file_group: null,
        within_file_state: "none",
        skip: false,
        override: false,
        suggested_tag_ids: [],
        selected_tag_ids: [],
        suggested_category_id: null,
        selected_category_id: null,
        category_decided: false,
        ...overrides,
      });

      let rows: FixtureRow[];
      if (labels) {
        rows = [
          makeRow(row1Id, 1, "ALPHA ONE", "2026-04-02", "-5.00", {
            reconciliation: choice({ reasons: ["same_day"] }),
          }),
          makeRow(row2Id, 2, "ALPHA TWO", "2026-04-02", "-6.00", {
            reconciliation: choice({
              action: "match",
              target: ids.transaction,
              reasons: ["same_day"],
            }),
          }),
          makeRow(row3Id, 3, "ALPHA THREE", "2026-04-03", "-7.00", {
            reconciliation: choice({ action: "separate", reasons: ["same_day"] }),
          }),
          makeRow(row4Id, 4, "ALPHA FOUR", "2026-04-03", "-8.00", {
            skip: true,
            reconciliation: choice({ action: "skip", reasons: ["same_day"] }),
          }),
          makeRow(row5Id, 5, "ALPHA FIVE", "2026-04-04", "-9.00", {
            skip: true,
            duplicate_state: "suppressed",
            duplicate_reasons: ["existing_occurrence"],
            reconciliation: choice({ total: 0, reasons: [] }),
          }),
        ];
      } else if (pDefault) {
        const exact = makeRow(row1Id, reverse ? 2 : 1, "NORTH ORCHARD", "2026-03-31", "-12.00", {
          skip: true,
          duplicate_state: "suppressed",
          duplicate_reasons: ["existing_occurrence"],
          reconciliation: choice({ total: 0, reasons: [] }),
        });
        const sourceExclusive = makeRow(
          row5Id,
          reverse ? 1 : 5,
          reverse ? "P1" : "P2",
          reverse ? "2026-03-10" : "2026-04-20",
          reverse ? "-10.00" : "-17.00",
          {
            reconciliation: choice({ total: 0, reasons: [] }),
          },
        );
        rows = [
          ...(reverse ? [sourceExclusive] : []),
          exact,
          makeRow(
            row2Id,
            reverse ? 3 : 2,
            reverse ? "POS KJ17" : "MINT MARKET",
            "2026-03-31",
            "-23.50",
            {
              reconciliation: choice({ reasons: ["same_day"] }),
            },
          ),
          makeRow(row3Id, reverse ? 4 : 3, reverse ? "LAMP KIOSK" : "", "2026-03-31", "-8.00", {
            warnings: reverse ? [] : ["description_unavailable"],
            keep_without_description: !reverse,
            reconciliation: choice({ reasons: ["same_day"] }),
          }),
          makeRow(row4Id, reverse ? 5 : 4, "ARROW CAFE", cluedDate, "-39.00", {
            reconciliation: choice({ reasons: ["adjacent_text"] }),
          }),
          ...(reverse ? [] : [sourceExclusive]),
        ];
      } else if (ambiguous) {
        rows = [
          makeRow(row1Id, 1, cluedDescription, cluedDate, "-39.00", {
            reconciliation: choice({
              total: 2,
              action: matched ? "match" : null,
              target: matched ? ids.transaction : null,
              pending: matched ? null : "ambiguous",
            }),
          }),
          makeRow(row2Id, 2, "CUP CAFE WEST", cluedDate, "-39.00", {
            reconciliation: choice({
              total: 2,
              pending: matched ? "claimed" : "ambiguous",
            }),
          }),
        ];
      } else if (shared) {
        rows = [
          makeRow(row1Id, 1, cluedDescription, cluedDate, "-39.00", {
            reconciliation: choice({
              action: matched ? "match" : null,
              target: matched ? ids.transaction : null,
            }),
          }),
          makeRow(row2Id, 2, "TIDE SNACK POS AB", cluedDate, "-39.00", {
            reconciliation: choice({ pending: matched ? "claimed" : null }),
          }),
        ];
      } else if (offpage) {
        rows = [
          makeRow(row1Id, 1, cluedDescription, cluedDate, "-39.00", {
            reconciliation: choice(),
          }),
          makeRow(row2Id, 2, "CUP CAFE WEST", cluedDate, "-39.00", {
            reconciliation: choice({
              total: 2,
              action: matched ? "match" : null,
              target: matched ? ids.transaction : null,
              pending: matched ? null : "ambiguous",
            }),
          }),
        ];
      } else if (changed) {
        rows = [
          makeRow(row1Id, 1, cluedDescription, cluedDate, "-39.00", {
            reconciliation: choice({
              previous: "match",
              previous_target: ids.transaction,
              previous_support: ids.statement,
              pending: "changed",
            }),
          }),
        ];
      } else if (correcting) {
        const source = { id: ids.statement, version: 1 };
        rows = [
          makeRow(row1Id, 1, "TIDE SNACK POS AB", "2026-05-05", "-9.00", {
            reconciliation: choice({
              previous: "skip",
              previous_support: ids.statement,
              correction: source,
              action: correction.matched ? "match" : null,
              target: correction.matched ? ids.transaction : null,
              pending: correction.matched ? null : "previous",
              reasons: ["same_day"],
            }),
          }),
          makeRow(row2Id, 2, "TIDE SNACK POS CD", "2026-05-05", "-9.00", {
            reconciliation: choice({
              previous: "match",
              previous_target: ids.transaction,
              previous_support: ids.statement,
              correction: source,
              action: correction.separate ? "separate" : null,
              pending: correction.separate ? null : correction.matched ? "claimed" : "previous",
              reasons: ["same_day"],
            }),
          }),
        ];
      } else {
        rows = [
          makeRow(
            row1Id,
            1,
            control ? `ARROW CAFE ${scenario.slice(19)}` : cluedDescription,
            cluedDate,
            "-39.00",
            {
              reconciliation: choice({
                action: matched ? "match" : null,
                target: matched ? ids.transaction : null,
              }),
            },
          ),
        ];
      }

      if (body.candidate_row_id) {
        const row = rows.find((candidate) => candidate.row_id === body.candidate_row_id) ?? rows[0];
        const total = row.reconciliation?.total ?? 0;
        const idsForRow =
          total > 1 ? [ids.transaction, ids.tag] : total === 1 ? [ids.transaction] : [];
        return send({
          row_id: body.candidate_row_id,
          version: correcting ? correction.version : matched ? 2 : 1,
          page: 1,
          total,
          items: idsForRow.map((id, index) => ({
            id,
            statement_id: correcting ? ids.ownerStatement : ids.statement,
            source: reverse ? (pDefault ? "fnb_cheque_pdf" : "standard_bank_pdf") : "generic_csv",
            filename: null,
            ...(correcting
              ? correctionPeriod
              : { start_date: "2026-03-01", end_date: "2026-04-30" }),
            row: index + 1,
            page: null,
            date: correcting
              ? "2026-05-05"
              : pDefault && row.row_id !== row4Id
                ? row.transaction_date
                : reverse
                  ? "2026-04-01"
                  : "2026-03-31",
            amount: correcting ? "-9.00" : pDefault ? row.amount : "-39.00",
            description: correcting
              ? "TIDE SNACK"
              : pDefault
                ? row.row_id === row2Id
                  ? reverse
                    ? "MINT MARKET"
                    : "POS KJ17"
                  : row.row_id === row3Id
                    ? reverse
                      ? ""
                      : "LAMP KIOSK"
                    : "ARROW CAFE"
                : reverse || changed
                  ? "ARROW CAFE 31/03"
                  : "ARROW CAFE",
            missing_primary: pDefault && reverse && row.row_id === row3Id,
            hidden: false,
            occupied:
              row.row_id === row2Id &&
              index === 0 &&
              id === ids.transaction &&
              (correcting ? correction.matched : matched && (ambiguous || shared)),
            reason: row.reconciliation?.reasons[0] ?? reason,
          })),
        });
      }

      const candidates = rows.filter((row) => (row.reconciliation?.total ?? 0) > 0).length;
      const singles = rows.filter((row) => row.reconciliation?.total === 1).length;
      const ambiguousRows = rows.filter((row) => (row.reconciliation?.total ?? 0) > 1).length;
      const pairs = rows.reduce((sum, row) => sum + (row.reconciliation?.total ?? 0), 0);
      const pending = rows.filter((row) => row.reconciliation?.pending).length;
      const exact = rows.filter(
        (row) =>
          row.duplicate_state === "suppressed" &&
          !row.override &&
          row.reconciliation?.action !== "skip",
      ).length;
      const confirmed = rows.filter((row) => row.reconciliation?.action === "match").length;
      const imported = rows.filter(
        (row) =>
          !row.skip &&
          row.reconciliation?.action !== "match" &&
          row.duplicate_state !== "suppressed",
      ).length;
      const suppressed = rows.filter(
        (row) =>
          (row.skip &&
            row.duplicate_state === "suppressed" &&
            row.reconciliation?.action !== "skip") ||
          row.reconciliation?.action === "match",
      ).length;
      const skipped = rows.length - imported - suppressed;
      const summary = {
        ...review.summary,
        source_kind: reverse ? "generic_csv" : pDefault ? "fnb_cheque_pdf" : "standard_bank_pdf",
        source_filename: correcting ? "later.pdf" : null,
        start_date: correcting
          ? correctionPeriod.start_date
          : pDefault && !reverse
            ? "2026-03-31"
            : "2026-03-01",
        end_date: correcting
          ? correctionPeriod.end_date
          : pDefault && reverse
            ? "2026-04-01"
            : "2026-04-30",
        version: correcting ? correction.version : matched ? 2 : 1,
        summary_hash: (correcting ? correction.version.toString(16) : matched ? "b" : "a").repeat(
          64,
        ),
        statement_override: correcting && correction.repeat,
        invalid_unskipped_count: 0,
        within_file_pending_count: 0,
        categorised_count: 0,
        total_rows: rows.length,
        imported_count: imported,
        suppressed_count: suppressed,
        skipped_count: skipped,
        reconciliation: {
          candidates,
          singles,
          ambiguous: ambiguousRows,
          pairs,
          pending,
          exact,
          confirmed,
        },
      };
      if (correcting && req.method === "POST" && path.endsWith("/commit")) {
        if (pending) return send({ error: "duplicate_decision_required" }, 400);
        if (
          body.expected_review_version !== summary.version ||
          body.confirmed_summary_hash !== summary.summary_hash
        )
          return send({ error: "review_stale" }, 409);
        if (!correction.repeat)
          return send({ error: "statement_repeat", existing_import_ids: [ids.statement] }, 409);
        correction.committed = true;
        return send(
          {
            replayed: false,
            statement: {
              ...statement,
              ...correctionPeriod,
              id: ids.correctedStatement,
              source_type: "standard_bank_pdf",
              total_rows: 2,
              imported_count: 1,
              suppressed_count: 1,
              skipped_count: 0,
            },
          },
          201,
        );
      }
      if (req.method === "PATCH") return send(summary);
      const pendingOnly = body.pending_only === true;
      const visibleRows = pendingOnly
        ? rows.filter((row) => row.reconciliation?.pending)
        : offpage && !matched
          ? rows.slice(0, 1)
          : rows;
      return send({
        summary,
        page: {
          page: 1,
          page_size: pendingOnly || (offpage && !matched) ? 1 : Math.max(visibleRows.length, 1),
          total: pendingOnly ? visibleRows.length : rows.length,
          rows: visibleRows,
        },
      });
    }
    if (path === "/v1/finance/imports/reviews")
      return send({ reviews: [{ ...review.summary, created_at: date }] });
    if (path.startsWith("/v1/finance/imports/reviews/")) return send(review);
    if (path === "/v1/finance/imports") return send({ items: [statement], next_cursor: null });
    if (correcting && path === `/v1/finance/imports/${ids.correctedStatement}`) {
      if (!correction.committed) return send({ error: "not_found" }, 404);
      return send({
        statement: {
          ...statement,
          ...correctionPeriod,
          id: ids.correctedStatement,
          source_type: "standard_bank_pdf",
          source_filename: "later.pdf",
          total_rows: 2,
          imported_count: 1,
          suppressed_count: 1,
          skipped_count: 0,
          active_decisions: 2,
          reconciliation: {
            candidates: 2,
            singles: 2,
            pairs: 2,
            ambiguous: 0,
            pending: 0,
            exact: 0,
            confirmed: 1,
          },
        },
        evidence_page: 1,
        evidence: [
          {
            slot: 1,
            decision: "match",
            supporting_date: "2026-05-05",
            target: ids.transaction,
            owner: ids.ownerStatement,
            counted_date: "2026-05-05",
          },
          {
            slot: 2,
            decision: "separate",
            supporting_date: null,
            target: null,
            owner: null,
            counted_date: null,
          },
        ],
        rows: [
          {
            id: ids.tag,
            source_row_number: 2,
            source_page: 1,
            transaction_date: "2026-05-05",
            description: "TIDE SNACK POS CD",
            amount: "-9.00",
            is_hidden_by_user: false,
            effective_hidden: false,
            tags: [],
          },
        ],
        page: 1,
        page_size: 25,
        expected_transaction_count: 1,
      });
    }
    if (path.startsWith("/v1/finance/imports/"))
      return send({
        statement: correcting
          ? {
              ...statement,
              source_type: "standard_bank_pdf",
              source_filename: "later.pdf",
              ...correctionPeriod,
              version: correction.committed ? 2 : 1,
              total_rows: 2,
              imported_count: 0,
              suppressed_count: 1,
              skipped_count: 1,
              active_decisions: correction.committed ? 0 : 2,
              reconciliation: {
                candidates: 2,
                singles: 2,
                ambiguous: 0,
                pairs: 2,
                pending: 0,
                exact: 0,
                confirmed: 1,
              },
            }
          : statement,
        evidence_page: 1,
        evidence:
          correcting && !correction.committed
            ? [
                {
                  slot: 2,
                  decision: "match",
                  supporting_date: "2026-05-05",
                  target: ids.transaction,
                  owner: ids.ownerStatement,
                  counted_date: "2026-05-05",
                },
                {
                  slot: 1,
                  decision: "skip",
                  supporting_date: null,
                  target: null,
                  owner: null,
                  counted_date: null,
                },
              ]
            : [],
        rows: correcting
          ? []
          : [
              {
                id: ids.transaction,
                source_row_number: 1,
                source_page: null,
                transaction_date: transaction.transaction_date,
                description: transaction.description,
                amount: transaction.amount,
                is_hidden_by_user: false,
                effective_hidden: false,
                tags: [tag],
              },
            ],
        page: 1,
        page_size: 25,
        expected_transaction_count: correcting ? 0 : 2,
      });
    return send({ error: "fixture_route_not_implemented" }, 404);
  });
  server.listen(3211, "127.0.0.1");
}
