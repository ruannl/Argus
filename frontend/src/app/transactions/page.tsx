import { redirect } from "next/navigation";
import {
  markAccountReadFailure,
  markOperationFailure,
  observeOperation,
} from "@/lib/server/operational-health/observations";

import { decodeOverviewContext, parseAccountIdList, reportingHref } from "@/lib/reporting-state";

import { auth } from "@/auth";
import WorkspaceExpired from "@/components/workspace-expired";
import {
  AccountReadError,
  getCurrentAccount,
  listCategories,
  listFinancialAccounts,
  listMerchantTags,
  queryTransactions,
} from "@/lib/server/backend-client";
import type {
  Category,
  CurrentAccount,
  FinancialAccount,
  MerchantTag,
  TransactionFilters,
  TransactionPage,
} from "@/lib/server/backend-client";

import TransactionsWorkspace from "./transactions-workspace";
import type { TransactionsInitialQuery } from "./transactions-workspace";
import AccountReadUnavailable from "./account-read-unavailable";

export const dynamic = "force-dynamic";

const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/;

const ALLOWED_PARAMS = new Set([
  "start_date",
  "end_date",
  "financial_account_id",
  "financial_account_ids",
  "statement_import_id",
  "category_id",
  "merchant_tag",
  "category_confirmed",
  "category_kind",
  "direction",
  "visibility",
  "sort_by",
  "sort_direction",
  "page",
  "page_size",
  "operation_id",
  "calculation_scope",
  "excluded_category_ids",
  "overview_context",
]);

type SearchParams = Record<string, string | string[] | undefined>;

type ParsedState = {
  query: TransactionsInitialQuery;
  operationId: string | null;
  error: string | null;
  overviewHref: string | null;
  overviewLabel: string | null;
  overviewContext: string | null;
};

function isUuid(value: string): boolean {
  return UUID_PATTERN.test(value);
}

function isDate(value: string): boolean {
  if (!DATE_PATTERN.test(value)) {
    return false;
  }
  const parsed = new Date(`${value}T00:00:00Z`);
  return !Number.isNaN(parsed.getTime()) && parsed.toISOString().slice(0, 10) === value;
}

function invalid(): ParsedState {
  return {
    query: {
      filters: { visibility: "visible" },
      page: 1,
      pageSize: 25,
      sortBy: "date",
      sortDirection: "desc",
    },
    operationId: null,
    error:
      "Some transaction filters in the address were invalid. Clear them to load the default view.",
    overviewHref: null,
    overviewLabel: null,
    overviewContext: null,
  };
}

function parseState(params: SearchParams): ParsedState {
  const filters: TransactionFilters = { visibility: "visible" };
  let operationId: string | null = null;
  let overviewHref: string | null = null;
  let overviewLabel: string | null = null;
  let overviewContext: string | null = null;

  for (const key of Object.keys(params)) {
    if (!ALLOWED_PARAMS.has(key)) {
      return invalid();
    }
    if (Array.isArray(params[key])) {
      return invalid();
    }
  }

  if (params.excluded_category_ids === "" || params.financial_account_ids === "") {
    return invalid();
  }

  const value = (key: string): string | undefined => {
    const raw = params[key];
    return typeof raw === "string" && raw !== "" ? raw : undefined;
  };

  const start = value("start_date");
  const end = value("end_date");
  if (start !== undefined) {
    if (!isDate(start)) {
      return invalid();
    }
    filters.start_date = start;
  }
  if (end !== undefined) {
    if (!isDate(end)) {
      return invalid();
    }
    filters.end_date = end;
  }
  if (filters.start_date && filters.end_date && filters.start_date > filters.end_date) {
    return invalid();
  }

  for (const key of ["financial_account_id", "statement_import_id", "category_id"] as const) {
    const item = value(key);
    if (item !== undefined) {
      if (!isUuid(item)) {
        return invalid();
      }
      filters[key] = item;
    }
  }

  const financialAccountIds = value("financial_account_ids");
  if (financialAccountIds !== undefined) {
    if (filters.financial_account_id !== undefined) {
      return invalid();
    }
    const accountIds = parseAccountIdList(financialAccountIds);
    if (!accountIds) {
      return invalid();
    }
    if (accountIds.length === 1) {
      filters.financial_account_id = accountIds[0];
    } else {
      filters.financial_account_ids = accountIds;
    }
  }

  const merchantTag = value("merchant_tag");
  if (merchantTag !== undefined) {
    if (merchantTag !== "untagged" && !isUuid(merchantTag)) {
      return invalid();
    }
    filters.merchant_tag = merchantTag;
  }

  const kind = value("category_kind");
  if (kind !== undefined) {
    if (!["Income", "Expense", "Transfer", "Excluded", "Uncategorised"].includes(kind)) {
      return invalid();
    }
    filters.category_kind = kind as TransactionFilters["category_kind"];
  }

  const direction = value("direction");
  if (direction !== undefined) {
    if (!["in", "out", "zero"].includes(direction)) {
      return invalid();
    }
    filters.direction = direction as TransactionFilters["direction"];
  }

  const categoryConfirmed = value("category_confirmed");
  if (categoryConfirmed !== undefined) {
    if (!["true", "false"].includes(categoryConfirmed)) {
      return invalid();
    }
    filters.category_confirmed = categoryConfirmed === "true";
  }

  const visibility = value("visibility");
  if (visibility !== undefined) {
    if (!["visible", "hidden", "all"].includes(visibility)) {
      return invalid();
    }
    filters.visibility = visibility as TransactionFilters["visibility"];
  }

  const pageRaw = value("page");
  const page = pageRaw === undefined ? 1 : Number(pageRaw);
  if (!Number.isInteger(page) || page < 1) {
    return invalid();
  }

  const pageSizeRaw = value("page_size");
  const pageSize = pageSizeRaw === undefined ? 25 : Number(pageSizeRaw);
  if (![25, 50, 100].includes(pageSize)) {
    return invalid();
  }

  const calculationScope = value("calculation_scope");
  if (calculationScope !== undefined) {
    if (calculationScope !== "included") {
      return invalid();
    }
    filters.calculation_scope = "included";
  }

  const excludedRaw = value("excluded_category_ids");
  if (excludedRaw !== undefined) {
    const parts = excludedRaw.split(",");
    if (parts.length === 0 || parts.length > 6 || parts.some((part) => !isUuid(part))) {
      return invalid();
    }
    const unique = new Set(parts);
    if (unique.size !== parts.length) {
      return invalid();
    }
    filters.excluded_category_ids = [...unique].sort();
  }

  const rawOverviewContext = value("overview_context");
  if (rawOverviewContext !== undefined) {
    const decoded = decodeOverviewContext(rawOverviewContext);
    if (!decoded) {
      return invalid();
    }
    overviewContext = rawOverviewContext;
    overviewHref = reportingHref(
      decoded.state,
      {},
      decoded.surface === "budgets" ? "/budgets" : "/home",
    );
    overviewLabel = decoded.surface === "budgets" ? "Back to Budgets" : "Back to Overview";
  }

  const sortBy = value("sort_by") ?? "date";
  if (!["date", "amount", "description"].includes(sortBy)) {
    return invalid();
  }
  const sortDirection = value("sort_direction") ?? "desc";
  if (!["asc", "desc"].includes(sortDirection)) {
    return invalid();
  }

  const rawOperation = value("operation_id");
  if (rawOperation !== undefined) {
    if (!isUuid(rawOperation)) {
      return invalid();
    }
    operationId = rawOperation;
  }

  return {
    query: {
      filters,
      page,
      pageSize,
      sortBy: sortBy as TransactionsInitialQuery["sortBy"],
      sortDirection: sortDirection as TransactionsInitialQuery["sortDirection"],
    },
    operationId,
    error: null,
    overviewHref,
    overviewLabel,
    overviewContext,
  };
}

