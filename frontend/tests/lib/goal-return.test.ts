import { describe, expect, it } from "vitest";

import {
  goalDetailHref,
  goalHref,
  goalLoginPath,
  loginPath,
  parseGoalReturnPath,
  parseReturnPath,
  parseReviewReturnPath,
} from "@/lib/goal-return";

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

const reviewId = "55555555-5555-4555-8555-555555555555";

describe("import review return links", () => {
  it("keeps a same-origin review link and canonicalizes its view options", () => {
    expect(parseReviewReturnPath(`/imports/review/${reviewId}`)).toBe(
      `/imports/review/${reviewId}`,
    );
    expect(
      parseReviewReturnPath(
        `/imports/review/${reviewId.toUpperCase()}?untagged=true&repeats=file&comparison=exclude&duplicates=possible&sort_direction=desc&page_size=100&page=2`,
      ),
    ).toBe(
      `/imports/review/${reviewId}?page=2&page_size=100&sort_direction=desc&duplicates=possible&comparison=exclude&repeats=file&untagged=true`,
    );
    expect(loginPath(`/imports/review/${reviewId}`, "?page=2&page_size=50")).toBe(
      `/login?returnTo=${encodeURIComponent(`/imports/review/${reviewId}?page=2&page_size=50`)}`,
    );
    expect(loginPath("/goals", "")).toBe("/login?returnTo=%2Fgoals");
    expect(loginPath("/imports", "")).toBe("/login");
    expect(parseReturnPath("/goals")).toBe("/goals");
    expect(parseReturnPath(`/imports/review/${reviewId}`)).toBe(`/imports/review/${reviewId}`);
  });

  it("rejects external, repeated, malformed and private review links", () => {
    for (const value of [
      null,
      undefined,
      "",
      `https://evil.test/imports/review/${reviewId}`,
      `//evil.test/imports/review/${reviewId}`,
      `/imports/review/not-a-uuid`,
      `/imports/review/${reviewId}/extra`,
      `/imports/review/${reviewId}?page=0`,
      `/imports/review/${reviewId}?page=01`,
      `/imports/review/${reviewId}?page=${"1".repeat(8)}`,
      `/imports/review/${reviewId}?page=1&page=2`,
      `/imports/review/${reviewId}?page_size=1000`,
      `/imports/review/${reviewId}?sort_direction=sideways`,
      `/imports/review/${reviewId}?duplicates=all`,
      `/imports/review/${reviewId}?comparison=include`,
      `/imports/review/${reviewId}?repeats=true`,
      `/imports/review/${reviewId}?untagged=false`,
      `/imports/review/${reviewId}?name=private`,
      `/imports/review/${reviewId}#fragment`,
      `/imports/review/${reviewId}?page=1@evil.test`,
      `/imports/review/${reviewId}\\..\\admin`,
    ]) {
      expect(parseReviewReturnPath(value)).toBeNull();
    }
  });
});
