import Link from "next/link";
import { redirect } from "next/navigation";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";

import { auth } from "@/auth";
import AppShell from "@/components/app-shell";
import WorkspaceExpired from "@/components/workspace-expired";
import {
  getCurrentAccount,
  getImportStatement,
  listFinancialAccounts,
  listImportHistory,
  listOpenImportReviews,
} from "@/lib/server/backend-client";
import type {
  CurrentAccount,
  FinancialAccount,
  ImportOpenReview,
  ImportStatementSummary,
} from "@/lib/server/backend-client";
import ImportWorkspace from "./import-workspace";

export const dynamic = "force-dynamic";

const TAB_KEYS = ["new", "reviews", "history"] as const;
type ImportsTabKey = (typeof TAB_KEYS)[number];

function parseTab(value: string | string[] | undefined, hasCursor: boolean): ImportsTabKey {
  const candidate = Array.isArray(value) ? value[0] : value;
  const matched = TAB_KEYS.find((key) => key === candidate);
  if (matched) {
    return matched;
  }
  return hasCursor ? "history" : "new";
}

type ImportsData = {
  correction?: ImportStatementSummary;
  accounts: FinancialAccount[];
  reviews: ImportOpenReview[];
  history: ImportStatementSummary[];
  loadError: string | null;
  nextCursor: string | null;
};

async function loadImportsData(backendToken: string, cursor?: string): Promise<ImportsData> {
  const [accounts, reviews, history] = await Promise.all([
    listFinancialAccounts(backendToken),
    listOpenImportReviews(backendToken),
    listImportHistory(backendToken, { limit: 20, cursor }),
  ]);
  for (const result of [accounts, reviews, history]) {
    if (!result.ok)
      markOperationFailure(
        "authRequired" in result && result.authRequired ? "unauthorized" : result.kind,
      );
  }

  const errors: string[] = [];
  if (!accounts.ok) errors.push("accounts");
  if (!reviews.ok) errors.push("open reviews");
  if (!history.ok) errors.push("import history");

  return {
    accounts: accounts.ok ? accounts.value.accounts : [],
    reviews: reviews.ok ? reviews.value.reviews : [],
    history: history.ok ? history.value.items : [],
    loadError:
      errors.length > 0
        ? `Could not load ${errors.join(", ")}. Refresh the page or try again.`
        : null,
    nextCursor: history.ok ? history.value.next_cursor : null,
  };
}

function ImportsWorkspace({
  account,
  data,
  initialTab,
}: {
  account: CurrentAccount;
  data: ImportsData;
  initialTab: ImportsTabKey;
}) {
  return (
    <AppShell
      account={account}
      activeNav="imports"
      description="Upload a bank or credit-card statement, confirm the mapping and dates, then review every row before committing."
      title="Imports"
    >
      <ImportWorkspace
        key={`${data.correction?.id ?? ""}:${data.accounts.map((account) => account.id).join(",")}`}
        initialTab={initialTab}
        {...data}
      />
    </AppShell>
  );
}

export default async function ImportsPage({
  searchParams,
}: {
  searchParams?: Promise<{ cursor?: string; tab?: string | string[]; correct?: string }>;
} = {}) {
  return observeOperation("page.imports.data", async () => {
    const params = await searchParams;
    const cursor = params?.cursor;
    const initialTab = parseTab(params?.tab, Boolean(cursor));
    const backendToken = (await auth())?.user?.backendToken;
    if (!backendToken) {
      markOperationFailure("unauthorized");
      redirect("/login");
    }

    let account: CurrentAccount | null = null;
    try {
      account = await getCurrentAccount(backendToken);
    } catch (error) {
      markAccountReadFailure(error);
      // Invalid, expired, revoked, and unavailable backend sessions all fail closed.
    }

    if (!account) {
      return <WorkspaceExpired />;
    }

    const data = await loadImportsData(backendToken, cursor);
    if (params?.correct !== undefined) {
      const source =
        typeof params.correct === "string" &&
        /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(params.correct)
          ? await getImportStatement(backendToken, params.correct, 1, 1)
          : null;
      if (
        !source?.ok ||
        !source.value.statement.active_decisions ||
        !data.accounts.some(
          (a) => a.id === source.value.statement.financial_account_id && !a.is_archived,
        )
      ) {
        return (
          <AppShell
            account={account}
            activeNav="imports"
            title="Correction unavailable"
            description="The supporting statement or its account is unavailable. No activity was changed."
          >
            <Link href="/imports?tab=history">Return to history</Link>
          </AppShell>
        );
      }
      data.correction = source.value.statement;
    }
    return <ImportsWorkspace account={account} data={data} initialTab={initialTab} />;
  });
}
