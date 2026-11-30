import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("server-only", () => ({}));
vi.mock("@/auth", () => ({ auth: vi.fn() }));
vi.mock("next/cache", () => ({ revalidatePath: vi.fn() }));
vi.mock("@/lib/server/backend-client", () => ({
  addGoalEntry: vi.fn(),
  archiveGoal: vi.fn(),
  createGoal: vi.fn(),
  getGoal: vi.fn(),
  listGoalEntries: vi.fn(),
  restoreGoal: vi.fn(),
  reverseGoalEntry: vi.fn(),
  updateGoal: vi.fn(),
}));

import { auth } from "@/auth";
import { revalidatePath } from "next/cache";
import {
  addGoalEntry,
  archiveGoal,
  createGoal,
  getGoal,
  listGoalEntries,
  restoreGoal,
  reverseGoalEntry,
  updateGoal,
} from "@/lib/server/backend-client";
import {
  addGoalEntryAction,
  archiveGoalAction,
  createGoalAction,
  loadGoalAction,
  loadGoalEntriesAction,
  reverseGoalEntryAction,
  updateGoalMetadataAction,
} from "@/lib/server/goal-actions";
import type { Goal, GoalEntry } from "@/lib/goal-contract";

const id = "11111111-1111-4111-8111-111111111111";
const entryId = "22222222-2222-4222-8222-222222222222";
const draft = {
  goal_kind: "planned_expense" as const,
  name: "  Holiday   deposit ",
  target_amount: "10000",
  target_date: "2027-01-31",
  set_aside_amount: "6000",
  paid_amount: "4000",
};

const goal: Goal = {
  id,
  goal_kind: "planned_expense",
  name: "Holiday deposit",
  currency: "ZAR",
  target_amount: "10000.00",
  target_date: "2027-01-31",
  set_aside_amount: "6000.00",
  paid_amount: "4000.00",
  progress_amount: "10000.00",
  remaining_amount: "0.00",
  target_reached: true,
  last_recorded_at: "2026-11-30T10:15:30.000000Z",
  is_archived: false,
  archived_at: null,
  version: "1",
  created_at: "2026-11-30T10:15:30.000000Z",
  updated_at: "2026-11-30T10:15:30.000000Z",
};

const entry: GoalEntry = {
  id: entryId,
  kind: "contribution",
  amount: "100.00",
  source: null,
  refund_retained: null,
  occurred_on: "2026-02-01",
  note: null,
  reverses_entry_id: null,
  reversed: false,
  recorded_at: "2026-11-30T10:15:30.000000Z",
};

