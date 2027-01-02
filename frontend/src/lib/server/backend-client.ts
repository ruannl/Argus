import "server-only";
import { isSnapshot, type Snapshot } from "@/app/admin/operational-health/contract";

import { BUDGET_IMPACT_HEADER, PRODUCT_TOKEN } from "@/lib/brand";
import { isTransactionHealth, type TransactionHealth } from "@/lib/transaction-health";
import type { SuggestionEvidence } from "@/lib/suggestion-evidence";
import { markCustomer, observeCall } from "./operational-health/observations";
import {
  isGoalEntryPage,
  isGoalEntryRow,
  isGoalPage,
  isGoalRow,
  type Goal,
  type GoalEntry,
  type GoalEntryKind,
  type GoalEntryPage,
  type GoalKind,
  type GoalPage,
} from "@/lib/goal-contract";

const APPLICATION_SECRET_HEADER = `X-${PRODUCT_TOKEN}-Application-Secret`;
const SESSION_HEADER = `X-${PRODUCT_TOKEN}-Session`;
const FRONTEND_ORIGIN_HEADER = `X-${PRODUCT_TOKEN}-Frontend-Origin`;
const REQUEST_ID_HEADER = "X-Request-Id";

export type { TransactionHealth } from "@/lib/transaction-health";

function newRequestId(): string {
  return crypto.randomUUID();
}

export type BackendHealth = {
  status: string;
};

export type CurrentAccount = {
  id: string;
  email: string;
  email_verified: boolean;
  subscriber_active: boolean;
  subscription_started_at: string | null;
  next_billing_at: string | null;
  lifetime: boolean;
  admin: boolean;
};

export type AccountReadErrorKind = "unauthorized" | "rate_limited" | "unavailable";

/** Sanitized /v1/me failure; never includes a backend body, URL or token. */
export class AccountReadError extends Error {
  readonly kind: AccountReadErrorKind;

  constructor(kind: AccountReadErrorKind) {
    super("Account check failed.");
    this.name = "AccountReadError";
    this.kind = kind;
  }
}

function isCurrentAccount(value: unknown): value is CurrentAccount {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return false;
  }
  const account = value as Record<string, unknown>;
  const keys = [
    "id",
    "email",
    "email_verified",
    "subscriber_active",
    "subscription_started_at",
    "next_billing_at",
    "lifetime",
    "admin",
  ];
  if (keys.some((key) => !Object.prototype.hasOwnProperty.call(account, key))) {
    return false;
  }
  return (
    typeof account.id === "string" &&
    account.id.length > 0 &&
    typeof account.email === "string" &&
    typeof account.email_verified === "boolean" &&
    typeof account.subscriber_active === "boolean" &&
    (account.subscription_started_at === null ||
      typeof account.subscription_started_at === "string") &&
    (account.next_billing_at === null || typeof account.next_billing_at === "string") &&
    typeof account.lifetime === "boolean" &&
    typeof account.admin === "boolean"
  );
}

export type AcceptedResponse = {
  status: "accepted";
};

export type VerifiedResponse = {
  status: "verified";
};

export type PasswordResetResponse = {
  status: "reset";
};

export type LoginResponse = {
  token: string;
  expires_at: string;
};

export type FinancialAccount = {
  id: string;
  display_name: string;
  institution: string | null;
  currency: string;
  is_archived: boolean;
  transaction_count: number;
  created_at: string;
  updated_at: string;
};

export type CategoryKind = "Expense" | "Income" | "Transfer" | "Excluded" | "Uncategorised";

export type UserCategoryKind = Exclude<CategoryKind, "Uncategorised">;

export type Category = {
  id: string;
  display_name: string;
  kind: CategoryKind;
  is_system: boolean;
  is_default: boolean;
  is_archived: boolean;
  transaction_count: number;
  created_at: string;
  updated_at: string;
};

export type MerchantTag = {
  id: string;
  display_name: string;
  is_archived: boolean;
  transaction_count: number;
  created_at: string;
  updated_at: string;
};

export type MerchantAlias = {
  id: string;
  display_alias: string;
  merchant_tag_id: string;
  tag_display_name: string;
  category_id: string | null;
  category_display_name: string | null;
  created_at: string;
  updated_at: string;
};

export type MerchantAliasInput = {
  display_alias: string;
  merchant_tag_id: string;
  category_id: string | null;
};

export type SuggestionExclusion = {
  id: string;
  keyword: string;
  created_at: string;
  updated_at: string;
};

export type SuggestionExclusionInput = {
  keyword: string;
};

export type CategoryBudgetImpact = {
  category: Category;
  planned_amount: string | null;
  confirmation: string;
};

export type BudgetCategoryPlan = {
  category_id: string;
  display_name: string;
  is_archived: boolean;
  planned_amount: string | null;
  suggested_amount: string | null;
};

export type BudgetSnapshot = {
  currency: "ZAR";
  revision: string;
  suggestion_covered_months: string;
  categories: BudgetCategoryPlan[];
};

export type BudgetFlow = {
  count: string;
  money_out: string;
  money_in: string;
  net_spending: string;
};

export type BudgetPeriod = {
  mode: "salary_cycle" | "calendar" | "custom";
  preset: string | null;
  matched_period_label: string;
  start_date: string;
  end_date: string;
  is_partial: boolean;
  is_open_salary_cycle: boolean;
  is_future: boolean;
  extends_beyond_today: boolean;
  cycle_start_id: string | null;
};

export type BudgetPlannedRow = {
  category_id: string;
  planned_amount: string;
  actual: BudgetFlow;
  suggestions: BudgetFlow;
  difference: string;
  actual_filter: ReportFilterDescriptor;
  suggestion_filter: ReportFilterDescriptor;
};

export type BudgetPlannedTotal = {
  planned_amount: string;
  actual: BudgetFlow;
  difference: string;
};

export type BudgetUnplannedRow = {
  category_id: string;
  actual: BudgetFlow;
  suggestions: BudgetFlow;
  actual_filter: ReportFilterDescriptor;
  suggestion_filter: ReportFilterDescriptor;
};

export type BudgetUnplannedTotal = {
  actual: BudgetFlow;
  suggestions: BudgetFlow;
};

export type BudgetUncategorised = {
  recorded: BudgetFlow;
  filter: ReportFilterDescriptor | null;
};

export type BudgetComparison = {
  period: BudgetPeriod;
  scope: "all_accounts";
  coverage: ReportCoverage;
  imported_row_count: string;
  visible_row_count: string;
  included_row_count: string;
  planned_rows: BudgetPlannedRow[];
  planned_total: BudgetPlannedTotal;
  unplanned_expense_rows: BudgetUnplannedRow[];
  unplanned_expense_total: BudgetUnplannedTotal;
  uncategorised: BudgetUncategorised;
};

export type BudgetReportResponse = {
  status: "ready" | "unsupported_period";
  plan: BudgetSnapshot;
  as_of: string;
  today: string;
  time_zone: string;
  rejection_reason: "multi_month" | "custom_not_single_period" | null;
  comparison: BudgetComparison | null;
};

export type BudgetQuery = {
  period?: ReportPeriodInput;
  coverage_page?: number;
};

export type BudgetRequestErrorKind =
  | "invalid_request"
  | "not_found"
  | "request_too_large"
  | "unauthorized"
  | "rate_limited"
  | "budget_version_conflict"
  | "budget_category_ineligible"
  | "budget_busy"
  | "unavailable"
  | "unknown_outcome";

export type BudgetRequestResult<T> =
  { ok: true; value: T } | { ok: false; kind: BudgetRequestErrorKind };

export type CategoryMutationResult = Category & {
  removed_planned_amount: string | null;
};

export type DeleteCategoryResult = {
  deleted: boolean;
  reassigned_transaction_count: number;
  uncategorised_category_id: string;
  removed_planned_amount: string | null;
};

export type CategoryGroup = {
  id: string;
  display_name: string;
};

export type CategoryGroupCategory = {
  id: string;
  display_name: string;
  is_archived: boolean;
  group_id: string | null;
};

export type SuggestedCategoryGroup = {
  display_name: string;
  already_exists: boolean;
  categories: string[];
};

export type CategoryGroupSnapshot = {
  revision: string;
  groups: CategoryGroup[];
  categories: CategoryGroupCategory[];
  suggested_groups: SuggestedCategoryGroup[];
};

export type DeleteMerchantTagResult = {
  deleted: boolean;
  unassigned_transaction_count: number;
};

export type FinanceRequestErrorKind =
  | "invalid_request"
  | "unauthorized"
  | "duplicate_name"
  | "system_category_immutable"
  | "kind_change_confirmation_required"
  | "not_found"
  | "rate_limited"
  | "request_too_large"
  | "budget_version_conflict"
  | "budget_category_ineligible"
  | "budget_impact_confirmation_required"
  | "budget_impact_changed"
  | "budget_busy"
  | "category_group_version_conflict"
  | "duplicate_group_name"
  | "category_group_category_ineligible"
  | "category_group_busy"
  | "unknown_outcome"
  | "unavailable";

export type FinanceRequestResult<T> =
  { ok: true; value: T } | { ok: false; kind: FinanceRequestErrorKind };

export type FinancialAccountInput = {
  display_name: string;
  institution?: string | null;
};

export type CategoryInput = {
  display_name: string;
  kind: UserCategoryKind;
};

export type CategoryUpdateInput = CategoryInput & {
  confirm_kind_change?: boolean;
};

export type AccountRequestErrorKind =
  "invalid_request" | "invalid_token" | "invalid_credentials" | "rate_limited" | "unavailable";

type NonLoginAccountRequestErrorKind = Exclude<AccountRequestErrorKind, "invalid_credentials">;

export type AccountRequestResult<T> =
  | { ok: true; value: T }
  | {
      ok: false;
      kind: T extends LoginResponse ? AccountRequestErrorKind : NonLoginAccountRequestErrorKind;
    };

function requiredEnvironment(name: string): string {
  const value = process.env[name];
  if (!value) {
    throw new Error(`missing server environment: ${name}`);
  }
  return value;
}

function backendUrl(): string {
  return requiredEnvironment("ARGUS_BACKEND_URL").replace(/\/+$/, "");
}

async function readJson<T>(response: Response): Promise<T> {
  if (!response.ok) {
    throw new Error("backend request failed");
  }
  return (await response.json()) as T;
}

async function classifyAccountFailure(response: Response): Promise<AccountRequestErrorKind> {
  if (response.status === 429) {
    return "rate_limited";
  }

  if (response.status !== 400 && response.status !== 401) {
    return "unavailable";
  }

  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "error" in body) {
      const error = (body as { error?: unknown }).error;
      if (response.status === 401 && error === "invalid_credentials") {
        return "invalid_credentials";
      }
      if (response.status === 400 && (error === "invalid_request" || error === "invalid_token")) {
        return error;
      }
    }
  } catch {
    // An unparseable failure body is intentionally indistinguishable from an unavailable backend.
  }

  return "unavailable";
}

async function accountRequest<T>(
  operation: string,
  path: string,
  body: Record<string, string>,
  successStatus?: number,
): Promise<AccountRequestResult<T>> {
  return observeCall(operation, async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}${path}`, {
        method: "POST",
        headers: trustedHeaders(),
        body: JSON.stringify(body),
        cache: "no-store",
      });

      if (successStatus !== undefined ? response.status !== successStatus : !response.ok) {
        return {
          ok: false,
          kind: await classifyAccountFailure(response),
        } as AccountRequestResult<T>;
      }

      return { ok: true, value: (await response.json()) as T };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

function trustedHeaders(): Record<string, string> {
  return {
    "Content-Type": "application/json",
    [REQUEST_ID_HEADER]: newRequestId(),
    [APPLICATION_SECRET_HEADER]: requiredEnvironment("ARGUS_API_SECRET"),
    [FRONTEND_ORIGIN_HEADER]: requiredEnvironment("ARGUS_FRONTEND_URL"),
  };
}

export async function getBackendHealth(): Promise<BackendHealth> {
  const response = await fetch(`${backendUrl()}/health`, {
    method: "GET",
    headers: { [REQUEST_ID_HEADER]: newRequestId() },
    cache: "no-store",
  });
  return readJson<BackendHealth>(response);
}

export type OperationalRead =
  { status: 200; snapshot: Snapshot } | { status: 400 | 401 | 403 | 503 };

// Polls are intentionally outside the observed customer-call family.
export async function getOperationalHealth(
  sessionToken: string,
  query: URLSearchParams,
): Promise<OperationalRead> {
  if (!sessionToken) return { status: 401 };
  try {
    const deployment = requiredEnvironment("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT");
    if (process.env.ARGUS_OPERATIONAL_HEALTH_ENABLED?.toLowerCase() !== "true")
      return { status: 503 };
    const response = await fetch(`${backendUrl()}/v1/admin/operational-health?${query}`, {
      method: "GET",
      headers: { ...trustedHeaders(), [SESSION_HEADER]: sessionToken },
      cache: "no-store",
      redirect: "error",
      signal: AbortSignal.timeout(5000),
    });
    if (response.status === 400 || response.status === 401 || response.status === 403) {
      return { status: response.status };
    }
    if (response.status === 200) {
      const snapshot: unknown = await response.json();
      if (
        isSnapshot(snapshot) &&
        snapshot.deployment === deployment &&
        snapshot.window === (query.get("window") ?? "1h")
      ) {
        return { status: 200, snapshot };
      }
    }
  } catch {
    // Configuration, transport and invalid responses all fail closed.
  }
  return { status: 503 };
}

export async function getCurrentAccount(sessionToken: string): Promise<CurrentAccount> {
  if (!sessionToken) {
    throw new Error("session token is required");
  }

  return observeCall("account.current", async (fetch) => {
    let response: Response;
    try {
      response = await fetch(`${backendUrl()}/v1/me`, {
        method: "GET",
        headers: {
          [REQUEST_ID_HEADER]: newRequestId(),
          [APPLICATION_SECRET_HEADER]: requiredEnvironment("ARGUS_API_SECRET"),
          [SESSION_HEADER]: sessionToken,
          [FRONTEND_ORIGIN_HEADER]: requiredEnvironment("ARGUS_FRONTEND_URL"),
        },
        cache: "no-store",
      });
    } catch {
      throw new AccountReadError("unavailable");
    }

    if (response.status === 401) {
      let confirmedDenial = false;
      try {
        const body: unknown = await response.json();
        confirmedDenial =
          typeof body === "object" &&
          body !== null &&
          "error" in body &&
          body.error === "unauthorized";
      } catch {
        // An unreadable denial does not establish which response the backend sent.
      }
      throw new AccountReadError(confirmedDenial ? "unauthorized" : "unavailable");
    }
    if (response.status !== 200) {
      throw new AccountReadError(response.status === 429 ? "rate_limited" : "unavailable");
    }

    try {
      const body: unknown = await response.json();
      if (isCurrentAccount(body)) {
        markCustomer(body.id);
        return body;
      }
    } catch {
      // A malformed success response does not establish account authority.
    }
    throw new AccountReadError("unavailable");
  });
}

export async function registerAccount(
  email: string,
): Promise<AccountRequestResult<AcceptedResponse>> {
  return accountRequest<AcceptedResponse>("account.register", "/v1/register", { email });
}

export async function verifyEmail(
  token: string,
  password: string,
): Promise<AccountRequestResult<VerifiedResponse>> {
  return accountRequest<VerifiedResponse>("account.verify", "/v1/verify", { token, password });
}

export async function resendVerification(
  email: string,
): Promise<AccountRequestResult<AcceptedResponse>> {
  return accountRequest<AcceptedResponse>(
    "account.resend_verification",
    "/v1/verification/resend",
    { email },
  );
}

export async function requestPasswordReset(
  email: string,
): Promise<AccountRequestResult<AcceptedResponse>> {
  return accountRequest<AcceptedResponse>(
    "account.request_password_reset",
    "/v1/password/reset/request",
    { email },
  );
}

export async function resetPassword(
  token: string,
  password: string,
): Promise<AccountRequestResult<PasswordResetResponse>> {
  return accountRequest<PasswordResetResponse>(
    "account.reset_password",
    "/v1/password/reset",
    { token, password },
    200,
  );
}

export async function loginAccount(
  email: string,
  password: string,
): Promise<AccountRequestResult<LoginResponse>> {
  return accountRequest<LoginResponse>("account.login", "/v1/login", { email, password }, 200);
}

export async function logoutSession(sessionToken: string): Promise<AccountRequestResult<null>> {
  if (!sessionToken) {
    throw new Error("session token is required");
  }

  return observeCall("account.logout", async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}/v1/logout`, {
        method: "POST",
        headers: {
          ...trustedHeaders(),
          [SESSION_HEADER]: sessionToken,
        },
        cache: "no-store",
      });
      if (response.status === 204) {
        return { ok: true, value: null };
      }
      return { ok: false, kind: "unavailable" };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

