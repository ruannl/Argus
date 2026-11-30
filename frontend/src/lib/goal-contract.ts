/**
 * Shared savings-goal contract for client forms and server actions.
 *
 * Money stays an invariant two-decimal string or BigInt cents; JavaScript
 * Number never carries an amount or a revision. This module is safe to import
 * from client components and contains no backend address or secret.
 */

export const GOAL_MAX_AMOUNT_CENTS = BigInt("999999999999999999");
export const GOAL_PAGE_SIZE = 25;
export const GOAL_MAX_NAME_LENGTH = 80;

export type GoalKind = "reserve" | "planned_expense";

export type Goal = {
  id: string;
  goal_kind: GoalKind;
  name: string;
  currency: "ZAR";
  target_amount: string;
  target_date: string | null;
  set_aside_amount: string;
  paid_amount: string;
  progress_amount: string;
  remaining_amount: string;
  target_reached: boolean;
  last_recorded_at: string | null;
  is_archived: boolean;
  archived_at: string | null;
  version: string;
  created_at: string;
  updated_at: string;
};

export type GoalPage = {
  items: Goal[];
  next_cursor: string | null;
};

export type GoalEntryKind = "contribution" | "withdrawal" | "paid_cost" | "refund" | "reversal";

export type GoalEntry = {
  id: string;
  kind: GoalEntryKind;
  amount: string;
  source: "reserve" | "outside" | null;
  refund_retained: boolean | null;
  occurred_on: string;
  note: string | null;
  reverses_entry_id: string | null;
  reversed: boolean;
  recorded_at: string;
};

export type GoalEntryPage = {
  items: GoalEntry[];
  next_cursor: string | null;
};

export type GoalEntryDraft = {
  kind: GoalEntryKind;
  amount: string;
  source: "" | "reserve" | "outside";
  refund_retained: "" | "true" | "false";
  occurred_on: string;
  note: string;
};

export type GoalEntryFieldErrors = Partial<
  Record<"kind" | "amount" | "source" | "refund_retained" | "occurred_on" | "note", string>
>;

export function mergeGoalEntries(existing: GoalEntry[], incoming: GoalEntry[]): GoalEntry[] {
  const byId = new Map<string, GoalEntry>();
  for (const entry of existing) {
    byId.set(entry.id, entry);
  }
  for (const entry of incoming) {
    byId.set(entry.id, entry);
  }
  const compare = (left: string, right: string) => (left < right ? -1 : left > right ? 1 : 0);
  return [...byId.values()].sort(
    (left, right) =>
      compare(left.occurred_on, right.occurred_on) ||
      compare(left.recorded_at, right.recorded_at) ||
      compare(left.id, right.id),
  );
}

export function validateGoalEntryDraft(
  draft: GoalEntryDraft,
  goalKind: GoalKind,
): GoalEntryFieldErrors {
  const errors: GoalEntryFieldErrors = {};
  const amount = parseGoalAmount(draft.amount);
  if (amount === null || amount <= BigInt(0)) {
    errors.amount = "Enter a movement amount greater than zero with up to two decimals.";
  }
  if (!isGoalDate(draft.occurred_on)) {
    errors.occurred_on = "Enter a real movement date as yyyy-mm-dd.";
  }
  if (
    draft.note.length > 0 &&
    (CONTROL_PATTERN.test(draft.note) || draft.note.trim().length > 200)
  ) {
    errors.note = "Keep the note to 200 characters without control characters.";
  }

  if (draft.kind === "paid_cost") {
    if (goalKind !== "planned_expense") {
      errors.kind = "A reserve cannot have paid costs.";
    }
    if (draft.source !== "reserve" && draft.source !== "outside") {
      errors.source = "Choose whether the payment came from the reserve or outside it.";
    }
  } else if (draft.kind === "refund") {
    if (goalKind !== "planned_expense") {
      errors.kind = "A reserve cannot have refunds.";
    }
    if (draft.refund_retained !== "true" && draft.refund_retained !== "false") {
      errors.refund_retained = "Choose whether the refund was kept for the goal.";
    }
  } else if (draft.kind !== "contribution" && draft.kind !== "withdrawal") {
    errors.kind = "Choose contribution, withdrawal, paid cost or refund.";
  }

  return errors;
}

