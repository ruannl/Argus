/**
 * Static landing-page copy and invented illustration values for Zargus.
 * The example is deliberately independent of customer data.
 */

export const PRODUCT_TAGLINE = "South African personal finance";

export const AUDIENCE_OUTCOME_LEAD = "See where your money goes.";

export const AUDIENCE_OUTCOME_DETAIL =
  "Manually import a statement exported from a South African bank or credit-card account. Review and categorise the transactions, then explore totals alongside the transactions behind them.";

export const PRIMARY_CTA_LABEL = "Create an account";

export const STATUS_EXAMPLE = "Invented example";

const PROCESS_STEPS = [
  {
    heading: "Import a statement",
    description: "Use a statement you exported from a South African bank or credit-card account.",
  },
  {
    heading: "Review and categorise",
    description: "Check the transactions and organise them with categories and tags.",
  },
  {
    heading: "Explore your totals",
    description: "See the entries behind each total.",
  },
] as const;

export const FEATURE_HIGHLIGHTS = PROCESS_STEPS;

export const HOW_IT_WORKS_STEPS = PROCESS_STEPS.map(({ heading }) => heading);

export const LANDING_EXAMPLE = {
  period: "November 2026",
  currency: "ZAR",
  moneyIn: 24_000,
  categories: [
    { name: "Housing", value: 8_900 },
    {
      name: "Groceries",
      value: 2_480,
      transactions: [
        { date: "10 Nov", description: "Supermarket", value: -1_460 },
        { date: "24 Nov", description: "Fresh market", value: -1_020 },
      ],
    },
    { name: "Transport", value: 1_650 },
    { name: "Other", value: 4_320 },
  ],
} as const;

export function formatExampleRand(amount: number): string {
  if (!Number.isSafeInteger(amount)) {
    throw new Error("The invented landing-page example uses whole-rand amounts.");
  }

  const groupedAmount = Math.abs(amount)
    .toString()
    .replace(/\B(?=(\d{3})+(?!\d))/g, ",");
  return `${amount < 0 ? "−" : ""}R${groupedAmount}`;
}

export const FORBIDDEN_UI_PHRASES = [
  // Marketing-claim rules for the public landing page. The unit and e2e suites
  // assert these never appear on public pages.
  "Subscribe",
  "Pricing",
  "get rich",
  "guaranteed",
  "10/month",
  "SaaS starter",
  "sample page",
] as const;
