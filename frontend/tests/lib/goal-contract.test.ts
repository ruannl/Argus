import { describe, expect, it } from "vitest";

import {
  canonicalGoalAmount,
  formatGoalCents,
  goalAmountToCents,
  isGoalDate,
  isGoalEntryRow,
  isGoalPage,
  isGoalRevision,
  isGoalRow,
  mergeGoalEntries,
  normalizeGoalName,
  parseGoalAmount,
  validateGoalDraft,
  type Goal,
  type GoalEntry,
} from "@/lib/goal-contract";

const goal: Goal = {
  id: "11111111-1111-4111-8111-111111111111",
  goal_kind: "reserve",
  name: "Emergency buffer",
  currency: "ZAR",
  target_amount: "10000.00",
  target_date: null,
  set_aside_amount: "3000.00",
  paid_amount: "0.00",
  progress_amount: "3000.00",
  remaining_amount: "7000.00",
  target_reached: false,
  last_recorded_at: "2026-11-30T10:15:30.0000000Z",
  is_archived: false,
  archived_at: null,
  version: "1",
  created_at: "2026-11-30T10:15:30.0000000Z",
  updated_at: "2026-11-30T10:15:30.0000000Z",
};

describe("goal money contract", () => {
  it("parses strict amounts to exact cents without Number conversion", () => {
    expect(parseGoalAmount("0.01")).toBe(BigInt(1));
    expect(parseGoalAmount("10")).toBe(BigInt(1000));
    expect(parseGoalAmount("10.5")).toBe(BigInt(1050));
    expect(parseGoalAmount("9999999999999999.99")).toBe(BigInt("999999999999999999"));
    expect(parseGoalAmount("0001.20")).toBe(BigInt(120));
  });

  it("rejects signs, grouping, exponents and excess decimals without rounding", () => {
    for (const value of [
      "",
      " ",
      "-1.00",
      "+1.00",
      "1,000.00",
      "1e3",
      "R10.00",
      " 1.00 ",
      ".50",
      "10.",
      "1.234",
      "10000000000000000.00",
    ]) {
      expect(parseGoalAmount(value)).toBeNull();
    }
  });

  it("canonicalizes accepted values and round-trips cents", () => {
    expect(canonicalGoalAmount("10.5")).toBe("10.50");
    expect(canonicalGoalAmount("0001.20")).toBe("1.20");
    expect(canonicalGoalAmount("10")).toBe("10.00");
    expect(canonicalGoalAmount("1.234")).toBeNull();
    expect(formatGoalCents(BigInt("1999999999999999998"))).toBe("19999999999999999.98");
    expect(goalAmountToCents("9999999999999999.99")).toBe(BigInt("999999999999999999"));
    expect(goalAmountToCents("9999999999999999.9")).toBeNull();
  });
});

describe("goal version and date contract", () => {
  it("accepts only positive decimal bigint revisions", () => {
    expect(isGoalRevision("1")).toBe(true);
    expect(isGoalRevision("9223372036854775807")).toBe(true);
    expect(isGoalRevision("0")).toBe(false);
    expect(isGoalRevision("01")).toBe(false);
    expect(isGoalRevision("-1")).toBe(false);
    expect(isGoalRevision("1.0")).toBe(false);
    expect(isGoalRevision("9223372036854775808")).toBe(false);
  });

  it("accepts only real ISO dates", () => {
    expect(isGoalDate("2026-11-30")).toBe(true);
    expect(isGoalDate("2024-02-29")).toBe(true);
    expect(isGoalDate("0001-02-28")).toBe(true);
    expect(isGoalDate("0099-12-31")).toBe(true);
    expect(isGoalDate("0000-01-01")).toBe(false);
    expect(isGoalDate("0100-02-29")).toBe(false);
    expect(isGoalDate("2027-02-30")).toBe(false);
    expect(isGoalDate("2026-2-1")).toBe(false);
    expect(isGoalDate("2026-11-30T00:00:00Z")).toBe(false);
  });
});

describe("goal names and drafts", () => {
  it("trims and collapses whitespace and rejects controls or overlong names", () => {
    expect(normalizeGoalName("  Emergency   buffer ")).toBe("Emergency buffer");
    expect(normalizeGoalName("bad\u0007name")).toBeNull();
    expect(normalizeGoalName("a".repeat(81))).toBeNull();
  });

  it("validates both meanings without prescribing amounts", () => {
    expect(
      validateGoalDraft({
        goal_kind: "reserve",
        name: "Emergency buffer",
        target_amount: "10000.00",
        target_date: "",
        set_aside_amount: "3000.00",
        paid_amount: "0.00",
      }),
    ).toEqual({});

    const planned = validateGoalDraft({
      goal_kind: "planned_expense",
      name: "Holiday",
      target_amount: "10000.00",
      target_date: "2027-01-31",
      set_aside_amount: "6000.00",
      paid_amount: "4000.00",
    });
    expect(planned).toEqual({});

    const dated = {
      goal_kind: "planned_expense" as const,
      name: "Holiday",
      target_amount: "10000.00",
      target_date: "",
      set_aside_amount: "6000.00",
      paid_amount: "4000.00",
    };
    expect(validateGoalDraft({ ...dated, opening_date: "2026-11-01" })).toEqual({});
    expect(validateGoalDraft({ ...dated, opening_date: "0000-01-01" }).opening_date).toBeTruthy();

    const invalid = validateGoalDraft({
      goal_kind: "reserve",
      name: "",
      target_amount: "0.00",
      target_date: "2027-02-30",
      set_aside_amount: "1.234",
      paid_amount: "1.00",
    });
    expect(Object.keys(invalid).sort()).toEqual([
      "name",
      "paid_amount",
      "set_aside_amount",
      "target_amount",
      "target_date",
    ]);
  });
});

