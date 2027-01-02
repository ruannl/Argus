import Link from "next/link";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";
import { redirect } from "next/navigation";
import type { ReactNode } from "react";

import { auth } from "@/auth";
import AppShell from "@/components/app-shell";
import WorkspaceExpired from "@/components/workspace-expired";
import AccountReadUnavailable from "@/app/transactions/account-read-unavailable";
import { PRODUCT_NAME } from "@/lib/brand";
import { getGoal, getCurrentAccount, listGoals } from "@/lib/server/backend-client";
import type { CurrentAccount } from "@/lib/server/backend-client";
import type { Goal, GoalPage } from "@/lib/goal-contract";
import { goalHref } from "@/lib/goal-return";
import type { GoalListStatus } from "@/lib/goal-return";

import GoalsWorkspace from "./goals-workspace";

export const dynamic = "force-dynamic";

type RecoveryState =
  { kind: "none" } | { kind: "found"; goal: Goal } | { kind: "missing" } | { kind: "unavailable" };

type GoalPageState = {
  page: GoalPage | null;
  loadKind: "ok" | "unauthorized" | "rate_limited" | "unavailable" | "invalid_request";
  status: GoalListStatus;
  cursor: string | null;
  recovery: RecoveryState;
  recoverId: string | null;
};

const GOAL_ID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const CURSOR_PATTERN = /^[A-Za-z0-9_-]{1,96}$/;
const ALLOWED_PARAMS = new Set(["status", "cursor", "recover"]);

function single(
  params: Record<string, string | string[] | undefined>,
  key: string,
): string | null | undefined {
  const value = params[key];
  if (value === undefined) {
    return undefined;
  }
  if (Array.isArray(value) || value.length === 0) {
    return null;
  }
  return value;
}

function parseQuery(params: Record<string, string | string[] | undefined>): {
  status: GoalListStatus;
  cursor: string | null;
  recover: string | null;
} | null {
  for (const key of Object.keys(params)) {
    if (!ALLOWED_PARAMS.has(key)) {
      return null;
    }
  }

  const statusRaw = single(params, "status");
  if (
    statusRaw === null ||
    (statusRaw !== undefined && statusRaw !== "active" && statusRaw !== "archived")
  ) {
    return null;
  }

  const cursorRaw = single(params, "cursor");
  if (cursorRaw === null || (cursorRaw !== undefined && !CURSOR_PATTERN.test(cursorRaw))) {
    return null;
  }

  const recoverRaw = single(params, "recover");
  if (recoverRaw === null || (recoverRaw !== undefined && !GOAL_ID_PATTERN.test(recoverRaw))) {
    return null;
  }

  return {
    status: statusRaw === "archived" ? "archived" : "active",
    cursor: cursorRaw ?? null,
    recover: recoverRaw?.toLowerCase() ?? null,
  };
}

function InvalidQuery() {
  return (
    <section className="mt-8 rounded-[2rem] border border-warning-line bg-warning-soft p-6">
      <h2 className="text-xl font-semibold text-warning-ink">Goal options are invalid</h2>
      <p className="mt-2 max-w-2xl text-sm leading-6 text-warning-ink" role="alert">
        A goal locator, list status or cursor in the address was malformed, repeated or unknown.
        Nothing has been broadened to a default list.
      </p>
      <Link
        className="mt-4 inline-flex rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
        href="/goals"
      >
        Reset to active goals
      </Link>
    </section>
  );
}

async function loadGoals(
  backendToken: string,
  query: { status: GoalListStatus; cursor: string | null; recover: string | null },
): Promise<GoalPageState> {
  const [pageResult, recovery] = await Promise.all([
    listGoals(backendToken, { status: query.status, cursor: query.cursor }),
    query.recover === null
      ? Promise.resolve<RecoveryState>({ kind: "none" })
      : loadRecovery(backendToken, query.recover),
  ]);

  const loadKind = pageResult.ok
    ? "ok"
    : pageResult.kind === "unauthorized"
      ? "unauthorized"
      : pageResult.kind === "rate_limited"
        ? "rate_limited"
        : pageResult.kind === "invalid_request"
          ? "invalid_request"
          : "unavailable";

  return {
    page: pageResult.ok ? pageResult.value : null,
    loadKind,
    status: query.status,
    cursor: query.cursor,
    recovery,
    recoverId: query.recover,
  };
}

