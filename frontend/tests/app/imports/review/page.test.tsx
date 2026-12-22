import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { act } from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  getImportReview: vi.fn(),
  listCategories: vi.fn(),
  listMerchantTags: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

vi.mock("@/lib/server/import-actions", () => ({
  abandonImportReviewAction: vi.fn(),
  commitImportReviewAction: vi.fn(),
  patchImportReviewAction: vi.fn(),
  queryImportReviewAction: vi.fn(),
  refreshImportReviewAction: vi.fn(),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  createMerchantTagAction: vi.fn(),
}));

import { redirect } from "next/navigation";

import ReviewPage from "@/app/imports/review/[id]/page";
import { auth } from "@/auth";
import { testRouter } from "../../../../vitest.setup";

import {
  getCurrentAccount,
  getImportReview,
  listCategories,
  listMerchantTags,
} from "@/lib/server/backend-client";
import { endSessionAction } from "@/lib/server/account-actions";
import { createMerchantTagAction } from "@/lib/server/finance-actions";
import {
  abandonImportReviewAction,
  commitImportReviewAction,
  patchImportReviewAction,
  queryImportReviewAction,
  refreshImportReviewAction,
} from "@/lib/server/import-actions";
import type { ImportActionResult } from "@/lib/server/import-actions";
import { saveCommitTuple } from "@/app/imports/review/[id]/commit-tuple";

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

const summary = {
  id: "review-id",
  financial_account_id: "financial-account-id",
  source_kind: "fnb_csv",
  start_date: "2024-01-01",
  end_date: "2024-01-31",
  version: 3,
  status: "Prepared",
  expires_at: "2030-01-02T00:00:00.0000000Z",
  total_rows: 4,
  imported_count: 2,
  suppressed_count: 1,
  skipped_count: 1,
  invalid_unskipped_count: 1,
  within_file_pending_count: 1,
  possible_duplicate_count: 1,
  exact_override_count: 0,
  categorised_count: 0,
  statement_override: false,
  statement_override_count: 0,
  summary_hash: "hash",
};

const rows = [
  {
    row_id: "row-1",
    source_line: 8,
    source_page: null,
    source_row_number: 1,
    raw_values: { date: "2024/01/02", amount: "-10.00", description: "Woolworths groceries" },
    transaction_date: "2024-01-02",
    description: "Woolworths groceries",
    amount: "-10.00",
    validation_codes: [],
    warnings: [],
    duplicate_state: "none",
    duplicate_reasons: [],
    matching_import_ids: [],
    near_candidates: [],
    near_candidate_total: 0,
    within_file_group: null,
    within_file_state: "none",
    skip: false,
    override: false,
    suggested_tag_ids: ["tag-id"],
    selected_tag_ids: [],
    suggested_category_id: null,
    selected_category_id: null,
    category_decided: false,
  },
  {
    row_id: "row-2",
    source_line: 9,
    source_page: null,
    source_row_number: 2,
    raw_values: { date: "2024/01/03", amount: "bad", description: "Broken amount" },
    transaction_date: "2024-01-03",
    description: "Broken amount",
    amount: null,
    validation_codes: ["invalid_amount"],
    warnings: [],
    duplicate_state: "none",
    duplicate_reasons: [],
    matching_import_ids: [],
    near_candidates: [],
    near_candidate_total: 0,
    within_file_group: null,
    within_file_state: "none",
    skip: false,
    override: false,
    suggested_tag_ids: [],
    selected_tag_ids: [],
    suggested_category_id: null,
    selected_category_id: null,
    category_decided: false,
  },
  {
    row_id: "row-3",
    source_line: 10,
    source_page: null,
    source_row_number: 3,
    raw_values: { date: "2024/01/04", amount: "-11.00", description: "Existing coffee" },
    transaction_date: "2024-01-04",
    description: "Existing coffee",
    amount: "-11.00",
    validation_codes: [],
    warnings: [],
    duplicate_state: "suppressed",
    duplicate_reasons: ["existing_occurrence"],
    matching_import_ids: ["import-id"],
    near_candidates: [],
    near_candidate_total: 0,
    within_file_group: null,
    within_file_state: "none",
    skip: false,
    override: false,
    suggested_tag_ids: [],
    selected_tag_ids: ["tag-id"],
    suggested_category_id: null,
    selected_category_id: null,
    category_decided: false,
  },
  {
    row_id: "row-4",
    source_line: 11,
    source_page: null,
    source_row_number: 4,
    raw_values: { date: "2024/01/05", amount: "-12.00", description: "Same coffee" },
    transaction_date: "2024-01-05",
    description: "Same coffee",
    amount: "-12.00",
    validation_codes: [],
    warnings: [],
    duplicate_state: "within_file",
    duplicate_reasons: ["within_file"],
    matching_import_ids: [],
    near_candidates: [],
    near_candidate_total: 0,
    within_file_group: "group-1",
    within_file_state: "pending",
    skip: false,
    override: false,
    suggested_tag_ids: [],
    selected_tag_ids: [],
    suggested_category_id: null,
    selected_category_id: null,
    category_decided: false,
  },
];

const extraRow = {
  ...rows[0],
  row_id: "row-5",
  source_line: 12,
  source_row_number: 5,
  raw_values: { date: "2024/01/06", amount: "-13.00", description: "Plain coffee" },
  transaction_date: "2024-01-06",
  description: "Plain coffee",
  amount: "-13.00",
  suggested_tag_ids: [],
  selected_tag_ids: [],
};

const sparRow = {
  ...rows[0],
  row_id: "row-6",
  source_line: 13,
  source_row_number: 6,
  raw_values: { date: "2024/01/07", amount: "-14.00", description: "Spar Menlyn" },
  transaction_date: "2024-01-07",
  description: "Spar Menlyn",
  amount: "-14.00",
  suggested_tag_ids: [],
  selected_tag_ids: [],
};

const sparRowTwo = {
  ...sparRow,
  row_id: "row-7",
  source_line: 14,
  source_row_number: 7,
  raw_values: { date: "2024/01/08", amount: "-15.00", description: "SuperSpar Dely Road" },
  transaction_date: "2024-01-08",
  description: "SuperSpar Dely Road",
  amount: "-15.00",
};

const tag = {
  id: "tag-id",
  display_name: "Woolworths",
  is_archived: false,
  transaction_count: 0,
  created_at: "2026-01-01T00:00:00Z",
  updated_at: "2026-01-01T00:00:00Z",
};

const groceries = {
  id: "cat-groceries",
  display_name: "Groceries",
  kind: "Expense" as const,
  is_system: false,
  is_default: false,
  is_archived: false,
  transaction_count: 1,
  created_at: "2024-01-01T00:00:00Z",
  updated_at: "2024-01-01T00:00:00Z",
};