function isGoalEntryKind(value: unknown): value is GoalEntryKind {
  return (
    value === "contribution" ||
    value === "withdrawal" ||
    value === "paid_cost" ||
    value === "refund" ||
    value === "reversal"
  );
}

export function isGoalEntryRow(value: unknown): value is GoalEntry {
  if (!isRecord(value)) {
    return false;
  }
  const required = [
    "id",
    "kind",
    "amount",
    "source",
    "refund_retained",
    "occurred_on",
    "note",
    "reverses_entry_id",
    "reversed",
    "recorded_at",
  ];
  if (required.some((key) => !Object.prototype.hasOwnProperty.call(value, key))) {
    return false;
  }
  if (!isGoalEntryKind(value.kind)) {
    return false;
  }
  const kind = value.kind;
  const amount = amountCents(value.amount, GOAL_MAX_AMOUNT_CENTS);
  const sourceValid =
    kind === "paid_cost"
      ? value.source === "reserve" || value.source === "outside"
      : value.source === null;
  const refundValid =
    kind === "refund" ? typeof value.refund_retained === "boolean" : value.refund_retained === null;
  const reversalValid =
    kind === "reversal"
      ? typeof value.reverses_entry_id === "string" && UUID_PATTERN.test(value.reverses_entry_id)
      : value.reverses_entry_id === null;
  const reversedValid =
    typeof value.reversed === "boolean" && (kind !== "reversal" || value.reversed === false);
  const noteValid =
    value.note === null ||
    (typeof value.note === "string" &&
      value.note.length <= 200 &&
      !CONTROL_PATTERN.test(value.note));

  return (
    typeof value.id === "string" &&
    UUID_PATTERN.test(value.id) &&
    amount !== null &&
    amount > BigInt(0) &&
    sourceValid &&
    refundValid &&
    typeof value.occurred_on === "string" &&
    isGoalDate(value.occurred_on) &&
    noteValid &&
    reversalValid &&
    reversedValid &&
    isTimestamp(value.recorded_at)
  );
}

export function isGoalEntryPage(value: unknown): value is GoalEntryPage {
  return (
    isRecord(value) &&
    Array.isArray(value.items) &&
    value.items.length <= GOAL_PAGE_SIZE &&
    value.items.every(isGoalEntryRow) &&
    (value.next_cursor === null ||
      (typeof value.next_cursor === "string" && CURSOR_PATTERN.test(value.next_cursor)))
  );
}

export type GoalDraft = {
  goal_kind: GoalKind;
  name: string;
  target_amount: string;
  target_date: string;
  set_aside_amount: string;
  paid_amount: string;
  opening_date?: string;
};

export type GoalField =
  | "goal_kind"
  | "name"
  | "target_amount"
  | "target_date"
  | "set_aside_amount"
  | "paid_amount"
  | "opening_date";

export type GoalFieldErrors = Partial<Record<GoalField, string>>;

const WHOLE_AMOUNT_PATTERN = /^\d{1,16}(?:\.\d{1,2})?$/;
const CANONICAL_AMOUNT_PATTERN = /^\d{1,17}\.\d{2}$/;
const DERIVED_AMOUNT_PATTERN = /^\d{1,40}\.\d{2}$/;
const REVISION_PATTERN = /^[1-9]\d{0,18}$/;
const DATE_PATTERN = /^\d{4}-\d{2}-\d{2}$/;
const CONTROL_PATTERN = /[\u0000-\u001f\u007f-\u009f]/;
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const TIMESTAMP_PATTERN = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?Z$/;
const CURSOR_PATTERN = /^[A-Za-z0-9_-]{1,96}$/;

/** Parses a strict user-entered amount to exact cents, or returns null. */
export function parseGoalAmount(value: string): bigint | null {
  if (!WHOLE_AMOUNT_PATTERN.test(value)) {
    return null;
  }

  const [whole, fraction = ""] = value.split(".");
  const cents = BigInt(whole) * BigInt(100) + BigInt((fraction + "00").slice(0, 2));
  return cents <= GOAL_MAX_AMOUNT_CENTS ? cents : null;
}