async function loadRecovery(backendToken: string, id: string): Promise<RecoveryState> {
  const result = await getGoal(backendToken, id);
  if (result.ok) {
    return { kind: "found", goal: result.value };
  }
  if (result.kind === "not_found") {
    return { kind: "missing" };
  }

  return { kind: "unavailable" };
}

function GoalsShell({
  account,
  state,
  children,
}: {
  account: CurrentAccount;
  state: GoalPageState;
  children?: ReactNode;
}) {
  return (
    <AppShell
      account={account}
      activeNav="goals"
      description={`Record what you are setting aside and what you have already paid toward a planned goal. ${PRODUCT_NAME} does not move or verify money.`}
      title="Savings goals"
    >
      {children ?? (
        <GoalsWorkspace
          cursor={state.cursor}
          initialPage={state.page!}
          recoverId={state.recoverId}
          recovery={state.recovery}
          status={state.status}
        />
      )}
    </AppShell>
  );
}

export default async function GoalsPage({
  searchParams,
}: {
  searchParams?: Promise<Record<string, string | string[] | undefined>>;
} = {}) {
  return observeOperation("page.goals.data", async () => {
    const parsed = parseQuery((await searchParams) ?? {});
    if (parsed === null) {
      markOperationFailure("invalid_request");
      return (
        <main className="finance-workspace min-h-screen px-5 pt-5 pb-24 sm:px-8 lg:px-12">
          <InvalidQuery />
        </main>
      );
    }

    const backendToken = (await auth())?.user?.backendToken;
    if (!backendToken) {
      markOperationFailure("unauthorized");
      const destination = goalHref(parsed);
      redirect(`/login?returnTo=${encodeURIComponent(destination)}`);
      return null;
    }

    const goalDestination = goalHref(parsed);
    let account: CurrentAccount;
    try {
      account = await getCurrentAccount(backendToken);
    } catch (error) {
      markAccountReadFailure(error);
      const kind =
        typeof error === "object" && error !== null && "kind" in error
          ? (error as { kind?: unknown }).kind
          : "unavailable";
      if (kind === "unauthorized") {
        return <WorkspaceExpired returnTo={goalDestination} />;
      }
      return (
        <AccountReadUnavailable
          kind={kind === "rate_limited" ? "rate_limited" : "unavailable"}
          title="Goals unavailable"
          view="list"
        />
      );
    }

    const state = await loadGoals(backendToken, parsed);
    if (state.loadKind !== "ok") markOperationFailure(state.loadKind);
    if (state.loadKind === "unauthorized") {
      return <WorkspaceExpired returnTo={goalDestination} />;
    }

    if (state.loadKind === "invalid_request") {
      return (
        <GoalsShell account={account} state={state}>
          <InvalidQuery />
        </GoalsShell>
      );
    }

    if (state.loadKind !== "ok") {
      return (
        <GoalsShell account={account} state={state}>
          <section className="mt-8 rounded-[2rem] border border-warning-line bg-warning-soft p-6">
            <h2 className="text-xl font-semibold text-warning-ink">Goals unavailable</h2>
            <p className="mt-2 max-w-2xl text-sm leading-6 text-warning-ink" role="alert">
              {state.loadKind === "rate_limited"
                ? "Too many goal requests right now. Wait a few minutes, then retry. We did not sign you out."
                : "Your goals could not be loaded. That does not prove your session expired. Missing data is never shown as zero."}
            </p>
            <Link
              className="mt-4 inline-flex rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              href={goalHref({
                status: state.status,
                cursor: state.cursor,
                recover: state.recoverId,
              })}
            >
              Retry loading goals
            </Link>
          </section>
        </GoalsShell>
      );
    }

    return <GoalsShell account={account} state={state} />;
  });
}