// --- Finance workspace -----------------------------------------------------

function financeHeaders(sessionToken: string, hasBody: boolean): Record<string, string> {
  const headers: Record<string, string> = {
    [REQUEST_ID_HEADER]: newRequestId(),
    [APPLICATION_SECRET_HEADER]: requiredEnvironment("ARGUS_API_SECRET"),
    [SESSION_HEADER]: sessionToken,
    [FRONTEND_ORIGIN_HEADER]: requiredEnvironment("ARGUS_FRONTEND_URL"),
  };
  if (hasBody) {
    headers["Content-Type"] = "application/json";
  }
  return headers;
}

async function classifyFinanceFailure(response: Response): Promise<FinanceRequestErrorKind> {
  if (response.status === 401) {
    try {
      const body: unknown = await response.json();
      if (isRecord(body) && body.error === "unauthorized") {
        return "unauthorized";
      }
    } catch {
      // An unreadable 401 cannot be proven to be this product's authority denial.
    }
    return "unavailable";
  }
  if (response.status === 429) {
    return "rate_limited";
  }
  if (response.status === 413) {
    return "request_too_large";
  }
  if (response.status === 404) {
    return "not_found";
  }

  if (response.status !== 400 && response.status !== 409) {
    return "unavailable";
  }

  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "error" in body) {
      const error = (body as { error?: unknown }).error;
      if (response.status === 409) {
        if (error === "duplicate_name") {
          return "duplicate_name";
        }
        if (error === "budget_version_conflict") {
          return "budget_version_conflict";
        }
        if (error === "budget_category_ineligible") {
          return "budget_category_ineligible";
        }
        if (error === "budget_impact_confirmation_required") {
          return "budget_impact_confirmation_required";
        }
        if (error === "budget_impact_changed") {
          return "budget_impact_changed";
        }
        if (error === "budget_busy") {
          return "budget_busy";
        }
        if (error === "category_group_version_conflict") {
          return "category_group_version_conflict";
        }
        if (error === "duplicate_group_name") {
          return "duplicate_group_name";
        }
        if (error === "category_group_category_ineligible") {
          return "category_group_category_ineligible";
        }
        if (error === "category_group_busy") {
          return "category_group_busy";
        }
      }
      if (response.status === 400) {
        if (error === "invalid_request") {
          return "invalid_request";
        }
        if (error === "system_category_immutable") {
          return "system_category_immutable";
        }
        if (error === "kind_change_confirmation_required") {
          return "kind_change_confirmation_required";
        }
      }
    }
  } catch {
    // An unparseable failure body is indistinguishable from an unavailable backend.
  }

  return "unavailable";
}

async function financeRequest<T>(
  operation: string,
  sessionToken: string,
  method: "GET" | "POST" | "PATCH" | "DELETE",
  path: string,
  body?: Record<string, unknown>,
  budgetImpact?: string | null,
  validate?: (value: unknown) => value is T,
): Promise<FinanceRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unavailable" };
  }

  const write = method !== "GET";
  return observeCall(operation, async (fetch) => {
    try {
      const headers = financeHeaders(sessionToken, body !== undefined);
      if (budgetImpact) {
        headers[BUDGET_IMPACT_HEADER] = budgetImpact;
      }

      const init: RequestInit = {
        method,
        headers,
        cache: "no-store",
      };
      if (body !== undefined) {
        init.body = JSON.stringify(body);
      }

      const response = await fetch(`${backendUrl()}${path}`, init);
      if (!response.ok) {
        const kind = await classifyFinanceFailure(response);
        return {
          ok: false,
          kind: write && kind === "unavailable" ? "unknown_outcome" : kind,
        };
      }

      let value: unknown;
      try {
        value = await response.json();
      } catch {
        return { ok: false, kind: write ? "unknown_outcome" : "unavailable" };
      }
      if (validate && !validate(value)) {
        return { ok: false, kind: write ? "unknown_outcome" : "unavailable" };
      }
      return { ok: true, value: value as T };
    } catch {
      return { ok: false, kind: write ? "unknown_outcome" : "unavailable" };
    }
  });
}

function isCategory(value: unknown): value is Category {
  if (!isRecord(value)) {
    return false;
  }
  return (
    typeof value.id === "string" &&
    value.id.length > 0 &&
    typeof value.display_name === "string" &&
    (value.kind === "Expense" ||
      value.kind === "Income" ||
      value.kind === "Transfer" ||
      value.kind === "Excluded" ||
      value.kind === "Uncategorised") &&
    typeof value.is_system === "boolean" &&
    typeof value.is_default === "boolean" &&
    typeof value.is_archived === "boolean" &&
    Number.isInteger(value.transaction_count)
  );
}

function isCategoryMutationResult(value: unknown): value is CategoryMutationResult {
  return (
    isCategory(value) &&
    "removed_planned_amount" in value &&
    (value.removed_planned_amount === null ||
      (typeof value.removed_planned_amount === "string" &&
        /^\d+\.\d{2}$/.test(value.removed_planned_amount)))
  );
}

function isDeleteCategoryResult(value: unknown): value is DeleteCategoryResult {
  if (!isRecord(value)) {
    return false;
  }
  return (
    typeof value.deleted === "boolean" &&
    Number.isInteger(value.reassigned_transaction_count) &&
    typeof value.uncategorised_category_id === "string" &&
    value.uncategorised_category_id.length > 0 &&
    (value.removed_planned_amount === null ||
      (typeof value.removed_planned_amount === "string" &&
        /^\d+\.\d{2}$/.test(value.removed_planned_amount)))
  );
}

function isCategoryBudgetImpact(value: unknown): value is CategoryBudgetImpact {
  if (!isRecord(value)) {
    return false;
  }
  return (
    isCategory(value.category) &&
    (value.planned_amount === null ||
      (typeof value.planned_amount === "string" && /^\d+\.\d{2}$/.test(value.planned_amount))) &&
    typeof value.confirmation === "string" &&
    value.confirmation.length > 0
  );
}

export async function listFinancialAccounts(
  sessionToken: string,
): Promise<FinanceRequestResult<{ accounts: FinancialAccount[] }>> {
  return financeRequest<{ accounts: FinancialAccount[] }>(
    "accounts.list",
    sessionToken,
    "GET",
    "/v1/finance/accounts",
  );
}

export async function createFinancialAccount(
  sessionToken: string,
  input: FinancialAccountInput,
): Promise<FinanceRequestResult<FinancialAccount>> {
  const body: Record<string, unknown> = { display_name: input.display_name };
  if ("institution" in input) {
    body.institution = input.institution;
  }
  return financeRequest<FinancialAccount>(
    "accounts.create",
    sessionToken,
    "POST",
    "/v1/finance/accounts",
    body,
  );
}

export async function updateFinancialAccount(
  sessionToken: string,
  id: string,
  input: FinancialAccountInput,
): Promise<FinanceRequestResult<FinancialAccount>> {
  const body: Record<string, unknown> = { display_name: input.display_name };
  if ("institution" in input) {
    body.institution = input.institution;
  }
  return financeRequest<FinancialAccount>(
    "accounts.update",
    sessionToken,
    "PATCH",
    `/v1/finance/accounts/${encodeURIComponent(id)}`,
    body,
  );
}

