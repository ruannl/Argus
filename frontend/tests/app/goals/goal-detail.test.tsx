import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/goal-actions", () => ({
  addGoalEntryAction: vi.fn(),
  archiveGoalAction: vi.fn(),
  loadGoalAction: vi.fn(),
  loadGoalEntriesAction: vi.fn(),
  restoreGoalAction: vi.fn(),
  reverseGoalEntryAction: vi.fn(),
  updateGoalMetadataAction: vi.fn(),
}));

import GoalDetail from "@/app/goals/[id]/goal-detail";
import {
  addGoalEntryAction,
  archiveGoalAction,
  loadGoalAction,
  loadGoalEntriesAction,
  restoreGoalAction,
  reverseGoalEntryAction,
  updateGoalMetadataAction,
} from "@/lib/server/goal-actions";
import type { Goal, GoalEntry } from "@/lib/goal-contract";

const goal: Goal = {
  id: "11111111-1111-4111-8111-111111111111",
  goal_kind: "reserve",
  name: "Emergency buffer",
  currency: "ZAR",
  target_amount: "10000.00",
  target_date: null,
  set_aside_amount: "2000.00",
  paid_amount: "0.00",
  progress_amount: "2000.00",
  remaining_amount: "8000.00",
  target_reached: false,
  last_recorded_at: "2026-11-30T10:15:30.000000Z",
  is_archived: false,
  archived_at: null,
  version: "1",
  created_at: "2026-11-30T10:15:30.000000Z",
  updated_at: "2026-11-30T10:15:30.000000Z",
};

const entry: GoalEntry = {
  id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  kind: "contribution",
  amount: "2000.00",
  source: null,
  refund_retained: null,
  occurred_on: "2026-11-30",
  note: null,
  reverses_entry_id: null,
  reversed: false,
  recorded_at: "2026-11-30T10:15:30.0000000Z",
};

function renderDetail(overrides: Partial<React.ComponentProps<typeof GoalDetail>> = {}) {
  return render(
    <GoalDetail
      entriesError={null}
      goal={goal}
      initialEntries={[entry]}
      initialNextCursor={null}
      initialRetainedEntryId={null}
      {...overrides}
    />,
  );
}

