import { render, screen, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  getImportStatement: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

vi.mock("@/lib/server/import-actions", () => ({
  deleteImportStatementAction: vi.fn(),
  setImportVisibilityAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import StatementPage from "@/app/imports/[id]/page";
import { auth } from "@/auth";
import { getCurrentAccount, getImportStatement } from "@/lib/server/backend-client";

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

const detail = {
  statement: {
    id: "statement-id",
    financial_account_id: "financial-account-id",
    source_type: "fnb_csv",
    statement_label: "Statement 2024-01-01 to 2024-01-31",
    source_filename: "statement.csv",
    start_date: "2024-01-01",
    end_date: "2024-01-31",
    total_rows: 2,
    imported_count: 2,
    suppressed_count: 0,
    skipped_count: 0,
    possible_duplicate_count: 0,
    exact_override_count: 0,
    statement_override_count: 0,
    is_hidden: false,
    version: 1,
    live_hidden_count: 1,
    created_at: "2024-02-01T00:00:00Z",
    updated_at: "2024-02-01T00:00:00Z",
  },
  rows: [
    {
      id: "transaction-id",
      source_row_number: 1,
      source_page: null,
      transaction_date: "2024-01-02",
      description: "Committed row",
      amount: "-10.00",
      is_hidden_by_user: true,
      effective_hidden: true,
      tags: [{ id: "tag-id", display_name: "Woolworths" }],
    },
  ],
  page: 1,
  page_size: 200,
  expected_transaction_count: 2,
};

describe("statement detail page", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(getImportStatement).mockReset();
    vi.mocked(redirect).mockReset();
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
  });

  it("renders the committed summary, read-only rows, and lifecycle controls", async () => {
    vi.mocked(getImportStatement).mockResolvedValue({ ok: true, value: detail });

    render(
      await StatementPage({
        params: Promise.resolve({ id: "statement-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("heading", { level: 1, name: "Statement detail" })).toBeInTheDocument();
    expect(screen.getByText("Statement 2024-01-01 to 2024-01-31")).toBeInTheDocument();
    expect(screen.getByText("Committed row")).toBeInTheDocument();
    expect(screen.getByText("Individually hidden")).toBeInTheDocument();
    expect(screen.getByText("Woolworths")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Hide statement" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Delete statement…" })).toBeInTheDocument();
    expect(getImportStatement).toHaveBeenCalledWith("backend-token", "statement-id", 1, 200);

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Imports" })).toHaveAttribute(
      "aria-current",
      "page",
    );
  });

  it("shows a plain missing-statement state", async () => {
    vi.mocked(getImportStatement).mockResolvedValue({ ok: false, kind: "not_found" });

    render(
      await StatementPage({
        params: Promise.resolve({ id: "missing" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("heading", { name: "Statement unavailable" })).toBeInTheDocument();
    expect(screen.getByText("That statement no longer exists.")).toBeInTheDocument();
  });

  it("shows historical counts, paged active evidence and correction guidance", async () => {
    const reconciliationDetail = {
      ...detail,
      page: 2,
      statement: {
        ...detail.statement,
        source_type: "standard_bank_pdf",
        source_filename: "later.pdf",
        suppressed_count: 1,
        reconciliation: {
          candidates: 2,
          singles: 2,
          ambiguous: 0,
          pairs: 2,
          pending: 0,
          exact: 1,
          confirmed: 1,
        },
        active_decisions: 45,
      },
      evidence_page: 2,
      evidence: [
        {
          slot: 21,
          decision: "match",
          supporting_date: "2026-04-01",
          target: "target-id",
          owner: "owner-id",
          counted_date: "2026-03-31",
        },
        {
          slot: 22,
          decision: "separate",
          supporting_date: "2026-04-02",
          target: null,
          owner: null,
          counted_date: null,
        },
        {
          slot: 23,
          decision: "skip",
          supporting_date: "2026-04-03",
          target: null,
          owner: null,
          counted_date: null,
        },
      ],
    };
    vi.mocked(getImportStatement).mockResolvedValue({ ok: true, value: reconciliationDetail });

    render(
      await StatementPage({
        params: Promise.resolve({ id: "statement-id" }),
        searchParams: Promise.resolve({ page: "2", evidence_page: "2" }),
      }),
    );

    expect(getImportStatement).toHaveBeenCalledWith("backend-token", "statement-id", 2, 200, 2);
    expect(screen.getByText(/Standard Bank PDF · version 1/)).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: "Import-time counts (historical)" }),
    ).toBeInTheDocument();
    expect(
      screen.getByText(
        /1 exact repeat · 1 confirmed match · 2 comparison pairs recorded at import/,
      ),
    ).toBeInTheDocument();
    expect(
      screen.getByRole("heading", { name: "Current active evidence: 45 decisions" }),
    ).toBeInTheDocument();
    expect(screen.getByText(/evidence 21/)).toHaveTextContent(
      "Confirmed match · evidence 21 · incoming date 2026-04-01 · counted on 2026-03-31 in the original statement",
    );
    expect(screen.getByText(/evidence 21/)).toHaveTextContent(
      "incoming date 2026-04-01 · counted on 2026-03-31 in the original statement",
    );
    expect(
      screen.getByRole("link", { name: "counted on 2026-03-31 in the original statement" }),
    ).toHaveAttribute("href", "/imports/owner-id");
    expect(screen.getByText(/evidence 22/)).toHaveTextContent(
      "Kept separate as a new purchase · evidence 22",
    );
    expect(screen.getByText(/evidence 23/)).toHaveTextContent("Skipped · evidence 23");
    expect(screen.getByRole("link", { name: "Previous decisions" })).toHaveAttribute(
      "href",
      "/imports/statement-id?page=2&evidence_page=1",
    );
    expect(screen.getByRole("link", { name: "Next decisions" })).toHaveAttribute(
      "href",
      "/imports/statement-id?page=2&evidence_page=3",
    );
    expect(screen.getByText(/We do not retain uploads/)).toHaveTextContent(
      "without that later file existing activity stays unchanged",
    );
    expect(
      screen.getByText(/leaves existing purchases with their original statement/),
    ).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Correct decisions" })).toHaveAttribute(
      "href",
      "/imports?correct=statement-id",
    );
  });

  it("hides correction guidance and active evidence when the support has no active decisions", async () => {
    vi.mocked(getImportStatement).mockResolvedValue({
      ok: true,
      value: {
        ...detail,
        statement: {
          ...detail.statement,
          suppressed_count: 0,
          reconciliation: {
            candidates: 1,
            singles: 1,
            ambiguous: 0,
            pairs: 1,
            pending: 0,
            exact: 0,
            confirmed: 1,
          },
          active_decisions: 0,
        },
        evidence_page: 1,
        evidence: [],
        rows: [],
        expected_transaction_count: 0,
      },
    });

    render(
      await StatementPage({
        params: Promise.resolve({ id: "statement-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText("Current active evidence: 0 decisions")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Correct decisions" })).toBeNull();
    expect(
      screen.getByText(/already represented by earlier purchases or explicitly skipped/),
    ).toBeInTheDocument();
  });
});