export async function archiveFinancialAccount(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<FinancialAccount>> {
  return financeRequest<FinancialAccount>(
    "accounts.archive",
    sessionToken,
    "POST",
    `/v1/finance/accounts/${encodeURIComponent(id)}/archive`,
  );
}

export async function restoreFinancialAccount(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<FinancialAccount>> {
  return financeRequest<FinancialAccount>(
    "accounts.restore",
    sessionToken,
    "POST",
    `/v1/finance/accounts/${encodeURIComponent(id)}/restore`,
  );
}

export async function listCategories(
  sessionToken: string,
): Promise<FinanceRequestResult<{ categories: Category[] }>> {
  return financeRequest<{ categories: Category[] }>(
    "categories.list",
    sessionToken,
    "GET",
    "/v1/finance/categories",
    undefined,
    undefined,
    (value): value is { categories: Category[] } =>
      isRecord(value) && Array.isArray(value.categories) && value.categories.every(isCategory),
  );
}

export async function createCategory(
  sessionToken: string,
  input: CategoryInput,
): Promise<FinanceRequestResult<Category>> {
  return financeRequest<Category>(
    "categories.create",
    sessionToken,
    "POST",
    "/v1/finance/categories",
    { display_name: input.display_name, kind: input.kind },
    undefined,
    isCategory,
  );
}

export async function getCategoryBudgetImpact(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<CategoryBudgetImpact>> {
  return financeRequest<CategoryBudgetImpact>(
    "budgets.category_impact",
    sessionToken,
    "GET",
    `/v1/finance/categories/${encodeURIComponent(id)}/budget-impact`,
    undefined,
    undefined,
    isCategoryBudgetImpact,
  );
}

export async function updateCategory(
  sessionToken: string,
  id: string,
  input: CategoryUpdateInput,
  budgetImpact?: string | null,
): Promise<FinanceRequestResult<CategoryMutationResult>> {
  const body: Record<string, unknown> = {
    display_name: input.display_name,
    kind: input.kind,
  };
  if (input.confirm_kind_change !== undefined) {
    body.confirm_kind_change = input.confirm_kind_change;
  }
  return financeRequest<CategoryMutationResult>(
    "categories.update",
    sessionToken,
    "PATCH",
    `/v1/finance/categories/${encodeURIComponent(id)}`,
    body,
    budgetImpact,
    isCategoryMutationResult,
  );
}

export async function archiveCategory(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<Category>> {
  return financeRequest<Category>(
    "categories.archive",
    sessionToken,
    "POST",
    `/v1/finance/categories/${encodeURIComponent(id)}/archive`,
    undefined,
    undefined,
    isCategory,
  );
}

export async function restoreCategory(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<Category>> {
  return financeRequest<Category>(
    "categories.restore",
    sessionToken,
    "POST",
    `/v1/finance/categories/${encodeURIComponent(id)}/restore`,
    undefined,
    undefined,
    isCategory,
  );
}

export async function deleteCategory(
  sessionToken: string,
  id: string,
  budgetImpact?: string | null,
): Promise<FinanceRequestResult<DeleteCategoryResult>> {
  return financeRequest<DeleteCategoryResult>(
    "categories.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/categories/${encodeURIComponent(id)}`,
    undefined,
    budgetImpact,
    isDeleteCategoryResult,
  );
}

// --- Expense category groups ----------------------------------------------

export async function listCategoryGroups(
  sessionToken: string,
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.list",
    sessionToken,
    "GET",
    "/v1/finance/category-groups",
    undefined,
    undefined,
    isCategoryGroupSnapshot,
  );
}

export async function createCategoryGroup(
  sessionToken: string,
  input: { display_name: string; expected_revision: string },
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.create",
    sessionToken,
    "POST",
    "/v1/finance/category-groups",
    { display_name: input.display_name, expected_revision: input.expected_revision },
    undefined,
    isCategoryGroupSnapshot,
  );
}

export async function renameCategoryGroup(
  sessionToken: string,
  id: string,
  input: { display_name: string; expected_revision: string },
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.rename",
    sessionToken,
    "PATCH",
    `/v1/finance/category-groups/${encodeURIComponent(id)}`,
    { display_name: input.display_name, expected_revision: input.expected_revision },
    undefined,
    isCategoryGroupSnapshot,
  );
}

export async function deleteCategoryGroup(
  sessionToken: string,
  id: string,
  expectedRevision: string,
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/category-groups/${encodeURIComponent(id)}`,
    { expected_revision: expectedRevision },
    undefined,
    isCategoryGroupSnapshot,
  );
}

export async function setCategoryGroupMembership(
  sessionToken: string,
  categoryId: string,
  input: { group_id: string | null; expected_revision: string },
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.set_membership",
    sessionToken,
    "PATCH",
    `/v1/finance/category-groups/memberships/${encodeURIComponent(categoryId)}`,
    { group_id: input.group_id, expected_revision: input.expected_revision },
    undefined,
    isCategoryGroupSnapshot,
  );
}

export async function applySuggestedCategoryGroup(
  sessionToken: string,
  input: { display_name: string; expected_revision: string },
): Promise<FinanceRequestResult<CategoryGroupSnapshot>> {
  return financeRequest<CategoryGroupSnapshot>(
    "category_groups.apply_suggested",
    sessionToken,
    "POST",
    "/v1/finance/category-groups/suggested",
    { display_name: input.display_name, expected_revision: input.expected_revision },
    undefined,
    isCategoryGroupSnapshot,
  );
}

function isCategoryGroup(value: unknown): value is CategoryGroup {
  return (
    isRecord(value) &&
    isCanonicalUuid(value.id) &&
    typeof value.display_name === "string" &&
    value.display_name.length > 0
  );
}

function isCategoryGroupCategory(value: unknown): value is CategoryGroupCategory {
  return (
    isRecord(value) &&
    isCanonicalUuid(value.id) &&
    typeof value.display_name === "string" &&
    value.display_name.length > 0 &&
    typeof value.is_archived === "boolean" &&
    (value.group_id === null || isCanonicalUuid(value.group_id))
  );
}

function isSuggestedCategoryGroup(value: unknown): value is SuggestedCategoryGroup {
  return (
    isRecord(value) &&
    typeof value.display_name === "string" &&
    value.display_name.length > 0 &&
    typeof value.already_exists === "boolean" &&
    Array.isArray(value.categories) &&
    value.categories.every((category) => typeof category === "string" && category.length > 0)
  );
}

function isCanonicalRevision(value: unknown): value is string {
  return (
    typeof value === "string" &&
    /^(0|[1-9][0-9]{0,18})$/.test(value) &&
    BigInt(value) <= MAX_SIGNED_BIGINT
  );
}

/**
 * A successful response is only accepted when it is a complete, self-consistent
 * owned snapshot: a canonical revision, unique ids, and no membership pointing
 * at a group the snapshot did not return. Name normalisation and uniqueness are
 * the server's authority; the client must not reinterpret accepted names.
 */
function isCategoryGroupSnapshot(value: unknown): value is CategoryGroupSnapshot {
  if (!isRecord(value)) {
    return false;
  }
  if (
    !isCanonicalRevision(value.revision) ||
    !Array.isArray(value.groups) ||
    !Array.isArray(value.categories) ||
    !Array.isArray(value.suggested_groups)
  ) {
    return false;
  }
  if (
    !value.groups.every(isCategoryGroup) ||
    !value.categories.every(isCategoryGroupCategory) ||
    !value.suggested_groups.every(isSuggestedCategoryGroup)
  ) {
    return false;
  }

  const groupIds = new Set<string>();
  for (const group of value.groups) {
    if (groupIds.has(group.id)) {
      return false;
    }
    groupIds.add(group.id);
  }

  const categoryIds = new Set<string>();
  for (const category of value.categories) {
    if (categoryIds.has(category.id)) {
      return false;
    }
    if (category.group_id !== null && !groupIds.has(category.group_id)) {
      return false;
    }
    categoryIds.add(category.id);
  }

  return true;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

const MAX_SIGNED_BIGINT = BigInt("9223372036854775807");

function isBudgetFlow(value: unknown): value is BudgetFlow {
  if (!isRecord(value)) {
    return false;
  }
  return (
    isCountString(value.count) &&
    isDerivedAmountString(value.money_out) &&
    !(value.money_out as string).startsWith("-") &&
    isDerivedAmountString(value.money_in) &&
    !(value.money_in as string).startsWith("-") &&
    isDerivedAmountString(value.net_spending)
  );
}

function isBudgetCoverage(value: unknown): value is ReportCoverage {
  if (!isRecord(value) || !isRecord(value.gaps)) {
    return false;
  }
  const gaps = value.gaps;
  return (
    Number.isInteger(value.total_days) &&
    (value.total_days as number) >= 0 &&
    Number.isInteger(value.covered_days) &&
    (value.covered_days as number) >= 0 &&
    (value.covered_percentage === null || typeof value.covered_percentage === "string") &&
    typeof value.partial === "boolean" &&
    Array.isArray(gaps.items) &&
    gaps.items.every(
      (gap) =>
        isRecord(gap) &&
        isCanonicalDate(gap.start_date) &&
        isCanonicalDate(gap.end_date) &&
        (gap.start_date as string) <= (gap.end_date as string) &&
        Number.isInteger(gap.days) &&
        (gap.days as number) >= 0,
    ) &&
    Number.isInteger(gaps.page) &&
    Number.isInteger(gaps.page_size) &&
    typeof gaps.has_more === "boolean" &&
    (gaps.next_page === null || Number.isInteger(gaps.next_page)) &&
    Number.isInteger(gaps.gap_days)
  );
}

type DescriptorExpectation = {
  categoryId?: string;
  confirmed?: boolean | null;
  kind?: "Expense" | "Uncategorised";
  start?: string;
  end?: string;
};

function isBudgetDescriptor(
  value: unknown,
  expected: DescriptorExpectation = {},
): value is ReportFilterDescriptor {
  if (!isRecord(value)) {
    return false;
  }
  return (
    isCanonicalDate(value.start_date) &&
    isCanonicalDate(value.end_date) &&
    (value.start_date as string) <= (value.end_date as string) &&
    (expected.start === undefined || value.start_date === expected.start) &&
    (expected.end === undefined || value.end_date === expected.end) &&
    value.financial_account_id === null &&
    (value.financial_account_ids === undefined || value.financial_account_ids === null) &&
    isCanonicalUuid(value.category_id) &&
    (expected.categoryId === undefined || value.category_id === expected.categoryId) &&
    value.merchant_tag === null &&
    (value.category_kind === "Expense" || value.category_kind === "Uncategorised") &&
    (expected.kind === undefined || value.category_kind === expected.kind) &&
    value.direction === null &&
    value.visibility === "visible" &&
    value.calculation_scope === "included" &&
    value.excluded_category_ids === null &&
    (value.category_confirmed === null || typeof value.category_confirmed === "boolean") &&
    (expected.confirmed === undefined || value.category_confirmed === expected.confirmed)
  );
}

/** Stored plan amounts are bounded by the 16-whole-digit input rule. */
function isInputAmountString(value: unknown): value is string {
  return (
    typeof value === "string" && /^-?(?:0|[1-9]\d{0,15})\.\d{2}$/.test(value) && value !== "-0.00"
  );
}

/** Derived totals widen beyond the per-input bound but stay exact cents. */
function isDerivedAmountString(value: unknown): value is string {
  return (
    typeof value === "string" && /^-?(?:0|[1-9]\d{0,25})\.\d{2}$/.test(value) && value !== "-0.00"
  );
}

function isCanonicalDate(value: unknown): value is string {
  if (typeof value !== "string") {
    return false;
  }
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value);
  if (!match) {
    return false;
  }
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const date = new Date(Date.UTC(year, month - 1, day));
  return (
    date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day
  );
}

function isCanonicalUuid(value: unknown): value is string {
  return (
    typeof value === "string" &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(value)
  );
}

function isCountString(value: unknown): value is string {
  return (
    typeof value === "string" &&
    /^(0|[1-9]\d{0,18})$/.test(value) &&
    BigInt(value) <= MAX_SIGNED_BIGINT
  );
}

function isRevisionString(value: unknown): value is string {
  return isCountString(value);
}

function isBudgetSnapshot(value: unknown): value is BudgetSnapshot {
  if (!isRecord(value)) {
    return false;
  }
  if (
    value.currency !== "ZAR" ||
    !isRevisionString(value.revision) ||
    !isCountString(value.suggestion_covered_months) ||
    BigInt(value.suggestion_covered_months) > BigInt(12)
  ) {
    return false;
  }
  if (!Array.isArray(value.categories)) {
    return false;
  }
  return value.categories.every(
    (row) =>
      isRecord(row) &&
      isCanonicalUuid(row.category_id) &&
      typeof row.display_name === "string" &&
      typeof row.is_archived === "boolean" &&
      (row.planned_amount === null || isInputAmountString(row.planned_amount)) &&
      (row.suggested_amount === null || isDerivedAmountString(row.suggested_amount)),
  );
}

function isBudgetPeriod(value: unknown): value is BudgetPeriod {
  if (!isRecord(value)) {
    return false;
  }
  return (
    (value.mode === "salary_cycle" || value.mode === "calendar" || value.mode === "custom") &&
    (value.preset === null ||
      value.preset === "month_to_date" ||
      value.preset === "previous_month" ||
      value.preset === "last_three_months" ||
      value.preset === "last_six_months" ||
      value.preset === "last_twelve_months" ||
      value.preset === "month") &&
    typeof value.matched_period_label === "string" &&
    value.matched_period_label.length > 0 &&
    isCanonicalDate(value.start_date) &&
    isCanonicalDate(value.end_date) &&
    (value.start_date as string) <= (value.end_date as string) &&
    typeof value.is_partial === "boolean" &&
    typeof value.is_open_salary_cycle === "boolean" &&
    typeof value.is_future === "boolean" &&
    typeof value.extends_beyond_today === "boolean" &&
    (value.cycle_start_id === null || isCanonicalUuid(value.cycle_start_id))
  );
}

function isBudgetComparison(value: unknown): value is BudgetComparison {
  if (!isRecord(value)) {
    return false;
  }
  if (
    !isBudgetPeriod(value.period) ||
    value.scope !== "all_accounts" ||
    !isBudgetCoverage(value.coverage) ||
    !Array.isArray(value.planned_rows) ||
    !Array.isArray(value.unplanned_expense_rows) ||
    !isCountString(value.imported_row_count) ||
    !isCountString(value.visible_row_count) ||
    !isCountString(value.included_row_count) ||
    !isRecord(value.planned_total) ||
    !isRecord(value.unplanned_expense_total) ||
    !isRecord(value.uncategorised)
  ) {
    return false;
  }
  const start = value.period.start_date as string;
  const end = value.period.end_date as string;
  const plannedTotal = value.planned_total;
  if (
    !isDerivedAmountString(plannedTotal.planned_amount) ||
    !isBudgetFlow(plannedTotal.actual) ||
    !isDerivedAmountString(plannedTotal.difference)
  ) {
    return false;
  }
  const unplannedTotal = value.unplanned_expense_total;
  if (!isBudgetFlow(unplannedTotal.actual) || !isBudgetFlow(unplannedTotal.suggestions)) {
    return false;
  }
  const uncategorised = value.uncategorised;
  if (
    !isBudgetFlow(uncategorised.recorded) ||
    (uncategorised.filter !== null &&
      !isBudgetDescriptor(uncategorised.filter, {
        confirmed: null,
        kind: "Uncategorised",
        start,
        end,
      }))
  ) {
    return false;
  }
  return (
    value.planned_rows.every(
      (row) =>
        isRecord(row) &&
        isCanonicalUuid(row.category_id) &&
        isInputAmountString(row.planned_amount) &&
        isBudgetFlow(row.actual) &&
        isBudgetFlow(row.suggestions) &&
        isDerivedAmountString(row.difference) &&
        isBudgetDescriptor(row.actual_filter, {
          categoryId: row.category_id as string,
          confirmed: true,
          kind: "Expense",
          start,
          end,
        }) &&
        isBudgetDescriptor(row.suggestion_filter, {
          categoryId: row.category_id as string,
          confirmed: false,
          kind: "Expense",
          start,
          end,
        }),
    ) &&
    value.unplanned_expense_rows.every(
      (row) =>
        isRecord(row) &&
        isCanonicalUuid(row.category_id) &&
        isBudgetFlow(row.actual) &&
        isBudgetFlow(row.suggestions) &&
        isBudgetDescriptor(row.actual_filter, {
          categoryId: row.category_id as string,
          confirmed: true,
          kind: "Expense",
          start,
          end,
        }) &&
        isBudgetDescriptor(row.suggestion_filter, {
          categoryId: row.category_id as string,
          confirmed: false,
          kind: "Expense",
          start,
          end,
        }),
    )
  );
}

function isBudgetReportResponse(value: unknown): value is BudgetReportResponse {
  if (!isRecord(value)) {
    return false;
  }
  if (value.status !== "ready" && value.status !== "unsupported_period") {
    return false;
  }
  if (
    !isBudgetSnapshot(value.plan) ||
    typeof value.as_of !== "string" ||
    Number.isNaN(Date.parse(value.as_of)) ||
    !isCanonicalDate(value.today) ||
    value.time_zone !== "Africa/Johannesburg" ||
    !(
      value.rejection_reason === null ||
      value.rejection_reason === "multi_month" ||
      value.rejection_reason === "custom_not_single_period"
    )
  ) {
    return false;
  }
  if (value.status === "ready") {
    return value.rejection_reason === null && isBudgetComparison(value.comparison);
  }
  return value.comparison === null && value.rejection_reason !== null;
}

async function classifyBudgetFailure(
  response: Response,
  write: boolean,
): Promise<BudgetRequestErrorKind> {
  let error: unknown = null;
  try {
    const body: unknown = await response.json();
    if (isRecord(body)) {
      error = body.error;
    }
  } catch {
    // An unreadable failure body cannot establish a safe retry.
  }

  if (response.status === 401 && error === "unauthorized") {
    return "unauthorized";
  }
  if (response.status === 429) {
    return "rate_limited";
  }
  if (response.status === 413) {
    return "request_too_large";
  }
  if (response.status === 404) {
    return "not_found";
  }
  if (response.status === 400 && error === "invalid_request") {
    return "invalid_request";
  }
  if (response.status === 409) {
    if (error === "budget_version_conflict") {
      return "budget_version_conflict";
    }
    if (error === "budget_category_ineligible") {
      return "budget_category_ineligible";
    }
    if (error === "budget_busy") {
      return "budget_busy";
    }
  }

  return write ? "unknown_outcome" : "unavailable";
}

async function budgetReadRequest<T>(
  operation: string,
  sessionToken: string,
  method: "GET" | "POST",
  path: string,
  body: Record<string, unknown> | undefined,
  validate: (value: unknown) => value is T,
): Promise<BudgetRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unauthorized" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}${path}`, {
        method,
        headers: financeHeaders(sessionToken, body !== undefined),
        ...(body === undefined ? {} : { body: JSON.stringify(body) }),
        cache: "no-store",
      });
      if (response.ok) {
        try {
          const value: unknown = await response.json();
          return validate(value) ? { ok: true, value } : { ok: false, kind: "unavailable" };
        } catch {
          return { ok: false, kind: "unavailable" };
        }
      }

      return { ok: false, kind: await classifyBudgetFailure(response, false) };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

async function budgetWriteRequest<T>(
  operation: string,
  sessionToken: string,
  path: string,
  body: Record<string, unknown>,
  validate: (value: unknown) => value is T,
): Promise<BudgetRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unauthorized" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}${path}`, {
        method: "PATCH",
        headers: financeHeaders(sessionToken, true),
        body: JSON.stringify(body),
        cache: "no-store",
      });
      if (response.ok) {
        try {
          const value: unknown = await response.json();
          return validate(value) ? { ok: true, value } : { ok: false, kind: "unknown_outcome" };
        } catch {
          return { ok: false, kind: "unknown_outcome" };
        }
      }

      return { ok: false, kind: await classifyBudgetFailure(response, true) };
    } catch {
      // The request may have reached the backend before the connection failed.
      return { ok: false, kind: "unknown_outcome" };
    }
  });
}

