import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  AccountReadError: class AccountReadError extends Error {
    readonly kind: string;
    constructor(kind: string) {
      super("Account check failed.");
      this.kind = kind;
    }
  },
  getCurrentAccount: vi.fn(),
  listFinancialAccounts: vi.fn(),
  listCategories: vi.fn(),
  listMerchantTags: vi.fn(),
  queryTransactions: vi.fn(),
}));

vi.mock("@/lib/server/transaction-actions", () => ({
  queryTransactionsAction: vi.fn(),
  loadTransactionAction: vi.fn(),
  loadOperationAction: vi.fn(),
  saveTransactionAction: vi.fn(),
  prepareTransactionsAction: vi.fn(),
  applyOperationAction: vi.fn(),
  abandonOperationAction: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import { encodeOverviewContext } from "@/lib/reporting-state";
import { testRouter } from "../../../vitest.setup";

import TransactionsPage from "@/app/transactions/page";
import { auth } from "@/auth";
import {
  AccountReadError,
  getCurrentAccount,
  listCategories,
  listFinancialAccounts,
  listMerchantTags,
  queryTransactions,
} from "@/lib/server/backend-client";
import { endSessionAction } from "@/lib/server/account-actions";

const account = {
  id: "account-id",
  email: "customer@example.test",
  email_verified: true,
  subscriber_active: true,
  subscription_started_at: "2030-01-01T00:00:00Z",
  next_billing_at: null,
  lifetime: false,
  admin: false,
};

const emptyPage = {
  transactions: [],
  inventory_count: 0,
  matching_visible_count: 0,
  matching_hidden_count: 0,
  matching_total: 0,
  filtered_total: 0,
  page: 1,
  page_size: 25,
  sort_by: "date",
  sort_direction: "desc",
  money_totals: {
    money_in: "0.00",
    money_out: "0.00",
    net: "0.00",
    included_count: 0,
    transfers: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
    excluded: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
  },
  suggestions: [],
  transaction_health: { total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 },
};

function renderPage(searchParams: Record<string, string | string[]> = {}) {
  return TransactionsPage({ searchParams: Promise.resolve(searchParams) });
}

describe("transactions page", () => {
  beforeEach(() => {
    window.history.replaceState(null, "", "/transactions");
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(listFinancialAccounts).mockReset();
    vi.mocked(listCategories).mockReset();
    vi.mocked(listMerchantTags).mockReset();
    vi.mocked(queryTransactions).mockReset();
    vi.mocked(endSessionAction).mockReset();
    vi.mocked(redirect).mockReset();
  });

  function signedIn() {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({ ok: true, value: { accounts: [] } });
    vi.mocked(listCategories).mockResolvedValue({ ok: true, value: { categories: [] } });
    vi.mocked(listMerchantTags).mockResolvedValue({ ok: true, value: { merchant_tags: [] } });
  }

  it("renders the workspace with an honest first-run empty state", async () => {
    signedIn();
    vi.mocked(queryTransactions).mockResolvedValue({ ok: true, value: emptyPage });

    render(await renderPage());

    expect(screen.getByRole("heading", { level: 1, name: "Transactions" })).toBeInTheDocument();
    expect(screen.getByText("No transactions yet")).toBeInTheDocument();
    expect(queryTransactions).toHaveBeenCalledWith("backend-token", {
      filters: { visibility: "visible" },
      page: 1,
      page_size: 25,
      sort_by: "date",
      sort_direction: "desc",
    });

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Transactions" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(redirect).not.toHaveBeenCalled();
  });

  it("passes validated nonsensitive filters to the initial query", async () => {
    signedIn();
    vi.mocked(queryTransactions).mockResolvedValue({ ok: true, value: emptyPage });

    render(
      await renderPage({
        statement_import_id: "11111111-1111-1111-1111-111111111111",
        financial_account_id: "33333333-3333-4333-8333-333333333333",
        visibility: "all",
        page: "2",
        page_size: "50",
        sort_by: "amount",
        sort_direction: "asc",
      }),
    );

    expect(queryTransactions).toHaveBeenCalledWith("backend-token", {
      filters: {
        visibility: "all",
        statement_import_id: "11111111-1111-1111-1111-111111111111",
        financial_account_id: "33333333-3333-4333-8333-333333333333",
      },
      page: 2,
      page_size: 50,
      sort_by: "amount",
      sort_direction: "asc",
    });
  });

  it("parses and sorts multiple financial account filters", async () => {
    signedIn();
    vi.mocked(queryTransactions).mockResolvedValue({ ok: true, value: emptyPage });
    const accountA = "11111111-1111-4111-8111-111111111111";
    const accountB = "22222222-2222-4222-8222-222222222222";

    render(
      await renderPage({
        financial_account_ids: `${accountB},${accountA}`,
      }),
    );

    expect(queryTransactions).toHaveBeenCalledWith("backend-token", {
      filters: {
        visibility: "visible",
        financial_account_ids: [accountA, accountB],
      },
      page: 1,
      page_size: 25,
      sort_by: "date",
      sort_direction: "desc",
    });
  });

  it.each([
    [
      "mixed single and multiple accounts",
      {
        financial_account_id: "11111111-1111-4111-8111-111111111111",
        financial_account_ids: "22222222-2222-4222-8222-222222222222",
      },
    ],
    [
      "a duplicate account list entry",
      {
        financial_account_ids:
          "11111111-1111-4111-8111-111111111111,11111111-1111-4111-8111-111111111111",
      },
    ],
    ["an empty account list", { financial_account_ids: "" }],
  ])("rejects %s instead of broadening", async (_name, searchParams) => {
    signedIn();

    render(await renderPage(searchParams));

    expect(
      screen.getByText(/Some transaction filters in the address were invalid/),
    ).toBeInTheDocument();
    expect(queryTransactions).not.toHaveBeenCalled();
  });

  it("shows an explicit error for malformed address filters instead of broadening", async () => {
    signedIn();

    render(await renderPage({ page_size: "30" }));

    expect(
      screen.getByText(/Some transaction filters in the address were invalid/),
    ).toBeInTheDocument();
    expect(queryTransactions).not.toHaveBeenCalled();
  });

  it("redirects to login when no backend session exists", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);
    vi.mocked(redirect).mockImplementation(() => {
      throw new Error("NEXT_REDIRECT");
    });

    await expect(renderPage()).rejects.toThrow("NEXT_REDIRECT");

    expect(redirect).toHaveBeenCalledWith("/login");
    expect(getCurrentAccount).not.toHaveBeenCalled();
    expect(queryTransactions).not.toHaveBeenCalled();
  });

  it("clears a dead backend session", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "dead-backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockRejectedValue(new AccountReadError("unauthorized"));

    render(await renderPage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    await waitFor(() => expect(endSessionAction).toHaveBeenCalledTimes(1));
    expect(queryTransactions).not.toHaveBeenCalled();
    expect(listFinancialAccounts).not.toHaveBeenCalled();
  });

  it.each(["unavailable", "rate_limited"] as const)(
    "keeps the account and recovery URL untouched when /v1/me is %s",
    async (kind) => {
      const user = userEvent.setup();
      signedIn();
      vi.mocked(getCurrentAccount).mockRejectedValue(new AccountReadError(kind));
      const operationId = "22222222-2222-4222-8222-222222222222";
      const statementId = "11111111-1111-4111-8111-111111111111";
      const address = `/transactions?statement_import_id=${statementId}&operation_id=${operationId}`;
      window.history.replaceState(null, "", address);

      render(await renderPage({ statement_import_id: statementId, operation_id: operationId }));

      expect(screen.getByRole("heading", { name: "Transactions unavailable" })).toBeInTheDocument();
      expect(screen.getByRole("alert")).toHaveTextContent(
        kind === "rate_limited" ? /Wait a few minutes/ : /does not prove your session expired/,
      );
      expect(endSessionAction).not.toHaveBeenCalled();
      expect(listFinancialAccounts).not.toHaveBeenCalled();
      expect(listCategories).not.toHaveBeenCalled();
      expect(listMerchantTags).not.toHaveBeenCalled();
      expect(queryTransactions).not.toHaveBeenCalled();

      await user.click(screen.getByRole("button", { name: "Retry account check" }));
      expect(testRouter.refresh).toHaveBeenCalledTimes(1);
      expect(window.location.pathname + window.location.search).toBe(address);
    },
  );

  it("does not sign out on an untyped account-check error or invent inventory", async () => {
    signedIn();
    vi.mocked(getCurrentAccount).mockRejectedValue(new Error("PRIVATE-CANARY backend path"));

    render(await renderPage());

    expect(screen.getByRole("heading", { name: "Transactions unavailable" })).toBeInTheDocument();
    expect(screen.queryByText(/PRIVATE-CANARY/)).not.toBeInTheDocument();
    expect(endSessionAction).not.toHaveBeenCalled();
    expect(queryTransactions).not.toHaveBeenCalled();
  });

  it("returns to the Budgets page when the context names that surface", async () => {
    signedIn();
    const context = encodeOverviewContext(
      { view: "overview", mode: "calendar", preset: "previous_month" },
      "budgets",
    );
    vi.mocked(queryTransactions).mockResolvedValue({ ok: true, value: emptyPage });

    render(await renderPage({ overview_context: context }));

    expect(screen.getByRole("link", { name: "Back to Budgets" })).toHaveAttribute(
      "href",
      "/budgets?mode=calendar&preset=previous_month",
    );
    expect(screen.queryByRole("link", { name: "Back to Overview" })).not.toBeInTheDocument();
  });

  it("passes included scope, sorted exclusions and a bounded Overview return context", async () => {
    signedIn();
    const context = encodeOverviewContext({
      view: "categories",
      mode: "calendar",
      preset: "month",
      month: "2026-02",
    });
    const first = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    const second = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    vi.mocked(queryTransactions).mockResolvedValue({
      ok: true,
      value: {
        ...emptyPage,
        money_totals: {
          money_in: "1000.00",
          money_out: "200.00",
          net: "800.00",
          included_count: 3,
          transfers: { count: 1, money_in: "0.00", money_out: "50.00", absolute: "50.00" },
          excluded: { count: 0, money_in: "0.00", money_out: "0.00", absolute: "0.00" },
        },
      },
    });

    render(
      await renderPage({
        calculation_scope: "included",
        excluded_category_ids: `${first},${second}`,
        overview_context: context,
      }),
    );

    expect(queryTransactions).toHaveBeenCalledWith("backend-token", {
      filters: {
        visibility: "visible",
        calculation_scope: "included",
        excluded_category_ids: [second, first],
      },
      page: 1,
      page_size: 25,
      sort_by: "date",
      sort_direction: "desc",
    });
    expect(screen.getByRole("link", { name: "Back to Overview" })).toHaveAttribute(
      "href",
      "/home?view=categories&mode=calendar&preset=month&month=2026-02",
    );
    expect(screen.getByText("R 1 000.00")).toBeInTheDocument();
    expect(screen.getByText("R 800.00")).toBeInTheDocument();
  });

  it("rejects duplicate exclusion IDs instead of broadening the list", async () => {
    signedIn();
    const id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

    render(
      await renderPage({ calculation_scope: "included", excluded_category_ids: `${id},${id}` }),
    );

    expect(screen.getByText(/invalid/)).toBeInTheDocument();
    expect(queryTransactions).not.toHaveBeenCalled();
  });

  it("rejects a malformed Overview return context", async () => {
    signedIn();

    render(await renderPage({ overview_context: "not-base64!" }));

    expect(screen.getByText(/invalid/)).toBeInTheDocument();
    expect(queryTransactions).not.toHaveBeenCalled();
  });
});