describe("goal detail movement recovery", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    for (const fn of [
      addGoalEntryAction,
      archiveGoalAction,
      loadGoalAction,
      loadGoalEntriesAction,
      restoreGoalAction,
      reverseGoalEntryAction,
      updateGoalMetadataAction,
    ]) {
      vi.mocked(fn).mockReset();
    }
    window.history.replaceState(null, "", "/goals");
  });

  it("keeps the same movement reference after an uncertain append and reuses it with the retrieved revision", async () => {
    const user = userEvent.setup();
    const entryId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    vi.spyOn(globalThis.crypto, "randomUUID").mockReturnValue(entryId);
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: true,
      value: {
        goal: { ...goal, version: "2", set_aside_amount: "2500.00", progress_amount: "2500.00" },
        entry: { ...entry, id: entryId, amount: "500.00" },
      },
    });
    vi.mocked(loadGoalAction).mockResolvedValue({
      ok: true,
      value: { ...goal, version: "2", set_aside_amount: "2500.00", progress_amount: "2500.00" },
    });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail();
    await user.type(screen.getByLabelText("Amount"), "500");
    await user.click(screen.getByRole("button", { name: "Record movement" }));

    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Record movement" })).toBeDisabled(),
    );

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Record movement" })).toBeEnabled(),
    );

    await user.click(screen.getByRole("button", { name: "Record movement" }));
    await waitFor(() => expect(addGoalEntryAction).toHaveBeenCalledTimes(2));

    const first = vi.mocked(addGoalEntryAction).mock.calls[0][0];
    const second = vi.mocked(addGoalEntryAction).mock.calls[1][0];
    expect(first.entryId).toBe(entryId);
    expect(second.entryId).toBe(entryId);
    expect(first.expectedVersion).toBe("1");
    expect(second.expectedVersion).toBe("2");
  });

  it("keeps the same reversal reference after an uncertain reversal", async () => {
    const user = userEvent.setup();
    const reversalId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    vi.spyOn(globalThis.crypto, "randomUUID").mockReturnValue(reversalId);
    vi.mocked(reverseGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(reverseGoalEntryAction).mockResolvedValueOnce({
      ok: true,
      value: {
        goal: { ...goal, version: "3", set_aside_amount: "0.00", progress_amount: "0.00" },
        entry: {
          ...entry,
          id: reversalId,
          kind: "reversal",
          note: null,
          reverses_entry_id: entry.id,
        },
      },
    });
    vi.mocked(loadGoalAction).mockResolvedValue({
      ok: true,
      value: { ...goal, version: "2" },
    });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail();
    await user.click(screen.getByRole("button", { name: "Reverse this movement" }));
    await user.click(screen.getByRole("button", { name: "Confirm reversal" }));
    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Confirm reversal" })).toBeEnabled(),
    );
    await user.click(screen.getByRole("button", { name: "Confirm reversal" }));
    await waitFor(() => expect(reverseGoalEntryAction).toHaveBeenCalledTimes(2));

    const first = vi.mocked(reverseGoalEntryAction).mock.calls[0][0];
    const second = vi.mocked(reverseGoalEntryAction).mock.calls[1][0];
    expect(first.reversalId).toBe(reversalId);
    expect(second.reversalId).toBe(reversalId);
    expect(first.expectedVersion).toBe("1");
    expect(second.expectedVersion).toBe("2");
  });

  it("keeps an open metadata draft on its original revision through movement recovery", async () => {
    const user = userEvent.setup();
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(loadGoalAction).mockResolvedValue({
      ok: true,
      value: {
        ...goal,
        version: "3",
        name: "Other tab name",
        target_amount: "20000.00",
        remaining_amount: "18000.00",
      },
    });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });
    vi.mocked(updateGoalMetadataAction).mockResolvedValue({
      ok: false,
      kind: "version_conflict",
      message: "This goal changed since you opened it. Retrieve the stored values before retrying.",
    });

    renderDetail();
    await user.click(screen.getByRole("button", { name: "Edit details" }));
    expect(screen.getByLabelText("Goal name")).toHaveValue("Emergency buffer");
    expect(screen.getByLabelText("Target amount")).toHaveValue("10000.00");

    await user.type(screen.getByLabelText("Amount"), "100");
    await user.click(screen.getByRole("button", { name: "Record movement" }));
    await screen.findByRole("heading", { name: "The save outcome is uncertain" });
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save details" })).toBeDisabled(),
    );

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Save details" })).toBeEnabled());
    expect(screen.getByRole("heading", { name: "Other tab name" })).toBeInTheDocument();
    expect(screen.getByLabelText("Goal name")).toHaveValue("Emergency buffer");
    expect(screen.getByLabelText("Target amount")).toHaveValue("10000.00");

    await user.click(screen.getByRole("button", { name: "Save details" }));
    await waitFor(() => expect(updateGoalMetadataAction).toHaveBeenCalledTimes(1));
    expect(vi.mocked(updateGoalMetadataAction).mock.calls[0][0]).toMatchObject({
      id: goal.id,
      expectedVersion: "1",
      draft: expect.objectContaining({ name: "Emergency buffer", target_amount: "10000.00" }),
    });
  });

  it("reuses a movement reference restored from the detail URL after a reload", async () => {
    const user = userEvent.setup();
    const entryId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    vi.mocked(addGoalEntryAction).mockResolvedValue({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(loadGoalAction).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail({ initialRetainedEntryId: entryId });
    expect(
      screen.getByRole("heading", { name: "A previous movement save may be unresolved" }),
    ).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Record movement" })).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Retrieve current state" }));
    await user.click(await screen.findByRole("button", { name: "Retry with this reference" }));
    await user.type(screen.getByLabelText("Amount"), "750");
    await user.click(screen.getByRole("button", { name: "Record movement" }));
    await waitFor(() => expect(addGoalEntryAction).toHaveBeenCalledTimes(1));

    expect(vi.mocked(addGoalEntryAction).mock.calls[0][0].entryId).toBe(entryId);
    expect(window.location.search).toContain(`recover=${entryId}`);
  });

  it("treats an occupied recovered movement identity as already stored and starts clean", async () => {
    const user = userEvent.setup();
    const entryId = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
    const newId = "ffffffff-ffff-4fff-8fff-ffffffffffff";
    vi.spyOn(globalThis.crypto, "randomUUID")
      .mockReturnValueOnce(entryId)
      .mockReturnValueOnce(newId);
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "entry_exists",
      message: "That movement reference already exists. Retrieve the timeline instead of retrying.",
    });
    vi.mocked(addGoalEntryAction).mockResolvedValueOnce({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(loadGoalAction).mockResolvedValue({
      ok: true,
      value: { ...goal, version: "2" },
    });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry, { ...entry, id: entryId, amount: "100.00" }], next_cursor: null },
    });

    renderDetail();
    await user.type(screen.getByLabelText("Amount"), "100");
    await user.click(screen.getByRole("button", { name: "Record movement" }));
    await screen.findByRole("heading", { name: "The save outcome is uncertain" });

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Record movement" })).toBeEnabled(),
    );
    await user.click(screen.getByRole("button", { name: "Record movement" }));

    expect(await screen.findByText(/already stored with this reference/)).toBeInTheDocument();
    expect(screen.getByLabelText("Amount")).toHaveValue("");

    await user.type(screen.getByLabelText("Amount"), "25");
    await user.click(screen.getByRole("button", { name: "Record movement" }));
    await waitFor(() => expect(addGoalEntryAction).toHaveBeenCalledTimes(3));
    expect(vi.mocked(addGoalEntryAction).mock.calls[2][0].entryId).toBe(newId);
  });

  it("freezes metadata on an uncertain save and retrieves before retrying", async () => {
    const user = userEvent.setup();
    vi.mocked(updateGoalMetadataAction).mockResolvedValue({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(loadGoalAction).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail();
    await user.click(screen.getByRole("button", { name: "Edit details" }));
    await user.clear(screen.getByLabelText("Goal name"));
    await user.type(screen.getByLabelText("Goal name"), "Edited");
    await user.click(screen.getByRole("button", { name: "Save details" }));

    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save details" })).toBeDisabled(),
    );

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Save details" })).toBeEnabled());
    expect(screen.getByLabelText("Goal name")).toHaveValue("Edited");

    await user.click(screen.getByRole("button", { name: "Save details" }));
    await waitFor(() => expect(updateGoalMetadataAction).toHaveBeenCalledTimes(2));
    expect(vi.mocked(updateGoalMetadataAction).mock.calls[1][0].expectedVersion).toBe("1");
  });

  it("shows an accessible movement error summary and field associations", async () => {
    const user = userEvent.setup();
    renderDetail();

    await user.click(screen.getByRole("button", { name: "Record movement" }));
    const summary = screen.getByRole("alert");
    await waitFor(() => expect(summary).toHaveFocus());

    const amount = screen.getByLabelText("Amount");
    expect(amount).toHaveAttribute("aria-invalid", "true");
    expect(amount).toHaveAttribute("aria-describedby", "entry-amount-error");
    await user.click(within(summary).getByRole("link", { name: /Enter a movement amount/ }));
    expect(amount).toHaveFocus();
  });

  it("shows a failed timeline read instead of an empty ledger and disables movement writes", () => {
    renderDetail({ entriesError: "unavailable" });

    expect(screen.getByRole("alert")).toHaveTextContent(/could not be read/);
    expect(screen.queryByText("No movements recorded yet.")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Record movement" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Reload movements" })).toHaveAttribute(
      "href",
      `/goals/${goal.id}`,
    );
  });

  it("preserves a retained movement reference in the failed-timeline reload link", () => {
    const entryId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    renderDetail({ entriesError: "unavailable", initialRetainedEntryId: entryId });

    expect(screen.getByRole("link", { name: "Reload movements" })).toHaveAttribute(
      "href",
      `/goals/${goal.id}?recover=${entryId}`,
    );
  });

  it("preserves the reversal and target references in the failed-timeline reload link", () => {
    const reversalId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    renderDetail({
      entriesError: "unavailable",
      initialRetainedEntryId: reversalId,
      initialReversalTargetId: entry.id,
    });

    expect(screen.getByRole("link", { name: "Reload movements" })).toHaveAttribute(
      "href",
      `/goals/${goal.id}?recover=${reversalId}&reverse=${entry.id}`,
    );
  });

  it("retries a recovered reversal with the same identity and target after reload", async () => {
    const user = userEvent.setup();
    const reversalId = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    vi.mocked(loadGoalAction).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });
    vi.mocked(reverseGoalEntryAction).mockResolvedValue({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });

    renderDetail({
      initialRetainedEntryId: reversalId,
      initialReversalTargetId: entry.id,
    });
    expect(
      screen.getByRole("heading", { name: "A previous reversal save may be unresolved" }),
    ).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Retrieve current state" }));
    await user.click(await screen.findByRole("button", { name: "Retry with this reference" }));
    expect(
      screen.getByRole("heading", { name: "Retry the reversal with the retained reference" }),
    ).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Retry reversal" }));

    await waitFor(() => expect(reverseGoalEntryAction).toHaveBeenCalledTimes(1));
    const call = vi.mocked(reverseGoalEntryAction).mock.calls[0][0];
    expect(call.entryId).toBe(entry.id);
    expect(call.reversalId).toBe(reversalId);
    expect(window.location.search).toContain(`recover=${reversalId}`);
    expect(window.location.search).toContain(`reverse=${entry.id}`);
  });

  it("freezes metadata and keeps the draft when the action promise rejects", async () => {
    const user = userEvent.setup();
    vi.mocked(updateGoalMetadataAction).mockRejectedValue(new Error("transport"));
    vi.mocked(loadGoalAction).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail();
    await user.click(screen.getByRole("button", { name: "Edit details" }));
    await user.clear(screen.getByLabelText("Goal name"));
    await user.type(screen.getByLabelText("Goal name"), "Edited");
    await user.click(screen.getByRole("button", { name: "Save details" }));

    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Save details" })).toBeDisabled(),
    );
    expect(screen.getByLabelText("Goal name")).toHaveValue("Edited");

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Save details" })).toBeEnabled());
    expect(screen.getByLabelText("Goal name")).toHaveValue("Edited");
  });

  it("freezes archive controls when the action promise rejects", async () => {
    const user = userEvent.setup();
    vi.mocked(archiveGoalAction).mockRejectedValue(new Error("transport"));
    vi.mocked(loadGoalAction).mockResolvedValue({ ok: true, value: goal });
    vi.mocked(loadGoalEntriesAction).mockResolvedValue({
      ok: true,
      value: { items: [entry], next_cursor: null },
    });

    renderDetail();
    await user.click(screen.getByRole("button", { name: "Archive goal" }));

    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();
    await waitFor(() =>
      expect(screen.getByRole("button", { name: "Archive goal" })).toBeDisabled(),
    );

    await user.click(screen.getByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Archive goal" })).toBeEnabled());
  });

  it("shows an already-reversed movement without offering another reversal", () => {
    renderDetail({ initialEntries: [{ ...entry, reversed: true }] });

    expect(screen.getByText("Already reversed")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Reverse this movement" })).not.toBeInTheDocument();
  });
});