export function getBudgetPlan(sessionToken: string): Promise<BudgetRequestResult<BudgetSnapshot>> {
  return budgetReadRequest<BudgetSnapshot>(
    "budgets.current",
    sessionToken,
    "GET",
    "/v1/finance/budgets",
    undefined,
    isBudgetSnapshot,
  );
}

export function saveBudgetPlan(
  sessionToken: string,
  expectedRevision: string,
  changes: { category_id: string; planned_amount: string | null }[],
): Promise<BudgetRequestResult<BudgetSnapshot>> {
  return budgetWriteRequest<BudgetSnapshot>(
    "budgets.update",
    sessionToken,
    "/v1/finance/budgets",
    { expected_revision: expectedRevision, changes },
    isBudgetSnapshot,
  );
}

export function queryBudget(
  sessionToken: string,
  query: BudgetQuery = {},
): Promise<BudgetRequestResult<BudgetReportResponse>> {
  return budgetReadRequest<BudgetReportResponse>(
    "budgets.query",
    sessionToken,
    "POST",
    "/v1/finance/budgets/query",
    { ...query },
    isBudgetReportResponse,
  );
}

export async function listMerchantTags(
  sessionToken: string,
): Promise<FinanceRequestResult<{ merchant_tags: MerchantTag[] }>> {
  return financeRequest<{ merchant_tags: MerchantTag[] }>(
    "merchant_tags.list",
    sessionToken,
    "GET",
    "/v1/finance/merchant-tags",
  );
}

export async function createMerchantTag(
  sessionToken: string,
  displayName: string,
): Promise<FinanceRequestResult<MerchantTag>> {
  return financeRequest<MerchantTag>(
    "merchant_tags.create",
    sessionToken,
    "POST",
    "/v1/finance/merchant-tags",
    {
      display_name: displayName,
    },
  );
}

export async function updateMerchantTag(
  sessionToken: string,
  id: string,
  displayName: string,
): Promise<FinanceRequestResult<MerchantTag>> {
  return financeRequest<MerchantTag>(
    "merchant_tags.update",
    sessionToken,
    "PATCH",
    `/v1/finance/merchant-tags/${encodeURIComponent(id)}`,
    { display_name: displayName },
  );
}

