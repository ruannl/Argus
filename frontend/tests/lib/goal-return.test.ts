import { describe, expect, it } from "vitest";

import { goalDetailHref, goalHref, goalLoginPath, parseGoalReturnPath } from "@/lib/goal-return";

const recover = "11111111-1111-4111-8111-111111111111";
const goalId = "22222222-2222-4222-8222-222222222222";
const entryRecover = "33333333-3333-4333-8333-333333333333";
const reversalTarget = "44444444-4444-4444-8444-444444444444";

describe("goal return links", () => {
  it("builds only permitted goal locator, status and cursor fields", () => {
    expect(goalHref({})).toBe("/goals");
    expect(goalHref({ status: "active" })).toBe("/goals");
    expect(goalHref({ status: "archived" })).toBe("/goals?status=archived");
    expect(goalHref({ recover, status: "archived", cursor: "abc_-123" })).toBe(
      `/goals?recover=${recover}&status=archived&cursor=abc_-123`,
    );
  });

  it("accepts a same-origin goal link and canonicalizes it", () => {
    expect(parseGoalReturnPath("/goals")).toBe("/goals");
    expect(parseGoalReturnPath(`/goals?recover=${recover.toUpperCase()}`)).toBe(
      `/goals?recover=${recover}`,
    );
    expect(parseGoalReturnPath("/goals?status=archived&cursor=Abc_-123")).toBe(
      "/goals?status=archived&cursor=Abc_-123",
    );
    expect(parseGoalReturnPath("/goals?status=active")).toBe("/goals");
  });

  it("builds and accepts a detail locator with an optional movement reference", () => {
    expect(goalDetailHref(goalId)).toBe(`/goals/${goalId}`);
    expect(goalDetailHref(goalId, entryRecover)).toBe(`/goals/${goalId}?recover=${entryRecover}`);
    expect(goalDetailHref(goalId, entryRecover, reversalTarget)).toBe(
      `/goals/${goalId}?recover=${entryRecover}&reverse=${reversalTarget}`,
    );
    expect(goalDetailHref("not-a-uuid", entryRecover)).toBe("/goals");
    expect(parseGoalReturnPath(`/goals/${goalId}`)).toBe(`/goals/${goalId}`);
    expect(
      parseGoalReturnPath(`/goals/${goalId.toUpperCase()}?recover=${entryRecover.toUpperCase()}`),
    ).toBe(`/goals/${goalId}?recover=${entryRecover}`);
    expect(
      parseGoalReturnPath(
        `/goals/${goalId}?recover=${entryRecover.toUpperCase()}&reverse=${reversalTarget.toUpperCase()}`,
      ),
    ).toBe(`/goals/${goalId}?recover=${entryRecover}&reverse=${reversalTarget}`);
    expect(goalLoginPath(`/goals/${goalId}`, `?recover=${entryRecover}`)).toBe(
      `/login?returnTo=${encodeURIComponent(`/goals/${goalId}?recover=${entryRecover}`)}`,
    );
    expect(
      goalLoginPath(`/goals/${goalId}`, `?recover=${entryRecover}&reverse=${reversalTarget}`),
    ).toBe(
      `/login?returnTo=${encodeURIComponent(
        `/goals/${goalId}?recover=${entryRecover}&reverse=${reversalTarget}`,
      )}`,
    );
  });

  it("rejects detail destinations carrying unrelated or malformed fields", () => {
    for (const value of [
      `/goals/${goalId}?status=active`,
      `/goals/${goalId}?cursor=abc`,
      `/goals/${goalId}?recover=not-a-uuid`,
      `/goals/${goalId}?recover=${entryRecover}&recover=${entryRecover}`,
      `/goals/${goalId}?reverse=${reversalTarget}`,
      `/goals/${goalId}?recover=${entryRecover}&reverse=not-a-uuid`,
      `/goals/${goalId}?recover=${entryRecover}&reverse=${reversalTarget}&reverse=${reversalTarget}`,
      `/goals/${goalId}?name=Holiday`,
      `/goals/not-a-uuid`,
      `/goals/${goalId}/extra`,
    ]) {
      expect(parseGoalReturnPath(value)).toBeNull();
    }
  });

  it("rejects external, protocol-relative, malformed and private destinations", () => {
    for (const value of [
      null,
      undefined,
      "",
      "https://evil.test/goals",
      "//evil.test/goals",
      "/goals/../admin",
      "/goals#fragment",
      "/goals?name=Holiday",
      "/goals?recover=",
      "/goals?recover=not-a-uuid",
      "/goals?status=all",
      "/goals?cursor=contains%2Fslash",
      "/goals?recover=1111&recover=2222",
      "/settings?returnTo=/goals",
      `/${"a".repeat(300)}`,
    ]) {
      expect(parseGoalReturnPath(value)).toBeNull();
    }
  });

  it("keeps unrelated absent-session destinations unchanged", () => {
    expect(goalLoginPath("/goals", "")).toBe("/login?returnTo=%2Fgoals");
    expect(goalLoginPath("/goals", "?status=archived&cursor=abc")).toBe(
      "/login?returnTo=%2Fgoals%3Fstatus%3Darchived%26cursor%3Dabc",
    );
    expect(goalLoginPath("/transactions", "?page=2")).toBe("/login");
    expect(goalLoginPath("/goals", "?name=private")).toBe("/login");
  });
});
