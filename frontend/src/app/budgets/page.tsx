import Link from "next/link";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";
import { redirect } from "next/navigation";

import { auth } from "@/auth";
import AppShell from "@/components/app-shell";
import WorkspaceExpired from "@/components/workspace-expired";
import { getCurrentAccount, listCategories, listCategoryGroups } from "@/lib/server/backend-client";
import type {
  BudgetReportResponse,
  BudgetRequestErrorKind,
  CategoryGroupSnapshot,
} from "@/lib/server/backend-client";
import { decodeOverviewContext, parseReportingState, reportingHref } from "@/lib/reporting-state";
import type { ReportingState } from "@/lib/reporting-state";
import { loadBudgetForState, loadSalaryStarts } from "@/lib/server/reporting";
import AccountReadUnavailable from "@/app/transactions/account-read-unavailable";
import PeriodControls from "@/app/home/period-controls";

import BudgetsSection from "./budgets-section";

export const dynamic = "force-dynamic";

function InvalidState() {
  return (
    <section className="mt-8 rounded-[2rem] border border-warning-line bg-warning-soft p-6">
      <h2 className="text-xl font-semibold text-warning-ink">Budgets options are invalid</h2>
      <p className="mt-2 max-w-2xl text-sm leading-6 text-warning-ink" role="alert">
        Some period or page options in the address were malformed, repeated or unknown. Nothing has
        been broadened to a default comparison.
      </p>
      <Link
        className="mt-4 inline-flex rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
        href="/budgets"
      >
        Reset to the default Budgets view
      </Link>
    </section>
  );
}

/**
 * The comparison ignores Overview account, tag and direction filters, so this
 * page carries only the period state; anything else is dropped before it is
 * used for links or the backend query.
 */
function budgetState(state: ReportingState): ReportingState {
  return {
    ...state,
    view: "overview",
    accounts: undefined,
    category: undefined,
    merchantTag: undefined,
    direction: undefined,
  };
}

export default async function BudgetsPage({
  searchParams,
}: {
  searchParams?: Promise<Record<string, string | string[] | undefined>>;
} = {}) {
  return observeOperation("page.budgets.data", async () => {
    const backendToken = (await auth())?.user?.backendToken;
    if (!backendToken) {
      markOperationFailure("unauthorized");
      redirect("/login");
      return null;
    }

    let account = null;
    try {
      account = await getCurrentAccount(backendToken);
    } catch (error) {
      markAccountReadFailure(error);
      const kind =
        typeof error === "object" && error !== null && "kind" in error
          ? (error as { kind?: unknown }).kind
          : "unavailable";
      if (kind === "unauthorized") {
        return <WorkspaceExpired />;
      }
      return (
        <AccountReadUnavailable
          kind={kind === "rate_limited" ? "rate_limited" : "unavailable"}
          title="Budgets unavailable"
          view="list"
        />
      );
    }

    const rawParams = (await searchParams) ?? {};
    // The return context is navigation-only: it is validated for the Overview
    // link and never parsed into the budget request or its links.
    const rawContext =
      typeof rawParams.overview_context === "string" ? rawParams.overview_context : null;
    const decodedContext = rawContext ? decodeOverviewContext(rawContext) : null;
    const returnContext = decodedContext && decodedContext.surface === "home" ? rawContext : null;
    const overviewHref = decodedContext
      ? reportingHref(decodedContext.state, {}, "/home")
      : "/home";
    const params: Record<string, string | string[] | undefined> = { ...rawParams };
    delete params.overview_context;
    const parsed = parseReportingState(params);
    if (parsed.error) {
      markOperationFailure("invalid_request");
      return (
        <AppShell
          account={account}
          activeNav="budgets"
          description="One standing plan per Expense category, compared with recorded spending."
          overviewHref={overviewHref}
          title="Budgets"
        >
          <InvalidState />
        </AppShell>
      );
    }

    const state = budgetState(parsed.state);
    const startsPromise = loadSalaryStarts(backendToken);

    // Listing categories seeds a fresh account's default roster before the plan
    // is read; a budget read never seeds categories itself. A recognized denial
    // from any read on this page suppresses every finance surface.
    const inventory = await listCategories(backendToken);
    if (!inventory.ok) markOperationFailure(inventory.kind);
    if (!inventory.ok && inventory.kind === "unauthorized") {
      return <WorkspaceExpired />;
    }

    const groupsPromise = listCategoryGroups(backendToken);
    const budgetResult = await loadBudgetForState(backendToken, state);
    if (!budgetResult.ok) markOperationFailure(budgetResult.kind);
    if (!budgetResult.ok && budgetResult.kind === "unauthorized") {
      return <WorkspaceExpired />;
    }

    const groupsResult = await groupsPromise;
    if (!groupsResult.ok) markOperationFailure(groupsResult.kind);
    if (!groupsResult.ok && groupsResult.kind === "unauthorized") {
      return <WorkspaceExpired />;
    }

    const startsResult = await startsPromise;
    if (!startsResult.ok) markOperationFailure(startsResult.kind);
    if (!startsResult.ok && startsResult.kind === "unauthorized") {
      return <WorkspaceExpired />;
    }

    const budget: BudgetReportResponse | null = budgetResult.ok ? budgetResult.value : null;
    const errorKind: BudgetRequestErrorKind | null = budgetResult.ok ? null : budgetResult.kind;
    const categoryGroups: CategoryGroupSnapshot | null = groupsResult.ok
      ? groupsResult.value
      : null;
    const starts = startsResult.ok ? startsResult.starts : [];
    const startsError = startsResult.ok
      ? null
      : startsResult.kind === "rate_limited"
        ? "Salary-cycle choices could not be refreshed because of rate limiting. The comparison below is still the selected snapshot."
        : "Confirmed salary-cycle choices could not be loaded. This is not an empty sequence; retry the page.";

    return (
      <AppShell
        account={account}
        activeNav="budgets"
        description="One standing plan per Expense category, compared with recorded spending for a supported period. It is a planning aid, not a spending limit."
        overviewHref={overviewHref}
        title="Budgets"
      >
        {budget && budget.plan.categories.some((category) => category.planned_amount !== null) ? (
          <PeriodControls
            accounts={[]}
            basePath="/budgets"
            categories={[]}
            preserve={returnContext ? { overview_context: returnContext } : undefined}
            report={null}
            showFilters={false}
            showMultiMonthPresets={false}
            starts={starts}
            state={state}
            tags={[]}
            today={budget.today}
          />
        ) : null}
        <BudgetsSection
          budget={budget}
          categoryGroups={categoryGroups}
          errorKind={errorKind}
          groupsUnavailable={!groupsResult.ok}
          returnContext={returnContext}
          starts={starts}
          startsError={startsError}
          state={state}
        />
      </AppShell>
    );
  });
}
