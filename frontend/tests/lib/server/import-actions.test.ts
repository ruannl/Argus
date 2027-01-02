import { beforeEach, describe, expect, it, vi } from "vitest";
import { observationSink } from "./operational-health/test-sink";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("next/cache", () => ({
  revalidatePath: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  abandonImportReview: vi.fn(),
  commitImportReview: vi.fn(),
  deleteImportStatement: vi.fn(),
  getImportReviewOwnership: vi.fn(),
  patchImportReview: vi.fn(),
  queryImportReview: vi.fn(),
  queryImportCandidates: vi.fn(),
  refreshImportReview: vi.fn(),
  setImportVisibility: vi.fn(),
}));

import { auth } from "@/auth";
import { revalidatePath } from "next/cache";
import {
  abandonImportReview,
  commitImportReview,
  deleteImportStatement,
  getImportReviewOwnership,
  patchImportReview,
  queryImportCandidates,
  queryImportReview,
  refreshImportReview,
  setImportVisibility,
} from "@/lib/server/backend-client";
import {
  abandonImportReviewAction,
  commitImportReviewAction,
  deleteImportStatementAction,
  patchImportReviewAction,
  queryImportCandidatesAction,
  queryImportReviewAction,
  refreshImportReviewAction,
  setImportVisibilityAction,
} from "@/lib/server/import-actions";

const summary = {
  id: "review-id",
  financial_account_id: "account-id",
  source_kind: "fnb_csv",
  start_date: "2024-01-01",
  end_date: "2024-01-31",
  version: 2,
  status: "Prepared",
  expires_at: "2030-01-02T00:00:00Z",
  total_rows: 3,
  imported_count: 3,
  suppressed_count: 0,
  skipped_count: 0,
  invalid_unskipped_count: 0,
  within_file_pending_count: 0,
  possible_duplicate_count: 0,
  exact_override_count: 0,
  categorised_count: 0,
  statement_override: false,
  statement_override_count: 0,
  summary_hash: "hash",
};

const statement = {
  id: "statement-id",
  financial_account_id: "account-id",
  source_type: "fnb_csv",
  statement_label: "Statement",
  source_filename: "statement.csv",
  start_date: "2024-01-01",
  end_date: "2024-01-31",
  total_rows: 3,
  imported_count: 3,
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
};