/** Canonical two-decimal string for a strict input, or null when invalid. */
export function canonicalGoalAmount(value: string): string | null {
  const cents = parseGoalAmount(value);
  if (cents === null) {
    return null;
  }

  const whole = cents / BigInt(100);
  const fraction = (cents % BigInt(100)).toString().padStart(2, "0");
  return `${whole.toString()}.${fraction}`;
}

/** Formats exact cents as a two-decimal string. */
export function formatGoalCents(cents: bigint): string {
  const negative = cents < BigInt(0);
  const magnitude = negative ? -cents : cents;
  const whole = magnitude / BigInt(100);
  const fraction = (magnitude % BigInt(100)).toString().padStart(2, "0");
  return `${negative ? "-" : ""}${whole.toString()}.${fraction}`;
}

/** Converts a canonical backend amount to cents, or null when malformed. */
export function goalAmountToCents(value: string): bigint | null {
  if (!CANONICAL_AMOUNT_PATTERN.test(value)) {
    return null;
  }

  const [whole, fraction] = value.split(".");
  return BigInt(whole) * BigInt(100) + BigInt(fraction);
}

export function isGoalRevision(value: string): boolean {
  return REVISION_PATTERN.test(value) && BigInt(value) <= BigInt("9223372036854775807");
}

export function isGoalDate(value: string): boolean {
  if (!DATE_PATTERN.test(value)) {
    return false;
  }

  const [year, month, day] = value.split("-").map(Number);
  if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1) {
    return false;
  }

  const leap = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0);
  const daysInMonth = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
  return day <= daysInMonth[month - 1];
}

/** Name check matching the backend's trim/collapse/control/rune policy. */
export function normalizeGoalName(value: string): string | null {
  if (CONTROL_PATTERN.test(value)) {
    return null;
  }

  const collapsed = value.trim().replace(/\s+/g, " ");
  if (collapsed.length === 0) {
    return null;
  }
  if (Array.from(collapsed).length > GOAL_MAX_NAME_LENGTH) {
    return null;
  }

  return collapsed;
}

export function goalMeaningLabel(kind: GoalKind): string {
  return kind === "reserve" ? "Reserve" : "Planned expense";
}

/** Validates the create/edit form without touching the backend. */
export function validateGoalDraft(draft: GoalDraft): GoalFieldErrors {
  const errors: GoalFieldErrors = {};

  if (draft.goal_kind !== "reserve" && draft.goal_kind !== "planned_expense") {
    errors.goal_kind = "Choose what this goal measures.";
  }
  if (normalizeGoalName(draft.name) === null) {
    errors.name = `Use a name of 1 to ${GOAL_MAX_NAME_LENGTH} characters without control characters.`;
  }

  const target = parseGoalAmount(draft.target_amount);
  if (target === null) {
    errors.target_amount = "Enter an amount with up to two decimals.";
  } else if (target <= BigInt(0)) {
    errors.target_amount = "The target must be greater than zero.";
  }

  if (draft.target_date.trim().length > 0 && !isGoalDate(draft.target_date.trim())) {
    errors.target_date = "Enter a real date as yyyy-mm-dd, or leave it empty.";
  }

  if (draft.opening_date !== undefined && !isGoalDate(draft.opening_date)) {
    errors.opening_date = "Enter a real opening date as yyyy-mm-dd.";
  }

  const setAside = parseGoalAmount(draft.set_aside_amount);
  if (setAside === null) {
    errors.set_aside_amount = "Enter the money still set aside with up to two decimals.";
  }
  const paid = parseGoalAmount(draft.paid_amount);
  if (paid === null) {
    errors.paid_amount = "Enter the net costs already paid with up to two decimals.";
  }
  if (draft.goal_kind === "reserve" && paid !== null && paid !== BigInt(0)) {
    errors.paid_amount = "A reserve counts only money still set aside.";
  }

  return errors;
}

