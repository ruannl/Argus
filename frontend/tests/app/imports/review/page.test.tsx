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
  listSuggestionExclusions: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

vi.mock("@/lib/server/import-actions", () => ({
  abandonImportReviewAction: vi.fn(),
  commitImportReviewAction: vi.fn(),
  patchImportReviewAction: vi.fn(),
  queryImportReviewAction: vi.fn(),
  queryImportCandidatesAction: vi.fn(),
  refreshImportReviewAction: vi.fn(),
}));

vi.mock("@/lib/server/finance-actions", () => ({
  createCategoryAction: vi.fn(),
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
  listSuggestionExclusions,
} from "@/lib/server/backend-client";
import { endSessionAction } from "@/lib/server/account-actions";
import { createCategoryAction, createMerchantTagAction } from "@/lib/server/finance-actions";
import {
  abandonImportReviewAction,
  commitImportReviewAction,
  patchImportReviewAction,
  queryImportReviewAction,
  queryImportCandidatesAction,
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
  source_filename: "review-statement.csv",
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

async function openClassification(user: ReturnType<typeof userEvent.setup>, rowNumber: number) {
  await user.click(
    screen.getByRole("button", {
      name: `Show classification and details for row ${rowNumber}`,
    }),
  );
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
    vi.mocked(listSuggestionExclusions).mockReset();
    vi.mocked(createCategoryAction).mockReset();
    vi.mocked(createMerchantTagAction).mockReset();
    vi.mocked(endSessionAction).mockReset();
    vi.mocked(patchImportReviewAction).mockReset();
    vi.mocked(queryImportReviewAction).mockReset();
    vi.mocked(queryImportCandidatesAction).mockReset();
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
    vi.mocked(listSuggestionExclusions).mockResolvedValue({
      ok: true,
      value: { suggestion_exclusions: [], built_in_keywords: [] },
    });
  });

  it.each([true, false])(
    "shows the first reporting month and sends only an explicit matching choice, PDF first: %s",
    async (pdfFirst) => {
      const user = userEvent.setup();
      const reason = pdfFirst ? "existing_date_clue" : "incoming_date_clue";
      const date = pdfFirst ? "2026-04-01" : "2026-03-31";
      const incoming = {
        ...rows[0],
        description: pdfFirst ? "ARROW CAFE" : "ARROW CAFE 31/03",
        transaction_date: pdfFirst ? "2026-03-31" : "2026-04-01",
        amount: "-39.00",
        reconciliation: {
          total: 1,
          action: null,
          target: null,
          previous: null,
          correction: null,
          pending: null,
          reasons: [reason],
        },
      };
      const ready = {
        ...summary,
        source_kind: pdfFirst ? "generic_csv" : "standard_bank_pdf",
        invalid_unskipped_count: 0,
        within_file_pending_count: 0,
        reconciliation: {
          candidates: 1,
          singles: 1,
          ambiguous: 0,
          pairs: 1,
          pending: 0,
          exact: 1,
          confirmed: 0,
        },
      };
      vi.mocked(getImportReview).mockResolvedValue({
        ok: true,
        value: { summary: ready, page: { rows: [incoming], total: 1, page: 1, page_size: 50 } },
      });
      vi.mocked(queryImportCandidatesAction).mockResolvedValue({
        ok: true,
        candidates: {
          row_id: incoming.row_id,
          version: 3,
          total: 1,
          page: 1,
          items: [
            {
              id: "target",
              statement_id: "owner",
              source: pdfFirst ? "standard_bank_pdf" : "generic_csv",
              filename: null,
              start_date: "2026-03-01",
              end_date: "2026-04-30",
              row: 5,
              page: null,
              date,
              amount: "-39.00",
              description: pdfFirst ? "ARROW CAFE 31/03" : "ARROW CAFE",
              missing_primary: false,
              hidden: false,
              occupied: false,
              reason,
            },
          ],
        },
      });
      vi.mocked(patchImportReviewAction).mockResolvedValue({
        ok: true,
        message: "",
        review: { ...ready, version: 4 },
      });
      vi.mocked(queryImportReviewAction).mockResolvedValue({
        ok: true,
        review: {
          summary: {
            ...ready,
            version: 4,
            reconciliation: { ...ready.reconciliation, pending: 1, confirmed: 1 },
          },
          page: { rows: [], total: 2, page: 1, page_size: 1 },
        },
      });
      render(
        await ReviewPage({
          params: Promise.resolve({ id: summary.id }),
          searchParams: Promise.resolve({}),
        }),
      );
      expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
      await user.click(
        screen.getByRole("button", { name: /Show classification and details for row 1/ }),
      );
      await user.click(screen.getByRole("button", { name: "Compare saved purchases" }));
      const panel = screen.getByRole("region", { name: "Compare row 1" });
      expect(panel).toHaveTextContent(`Matching keeps ${date}`);
      expect(panel).toHaveTextContent("ARROW CAFE 31/03");
      expect(panel).toHaveTextContent("not a verified purchase date");
      expect(within(panel).getByText("Dates differ by 1 day")).toBeInTheDocument();
      expect(within(panel).getByText("Same amount")).toBeInTheDocument();
      expect(within(panel).getByText("Description differs")).toBeInTheDocument();
      expect(patchImportReviewAction).not.toHaveBeenCalled();
      await user.click(within(panel).getByRole("button", { name: /Match saved row 5/ }));
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        summary.id,
        3,
        [{ row_id: incoming.row_id, reconciliation_action: "match", match_target: "target" }],
        undefined,
      );
      await waitFor(() => expect(queryImportReviewAction).toHaveBeenCalled());
      expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
      expect(screen.getByText(/1 decision outstanding/)).toHaveTextContent("1 exact repeat");
      expect(screen.getByText(/1 confirmed match/)).toBeInTheDocument();
    },
  );

  it.each([
    ["changed", null, false, "Keep separate", "separate", false],
    ["previous", "skip", false, "Keep separate", "separate", false],
    ["exact correction", "skip", true, "Accept exact protection", "acknowledge_exact", false],
    ["mixed correction", "skip", true, "Accept exact protection", "acknowledge_exact", true],
  ] as const)(
    "resolves the %s decision without opening a candidate page",
    async (scenario, previous, exact, control, action, mixed) => {
      const user = userEvent.setup();
      const incoming = {
        ...rows[0],
        skip: exact,
        override: false,
        duplicate_state: exact ? "suppressed" : "none",
        duplicate_reasons: [],
        validation_codes: [],
        reconciliation: {
          total: 0,
          action: null,
          target: null,
          pending: exact ? "correction_exact" : scenario,
          previous,
          correction: exact ? { id: "support", version: 1 } : null,
          reasons: [],
        },
      };
      const otherRows = mixed
        ? [
            {
              ...incoming,
              row_id: "still-pending",
              source_row_number: 2,
              description: "Another purchase",
              skip: false,
              duplicate_state: "none",
              reconciliation: { ...incoming.reconciliation, pending: "changed", previous: null },
            },
          ]
        : [];
      const ready = {
        ...summary,
        total_rows: 1 + otherRows.length,
        imported_count: !exact || mixed ? 1 : 0,
        skipped_count: 0,
        suppressed_count: exact ? 1 : 0,
        within_file_pending_count: 0,
        invalid_unskipped_count: 0,
        reconciliation: {
          candidates: 0,
          singles: 0,
          ambiguous: 0,
          pairs: 0,
          pending: 1 + otherRows.length,
          exact: Number(exact),
          confirmed: 0,
        },
      };
      const resolved = {
        ...ready,
        version: 4,
        reconciliation: { ...ready.reconciliation, pending: otherRows.length },
      };
      const resolvedRow = {
        ...incoming,
        reconciliation: {
          ...incoming.reconciliation,
          pending: null,
          action: exact ? null : ("separate" as const),
          acknowledged_exact: exact,
        },
      };
      vi.mocked(getImportReview).mockResolvedValue({
        ok: true,
        value: {
          summary: ready,
          page: { rows: [incoming, ...otherRows], total: ready.total_rows, page: 1, page_size: 50 },
        },
      });
      vi.mocked(patchImportReviewAction).mockResolvedValue({
        ok: true,
        message: "",
        review: resolved,
      });
      vi.mocked(queryImportReviewAction).mockResolvedValue({
        ok: true,
        review: {
          summary: resolved,
          page: {
            rows: [resolvedRow, ...otherRows],
            total: ready.total_rows,
            page: 1,
            page_size: 50,
          },
        },
      });
      render(
        await ReviewPage({
          params: Promise.resolve({ id: summary.id }),
          searchParams: Promise.resolve({}),
        }),
      );
      expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
      expect(
        screen.getByText(new RegExp(`^Projected new purchases: ${ready.imported_count}\\.`)),
      ).toBeInTheDocument();
      expect(
        screen.getByText(new RegExp(`^${mixed ? "2 decisions" : "1 decision"} outstanding ·`)),
      ).toHaveTextContent(`${Number(exact)} exact repeat`);
      await user.click(
        screen.getByRole("button", { name: /Show classification and details for row 1/ }),
      );
      const panel = screen.getByRole("region", { name: "Compare row 1" });
      expect(
        within(panel).queryByRole("button", { name: "Compare saved purchases" }),
      ).not.toBeInTheDocument();
      expect(within(panel).getByRole("button", { name: "Skip this purchase" })).toBeEnabled();
      if (previous === "skip")
        expect(panel).toHaveTextContent("An earlier upload skipped this row.");
      await user.click(within(panel).getByRole("button", { name: control }));
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        summary.id,
        3,
        [{ row_id: incoming.row_id, reconciliation_action: action }],
        undefined,
      );
      expect(queryImportCandidatesAction).not.toHaveBeenCalled();
      if (mixed) {
        expect(await screen.findByText(/^1 decision outstanding ·/)).toBeInTheDocument();
        expect(screen.getByText(/^Projected new purchases: 1\./)).toBeInTheDocument();
        expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
      } else {
        await waitFor(() =>
          expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled(),
        );
      }
    },
  );

  it("compares the old saved purchase and new row side by side with clear differences and outcomes", async () => {
    const user = userEvent.setup();
    const incoming = {
      ...rows[0],
      row_id: "compare-same-day",
      source_row_number: 133,
      transaction_date: "2026-10-01",
      description: "FNBCC DCRE1626821 261001",
      amount: "-12989.00",
      reconciliation: {
        total: 1,
        action: null,
        target: null,
        previous: null,
        correction: null,
        pending: null,
        reasons: ["same_day"],
      },
    };
    const ready = {
      ...summary,
      source_kind: "generic_csv",
      source_filename: "FNB_Platinum_Cheque_Account_2026-08-25_to_2026-12-31.csv",
      start_date: "2026-08-25",
      end_date: "2026-12-31",
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      reconciliation: {
        candidates: 1,
        singles: 1,
        ambiguous: 0,
        pairs: 1,
        pending: 0,
        exact: 0,
        confirmed: 0,
      },
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary: ready, page: { rows: [incoming], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(queryImportCandidatesAction).mockResolvedValue({
      ok: true,
      candidates: {
        row_id: incoming.row_id,
        version: 3,
        total: 1,
        page: 1,
        items: [
          {
            id: "saved-target",
            statement_id: "saved-statement",
            source: "fnb_cheque_pdf",
            filename: "FNB_FUSION_PRIVATE_WEALTH_ACC_173.pdf",
            start_date: "2026-09-11",
            end_date: "2026-10-10",
            row: 68,
            page: 2,
            date: "2026-10-01",
            amount: "-12989.00",
            description: "DebiCheck Internal D/O Fnbcc Dcre1626821",
            missing_primary: false,
            hidden: false,
            occupied: false,
            reason: "same_day",
          },
        ],
      },
    });
    render(
      await ReviewPage({
        params: Promise.resolve({ id: summary.id }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(
      screen.getByRole("button", { name: "Show classification and details for row 1" }),
    );
    await user.click(screen.getByRole("button", { name: "Compare saved purchases" }));
    const panel = screen.getByRole("region", { name: "Compare row 133" });
    expect(panel).toHaveTextContent("New CSV row");
    expect(panel).toHaveTextContent("Saved PDF row 68");
    expect(within(panel).getByText("Same date")).toBeInTheDocument();
    expect(within(panel).getByText("Same amount")).toBeInTheDocument();
    expect(within(panel).getByText("Description differs")).toBeInTheDocument();
    expect(panel).toHaveTextContent("Same date and amount; the description text differs.");
    expect(panel).toHaveTextContent("Matching keeps 2026-10-01 (reporting month 2026-10)");
    expect(
      within(panel).getByRole("button", {
        name: "Confirm same purchase — Match saved row 68 · 2026-10-01",
      }),
    ).toBeEnabled();
    expect(within(panel).getByRole("button", { name: "Keep separate" })).toBeEnabled();
    expect(within(panel).getByRole("button", { name: "Skip this purchase" })).toBeEnabled();
    expect(panel).toHaveTextContent("Keep separate:");
    expect(panel).toHaveTextContent("keeping separate adds -12989.00 ZAR on 2026-10-01");
    expect(panel).toHaveTextContent("Skip this purchase:");
    expect(panel).toHaveTextContent("adds nothing; the incoming row is ignored");
    expect(patchImportReviewAction).not.toHaveBeenCalled();
  });

  it("labels exact suppressions, skips, confirmations and advisory single-candidate defaults", async () => {
    const user = userEvent.setup();
    const make = (number: number, overrides: Record<string, unknown>) => ({
      ...rows[0],
      row_id: `compare-row-${number}`,
      source_line: number + 10,
      source_row_number: number,
      transaction_date: "2026-05-05",
      description: `SHOP ${number}`,
      amount: "-5.00",
      skip: false,
      duplicate_state: "none",
      duplicate_reasons: [],
      ...overrides,
    });
    const compareRows = [
      make(1, {
        reconciliation: {
          total: 1,
          action: null,
          target: null,
          previous: null,
          correction: null,
          pending: null,
          reasons: ["same_day"],
        },
      }),
      make(2, {
        reconciliation: {
          total: 1,
          action: "match",
          target: "target-2",
          previous: null,
          correction: null,
          pending: null,
          reasons: ["same_day"],
        },
      }),
      make(3, {
        reconciliation: {
          total: 1,
          action: "separate",
          target: null,
          previous: null,
          correction: null,
          pending: null,
          reasons: ["same_day"],
        },
      }),
      make(4, {
        skip: true,
        reconciliation: {
          total: 1,
          action: "skip",
          target: null,
          previous: null,
          correction: null,
          pending: null,
          reasons: ["same_day"],
        },
      }),
      make(5, {
        skip: true,
        duplicate_state: "suppressed",
        duplicate_reasons: ["existing_occurrence"],
      }),
    ];
    const ready = {
      ...summary,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      total_rows: 5,
      imported_count: 2,
      suppressed_count: 2,
      skipped_count: 1,
      reconciliation: {
        candidates: 3,
        singles: 3,
        ambiguous: 0,
        pairs: 4,
        pending: 0,
        exact: 1,
        confirmed: 1,
      },
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: ready,
        page: { rows: compareRows, total: 5, page: 1, page_size: 50 },
      },
    });
    render(
      await ReviewPage({
        params: Promise.resolve({ id: summary.id }),
        searchParams: Promise.resolve({}),
      }),
    );
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
    expect(
      screen.getByText(/3 candidate rows · 3 single choices · 0 ambiguous rows · 4 possible pairs/),
    ).toBeInTheDocument();
    expect(screen.getByText(/0 decisions outstanding/)).toHaveTextContent("1 exact repeat");
    expect(screen.getByText(/0 decisions outstanding/)).toHaveTextContent("1 confirmed match");
    expect(screen.getByText(/0 decisions outstanding/)).toHaveTextContent("1 skipped");
    const body = screen.getAllByRole("row");
    expect(within(body[1]).getByText("1 possible previous import match")).toBeInTheDocument();
    expect(within(body[2]).getByText("Confirmed match")).toBeInTheDocument();
    expect(within(body[3]).getByText("Kept separate")).toBeInTheDocument();
    expect(within(body[4]).getByText("Skipped")).toBeInTheDocument();
    expect(within(body[5]).getByText("Suppressed duplicate")).toBeInTheDocument();
    expect(within(body[1]).queryByText(/Suppressed duplicate/)).toBeNull();
    expect(patchImportReviewAction).not.toHaveBeenCalled();
    await user.click(
      await screen.findByRole("button", { name: "Show classification and details for row 1" }),
    );
    const collapsedPanel = screen.getByRole("region", { name: "Compare row 1" });
    expect(collapsedPanel).toHaveTextContent("1 possible previous import match");
    expect(
      within(collapsedPanel).getByRole("button", { name: "Compare saved purchases" }),
    ).toBeInTheDocument();
    expect(within(collapsedPanel).queryByRole("button", { name: "Keep separate" })).toBeNull();
    expect(within(collapsedPanel).queryByRole("button", { name: "Skip this purchase" })).toBeNull();
  });

  it("shows all-page blockers, pending-only rows and competition after one choice", async () => {
    const user = userEvent.setup();
    const single = {
      ...rows[0],
      row_id: "row-single",
      source_row_number: 1,
      transaction_date: "2026-04-02",
      description: "OTHER SHOP",
      amount: "-5.00",
      reconciliation: {
        total: 1,
        action: null,
        target: null,
        previous: null,
        correction: null,
        pending: null,
        reasons: ["same_day"],
      },
    };
    const firstAmbiguous = {
      ...rows[0],
      row_id: "row-a",
      source_row_number: 2,
      transaction_date: "2026-04-03",
      description: "BETA ONE",
      amount: "-6.00",
      reconciliation: {
        total: 2,
        action: null,
        target: null,
        previous: null,
        correction: null,
        pending: "ambiguous",
        reasons: ["same_day"],
      },
    };
    const claimedRow = {
      ...firstAmbiguous,
      row_id: "row-b",
      source_row_number: 3,
      description: "BETA TWO",
      reconciliation: {
        ...firstAmbiguous.reconciliation,
        pending: "claimed",
      },
    };
    const initialSummary = {
      ...summary,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      total_rows: 3,
      imported_count: 3,
      suppressed_count: 0,
      skipped_count: 0,
      reconciliation: {
        candidates: 3,
        singles: 1,
        ambiguous: 2,
        pairs: 5,
        pending: 2,
        exact: 0,
        confirmed: 0,
      },
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: initialSummary,
        page: { rows: [single], total: 3, page: 1, page_size: 1 },
      },
    });
    vi.mocked(queryImportCandidatesAction).mockImplementation(async (_review, rowId) => ({
      ok: true,
      candidates: {
        row_id: rowId,
        version: 1,
        total: 2,
        page: 1,
        items: [
          {
            id: "alpha-one",
            statement_id: "owner",
            source: "generic_csv",
            filename: null,
            start_date: "2026-03-01",
            end_date: "2026-04-30",
            row: 2,
            page: null,
            date: "2026-04-03",
            amount: "-6.00",
            description: "ALPHA ONE",
            missing_primary: false,
            hidden: false,
            occupied: rowId === "row-b",
            reason: "same_day",
          },
          {
            id: "alpha-two",
            statement_id: "owner",
            source: "generic_csv",
            filename: null,
            start_date: "2026-03-01",
            end_date: "2026-04-30",
            row: 3,
            page: null,
            date: "2026-04-03",
            amount: "-6.00",
            description: "ALPHA TWO",
            missing_primary: false,
            hidden: false,
            occupied: false,
            reason: "same_day",
          },
        ],
      },
    }));
    const afterChoiceSummary = {
      ...initialSummary,
      version: 4,
      reconciliation: { ...initialSummary.reconciliation, pending: 1, confirmed: 1 },
    };
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "",
      review: afterChoiceSummary,
    });
    vi.mocked(queryImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        review: {
          summary: initialSummary,
          page: { rows: [firstAmbiguous], total: 2, page: 1, page_size: 1 },
        },
      })
      .mockResolvedValue({
        ok: true,
        review: {
          summary: afterChoiceSummary,
          page: { rows: [claimedRow], total: 1, page: 1, page_size: 1 },
        },
      });
    render(
      await ReviewPage({
        params: Promise.resolve({ id: summary.id }),
        searchParams: Promise.resolve({}),
      }),
    );
    const commit = screen.getByRole("button", { name: "Commit import" });
    expect(commit).toBeDisabled();
    expect(
      screen.getByText(/2 purchases still need a comparison decision across all pages/),
    ).toBeInTheDocument();
    expect(screen.getByText("New if kept (projected)")).toBeInTheDocument();
    expect(screen.getByText(/would be new if kept/)).toBeInTheDocument();
    expect(screen.getByText(/not a saved inclusion/)).toBeInTheDocument();
    await user.click(
      screen.getByRole("button", { name: "Show outstanding decisions across all pages" }),
    );
    expect(queryImportReviewAction).toHaveBeenCalledWith(summary.id, {
      page: 1,
      page_size: 200,
      pending_only: true,
    });
    expect(await screen.findByText("BETA ONE")).toBeInTheDocument();
    await user.click(
      screen.getByRole("button", { name: "Show classification and details for row 1" }),
    );
    await user.click(screen.getByRole("button", { name: "Compare saved purchases" }));
    const firstPanel = screen.getByRole("region", { name: "Compare row 2" });
    await user.click(within(firstPanel).getByRole("button", { name: /Match saved row 2/ }));
    expect(patchImportReviewAction).toHaveBeenCalledWith(
      summary.id,
      3,
      [{ row_id: "row-a", reconciliation_action: "match", match_target: "alpha-one" }],
      undefined,
    );
    await waitFor(() => expect(screen.getByText("BETA TWO")).toBeInTheDocument());
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    await user.click(
      screen.getByRole("button", { name: "Show classification and details for row 1" }),
    );
    expect(screen.getByText(/claimed by or released from another row/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Compare saved purchases" }));
    const panel = screen.getByRole("region", { name: "Compare row 3" });
    expect(within(panel).getByRole("button", { name: "Already claimed" })).toBeDisabled();
    expect(within(panel).getByRole("button", { name: /Match saved row 3/ })).toBeEnabled();
    expect(within(panel).queryByRole("button", { name: /Match saved row 2/ })).toBeNull();
    expect(panel).toHaveTextContent("Matching keeps 2026-04-03 (reporting month 2026-04)");
  });

  it("explains changed evidence, previous targets and correction context with keyboard activation", async () => {
    const user = userEvent.setup();
    const changedRow = {
      ...rows[0],
      row_id: "changed-row",
      source_row_number: 1,
      description: "ARROW CAFE 31/03",
      transaction_date: "2026-04-01",
      amount: "-39.00",
      reconciliation: {
        total: 1,
        action: null,
        target: null,
        previous: "match",
        previous_target: "previous-target",
        previous_support: "support-id",
        correction: { id: "support-id", version: 2 },
        pending: "changed",
        reasons: ["adjacent_text"],
      },
    };
    const changedSummary = {
      ...summary,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      reconciliation: {
        candidates: 1,
        singles: 1,
        ambiguous: 0,
        pairs: 1,
        pending: 1,
        exact: 0,
        confirmed: 0,
      },
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: changedSummary,
        page: { rows: [changedRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(queryImportCandidatesAction).mockResolvedValue({
      ok: true,
      candidates: {
        row_id: "changed-row",
        version: 3,
        total: 1,
        page: 1,
        items: [
          {
            id: "previous-target",
            statement_id: "owner",
            source: "standard_bank_pdf",
            filename: "earlier.pdf",
            start_date: "2026-03-01",
            end_date: "2026-04-30",
            row: 4,
            page: 2,
            date: "2026-03-31",
            amount: "-39.00",
            description: "ARROW CAFE 31/03",
            missing_primary: true,
            hidden: true,
            occupied: false,
            reason: "incoming_date_clue",
          },
        ],
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "",
      review: {
        ...changedSummary,
        version: 4,
        reconciliation: { ...changedSummary.reconciliation, pending: 0, confirmed: 1 },
      },
    });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: {
          ...changedSummary,
          version: 4,
          reconciliation: { ...changedSummary.reconciliation, pending: 0, confirmed: 1 },
        },
        page: { rows: [], total: 0, page: 1, page_size: 50 },
      },
    });
    render(
      await ReviewPage({
        params: Promise.resolve({ id: summary.id }),
        searchParams: Promise.resolve({}),
      }),
    );
    expect(screen.getByText(/Correction review/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    await user.click(
      screen.getByRole("button", { name: "Show classification and details for row 1" }),
    );
    const panel = screen.getByRole("region", { name: "Compare row 1" });
    expect(
      screen.getByText(/The available saved purchases or their details changed/),
    ).toBeInTheDocument();
    expect(panel).toHaveTextContent("An earlier upload confirmed this row as a match");
    expect(
      within(panel).getByRole("link", { name: "Earlier supporting statement" }),
    ).toHaveAttribute("href", "/imports/support-id");
    expect(panel).toHaveTextContent("No choice was copied");
    const compare = within(panel).getByRole("button", { name: "Compare saved purchases" });
    compare.focus();
    await user.keyboard("{Enter}");
    await waitFor(() =>
      expect(queryImportCandidatesAction).toHaveBeenCalledWith(summary.id, "changed-row", 3, 1),
    );
    expect(panel).toHaveTextContent("Previously matched to this saved purchase.");
    expect(panel).toHaveTextContent("(primary description unavailable)");
    expect(panel).toHaveTextContent("hidden");
    expect(panel).toHaveTextContent("reporting month 2026-03");
    expect(panel).toHaveTextContent("This is a clue, not a verified purchase date.");
    const matchButton = within(panel).getByRole("button", { name: /Match saved row 4/ });
    expect(matchButton).toBeEnabled();
    matchButton.focus();
    await user.keyboard(" ");
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        summary.id,
        3,
        [
          {
            row_id: "changed-row",
            reconciliation_action: "match",
            match_target: "previous-target",
          },
        ],
        undefined,
      ),
    );
  });

  it("renders compact rows with classification controls in expanded details", async () => {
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

    expect(screen.getByRole("heading", { level: 1, name: "Import review" })).toBeInTheDocument();
    expect(screen.getByText("File: review-statement.csv")).toBeInTheDocument();
    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Broken amount").length).toBeGreaterThan(0);
    expect(
      screen.getByRole("button", { name: "Use suggested tag Woolworths for row 1" }),
    ).toBeInTheDocument();
    const suggestedCount = screen.getByText("1 suggested");
    expect(suggestedCount).toBeInTheDocument();
    expect(suggestedCount).toHaveAttribute("title", "Suggested tag: Woolworths");
    expect(suggestedCount).toHaveClass("text-suggestion-line");
    expect(screen.getAllByText("None")[0]).toHaveClass(
      "review-classification-chip",
      "border-warning-line",
      "border-dashed",
    );
    expect(screen.getAllByText("Uncategorised")[0]).toHaveClass(
      "review-classification-chip",
      "border-warning-line",
      "border-dashed",
    );
    const selectedTagRow = screen.getAllByText("Existing coffee")[0].closest("tr") as HTMLElement;
    expect(within(selectedTagRow).getByText("Woolworths")).toHaveClass(
      "review-classification-chip",
      "border-success-line",
    );
    expect(within(selectedTagRow).getByText("Woolworths")).not.toHaveClass("border-dashed");
    expect(screen.queryByRole("region", { name: "Quick category" })).not.toBeInTheDocument();
    expect(
      screen.getByText("Invalid rows must be marked as skipped before committing."),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();

    await openClassification(user, 1);
    expect(screen.getByRole("button", { name: "Use Woolworths" })).toBeInTheDocument();
    await openClassification(user, 3);
    expect(screen.getByText("Matches an existing occurrence")).toBeInTheDocument();
    await openClassification(user, 4);
    expect(screen.getByText("Keep all in group")).toBeInTheDocument();

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).getByRole("link", { name: "Imports" })).toHaveAttribute(
      "aria-current",
      "page",
    );
  });

  it("lists every suggested tag in the suggestion-count tooltip", async () => {
    const checkers = { ...tag, id: "tag-checkers", display_name: "Checkers" };
    const multiSuggestionRow = {
      ...rows[0],
      suggested_tag_ids: [tag.id, checkers.id],
      selected_tag_ids: [],
    };
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [tag, checkers] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [multiSuggestionRow], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    const count = screen.getByText("2 suggested");
    expect(count).toHaveAttribute("title", "Suggested tags: Woolworths, Checkers");
    const describedBy = count.getAttribute("aria-describedby");
    expect(describedBy).not.toBeNull();
    expect(document.getElementById(describedBy as string)).toHaveTextContent(
      "Suggested tags: Woolworths, Checkers",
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
    expect(within(pages).getByLabelText("Rows per page")).toHaveValue("200");
    expect(
      within(pages).getByText(/rows currently included across the review/),
    ).toBeInTheDocument();
  });

  it("orders category and tag dropdowns by name", async () => {
    const user = userEvent.setup();
    const checkers = { ...tag, id: "tag-checkers", display_name: "Checkers" };
    const selectedCategoryRow = {
      ...rows[0],
      selected_category_id: groceries.id,
      selected_tag_ids: [],
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [travel, groceries] },
    });
    vi.mocked(listMerchantTags).mockResolvedValue({
      ok: true,
      value: { merchant_tags: [tag, checkers] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary,
        page: { rows: [selectedCategoryRow], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await openClassification(user, 1);
    expect(
      within(screen.getByLabelText("Category for row 1"))
        .getAllByRole("option")
        .map((option) => option.textContent),
    ).toEqual(["Choose a category…", "Groceries (Expense)", "Travel (Expense)"]);
    expect(
      within(screen.getByLabelText("Choose another tag"))
        .getAllByRole("option")
        .map((option) => option.textContent),
    ).toEqual(["Select a tag…", "Checkers", "Woolworths"]);
  });

  it("creates a category inline and assigns it to the row", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 50 } },
    });
    vi.mocked(createCategoryAction).mockResolvedValue({
      ok: true,
      message: "Category created.",
      value: {
        id: "cat-pet",
        display_name: "Pet care",
        kind: "Expense",
        is_system: false,
        is_default: false,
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

    await openClassification(user, 1);
    expect(screen.getByLabelText("New category kind for row 1")).toHaveValue("Expense");
    await user.type(screen.getByLabelText("New category name for row 1"), "Pet care");
    await user.click(screen.getByRole("button", { name: "Create and add a category for row 1" }));

    await waitFor(() => expect(createCategoryAction).toHaveBeenCalledTimes(1));
    const createdForm = vi.mocked(createCategoryAction).mock.calls[0][0];
    expect(createdForm.get("display_name")).toBe("Pet care");
    expect(createdForm.get("kind")).toBe("Expense");
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: "cat-pet" }],
        undefined,
      ),
    );
  });

  it("suggests explicit category choices to similar rows without auto-applying them", async () => {
    const user = userEvent.setup();
    const sourceRow = {
      ...rows[0],
      row_id: "row-ww-1",
      source_line: 200,
      source_row_number: 1,
      raw_values: {
        date: "2026/08/25",
        amount: "-1459.85",
        description: "WOOLWORTHS 410586*6466 22 AUG",
      },
      transaction_date: "2026-08-25",
      description: "WOOLWORTHS 410586*6466 22 AUG",
      amount: "-1459.85",
      suggested_tag_ids: [],
      selected_tag_ids: [],
      suggested_category_id: null,
      selected_category_id: null,
      category_decided: false,
    };
    const targetRow = {
      ...sourceRow,
      row_id: "row-ww-2",
      source_line: 210,
      source_row_number: 2,
      raw_values: {
        date: "2026/08/25",
        amount: "-372.93",
        description: "WOOLWORTHS 410586*6466 24 AUG",
      },
      description: "WOOLWORTHS 410586*6466 24 AUG",
      amount: "-372.93",
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 2, categorised_count: 0 },
        page: { rows: [sourceRow, targetRow], total: 2, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction)
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, imported_count: 2, categorised_count: 1, version: 4 },
      })
      .mockResolvedValueOnce({
        ok: true,
        message: "Review updated.",
        review: { ...summary, imported_count: 2, categorised_count: 2, version: 5 },
      });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await openClassification(user, 1);
    await user.selectOptions(screen.getByLabelText("Category for row 1"), groceries.id);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        1,
        "review-id",
        3,
        [{ row_id: "row-ww-1", selected_category_id: groceries.id }],
        undefined,
      ),
    );

    const targetMainRow = screen
      .getAllByText("WOOLWORTHS 410586*6466 24 AUG")[0]
      .closest("tr") as HTMLElement;
    expect(
      within(targetMainRow).getByRole("button", {
        name: "Use suggested category Groceries for row 2",
      }),
    ).toBeInTheDocument();
    expect(screen.getByText("Suggested in this import")).toHaveClass("text-suggestion-line");
    expect(within(targetMainRow).queryByText("Uncategorised")).not.toBeInTheDocument();
    expect(
      within(targetMainRow).getByRole("button", {
        name: "Show classification and details for row 2",
      }),
    ).toBeInTheDocument();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);

    await openClassification(user, 2);
    expect(screen.getByText("Chosen for a similar row in this import")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Use Groceries for row 2" })).toBeInTheDocument();
    await user.click(
      screen.getByRole("button", { name: "Use suggested category Groceries for row 2" }),
    );
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-ww-2", selected_category_id: groceries.id }],
        undefined,
      ),
    );
    expect(within(targetMainRow).getByText("Saved for import")).toBeInTheDocument();
  });

  it("applies ignored keywords to same-review category suggestions", async () => {
    const user = userEvent.setup();
    const sourceRow = {
      ...rows[0],
      row_id: "row-mag-1",
      source_line: 200,
      source_row_number: 1,
      raw_values: {
        date: "2026/08/25",
        amount: "-1459.85",
        description: "MAGTAPE WOOLWORTHS SANDTON",
      },
      transaction_date: "2026-08-25",
      description: "MAGTAPE WOOLWORTHS SANDTON",
      amount: "-1459.85",
      suggested_tag_ids: [],
      selected_tag_ids: [],
      suggested_category_id: null,
      selected_category_id: null,
      category_decided: false,
    };
    const targetRow = {
      ...sourceRow,
      row_id: "row-mag-2",
      source_line: 210,
      source_row_number: 2,
      raw_values: {
        date: "2026/08/25",
        amount: "-372.93",
        description: "MAGTAPE SPAR MENLYN",
      },
      description: "MAGTAPE SPAR MENLYN",
      amount: "-372.93",
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: { categories: [groceries, travel] },
    });
    vi.mocked(listSuggestionExclusions).mockResolvedValue({
      ok: true,
      value: {
        suggestion_exclusions: [
          {
            id: "exclusion-id",
            keyword: "magtape",
            created_at: "2026-01-01T00:00:00Z",
            updated_at: "2026-01-01T00:00:00Z",
          },
        ],
        built_in_keywords: [],
      },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 2, categorised_count: 0 },
        page: { rows: [sourceRow, targetRow], total: 2, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValueOnce({
      ok: true,
      message: "Review updated.",
      review: { ...summary, imported_count: 2, categorised_count: 1, version: 4 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await openClassification(user, 1);
    await user.selectOptions(screen.getByLabelText("Category for row 1"), groceries.id);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-mag-1", selected_category_id: groceries.id }],
        undefined,
      ),
    );

    const targetMainRow = screen
      .getAllByText("MAGTAPE SPAR MENLYN")[0]
      .closest("tr") as HTMLElement;
    expect(
      within(targetMainRow).queryByRole("button", { name: /Use suggested category/ }),
    ).not.toBeInTheDocument();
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

    await openClassification(user, 1);
    await user.type(screen.getByLabelText("New tag name for row 1"), "Landlord");
    await user.click(screen.getByRole("button", { name: "Create and add a tag for row 1" }));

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

  it("requires an explicit keep-without-description decision before committing", async () => {
    const user = userEvent.setup();
    const unreadableRow = {
      ...rows[0],
      row_id: "row-9",
      source_line: 2,
      source_row_number: 1,
      raw_values: { date: "09 Mar", description: "No description", amount: "-40.00" },
      transaction_date: "2026-03-26",
      description: "No description",
      amount: "-40.00",
      validation_codes: [],
      warnings: ["description_unavailable", "date_before_coverage"],
      duplicate_state: "none",
      duplicate_reasons: [],
      matching_import_ids: [],
      near_candidates: [],
      near_candidate_total: 0,
      within_file_group: null,
      within_file_state: "none",
      skip: false,
      override: false,
      keep_without_description: false,
      suggested_tag_ids: [],
      selected_tag_ids: [],
      suggested_category_id: null,
      selected_category_id: null,
      category_decided: false,
    };
    const descriptionSummary = {
      ...summary,
      source_kind: "fnb_credit_card_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: descriptionSummary,
        page: { rows: [unreadableRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...descriptionSummary, version: 4, description_decision_count: 0 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText(
        /without a readable description need a description entry, a “Keep without description” decision/,
      ),
    ).toBeInTheDocument();
    expect(
      screen.getByText("Before the confirmed coverage start; kept at its printed date."),
    ).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();

    const keep = screen.getByRole("checkbox", { name: "Keep row 1 without description" });
    expect(keep).not.toBeChecked();
    await user.click(keep);

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-9", keep_without_description: true }],
        undefined,
      ),
    );
    expect(screen.getByRole("checkbox", { name: "Keep row 1 without description" })).toBeChecked();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
  });

  it("lets the customer enter a description for an unavailable row and clears the blocker", async () => {
    const user = userEvent.setup();
    const unreadableRow = {
      ...rows[0],
      row_id: "row-9",
      source_line: 2,
      source_row_number: 1,
      raw_values: { date: "09 Mar", description: "No description", amount: "-40.00" },
      transaction_date: "2026-03-26",
      description: "No description",
      entered_description: null,
      amount: "-40.00",
      validation_codes: [],
      warnings: ["description_unavailable"],
      duplicate_state: "none",
      duplicate_reasons: [],
      matching_import_ids: [],
      near_candidates: [],
      near_candidate_total: 0,
      within_file_group: null,
      within_file_state: "none",
      skip: false,
      override: false,
      keep_without_description: false,
      suggested_tag_ids: [],
      selected_tag_ids: [],
      suggested_category_id: null,
      selected_category_id: null,
      category_decided: false,
    };
    const descriptionSummary = {
      ...summary,
      source_kind: "fnb_cheque_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
    };
    const updatedSummary = {
      ...descriptionSummary,
      version: 4,
      description_decision_count: 0,
    };
    const updatedRow = {
      ...unreadableRow,
      description: "Synthetic Shop",
      entered_description: "Synthetic Shop",
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: descriptionSummary,
        page: { rows: [unreadableRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: updatedSummary,
    });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: updatedSummary,
        page: { rows: [updatedRow], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    const input = screen.getByRole("textbox", { name: "Description for row 1" });
    expect(input).toHaveValue("");
    fireEvent.change(input, { target: { value: "Synthetic Shop" } });
    await user.click(screen.getByRole("button", { name: "Save description" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-9", description: "Synthetic Shop" }],
        undefined,
      ),
    );
    expect(screen.getByText("Synthetic Shop")).toBeInTheDocument();
    expect(screen.getByText("Using your description")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
    expect(
      screen.queryByRole("checkbox", { name: "Keep row 1 without description" }),
    ).not.toBeInTheDocument();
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

    const activeRow = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    const invalidRow = screen.getAllByText("Broken amount")[0].closest("tr") as HTMLElement;
    const suppressedRow = screen.getAllByText("Existing coffee")[0].closest("tr") as HTMLElement;
    expect(activeRow).not.toHaveClass("finance-review-row-skipped");
    expect(invalidRow).toHaveClass("finance-review-row-skipped");
    expect(suppressedRow).toHaveClass("finance-review-row-skipped");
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
    expect(suppressedRow).not.toHaveClass("finance-review-row-skipped");
    expect(invalidRow).toHaveClass("finance-review-row-skipped");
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
      200,
      "asc",
      true,
      false,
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
      200,
      "asc",
      false,
      true,
      false,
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
        searchParams: Promise.resolve({ untagged: "true", comparison: "exclude" }),
      }),
    );

    await user.type(screen.getByLabelText("Filter description"), "  Spar  ");
    await user.click(screen.getByRole("button", { name: "Filter" }));

    expect(queryImportReviewAction).toHaveBeenCalledWith("review-id", {
      page: 1,
      page_size: 200,
      sort_direction: "asc",
      untagged: true,
      comparison: "exclude",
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
      200,
      "asc",
      false,
      true,
      false,
      false,
      true,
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
        searchParams: Promise.resolve({ page_size: "50" }),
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

  it("keeps the private description filter after a same-view server refresh", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview)
      .mockResolvedValueOnce({
        ok: true,
        value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
      })
      .mockResolvedValueOnce({
        ok: true,
        value: {
          summary: { ...summary, version: 4 },
          page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 },
        },
      });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...summary, version: 4 },
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.type(screen.getByLabelText("Filter description"), "Woolworths");
    await user.click(screen.getByRole("button", { name: "Filter" }));
    await waitFor(() => expect(queryImportReviewAction).toHaveBeenCalledTimes(1));

    await user.click(
      screen.getByRole("button", { name: "Use suggested tag Woolworths for row 1" }),
    );
    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));

    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await waitFor(() =>
      expect(screen.getByLabelText("Filter description")).toHaveValue("Woolworths"),
    );
    expect(
      screen.getByText(/Showing 1 row whose description contains “Woolworths”/),
    ).toBeInTheDocument();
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
    expect(screen.queryByText("Matches an existing occurrence")).not.toBeInTheDocument();

    await user.click(
      within(row as HTMLElement).getByRole("button", {
        name: "Show classification and details for row 3",
      }),
    );

    expect(
      within(row as HTMLElement).getByRole("button", {
        name: "Hide classification and details for row 3",
      }),
    ).toBeInTheDocument();
    expect(screen.getByText("Matches an existing occurrence")).toBeVisible();

    await user.click(
      within(row as HTMLElement).getByRole("button", {
        name: "Hide classification and details for row 3",
      }),
    );
    expect(screen.queryByText("Matches an existing occurrence")).not.toBeInTheDocument();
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
      value: { summary, page: { rows, total: 4, page: 1, page_size: 200 } },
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
      200,
      "asc",
      false,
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
      200,
      "asc",
      false,
      false,
      true,
      false,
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
      200,
      "asc",
      false,
      false,
      false,
      true,
      false,
    );
    expect(screen.getByRole("checkbox", { name: "Exclude duplicates" })).toBeChecked();
  });

  it("excludes possible previous import matches when the filter is enabled", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows: [rows[0]], total: 1, page: 1, page_size: 50 } },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ comparison: "exclude" }),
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
      true,
    );
    expect(
      screen.getByRole("checkbox", { name: "Hide rows with possible previous import matches" }),
    ).toBeChecked();
  });

  it("changes only the URL when hiding or showing comparisons, even with decisions off page", async () => {
    const user = userEvent.setup();
    testRouter.push.mockReset();
    const largeSummary = {
      ...summary,
      total_rows: 203,
      skipped_count: 0,
      reconciliation: {
        candidates: 202,
        singles: 202,
        ambiguous: 0,
        pairs: 202,
        pending: 0,
        exact: 0,
        confirmed: 1,
      },
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary: largeSummary, page: { rows, total: 203, page: 1, page_size: 50 } },
    });

    const view = render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(
      screen.getByRole("checkbox", { name: "Hide rows with possible previous import matches" }),
    );

    expect(testRouter.push.mock.calls[0][0]).toContain("comparison=exclude");
    view.unmount();
    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ comparison: "exclude" }),
      }),
    );
    await user.click(
      screen.getByRole("checkbox", { name: "Hide rows with possible previous import matches" }),
    );
    expect(testRouter.push.mock.calls[1][0]).not.toContain("comparison=");
    expect(patchImportReviewAction).not.toHaveBeenCalled();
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
      200,
      "desc",
      false,
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Sort by date")).toHaveValue("desc");
  });

  it("defaults to 200 rows per page for an unsupported size", async () => {
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: { summary, page: { rows, total: 4, page: 1, page_size: 200 } },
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
      200,
      "asc",
      false,
      false,
      false,
      false,
      false,
    );
    expect(screen.getByLabelText("Rows per page")).toHaveValue("200");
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
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: { ...summary, version: 4 },
        page: { rows: [], total: 0, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ untagged: "true" }),
      }),
    );

    expect(screen.getAllByText("Woolworths groceries").length).toBeGreaterThan(0);
    await user.type(screen.getByLabelText("Filter description"), "coffee");
    await user.click(
      screen.getByRole("button", { name: "Use suggested tag Woolworths for row 1" }),
    );

    await waitFor(() => expect(patchImportReviewAction).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(screen.queryAllByText("Woolworths groceries")).toHaveLength(0));
    await waitFor(() =>
      expect(queryImportReviewAction).toHaveBeenCalledWith("review-id", {
        page: 1,
        page_size: 200,
        sort_direction: "asc",
        untagged: true,
      }),
    );
    expect(screen.getByLabelText("Filter description")).toHaveValue("coffee");
    expect(testRouter.refresh).not.toHaveBeenCalled();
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
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: { ...summary, version: 4 },
        page: { rows: [rows[3]], total: 1, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ duplicates: "possible" }),
      }),
    );

    expect(screen.getByText("Row 1")).toBeInTheDocument();
    await user.click(
      screen.getByRole("button", { name: "Show classification and details for row 1" }),
    );
    await user.click(screen.getByRole("button", { name: "Keep all in group" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-4", within_file_group: "group-1", within_file_action: "keep_all" }],
        undefined,
      ),
    );
    await waitFor(() =>
      expect(queryImportReviewAction).toHaveBeenCalledWith("review-id", {
        page: 1,
        page_size: 200,
        sort_direction: "asc",
        duplicates: "possible",
      }),
    );
    expect(testRouter.refresh).not.toHaveBeenCalled();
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
    const compactUse = screen.getByRole("button", {
      name: "Use suggested category Groceries for row 1",
    });
    expect(compactUse).toBeEnabled();
    expect(compactUse).toHaveTextContent("Use Groceries");
    await openClassification(user, 1);
    expect(screen.getByText("Evidence: Used for 6 of 8 similar transactions")).toBeInTheDocument();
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

    await user.click(
      screen.getByRole("button", { name: "Use suggested category Groceries for row 1" }),
    );
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenLastCalledWith(
        "review-id",
        4,
        [{ row_id: "row-1", selected_category_id: groceries.id }],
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
    const user = userEvent.setup();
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
    const row = screen.getAllByText("Woolworths groceries")[0].closest("tr") as HTMLElement;
    expect(within(row).getByText("Category list unavailable")).toBeInTheDocument();
    await openClassification(user, 1);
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

    await waitFor(() =>
      expect(screen.getByText(/That category is no longer available/)).toBeInTheDocument(),
    );
    expect(screen.getByText("Not confirmed")).toBeInTheDocument();
    const neighborRow = screen.getAllByText("Same coffee")[0].closest("tr") as HTMLElement;
    expect(within(neighborRow).getByText("Travel")).toBeInTheDocument();
    expect(within(neighborRow).getByText("Saved for import")).toBeInTheDocument();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("keeps ordinary commit available with unresolved category choices", async () => {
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

    await openClassification(user, 1);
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
        "/imports/review/review-id?page=1&page_size=200&sort_direction=asc",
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

    const neighborRow = screen.getAllByText("Plain coffee")[0].closest("tr") as HTMLElement;
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Clear" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        1,
        "review-id",
        3,
        [{ row_id: "row-1", selected_category_id: null }],
        undefined,
      ),
    );
    expect(within(neighborRow).getByText("Travel")).toBeInTheDocument();
    expect(within(neighborRow).getByText("Saved for import")).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Restore suggestion" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenNthCalledWith(
        2,
        "review-id",
        4,
        [{ row_id: "row-1", reset_category_to_suggestion: true }],
        undefined,
      ),
    );
    expect(screen.getByText("Not confirmed")).toBeInTheDocument();
    expect(within(neighborRow).getByText("Travel")).toBeInTheDocument();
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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
    expect(screen.getAllByText("Saved for import").length).toBeGreaterThan(0);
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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

    await waitFor(() => expect(screen.getAllByText("Saved for import").length).toBeGreaterThan(0));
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Refresh duplicates" }));

    await waitFor(() =>
      expect(screen.getAllByText(/latest review state is unknown/).length).toBeGreaterThan(0),
    );
    expect(screen.getByLabelText("Category for row 1")).toBeDisabled();
    expect(refreshImportReviewAction).toHaveBeenCalledTimes(1);
  });

  it("explains how to recover when an outdated correction cannot be refreshed", async () => {
    const user = userEvent.setup();
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, needs_refresh: true },
        page: { rows, total: 4, page: 1, page_size: 50 },
      },
    });
    vi.mocked(refreshImportReviewAction).mockResolvedValue({
      ok: false,
      errorKind: "review_stale",
      message: "This review is out of date.",
    });
    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );
    await user.click(screen.getByRole("button", { name: "Refresh duplicates" }));
    expect(
      await screen.findByText(/start from the later supporting statement if it is still available/),
    ).toHaveTextContent("Saved activity is unchanged.");
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(refreshImportReviewAction).toHaveBeenCalledTimes(1);
    expect(commitImportReviewAction).not.toHaveBeenCalled();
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));
    await waitFor(() => expect(screen.getAllByText("Saved for import").length).toBeGreaterThan(0));

    // The page-2 server read was started before the save acknowledgement, so
    // it carries the older version. Its rows must not become active controls.
    view.rerender(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({ page: "2", page_size: "1" }),
      }),
    );
    await waitFor(() => expect(testRouter.refresh).toHaveBeenCalled());
    expect(
      screen.getByRole("button", { name: "Hide classification and details for row 1" }),
    ).toBeDisabled();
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
    expect(
      screen.getByRole("button", { name: "Show classification and details for row 2" }),
    ).toBeEnabled();
    expect(patchImportReviewAction).toHaveBeenCalledTimes(1);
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
          "/imports/review/review-id?page=1&page_size=200&sort_direction=asc",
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
    await openClassification(user, 1);
    await user.click(screen.getByRole("button", { name: "Use Groceries for row 1" }));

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

  it("does not offer Use for an unresolved within-file row", async () => {
    const user = userEvent.setup();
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

    await openClassification(user, 1);
    expect(screen.getByText(/This row repeats within the file/)).toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: "Use Groceries for row 1" }),
    ).not.toBeInTheDocument();
  });

  it("does not offer Use for an archived suggestion", async () => {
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

    await openClassification(userEvent.setup(), 1);
    const categorySection = screen.getByLabelText("Row 1 category classification");
    expect(
      within(categorySection).getByText(/Suggestion unavailable — choose a category/),
    ).toBeInTheDocument();
    expect(
      within(categorySection).queryByRole("button", { name: /^Use / }),
    ).not.toBeInTheDocument();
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

  it("pauses same-review suggestions and warns when ignored keywords fail to load", async () => {
    vi.mocked(listSuggestionExclusions).mockResolvedValue({
      ok: false,
      kind: "unavailable",
      message: "unavailable",
      authRequired: false,
    } as never);
    const decided = {
      ...rows[0],
      row_id: "row-paused-1",
      description: "Woolworths groceries",
      selected_category_id: "cat-groceries",
      category_decided: true,
    };
    const target = {
      ...rows[0],
      row_id: "row-paused-2",
      description: "Woolworths groceries north",
      selected_category_id: null,
      category_decided: false,
      suggested_category_id: null,
    };
    vi.mocked(listCategories).mockResolvedValue({
      ok: true,
      value: {
        categories: [
          {
            id: "cat-groceries",
            display_name: "Groceries",
            kind: "Expense" as const,
            is_system: false,
            is_default: false,
            is_archived: false,
            transaction_count: 1,
            created_at: "2024-01-01T00:00:00Z",
            updated_at: "2024-01-01T00:00:00Z",
          },
        ],
      },
    });
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: { ...summary, imported_count: 2 },
        page: { rows: [decided, target], total: 2, page: 1, page_size: 50 },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.getByText(/Ignored keywords could not be loaded, so suggestions from similar rows/),
    ).toBeInTheDocument();
    expect(screen.queryByText("Suggested in this import")).not.toBeInTheDocument();
    expect(
      screen.queryByRole("button", { name: /Use suggested category Groceries for row 2/ }),
    ).not.toBeInTheDocument();
  });

  it("blocks an uncertain description match and offers include-as-distinct or replace", async () => {
    const user = userEvent.setup();
    const ambiguousRow = {
      ...rows[0],
      row_id: "row-ambiguous",
      source_line: 20,
      source_row_number: 1,
      raw_values: { date: "09 Mar", description: "Synthetic Readable Now", amount: "-100.00" },
      transaction_date: "2026-05-01",
      description: "Synthetic Readable Now",
      amount: "-100.00",
      validation_codes: [],
      warnings: [],
      duplicate_state: "none",
      duplicate_reasons: ["near_match", "ambiguous_description_match"],
      matching_import_ids: [],
      near_candidates: [
        {
          candidate_id: "existing-transaction-id",
          source: "existing",
          import_id: "import-id",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "SYNTHCARD 01 May",
          similarity: 0.2,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
      ],
      near_candidate_total: 1,
      within_file_group: null,
      within_file_state: "none",
      skip: false,
      override: false,
      replace_transaction_id: null,
      suggested_tag_ids: [],
      selected_tag_ids: [],
      suggested_category_id: null,
      selected_category_id: null,
      category_decided: false,
    };
    const ambiguousSummary = {
      ...summary,
      source_kind: "fnb_cheque_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 0,
      ambiguous_match_pending_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 1,
      exact_override_count: 0,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: ambiguousSummary,
        page: { rows: [ambiguousRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: {
        ...ambiguousSummary,
        version: 4,
        ambiguous_match_pending_count: 0,
        suppressed_count: 1,
        imported_count: 0,
      },
    });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: {
          ...ambiguousSummary,
          version: 4,
          ambiguous_match_pending_count: 0,
          suppressed_count: 1,
          imported_count: 0,
        },
        page: {
          rows: [
            {
              ...ambiguousRow,
              replace_transaction_id: "existing-transaction-id",
            },
          ],
          total: 1,
          page: 1,
          page_size: 50,
        },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(screen.getByText("Blocks import")).toHaveAttribute(
      "title",
      expect.stringContaining("Uncertain description match"),
    );
    expect(screen.getByText("Needs match decision")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeDisabled();
    expect(screen.getByRole("button", { name: "Include as distinct" })).toBeInTheDocument();

    await openClassification(user, 1);
    expect(screen.getByText(/Existing description: “SYNTHCARD 01 May”/)).toBeInTheDocument();
    expect(screen.getByText(/New description: “Synthetic Readable Now”/)).toBeInTheDocument();
    expect(
      screen.getByRole("button", { name: "Replace existing description" }),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Replace existing description" }));

    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [
          {
            row_id: "row-ambiguous",
            replace_existing_description: true,
            replace_transaction_id: "existing-transaction-id",
          },
        ],
        undefined,
      ),
    );
    expect(screen.getByText(/Replaces existing description/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
  });

  it("allows including an uncertain description match as a distinct transaction", async () => {
    const user = userEvent.setup();
    const ambiguousRow = {
      ...rows[0],
      row_id: "row-ambiguous",
      duplicate_reasons: ["near_match", "ambiguous_description_match"],
      near_candidates: [
        {
          candidate_id: "existing-transaction-id",
          source: "existing",
          import_id: "import-id",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "SYNTHCARD 01 May",
          similarity: 0.2,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
      ],
      near_candidate_total: 1,
      skip: false,
      override: false,
      replace_transaction_id: null,
    };
    const ambiguousSummary = {
      ...summary,
      source_kind: "fnb_cheque_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 0,
      ambiguous_match_pending_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 1,
      exact_override_count: 0,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: ambiguousSummary,
        page: { rows: [ambiguousRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: { ...ambiguousSummary, version: 4, ambiguous_match_pending_count: 0 },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("button", { name: "Include as distinct" }));
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [{ row_id: "row-ambiguous", override: true }],
        undefined,
      ),
    );
    expect(screen.getByRole("button", { name: "Included as distinct" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Commit import" })).toBeEnabled();
  });

  it("requires an explicit replacement target when multiple existing descriptions match", async () => {
    const user = userEvent.setup();
    const ambiguousRow = {
      ...rows[0],
      row_id: "row-multi-ambiguous",
      raw_values: { date: "09 Mar", description: "Synthetic Readable Now", amount: "-100.00" },
      transaction_date: "2026-05-01",
      description: "Synthetic Readable Now",
      warnings: [],
      duplicate_state: "none",
      duplicate_reasons: ["near_match", "ambiguous_description_match"],
      near_candidates: [
        {
          candidate_id: "candidate-one",
          source: "existing",
          import_id: "import-one",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "SYNTHCARD ONE",
          similarity: 0.1,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
        {
          candidate_id: "candidate-two",
          source: "existing",
          import_id: "import-two",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "SYNTHCARD TWO",
          similarity: 0.2,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
      ],
      near_candidate_total: 2,
      skip: false,
      override: false,
      replace_transaction_id: null,
    };
    const ambiguousSummary = {
      ...summary,
      source_kind: "fnb_cheque_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 0,
      ambiguous_match_pending_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 2,
      exact_override_count: 0,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: ambiguousSummary,
        page: { rows: [ambiguousRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: {
        ...ambiguousSummary,
        version: 4,
        ambiguous_match_pending_count: 0,
        suppressed_count: 1,
        imported_count: 0,
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    expect(
      screen.queryByRole("button", { name: "Replace existing description" }),
    ).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Choose replacement target" }));
    expect(
      screen.getByRole("button", { name: /Replace existing description SYNTHCARD ONE/ }),
    ).toBeInTheDocument();
    const second = screen.getByRole("button", {
      name: /Replace existing description SYNTHCARD TWO/,
    });
    await user.click(second);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [
          {
            row_id: "row-multi-ambiguous",
            replace_existing_description: true,
            replace_transaction_id: "candidate-two",
          },
        ],
        undefined,
      ),
    );
  });

  it("distinguishes identical fallback replacement targets by reference and marks the chosen target", async () => {
    const user = userEvent.setup();
    const ambiguousRow = {
      ...rows[0],
      row_id: "row-identical-targets",
      raw_values: { date: "09 Mar", description: "Synthetic Readable Now", amount: "-100.00" },
      transaction_date: "2026-05-01",
      description: "Synthetic Readable Now",
      warnings: [],
      duplicate_state: "none",
      duplicate_reasons: ["near_match", "ambiguous_description_match"],
      near_candidates: [
        {
          candidate_id: "candidate-alpha",
          source: "existing",
          import_id: "import-shared",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "No description",
          similarity: 0.1,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
        {
          candidate_id: "candidate-beta",
          source: "existing",
          import_id: "import-shared",
          transaction_date: "2026-05-01",
          amount: "-100.00",
          description: "No description",
          similarity: 0.2,
          reasons: ["near_match", "ambiguous_description_match"],
          existing_description_unavailable: true,
          existing_description_replaceable: true,
        },
      ],
      near_candidate_total: 2,
      skip: false,
      override: false,
      replace_transaction_id: null,
    };
    const ambiguousSummary = {
      ...summary,
      source_kind: "fnb_cheque_pdf",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      description_decision_count: 0,
      ambiguous_match_pending_count: 1,
      within_file_pending_count: 0,
      possible_duplicate_count: 2,
      exact_override_count: 0,
    };
    const updatedSummary = {
      ...ambiguousSummary,
      version: 4,
      ambiguous_match_pending_count: 0,
      imported_count: 0,
      suppressed_count: 1,
    };
    vi.mocked(getImportReview).mockResolvedValue({
      ok: true,
      value: {
        summary: ambiguousSummary,
        page: { rows: [ambiguousRow], total: 1, page: 1, page_size: 50 },
      },
    });
    vi.mocked(patchImportReviewAction).mockResolvedValue({
      ok: true,
      message: "Review updated.",
      review: updatedSummary,
    });
    vi.mocked(queryImportReviewAction).mockResolvedValue({
      ok: true,
      review: {
        summary: updatedSummary,
        page: {
          rows: [
            {
              ...ambiguousRow,
              replace_transaction_id: "candidate-beta",
            },
          ],
          total: 1,
          page: 1,
          page_size: 50,
        },
      },
    });

    render(
      await ReviewPage({
        params: Promise.resolve({ id: "review-id" }),
        searchParams: Promise.resolve({}),
      }),
    );

    await user.click(screen.getByRole("button", { name: "Choose replacement target" }));
    expect(
      screen.getAllByText(/Existing description: “No description” · New description:/),
    ).toHaveLength(2);
    expect(
      screen.getByText(
        /Reference: import import-shared · record candidate-alpha · 2026-05-01 · -100.00/,
      ),
    ).toBeInTheDocument();
    expect(
      screen.getByText(
        /Reference: import import-shared · record candidate-beta · 2026-05-01 · -100.00/,
      ),
    ).toBeInTheDocument();
    const beta = screen.getByRole("button", {
      name: "Replace existing description No description import import-shared · record candidate-beta · 2026-05-01 · -100.00",
    });
    await user.click(beta);
    await waitFor(() =>
      expect(patchImportReviewAction).toHaveBeenCalledWith(
        "review-id",
        3,
        [
          {
            row_id: "row-identical-targets",
            replace_existing_description: true,
            replace_transaction_id: "candidate-beta",
          },
        ],
        undefined,
      ),
    );
    expect(screen.getByText("Chosen replacement target")).toBeInTheDocument();
    expect(
      screen.getByText(
        /Chosen target: import import-shared · record candidate-beta · 2026-05-01 · -100.00/,
      ),
    ).toBeInTheDocument();
    expect(screen.getByText(/Replaces existing description/)).toHaveAttribute(
      "title",
      "import import-shared · record candidate-beta · 2026-05-01 · -100.00",
    );
  });
});
