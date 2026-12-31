import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/transaction-actions", () => ({
  saveTransactionAction: vi.fn(),
  loadTransactionAction: vi.fn(),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  createCategoryAction: vi.fn(),
  createMerchantTagAction: vi.fn(),
}));

import TransactionDetailView from "@/app/transactions/transaction-detail";
import { createCategoryAction, createMerchantTagAction } from "@/lib/server/finance-actions";
import { loadTransactionAction, saveTransactionAction } from "@/lib/server/transaction-actions";
import type { Category, MerchantTag, TransactionDetail } from "@/lib/server/backend-client";

const categories: Category[] = [
  {
    id: "cat-1",
    display_name: "Groceries",
    kind: "Expense",
    is_system: false,
    is_default: false,
    is_archived: false,
    transaction_count: 1,
    created_at: "2024-01-01T00:00:00Z",
    updated_at: "2024-01-01T00:00:00Z",
  },
  {
    id: "cat-2",
    display_name: "Travel",
    kind: "Expense",
    is_system: false,
    is_default: false,
    is_archived: false,
    transaction_count: 0,
    created_at: "2024-01-01T00:00:00Z",
    updated_at: "2024-01-01T00:00:00Z",
  },
];

const tags: MerchantTag[] = [
  {
    id: "tag-suggested",
    display_name: "Suggested Cafe",
    is_archived: false,
    transaction_count: 0,
    created_at: "2024-01-01T00:00:00Z",
    updated_at: "2024-01-01T00:00:00Z",
  },
  {
    id: "tag-assigned",
    display_name: "Assigned",
    is_archived: false,
    transaction_count: 1,
    created_at: "2024-01-01T00:00:00Z",
    updated_at: "2024-01-01T00:00:00Z",
  },
];

function makeDetail(overrides: Partial<TransactionDetail["transaction"]> = {}): TransactionDetail {
  return {
    transaction: {
      id: "txn-1",
      version: 3,
      transaction_date: "2024-01-01",
      description: "Imported row",
      amount: "-12.34",
      currency: "ZAR",
      direction: "out",
      financial_account: {
        id: "acc-1",
        display_name: "Cheque",
        institution: "Example Bank",
        is_archived: false,
      },
      category: {
        id: "cat-1",
        display_name: "Groceries",
        kind: "Expense",
        is_system: false,
        is_archived: false,
      },
      category_confirmed: true,
      merchant_tags: [{ id: "tag-assigned", display_name: "Assigned", is_archived: false }],
      statement_import: {
        id: "stmt-1",
        statement_label: "Statement",
        source_type: "fnb_csv",
        is_hidden: false,
      },
      is_hidden_by_user: false,
      effective_hidden: false,
      hidden_reason: "none",
      ...overrides,
    },
    suggested_tags: [{ id: "tag-suggested", display_name: "Suggested Cafe", is_archived: false }],
    has_more_suggestions: false,
    source_page: 2,
    source_row_number: 7,
  };
}

const savedRow = {
  ...makeDetail().transaction,
  version: 4,
};

