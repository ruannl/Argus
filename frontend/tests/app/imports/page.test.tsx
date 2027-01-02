import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  getImportStatement: vi.fn(),
  listFinancialAccounts: vi.fn(),
  listOpenImportReviews: vi.fn(),
  listImportHistory: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  createAccountAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import ImportsPage from "@/app/imports/page";
import { auth } from "@/auth";
import {
  getCurrentAccount,
  getImportStatement,
  listFinancialAccounts,
  listImportHistory,
  listOpenImportReviews,
} from "@/lib/server/backend-client";
import { endSessionAction } from "@/lib/server/account-actions";

const financialAccount = {
  id: "financial-account-id",
  display_name: "Cheque",
  institution: null,
  currency: "ZAR",
  is_archived: false,
  transaction_count: 0,
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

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

describe("imports page", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(getImportStatement).mockReset();
    vi.mocked(endSessionAction).mockReset();
    vi.mocked(redirect).mockReset();
    vi.mocked(listFinancialAccounts).mockReset();
    vi.mocked(listOpenImportReviews).mockReset();
    vi.mocked(listImportHistory).mockReset();
  });

  it("renders the upload workspace and honest first-run empty states", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({
      ok: true,
      value: { reviews: [] },
    });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: { items: [], next_cursor: null },
    });

    const user = userEvent.setup();
    render(await ImportsPage());

    expect(screen.getByRole("heading", { level: 1, name: "Imports" })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "New import" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    expect(
      within(screen.getByRole("tabpanel")).getByRole("heading", { name: "Choose a statement" }),
    ).toBeInTheDocument();
    expect(document.querySelector('input[type="file"]')).not.toBeNull();

    await user.click(screen.getByRole("tab", { name: "Open reviews" }));
    expect(within(screen.getByRole("tabpanel")).getByText("No open reviews.")).toBeInTheDocument();

    await user.click(screen.getByRole("tab", { name: "History" }));
    expect(
      within(screen.getByRole("tabpanel")).getByText("No statements imported yet."),
    ).toBeInTheDocument();

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Imports" })).toHaveAttribute(
      "aria-current",
      "page",
    );
    expect(redirect).not.toHaveBeenCalled();
  });

  it("marks the Open reviews tab when reviews are waiting", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({
      ok: true,
      value: {
        reviews: [
          {
            id: "review-id",
            financial_account_id: "financial-account-id",
            source_kind: "fnb_csv",
            start_date: "2024-01-01",
            end_date: "2024-01-31",
            version: 3,
            expires_at: "2030-01-02T00:00:00.0000000Z",
            total_rows: 4,
            imported_count: 2,
            suppressed_count: 1,
            skipped_count: 1,
            created_at: "2026-01-01T00:00:00Z",
          },
        ],
      },
    });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: { items: [], next_cursor: null },
    });

    render(await ImportsPage());

    const waitingTab = screen.getByRole("tab", { name: "Open reviews Waiting" });
    expect(within(waitingTab).getByText("Waiting")).toBeVisible();
    expect(waitingTab).toHaveAttribute("title", "There is work waiting in this section.");
  });

  it("renders the next history cursor link", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({
      ok: true,
      value: { reviews: [] },
    });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: {
        items: [
          {
            id: "statement-id",
            financial_account_id: "financial-account-id",
            source_type: "fnb_csv",
            statement_label: "Statement 2024-01-01 to 2024-01-31",
            source_filename: "fnb-cheque-2024-01.csv",
            start_date: "2024-01-01",
            end_date: "2024-01-31",
            total_rows: 1,
            imported_count: 1,
            suppressed_count: 0,
            skipped_count: 0,
            possible_duplicate_count: 0,
            exact_override_count: 0,
            statement_override_count: 0,
            is_hidden: false,
            version: 1,
            live_hidden_count: 0,
            created_at: "2024-02-01T00:00:00Z",
            updated_at: "2024-02-01T00:00:00Z",
          },
        ],
        next_cursor: "cursor-1",
      },
    });

    const user = userEvent.setup();
    render(await ImportsPage());

    await user.click(screen.getByRole("tab", { name: "History" }));

    const historyTable = screen.getByRole("table", { name: "Committed import history" });
    expect(within(historyTable).getByRole("columnheader", { name: "Account" })).toBeInTheDocument();
    expect(within(historyTable).getByText("Cheque")).toBeInTheDocument();
    expect(within(historyTable).getByText("fnb-cheque-2024-01.csv")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Load older imports" })).toHaveAttribute(
      "href",
      "/imports?tab=history&cursor=cursor-1",
    );
  });

  it("shows correction context only for a live supporting statement with active decisions", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({ ok: true, value: { reviews: [] } });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: { items: [], next_cursor: null },
    });
    const support = {
      id: "11111111-1111-4111-8111-111111111111",
      financial_account_id: financialAccount.id,
      source_type: "standard_bank_pdf",
      statement_label: "Statement 2026-03-01 to 2026-04-30",
      source_filename: "later.pdf",
      start_date: "2026-03-01",
      end_date: "2026-04-30",
      total_rows: 1,
      imported_count: 0,
      suppressed_count: 1,
      skipped_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      statement_override_count: 0,
      is_hidden: false,
      version: 4,
      live_hidden_count: 0,
      created_at: "2026-05-01T00:00:00Z",
      updated_at: "2026-05-02T00:00:00Z",
      active_decisions: 2,
      reconciliation: {
        candidates: 2,
        singles: 2,
        ambiguous: 0,
        pairs: 2,
        pending: 0,
        exact: 1,
        confirmed: 1,
      },
    };
    vi.mocked(getImportStatement).mockResolvedValue({
      ok: true,
      value: {
        statement: support,
        rows: [],
        page: 1,
        page_size: 1,
        expected_transaction_count: 0,
      },
    });

    render(await ImportsPage({ searchParams: Promise.resolve({ correct: support.id }) }));

    expect(getImportStatement).toHaveBeenCalledWith("backend-token", support.id, 1, 1);
    expect(screen.getByRole("heading", { name: "Correct previous decisions" })).toBeInTheDocument();
    expect(screen.getByText(/2 active decisions on that supporting statement/)).toBeInTheDocument();
    expect(
      screen.getByText(/Upload the later Standard Bank PDF statement later\.pdf/),
    ).toBeInTheDocument();
    expect(screen.getByText(/without moving or editing existing purchases/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /leave activity unchanged/ })).toHaveAttribute(
      "href",
      `/imports/${support.id}`,
    );
    const accountSelect = screen.getByLabelText("Financial account") as HTMLSelectElement;
    const formatSelect = screen.getByLabelText("Statement format") as HTMLSelectElement;
    expect(accountSelect).toBeDisabled();
    expect(formatSelect).toBeDisabled();
    expect(formatSelect).toHaveValue("standard_bank_pdf");
  });

  it("refuses an unavailable correction source without changing activity", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({ ok: true, value: { reviews: [] } });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: { items: [], next_cursor: null },
    });
    const supportId = "11111111-1111-4111-8111-111111111111";
    vi.mocked(getImportStatement).mockResolvedValue({
      ok: true,
      value: {
        statement: {
          id: supportId,
          financial_account_id: financialAccount.id,
          source_type: "standard_bank_pdf",
          statement_label: "Statement",
          source_filename: "later.pdf",
          start_date: "2026-03-01",
          end_date: "2026-04-30",
          total_rows: 1,
          imported_count: 0,
          suppressed_count: 1,
          skipped_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
          statement_override_count: 0,
          is_hidden: false,
          version: 1,
          live_hidden_count: 0,
          created_at: "2026-05-01T00:00:00Z",
          updated_at: "2026-05-01T00:00:00Z",
          active_decisions: 0,
          reconciliation: null,
        },
        rows: [],
        page: 1,
        page_size: 1,
        expected_transaction_count: 0,
      },
    });

    render(await ImportsPage({ searchParams: Promise.resolve({ correct: supportId }) }));

    expect(screen.getByRole("heading", { name: "Correction unavailable" })).toBeInTheDocument();
    expect(screen.getByText(/No activity was changed/)).toBeInTheDocument();

    vi.mocked(getImportStatement).mockClear();
    render(await ImportsPage({ searchParams: Promise.resolve({ correct: "not-a-uuid" }) }));
    expect(getImportStatement).not.toHaveBeenCalled();
    expect(screen.getAllByText(/No activity was changed/).length).toBeGreaterThan(0);
  });

  it("shows reconciliation history counts once with correction context", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listFinancialAccounts).mockResolvedValue({
      ok: true,
      value: { accounts: [financialAccount] },
    });
    vi.mocked(listOpenImportReviews).mockResolvedValue({ ok: true, value: { reviews: [] } });
    vi.mocked(listImportHistory).mockResolvedValue({
      ok: true,
      value: {
        items: [
          {
            id: "statement-id",
            financial_account_id: financialAccount.id,
            source_type: "standard_bank_pdf",
            statement_label: "Statement 2026-03-01 to 2026-04-30",
            source_filename: "later.pdf",
            start_date: "2026-03-01",
            end_date: "2026-04-30",
            total_rows: 4,
            imported_count: 2,
            suppressed_count: 1,
            skipped_count: 1,
            possible_duplicate_count: 0,
            exact_override_count: 0,
            statement_override_count: 0,
            is_hidden: false,
            version: 1,
            live_hidden_count: 0,
            created_at: "2026-05-01T00:00:00Z",
            updated_at: "2026-05-01T00:00:00Z",
            active_decisions: 2,
            reconciliation: {
              candidates: 3,
              singles: 3,
              ambiguous: 0,
              pairs: 3,
              pending: 0,
              exact: 1,
              confirmed: 1,
            },
          },
        ],
        next_cursor: null,
      },
    });

    const user = userEvent.setup();
    render(await ImportsPage());
    await user.click(screen.getByRole("tab", { name: "History" }));

    const row = screen.getByText(/2 new · 1 represented \(1 exact · 1 confirmed\)/);
    expect(row).toHaveTextContent("1 skipped");
    expect(row.textContent?.match(/skipped/g)).toHaveLength(1);
    expect(row).toHaveTextContent(
      "2 active decisions. Correct from details using this later Standard Bank PDF file for 2026-03-01 to 2026-04-30. Uploads are not retained.",
    );
  });

  it("redirects to login when no backend session exists", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    render(await ImportsPage());

    expect(redirect).toHaveBeenCalledWith("/login");
  });

  it("clears a dead backend session", async () => {
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "dead-backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockRejectedValue(new Error("backend session expired"));

    render(await ImportsPage());

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    await waitFor(() => expect(endSessionAction).toHaveBeenCalledTimes(1));
  });
});