function queryErrorMessage(kind: string): string {
  switch (kind) {
    case "unauthorized":
      return "Your session expired. Sign in again to load transactions.";
    case "not_found":
      return "A filter referred to an item outside your workspace. Clear the filters and retry.";
    case "rate_limited":
      return "Too many requests. Wait a few minutes before retrying.";
    default:
      return "Transactions could not be loaded. Retry the view.";
  }
}

export default async function TransactionsPage({
  searchParams,
}: {
  searchParams: Promise<SearchParams>;
}) {
  return observeOperation("page.transactions.data", async () => {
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
      if (error instanceof AccountReadError && error.kind === "unauthorized") {
        return <WorkspaceExpired />;
      }
      return (
        <AccountReadUnavailable
          kind={
            error instanceof AccountReadError && error.kind === "rate_limited"
              ? "rate_limited"
              : "unavailable"
          }
          view="list"
        />
      );
    }
    if (!account) {
      return <AccountReadUnavailable kind="unavailable" view="list" />;
    }

    const parsed = parseState(await searchParams);

    let accounts: FinancialAccount[] = [];
    let categories: Category[] = [];
    let tags: MerchantTag[] = [];
    let inventoryFailed = false;
    try {
      const [accountsResult, categoriesResult, tagsResult] = await Promise.all([
        listFinancialAccounts(backendToken),
        listCategories(backendToken),
        listMerchantTags(backendToken),
      ]);
      for (const result of [accountsResult, categoriesResult, tagsResult]) {
        if (!result.ok) markOperationFailure(result.kind);
      }
      if (accountsResult.ok) {
        accounts = accountsResult.value.accounts;
      } else {
        inventoryFailed = true;
      }
      if (categoriesResult.ok) {
        categories = categoriesResult.value.categories;
      } else {
        inventoryFailed = true;
      }
      if (tagsResult.ok) {
        tags = tagsResult.value.merchant_tags;
      } else {
        inventoryFailed = true;
      }
    } catch {
      markOperationFailure();
      inventoryFailed = true;
    }

    let initialPage: TransactionPage | null = null;
    let initialError = parsed.error;
    if (!parsed.error) {
      try {
        const result = await queryTransactions(backendToken, {
          filters: parsed.query.filters,
          page: parsed.query.page,
          page_size: parsed.query.pageSize,
          sort_by: parsed.query.sortBy,
          sort_direction: parsed.query.sortDirection,
        });
        if (result.ok) {
          initialPage = result.value;
        } else {
          markOperationFailure(result.kind);
          initialError = queryErrorMessage(result.kind);
        }
      } catch {
        markOperationFailure();
        initialError = "Transactions could not be loaded. Retry the view.";
      }
    } else {
      markOperationFailure("invalid_request");
    }

    return (
      <TransactionsWorkspace
        account={account}
        accounts={accounts}
        categories={categories}
        initialError={initialError}
        initialOperationId={parsed.operationId}
        initialPage={initialPage}
        initialQuery={parsed.query}
        inventoryFailed={inventoryFailed}
        overviewContext={parsed.overviewContext}
        overviewHref={parsed.overviewHref}
        overviewLabel={parsed.overviewLabel}
        tags={tags}
      />
    );
  });
}