describe("transaction detail", () => {
  beforeEach(() => {
    vi.mocked(saveTransactionAction).mockReset();
    vi.mocked(loadTransactionAction).mockReset();
    vi.mocked(createCategoryAction).mockReset();
    vi.mocked(createMerchantTagAction).mockReset();
    vi.mocked(loadTransactionAction).mockResolvedValue({ ok: true, value: makeDetail() });
  });

  it("shows evidence labels for suggested tags and categories", () => {
    const baseDetail = makeDetail({
      category: {
        id: "cat-1",
        display_name: "Uncategorised",
        kind: "Uncategorised",
        is_system: true,
        is_archived: false,
      },
      category_confirmed: false,
    });
    const detail = {
      ...baseDetail,
      suggested_category: {
        id: "cat-2",
        display_name: "Travel",
        kind: "Expense" as const,
        is_system: false,
        is_archived: false,
      },
      suggested_category_evidence: { kind: "alias" as const, used_count: null, total_count: null },
      suggested_tag_evidence: {
        "tag-suggested": { kind: "history" as const, used_count: 3, total_count: 4 },
      },
    };
    render(<TransactionDetailView categories={categories} initialDetail={detail} tags={tags} />);

    expect(screen.getByText(/is suggested — Alias match/)).toBeInTheDocument();
    expect(screen.getByText("Used for 3 of 4 similar transactions")).toBeInTheDocument();
  });

  it("marks an unconfirmed suggested category and applies it only on request", async () => {
    const user = userEvent.setup();
    const detail = {
      ...makeDetail({
        category: {
          id: "cat-1",
          display_name: "Uncategorised",
          kind: "Uncategorised",
          is_system: true,
          is_archived: false,
        },
        category_confirmed: false,
      }),
      suggested_category: {
        id: "cat-2",
        display_name: "Travel",
        kind: "Expense" as const,
        is_system: false,
        is_archived: false,
      },
    };
    render(<TransactionDetailView categories={categories} initialDetail={detail} tags={tags} />);

    expect(screen.getByText("Suggested category, not yet confirmed")).toBeInTheDocument();
    expect(screen.getByLabelText("Category")).toHaveValue("cat-1");
    await user.click(screen.getByRole("button", { name: "Use suggestion" }));
    expect(screen.getByLabelText("Category")).toHaveValue("cat-2");
    expect(saveTransactionAction).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Save classification" }));
    expect(saveTransactionAction).toHaveBeenCalledWith({
      id: "txn-1",
      expected_version: 3,
      changes: { category_id: "cat-2" },
      confirm: undefined,
    });
  });

  it("keeps the advisory category path for a confirmed Uncategorised row", async () => {
    const user = userEvent.setup();
    const baseDetail = makeDetail();
    const detail = {
      ...baseDetail,
      transaction: {
        ...baseDetail.transaction,
        category: {
          id: "cat-1",
          display_name: "Uncategorised",
          kind: "Uncategorised" as const,
          is_system: true,
          is_archived: false,
        },
      },
      suggested_category: {
        id: "cat-2",
        display_name: "Travel",
        kind: "Expense" as const,
        is_system: false,
        is_archived: false,
      },
    };
    render(<TransactionDetailView categories={categories} initialDetail={detail} tags={tags} />);

    await user.click(screen.getByRole("button", { name: "Suggested: Travel" }));
    expect(screen.getByLabelText("Category")).toHaveValue("cat-2");
    expect(saveTransactionAction).not.toHaveBeenCalled();
  });

  it("confirms an unconfirmed category without changing it", async () => {
    const user = userEvent.setup();
    const baseDetail = makeDetail({ category_confirmed: false });
    const detail = {
      ...baseDetail,
      suggested_category: baseDetail.transaction.category,
    };
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: {
          ...detail.transaction,
          category_confirmed: true,
          version: 4,
        },
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    render(<TransactionDetailView categories={categories} initialDetail={detail} tags={tags} />);

    await user.click(screen.getByRole("button", { name: "Confirm current" }));
    expect(saveTransactionAction).toHaveBeenCalledWith({
      id: "txn-1",
      expected_version: 3,
      changes: { confirm_category: true },
      confirm: undefined,
    });
  });

  it("keeps imported source read-only and requires explicit suggestion acceptance", async () => {
    const user = userEvent.setup();
    const onSaved = vi.fn();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: savedRow,
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    render(
      <TransactionDetailView
        categories={categories}
        initialDetail={makeDetail()}
        onSaved={onSaved}
        tags={tags}
      />,
    );

    expect(screen.getByText("Imported row")).toBeInTheDocument();
    expect(screen.getByText("-12.34 ZAR")).toBeInTheDocument();
    expect(screen.getByText(/Row 7 · page 2/)).toBeInTheDocument();
    expect(screen.queryByLabelText("Description")).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: /Suggested: Suggested Cafe — add/ }));
    expect(saveTransactionAction).toHaveBeenCalledWith({
      id: "txn-1",
      expected_version: 3,
      changes: { add_tag_ids: ["tag-suggested"] },
      confirm: undefined,
    });
    expect(onSaved).toHaveBeenCalled();
  });

  it("sends the displayed version for a category change", async () => {
    const user = userEvent.setup();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: { ...savedRow, category: { ...savedRow.category, id: "cat-2" } },
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), "cat-2");
    await user.click(screen.getByRole("button", { name: "Save classification" }));

    expect(saveTransactionAction).toHaveBeenCalledWith({
      id: "txn-1",
      expected_version: 3,
      changes: { category_id: "cat-2" },
      confirm: undefined,
    });
  });

  it("disables classification when inventory loading failed", () => {
    render(
      <TransactionDetailView
        categories={categories}
        classificationDisabled
        initialDetail={makeDetail()}
        tags={tags}
      />,
    );

    expect(screen.getByText(/Categories or tags did not load/i)).toBeInTheDocument();
    expect(screen.getByLabelText("Category")).toBeDisabled();
    expect(screen.getByLabelText("New tag name for Imported row")).toBeDisabled();
    expect(
      screen.getByRole("button", { name: "Create and add a tag for Imported row" }),
    ).toBeDisabled();
    expect(screen.getByLabelText("New category name for Imported row")).toBeDisabled();
    expect(
      screen.getByRole("button", { name: "Create and add a category for Imported row" }),
    ).toBeDisabled();
    expect(screen.getByRole("button", { name: /Suggested: Suggested Cafe — add/ })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Save classification" })).toBeDisabled();
  });

  it("creates a tag inline and stages it as a pending addition", async () => {
    const user = userEvent.setup();
    vi.mocked(createMerchantTagAction).mockResolvedValue({
      ok: true,
      message: "Tag created.",
      value: {
        id: "tag-new",
        display_name: "Landlord",
        is_archived: false,
        transaction_count: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
      },
    });
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: {
          ...savedRow,
          merchant_tags: [
            ...savedRow.merchant_tags,
            { id: "tag-new", display_name: "Landlord", is_archived: false },
          ],
        },
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.type(screen.getByLabelText("New tag name for Imported row"), "Landlord");
    await user.click(screen.getByRole("button", { name: "Create and add a tag for Imported row" }));

    await waitFor(() => expect(createMerchantTagAction).toHaveBeenCalledTimes(1));
    const createdAt = vi.mocked(createMerchantTagAction).mock.calls[0][0];
    expect(createdAt.get("display_name")).toBe("Landlord");
    expect(
      await screen.findByRole("button", { name: "Remove pending tag Landlord" }),
    ).toBeInTheDocument();
    expect(screen.getByText(/Tag “Landlord” created and added/)).toBeInTheDocument();
    expect(saveTransactionAction).not.toHaveBeenCalled();

    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save classification" })).toBeEnabled(),
    );
    await user.click(screen.getByRole("button", { name: "Save classification" }));
    await waitFor(() =>
      expect(saveTransactionAction).toHaveBeenCalledWith(
        expect.objectContaining({
          id: "txn-1",
          expected_version: 3,
          changes: { add_tag_ids: ["tag-new"] },
        }),
      ),
    );
  });

  it("creates a category with the default kind and selects it for the next save", async () => {
    const user = userEvent.setup();
    vi.mocked(createCategoryAction).mockResolvedValue({
      ok: true,
      message: "Category created.",
      value: {
        id: "cat-new",
        display_name: "Alcohol and tobacco",
        kind: "Expense",
        is_system: false,
        is_default: false,
        is_archived: false,
        transaction_count: 0,
        created_at: "2026-01-01T00:00:00Z",
        updated_at: "2026-01-01T00:00:00Z",
      },
    });
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: {
          ...savedRow,
          category: {
            id: "cat-new",
            display_name: "Alcohol and tobacco",
            kind: "Expense",
            is_system: false,
            is_archived: false,
          },
        },
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    expect(screen.getByLabelText("New category kind for Imported row")).toHaveValue("Expense");
    await user.type(
      screen.getByLabelText("New category name for Imported row"),
      "Alcohol and tobacco",
    );
    await user.click(
      screen.getByRole("button", { name: "Create and add a category for Imported row" }),
    );

    await waitFor(() => expect(createCategoryAction).toHaveBeenCalledTimes(1));
    const createdAt = vi.mocked(createCategoryAction).mock.calls[0][0];
    expect(createdAt.get("display_name")).toBe("Alcohol and tobacco");
    expect(createdAt.get("kind")).toBe("Expense");
    expect(
      await screen.findByRole("option", { name: "Alcohol and tobacco (Expense)" }),
    ).toBeInTheDocument();
    expect(screen.getByLabelText("Category")).toHaveValue("cat-new");
    expect(
      screen.getByText(/Category “Alcohol and tobacco” created and selected/),
    ).toBeInTheDocument();
    expect(saveTransactionAction).not.toHaveBeenCalled();

    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save classification" })).toBeEnabled(),
    );
    await user.click(screen.getByRole("button", { name: "Save classification" }));
    await waitFor(() =>
      expect(saveTransactionAction).toHaveBeenCalledWith(
        expect.objectContaining({
          id: "txn-1",
          expected_version: 3,
          changes: { category_id: "cat-new" },
        }),
      ),
    );
  });

  it("defaults a new category to Income for money-in transactions", () => {
    const detail = makeDetail({ direction: "in", amount: "12.34" });
    render(<TransactionDetailView categories={categories} initialDetail={detail} tags={tags} />);

    expect(screen.getByLabelText("New category kind for Imported row")).toHaveValue("Income");
  });

  it("shows the duplicate-name refusal without staging a new tag", async () => {
    const user = userEvent.setup();
    vi.mocked(createMerchantTagAction).mockResolvedValue({
      ok: false,
      message: "A category or tag with that name already exists.",
      errorKind: "duplicate_name",
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.type(screen.getByLabelText("New tag name for Imported row"), "Landlord");
    await user.click(screen.getByRole("button", { name: "Create and add a tag for Imported row" }));

    expect(
      await screen.findByText("A category or tag with that name already exists."),
    ).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Remove pending tag Landlord" }),
    ).not.toBeInTheDocument();
    expect(saveTransactionAction).not.toHaveBeenCalled();
  });

  it("keeps a pending tag addition visible and removable before saving", async () => {
    const user = userEvent.setup();
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.click(screen.getByRole("button", { name: "Add Suggested Cafe" }));
    expect(
      screen.getByRole("button", { name: "Remove pending tag Suggested Cafe" }),
    ).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Remove pending tag Suggested Cafe" }));
    expect(
      screen.queryByRole("button", { name: "Remove pending tag Suggested Cafe" }),
    ).not.toBeInTheDocument();
    expect(saveTransactionAction).not.toHaveBeenCalled();
  });

  it("does not claim a refresh when a conflict cannot reload the row", async () => {
    const user = userEvent.setup();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: false,
      kind: "version_conflict",
      message: "This transaction changed since you loaded it.",
    });
    vi.mocked(loadTransactionAction).mockResolvedValue({
      ok: false,
      kind: "unavailable",
      message: "Unavailable.",
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), "cat-2");
    await user.click(screen.getByRole("button", { name: "Save classification" }));

    expect(
      await screen.findByText(/^The latest values could not be reloaded\./),
    ).toBeInTheDocument();
    expect(screen.queryByText(/latest values have been refreshed/i)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save classification" })).toBeDisabled();

    vi.mocked(loadTransactionAction).mockResolvedValue({ ok: true, value: makeDetail() });
    await user.click(screen.getByRole("button", { name: "Reload transaction" }));
    expect(await screen.findByText("Latest transaction values loaded.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save classification" })).toBeEnabled();
  });

  it("retires a standalone detail when a save reports deletion", async () => {
    const user = userEvent.setup();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: false,
      kind: "not_found",
      message: "Not found.",
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), "cat-2");
    await user.click(screen.getByRole("button", { name: "Save classification" }));

    expect(
      await screen.findByRole("heading", { name: "Transaction no longer available" }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Save classification" })).not.toBeInTheDocument();
  });

  it("reports terminal unavailability when a save targets a deleted row", async () => {
    const user = userEvent.setup();
    const onUnavailable = vi.fn();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: false,
      kind: "not_found",
      message: "Not found.",
    });
    render(
      <TransactionDetailView
        categories={categories}
        initialDetail={makeDetail()}
        onUnavailable={onUnavailable}
        tags={tags}
      />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), "cat-2");
    await user.click(screen.getByRole("button", { name: "Save classification" }));

    await waitFor(() => expect(onUnavailable).toHaveBeenCalledTimes(1));
    expect(saveTransactionAction).toHaveBeenCalledTimes(1);
  });

  it("keeps the authoritative saved row when the detail refresh fails", async () => {
    const user = userEvent.setup();
    const saved = {
      ...savedRow,
      category: { ...savedRow.category, id: "cat-2", display_name: "Travel" },
    };
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: true,
      value: {
        transaction: saved,
        selected_count: 1,
        changed_count: 1,
        unchanged_count: 0,
      },
    });
    vi.mocked(loadTransactionAction).mockResolvedValue({
      ok: false,
      kind: "unavailable",
      message: "Unavailable.",
    });
    render(
      <TransactionDetailView categories={categories} initialDetail={makeDetail()} tags={tags} />,
    );

    await user.selectOptions(screen.getByLabelText("Category"), "cat-2");
    await user.click(screen.getByRole("button", { name: "Save classification" }));

    expect(await screen.findByText(/could not be refreshed/i)).toBeInTheDocument();
    expect(screen.getByText(/version 4/)).toBeInTheDocument();
    expect((screen.getByLabelText("Category") as HTMLSelectElement).value).toBe("cat-2");
    expect(screen.getByRole("button", { name: "Save classification" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Reload transaction" })).toBeInTheDocument();
  });

  it("explains a hidden parent and disables individual restore", () => {
    render(
      <TransactionDetailView
        categories={categories}
        initialDetail={makeDetail({
          statement_import: {
            id: "stmt-1",
            statement_label: "Statement",
            source_type: "fnb_csv",
            is_hidden: true,
          },
          is_hidden_by_user: true,
          effective_hidden: true,
          hidden_reason: "both",
        })}
        tags={tags}
      />,
    );

    expect(screen.getByText(/This statement is hidden/)).toBeInTheDocument();
    expect(
      screen
        .getAllByRole("link", { name: "Statement" })
        .some((link) => link.getAttribute("href") === "/imports/stmt-1"),
    ).toBe(true);
    expect(screen.getByRole("button", { name: "Restore transaction…" })).toBeDisabled();
  });

  it("surfaces owned statement links when a restore is refused", async () => {
    const user = userEvent.setup();
    vi.mocked(saveTransactionAction).mockResolvedValue({
      ok: false,
      kind: "parent_hidden",
      message: "Restore the parent statement first.",
      details: { statements: [{ id: "stmt-1", statement_label: "Statement" }] },
    });
    render(
      <TransactionDetailView
        categories={categories}
        initialDetail={makeDetail({
          is_hidden_by_user: true,
          effective_hidden: true,
          hidden_reason: "individual",
        })}
        tags={tags}
      />,
    );

    await user.click(screen.getByRole("button", { name: "Restore transaction…" }));
    await user.click(screen.getByRole("button", { name: "Restore transaction" }));

    expect(await screen.findByText("Restore the parent statement first.")).toBeInTheDocument();
    const alert = screen.getByRole("alert");
    expect(alert).toHaveTextContent("Restore the parent statement first.");
    expect(within(alert).getByRole("link", { name: "Statement" })).toHaveAttribute(
      "href",
      "/imports/stmt-1",
    );
  });
});