describe("import server actions", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(revalidatePath).mockReset();
    vi.mocked(patchImportReview).mockReset();
    vi.mocked(queryImportReview).mockReset();
    vi.mocked(queryImportCandidates).mockReset();
    vi.mocked(refreshImportReview).mockReset();
    vi.mocked(commitImportReview).mockReset();
    vi.mocked(getImportReviewOwnership).mockReset();
    vi.mocked(abandonImportReview).mockReset();
    vi.mocked(setImportVisibility).mockReset();
    vi.mocked(deleteImportStatement).mockReset();
    vi.mocked(auth).mockResolvedValue({
      expires: "2030-01-01T00:00:00.000Z",
      authenticated: true,
      user: { backendToken: "backend-token" },
    } as never);
  });

  it("queries a review page with private description filter text", async () => {
    const sink = observationSink();
    const detail = { summary, page: { rows: [], total: 0, page: 1, page_size: 50 } };
    try {
      vi.mocked(queryImportReview).mockResolvedValue({ ok: true, value: detail });
      const query = {
        page: 1,
        page_size: 50,
        sort_direction: "asc" as const,
        description: "PrivateSpar_7731",
      };

      await expect(queryImportReviewAction("review-id", query)).resolves.toEqual({
        ok: true,
        review: detail,
      });
      expect(queryImportReview).toHaveBeenCalledWith("backend-token", "review-id", query);
      expect(revalidatePath).not.toHaveBeenCalled();
      expect(JSON.stringify(sink.events)).not.toContain("PrivateSpar_7731");
    } finally {
      sink.restore();
    }
  });

  it("rejects an overlong description filter before calling the backend", async () => {
    const result = await queryImportReviewAction("review-id", { description: "a".repeat(201) });

    expect(result).toMatchObject({ ok: false, errorKind: "invalid_request" });
    expect(queryImportReview).not.toHaveBeenCalled();
  });

  it("forwards the CSV/PDF comparison exclusion filter and rejects other values", async () => {
    const detail = { summary, page: { rows: [], total: 0, page: 1, page_size: 50 } };
    vi.mocked(queryImportReview).mockResolvedValue({ ok: true, value: detail });

    await expect(
      queryImportReviewAction("review-id", { page: 1, page_size: 50, comparison: "exclude" }),
    ).resolves.toEqual({ ok: true, review: detail });
    expect(queryImportReview).toHaveBeenCalledWith("backend-token", "review-id", {
      page: 1,
      page_size: 50,
      comparison: "exclude",
    });

    const rejected = await queryImportReviewAction("review-id", {
      comparison: "include",
    } as never);
    expect(rejected).toMatchObject({ ok: false, errorKind: "invalid_request" });
    expect(queryImportReview).toHaveBeenCalledTimes(1);
  });

  it("forwards pending-only queries and rejects candidate arguments on the ordinary query action", async () => {
    const detail = { summary, page: { rows: [], total: 0, page: 1, page_size: 50 } };
    vi.mocked(queryImportReview).mockResolvedValue({ ok: true, value: detail });

    await expect(
      queryImportReviewAction("review-id", { page: 1, page_size: 50, pending_only: true }),
    ).resolves.toEqual({ ok: true, review: detail });
    expect(queryImportReview).toHaveBeenCalledWith("backend-token", "review-id", {
      page: 1,
      page_size: 50,
      pending_only: true,
    });

    const rejected = await queryImportReviewAction("review-id", {
      candidate_row_id: "row-id",
    } as never);
    expect(rejected).toMatchObject({ ok: false, errorKind: "invalid_request" });
    expect(queryImportReview).toHaveBeenCalledTimes(1);
  });

  it("validates candidate queries before the backend and keeps descriptions out of observations", async () => {
    const sink = observationSink();
    try {
      const invalidCalls: [string, string, number, number][] = [
        ["review-id", "row-id", 1, 0],
        ["review-id", "row-id", 1, 4001],
        ["review-id", "row-id", 0, 1],
        ["bad-id", "row-id", 1, 1],
        ["review-id", "bad-row", 1, 1],
      ];
      for (const args of invalidCalls) {
        const result = await queryImportCandidatesAction(...args);
        expect(result).toMatchObject({ ok: false, errorKind: "invalid_request" });
      }
      expect(queryImportCandidates).not.toHaveBeenCalled();

      const rowId = "11111111-1111-4111-8111-111111111111";
      const reviewId = "22222222-2222-4222-8222-222222222222";
      const candidate = {
        row_id: rowId,
        version: 3,
        page: 2,
        total: 6,
        items: [
          {
            id: "33333333-3333-4333-8333-333333333333",
            statement_id: "44444444-4444-4444-8444-444444444444",
            source: "standard_bank_pdf",
            filename: "later.pdf",
            start_date: "2026-03-01",
            end_date: "2026-04-30",
            row: 6,
            page: 2,
            date: "2026-03-31",
            amount: "-39.00",
            description: "ActionCandidate_8831",
            missing_primary: false,
            hidden: false,
            occupied: false,
            reason: "incoming_date_clue",
          },
        ],
      };
      vi.mocked(queryImportCandidates).mockResolvedValue({ ok: true, value: candidate });
      await expect(queryImportCandidatesAction(reviewId, rowId, 3, 2)).resolves.toEqual({
        ok: true,
        candidates: candidate,
      });
      expect(queryImportCandidates).toHaveBeenCalledWith("backend-token", reviewId, rowId, 3, 2);
      expect(JSON.stringify(sink.events)).not.toContain("ActionCandidate_8831");
      expect(sink.events).toContainEqual(
        expect.objectContaining({
          boundary: "frontend_operation",
          operation: "action.imports.query_review",
          outcome: "success",
        }),
      );

      vi.mocked(queryImportCandidates).mockResolvedValue({
        ok: false,
        kind: "review_stale",
      });
      await expect(queryImportCandidatesAction(reviewId, rowId, 3, 2)).resolves.toMatchObject({
        ok: false,
        errorKind: "review_stale",
      });
      vi.mocked(auth).mockResolvedValue(null as never);
      await expect(queryImportCandidatesAction(reviewId, rowId, 3, 2)).resolves.toMatchObject({
        ok: false,
        authRequired: true,
      });
      vi.mocked(auth).mockResolvedValue({
        expires: "2030-01-01T00:00:00.000Z",
        authenticated: true,
        user: { backendToken: "backend-token" },
      } as never);
    } finally {
      sink.restore();
    }
  });

  it("patches a review without triggering a full route revalidation", async () => {
    vi.mocked(patchImportReview).mockResolvedValue({ ok: true, value: summary });

    const result = await patchImportReviewAction("review-id", 1, [], true);

    expect(result.ok).toBe(true);
    expect(result.review).toEqual(summary);
    expect(patchImportReview).toHaveBeenCalledWith("backend-token", "review-id", 1, [], true);
    // revalidatePath inside a Server Action makes Next.js re-render the route
    // and refetch the review and inventories for every row decision.
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("records a handled local failure without fabricating an import commit", async () => {
    const sink = observationSink();
    try {
      vi.mocked(commitImportReview).mockRejectedValueOnce(new Error("private-commit-error"));
      const result = await commitImportReviewAction("private-review", 2, "private-digest");
      expect(result).toMatchObject({ ok: false, errorKind: "unavailable" });
      expect(sink.events).toMatchObject([
        {
          boundary: "frontend_operation",
          operation: "action.imports.commit",
          outcome: "system_failure",
        },
      ]);
      expect(JSON.stringify(sink.events)).not.toContain("private");
    } finally {
      sink.restore();
    }
  });

  it("refreshes a stale review and returns the new version", async () => {
    vi.mocked(refreshImportReview).mockResolvedValue({ ok: true, value: summary });

    const result = await refreshImportReviewAction("review-id", 1);

    expect(result.ok).toBe(true);
    expect(result.review?.version).toBe(2);
    expect(refreshImportReview).toHaveBeenCalledWith("backend-token", "review-id", 1);
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("commits and returns the statement id", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({
      ok: true,
      value: { replayed: false, statement },
    });

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.ok).toBe(true);
    expect(result.statementId).toBe("statement-id");
    expect(result.replayed).toBe(false);
    expect(revalidatePath).toHaveBeenCalledWith("/imports");
  });

  it("does not treat an ownership-ambiguous commit not-found as definitive", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(getImportReviewOwnership).mockResolvedValue("ambiguous");

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.ok).toBe(false);
    expect(result.errorKind).toBe("not_found");
    expect(result.ownershipUnverified).toBe(true);
    expect(getImportReviewOwnership).toHaveBeenCalledWith("backend-token", "review-id");
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("treats a commit not-found as definitive when the current session owns the review", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(getImportReviewOwnership).mockResolvedValue("owned");

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.ok).toBe(false);
    expect(result.errorKind).toBe("not_found");
    expect(result.ownershipUnverified).toBeUndefined();
  });

  it("treats an owned expired review as definitive", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(getImportReviewOwnership).mockResolvedValue("expired");

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.errorKind).toBe("not_found");
    expect(result.ownershipUnverified).toBeUndefined();
  });

  it("keeps the recovery record when ownership cannot be proved", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({ ok: false, kind: "not_found" });
    vi.mocked(getImportReviewOwnership).mockResolvedValue("ambiguous");

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.errorKind).toBe("not_found");
    expect(result.ownershipUnverified).toBe(true);
  });

  it("surfaces statement repeat ids without pretending success", async () => {
    vi.mocked(commitImportReview).mockResolvedValue({
      ok: false,
      kind: "statement_repeat",
      existingImportIds: ["existing-id"],
    });

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result.ok).toBe(false);
    expect(result.errorKind).toBe("statement_repeat");
    expect(result.existingImportIds).toEqual(["existing-id"]);
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("maps terminal and lifecycle results", async () => {
    vi.mocked(abandonImportReview).mockResolvedValue({
      ok: true,
      value: { committed: false, statement: null, replayed: false },
    });
    vi.mocked(setImportVisibility).mockResolvedValue({
      ok: true,
      value: { ...statement, is_hidden: true },
    });
    vi.mocked(deleteImportStatement).mockResolvedValue({
      ok: true,
      value: { deleted: true, deleted_transaction_count: 3 },
    });

    await expect(abandonImportReviewAction("review-id", 2)).resolves.toEqual(
      expect.objectContaining({ ok: true, message: expect.stringContaining("abandoned") }),
    );
    await expect(setImportVisibilityAction("statement-id", true, 1, 3)).resolves.toEqual(
      expect.objectContaining({
        ok: true,
        statement: expect.objectContaining({ is_hidden: true }),
      }),
    );
    await expect(deleteImportStatementAction("statement-id", 1, 3)).resolves.toEqual(
      expect.objectContaining({ ok: true, deletedTransactionCount: 3 }),
    );
  });

  it("rejects without a backend session and never calls the backend", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    const result = await patchImportReviewAction("review-id", 1, []);

    expect(result.ok).toBe(false);
    expect(result.message).toContain("session has expired");
    expect(result.authRequired).toBe(true);
    expect(patchImportReview).not.toHaveBeenCalled();
  });

  it("marks a missing session on commit as an access interruption, not an import result", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result).toEqual(
      expect.objectContaining({
        ok: false,
        authRequired: true,
        message: expect.stringContaining("session has expired"),
      }),
    );
    expect(result.errorKind).toBe("unavailable");
    expect(commitImportReview).not.toHaveBeenCalled();
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("treats a thrown commit transport as an unconfirmed outcome", async () => {
    vi.mocked(commitImportReview).mockRejectedValue(new Error("socket closed"));

    const result = await commitImportReviewAction("review-id", 2, "hash");

    expect(result).toEqual({ ok: false, message: expect.any(String), errorKind: "unavailable" });
    expect(result.authRequired).toBeUndefined();
    expect(revalidatePath).not.toHaveBeenCalled();
  });
});