export function hasGoalErrors(errors: GoalFieldErrors | GoalEntryFieldErrors): boolean {
  return Object.keys(errors).length > 0;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isCanonicalAmount(value: unknown): value is string {
  return typeof value === "string" && CANONICAL_AMOUNT_PATTERN.test(value);
}

function amountCents(value: unknown, maximum: bigint): bigint | null {
  if (!isCanonicalAmount(value)) {
    return null;
  }
  const cents = goalAmountToCents(value);
  return cents !== null && cents >= BigInt(0) && cents <= maximum ? cents : null;
}

/**
 * Derived ledger totals can exceed one movement's individual field maximum.
 * They are never edited, so accept the canonical server string with a wide
 * sanity bound and exact BigInt arithmetic.
 */
function derivedAmountCents(value: unknown): bigint | null {
  if (typeof value !== "string" || !DERIVED_AMOUNT_PATTERN.test(value)) {
    return null;
  }
  const [whole, fraction] = value.split(".");
  return BigInt(whole) * BigInt(100) + BigInt(fraction);
}

function isPositiveRevision(value: unknown): value is string {
  return typeof value === "string" && isGoalRevision(value);
}

function isTimestamp(value: unknown): value is string {
  return (
    typeof value === "string" && TIMESTAMP_PATTERN.test(value) && Number.isFinite(Date.parse(value))
  );
}

/** Validates one canonical goal row from an untrusted backend response. */
export function isGoalRow(value: unknown): value is Goal {
  if (!isRecord(value)) {
    return false;
  }

  const required = [
    "id",
    "goal_kind",
    "name",
    "currency",
    "target_amount",
    "target_date",
    "set_aside_amount",
    "paid_amount",
    "progress_amount",
    "remaining_amount",
    "target_reached",
    "last_recorded_at",
    "is_archived",
    "archived_at",
    "version",
    "created_at",
    "updated_at",
  ];
  if (required.some((key) => !Object.prototype.hasOwnProperty.call(value, key))) {
    return false;
  }

  if (
    typeof value.id !== "string" ||
    !UUID_PATTERN.test(value.id) ||
    (value.goal_kind !== "reserve" && value.goal_kind !== "planned_expense") ||
    typeof value.name !== "string" ||
    value.name.length === 0 ||
    Array.from(value.name).length > GOAL_MAX_NAME_LENGTH ||
    CONTROL_PATTERN.test(value.name) ||
    value.currency !== "ZAR" ||
    (value.target_date !== null &&
      (typeof value.target_date !== "string" || !isGoalDate(value.target_date))) ||
    typeof value.target_reached !== "boolean" ||
    (value.last_recorded_at !== null && !isTimestamp(value.last_recorded_at)) ||
    typeof value.is_archived !== "boolean" ||
    (value.archived_at !== null && !isTimestamp(value.archived_at)) ||
    !isPositiveRevision(value.version) ||
    !isTimestamp(value.created_at) ||
    !isTimestamp(value.updated_at) ||
    (value.is_archived ? value.archived_at === null : value.archived_at !== null)
  ) {
    return false;
  }

  const target = amountCents(value.target_amount, GOAL_MAX_AMOUNT_CENTS);
  const setAside = derivedAmountCents(value.set_aside_amount);
  const paid = derivedAmountCents(value.paid_amount);
  const progress = derivedAmountCents(value.progress_amount);
  const remaining = derivedAmountCents(value.remaining_amount);
  if (
    target === null ||
    target === BigInt(0) ||
    setAside === null ||
    paid === null ||
    progress === null ||
    remaining === null
  ) {
    return false;
  }
  if (value.goal_kind === "reserve" && paid !== BigInt(0)) {
    return false;
  }

  const expectedProgress = value.goal_kind === "planned_expense" ? setAside + paid : setAside;
  const expectedRemaining = target > expectedProgress ? target - expectedProgress : BigInt(0);
  return (
    progress === expectedProgress &&
    remaining === expectedRemaining &&
    value.target_reached === expectedProgress >= target
  );
}

export function isGoalPage(value: unknown): value is GoalPage {
  return (
    isRecord(value) &&
    Array.isArray(value.items) &&
    value.items.length <= GOAL_PAGE_SIZE &&
    value.items.every(isGoalRow) &&
    (value.next_cursor === null ||
      (typeof value.next_cursor === "string" && CURSOR_PATTERN.test(value.next_cursor)))
  );
}
