import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({
  auth: vi.fn(),
}));

vi.mock("next/cache", () => ({
  revalidatePath: vi.fn(),
}));

vi.mock("@/lib/server/backend-client", () => ({
  getBudgetPlan: vi.fn(),
  saveBudgetPlan: vi.fn(),
}));

import { revalidatePath } from "next/cache";

import { auth } from "@/auth";
import { getBudgetPlan, saveBudgetPlan } from "@/lib/server/backend-client";
import { readBudgetPlanAction, saveBudgetPlanAction } from "@/lib/server/budget-actions";
import type { BudgetSnapshot } from "@/lib/server/backend-client";

const categoryId = "22222222-2222-4222-8222-222222222222";
const otherCategoryId = "33333333-3333-4333-8333-333333333333";

const snapshot: BudgetSnapshot = {
  currency: "ZAR",
  revision: "3",
  suggestion_covered_months: "12",
  categories: [
    {
      category_id: categoryId,
      display_name: "Groceries",
      is_archived: false,
      planned_amount: "5000.00",
      suggested_amount: null,
    },
  ],
};

function signedIn() {
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00.000Z",
    authenticated: true,
    user: { backendToken: "backend-token" },
  } as never);
}

function form(expectedRevision: unknown, changes: unknown): FormData {
  const data = new FormData();
  if (expectedRevision !== undefined) {
    data.set("expected_revision", String(expectedRevision));
  }
  if (changes !== undefined) {
    data.set("changes", typeof changes === "string" ? changes : JSON.stringify(changes));
  }
  return data;
}

describe("budget actions", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(getBudgetPlan).mockReset();
    vi.mocked(saveBudgetPlan).mockReset();
    vi.mocked(revalidatePath).mockReset();
  });

  it("reads the canonical plan with the server session and maps failures", async () => {
    signedIn();
    vi.mocked(getBudgetPlan).mockResolvedValue({ ok: true, value: snapshot });

    const result = await readBudgetPlanAction();

    expect(getBudgetPlan).toHaveBeenCalledWith("backend-token");
    expect(result).toMatchObject({ ok: true, value: snapshot });

    vi.mocked(getBudgetPlan).mockResolvedValue({ ok: false, kind: "unavailable" });
    const failed = await readBudgetPlanAction();
    expect(failed).toMatchObject({ ok: false, errorKind: "unavailable" });
    expect(failed.message).toMatch(/not an empty plan/);
    expect(failed.value).toBeUndefined();
  });

  it("does not call the backend without a session", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);

    const read = await readBudgetPlanAction();
    const write = await saveBudgetPlanAction(
      form("0", [{ category_id: categoryId, planned_amount: "10.00" }]),
    );

    expect(read).toMatchObject({ ok: false, errorKind: "unauthorized" });
    expect(write).toMatchObject({ ok: false, errorKind: "unauthorized" });
    expect(getBudgetPlan).not.toHaveBeenCalled();
    expect(saveBudgetPlan).not.toHaveBeenCalled();
  });

  it("rejects malformed, duplicate or invalid change sets before the backend call", async () => {
    signedIn();
    const invalidForms = [
      form("", [{ category_id: categoryId, planned_amount: "10.00" }]),
      form("-1", [{ category_id: categoryId, planned_amount: "10.00" }]),
      form("01", [{ category_id: categoryId, planned_amount: "10.00" }]),
      form("0", "{"),
      form("0", []),
      form("0", [{ category_id: "not-a-uuid", planned_amount: "10.00" }]),
      form("0", [{ category_id: categoryId, planned_amount: "0.00" }]),
      form("0", [{ category_id: categoryId, planned_amount: "10.001" }]),
      form("0", [{ category_id: categoryId, planned_amount: "-10.00" }]),
      form("0", [
        { category_id: categoryId, planned_amount: "10.00" },
        { category_id: categoryId, planned_amount: "20.00" },
      ]),
    ];

    for (const data of invalidForms) {
      const result = await saveBudgetPlanAction(data);
      expect(result).toMatchObject({ ok: false, errorKind: "invalid_request" });
    }

    expect(saveBudgetPlan).not.toHaveBeenCalled();
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("sends one atomic change set and revalidates the workspace on success", async () => {
    signedIn();
    vi.mocked(saveBudgetPlan).mockResolvedValue({ ok: true, value: snapshot });

    const changes = [
      { category_id: categoryId, planned_amount: "5000.00" },
      { category_id: otherCategoryId, planned_amount: null },
    ];
    const result = await saveBudgetPlanAction(form("2", changes));

    expect(saveBudgetPlan).toHaveBeenCalledWith("backend-token", "2", changes);
    expect(revalidatePath).toHaveBeenCalledWith("/home");
    expect(revalidatePath).toHaveBeenCalledWith("/settings");
    expect(revalidatePath).toHaveBeenCalledWith("/budgets");
    expect(result).toMatchObject({ ok: true, value: snapshot, message: "Plan saved." });
  });

  it("keeps an uncertain write outcome explicit and does not revalidate", async () => {
    signedIn();
    vi.mocked(saveBudgetPlan).mockResolvedValue({ ok: false, kind: "unknown_outcome" });

    const result = await saveBudgetPlanAction(
      form("2", [{ category_id: categoryId, planned_amount: "5000.00" }]),
    );

    expect(result).toMatchObject({ ok: false, errorKind: "unknown_outcome" });
    expect(result.message).toMatch(/could not confirm whether the plan was saved/);
    expect(revalidatePath).not.toHaveBeenCalled();
  });

  it("reports stale revisions without presenting the save as successful", async () => {
    signedIn();
    vi.mocked(saveBudgetPlan).mockResolvedValue({ ok: false, kind: "budget_version_conflict" });

    const result = await saveBudgetPlanAction(
      form("2", [{ category_id: categoryId, planned_amount: "5000.00" }]),
    );

    expect(result).toMatchObject({ ok: false, errorKind: "budget_version_conflict" });
    expect(result.message).toMatch(/changed in another tab/);
    expect(revalidatePath).not.toHaveBeenCalled();
  });
});
