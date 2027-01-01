import { PRODUCT_SLUG } from "@/lib/brand";
import type { ReportingView } from "@/lib/reporting-state";

export type OverviewViewSummary = {
  label: string;
  summary: string;
};

/**
 * Short, dismissible guidance shown between the Overview view tabs and the
 * report content. Each entry states what the view shows and what the user can
 * do there.
 */
export const OVERVIEW_VIEW_SUMMARIES: Record<ReportingView, OverviewViewSummary> = {
  overview: {
    label: "Overview",
    summary:
      "See how your spending across categories changes over time. Switch the range between months or salary cycles, focus on one category, or open the detailed breakdown for exact values and transaction links.",
  },
  summary: {
    label: "Summary",
    summary:
      "See your Money in, Money out, Net and Needs categorisation totals alongside statement coverage, budget progress and the prior-period comparison. Open a total for its exact transactions, or expand the metric dictionary for definitions.",
  },
  categories: {
    label: "Categories",
    summary:
      "See Money in and Money out broken down by category, with amounts, shares and change against the prior period. Open a category or its transactions to see the entries behind each bar.",
  },
  tags: {
    label: "Tags",
    summary:
      "See Money in and Money out grouped by merchant tag, plus untagged totals. Open a tag to review its transactions; a transaction with several tags counts under each one.",
  },
  trends: {
    label: "Trends",
    summary:
      "See Money in and Money out compared across time buckets on one shared scale, with statement coverage for each bucket. Adjust the salary-cycle range, open a bucket's transactions, or read the same figures in the table.",
  },
  diagnostics: {
    label: "Diagnostics",
    summary:
      "See the hidden, transfer and excluded transactions that sit outside the headline totals, with their counts and gross values. Open any group to view its exact transaction list.",
  },
};

export function tabSummaryCookieName(accountId: string, view: ReportingView): string {
  return `${PRODUCT_SLUG}-home-tab-summary-${accountId}-${view}`;
}