export async function archiveMerchantTag(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<MerchantTag>> {
  return financeRequest<MerchantTag>(
    "merchant_tags.archive",
    sessionToken,
    "POST",
    `/v1/finance/merchant-tags/${encodeURIComponent(id)}/archive`,
  );
}

export async function restoreMerchantTag(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<MerchantTag>> {
  return financeRequest<MerchantTag>(
    "merchant_tags.restore",
    sessionToken,
    "POST",
    `/v1/finance/merchant-tags/${encodeURIComponent(id)}/restore`,
  );
}

export async function deleteMerchantTag(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<DeleteMerchantTagResult>> {
  return financeRequest<DeleteMerchantTagResult>(
    "merchant_tags.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/merchant-tags/${encodeURIComponent(id)}`,
  );
}

// --- Merchant aliases ------------------------------------------------------

export async function listMerchantAliases(
  sessionToken: string,
): Promise<FinanceRequestResult<{ merchant_aliases: MerchantAlias[] }>> {
  return financeRequest<{ merchant_aliases: MerchantAlias[] }>(
    "aliases.list",
    sessionToken,
    "GET",
    "/v1/finance/merchant-aliases",
  );
}

export async function createMerchantAlias(
  sessionToken: string,
  input: MerchantAliasInput,
): Promise<FinanceRequestResult<MerchantAlias>> {
  return financeRequest<MerchantAlias>(
    "aliases.create",
    sessionToken,
    "POST",
    "/v1/finance/merchant-aliases",
    input,
  );
}

export async function updateMerchantAlias(
  sessionToken: string,
  id: string,
  input: MerchantAliasInput,
): Promise<FinanceRequestResult<MerchantAlias>> {
  return financeRequest<MerchantAlias>(
    "aliases.update",
    sessionToken,
    "PATCH",
    `/v1/finance/merchant-aliases/${encodeURIComponent(id)}`,
    input,
  );
}

export async function deleteMerchantAlias(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<{ deleted: boolean }>> {
  return financeRequest<{ deleted: boolean }>(
    "aliases.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/merchant-aliases/${encodeURIComponent(id)}`,
  );
}

// --- Suggestion keyword exclusions ----------------------------------------

export async function listSuggestionExclusions(sessionToken: string): Promise<
  FinanceRequestResult<{
    suggestion_exclusions: SuggestionExclusion[];
    built_in_keywords: string[];
  }>
> {
  return financeRequest<{
    suggestion_exclusions: SuggestionExclusion[];
    built_in_keywords: string[];
  }>("suggestion_exclusions.list", sessionToken, "GET", "/v1/finance/suggestion-exclusions");
}

export async function createSuggestionExclusion(
  sessionToken: string,
  input: SuggestionExclusionInput,
): Promise<FinanceRequestResult<SuggestionExclusion>> {
  return financeRequest<SuggestionExclusion>(
    "suggestion_exclusions.create",
    sessionToken,
    "POST",
    "/v1/finance/suggestion-exclusions",
    input,
  );
}

export async function updateSuggestionExclusion(
  sessionToken: string,
  id: string,
  input: SuggestionExclusionInput,
): Promise<FinanceRequestResult<SuggestionExclusion>> {
  return financeRequest<SuggestionExclusion>(
    "suggestion_exclusions.update",
    sessionToken,
    "PATCH",
    `/v1/finance/suggestion-exclusions/${encodeURIComponent(id)}`,
    input,
  );
}

export async function deleteSuggestionExclusion(
  sessionToken: string,
  id: string,
): Promise<FinanceRequestResult<{ deleted: boolean }>> {
  return financeRequest<{ deleted: boolean }>(
    "suggestion_exclusions.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/suggestion-exclusions/${encodeURIComponent(id)}`,
  );
}

// --- Transaction workspace -------------------------------------------------

export type TransactionVisibility = "visible" | "hidden" | "all";

export type TransactionFilters = {
  search?: string;
  start_date?: string;
  end_date?: string;
  financial_account_id?: string;
  financial_account_ids?: string[];
  statement_import_id?: string;
  category_id?: string;
  merchant_tag?: string;
  category_confirmed?: boolean;
  category_kind?: CategoryKind;
  direction?: "in" | "out" | "zero";
  visibility?: TransactionVisibility;
  calculation_scope?: "included";
  excluded_category_ids?: string[];
};

export type TransactionQuery = {
  filters?: TransactionFilters;
  page?: number;
  page_size?: number;
  sort_by?: "date" | "amount" | "description";
  sort_direction?: "asc" | "desc";
};

export type TransactionAccountRef = {
  id: string;
  display_name: string;
  institution: string | null;
  is_archived: boolean;
};

export type TransactionCategoryRef = {
  id: string;
  display_name: string;
  kind: CategoryKind;
  is_system: boolean;
  is_archived: boolean;
};

export type TransactionTagRef = {
  id: string;
  display_name: string;
  is_archived: boolean;
};

export type TransactionStatementRef = {
  id: string;
  statement_label: string;
  source_type: string;
  is_hidden: boolean;
};

export type TransactionRow = {
  id: string;
  version: number;
  transaction_date: string;
  description: string;
  amount: string;
  currency: "ZAR";
  direction: "in" | "out" | "zero";
  financial_account: TransactionAccountRef;
  category: TransactionCategoryRef;
  category_confirmed: boolean;
  merchant_tags: TransactionTagRef[];
  statement_import: TransactionStatementRef;
  is_hidden_by_user: boolean;
  effective_hidden: boolean;
  hidden_reason: "none" | "individual" | "statement" | "both";
};

export type TransactionSuggestion = {
  transaction_id: string;
  suggested_tags: TransactionTagRef[];
  suggested_category?: TransactionCategoryRef | null;
  has_more_suggestions: boolean;
  suggested_tag_evidence?: Record<string, SuggestionEvidence>;
  suggested_category_evidence?: SuggestionEvidence | null;
};

export type TransactionPage = {
  transactions: TransactionRow[];
  inventory_count: number;
  matching_visible_count: number;
  matching_hidden_count: number;
  matching_total: number;
  filtered_total: number;
  page: number;
  page_size: number;
  sort_by: string;
  sort_direction: string;
  money_totals: TransactionMoneyTotals;
  suggestions: TransactionSuggestion[];
  transaction_health: TransactionHealth;
};

export type TransactionMoneyDiagnostic = {
  count: number;
  money_in: string;
  money_out: string;
  absolute: string;
};

export type TransactionMoneyTotals = {
  money_in: string;
  money_out: string;
  net: string;
  included_count: number;
  transfers: TransactionMoneyDiagnostic;
  excluded: TransactionMoneyDiagnostic;
};

export type TransactionDetail = {
  transaction: TransactionRow;
  suggested_tags: TransactionTagRef[];
  suggested_category?: TransactionCategoryRef | null;
  has_more_suggestions: boolean;
  source_page: number | null;
  source_row_number: number;
  suggested_tag_evidence?: Record<string, SuggestionEvidence>;
  suggested_category_evidence?: SuggestionEvidence | null;
};

export type TransactionChanges = {
  category_id?: string;
  add_tag_ids?: string[];
  remove_tag_ids?: string[];
  is_hidden_by_user?: boolean;
  confirm_category?: boolean;
};

export type TransactionPatchInput = {
  expected_version: number;
  changes: TransactionChanges;
  confirm?: boolean;
};

export type TransactionSelection =
  | {
      mode: "explicit";
      transactions: { id: string; expected_version: number }[];
    }
  | {
      mode: "all_matching";
      filters: TransactionFilters;
    };

export type TransactionPrepareInput = {
  operation_id: string;
  selection: TransactionSelection;
  changes: TransactionChanges;
};

export type TransactionOperationAction = {
  category: TransactionCategoryRef | null;
  add_tags: TransactionTagRef[];
  remove_tags: TransactionTagRef[];
  is_hidden_by_user: boolean | null;
  confirm_category: boolean | null;
  stale: boolean;
};

export type TransactionOperationStatus = "Prepared" | "Applied" | "Abandoned" | "Expired";

export type TransactionOperation = {
  operation_id: string;
  status: TransactionOperationStatus;
  selection_mode: "explicit" | "all_matching";
  captured_at: string;
  expires_at: string;
  selected_count: number;
  changed_count: number;
  unchanged_count: number;
  confirmation_hash: string | null;
  applied_at: string | null;
  terminal_at: string | null;
  action: TransactionOperationAction | null;
};

export type TransactionPrepareResult = {
  operation: TransactionOperation;
  created: boolean;
};

export type TransactionApplyResult = {
  operation_id: string;
  status: TransactionOperationStatus;
  selected_count: number;
  changed_count: number;
  unchanged_count: number;
  applied_at: string | null;
  replayed: boolean;
};

export type TransactionMutationResult = {
  transaction: TransactionRow;
  selected_count: number;
  changed_count: number;
  unchanged_count: number;
};

export type TransactionErrorKind =
  | "invalid_request"
  | "empty_selection"
  | "category_unavailable"
  | "tag_unavailable"
  | "tag_limit_exceeded"
  | "selection_too_large"
  | "request_too_large"
  | "version_conflict"
  | "selection_stale"
  | "classification_changed"
  | "parent_hidden"
  | "idempotency_conflict"
  | "operation_busy"
  | "operation_expired"
  | "operation_abandoned"
  | "operation_quota"
  | "not_found"
  | "rate_limited"
  | "unauthorized"
  | "unavailable";

export type TransactionErrorDetails = {
  statements?: { id: string; statement_label: string }[];
  stale_count?: number;
  missing_count?: number;
};

export type TransactionRequestResult<T> =
  | { ok: true; value: T }
  | { ok: false; kind: TransactionErrorKind; details?: TransactionErrorDetails };

const TRANSACTION_ERROR_KINDS = new Set<string>([
  "invalid_request",
  "empty_selection",
  "category_unavailable",
  "tag_unavailable",
  "tag_limit_exceeded",
  "selection_too_large",
  "request_too_large",
  "version_conflict",
  "selection_stale",
  "classification_changed",
  "parent_hidden",
  "idempotency_conflict",
  "operation_busy",
  "operation_expired",
  "operation_abandoned",
  "operation_quota",
  "not_found",
  "rate_limited",
]);

async function classifyTransactionFailure(
  response: Response,
): Promise<{ kind: TransactionErrorKind; details?: TransactionErrorDetails }> {
  if (response.status === 401) {
    return { kind: "unauthorized" };
  }
  if (response.status === 429) {
    return { kind: "rate_limited" };
  }
  if (response.status === 404) {
    return { kind: "not_found" };
  }
  if (response.status === 413) {
    return { kind: "request_too_large" };
  }
  if (response.status === 410) {
    try {
      const body: unknown = await response.json();
      const error =
        typeof body === "object" && body !== null && "error" in body
          ? (body as { error?: unknown }).error
          : null;
      if (error === "operation_abandoned" || error === "operation_expired") {
        return { kind: error };
      }
    } catch {
      // An unparseable 410 remains a terminal operation response.
    }
    return { kind: "operation_expired" };
  }

  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "error" in body) {
      const error = (body as { error?: unknown }).error;
      if (typeof error === "string" && TRANSACTION_ERROR_KINDS.has(error)) {
        return {
          kind: error as TransactionErrorKind,
          details: transactionErrorDetails(body),
        };
      }
    }
  } catch {
    // Fall through to unavailable.
  }

  return { kind: "unavailable" };
}

function transactionErrorDetails(body: object): TransactionErrorDetails | undefined {
  const source = body as {
    statements?: unknown;
    stale_count?: unknown;
    missing_count?: unknown;
  };
  const details: TransactionErrorDetails = {};
  if (Array.isArray(source.statements)) {
    details.statements = source.statements
      .filter(
        (value): value is { id: string; statement_label: string } =>
          typeof value === "object" &&
          value !== null &&
          typeof (value as { id?: unknown }).id === "string" &&
          typeof (value as { statement_label?: unknown }).statement_label === "string",
      )
      .slice(0, 5)
      .map((value) => ({ id: value.id, statement_label: value.statement_label }));
  }
  if (typeof source.stale_count === "number") {
    details.stale_count = source.stale_count;
  }
  if (typeof source.missing_count === "number") {
    details.missing_count = source.missing_count;
  }
  return Object.keys(details).length === 0 ? undefined : details;
}

async function transactionRequest<T>(
  operation: string,
  sessionToken: string,
  method: "GET" | "POST" | "PATCH",
  path: string,
  body?: Record<string, unknown>,
): Promise<TransactionRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unavailable" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const init: RequestInit = {
        method,
        headers: financeHeaders(sessionToken, body !== undefined),
        cache: "no-store",
      };
      if (body !== undefined) {
        init.body = JSON.stringify(body);
      }

      const response = await fetch(`${backendUrl()}${path}`, init);
      if (!response.ok) {
        const failure = await classifyTransactionFailure(response);
        return { ok: false, ...failure };
      }
      return { ok: true, value: (await response.json()) as T };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

export async function queryTransactions(
  sessionToken: string,
  query: TransactionQuery,
): Promise<TransactionRequestResult<TransactionPage>> {
  return transactionRequest<TransactionPage>(
    "transactions.query",
    sessionToken,
    "POST",
    "/v1/finance/transactions/query",
    query as Record<string, unknown>,
  );
}

export async function getTransactionHealth(
  sessionToken: string,
): Promise<TransactionRequestResult<TransactionHealth>> {
  const result = await transactionRequest<unknown>(
    "transactions.health",
    sessionToken,
    "GET",
    "/v1/finance/transactions/health",
  );
  if (!result.ok) {
    return result;
  }
  return isTransactionHealth(result.value)
    ? { ok: true, value: result.value }
    : { ok: false, kind: "unavailable" };
}

export async function getTransaction(
  sessionToken: string,
  id: string,
): Promise<TransactionRequestResult<TransactionDetail>> {
  return transactionRequest<TransactionDetail>(
    "transactions.current",
    sessionToken,
    "GET",
    `/v1/finance/transactions/${encodeURIComponent(id)}`,
  );
}

export async function patchTransaction(
  sessionToken: string,
  id: string,
  input: TransactionPatchInput,
): Promise<TransactionRequestResult<TransactionMutationResult>> {
  return transactionRequest<TransactionMutationResult>(
    "transactions.update",
    sessionToken,
    "PATCH",
    `/v1/finance/transactions/${encodeURIComponent(id)}`,
    input as unknown as Record<string, unknown>,
  );
}

export async function prepareTransactionOperation(
  sessionToken: string,
  input: TransactionPrepareInput,
): Promise<TransactionRequestResult<TransactionPrepareResult>> {
  return transactionRequest<TransactionPrepareResult>(
    "transactions.prepare_operation",
    sessionToken,
    "POST",
    "/v1/finance/transactions/operations/prepare",
    input as unknown as Record<string, unknown>,
  );
}

export async function getTransactionOperation(
  sessionToken: string,
  operationId: string,
): Promise<TransactionRequestResult<TransactionOperation>> {
  return transactionRequest<TransactionOperation>(
    "transactions.operation_status",
    sessionToken,
    "GET",
    `/v1/finance/transactions/operations/${encodeURIComponent(operationId)}`,
  );
}

export async function applyTransactionOperation(
  sessionToken: string,
  operationId: string,
  confirmationHash: string,
  expectedSelectedCount: number,
): Promise<TransactionRequestResult<TransactionApplyResult>> {
  return transactionRequest<TransactionApplyResult>(
    "transactions.apply_operation",
    sessionToken,
    "POST",
    `/v1/finance/transactions/operations/${encodeURIComponent(operationId)}/apply`,
    {
      confirmation_hash: confirmationHash,
      expected_selected_count: expectedSelectedCount,
      confirm: true,
    },
  );
}

export async function abandonTransactionOperation(
  sessionToken: string,
  operationId: string,
): Promise<TransactionRequestResult<TransactionApplyResult>> {
  return transactionRequest<TransactionApplyResult>(
    "transactions.abandon_operation",
    sessionToken,
    "POST",
    `/v1/finance/transactions/operations/${encodeURIComponent(operationId)}/abandon`,
    {},
  );
}

// --- Statement import -------------------------------------------------------

export type ImportErrorKind =
  | "invalid_request"
  | "file_too_large"
  | "unsupported_format"
  | "unsupported_encoding"
  | "unsafe_archive"
  | "encrypted_pdf"
  | "text_pdf_required"
  | "unsupported_layout"
  | "budget_facility_unsupported"
  | "processing_limit"
  | "format_confirmation_required"
  | "pdf_import_deferred"
  | "import_busy"
  | "not_found"
  | "review_expired"
  | "import_deleted"
  | "review_stale"
  | "version_conflict"
  | "statement_repeat"
  | "idempotency_conflict"
  | "account_archived"
  | "identity_conflict"
  | "tag_unavailable"
  | "category_unavailable"
  | "no_included_rows"
  | "invalid_rows"
  | "duplicate_decision_required"
  | "description_decision_required"
  | "rate_limited"
  | "unavailable";

export type ImportRequestResult<T> =
  | { ok: true; value: T }
  | {
      ok: false;
      kind: ImportErrorKind;
      existingImportIds?: string[];
      /** The acting backend session was rejected; this is not an import outcome. */
      authRequired?: boolean;
    };

export type ImportParserConfig = {
  format?: "fnb" | "standard_bank" | "fnb_credit_card" | "fnb_cheque" | "generic" | null;
  header_line?: number | null;
  delimiter?: string | null;
  date_format?: string | null;
  decimal_separator?: string | null;
  thousands_separator?: string | null;
  amount_mode?: "signed" | "debit_credit" | null;
  date_column?: number | null;
  description_column?: number | null;
  amount_column?: number | null;
  debit_column?: number | null;
  credit_column?: number | null;
  direction?: "normal" | "inverted" | null;
  negative_style?: string | null;
  confirm_empty_description?: boolean;
  stable_id_column?: number | null;
  source_namespace?: string | null;
  century?: number | null;
};

export type ImportParseOptions = {
  correction?: { id: string; version: number };
  financial_account_id: string;
  source_kind:
    "fnb" | "generic_csv" | "standard_bank_pdf" | "fnb_credit_card_pdf" | "fnb_cheque_pdf";
  parser_config?: ImportParserConfig | null;
  source_filename?: string | null;
  start_date?: string | null;
  end_date?: string | null;
  currency?: "ZAR" | null;
  confirm_zar?: boolean | null;
  statement_override?: boolean | null;
};

export type ImportLimits = {
  max_file_bytes: number;
  max_data_rows: number;
  max_pdf_pages: number;
  max_description_scalars: number;
};

export type ImportPreviewRow = {
  row_id: string;
  source_line: number;
  source_page: number | null;
  source_row_number: number;
  raw_values: Record<string, string | null>;
  transaction_date: string | null;
  description: string;
  amount: string | null;
  validation_codes: string[];
  warnings: string[];
};

export type ImportPreviousStatement = {
  id: string;
  source_type: string;
  start_date: string;
  end_date: string;
  source_filename: string | null;
  created_at: string;
};

export type ImportInspectResult = {
  detected_source_kind: string;
  limits: ImportLimits;
  previous_imports: ImportPreviousStatement[];
  proposed_start_date: string | null;
  proposed_end_date: string | null;
  earliest_transaction_date?: string | null;
  latest_transaction_date?: string | null;
  mapping: Record<string, string>;
  required_confirmations: string[];
  warnings: string[];
  preview: ImportPreviewRow[];
  preview_truncated: boolean;
  can_prepare: boolean;
};

export type ImportNearCandidate = {
  candidate_id: string;
  source: string;
  import_id: string | null;
  transaction_date: string;
  amount: string;
  description: string;
  similarity: number;
  reasons: string[];
  existing_description_unavailable?: boolean;
  existing_description_replaceable?: boolean;
};

export type ReconciliationCounts = {
  candidates: number;
  singles: number;
  ambiguous: number;
  pairs: number;
  pending: number;
  exact: number;
  confirmed: number;
};
export type ImportCandidatePage = {
  row_id: string;
  version: number;
  total: number;
  page: number;
  items: {
    id: string;
    statement_id: string;
    source: string;
    filename: string | null;
    start_date: string;
    end_date: string;
    row: number;
    page: number | null;
    date: string;
    amount: string;
    description: string;
    missing_primary: boolean;
    hidden: boolean;
    occupied: boolean;
    reason: string;
  }[];
};
export type ImportReviewRow = {
  reconciliation?: {
    total: number;
    pending: string | null;
    previous: string | null;
    previous_target?: string | null;
    previous_support?: string | null;
    acknowledged_exact?: boolean;
    action: "match" | "separate" | "skip" | null;
    target: string | null;
    reasons: string[];
    correction: ImportParseOptions["correction"] | null;
  } | null;
  row_id: string;
  source_line: number;
  source_page: number | null;
  source_row_number: number;
  raw_values: Record<string, string | null>;
  transaction_date: string | null;
  description: string;
  entered_description?: string | null;
  amount: string | null;
  validation_codes: string[];
  warnings: string[];
  duplicate_state: string;
  duplicate_reasons: string[];
  matching_import_ids: string[];
  near_candidates: ImportNearCandidate[];
  near_candidate_total: number;
  within_file_group: string | null;
  within_file_state: string;
  skip: boolean;
  override: boolean;
  replace_transaction_id?: string | null;
  keep_without_description?: boolean;
  suggested_tag_ids: string[];
  selected_tag_ids: string[];
  suggested_category_id: string | null;
  selected_category_id: string | null;
  category_decided: boolean;
  suggested_tag_evidence?: Record<string, SuggestionEvidence>;
  suggested_category_evidence?: SuggestionEvidence | null;
};

export type ImportReviewSummary = {
  reconciliation?: ReconciliationCounts | null;
  needs_refresh?: boolean;
  id: string;
  financial_account_id: string;
  source_kind: string;
  source_filename?: string | null;
  start_date: string | null;
  end_date: string | null;
  version: number;
  status: string;
  expires_at: string;
  total_rows: number;
  imported_count: number;
  suppressed_count: number;
  skipped_count: number;
  invalid_unskipped_count: number;
  description_decision_count?: number;
  ambiguous_match_pending_count?: number;
  within_file_pending_count: number;
  possible_duplicate_count: number;
  exact_override_count: number;
  categorised_count: number;
  statement_override: boolean;
  statement_override_count: number;
  summary_hash: string;
};

export type ImportReviewPage = {
  rows: ImportReviewRow[];
  total: number;
  page: number;
  page_size: number;
};

export type ImportReviewDetail = {
  summary: ImportReviewSummary;
  page: ImportReviewPage;
};

export type ImportReviewQuery = {
  pending_only?: boolean;
  page?: number;
  page_size?: number;
  sort_direction?: "asc" | "desc";
  duplicates?: "possible" | "exclude";
  comparison?: "exclude";
  untagged?: boolean;
  repeats?: "file";
  description?: string;
};

export type ImportOpenReview = {
  id: string;
  financial_account_id: string;
  source_kind: string;
  start_date: string | null;
  end_date: string | null;
  version: number;
  expires_at: string;
  total_rows: number;
  imported_count: number;
  suppressed_count: number;
  skipped_count: number;
  created_at: string;
};

export type ImportReviewDecision = {
  reconciliation_action?: "match" | "separate" | "skip" | "reset" | "acknowledge_exact";
  match_target?: string;
  row_id: string;
  skip?: boolean;
  override?: boolean;
  keep_without_description?: boolean;
  description?: string;
  replace_existing_description?: boolean;
  replace_transaction_id?: string | null;
  within_file_state?: "keep" | "skip";
  within_file_group?: string;
  within_file_action?: "keep_all" | "skip_all";
  selected_tag_ids?: string[];
  selected_category_id?: string | null;
  reset_category_to_suggestion?: boolean;
};

export type ImportStatementSummary = {
  reconciliation?: ReconciliationCounts | null;
  active_decisions?: number;
  id: string;
  financial_account_id: string;
  source_type: string;
  statement_label: string;
  source_filename: string | null;
  start_date: string;
  end_date: string;
  total_rows: number;
  imported_count: number;
  suppressed_count: number;
  skipped_count: number;
  possible_duplicate_count: number;
  exact_override_count: number;
  statement_override_count: number;
  is_hidden: boolean;
  version: number;
  live_hidden_count: number;
  created_at: string;
  updated_at: string;
};

export type ImportStatementRow = {
  id: string;
  source_row_number: number;
  source_page: number | null;
  transaction_date: string;
  description: string;
  amount: string;
  is_hidden_by_user: boolean;
  effective_hidden: boolean;
  tags: { id: string; display_name: string }[];
};

export type ImportStatementDetail = {
  evidence_page?: number;
  evidence?: {
    slot: number;
    decision: string;
    supporting_date: string | null;
    target: string | null;
    owner: string | null;
    counted_date: string | null;
  }[];
  statement: ImportStatementSummary;
  rows: ImportStatementRow[];
  page: number;
  page_size: number;
  expected_transaction_count: number;
};

export type ImportHistoryPage = {
  items: ImportStatementSummary[];
  next_cursor: string | null;
};

export type ImportCommitResult = {
  replayed: boolean;
  statement: ImportStatementSummary;
};

export type ImportAbandonResult = {
  committed: boolean;
  statement: ImportStatementSummary | null;
  replayed: boolean;
};

export type ImportDeleteResult = {
  deleted: boolean;
  deleted_transaction_count: number;
};

const IMPORT_UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const IMPORT_SUMMARY_HASH_PATTERN = /^[0-9a-f]{32,128}$/i;

const IMPORT_ERROR_KINDS = new Set<string>([
  "invalid_request",
  "file_too_large",
  "unsupported_format",
  "unsupported_encoding",
  "unsafe_archive",
  "encrypted_pdf",
  "text_pdf_required",
  "unsupported_layout",
  "budget_facility_unsupported",
  "processing_limit",
  "format_confirmation_required",
  "pdf_import_deferred",
  "import_busy",
  "not_found",
  "review_expired",
  "import_deleted",
  "review_stale",
  "version_conflict",
  "statement_repeat",
  "idempotency_conflict",
  "account_archived",
  "identity_conflict",
  "tag_unavailable",
  "category_unavailable",
  "no_included_rows",
  "invalid_rows",
  "duplicate_decision_required",
  "description_decision_required",
  "rate_limited",
]);

function importHeaders(sessionToken: string, hasJsonBody: boolean): Record<string, string> {
  const headers: Record<string, string> = {
    [REQUEST_ID_HEADER]: newRequestId(),
    [APPLICATION_SECRET_HEADER]: requiredEnvironment("ARGUS_API_SECRET"),
    [SESSION_HEADER]: sessionToken,
    [FRONTEND_ORIGIN_HEADER]: requiredEnvironment("ARGUS_FRONTEND_URL"),
  };
  if (hasJsonBody) {
    headers["Content-Type"] = "application/json";
  }
  return headers;
}

function isImportReviewSummary(value: unknown): value is ImportReviewSummary {
  if (!isRecord(value)) return false;
  if (value.needs_refresh !== undefined && typeof value.needs_refresh !== "boolean") return false;
  const counts = value.reconciliation;
  if (
    counts !== undefined &&
    counts !== null &&
    (!isRecord(counts) ||
      !["candidates", "singles", "pairs", "ambiguous", "pending", "exact", "confirmed"].every(
        (key) => Number.isSafeInteger(counts[key]) && Number(counts[key]) >= 0,
      ))
  )
    return false;
  return (
    typeof value.id === "string" &&
    IMPORT_UUID_PATTERN.test(value.id) &&
    typeof value.financial_account_id === "string" &&
    typeof value.source_kind === "string" &&
    (typeof value.start_date === "string" || value.start_date === null) &&
    (typeof value.end_date === "string" || value.end_date === null) &&
    Number.isSafeInteger(value.version) &&
    (value.version as number) >= 1 &&
    typeof value.summary_hash === "string" &&
    IMPORT_SUMMARY_HASH_PATTERN.test(value.summary_hash) &&
    typeof value.total_rows === "number" &&
    typeof value.imported_count === "number" &&
    typeof value.suppressed_count === "number" &&
    typeof value.skipped_count === "number" &&
    typeof value.invalid_unskipped_count === "number" &&
    (value.description_decision_count === undefined ||
      typeof value.description_decision_count === "number") &&
    typeof value.within_file_pending_count === "number" &&
    typeof value.possible_duplicate_count === "number" &&
    typeof value.exact_override_count === "number" &&
    typeof value.categorised_count === "number" &&
    typeof value.status === "string" &&
    typeof value.expires_at === "string" &&
    typeof value.statement_override === "boolean" &&
    typeof value.statement_override_count === "number"
  );
}

function isImportCommitResult(value: unknown): value is ImportCommitResult {
  if (!isRecord(value) || typeof value.replayed !== "boolean" || !isRecord(value.statement)) {
    return false;
  }
  return (
    typeof value.statement.id === "string" &&
    IMPORT_UUID_PATTERN.test(value.statement.id) &&
    typeof value.statement.version === "number" &&
    typeof value.statement.total_rows === "number" &&
    typeof value.statement.imported_count === "number"
  );
}

async function classifyImportFailure(
  response: Response,
): Promise<{ kind: ImportErrorKind; existingImportIds?: string[]; authRequired?: boolean }> {
  if (response.status === 401) {
    return { kind: "unavailable", authRequired: true };
  }
  if (response.status === 429) {
    return { kind: "rate_limited" };
  }
  if (response.status === 404) {
    return { kind: "not_found" };
  }
  if (response.status === 413) {
    return { kind: "file_too_large" };
  }
  if (response.status === 415) {
    return { kind: "unsupported_format" };
  }
  if (response.status === 410) {
    try {
      const body: unknown = await response.json();
      const error =
        typeof body === "object" && body !== null && "error" in body
          ? (body as { error?: unknown }).error
          : null;
      if (error === "import_deleted" || error === "review_expired") {
        return { kind: error };
      }
    } catch {
      // An unparseable 410 is still a terminal review/import response.
    }
    return { kind: "review_expired" };
  }

  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "error" in body) {
      const error = (body as { error?: unknown }).error;
      if (typeof error === "string" && IMPORT_ERROR_KINDS.has(error)) {
        const existing = (body as { existing_import_ids?: unknown }).existing_import_ids;
        return {
          kind: error as ImportErrorKind,
          existingImportIds: Array.isArray(existing)
            ? existing.filter((value): value is string => typeof value === "string")
            : undefined,
        };
      }
    }
  } catch {
    // Fall through to unavailable.
  }

  return { kind: "unavailable" };
}

