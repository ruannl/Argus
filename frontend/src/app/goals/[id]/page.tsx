import { notFound, redirect } from "next/navigation";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";

import { auth } from "@/auth";
import AppShell from "@/components/app-shell";
import WorkspaceExpired from "@/components/workspace-expired";
import AccountReadUnavailable from "@/app/transactions/account-read-unavailable";
import { PRODUCT_NAME } from "@/lib/brand";
import { getCurrentAccount, getGoal, listGoalEntries } from "@/lib/server/backend-client";
import type { CurrentAccount } from "@/lib/server/backend-client";
import { goalDetailHref } from "@/lib/goal-return";

import GoalDetail from "./goal-detail";

export const dynamic = "force-dynamic";

const GOAL_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export default async function GoalDetailPage({
  params,
  searchParams,
}: {
  params: Promise<{ id: string }>;
  searchParams?: Promise<Record<string, string | string[] | undefined>>;
}) {
  return observeOperation("page.goal.data", async () => {
    const { id } = await params;
    if (!GOAL_ID_PATTERN.test(id)) {
      notFound();
    }

    const query = (await searchParams) ?? {};
    const recoverValue = typeof query.recover === "string" ? query.recover : null;
    const reverseValue = typeof query.reverse === "string" ? query.reverse : null;
    const recoverEntryId =
      recoverValue && GOAL_ID_PATTERN.test(recoverValue) ? recoverValue.toLowerCase() : null;
    const reversalTargetId =
      recoverEntryId && reverseValue && GOAL_ID_PATTERN.test(reverseValue)
        ? reverseValue.toLowerCase()
        : null;
    const detailPath = goalDetailHref(id, recoverEntryId, reversalTargetId);

    const token = (await auth())?.user?.backendToken;
    if (!token) {
      markOperationFailure("unauthorized");
      redirect(`/login?returnTo=${encodeURIComponent(detailPath)}`);
      return null;
    }

    let account: CurrentAccount;
    try {
      account = await getCurrentAccount(token);
    } catch (error) {
      markAccountReadFailure(error);
      const kind =
        typeof error === "object" && error !== null && "kind" in error
          ? (error as { kind?: unknown }).kind
          : "unavailable";
      if (kind === "unauthorized") {
        return <WorkspaceExpired returnTo={detailPath} />;
      }
      return (
        <AccountReadUnavailable
          kind={kind === "rate_limited" ? "rate_limited" : "unavailable"}
          title="Goals unavailable"
          view="detail"
        />
      );
    }

    const goalResult = await getGoal(token, id);
    if (!goalResult.ok) {
      markOperationFailure(goalResult.kind);
      if (goalResult.kind === "unauthorized") {
        return <WorkspaceExpired returnTo={detailPath} />;
      }
      return (
        <AppShell account={account} activeNav="goals" title="Goal unavailable">
          <p
            className="mt-4 rounded-2xl border border-warning-line bg-warning-soft px-5 py-4 text-sm leading-6 text-warning-ink"
            role="alert"
          >
            No goal is currently visible at this reference, or it could not be read. That does not
            prove a save failed or that your session expired.
          </p>
        </AppShell>
      );
    }

    const entries = await listGoalEntries(token, id);
    if (!entries.ok) markOperationFailure(entries.kind);
    if (!entries.ok && entries.kind === "unauthorized") {
      return <WorkspaceExpired returnTo={detailPath} />;
    }
    const entriesError: "rate_limited" | "unavailable" | null = entries.ok
      ? null
      : entries.kind === "rate_limited"
        ? "rate_limited"
        : "unavailable";
    return (
      <AppShell
        account={account}
        activeNav="goals"
        description={`A goal records your own statements. ${PRODUCT_NAME} does not move or verify money.`}
        title={goalResult.value.name}
      >
        <GoalDetail
          entriesError={entriesError}
          goal={goalResult.value}
          initialEntries={entries.ok ? entries.value.items : []}
          initialNextCursor={entries.ok ? entries.value.next_cursor : null}
          initialRetainedEntryId={recoverEntryId}
          initialReversalTargetId={reversalTargetId}
        />
      </AppShell>
    );
  });
}
