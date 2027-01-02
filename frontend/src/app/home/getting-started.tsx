import Link from "next/link";
import { PRODUCT_NAME } from "@/lib/brand";

import type {
  Category,
  FinancialAccount,
  MerchantTag,
  ReportResponse,
} from "@/lib/server/backend-client";

type GettingStartedProps = {
  accounts: FinancialAccount[];
  categories: Category[];
  tags: MerchantTag[];
  report: ReportResponse;
};

function hasImportedTransactions(report: ReportResponse): boolean {
  if (report.status === "no_data") {
    return false;
  }
  if (report.status === "setup_required") {
    return report.setup?.inventory_empty === false;
  }
  return true;
}

function stepBadge(complete: boolean, pendingLabel: string) {
  if (complete) {
    return (
      <span className="rounded-full bg-success-soft px-2 py-0.5 text-xs font-bold text-success-ink">
        Done
      </span>
    );
  }
  return <span className="text-xs font-semibold text-muted">{pendingLabel}</span>;
}

/**
 * First-run checklist shown on Overview until the workspace has at least one
 * active account and imported transactions. It disappears automatically once
 * both foundations exist so it never competes with the reporting controls.
 */
export default function GettingStarted({
  accounts,
  categories,
  tags,
  report,
}: GettingStartedProps) {
  const activeAccounts = accounts.filter((account) => !account.is_archived);
  const hasAccount = activeAccounts.length > 0;
  const hasTransactions = hasImportedTransactions(report);

  if (hasAccount && hasTransactions) {
    return null;
  }

  const defaultCategoryCount = categories.filter(
    (category) => !category.is_system && category.is_default && !category.is_archived,
  ).length;
  const activeTags = tags.filter((tag) => !tag.is_archived).length;
  const categorySummary =
    defaultCategoryCount > 0
      ? `Your workspace starts with ${defaultCategoryCount} default categories.`
      : "Your workspace starts with a standard category set.";
  const tagSummary =
    activeTags === 0
      ? "Merchant tags are optional and start empty; add them to see where you spend."
      : `You have ${activeTags} active merchant ${activeTags === 1 ? "tag" : "tags"}.`;

  return (
    <section
      aria-labelledby="getting-started-title"
      className="mt-6 rounded-[1.75rem] border-2 border-accent-soft-line bg-accent-soft p-6 text-accent-soft-ink card-shadow sm:p-8"
    >
      <div className="flex flex-wrap items-center gap-3">
        <span
          aria-hidden="true"
          className="inline-flex h-9 w-9 items-center justify-center rounded-full bg-accent text-accent-ink"
        >
          <svg
            aria-hidden="true"
            className="h-5 w-5"
            fill="none"
            stroke="currentColor"
            strokeLinecap="round"
            strokeLinejoin="round"
            strokeWidth="2"
            viewBox="0 0 24 24"
          >
            <path d="M12 9v4m0 4h.01M12 3a9 9 0 1 1 0 18 9 9 0 0 1 0-18Z" />
          </svg>
        </span>
        <p className="text-xs font-bold tracking-[0.14em] uppercase">Getting started</p>
      </div>
      <h2
        className="mt-3 text-2xl font-semibold tracking-[-0.02em] text-accent-soft-ink"
        id="getting-started-title"
      >
        Set up your {PRODUCT_NAME} workspace
      </h2>
      <p className="mt-2 max-w-2xl text-sm leading-7 text-accent-soft-ink">
        {PRODUCT_NAME} works from statements you export and import yourself. Add an account, review
        the default categories if you like, then import your first statement.
      </p>

      <ol className="mt-5 grid gap-3 lg:grid-cols-3">
        <li className="rounded-2xl border border-line bg-surface p-4 text-ink">
          <div className="flex flex-wrap items-baseline justify-between gap-2">
            <h3 className="text-base font-semibold text-ink">1. Add a financial account</h3>
            {stepBadge(hasAccount, "Start here")}
          </div>
          <p className="mt-2 text-sm leading-6 text-muted">
            Create the bank or credit-card account you import statements from. Every account uses
            the fixed ZAR workspace currency.
          </p>
          <Link
            className="mt-3 inline-flex text-xs font-bold text-accent-text underline underline-offset-4"
            href="/settings?tab=accounts"
          >
            {hasAccount ? "Manage accounts" : "Add an account"}
          </Link>
        </li>

        <li className="rounded-2xl border border-line bg-surface p-4 text-ink">
          <div className="flex flex-wrap items-baseline justify-between gap-2">
            <h3 className="text-base font-semibold text-ink">2. Review categories and tags</h3>
            <span className="text-xs font-semibold text-muted">Optional</span>
          </div>
          <p className="mt-2 text-sm leading-6 text-muted">
            {categorySummary} Rename, archive, or add categories if your spending needs a different
            shape. {tagSummary}
          </p>
          <div className="mt-3 flex flex-wrap gap-x-4 gap-y-1">
            <Link
              className="text-xs font-bold text-accent-text underline underline-offset-4"
              href="/settings?tab=categories"
            >
              Review categories
            </Link>
            <Link
              className="text-xs font-bold text-accent-text underline underline-offset-4"
              href="/settings?tab=merchant-tags"
            >
              Manage tags
            </Link>
          </div>
        </li>
        <li className="rounded-2xl border border-line bg-surface p-4 text-ink">
          <div className="flex flex-wrap items-baseline justify-between gap-2">
            <h3 className="text-base font-semibold text-ink">3. Import a statement</h3>
            {stepBadge(hasTransactions, hasAccount ? "Next" : "After step 1")}
          </div>
          <p className="mt-2 text-sm leading-6 text-muted">
            Upload an FNB CSV/ZIP or mapped CSV statement, confirm the statement dates, then review
            every row before committing.
          </p>
          <Link
            className="mt-3 inline-flex text-xs font-bold text-accent-text underline underline-offset-4"
            href="/imports"
          >
            Import a statement
          </Link>
        </li>
      </ol>

      <p className="mt-4 max-w-3xl text-xs leading-5 text-accent-soft-ink">
        After your first import, confirm a salary receipt in Manage salary cycles to use
        salary-cycle reporting, or choose Calendar or Custom dates on Overview.
      </p>
    </section>
  );
}