/**
 * The commit endpoint's error statuses are fixed by its store mapping. A known
 * error word in a body with a different status is not an authoritative result
 * and must stay unavailable.
 */
const COMMIT_ERROR_STATUSES: Partial<Record<ImportErrorKind, readonly number[]>> = {
  not_found: [404],
  review_expired: [410],
  import_deleted: [410],
  review_stale: [409],
  version_conflict: [409],
  statement_repeat: [409],
  idempotency_conflict: [409],
  account_archived: [409],
  identity_conflict: [409],
  tag_unavailable: [409],
  category_unavailable: [409],
  invalid_request: [400],
  invalid_rows: [400],
  no_included_rows: [400],
  duplicate_decision_required: [400],
  description_decision_required: [400],
  processing_limit: [400],
  file_too_large: [413],
  unsupported_format: [415],
};

function commitErrorStatusMatches(status: number, kind: ImportErrorKind): boolean {
  return COMMIT_ERROR_STATUSES[kind]?.includes(status) ?? false;
}

/**
 * A commit outcome needs a body that names the result. A bare status, 429 or
 * unparseable body cannot prove that the exact attempt committed or rolled
 * back, so those remain unavailable rather than becoming terminal results.
 */
async function classifyCommitFailure(response: Response): Promise<ImportRequestResult<never>> {
  if (response.status === 401) {
    return { ok: false, kind: "unavailable", authRequired: true };
  }
  if (response.status === 429) {
    return { ok: false, kind: "unavailable" };
  }

  let body: unknown;
  try {
    body = await response.json();
  } catch {
    return { ok: false, kind: "unavailable" };
  }
  if (!isRecord(body) || typeof body.error !== "string" || !IMPORT_ERROR_KINDS.has(body.error)) {
    return { ok: false, kind: "unavailable" };
  }

  const kind = body.error as ImportErrorKind;
  if (!commitErrorStatusMatches(response.status, kind)) {
    return { ok: false, kind: "unavailable" };
  }

  const existing = body.existing_import_ids;
  return {
    ok: false,
    kind,
    existingImportIds: Array.isArray(existing)
      ? existing.filter((value): value is string => typeof value === "string")
      : undefined,
  };
}

async function importRequest<T>(
  operation: string,
  sessionToken: string,
  method: "GET" | "POST" | "PATCH" | "DELETE",
  path: string,
  body?: Record<string, unknown>,
  options?: { requireProof?: boolean; validate?: (value: unknown) => value is T },
): Promise<ImportRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unavailable" };
  }

  return observeCall(
    operation,
    async (fetch) => {
      try {
        const init: RequestInit = {
          method,
          headers: importHeaders(sessionToken, body !== undefined),
          cache: "no-store",
        };
        if (body !== undefined) {
          init.body = JSON.stringify(body);
        }
        const response = await fetch(`${backendUrl()}${path}`, init);
        if (!response.ok) {
          if (options?.requireProof) {
            return await classifyCommitFailure(response);
          }
          const failure = await classifyImportFailure(response);
          return { ok: false, ...failure };
        }
        const value: unknown = await response.json();
        if (options?.validate !== undefined && !options.validate(value)) {
          return { ok: false, kind: "unavailable" };
        }
        return { ok: true, value: value as T };
      } catch {
        return { ok: false, kind: "unavailable" };
      }
    },
    { reportFailureToOwner: options?.requireProof },
  );
}

async function uploadImport<T>(
  operation: string,
  sessionToken: string,
  path: string,
  fileBytes: Uint8Array,
  filename: string,
  optionsJson: string,
  signal?: AbortSignal,
): Promise<ImportRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unavailable" };
  }

  return observeCall(
    operation,
    async (fetch) => {
      try {
        const form = new FormData();
        form.append("options", optionsJson);
        const copy = new Uint8Array(fileBytes.byteLength);
        copy.set(fileBytes);
        form.append(
          "file",
          new Blob([copy.buffer as ArrayBuffer], { type: "application/octet-stream" }),
          filename,
        );
        const response = await fetch(`${backendUrl()}${path}`, {
          method: "POST",
          headers: importHeaders(sessionToken, false),
          body: form,
          cache: "no-store",
          signal,
        });
        if (!response.ok) {
          const failure = await classifyImportFailure(response);
          return { ok: false, ...failure };
        }
        return { ok: true, value: (await response.json()) as T };
      } catch {
        return { ok: false, kind: "unavailable" };
      }
    },
    { reportFailureToOwner: true },
  );
}

export async function inspectImportFile(
  sessionToken: string,
  fileBytes: Uint8Array,
  options: ImportParseOptions,
  filename = "statement.bin",
  signal?: AbortSignal,
): Promise<ImportRequestResult<ImportInspectResult>> {
  return uploadImport<ImportInspectResult>(
    "imports.inspect",
    sessionToken,
    "/v1/finance/imports/inspect",
    fileBytes,
    filename,
    JSON.stringify(options),
    signal,
  );
}

export async function prepareImportReview(
  sessionToken: string,
  fileBytes: Uint8Array,
  options: ImportParseOptions,
  filename = "statement.bin",
  signal?: AbortSignal,
): Promise<ImportRequestResult<ImportReviewDetail>> {
  return uploadImport<ImportReviewDetail>(
    "imports.prepare",
    sessionToken,
    "/v1/finance/imports/reviews",
    fileBytes,
    filename,
    JSON.stringify(options),
    signal,
  );
}

export async function listOpenImportReviews(
  sessionToken: string,
): Promise<ImportRequestResult<{ reviews: ImportOpenReview[] }>> {
  return importRequest<{ reviews: ImportOpenReview[] }>(
    "imports.list_reviews",
    sessionToken,
    "GET",
    "/v1/finance/imports/reviews",
  );
}

export async function getImportReview(
  sessionToken: string,
  reviewId: string,
  page = 1,
  pageSize = 200,
  sortDirection: "asc" | "desc" = "desc",
  possibleDuplicatesOnly = false,
  untaggedOnly = false,
  repeatsInFileOnly = false,
  excludePossibleDuplicates = false,
  excludeComparison = false,
): Promise<ImportRequestResult<ImportReviewDetail>> {
  const filters = [
    possibleDuplicatesOnly ? "&duplicates=possible" : "",
    excludePossibleDuplicates ? "&duplicates=exclude" : "",
    excludeComparison ? "&comparison=exclude" : "",
    repeatsInFileOnly ? "&repeats=file" : "",
    untaggedOnly ? "&untagged=true" : "",
  ].join("");
  return importRequest<ImportReviewDetail>(
    "imports.get_review",
    sessionToken,
    "GET",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}?page=${page}&page_size=${pageSize}&sort_direction=${sortDirection}${filters}`,
  );
}

/**
 * Whether the current session can prove it owns a review for the
 * commit-not-found fallback. Only a well-formed 200 summary for this exact
 * review, or a 410 body that explicitly says `review_expired`, is proof.
 * A bare 410, a 404, a 500 carrying an error word, a malformed 200, a
 * transport failure or a different review id all stay ambiguous.
 */
export type ImportReviewOwnership = "owned" | "expired" | "ambiguous";

export async function getImportReviewOwnership(
  sessionToken: string,
  reviewId: string,
): Promise<ImportReviewOwnership> {
  return observeCall("imports.review_ownership", async (fetch) => {
    try {
      const response = await fetch(
        `${backendUrl()}/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}?page=1&page_size=1&sort_direction=asc`,
        { method: "GET", headers: importHeaders(sessionToken, false), cache: "no-store" },
      );
      // Only the endpoint's normal 200 is ownership proof. A well-shaped body
      // paired with 201, 202 or 206 is not that endpoint's success response.
      if (response.status === 200) {
        const value: unknown = await response.json();
        if (!isRecord(value) || !isRecord(value.summary) || !isImportReviewSummary(value.summary)) {
          return "ambiguous";
        }
        return value.summary.id === reviewId ? "owned" : "ambiguous";
      }
      if (response.status === 410) {
        try {
          const body: unknown = await response.json();
          if (isRecord(body) && body.error === "review_expired") {
            return "expired";
          }
        } catch {
          // A bare or malformed 410 is not ownership proof.
        }
      }
      return "ambiguous";
    } catch {
      return "ambiguous";
    }
  });
}

export async function queryImportReview(
  sessionToken: string,
  reviewId: string,
  query: ImportReviewQuery,
): Promise<ImportRequestResult<ImportReviewDetail>> {
  return importRequest<ImportReviewDetail>(
    "imports.query_review",
    sessionToken,
    "POST",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}/query`,
    query as Record<string, unknown>,
  );
}

export async function queryImportCandidates(
  token: string,
  reviewId: string,
  rowId: string,
  version: number,
  page: number,
) {
  return importRequest<ImportCandidatePage>(
    "imports.query_review",
    token,
    "POST",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}/query`,
    { candidate_row_id: rowId, expected_review_version: version, page },
    {
      validate: (v): v is ImportCandidatePage =>
        isRecord(v) &&
        v.row_id === rowId &&
        v.version === version &&
        v.page === page &&
        Number.isSafeInteger(v.total) &&
        Number(v.total) >= 0 &&
        Number(v.total) <= 20000 &&
        Array.isArray(v.items) &&
        v.items.length === Math.min(5, Math.max(0, Number(v.total) - (page - 1) * 5)) &&
        v.items.every(
          (x: unknown) =>
            isRecord(x) &&
            typeof x.id === "string" &&
            IMPORT_UUID_PATTERN.test(x.id) &&
            typeof x.statement_id === "string" &&
            IMPORT_UUID_PATTERN.test(x.statement_id) &&
            typeof x.description === "string" &&
            typeof x.source === "string" &&
            typeof x.amount === "string" &&
            typeof x.date === "string" &&
            typeof x.start_date === "string" &&
            typeof x.end_date === "string" &&
            typeof x.hidden === "boolean" &&
            typeof x.occupied === "boolean" &&
            typeof x.missing_primary === "boolean" &&
            Number.isSafeInteger(x.row) &&
            (x.page == null || Number.isSafeInteger(x.page)) &&
            (x.filename == null || typeof x.filename === "string") &&
            ["same_day", "adjacent_text", "incoming_date_clue", "existing_date_clue"].includes(
              String(x.reason),
            ),
        ),
    },
  );
}

export async function patchImportReview(
  sessionToken: string,
  reviewId: string,
  expectedReviewVersion: number,
  decisions: ImportReviewDecision[],
  statementOverride?: boolean,
): Promise<ImportRequestResult<ImportReviewSummary>> {
  const body: Record<string, unknown> = {
    expected_review_version: expectedReviewVersion,
    decisions,
  };
  if (statementOverride !== undefined) {
    body.statement_override = statementOverride;
  }
  return importRequest<ImportReviewSummary>(
    "imports.update_review",
    sessionToken,
    "PATCH",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}`,
    body,
    { validate: isImportReviewSummary },
  );
}