const travel = {
  ...groceries,
  id: "cat-travel",
  display_name: "Travel",
};

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe("import review page", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    window.sessionStorage.clear();
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(getImportReview).mockReset();
    vi.mocked(listMerchantTags).mockReset();
    vi.mocked(listCategories).mockReset();
    vi.mocked(createMerchantTagAction).mockReset();
    vi.mocked(endSessionAction).mockReset();
    vi.mocked(patchImportReviewAction).mockReset();
    vi.mocked(queryImportReviewAction).mockReset();
    vi.mocked(commitImportReviewAction).mockReset();
    vi.mocked(refreshImportReviewAction).mockReset();
    vi.mocked(abandonImportReviewAction).mockReset();
    vi.mocked(redirect).mockReset();
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [tag] },
    });
  });

  it("renders read-only rows, blockers, suggestions, and duplicate controls", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("heading", { level: 1, name: "Import review" })).toBeInTheDocument();
    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Broken amount").length).toBeGreaterThan(0);
    expect(screen.getByText("Matches an existing occurrence")).toBeInTheDocument();
    expect(screen.getByText("Keep all in group")).toBeInTheDocument();
    expect(screen.getByText("Add Woolworths")).toBeInTheDocument();
    expect(
      screen.getByText("Invalid rows must be marked as skipped before committing."),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Imports" })).toHaveAttribute(
      "aria-current",
      "page",
    );
  });

  it("places page numbers and sorting above the review table", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const pages = screen.getByRole("navigation", { name: "Review pages" });
    const table = screen.getByRole("table", { name: "Import review rows" });
    expect(pages.compareDocumentPosition(table) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(within(pages).getByLabelText("Sort by date")).toHaveValue("asc");
    expect(within(pages).getByLabelText("Rows per page")).toHaveValue("50");
    expect(
      within(pages).getByText(/rows currently included across the review/),
    ).toBeInTheDocument();
  });

  it("creates a tag inline and assigns it to the row", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });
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
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const row = screen.getAllByText("Woolworths groceries")[0].closest("tr");
    expect(row).not.toBeNull();
    await user.type(
      within(row as HTMLElement).getByLabelText("New tag name for row 1"),
      "Landlord",
    );
    await user.click(within(row as HTMLElement).getByRole("button", { name: /Create and add/ }));

    await waitFor(() => expect(createMerchantTagAction).toHaveBeenCalledTimes(1));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-1", selected_tag_ids: ["tag-new"] }],
        undefined,
      ),
    );
  });

  it("applies a skip decision without reloading the whole review", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, skipped_count: summary.skipped_count + 1, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const row = screen.getAllByText("Woolworths groceries")[0].closest("tr");
    expect(row).not.toBeNull();
    await user.click(within(row as HTMLElement).getByRole("checkbox", { name: "Skip row 1" }));

    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));
    expect(within(row as HTMLElement).getByRole("checkbox", { name: "Skip row 1" })).toBeChecked();
    expect(testRouter.refresh).not.toHaveBeenCalled();
  });

  it("starts invalid and suppressed rows skipped and includes a suppressed row when unticked", async () => {
    const user = userEvent.setup();
    const defaultSkippedRows = rows.map((row) =>
      row.row_id === "row-2" || row.row_id === "row-3" ? { ...row, skip: true } : row,
    );
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, invalid_unskipped_count: 0 },
        page: { rows: defaultSkippedRows, total: 4, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, invalid_unskipped_count: 0, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const invalidRow = screen.getAllByText("Broken amount")[0].closest("tr") as HTMLElement;
    const suppressedRow = screen.getAllByText("Existing coffee")[0].closest("tr") as HTMLElement;
    expect(within(invalidRow).getByRole("checkbox", { name: "Skip row 2" })).toBeChecked();
    expect(within(suppressedRow).getByRole("checkbox", { name: "Skip row 3" })).toBeChecked();

    await user.click(within(suppressedRow).getByRole("checkbox", { name: "Skip row 3" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-3", skip: false, override: true }],
        undefined,
      ),
    );
  });

  it("does not block commit for a skipped pending repeat row", async () => {
    const skippedRows = rows.map((row) =>
      row.row_id === "row-2" || row.row_id === "row-4" ? { ...row, skip: true } : row,
    );
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, invalid_unskipped_count: 0, within_file_pending_count: 0 },
        page: { rows: skippedRows, total: 4, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const repeatRow = screen.getAllByText("Same coffee")[0].closest("tr") as HTMLElement;
    expect(within(repeatRow).getByRole("checkbox", { name: "Skip row 4" })).toBeChecked();
    expect(within(repeatRow).queryByText("Blocks import")).not.toBeInTheDocument();
    expect(screen.queryByText(/Repeated-row group/)).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
  });

  it("marks possible duplicates in the row status", async () => {
    const nearCandidate = {
      candidate_id: "candidate-id",
      source: "existing",
      import_id: "import-id",
      transaction_date: "2026-10-27",
      amount: "-1029.26",
      description: "AE GARFONTEIN 410586*6466 24 OCT",
      similarity: 0.91,
      reasons: ["near_description", "same_amount"],
    };
    const possibleRow = {
      ...rows[0],
      duplicate_state: "none",
      duplicate_reasons: ["near_description"],
      near_candidates: [nearCandidate],
      near_candidate_total: 1,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [possibleRow, rows[1]], total: 2, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText("Possible duplicate")).toBeInTheDocument();
  });

  it("loads only possible duplicates when the filter is enabled", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ duplicates: "possible" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      true,
      false,
      false,
      false,
    );
    expect(screen.getByRole("checkbox", { name: /Possible duplicates only/ })).toBeChecked();
  });

  it("filters the review to rows with no tags", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ untagged: "true" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      true,
      false,
      false,
    );
    expect(screen.getByRole("checkbox", { name: "No tags only" })).toBeChecked();
  });

  it("filters rows by description through the private query action", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: { summary, page: { rows: [sparRow], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ untagged: "true" }),
      }),
    );

    await user.type(screen.getByLabelText("Filter description"), "  Spar  ");
    await user.click(screen.getByRole("button", { name: "Filter" }));

    expect(queryImportReviewAction).toHaveBeenCalledWith("review-id", {
      page: 1,
      page_size: 50,
      sort_direction: "asc",
      untagged: true,
      description: "Spar",
    });
    await waitFor(() => expect(screen.getAllByText("Spar Menlyn").length).toBeGreaterThan(0));
    expect(screen.getByText(/Showing 1 row whose description contains “Spar”/)).toBeInTheDocument();
    expect(testRouter.push).not.toHaveBeenCalled();
    expect(getImportReview).toHaveBeenCalledTimes(1);
    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      true,
      false,
      false,
    );
  });

  it("paginates and clears the private description filter in memory", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    const pagedSummary = {
      ...summary,
      total_rows: 51,
      imported_count: 51,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      possible_duplicate_count: 0,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary: pagedSummary, page: { rows, total: 51, page: 1, page_size: 50 } },
    });
    vi.mocked(queryImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        review: {
          summary: pagedSummary,
          page: { rows: [sparRow], total: 51, page: 1, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        review: {
          summary: pagedSummary,
          page: { rows: [sparRowTwo], total: 51, page: 2, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        review: {
          summary: pagedSummary,
          page: { rows, total: 51, page: 1, page_size: 50 },
        },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.type(screen.getByLabelText("Filter description"), "spar");
    await user.click(screen.getByRole("button", { name: "Filter" }));
    await waitFor(() => expect(queryImportReviewAction).toHaveBeenCalledTimes(1));

    const pages = screen.getByRole("navigation", { name: "Review pages" });
    await user.click(within(pages).getByRole("button", { name: "2" }));
    expect(queryImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", {
      page: 2,
      page_size: 50,
      sort_direction: "asc",
      description: "spar",
    });
    await waitFor(() =>
      expect(screen.getAllByText("SuperSpar Dely Road").length).toBeGreaterThan(0),
    );

    await user.click(screen.getByRole("button", { name: "Clear description filter" }));
    expect(queryImportReviewAction).toHaveBeenNthCalledWith(3, "review-id", {
      page: 1,
      page_size: 50,
      sort_direction: "asc",
    });
    await waitFor(() => expect(screen.getByLabelText("Filter description")).toHaveValue(""));
    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    expect(within(pages).getByRole("link", { name: "2" })).toBeInTheDocument();
    expect(testRouter.push).not.toHaveBeenCalled();
  });

  it("rejects a description filter longer than the backend bound without sending it", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    fireEvent.change(screen.getByLabelText("Filter description"), {
      target: { value: "a".repeat(201) },
    });
    await user.click(screen.getByRole("button", { name: "Filter" }));

    expect(queryImportReviewAction).not.toHaveBeenCalled();
    expect(screen.getByRole("alert")).toHaveTextContent(
      "Description filter must be 200 characters or fewer.",
    );
  });

  it("expands and collapses the duplicate details for a row", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const row = screen.getAllByText("Existing coffee")[0].closest("tr");
    expect(row).not.toBeNull();
    expect(screen.getByText("Matches an existing occurrence")).not.toBeVisible();

    await user.click(
      within(row as HTMLElement).getByRole("button", { name: "Show details for row 3" }),
    );

    expect(
      within(row as HTMLElement).getByRole("button", { name: "Hide details for row 3" }),
    ).toBeInTheDocument();
    expect(screen.getByText("Matches an existing occurrence")).toBeVisible();

    await user.click(
      within(row as HTMLElement).getByRole("button", { name: "Hide details for row 3" }),
    );
    expect(screen.getByText("Matches an existing occurrence")).not.toBeVisible();
  });

  it("replaces the visible rows when navigating to another page", async () => {
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[0]], total: 2, page: 1, page_size: 1 } },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[1]], total: 2, page: 2, page_size: 1 } },
      });

    const first = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "1", page_size: "25" }),
      }),
    );
    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    expect(screen.getByText("Row 1")).toBeInTheDocument();

    first.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "25" }),
      }),
    );

    expect(screen.getAllByText("Broken amount").length).toBeGreaterThan(0);
    expect(screen.getByText("Row 2")).toBeInTheDocument();
    expect(screen.queryByText("Woolworths groceries")).not.toBeInTheDocument();
  });

  it("loads the review page size requested in the query string", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 25 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page_size: "25" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      25,
      "asc",
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Rows per page")).toHaveValue("25");
  });

  it("offers 150 and 200 rows per page", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 200 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page_size: "200" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      200,
      "asc",
      false,
      false,
      false,
      false,
    );
    const select = screen.getByLabelText("Rows per page");
    expect(select).toHaveValue("200");
    expect(within(select).getByRole("option", { name: "150" })).toBeInTheDocument();
    expect(within(select).getByRole("option", { name: "200" })).toBeInTheDocument();
  });

  it("defaults to the oldest transaction first", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Sort by date")).toHaveValue("asc");
  });

  it("flags rows that block import", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const flags = screen.getAllByText("Blocks import");
    expect(flags).toHaveLength(2);
    expect(flags[0].closest("tr")).toHaveTextContent("Broken amount");
    expect(flags[1].closest("tr")).toHaveTextContent("Same coffee");
  });

  it("filters to repeats in file", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ repeats: "file" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      false,
      true,
      false,
    );
    expect(screen.getByRole("checkbox", { name: "Repeats in file only" })).toBeChecked();
  });

  it("excludes duplicate rows", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ duplicates: "exclude" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      false,
      false,
      true,
    );
    expect(screen.getByRole("checkbox", { name: "Exclude duplicates" })).toBeChecked();
  });

  it("wires repeat and exclusion filters into the review URL", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("checkbox", { name: "Repeats in file only" }));
    expect(testRouter.push.mock.calls[0][0]).toContain("repeats=file");
    expect(testRouter.push.mock.calls[0][0]).toContain("sort_direction=asc");

    await user.click(screen.getByRole("checkbox", { name: /Possible duplicates only/ }));
    await user.click(screen.getByRole("checkbox", { name: "Exclude duplicates" }));
    const lastCall = testRouter.push.mock.calls.at(-1)?.[0] as string;
    expect(lastCall).toContain("duplicates=exclude");
    expect(lastCall).not.toContain("duplicates=possible");
  });

  it("loads the review in the requested date order", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ sort_direction: "desc" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "desc",
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Sort by date")).toHaveValue("desc");
  });

  it("falls back to 50 rows per page for an unsupported size", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page_size: "1000" }),
      }),
    );

    expect(getImportReview).toHaveBeenCalledWith(
      "backend-token",
      "review-id",
      1,
      50,
      "asc",
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Rows per page")).toHaveValue("50");
  });

  it("removes a row that stops matching the untagged filter", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ untagged: "true" }),
      }),
    );

    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    await user.click(screen.getByRole("button", { name: "Add Woolworths" }));

    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(screen.queryAllByText("Woolworths groceries")).toHaveLength(0));
    await waitFor(() => expect(testRouter.refresh).toHaveBeenCalledTimes(1));
  });

  it("refreshes the possible-duplicates view after a group decision", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[3]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ duplicates: "possible" }),
      }),
    );

    expect(screen.getByText("Row 1")).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Show details for row 1" }));
    await user.click(screen.getByRole("button", { name: "Keep all in group" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-4", within_file_group: "group-1", within_file_action: "keep_all" }],
        undefined,
      ),
    );
    await waitFor(() => expect(testRouter.refresh).toHaveBeenCalledTimes(1));
  });

  it("explains that repeated-row groups block commit", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          invalid_unskipped_count: 0,
          within_file_pending_count: 3,
          imported_count: 2,
          suppressed_count: 0,
          skipped_count: 2,
        },
        page: { rows, total: 4, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(screen.getByText(/3 repeated-row groups still need a decision/)).toBeInTheDocument();
  });

  it("explains when nothing would be imported", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          imported_count: 0,
          suppressed_count: 0,
          skipped_count: 4,
        },
        page: { rows, total: 4, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(screen.getByText(/Nothing will be imported yet/)).toBeInTheDocument();
  });

  it("shows and edits an unconfirmed suggested category", async () => {
    const user = userEvent.setup();
    const groceries = {
      id: "cat-groceries",
      display_name: "Groceries",
      kind: "Expense" as const,
      is_system: false,
      is_default: false,
      is_archived: false,
      transaction_count: 1,
      created_at: "2024-01-01T00:00:00Z",
      updated_at: "2024-01-01T00:00:00Z",
    };
    const travel = {
      ...groceries,
      id: "cat-travel",
      display_name: "Travel",
    };
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
      suggested_tag_evidence: {
        "tag-id": { kind: "tag_name" as const, used_count: null, total_count: null },
      },
      suggested_category_evidence: { kind: "history" as const, used_count: 6, total_count: 8 },
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 1, categorised_count: 1 },
        page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, imported_count: 1, categorised_count: 1, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText("Suggested · Used for 6 of 8 similar transactions"),
    ).toBeInTheDocument();
    expect(screen.getByText("Matched tag name in description")).toBeInTheDocument();
    await user.selectOptions(screen.getByLabelText("Category for row 1"), travel.id);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenLastCalledWith(
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: travel.id }],
        undefined,
      ),
    );

    await user.click(screen.getAllByRole("button", { name: "Clear" })[0]);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenLastCalledWith(
        "review-id",
        4,
        [{ row_id: "row-1", selected_category_id: null }],
        undefined,
      ),
    );

    await user.click(screen.getByRole("button", { name: "Restore suggestion" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenLastCalledWith(
        "review-id",
        4,
        [{ row_id: "row-1", reset_category_to_suggestion: true }],
        undefined,
      ),
    );
  });

  it("uses global summary blockers even when the current page has no invalid rows", async () => {
    const pageRows = [rows[0], rows[2]];
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 2,
          imported_count: 1,
          suppressed_count: 1,
          skipped_count: 0,
          invalid_unskipped_count: 1,
          within_file_pending_count: 0,
        },
        page: { rows: pageRows, total: 2, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText("Invalid rows must be marked as skipped before committing."),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
  });

  it("distinguishes a category-list failure from a missing category", async () => {
    vi.mocked(listCategories).mockResolvedValue({ ok: false, kind: "unavailable" });
    const selectedRow = {
      ...rows[0],
      suggested_category_id: "cat-1",
      selected_category_id: "cat-1",
      category_decided: true,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, categorised_count: 1 },
        page: { rows: [selectedRow], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText(/Categories could not be loaded. Category choices are disabled/),
    ).toBeInTheDocument();
    expect(screen.getByText("Category list unavailable")).toBeInTheDocument();
    expect(screen.queryByText("Unavailable category")).not.toBeInTheDocument();
    expect(screen.getByLabelText("Category for row 1")).toBeDisabled();
  });

  it("accepts the displayed suggestion UUID rather than the row's current selection", async () => {
    const user = userEvent.setup();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: travel.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 1, categorised_count: 1 },
        page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, imported_count: 1, categorised_count: 1, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const row = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    await user.click(within(row).getByRole("button", { name: "Accept Groceries for row 1" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: "cat-groceries" }],
        undefined,
      ),
    );
    expect(testRouter.refresh).not.toHaveBeenCalled();
    expect(within(row).getByText("Saved for import")).toBeInTheDocument();
  });

  it("does not save a category for selection or opening the chooser alone", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    expect(screen.getByText(/Row 1 — Woolworths groceries/)).toBeInTheDocument();
    expect(patchImportReviewAction).not.toHaveBeenCalled();
  });

  it("keeps the quick chooser open and advances to the next undecided row", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    expect(patchImportReviewAction).not.toHaveBeenCalled();
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        1,
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: "cat-groceries" }],
        undefined,
      ),
    );
    const secondCategory = screen.getByRole("button", { name: "Assign Travel to row 2" });
    await waitFor(() => expect(secondCategory).toBeEnabled());
    await user.click(secondCategory);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-5", selected_category_id: "cat-travel" }],
        undefined,
      ),
    );
    expect(testRouter.push).not.toHaveBeenCalled();
  });

  it("ignores a rapid category activation while the first assignment is in flight", async () => {
    const user = userEvent.setup();
    const first = deferred<ImportActionResult>();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(first.promise);

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Travel to row 1" }));
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    await act(async () => {
      first.resolve({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      });
    });
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Assign Travel to row 2" })).toBeInTheDocument(),
    );

    const row = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    expect(within(row).getByText("Saved for import")).toBeInTheDocument();
    expect(within(row).queryByText("Travel")).not.toBeInTheDocument();
  });

  it("keeps explicit off-page selections across page and filter changes", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary,
          page: { rows: [rows[0]], total: 2, page: 1, page_size: 1 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary,
          page: { rows: [extraRow], total: 2, page: 2, page_size: 1 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary,
          page: { rows: [extraRow], total: 1, page: 2, page_size: 1 },
        },
      });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "1", page_size: "1" }),
      }),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1" }),
      }),
    );
    await waitFor(() =>
      expect(screen.getByRole("checkbox", { name: "Select row 2" })).toBeInTheDocument(),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 2" }));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1", untagged: "true" }),
      }),
    );
    await waitFor(() => expect(screen.getByText(/2 of 200 rows selected/)).toBeInTheDocument());
    await user.click(screen.getByRole("button", { name: "Assign Groceries to 2 selected rows" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [
          { row_id: "row-1", selected_category_id: "cat-groceries" },
          { row_id: "row-5", selected_category_id: "cat-groceries" },
        ],
        undefined,
      ),
    );
    expect(testRouter.push).not.toHaveBeenCalled();
  });

  it(
    "caps one batch at 200 rows and clears the selection explicitly",
    { timeout: 20_000 },
    async () => {
      const user = userEvent.setup();
      const bulk = Array.from({ length: 200 }, (_, index) => ({
        ...rows[0],
        row_id: `bulk-${index + 1}`,
        source_line: index + 1,
        description: `Bulk ${index + 1}`,
        suggested_tag_ids: [],
        selected_tag_ids: [],
      }));
      const last = {
        ...rows[0],
        row_id: "bulk-201",
        source_line: 201,
        description: "Bulk 201",
        suggested_tag_ids: [],
        selected_tag_ids: [],
      };
      const bulkSummary = {
        ...summary,
        total_rows: 201,
        imported_count: 201,
        suppressed_count: 0,
        skipped_count: 0,
        invalid_unskipped_count: 0,
        within_file_pending_count: 0,
      };
      vi.mocked(listCategories).mockResolvedValue({
        ok: true,
        value: { categories: [groceries, travel] },
      });
      vi.mocked(getImportReview)
        .mockResolvedValueOnce({
          ok: true,
          value: {
            summary: bulkSummary,
            page: { rows: bulk, total: 201, page: 1, page_size: 200 },
          },
        })
        .mockResolvedValueOnce({
          ok: true,
          value: {
            summary: bulkSummary,
            page: { rows: [last], total: 201, page: 2, page_size: 200 },
          },
        });

      const view = render(
        await ReviewPage({
          params: Promise.resolve({ id: "review-id" }),
          searchParams: Promise.resolve({ page: "1", page_size: "200" }),
        }),
      );
      await user.click(screen.getByRole("button", { name: "Select eligible on this page" }));
      expect(screen.getByText(/200 of 200 rows selected/)).toBeInTheDocument();

      view.rerender(
        await ReviewPage({
          params: Promise.resolve({ id: "review-id" }),
          searchParams: Promise.resolve({ page: "2", page_size: "200" }),
        }),
      );
      await waitFor(() =>
        expect(screen.getByRole("checkbox", { name: "Select row 201" })).toBeInTheDocument(),
      );
      await user.click(screen.getByRole("checkbox", { name: "Select row 201" }));
      expect(screen.getByText(/Choose at most 200 rows/)).toBeInTheDocument();
      expect(screen.getByRole("checkbox", { name: "Select row 201" })).not.toBeChecked();

      await user.click(screen.getByRole("button", { name: "Clear selection" }));
      expect(screen.queryByText(/rows selected/)).not.toBeInTheDocument();
      expect(
        screen.getByRole("button", { name: "Assign Groceries to the chosen rows" }),
      ).toBeDisabled();
      expect(patchImportReviewAction).not.toHaveBeenCalled();
    },
  );

  it("does not advance the chooser to a row after the view changes", async () => {
    const user = userEvent.setup();
    const pending = deferred<ImportActionResult>();
    const otherRow = {
      ...rows[0],
      row_id: "row-9",
      source_line: 9,
      description: "Other row",
      suggested_tag_ids: [],
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [otherRow], total: 1, page: 2, page_size: 25 } },
      });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(pending.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "25" }),
      }),
    );
    await waitFor(() => expect(screen.getByText("Other row")).toBeInTheDocument());

    await act(async () => {
      pending.resolve({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      });
    });

    expect(
      screen.getByRole("button", { name: "Assign Groceries to the chosen rows" }),
    ).toBeDisabled();
    expect(
      screen.queryByRole("button", { name: "Assign Groceries to row 4" }),
    ).not.toBeInTheDocument();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("does not resubmit or claim failure after an uncertain category change", async () => {
    const user = userEvent.setup();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 1 },
        page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Something went wrong. Please try again later.",
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    await waitFor(() =>
      expect(
        screen.getByText(/could not be confirmed; it may still have been saved/),
      ).toBeInTheDocument(),
    );
    expect(screen.getAllByText(/latest review state is unknown/).length).toBeGreaterThan(0);
    expect(screen.getByLabelText("Category for row 1")).toBeDisabled();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
    expect(testRouter.refresh).not.toHaveBeenCalled();

    vi.mocked(getImportReview).mockResolvedValueOnce({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 1 },
        page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByLabelText("Category for row 1")).toBeEnabled());

    await user.selectOptions(screen.getByLabelText("Category for row 1"), travel.id);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: "cat-travel" }],
        undefined,
      ),
    );
  });

  it("shows a manual reload on a version conflict and never retries by itself", async () => {
    const user = userEvent.setup();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1 },
          page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1, version: 4 },
          page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
        },
      });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "version_conflict",
      message: "The review changed in another tab. Refresh before saving.",
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Reload review" })).toBeInTheDocument(),
    );
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
    expect(testRouter.refresh).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Reload review" }));
    expect(testRouter.refresh).toHaveBeenCalledTimes(1);
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByText(/Review version 4/)).toBeInTheDocument());
  });

  it("refuses an unavailable category without changing either the target or a neighbor", async () => {
    const user = userEvent.setup();
    const target = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    const neighbor = {
      ...rows[3],
      selected_category_id: travel.id,
      category_decided: true,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 2, categorised_count: 1 },
        page: { rows: [target, neighbor], total: 2, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "category_unavailable",
      message: "A selected category was deleted or archived. Choose it again or remove it.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    await waitFor(() =>
      expect(screen.getByText(/That category is no longer available/)).toBeInTheDocument(),
    );
    const targetRow = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    expect(within(targetRow).getByText("Not confirmed")).toBeInTheDocument();
    const neighborRow = screen.getAllByText("Same coffee")[0].closest("tr") as HTMLElement;
    expect(within(neighborRow).getByText("Saved for import")).toBeInTheDocument();
    expect(
      (within(neighborRow).getByLabelText("Category for row 2") as HTMLSelectElement).value,
    ).toBe("cat-travel");
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("keeps ordinary commit available with unresolved category choices", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          categorised_count: 1,
        },
        page: {
          rows: [
            {
              ...rows[0],
              suggested_category_id: groceries.id,
              selected_category_id: groceries.id,
              category_decided: false,
            },
          ],
          total: 1,
          page: 1,
          page_size: 50,
        },
      },
    });
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText("Not confirmed")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
  });

  it("saves one opaque recovery tuple before the commit and clears it on verified success", async () => {
    const user = userEvent.setup();
    let storedAtRequest: unknown = null;
    let storedKeysAtRequest: string[] = [];
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockImplementation(async () => {
      storedAtRequest = window.sessionStorage.getItem("argus.import-review.commit.review-id");
      storedKeysAtRequest = Array.from({ length: window.sessionStorage.length }, (_, index) =>
        window.sessionStorage.key(index),
      ).filter((key): key is string => key?.startsWith("argus.import-review.commit.") ?? false);
      return {
        ok: true,
        message: "Statement imported.",
        statementId: "statement-id",
        replayed: false,
      };
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenCalledWith("review-id", 3, "hash"),
    );
    expect(typeof storedAtRequest).toBe("string");
    const stored = storedAtRequest as string;
    expect(stored).not.toContain("row-1");
    expect(stored).not.toContain("Groceries");
    expect(stored.startsWith("{")).toBe(false);
    expect(storedKeysAtRequest).toEqual(["argus.import-review.commit.review-id"]);
    expect(
      Array.from({ length: window.sessionStorage.length }, (_, index) =>
        window.sessionStorage.key(index),
      ).filter((key) => key?.startsWith("argus.import-review.commit.")),
    ).toHaveLength(0);
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-id");
  });

  it("recovers the exact tuple after a reload while the first commit reply is outstanding", async () => {
    const user = userEvent.setup();
    const first = deferred<ImportActionResult>();
    const committable = {
      ok: true as const,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    };
    vi.mocked(getImportReview).mockResolvedValue(committable);
    vi.mocked(commitImportReviewAction).mockReturnValueOnce(first.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() => expect(commitImportReviewAction).toHaveBeenCalledTimes(1));
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    view.unmount();

    vi.mocked(getImportReview).mockResolvedValueOnce({
      ok: true,
      value: {
        ...committable.value,
        summary: { ...committable.value.summary, version: 9, summary_hash: "changed-hash" },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();

    await act(async () => {
      first.resolve({ ok: false, errorKind: "unavailable", message: "lost reply" });
    });
  });

  it("recovers through the exact tuple when the review read is no longer available", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(commitImportReviewAction).mockResolvedValue({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    expect(screen.getByRole("heading", { name: "Review unavailable" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenCalledWith("review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
  });

  it("explains when an unavailable review has no saved commit attempt", async () => {
    vi.mocked(getImportReview).mockResolvedValue({ ok: false, kind: "not_found" });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("heading", { name: "Review unavailable" })).toBeInTheDocument();
    expect(screen.getByText(/No commit attempt is saved in this tab/)).toBeInTheDocument();
    expect(screen.getByText(/Check Imports before uploading/)).toBeInTheDocument();
  });

  it("keeps the exact record when a different sign-in cannot prove the attempt", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "not_found",
      message: "That item no longer exists. Refresh the page and try again.",
      ownershipUnverified: true,
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(screen.getByText(/cannot prove the earlier commit attempt/)).toBeInTheDocument(),
    );
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    expect(testRouter.push).not.toHaveBeenCalled();

    // The original customer returns. The same record is offered and the same
    // frozen tuple recovers the durable commit.
    vi.mocked(getImportReview).mockResolvedValueOnce({
      ok: true,
      value: {
        summary,
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
  });

  it("keeps the tuple through an auth interruption and offers a review sign-in return", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Your session has expired. Please sign in again.",
      authRequired: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(screen.getByText(/session expired before the earlier commit/)).toBeInTheDocument(),
    );
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    expect(screen.getByRole("link", { name: "Sign in again" })).toHaveAttribute(
      "href",
      `/login?returnTo=${encodeURIComponent(
        "/imports/review/review-id?page=1&page_size=50&sort_direction=asc",
      )}`,
    );
    expect(testRouter.push).not.toHaveBeenCalled();

    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));
    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
  });

  it("keeps the attempt and reports an unconfirmed outcome when the check cannot answer", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Something went wrong. Please try again later.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() => expect(screen.getByText(/still unconfirmed/)).toBeInTheDocument());
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    expect(testRouter.push).not.toHaveBeenCalled();

    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));
    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
  });

  it("keeps the exact attempt in mounted memory when storage cannot write", async () => {
    const user = userEvent.setup();
    const setItem = vi
      .spyOn(Object.getPrototypeOf(window.sessionStorage), "setItem")
      .mockImplementation(() => {
        throw new DOMException("blocked");
      });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction)
      .mockResolvedValueOnce({
        ok: false,
        errorKind: "unavailable",
        message: "The reply was lost.",
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "This import was already committed.",
        statementId: "statement-recovered",
        replayed: true,
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenCalledWith("review-id", 3, "hash"),
    );
    expect(setItem).toHaveBeenCalledTimes(1);
    await waitFor(() =>
      expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument(),
    );
    expect(testRouter.push).not.toHaveBeenCalled();

    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));
    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 3, "hash"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
    setItem.mockRestore();
  });

  it("does not overwrite an unreadable recovery record when storage cannot be read", async () => {
    const user = userEvent.setup();
    const getItem = vi
      .spyOn(Object.getPrototypeOf(window.sessionStorage), "getItem")
      .mockImplementation(() => {
        throw new DOMException("blocked");
      });
    const setItem = vi.spyOn(Object.getPrototypeOf(window.sessionStorage), "setItem");
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "The reply was lost.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenCalledWith("review-id", 3, "hash"),
    );
    expect(setItem).not.toHaveBeenCalled();
    expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument();
    getItem.mockRestore();
    setItem.mockRestore();
  });

  it("does not start a commit over an unreadable stored record", async () => {
    window.sessionStorage.setItem("argus.import-review.commit.review-id", "not-a-valid-token");
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText(/recovery record in this browser could not be read/),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(commitImportReviewAction).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBe(
      "not-a-valid-token",
    );
  });

  it("warns when the recovery record cannot be read", async () => {
    vi.spyOn(Object.getPrototypeOf(window.sessionStorage), "getItem").mockImplementation(() => {
      throw new DOMException("blocked");
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText(/cannot read the commit recovery record/)).toBeInTheDocument();
  });

  it("treats a deleted receipt as terminal and never offers another attempt", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValue({
      ok: false,
      errorKind: "import_deleted",
      message: "That import was deleted. Its old operation cannot be replayed.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() => expect(screen.getByText(/committed and then deleted/)).toBeInTheDocument());
    expect(testRouter.push).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
    expect(screen.queryByRole("button", { name: "Check earlier commit" })).not.toBeInTheDocument();
  });

  it("treats a conflicting receipt as terminal and never reports success", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValue({
      ok: false,
      errorKind: "idempotency_conflict",
      message: "That operation was already used for different content.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(screen.getByText(/different commit attempt was confirmed/)).toBeInTheDocument(),
    );
    expect(testRouter.push).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
  });

  it("reports expiry as a terminal outcome instead of re-uploading", async () => {
    const user = userEvent.setup();
    saveCommitTuple({
      reviewId: "review-id",
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValue({
      ok: false,
      errorKind: "review_expired",
      message: "That review has expired.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(screen.getByText(/expired without a commit being recorded/)).toBeInTheDocument(),
    );
    expect(testRouter.push).not.toHaveBeenCalled();
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
  });

  it("does not send a commit after an uncertain repeat override", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: ["existing-import"],
      message: "This statement was already imported.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();

    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Something went wrong. Please try again later.",
    });
    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith("review-id", 3, [], true),
    );
    expect(commitImportReviewAction).toHaveBeenCalledTimes(1);
    expect(screen.getByText(/repeat confirmation could not be confirmed/)).toBeInTheDocument();
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
  });

  it("freezes the post-override tuple and recovers it with the same attempt", async () => {
    const user = userEvent.setup();
    const postOverrideCommit = deferred<ImportActionResult>();
    const committable = {
      ok: true as const,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    };
    vi.mocked(getImportReview).mockResolvedValue(committable);
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: ["existing-import"],
      message: "This statement was already imported.",
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );

    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "Review updated.",
      review: {
        ...committable.value.summary,
        version: 4,
        summary_hash: "hash4",
        statement_override: true,
        statement_override_count: 1,
      },
    });
    vi.mocked(commitImportReviewAction).mockReturnValueOnce(postOverrideCommit.promise);

    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));
    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(2, "review-id", 4, "hash4"),
    );
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    view.unmount();

    await act(async () => {
      postOverrideCommit.resolve({
        ok: false,
        errorKind: "unavailable",
        message: "lost reply",
      });
    });

    vi.mocked(getImportReview).mockResolvedValueOnce({
      ok: true,
      value: {
        ...committable.value,
        summary: {
          ...committable.value.summary,
          version: 7,
          summary_hash: "changed-again",
          statement_override: true,
          statement_override_count: 1,
        },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));

    await waitFor(() =>
      expect(commitImportReviewAction).toHaveBeenNthCalledWith(3, "review-id", 4, "hash4"),
    );
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
  });

  it("returns an absent session to the same review view after sign-in", async () => {
    const reviewRouteId = "11111111-1111-4111-8111-111111111111";
    vi.mocked(auth).mockResolvedValue(null as never);
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: reviewRouteId }),
        searchParams: Promise.resolve({
          page: "2",
          page_size: "50",
          sort_direction: "desc",
          duplicates: "possible",
        }),
      }),
    );

    expect(redirect).toHaveBeenCalledWith(
      `/login?returnTo=${encodeURIComponent(
        `/imports/review/${reviewRouteId}?page=2&page_size=50&sort_direction=desc&duplicates=possible`,
      )}`,
    );
  });

  it("clears an expired backend session with the review return path", async () => {
    const reviewRouteId = "11111111-1111-4111-8111-111111111111";
    vi.mocked(getCurrentAccount).mockResolvedValue(null as never);
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: reviewRouteId }),
        searchParams: Promise.resolve({ page: "2", page_size: "50", sort_direction: "desc" }),
      }),
    );

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeInTheDocument();
    await waitFor(() => expect(endSessionAction).toHaveBeenCalledTimes(1));
    const form = vi.mocked(endSessionAction).mock.calls[0]?.[0];
    expect(form).toBeInstanceOf(FormData);
    const returnTo = (form as FormData).get("returnTo");
    expect(returnTo).toBe(
      `/imports/review/${reviewRouteId}?page=2&page_size=50&sort_direction=desc`,
    );
  });

  it("selects only rows that can become transactions and drops a row that becomes skipped", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [rows[0], rows[1], rows[2], extraRow], total: 4, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, skipped_count: summary.skipped_count + 1, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("checkbox", { name: "Select row 2" })).toBeDisabled();
    expect(screen.getByRole("checkbox", { name: "Select row 3" })).toBeDisabled();
    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));
    await user.click(screen.getByRole("checkbox", { name: "Select row 4" }));
    expect(screen.getByText(/2 of 200 rows selected/)).toBeInTheDocument();

    await user.click(screen.getByRole("checkbox", { name: "Skip row 1" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        1,
        "review-id",
        3,
        [{ row_id: "row-1", skip: true, override: false }],
        undefined,
      ),
    );
    expect(screen.getByRole("checkbox", { name: "Select row 1" })).not.toBeChecked();
    expect(screen.getByRole("checkbox", { name: "Select row 4" })).not.toBeChecked();
    expect(screen.queryByText(/rows selected/)).not.toBeInTheDocument();

    await user.click(screen.getByRole("checkbox", { name: "Select row 4" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to 1 selected row" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-5", selected_category_id: "cat-groceries" }],
        undefined,
      ),
    );
  });

  it("clears and restores only the target row while a neighbor keeps its decision", async () => {
    const user = userEvent.setup();
    const target = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: true,
    };
    const neighbor = {
      ...extraRow,
      suggested_category_id: travel.id,
      selected_category_id: travel.id,
      category_decided: true,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 2, categorised_count: 2 },
        page: { rows: [target, neighbor], total: 2, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const targetRow = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    const neighborRow = screen.getAllByText("Plain coffee")[0].closest("tr") as HTMLElement;
    await user.click(within(targetRow).getByRole("button", { name: "Clear" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        1,
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: null }],
        undefined,
      ),
    );
    expect(
      (within(neighborRow).getByLabelText("Category for row 2") as HTMLSelectElement).value,
    ).toBe(travel.id);
    expect(within(neighborRow).getByText("Saved for import")).toBeInTheDocument();

    await user.click(within(targetRow).getByRole("button", { name: "Restore suggestion" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-1", reset_category_to_suggestion: true }],
        undefined,
      ),
    );
    expect(within(targetRow).getByText("Not confirmed")).toBeInTheDocument();
    expect(
      (within(neighborRow).getByLabelText("Category for row 2") as HTMLSelectElement).value,
    ).toBe(travel.id);
    expect(within(neighborRow).getByText("Saved for import")).toBeInTheDocument();
  });

  it("keeps the repeat panel and sends no commit when the override is rejected", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: ["existing-import"],
      message: "This statement was already imported.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );

    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "version_conflict",
      message: "The review changed in another tab. Refresh before saving.",
    });
    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));

    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Reload review" })).toBeInTheDocument(),
    );
    expect(commitImportReviewAction).toHaveBeenCalledTimes(1);
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).toBeNull();
  });

  it("does not let an older acknowledgement replace a newer read", async () => {
    const user = userEvent.setup();
    const first = deferred<ImportActionResult>();
    const undecided = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    const decided = { ...undecided, category_decided: true };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1, categorised_count: 1 },
          page: { rows: [undecided], total: 1, page: 1, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: {
            ...summary,
            imported_count: 1,
            categorised_count: 1,
            version: 5,
            summary_hash: "hash5",
          },
          page: { rows: [decided], total: 1, page: 1, page_size: 50 },
        },
      });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(first.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByText(/Review version 5/)).toBeInTheDocument());

    await act(async () => {
      first.resolve({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4, summary_hash: "hash4" },
      });
    });

    await waitFor(() =>
      expect(screen.getByText(/A newer review state was already loaded/)).toBeInTheDocument(),
    );
    expect(screen.getByText(/Review version 5/)).toBeInTheDocument();
    expect(screen.getByText("Saved for import")).toBeInTheDocument();
  });

  it("applies an acknowledgement that matches a read adopted while it was outstanding", async () => {
    const user = userEvent.setup();
    const pending = deferred<ImportActionResult>();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    const decidedRow = { ...suggestedRow, category_decided: true };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1, categorised_count: 0 },
          page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: {
            ...summary,
            imported_count: 1,
            categorised_count: 1,
            version: 4,
            summary_hash: "hash4",
          },
          page: { rows: [decidedRow], total: 1, page: 1, page_size: 50 },
        },
      });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(pending.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByText(/Review version 4/)).toBeInTheDocument());

    await act(async () => {
      pending.resolve({
        ok: true,
        message: "Review updated.",
        review: {
          ...summary,
          imported_count: 1,
          categorised_count: 1,
          version: 4,
          summary_hash: "hash4",
        },
      });
    });

    await waitFor(() => expect(screen.getByText("Saved for import")).toBeInTheDocument());
    expect(screen.queryByText(/did not match the displayed state/)).not.toBeInTheDocument();
    expect(screen.getByText(/Review version 4/)).toBeInTheDocument();
  });

  it("does not install a repeat override acknowledgement without a new version", async () => {
    const user = userEvent.setup();
    const committable = {
      ok: true as const,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    };
    vi.mocked(getImportReview).mockResolvedValue(committable);
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: [],
      message: "This statement was already imported.",
    });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "Review updated.",
      review: committable.value.summary,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );

    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));

    await waitFor(() =>
      expect(screen.getByText(/did not produce a new review version/)).toBeInTheDocument(),
    );
    expect(commitImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("does not commit a repeat acknowledgement without an active override", async () => {
    const user = userEvent.setup();
    const committable = {
      ok: true as const,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    };
    vi.mocked(getImportReview).mockResolvedValue(committable);
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: [],
      message: "This statement was already imported.",
    });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "Review updated.",
      review: {
        ...committable.value.summary,
        version: 4,
        summary_hash: "hash4",
        statement_override: false,
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );

    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));

    await waitFor(() => expect(screen.getByText(/override is not active/)).toBeInTheDocument());
    expect(commitImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("does not install a late repeat override after a newer read is adopted", async () => {
    const user = userEvent.setup();
    const pending = deferred<ImportActionResult>();
    const committable = {
      ok: true as const,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    };
    vi.mocked(getImportReview)
      .mockResolvedValueOnce(committable)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...committable.value.summary, version: 4, summary_hash: "hash4" },
          page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
        },
      });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "statement_repeat",
      existingImportIds: [],
      message: "This statement was already imported.",
    });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(pending.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));
    await waitFor(() =>
      expect(
        screen.getByRole("heading", { name: "This statement was already imported" }),
      ).toBeInTheDocument(),
    );
    await user.click(screen.getByRole("button", { name: "Confirm repeat and import" }));
    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByText(/Review version 4/)).toBeInTheDocument());

    await act(async () => {
      pending.resolve({
        ok: true,
        message: "Review updated.",
        review: {
          ...committable.value.summary,
          version: 4,
          summary_hash: "hash4",
          statement_override: true,
        },
      });
    });

    await waitFor(() =>
      expect(
        screen.getByText(/changed while the repeat confirmation was in progress/),
      ).toBeInTheDocument(),
    );
    expect(screen.getByText(/Review version 4/)).toBeInTheDocument();
    expect(commitImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("stops edits when a duplicate refresh has no confirmed outcome", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(refreshImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Something went wrong. Please try again later.",
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Refresh duplicates" }));

    await waitFor(() =>
      expect(screen.getAllByText(/latest review state is unknown/).length).toBeGreaterThan(0),
    );
    expect(screen.getByLabelText("Category for row 1")).toBeDisabled();
    expect(refreshImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("keeps a page read-only when its response is older than a confirmed save", async () => {
    const user = userEvent.setup();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1, categorised_count: 0 },
          page: { rows: [suggestedRow], total: 2, page: 1, page_size: 1 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, imported_count: 1, version: 3 },
          page: { rows: [extraRow], total: 2, page: 2, page_size: 1 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: {
            ...summary,
            imported_count: 1,
            categorised_count: 1,
            version: 4,
            summary_hash: "hash4",
          },
          page: { rows: [extraRow], total: 2, page: 2, page_size: 1 },
        },
      });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "Review updated.",
      review: {
        ...summary,
        imported_count: 1,
        categorised_count: 1,
        version: 4,
        summary_hash: "hash4",
      },
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "1", page_size: "1" }),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));
    await waitFor(() => expect(screen.getByText("Saved for import")).toBeInTheDocument());

    // The page-2 server read was started before the save acknowledgement, so
    // it carries the older version. Its rows must not become active controls.
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1" }),
      }),
    );
    await waitFor(() => expect(testRouter.refresh).toHaveBeenCalled());
    expect(screen.getByRole("button", { name: "Select eligible on this page" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    expect(screen.queryByText("Plain coffee")).not.toBeInTheDocument();

    // A coherent page-2 read at the confirmed version adopts both together.
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1" }),
      }),
    );
    await waitFor(() => expect(screen.getAllByText("Plain coffee").length).toBeGreaterThan(0));
    expect(screen.getByRole("button", { name: "Select eligible on this page" })).toBeEnabled();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("requires fresh batch targeting after an uncertain write and a same-version read", async () => {
    const user = userEvent.setup();
    const pending = deferred<ImportActionResult>();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary,
          page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 },
        },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary,
          page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 },
        },
      });
    vi.mocked(patchImportReviewAction).mockReturnValueOnce(pending.promise);

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to 1 selected row" }));
    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));

    await act(async () => {
      pending.resolve({
        ok: false,
        errorKind: "unavailable",
        message: "Something went wrong. Please try again later.",
      });
    });
    await waitFor(() =>
      expect(screen.getAllByText(/latest review state is unknown/).length).toBeGreaterThan(0),
    );
    expect(screen.getByText(/1 of 200 rows selected/)).toBeInTheDocument();

    // A same-version read proves the review is readable, but not whether the
    // uncertain batch landed. The batch target must be retired, not reused.
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await waitFor(() => expect(screen.getByText(/Select rows or a row again/)).toBeInTheDocument());
    expect(screen.queryByText(/rows selected/)).not.toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Assign Groceries to the chosen rows" }),
    ).toBeDisabled();
    expect(screen.getByRole("button", { name: "Select eligible on this page" })).toBeEnabled();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("invalidates an off-screen selection when the review version changes", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, version: 4, summary_hash: "hash4" },
          page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 },
        },
      });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));
    expect(screen.getByText(/1 of 200 rows selected/)).toBeInTheDocument();

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await waitFor(() => expect(screen.queryByText(/rows selected/)).not.toBeInTheDocument());
    expect(screen.getByText(/The review changed. Select rows again/)).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Assign Groceries to the chosen rows" }),
    ).toBeDisabled();
    expect(patchImportReviewAction).not.toHaveBeenCalled();
  });

  it("requires a new deliberate activation after the chooser advances", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));
    await waitFor(() => expect(screen.getByText(/Row 2 — Plain coffee/)).toBeInTheDocument());

    const secondCategory = screen.getByRole("button", { name: "Assign Travel to row 2" });
    fireEvent.click(secondCategory, { detail: 2 });
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    await user.click(secondCategory);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-5", selected_category_id: "cat-travel" }],
        undefined,
      ),
    );
  });

  it("ignores a repeated keyboard activation after the chooser advances", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));
    await waitFor(() => expect(screen.getByText(/Row 2 — Plain coffee/)).toBeInTheDocument());

    const secondCategory = screen.getByRole("button", { name: "Assign Travel to row 2" });
    fireEvent.keyDown(secondCategory, { key: "Enter", repeat: true });
    fireEvent.click(secondCategory);
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    await user.click(secondCategory);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-5", selected_category_id: "cat-travel" }],
        undefined,
      ),
    );
  });

  it("does not let an unconsumed repeat keydown swallow the next pointer activation", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0], extraRow], total: 2, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));
    await waitFor(() => expect(screen.getByText(/Row 2 — Plain coffee/)).toBeInTheDocument());

    const secondCategory = screen.getByRole("button", { name: "Assign Travel to row 2" });
    // A repeat keydown is prevented and arms suppression, but this gesture
    // produces no click. A later pointer gesture must not be swallowed.
    fireEvent.keyDown(secondCategory, { key: "Enter", repeat: true });
    await user.click(secondCategory);

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-5", selected_category_id: "cat-travel" }],
        undefined,
      ),
    );
  });

  it("does not cross a page boundary when the chooser has no next row", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Choose category for row 1" }));
    await user.click(screen.getByRole("button", { name: "Assign Groceries to row 1" }));

    await waitFor(() => expect(screen.getByText(/Category saved for row 1/)).toBeInTheDocument());
    expect(screen.getByRole("button", { name: "Assign Travel to the chosen rows" })).toBeDisabled();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
    expect(testRouter.push).not.toHaveBeenCalled();
  });

  it("shows a real sign-in return on an initial commit auth interruption", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: {
          ...summary,
          total_rows: 1,
          imported_count: 1,
          suppressed_count: 0,
          skipped_count: 0,
          invalid_unskipped_count: 0,
          within_file_pending_count: 0,
          possible_duplicate_count: 0,
          exact_override_count: 0,
        },
        page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(commitImportReviewAction).mockResolvedValueOnce({
      ok: false,
      errorKind: "unavailable",
      message: "Your session has expired. Please sign in again.",
      authRequired: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Commit import" }));

    await waitFor(() =>
      expect(screen.getByRole("link", { name: "Sign in again" })).toHaveAttribute(
        "href",
        `/login?returnTo=${encodeURIComponent(
          "/imports/review/review-id?page=1&page_size=50&sort_direction=asc",
        )}`,
      ),
    );
    expect(window.sessionStorage.getItem("argus.import-review.commit.review-id")).not.toBeNull();
    expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument();
  });

  it("recovers an alternate UUID spelling through the canonical review key", async () => {
    const user = userEvent.setup();
    const upper = "AAAAAAAA-AAAA-4AAA-8AAA-AAAAAAAAAAAA";
    const lower = upper.toLowerCase();
    saveCommitTuple({
      reviewId: lower,
      expectedVersion: 3,
      confirmedSummaryHash: "hash",
    });
    vi.mocked(getImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(commitImportReviewAction).mockResolvedValue({
      ok: true,
      message: "This import was already committed.",
      statementId: "statement-recovered",
      replayed: true,
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: upper }),
        searchParams: Promise.resolve({ page: "2", page_size: "100" }),
      }),
    );

    expect(screen.getByRole("heading", { name: "Check the earlier import" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Check earlier commit" }));
    await waitFor(() => expect(commitImportReviewAction).toHaveBeenCalledWith(lower, 3, "hash"));
    expect(testRouter.push).toHaveBeenCalledWith("/imports/statement-recovered");
  });

  it("does not force a read for a category-only save in a filtered view", async () => {
    const user = userEvent.setup();
    const suggestedRow = {
      ...rows[0],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 1, categorised_count: 1 },
        page: { rows: [suggestedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, imported_count: 1, categorised_count: 1, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ untagged: "true" }),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Accept Groceries for row 1" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: "cat-groceries" }],
        undefined,
      ),
    );
    expect(testRouter.refresh).not.toHaveBeenCalled();
  });

  it("shows and deselects off-page targets before a batch", async () => {
    const user = userEvent.setup();
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[0]], total: 2, page: 1, page_size: 1 } },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [extraRow], total: 2, page: 2, page_size: 1 } },
      });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "1", page_size: "1" }),
      }),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 1" }));
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1" }),
      }),
    );
    await waitFor(() =>
      expect(screen.getByRole("checkbox", { name: "Select row 2" })).toBeInTheDocument(),
    );
    await user.click(screen.getByRole("checkbox", { name: "Select row 2" }));

    expect(screen.getByText(/1 off this page/)).toBeInTheDocument();
    expect(screen.getByText("Inspect selected rows")).toBeInTheDocument();
    expect(screen.getByText(/line 8 · 2024-01-02/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Deselect Woolworths groceries" }));
    expect(screen.getByText(/1 of 200 rows selected/)).toBeInTheDocument();
    expect(screen.queryByText(/off this page/)).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Assign Groceries to 1 selected row" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-5", selected_category_id: "cat-groceries" }],
        undefined,
      ),
    );
  });

  it("does not offer Accept or selection for an unresolved within-file row", async () => {
    const pendingSuggested = {
      ...rows[3],
      suggested_category_id: groceries.id,
      selected_category_id: groceries.id,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [pendingSuggested, extraRow], total: 2, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("checkbox", { name: "Select row 1" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Choose category for row 1" })).toBeDisabled();
    expect(
      screen.queryByRole("button", { name: "Accept Groceries for row 1" }),
    ).not.toBeInTheDocument();
  });

  it("does not offer Accept for an archived suggestion", async () => {
    const archived = { ...groceries, id: "cat-archived", is_archived: true };
    const suggested = {
      ...rows[0],
      suggested_category_id: archived.id,
      selected_category_id: null,
      category_decided: false,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [archived, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [suggested], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText(/Suggestion unavailable — choose a category/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /^Accept / })).not.toBeInTheDocument();
  });

  it("shows a plain expired-review state", async () => {
    vi.mocked(getImportReview).mockResolvedValue({ ok: false, kind: "review_expired" });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("heading", { name: "Review unavailable" })).toBeInTheDocument();
    expect(screen.getByText(/expired/i)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Back to imports" })).toHaveAttribute(
      "href",
      "/imports",
    );
  });
});
