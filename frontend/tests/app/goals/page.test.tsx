import { render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({ auth: vi.fn() }));

vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  getGoal: vi.fn(),
  listGoals: vi.fn(),
}));

vi.mock("@/app/goals/goals-workspace", () => ({
  default: () => "goals workspace stub",
}));

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

import { auth } from "@/auth";
import { getCurrentAccount, getGoal, listGoals } from "@/lib/server/backend-client";
import GoalsPage from "@/app/goals/page";

const account = {
  id: "account-id",
  email: "customer@example.test",
  email_verified: true,
  subscriber_active: true,
  subscription_started_at: null,
  next_billing_at: null,
  lifetime: false,
  admin: false,
};

const goal = {
  id: "11111111-1111-4111-8111-111111111111",
  goal_kind: "reserve" as const,
  name: "Emergency buffer",
  currency: "ZAR" as const,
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

describe("goals page", () => {
  beforeEach(() => {
    vi.mocked(auth).mockReset();
    vi.mocked(getCurrentAccount).mockReset();
    vi.mocked(listGoals).mockReset();
    vi.mocked(getGoal).mockReset();
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "backend-token" } } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue(account);
    vi.mocked(listGoals).mockResolvedValue({
      ok: true,
      value: { items: [goal], next_cursor: null },
    });
  });

  it("rejects malformed status, cursor, recovery and unknown query fields", async () => {
    render(
      await GoalsPage({
        searchParams: Promise.resolve({ status: "archived", name: "private" }),
      }),
    );

    expect(screen.getByRole("heading", { name: "Goal options are invalid" })).toBeInTheDocument();
    expect(getCurrentAccount).not.toHaveBeenCalled();
    expect(listGoals).not.toHaveBeenCalled();
  });

  it("loads the requested list and validates the recovery reference", async () => {
    vi.mocked(getGoal).mockResolvedValue({ ok: false, kind: "not_found" });

    render(
      await GoalsPage({
        searchParams: Promise.resolve({
          status: "archived",
          cursor: "abc_-123",
          recover: goal.id,
        }),
      }),
    );

    expect(listGoals).toHaveBeenCalledWith("backend-token", {
      status: "archived",
      cursor: "abc_-123",
    });
    expect(getGoal).toHaveBeenCalledWith("backend-token", goal.id);
    expect(screen.getByText("goals workspace stub")).toBeInTheDocument();
  });

  it("shows the expired-session fallback when the backend list read says unauthorized", async () => {
    vi.mocked(listGoals).mockResolvedValue({ ok: false, kind: "unauthorized" });

    render(await GoalsPage({ searchParams: Promise.resolve({}) }));

    await waitFor(() => expect(screen.queryByText("goals workspace stub")).not.toBeInTheDocument());
  });

  it("does not invent an empty list when the goal read is unavailable", async () => {
    vi.mocked(listGoals).mockResolvedValue({ ok: false, kind: "unavailable" });
    vi.mocked(getGoal).mockResolvedValue({ ok: false, kind: "not_found" });

    render(
      await GoalsPage({
        searchParams: Promise.resolve({
          status: "archived",
          cursor: "abc_-123",
          recover: goal.id,
        }),
      }),
    );

    expect(screen.getByRole("heading", { name: "Goals unavailable" })).toBeInTheDocument();
    expect(screen.queryByText("goals workspace stub")).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Retry loading goals" })).toHaveAttribute(
      "href",
      `/goals?recover=${goal.id}&status=archived&cursor=abc_-123`,
    );
  });
});