describe("goal server actions", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(revalidatePath).mockReset();
    for (const fn of [
      addGoalEntry,
      archiveGoal,
      createGoal,
      getGoal,
      listGoalEntries,
      restoreGoal,
      reverseGoalEntry,
      updateGoal,
    ]) {
      vi.mocked(fn).mockReset();
    }
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "backend-token" } } as never);
  });

  it("rejects unauthorized callers before any backend request", async () => {
    vi.mocked(auth).mockResolvedValue(null as never);
    await expect(createGoalAction({ id, draft })).resolves.toMatchObject({
      ok: false,
      kind: "unauthorized",
    });
    expect(createGoal).not.toHaveBeenCalled();
  });

  it("creates with canonical opening entries and survives cache invalidation failure", async () => {
    vi.mocked(revalidatePath).mockImplementation(() => {
      throw new Error("cache unavailable");
    });
    vi.mocked(createGoal).mockResolvedValue({ ok: true, value: goal });

    await expect(createGoalAction({ id, draft })).resolves.toEqual({ ok: true, value: goal });
    expect(createGoal).toHaveBeenCalledWith("backend-token", {
      id,
      goal_kind: "planned_expense",
      name: "Holiday deposit",
      target_amount: "10000.00",
      target_date: "2027-01-31",
      opening: {
        set_aside_amount: "6000.00",
        paid_amount: "4000.00",
        occurred_on: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/),
      },
    });
  });

  it("uses a customer-supplied opening movement date", async () => {
    vi.mocked(createGoal).mockResolvedValue({ ok: true, value: goal });

    await createGoalAction({ id, draft: { ...draft, opening_date: "2026-11-01" } });
    expect(createGoal).toHaveBeenCalledWith(
      "backend-token",
      expect.objectContaining({
        opening: expect.objectContaining({ occurred_on: "2026-11-01" }),
      }),
    );
  });

  it("rejects invalid drafts and exact-money violations before the backend", async () => {
    const result = await createGoalAction({
      id,
      draft: { ...draft, target_amount: "0.00", paid_amount: "1.00", goal_kind: "reserve" },
    });
    expect(result).toMatchObject({ ok: false, kind: "invalid_input" });
    expect(createGoal).not.toHaveBeenCalled();
  });

  it("updates metadata only and maps backend conflicts", async () => {
    vi.mocked(updateGoal).mockResolvedValue({ ok: true, value: goal });
    await updateGoalMetadataAction({ id, expectedVersion: "1", draft });
    expect(updateGoal).toHaveBeenLastCalledWith("backend-token", id, {
      name: "Holiday deposit",
      target_amount: "10000.00",
      target_date: "2027-01-31",
      expected_version: "1",
    });

    vi.mocked(updateGoal).mockResolvedValue({ ok: false, kind: "version_conflict" });
    await expect(
      updateGoalMetadataAction({ id, expectedVersion: "1", draft }),
    ).resolves.toMatchObject({
      ok: false,
      kind: "version_conflict",
    });
  });

  it("appends and reverses typed movements with stable identities", async () => {
    vi.mocked(addGoalEntry).mockResolvedValue({ ok: true, value: { goal, entry } });
    await expect(
      addGoalEntryAction({
        goalId: id,
        entryId,
        expectedVersion: "1",
        goalKind: "planned_expense",
        draft: {
          kind: "paid_cost",
          amount: "100",
          source: "reserve",
          refund_retained: "",
          occurred_on: "2026-02-01",
          note: "deposit",
        },
      }),
    ).resolves.toEqual({ ok: true, value: { goal, entry } });
    expect(addGoalEntry).toHaveBeenLastCalledWith("backend-token", id, {
      id: entryId,
      kind: "paid_cost",
      amount: "100.00",
      source: "reserve",
      refund_retained: null,
      occurred_on: "2026-02-01",
      note: "deposit",
      expected_version: "1",
    });

    vi.mocked(reverseGoalEntry).mockResolvedValue({ ok: true, value: { goal, entry } });
    await reverseGoalEntryAction({
      goalId: id,
      entryId,
      reversalId: "33333333-3333-4333-8333-333333333333",
      expectedVersion: "2",
      occurredOn: "2026-03-01",
      note: "",
    });
    expect(reverseGoalEntry).toHaveBeenLastCalledWith(
      "backend-token",
      id,
      entryId,
      expect.objectContaining({
        id: "33333333-3333-4333-8333-333333333333",
        expected_version: "2",
      }),
    );
  });

  it("maps lifecycle and unknown write outcomes", async () => {
    vi.mocked(archiveGoal).mockResolvedValue({ ok: true, value: { ...goal, is_archived: true } });
    await expect(archiveGoalAction({ id, expectedVersion: "1" })).resolves.toMatchObject({
      ok: true,
    });
    vi.mocked(archiveGoal).mockResolvedValue({ ok: false, kind: "unknown_outcome" });
    await expect(archiveGoalAction({ id, expectedVersion: "1" })).resolves.toMatchObject({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
  });

  it("loads current state and entry pages", async () => {
    vi.mocked(getGoal).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(listGoalEntries).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });
    await expect(loadGoalAction(id)).resolves.toEqual({ ok: true, value: goal });
    await expect(loadGoalEntriesAction(id)).resolves.toEqual({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });
  });
});