export async function refreshImportReview(
  sessionToken: string,
  reviewId: string,
  expectedReviewVersion: number,
): Promise<ImportRequestResult<ImportReviewSummary>> {
  return importRequest<ImportReviewSummary>(
    "imports.refresh_review",
    sessionToken,
    "POST",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}/refresh`,
    { expected_review_version: expectedReviewVersion },
    { validate: isImportReviewSummary },
  );
}

export async function commitImportReview(
  sessionToken: string,
  reviewId: string,
  expectedReviewVersion: number,
  confirmedSummaryHash: string,
): Promise<ImportRequestResult<ImportCommitResult>> {
  return importRequest<ImportCommitResult>(
    "imports.commit",
    sessionToken,
    "POST",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}/commit`,
    {
      expected_review_version: expectedReviewVersion,
      confirmed_summary_hash: confirmedSummaryHash,
    },
    { requireProof: true, validate: isImportCommitResult },
  );
}

export async function abandonImportReview(
  sessionToken: string,
  reviewId: string,
  expectedReviewVersion: number,
): Promise<ImportRequestResult<ImportAbandonResult>> {
  return importRequest<ImportAbandonResult>(
    "imports.abandon",
    sessionToken,
    "POST",
    `/v1/finance/imports/reviews/${encodeURIComponent(reviewId)}/abandon`,
    { expected_review_version: expectedReviewVersion },
  );
}

export async function listImportHistory(
  sessionToken: string,
  options?: {
    accountId?: string;
    state?: "all" | "visible" | "hidden";
    cursor?: string;
    limit?: number;
  },
): Promise<ImportRequestResult<ImportHistoryPage>> {
  const params = new URLSearchParams();
  if (options?.accountId) params.set("account_id", options.accountId);
  if (options?.state) params.set("state", options.state);
  if (options?.cursor) params.set("cursor", options.cursor);
  if (options?.limit) params.set("limit", String(options.limit));
  const query = params.toString();
  return importRequest<ImportHistoryPage>(
    "imports.list_history",
    sessionToken,
    "GET",
    `/v1/finance/imports${query ? `?${query}` : ""}`,
  );
}

export async function getImportStatement(
  sessionToken: string,
  statementId: string,
  page = 1,
  pageSize = 200,
  evidencePage = 1,
): Promise<ImportRequestResult<ImportStatementDetail>> {
  return importRequest<ImportStatementDetail>(
    "imports.current",
    sessionToken,
    "GET",
    `/v1/finance/imports/${encodeURIComponent(statementId)}?page=${page}&page_size=${pageSize}${evidencePage === 1 ? "" : `&evidence_page=${evidencePage}`}`,
  );
}

export async function setImportVisibility(
  sessionToken: string,
  statementId: string,
  hidden: boolean,
  expectedVersion: number,
  expectedTransactionCount: number,
): Promise<ImportRequestResult<ImportStatementSummary>> {
  return importRequest<ImportStatementSummary>(
    hidden ? "imports.hide" : "imports.restore",
    sessionToken,
    "POST",
    `/v1/finance/imports/${encodeURIComponent(statementId)}/${hidden ? "hide" : "restore"}`,
    {
      expected_version: expectedVersion,
      expected_transaction_count: expectedTransactionCount,
      confirm: true,
    },
  );
}

export async function deleteImportStatement(
  sessionToken: string,
  statementId: string,
  expectedVersion: number,
  expectedTransactionCount: number,
): Promise<ImportRequestResult<ImportDeleteResult>> {
  return importRequest<ImportDeleteResult>(
    "imports.delete",
    sessionToken,
    "DELETE",
    `/v1/finance/imports/${encodeURIComponent(statementId)}`,
    {
      expected_version: expectedVersion,
      expected_transaction_count: expectedTransactionCount,
      confirm: true,
    },
  );
}

// --- Reporting and salary cycles -------------------------------------------

export type ReportErrorKind =
  | "invalid_request"
  | "not_found"
  | "request_too_large"
  | "unauthorized"
  | "rate_limited"
  | "receipt_ineligible"
  | "version_conflict"
  | "cycle_sequence_changed"
  | "report_busy"
  | "unavailable";

export type ReportRequestResult<T> = { ok: true; value: T } | { ok: false; kind: ReportErrorKind };

const REPORT_ERROR_KINDS = new Set<string>([
  "invalid_request",
  "not_found",
  "request_too_large",
  "unauthorized",
  "rate_limited",
  "receipt_ineligible",
  "version_conflict",
  "cycle_sequence_changed",
  "report_busy",
]);

export type ReportPeriodInput = {
  mode?: "salary_cycle" | "calendar" | "custom";
  preset?:
    | "month_to_date"
    | "previous_month"
    | "last_three_months"
    | "last_six_months"
    | "last_twelve_months"
    | "month";
  month?: string;
  start_date?: string;
  end_date?: string;
  cycle_start_id?: string;
};

export type ReportFilters = {
  financial_account_id?: string;
  financial_account_ids?: string[];
  category_id?: string;
  merchant_tag?: string;
  direction?: "in" | "out" | "zero";
};

export type ReportQuery = {
  view?: "overview" | "category" | "merchant_tag" | "comparison";
  period?: ReportPeriodInput;
  filters?: ReportFilters;
  tag_in_page?: number;
  tag_out_page?: number;
  transactions_page?: number;
  coverage_page?: number;
  comparison_coverage_page?: number;
  category_changes_page?: number;
};

export type ReportFilterDescriptor = {
  start_date: string;
  end_date: string;
  financial_account_id: string | null;
  financial_account_ids?: string[] | null;
  category_id: string | null;
  merchant_tag: string | null;
  category_kind: string | null;
  direction: "in" | "out" | "zero" | null;
  visibility: "visible" | "hidden" | "all";
  calculation_scope: "included" | null;
  excluded_category_ids: string[] | null;
  category_confirmed?: boolean | null;
};

export type ReportPeriod = {
  mode: "salary_cycle" | "calendar" | "custom";
  preset: string | null;
  label: string;
  start_date: string;
  end_date: string;
  is_partial: boolean;
  is_future: boolean;
  is_open_salary_cycle: boolean;
  cycle_start_id: string | null;
  note: string | null;
};

export type ReportComparison = {
  period: ReportPeriod | null;
  label: string;
  shorter_prior: boolean;
  unavailable_reason: string | null;
  has_included_data: boolean;
};

export type ReportMoney = {
  money_in: string;
  money_out: string;
  net: string;
  included_count: number;
  zero_count: number;
};

export type ReportDiagnostic = {
  count: number;
  money_in: string;
  money_out: string;
  absolute: string;
};

export type ReportGap = { start_date: string; end_date: string; days: number };

export type ReportGapPage = {
  items: ReportGap[];
  total: number;
  page: number;
  page_size: number;
  has_more: boolean;
  next_page: number | null;
  gap_days: number;
};

export type ReportCoverage = {
  total_days: number;
  covered_days: number;
  covered_percentage: string | null;
  partial: boolean;
  gaps: ReportGapPage;
};

export type ReportCoveragePair = {
  current: ReportCoverage;
  prior: ReportCoverage | null;
};

export type ReportCategoryRank = {
  id: string;
  display_name: string;
  kind: CategoryKind;
  is_archived: boolean;
  amount: string;
  count: number;
  share: string | null;
  prior_amount: string | null;
  change_percentage: string | null;
  descriptor: ReportFilterDescriptor;
};

export type ReportOtherCategories = {
  amount: string;
  count: number;
  excluded_category_ids: string[];
  prior_amount: string | null;
  change_percentage: string | null;
  descriptor: ReportFilterDescriptor;
};

export type ReportCategoryDirection = {
  ranks: ReportCategoryRank[];
  uncategorised: ReportCategoryRank | null;
  other: ReportOtherCategories;
  other_ranks?: ReportCategoryRank[];
  all_ranks?: ReportCategoryRank[];
};

export type ReportCategoryBreakdown = {
  money_in: ReportCategoryDirection;
  money_out: ReportCategoryDirection;
};

export type ReportGroupTotals = {
  kind: string;
  money_in: string;
  money_out: string;
  net: string;
  count: number;
};

export type ReportExpenseGroupCategory = {
  id: string;
  display_name: string;
  is_archived: boolean;
  amount: string;
  count: number;
  prior_amount: string | null;
  prior_count: number | null;
  descriptor: ReportFilterDescriptor | null;
};

export type ReportExpenseGroup = {
  id: string;
  display_name: string;
  amount: string;
  prior_amount: string | null;
  categories: ReportExpenseGroupCategory[];
};

export type ReportExpenseGroupBreakdown = {
  groups: ReportExpenseGroup[];
  ungrouped: ReportExpenseGroupCategory[];
};

export type ReportUntagged = {
  amount: string;
  count: number;
  descriptor: ReportFilterDescriptor;
};

export type ReportTagRank = {
  id: string;
  display_name: string;
  is_archived: boolean;
  amount: string;
  count: number;
  share: string | null;
  prior_amount: string | null;
  change_percentage: string | null;
  descriptor: ReportFilterDescriptor;
};

export type ReportOtherTags = {
  direction: "in" | "out";
  items: ReportTagRank[];
  total: number;
  page: number;
  page_size: number;
  has_more: boolean;
  next_page: number | null;
};

export type ReportTagDirection = {
  ranks: ReportTagRank[];
  untagged: ReportUntagged;
  other: ReportOtherTags;
  all_ranks?: ReportTagRank[];
};

export type ReportTagBreakdown = {
  money_in: ReportTagDirection;
  money_out: ReportTagDirection;
  overlap_disclosure: boolean;
};

export type ReportTotals = {
  money: ReportMoney;
  money_in_descriptor: ReportFilterDescriptor;
  money_out_descriptor: ReportFilterDescriptor;
  net_descriptor: ReportFilterDescriptor;
  uncategorised_in_descriptor: ReportFilterDescriptor;
  uncategorised_out_descriptor: ReportFilterDescriptor;
  unconfirmed_descriptor: ReportFilterDescriptor;
  uncategorised_count: number;
  uncategorised_money_in: string;
  uncategorised_money_out: string;
  categorised_coverage_percentage: string | null;
  unconfirmed_category_count: number;
  tagged_count: number;
  untagged_count: number;
  untagged_money_in: string;
  untagged_money_out: string;
  tag_coverage_percentage: string | null;
  transfers: ReportDiagnostic;
  excluded: ReportDiagnostic;
  hidden: ReportDiagnostic;
  hidden_descriptor: ReportFilterDescriptor;
  transfers_descriptor: ReportFilterDescriptor;
  excluded_descriptor: ReportFilterDescriptor;
};

export type ReportBucket = {
  start_date: string;
  end_date: string;
  label: string;
  granularity: "week" | "month" | "salary_cycle";
  money_in: string;
  money_out: string;
  money_in_share: string | null;
  money_out_share: string | null;
  count: number;
  coverage: "covered" | "partial" | "uncovered";
  money_in_descriptor: ReportFilterDescriptor;
  money_out_descriptor: ReportFilterDescriptor;
};

export type ReportCategoryTrendMonth = {
  start_date: string;
  end_date: string;
  label: string;
  is_partial: boolean;
  coverage: "covered" | "partial" | "uncovered";
  comparison: ReportCategoryTrendComparison;
  total_change?: ReportCategoryTrendChange;
};

export type ReportCategoryTrendCell = {
  amount: string;
  count: number;
  descriptor: ReportFilterDescriptor;
  change: ReportCategoryTrendChange;
};

export type ReportCategoryTrendComparison = {
  current_period: ReportPeriod | null;
  prior_period: ReportPeriod | null;
  label: string;
  shorter_prior: boolean;
  current_coverage: ReportCategoryTrendMonth["coverage"] | null;
  prior_coverage: ReportCategoryTrendMonth["coverage"] | null;
  has_prior_included_data: boolean;
  availability: "available" | "incomplete_coverage" | "unavailable";
  unavailable_reason: string | null;
};

export type ReportCategoryTrendChange = {
  current_amount: string | null;
  prior_amount: string | null;
  state:
    | "increase"
    | "decrease"
    | "unchanged"
    | "new_spending"
    | "no_spending"
    | "incomplete_coverage"
    | "unavailable";
  change_percentage: string | null;
};

export type ReportCategoryTrendCategory = {
  id: string;
  display_name: string;
  kind: CategoryKind;
  is_archived: boolean;
  money_out: string;
  count: number;
  months: ReportCategoryTrendCell[];
  latest_change: ReportCategoryTrendChange;
};

export type ReportCategoryTrend = {
  months: ReportCategoryTrendMonth[];
  categories: ReportCategoryTrendCategory[];
  latest_comparison: ReportCategoryTrendComparison;
};

export type ReportFocus = {
  kind: string;
  category_id: string | null;
  category_name: string | null;
  category_kind: string | null;
  category_archived: boolean | null;
  merchant_tag_id: string | null;
  merchant_tag_name: string | null;
  merchant_tag_archived: boolean | null;
  untagged: boolean;
  financial_account_id: string | null;
  financial_account_name: string | null;
  financial_account_archived: boolean | null;
  direction: "in" | "out" | "zero" | null;
};

export type ReportTransactionPage = {
  items: TransactionRow[];
  total: number;
  page: number;
  page_size: number;
  has_more: boolean;
  next_page: number | null;
};

export type ReportCategoryChange = {
  id: string;
  display_name: string;
  kind: CategoryKind;
  is_archived: boolean;
  current_amount: string;
  prior_amount: string;
  delta: string;
  delta_percentage: string | null;
  current_descriptor: ReportFilterDescriptor;
  prior_descriptor: ReportFilterDescriptor;
};

export type ReportCategoryChangePage = {
  items: ReportCategoryChange[];
  total: number;
  page: number;
  page_size: number;
  has_more: boolean;
  next_page: number | null;
};

export type ReportCategoryChanges = {
  money_in: ReportCategoryChangePage;
  money_out: ReportCategoryChangePage;
};

export type ReportSetup = {
  reason: string;
  inventory_empty: boolean;
  message: string;
  alternatives: string[];
};