describe("goal timeline merge", () => {
  const entry = (id: string, occurred_on: string, recorded_at: string): GoalEntry => ({
    id,
    kind: "contribution",
    amount: "1.00",
    source: null,
    refund_retained: null,
    occurred_on,
    note: null,
    reverses_entry_id: null,
    reversed: false,
    recorded_at,
  });

  it("orders by occurrence date, recording time and id without duplicating an entry", () => {
    const first = entry("a", "2026-11-01", "2026-11-01T10:00:00.0000000Z");
    const laterSameDay = entry("b", "2026-11-01", "2026-11-01T11:00:00.0000000Z");
    const nextDay = entry("c", "2026-11-02", "2026-11-02T09:00:00.0000000Z");

    expect(
      mergeGoalEntries([nextDay, first], [laterSameDay, first]).map((item) => item.id),
    ).toEqual(["a", "b", "c"]);
  });
});

describe("goal entry response validation", () => {
  const entry: GoalEntry = {
    id: "11111111-1111-4111-8111-111111111111",
    kind: "contribution",
    amount: "1.00",
    source: null,
    refund_retained: null,
    occurred_on: "2026-11-30",
    note: null,
    reverses_entry_id: null,
    reversed: false,
    recorded_at: "2026-11-30T10:00:00.0000000Z",
  };

  it("enforces the typed source, retention and reversal relationships", () => {
    expect(isGoalEntryRow(entry)).toBe(true);
    expect(isGoalEntryRow({ ...entry, source: "reserve" })).toBe(false);
    expect(isGoalEntryRow({ ...entry, kind: "paid_cost", source: null })).toBe(false);
    expect(isGoalEntryRow({ ...entry, kind: "paid_cost", source: "reserve" })).toBe(true);
    expect(isGoalEntryRow({ ...entry, kind: "paid_cost", source: "outside" })).toBe(true);
    expect(isGoalEntryRow({ ...entry, kind: "refund", refund_retained: null })).toBe(false);
    expect(isGoalEntryRow({ ...entry, kind: "refund", refund_retained: true })).toBe(true);
    expect(isGoalEntryRow({ ...entry, kind: "reversal", reverses_entry_id: null })).toBe(false);
    expect(isGoalEntryRow({ ...entry, kind: "reversal", reverses_entry_id: "not-a-uuid" })).toBe(
      false,
    );
    expect(isGoalEntryRow({ ...entry, kind: "reversal", reverses_entry_id: entry.id })).toBe(true);
    expect(isGoalEntryRow({ ...entry, reversed: true })).toBe(true);
    expect(isGoalEntryRow({ ...entry, reversed: "yes" })).toBe(false);
    expect(isGoalEntryRow({ ...entry, reversed: undefined })).toBe(false);
    expect(
      isGoalEntryRow({ ...entry, kind: "reversal", reverses_entry_id: entry.id, reversed: true }),
    ).toBe(false);
    expect(isGoalEntryRow({ ...entry, note: "x".repeat(201) })).toBe(false);
    expect(isGoalEntryRow({ ...entry, note: "bad\u0000note" })).toBe(false);
    expect(isGoalEntryRow({ ...entry, amount: "0.00" })).toBe(false);
  });
});

describe("canonical goal response validation", () => {
  it("accepts a canonical row and page", () => {
    expect(isGoalRow(goal)).toBe(true);
    expect(isGoalPage({ items: [goal], next_cursor: null })).toBe(true);
    expect(isGoalPage({ items: [goal], next_cursor: "abc" })).toBe(true);
  });

  it("accepts accumulated derived balances above one movement maximum", () => {
    const accumulated: Goal = {
      ...goal,
      target_amount: "9999999999999999.99",
      set_aside_amount: "1999999999999999998.00",
      paid_amount: "0.00",
      progress_amount: "1999999999999999998.00",
      remaining_amount: "0.00",
      target_reached: true,
    };

    expect(isGoalRow(accumulated)).toBe(true);
    expect(isGoalRow({ ...accumulated, progress_amount: "1999999999999999999.00" })).toBe(false);
  });

  it("rejects missing, mistyped and inconsistent rows", () => {
    expect(isGoalRow({ ...goal, target_amount: 10000 })).toBe(false);
    expect(isGoalRow({ ...goal, target_amount: "10000" })).toBe(false);
    expect(isGoalRow({ ...goal, id: "not-a-uuid" })).toBe(false);
    expect(isGoalRow({ ...goal, last_recorded_at: "yesterday" })).toBe(false);
    expect(isGoalRow({ ...goal, target_amount: "0.00", remaining_amount: "0.00" })).toBe(false);
    expect(isGoalRow({ ...goal, set_aside_amount: "10000000000000000.00" })).toBe(false);
    expect(isGoalRow({ ...goal, progress_amount: "3001.00" })).toBe(false);
    expect(isGoalRow({ ...goal, version: "0" })).toBe(false);
    expect(isGoalRow({ ...goal, goal_kind: "savings" })).toBe(false);
    expect(isGoalRow({ ...goal, currency: "USD" })).toBe(false);
    expect(isGoalRow({ ...goal, is_archived: true, archived_at: null })).toBe(false);
    expect(isGoalRow({ ...goal, archived_at: "2026-11-30T10:15:30.0000000Z" })).toBe(false);
    expect(isGoalRow({ ...goal, progress_amount: undefined })).toBe(false);
    expect(isGoalPage({ items: [goal], next_cursor: 1 })).toBe(false);
    expect(isGoalPage({ items: [goal], next_cursor: "../private" })).toBe(false);
    expect(isGoalPage({ items: Array.from({ length: 26 }, () => goal), next_cursor: null })).toBe(
      false,
    );
    expect(isGoalPage([])).toBe(false);
  });
});
