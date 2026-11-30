import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("server-only", () => ({}));

import { PRODUCT_TOKEN } from "@/lib/brand";
import {
  archiveGoal,
  createGoal,
  getGoal,
  listGoals,
  restoreGoal,
  updateGoal,
} from "@/lib/server/backend-client";

const APPLICATION_SECRET_HEADER = `X-${PRODUCT_TOKEN}-Application-Secret`;
const SESSION_HEADER = `X-${PRODUCT_TOKEN}-Session`;
const FRONTEND_ORIGIN_HEADER = `X-${PRODUCT_TOKEN}-Frontend-Origin`;
const REQUEST_ID_HEADER = "X-Request-Id";

const fetchMock = vi.fn<typeof fetch>();
const originalFetch = globalThis.fetch;

const goal = {
  id: "11111111-1111-4111-8111-111111111111",
  goal_kind: "planned_expense",
  name: "Holiday",
  currency: "ZAR",
  target_amount: "10000.00",
  target_date: "2027-01-31",
  set_aside_amount: "6000.00",
  paid_amount: "4000.00",
  progress_amount: "10000.00",
  remaining_amount: "0.00",
  target_reached: true,
  last_recorded_at: "2026-11-30T10:15:30.0000000Z",
  is_archived: false,
  archived_at: null,
  version: "1",
  created_at: "2026-11-30T10:15:30.0000000Z",
  updated_at: "2026-11-30T10:15:30.0000000Z",
};

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  });
}

describe("goal backend client", () => {
  beforeEach(() => {
    vi.stubEnv("ARGUS_BACKEND_URL", "http://backend.test/");
    vi.stubEnv("ARGUS_API_SECRET", "application-secret");
    vi.stubEnv("ARGUS_FRONTEND_URL", "http://frontend.test");
    fetchMock.mockReset();
    globalThis.fetch = fetchMock;
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    vi.unstubAllEnvs();
  });

  it("lists goals with validated status and cursor query and server-only headers", async () => {
    fetchMock.mockResolvedValue(jsonResponse({ items: [goal], next_cursor: "next" }));

    const result = await listGoals("session-token", { status: "archived", cursor: "cursor-value" });

    expect(result).toEqual({ ok: true, value: { items: [goal], next_cursor: "next" } });
    expect(fetchMock).toHaveBeenCalledWith(
      "http://backend.test/v1/finance/goals?status=archived&cursor=cursor-value",
      {
        method: "GET",
        headers: {
          [REQUEST_ID_HEADER]: expect.any(String),
          [APPLICATION_SECRET_HEADER]: "application-secret",
          [SESSION_HEADER]: "session-token",
          [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
        },
        cache: "no-store",
      },
    );
  });

  it("creates a goal with exact strings and validates the canonical row", async () => {
    fetchMock.mockResolvedValue(jsonResponse(goal, 201));

    const result = await createGoal("session-token", {
      id: goal.id,
      goal_kind: "planned_expense",
      name: "Holiday",
      target_amount: "10000.00",
      target_date: "2027-01-31",
      opening: {
        set_aside_amount: "6000.00",
        paid_amount: "4000.00",
        occurred_on: "2026-01-01",
      },
    });

    expect(result).toEqual({ ok: true, value: goal });
    const call = fetchMock.mock.calls[0];
    expect(call[0]).toBe("http://backend.test/v1/finance/goals");
    expect(call[1]?.method).toBe("POST");
    expect(JSON.parse(String(call[1]?.body))).toEqual({
      id: goal.id,
      goal_kind: "planned_expense",
      name: "Holiday",
      target_amount: "10000.00",
      target_date: "2027-01-31",
      opening: {
        set_aside_amount: "6000.00",
        paid_amount: "4000.00",
        occurred_on: "2026-01-01",
      },
    });
  });

  it("updates metadata and runs lifecycle calls without direct amount edits", async () => {
    fetchMock.mockImplementation(async () => jsonResponse({ ...goal, version: "2" }));

    await updateGoal("session-token", goal.id, {
      name: "Holiday",
      target_amount: "12000.00",
      target_date: null,
      expected_version: "1",
    });
    await archiveGoal("session-token", goal.id, "2");
    await restoreGoal("session-token", goal.id, "3");

    const paths = fetchMock.mock.calls.map((call) => String(call[0]));
    expect(paths).toEqual([
      `http://backend.test/v1/finance/goals/${goal.id}`,
      `http://backend.test/v1/finance/goals/${goal.id}/archive`,
      `http://backend.test/v1/finance/goals/${goal.id}/restore`,
    ]);
    expect(JSON.parse(String(fetchMock.mock.calls[0][1]?.body))).toEqual({
      name: "Holiday",
      target_amount: "12000.00",
      target_date: null,
      expected_version: "1",
    });
  });

  it("reads one goal and maps not-found without inventing expiry", async () => {
    fetchMock.mockResolvedValueOnce(jsonResponse({ error: "not_found" }, 404));
    await expect(getGoal("session-token", goal.id)).resolves.toEqual({
      ok: false,
      kind: "not_found",
    });

    fetchMock.mockResolvedValueOnce(jsonResponse({ error: "unauthorized" }, 401));
    await expect(getGoal("session-token", goal.id)).resolves.toEqual({
      ok: false,
      kind: "unauthorized",
    });

    fetchMock.mockResolvedValueOnce(jsonResponse({ error: "unexpected" }, 401));
    await expect(getGoal("session-token", goal.id)).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("classifies write conflicts and keeps unreadable write success unknown", async () => {
    for (const [status, error, kind] of [
      [409, "version_conflict", "version_conflict"],
      [409, "goal_exists", "goal_exists"],
      [409, "goal_archived", "goal_archived"],
      [409, "goal_busy", "goal_busy"],
      [400, "invalid_request", "invalid_request"],
      [413, "request_too_large", "request_too_large"],
      [429, "rate_limited", "rate_limited"],
    ] as const) {
      fetchMock.mockResolvedValueOnce(jsonResponse({ error }, status));
      await expect(archiveGoal("session-token", goal.id, "1")).resolves.toEqual({
        ok: false,
        kind,
      });
    }

    fetchMock.mockResolvedValueOnce(new Response("not-json", { status: 200 }));
    await expect(archiveGoal("session-token", goal.id, "1")).resolves.toEqual({
      ok: false,
      kind: "unknown_outcome",
    });

    fetchMock.mockResolvedValueOnce(jsonResponse({ ...goal, target_amount: 10000 }, 200));
    await expect(archiveGoal("session-token", goal.id, "1")).resolves.toEqual({
      ok: false,
      kind: "unknown_outcome",
    });

    fetchMock.mockRejectedValueOnce(new Error("network down"));
    await expect(archiveGoal("session-token", goal.id, "1")).resolves.toEqual({
      ok: false,
      kind: "unknown_outcome",
    });
  });

  it("treats a malformed read success as unavailable and empty sessions as unauthorized", async () => {
    fetchMock.mockResolvedValueOnce(jsonResponse({ items: [{ ...goal, remaining_amount: "0" }] }));
    await expect(listGoals("session-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    await expect(listGoals("")).resolves.toEqual({ ok: false, kind: "unauthorized" });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});