export type ReportResponse = {
  status: "setup_required" | "no_data" | "no_matches" | "all_hidden" | "excluded_only" | "ready";
  as_of: string;
  today: string;
  timezone: string;
  sequence_revision: string;
  view: "overview" | "category" | "merchant_tag" | "comparison";
  period_mode: "salary_cycle" | "calendar" | "custom";
  period: ReportPeriod | null;
  comparison: ReportComparison | null;
  focus: ReportFocus;
  current: ReportTotals | null;
  prior: ReportTotals | null;
  categories: ReportCategoryBreakdown | null;
  tags: ReportTagBreakdown | null;
  trend: ReportBucket[] | null;
  category_trend: ReportCategoryTrend | null;
  salary_cycle_trend?: ReportBucket[] | null;
  coverage: ReportCoveragePair | null;
  focus_group: ReportGroupTotals | null;
  expense_group_breakdown?: ReportExpenseGroupBreakdown | null;
  transactions: ReportTransactionPage | null;
  category_changes: ReportCategoryChanges | null;
  setup: ReportSetup | null;
  policy_labels: string[];
  transaction_health: TransactionHealth | null;
};

export type SalaryCycleBoundary = {
  id: string;
  start_date: string;
  created_at: string;
};

export type SalaryCycleList = {
  revision: string;
  starts: SalaryCycleBoundary[];
  next_before_date: string | null;
};

export type SalaryCycleSource = {
  id: string;
  version: number;
  transaction_date: string;
  description: string;
  amount: string;
  currency: "ZAR";
  financial_account: TransactionAccountRef;
  category: TransactionCategoryRef;
  category_confirmed: boolean;
};

export type SalaryCycleInterval = {
  start_date: string;
  end_date: string;
  label: string;
};

export type SalaryCyclePreview = {
  action: "confirm" | "remove";
  revision: string;
  date: string | null;
  source: SalaryCycleSource | null;
  proposed_interval: SalaryCycleInterval | null;
  affected_intervals: SalaryCycleInterval[];
  warnings: string[];
  retention_disclosure: boolean;
  already_confirmed: boolean;
};

export type SalaryCycleConfirm = {
  id: string;
  start_date: string;
  revision: string;
  status: "created" | "already_confirmed";
};

export type SalaryCycleRemove = {
  removed_id: string;
  removed_date: string;
  revision: string;
};

async function reportRequest<T>(
  operation: string,
  sessionToken: string,
  method: "GET" | "POST" | "DELETE",
  path: string,
  body?: Record<string, unknown>,
): Promise<ReportRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unauthorized" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const init: RequestInit = {
        method,
        headers: financeHeaders(sessionToken, body !== undefined),
        cache: "no-store",
      };
      if (body !== undefined) {
        init.body = JSON.stringify(body);
      }

      const response = await fetch(`${backendUrl()}${path}`, init);
      if (response.ok) {
        return { ok: true, value: (await response.json()) as T };
      }

      if (response.status === 401) {
        try {
          const denial: unknown = await response.json();
          if (
            typeof denial === "object" &&
            denial !== null &&
            "error" in denial &&
            (denial as { error?: unknown }).error === "unauthorized"
          ) {
            return { ok: false, kind: "unauthorized" };
          }
        } catch {
          // A malformed upstream 401 does not establish that the session expired.
        }
        return { ok: false, kind: "unavailable" };
      }
      if (response.status === 413) {
        return { ok: false, kind: "request_too_large" };
      }
      if (response.status === 429) {
        return { ok: false, kind: "rate_limited" };
      }
      if (response.status === 404) {
        return { ok: false, kind: "not_found" };
      }

      try {
        const failure: unknown = await response.json();
        if (typeof failure === "object" && failure !== null && "error" in failure) {
          const error = (failure as { error?: unknown }).error;
          if (typeof error === "string" && REPORT_ERROR_KINDS.has(error)) {
            return { ok: false, kind: error as ReportErrorKind };
          }
        }
      } catch {
        // An unreadable failure is indistinguishable from an unavailable backend.
      }

      return { ok: false, kind: response.status === 422 ? "receipt_ineligible" : "unavailable" };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

export async function queryReport(
  sessionToken: string,
  query: ReportQuery,
): Promise<ReportRequestResult<ReportResponse>> {
  return reportRequest<ReportResponse>(
    "reports.query",
    sessionToken,
    "POST",
    "/v1/finance/reports/query",
    query as Record<string, unknown>,
  );
}

export async function listSalaryCycles(
  sessionToken: string,
  beforeDate?: string | null,
): Promise<ReportRequestResult<SalaryCycleList>> {
  const query = beforeDate ? `?before_date=${encodeURIComponent(beforeDate)}` : "";
  return reportRequest<SalaryCycleList>(
    "salary_cycles.list",
    sessionToken,
    "GET",
    `/v1/finance/salary-cycles${query}`,
  );
}

export async function previewSalaryCycle(
  sessionToken: string,
  input: {
    action: "confirm" | "remove";
    transaction_id?: string;
    expected_transaction_version?: number;
    start_id?: string;
  },
): Promise<ReportRequestResult<SalaryCyclePreview>> {
  return reportRequest<SalaryCyclePreview>(
    "salary_cycles.preview",
    sessionToken,
    "POST",
    "/v1/finance/salary-cycles/preview",
    input as unknown as Record<string, unknown>,
  );
}

export async function confirmSalaryCycle(
  sessionToken: string,
  input: {
    transaction_id: string;
    expected_transaction_version: number;
    expected_revision: string;
    confirm: true;
  },
): Promise<ReportRequestResult<SalaryCycleConfirm>> {
  return reportRequest<SalaryCycleConfirm>(
    "salary_cycles.confirm",
    sessionToken,
    "POST",
    "/v1/finance/salary-cycles",
    input as unknown as Record<string, unknown>,
  );
}

export async function removeSalaryCycle(
  sessionToken: string,
  id: string,
  input: { expected_revision: string; confirm: true },
): Promise<ReportRequestResult<SalaryCycleRemove>> {
  return reportRequest<SalaryCycleRemove>(
    "salary_cycles.remove",
    sessionToken,
    "DELETE",
    `/v1/finance/salary-cycles/${encodeURIComponent(id)}`,
    input,
  );
}

// --- Savings goals -------------------------------------------------------

export type GoalRequestErrorKind =
  | "unauthorized"
  | "invalid_request"
  | "not_found"
  | "version_conflict"
  | "goal_exists"
  | "goal_archived"
  | "goal_busy"
  | "entry_exists"
  | "entry_already_reversed"
  | "insufficient_set_aside"
  | "refund_exceeds_paid"
  | "reversal_invalid"
  | "request_too_large"
  | "rate_limited"
  | "unavailable"
  | "unknown_outcome";

export type GoalRequestResult<T> =
  { ok: true; value: T } | { ok: false; kind: GoalRequestErrorKind };

const GOAL_WRITE_ERROR_KINDS = new Set<string>([
  "version_conflict",
  "goal_exists",
  "goal_archived",
  "goal_busy",
  "entry_exists",
  "entry_already_reversed",
  "insufficient_set_aside",
  "refund_exceeds_paid",
  "reversal_invalid",
]);

async function classifyGoalFailure(
  response: Response,
  write: boolean,
): Promise<GoalRequestErrorKind> {
  if (response.status === 413) {
    return "request_too_large";
  }
  if (response.status === 429) {
    return "rate_limited";
  }
  if (response.status === 404) {
    return "not_found";
  }

  let error: unknown = null;
  try {
    const body: unknown = await response.json();
    if (typeof body === "object" && body !== null && "error" in body) {
      error = (body as { error?: unknown }).error;
    }
  } catch {
    return write ? "unknown_outcome" : "unavailable";
  }

  if (response.status === 400) {
    return typeof error === "string" && GOAL_WRITE_ERROR_KINDS.has(error)
      ? (error as GoalRequestErrorKind)
      : "invalid_request";
  }
  if (response.status === 401) {
    return error === "unauthorized" ? "unauthorized" : write ? "unknown_outcome" : "unavailable";
  }
  if (response.status === 409) {
    return typeof error === "string" && GOAL_WRITE_ERROR_KINDS.has(error)
      ? (error as GoalRequestErrorKind)
      : write
        ? "unknown_outcome"
        : "unavailable";
  }

  return write ? "unknown_outcome" : "unavailable";
}

async function goalWriteRequest<T>(
  operation: string,
  sessionToken: string,
  method: "POST" | "PATCH",
  path: string,
  body: Record<string, unknown>,
  validate: (value: unknown) => value is T,
): Promise<GoalRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unauthorized" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}${path}`, {
        method,
        headers: financeHeaders(sessionToken, true),
        body: JSON.stringify(body),
        cache: "no-store",
      });
      if (response.ok) {
        try {
          const value: unknown = await response.json();
          return validate(value) ? { ok: true, value } : { ok: false, kind: "unknown_outcome" };
        } catch {
          return { ok: false, kind: "unknown_outcome" };
        }
      }

      return { ok: false, kind: await classifyGoalFailure(response, true) };
    } catch {
      // A transport failure can happen before or after the backend commits.
      return { ok: false, kind: "unknown_outcome" };
    }
  });
}

async function goalReadRequest<T>(
  operation: string,
  sessionToken: string,
  path: string,
  validate: (value: unknown) => value is T,
): Promise<GoalRequestResult<T>> {
  if (!sessionToken) {
    return { ok: false, kind: "unauthorized" };
  }

  return observeCall(operation, async (fetch) => {
    try {
      const response = await fetch(`${backendUrl()}${path}`, {
        method: "GET",
        headers: financeHeaders(sessionToken, false),
        cache: "no-store",
      });
      if (response.ok) {
        try {
          const value: unknown = await response.json();
          return validate(value) ? { ok: true, value } : { ok: false, kind: "unavailable" };
        } catch {
          return { ok: false, kind: "unavailable" };
        }
      }

      return { ok: false, kind: await classifyGoalFailure(response, false) };
    } catch {
      return { ok: false, kind: "unavailable" };
    }
  });
}

export function listGoals(
  sessionToken: string,
  input: { status?: "active" | "archived"; cursor?: string | null } = {},
): Promise<GoalRequestResult<GoalPage>> {
  const query = new URLSearchParams();
  if (input.status) {
    query.set("status", input.status);
  }
  if (input.cursor) {
    query.set("cursor", input.cursor);
  }
  const suffix = query.size > 0 ? `?${query.toString()}` : "";

  return goalReadRequest<GoalPage>(
    "goals.list",
    sessionToken,
    `/v1/finance/goals${suffix}`,
    isGoalPage,
  );
}

export function getGoal(sessionToken: string, id: string): Promise<GoalRequestResult<Goal>> {
  return goalReadRequest<Goal>(
    "goals.current",
    sessionToken,
    `/v1/finance/goals/${encodeURIComponent(id)}`,
    isGoalRow,
  );
}

export function createGoal(
  sessionToken: string,
  input: {
    id: string;
    goal_kind: GoalKind;
    name: string;
    target_amount: string;
    target_date: string | null;
    opening?: { set_aside_amount: string; paid_amount: string; occurred_on: string };
  },
): Promise<GoalRequestResult<Goal>> {
  return goalWriteRequest<Goal>(
    "goals.create",
    sessionToken,
    "POST",
    "/v1/finance/goals",
    input,
    isGoalRow,
  );
}

export function updateGoal(
  sessionToken: string,
  id: string,
  input: {
    name: string;
    target_amount: string;
    target_date: string | null;
    expected_version: string;
  },
): Promise<GoalRequestResult<Goal>> {
  return goalWriteRequest<Goal>(
    "goals.update",
    sessionToken,
    "PATCH",
    `/v1/finance/goals/${encodeURIComponent(id)}`,
    input,
    isGoalRow,
  );
}

export function listGoalEntries(
  sessionToken: string,
  goalId: string,
  cursor?: string | null,
): Promise<GoalRequestResult<GoalEntryPage>> {
  const suffix = cursor ? `?cursor=${encodeURIComponent(cursor)}` : "";

  return goalReadRequest<GoalEntryPage>(
    "goals.list_entries",
    sessionToken,
    `/v1/finance/goals/${encodeURIComponent(goalId)}/entries${suffix}`,
    isGoalEntryPage,
  );
}

export function addGoalEntry(
  sessionToken: string,
  goalId: string,
  input: {
    id: string;
    kind: GoalEntryKind;
    amount: string;
    source: "reserve" | "outside" | null;
    refund_retained: boolean | null;
    occurred_on: string;
    note: string | null;
    expected_version: string;
  },
): Promise<GoalRequestResult<{ goal: Goal; entry: GoalEntry }>> {
  return goalWriteRequest<{ goal: Goal; entry: GoalEntry }>(
    "goals.append_entry",
    sessionToken,
    "POST",
    `/v1/finance/goals/${encodeURIComponent(goalId)}/entries`,
    input,
    isGoalEntryCommand,
  );
}

export function reverseGoalEntry(
  sessionToken: string,
  goalId: string,
  entryId: string,
  input: {
    id: string;
    occurred_on: string;
    note: string | null;
    expected_version: string;
  },
): Promise<GoalRequestResult<{ goal: Goal; entry: GoalEntry }>> {
  return goalWriteRequest<{ goal: Goal; entry: GoalEntry }>(
    "goals.reverse_entry",
    sessionToken,
    "POST",
    `/v1/finance/goals/${encodeURIComponent(goalId)}/entries/${encodeURIComponent(entryId)}/reverse`,
    input,
    isGoalEntryCommand,
  );
}

function isGoalEntryCommand(value: unknown): value is { goal: Goal; entry: GoalEntry } {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return false;
  }
  const command = value as Record<string, unknown>;

  return isGoalRow(command.goal) && isGoalEntryRow(command.entry);
}

export function archiveGoal(
  sessionToken: string,
  id: string,
  expectedVersion: string,
): Promise<GoalRequestResult<Goal>> {
  return goalWriteRequest<Goal>(
    "goals.archive",
    sessionToken,
    "POST",
    `/v1/finance/goals/${encodeURIComponent(id)}/archive`,
    { expected_version: expectedVersion },
    isGoalRow,
  );
}

export function restoreGoal(
  sessionToken: string,
  id: string,
  expectedVersion: string,
): Promise<GoalRequestResult<Goal>> {
  return goalWriteRequest<Goal>(
    "goals.restore",
    sessionToken,
    "POST",
    `/v1/finance/goals/${encodeURIComponent(id)}/restore`,
    { expected_version: expectedVersion },
    isGoalRow,
  );
}
