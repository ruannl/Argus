import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/goal-actions", () => ({
  archiveGoalAction: vi.fn(),
  createGoalAction: vi.fn(),
  loadGoalAction: vi.fn(),
  restoreGoalAction: vi.fn(),
}));

import GoalsWorkspace from "@/app/goals/goals-workspace";
import {
  archiveGoalAction,
  createGoalAction,
  loadGoalAction,
  restoreGoalAction,
} from "@/lib/server/goal-actions";
import type { Goal } from "@/lib/goal-contract";

const reserve: Goal = {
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
  last_recorded_at: "2026-11-30T10:15:30.000000Z",
  is_archived: false,
  archived_at: null,
  version: "1",
  created_at: "2026-11-30T10:15:30.000000Z",
  updated_at: "2026-11-30T10:15:30.000000Z",
};

const planned: Goal = {
  ...reserve,
  id: "22222222-2222-4222-8222-222222222222",
  goal_kind: "planned_expense",
  name: "Holiday",
  target_date: "2027-01-31",
  set_aside_amount: "6000.00",
  paid_amount: "4000.00",
  progress_amount: "10000.00",
  remaining_amount: "0.00",
  target_reached: true,
  version: "3",
};

const archived: Goal = {
  ...reserve,
  id: "33333333-3333-4333-8333-333333333333",
  name: "Old goal",
  is_archived: true,
  archived_at: "2026-11-30T10:15:30.000000Z",
  version: "4",
};

function renderWorkspace(
  items: Goal[] = [reserve, planned],
  overrides: Partial<React.ComponentProps<typeof GoalsWorkspace>> = {},
) {
  return render(
    <GoalsWorkspace
      cursor={null}
      initialPage={{ items, next_cursor: null }}
      recoverId={null}
      recovery={{ kind: "none" }}
      status="active"
      {...overrides}
    />,
  );
}

describe("goals workspace", () => {
  beforeEach(() => {
    for (const fn of [archiveGoalAction, createGoalAction, loadGoalAction, restoreGoalAction]) {
      vi.mocked(fn).mockReset();
    }
    window.history.replaceState(null, "", "/goals");
  });

  it("shows both meanings and their derived balances with a link to the ledger", () => {
    renderWorkspace();

    const reserveArticle = screen
      .getByRole("heading", { name: "Emergency buffer" })
      .closest("article") as HTMLElement;
    const plannedArticle = screen
      .getByRole("heading", { name: "Holiday" })
      .closest("article") as HTMLElement;
    expect(within(reserveArticle).getByText("Reserve")).toBeInTheDocument();
    expect(within(plannedArticle).getByText("Planned expense")).toBeInTheDocument();
    expect(within(reserveArticle).getByText("R 7 000.00")).toBeInTheDocument();
    expect(within(plannedArticle).getByText("Funded toward the target")).toBeInTheDocument();
    expect(
      within(plannedArticle).getByRole("link", { name: "Open goal and movements" }),
    ).toHaveAttribute("href", `/goals/${planned.id}`);
  });

  it("keeps archived goals restore-only and explains that restore does not reconfirm", async () => {
    const user = userEvent.setup();
    vi.mocked(restoreGoalAction).mockResolvedValue({ ok: true, value: reserve });
    renderWorkspace([archived], { status: "archived" });

    expect(screen.queryByRole("button", { name: "Edit details" })).not.toBeInTheDocument();
    expect(screen.getByText(/Restoring keeps the ledger/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Restore goal" }));
    expect(restoreGoalAction).toHaveBeenCalledWith({ id: archived.id, expectedVersion: "4" });
  });

  it("focuses an error summary and links to the invalid control", async () => {
    const user = userEvent.setup();
    renderWorkspace();

    await user.click(screen.getByRole("button", { name: "Create goal" }));
    const summary = screen.getByRole("alert");
    await waitFor(() => expect(summary).toHaveFocus());
    await user.click(within(summary).getByRole("link", { name: /Enter an amount/ }));
    expect(screen.getByLabelText("Target amount (ZAR)")).toHaveFocus();
    expect(createGoalAction).not.toHaveBeenCalled();
  });

  it("creates with a stable identity and opening amounts", async () => {
    const user = userEvent.setup();
    const id = "44444444-4444-4444-8444-444444444444";
    vi.spyOn(globalThis.crypto, "randomUUID").mockReturnValue(id);
    vi.mocked(createGoalAction).mockResolvedValue({ ok: true, value: reserve });

    renderWorkspace();
    await user.click(screen.getByRole("button", { name: "Emergency buffer" }));
    await user.type(screen.getByLabelText("Target amount (ZAR)"), "10000");
    await user.clear(screen.getByLabelText("Opening money still set aside"));
    await user.type(screen.getByLabelText("Opening money still set aside"), "3000");
    await user.click(screen.getByRole("button", { name: "Create goal" }));

    expect(createGoalAction).toHaveBeenCalledWith({
      id,
      draft: expect.objectContaining({
        goal_kind: "reserve",
        name: "Emergency buffer",
        set_aside_amount: "3000",
      }),
    });
    await waitFor(() =>
      expect(screen.getAllByRole("heading", { name: "Emergency buffer" }).length).toBeGreaterThan(
        0,
      ),
    );
  });

  it("retains the create identity after an uncertain outcome and a missing read", async () => {
    const user = userEvent.setup();
    const id = "55555555-5555-4555-8555-555555555555";
    vi.spyOn(globalThis.crypto, "randomUUID").mockReturnValue(id);
    vi.mocked(createGoalAction).mockResolvedValue({
      ok: false,
      kind: "unknown_outcome",
      message: "The save outcome is uncertain. Retrieve stored values before trying again.",
    });
    vi.mocked(loadGoalAction).mockResolvedValue({
      ok: false,
      kind: "not_found",
      message: "not found",
    });

    renderWorkspace();
    await user.type(screen.getByLabelText("Goal name"), "Holiday");
    await user.type(screen.getByLabelText("Target amount (ZAR)"), "1000");
    await user.click(screen.getByRole("button", { name: "Create goal" }));

    expect(
      await screen.findByRole("heading", { name: "The save outcome is uncertain" }),
    ).toBeInTheDocument();
    expect(window.location.search).toContain(`recover=${id}`);

    await user.click(await screen.findByRole("button", { name: "Retrieve stored values" }));
    await waitFor(() =>
      expect(screen.getByText(/No goal is currently visible/)).toBeInTheDocument(),
    );

    await user.click(await screen.findByRole("button", { name: "Create goal" }));
    expect(createGoalAction).toHaveBeenCalledTimes(2);
    expect(vi.mocked(createGoalAction).mock.calls[0][0].id).toBe(id);
    expect(vi.mocked(createGoalAction).mock.calls[1][0].id).toBe(id);
  });

  it("shows the current stored goal for a recovery reference without claiming success", () => {
    renderWorkspace([reserve], {
      recoverId: reserve.id,
      recovery: { kind: "found", goal: reserve },
    });

    expect(screen.getByRole("heading", { name: "Stored values now" })).toBeInTheDocument();
    expect(
      screen.getByText(/not proof that an earlier save attempt succeeded/),
    ).toBeInTheDocument();
    expect(document.querySelector(`time[datetime="${reserve.last_recorded_at}"]`)).not.toBeNull();
  });
});
