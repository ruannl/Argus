import { describe, expect, it } from "vitest";

import {
  decodeOverviewContext,
  encodeOverviewContext,
  parseReportingState,
  reportingHref,
  reportingSearchParams,
} from "@/lib/reporting-state";
import type { ReportingState } from "@/lib/reporting-state";

function paramsFrom(state: ReportingState): Record<string, string> {
  return Object.fromEntries(reportingSearchParams(state).entries());
}

describe("reporting URL state", () => {
  it("defaults the Overview to the latest salary cycle", () => {
    const parsed = parseReportingState({});

    expect(parsed.error).toBeNull();
    expect(parsed.state).toEqual({ view: "overview", mode: "salary_cycle" });
  });

  it("preserves a calendar period and view across refresh", () => {
    const parsed = parseReportingState({
      view: "categories",
      mode: "calendar",
      preset: "month",
      month: "2026-02",
      account: "00000000-0000-0000-0000-0000000000aa",
      direction: "out",
    });

    expect(parsed.error).toBeNull();
    expect(parsed.state.view).toBe("categories");
    expect(parsed.state.preset).toBe("month");
    expect(parsed.state.month).toBe("2026-02");
    expect(parsed.state.accounts).toEqual(["00000000-0000-0000-0000-0000000000aa"]);
    expect(reportingHref(parsed.state)).toBe(
      "/home?view=categories&mode=calendar&preset=month&month=2026-02&account=00000000-0000-0000-0000-0000000000aa&direction=out",
    );
  });

  it("accepts the last-twelve-months calendar preset", () => {
    const parsed = parseReportingState({
      mode: "calendar",
      preset: "last_twelve_months",
    });

    expect(parsed.error).toBeNull();
    expect(parsed.state.preset).toBe("last_twelve_months");
    expect(reportingHref(parsed.state)).toBe("/home?mode=calendar&preset=last_twelve_months");
  });

  it("preserves an inclusive custom range without day-count controls", () => {
    const parsed = parseReportingState({
      mode: "custom",
      start_date: "2026-01-10",
      end_date: "2026-01-31",
    });

    expect(parsed.error).toBeNull();
    expect(parsed.state.start).toBe("2026-01-10");
    expect(parsed.state.end).toBe("2026-01-31");
    expect(reportingHref(parsed.state)).toBe(
      "/home?mode=custom&start_date=2026-01-10&end_date=2026-01-31",
    );
  });

  it("rejects repeated, unknown and empty singleton parameters", () => {
    expect(parseReportingState({ view: ["summary", "summary"] }).error).not.toBeNull();
    expect(parseReportingState({ unexpected: "x" }).error).not.toBeNull();
    expect(parseReportingState({ view: "" }).error).not.toBeNull();
  });

  it("rejects invalid real dates rather than rolling them forward", () => {
    expect(
      parseReportingState({
        mode: "custom",
        start_date: "2026-02-30",
        end_date: "2026-03-01",
      }).error,
    ).not.toBeNull();
    expect(
      parseReportingState({
        mode: "calendar",
        preset: "month",
        month: "2026-13",
      }).error,
    ).not.toBeNull();
  });

  it("rejects mixed period discriminants", () => {
    expect(
      parseReportingState({ mode: "salary_cycle", preset: "month_to_date" }).error,
    ).not.toBeNull();
    expect(
      parseReportingState({
        mode: "calendar",
        preset: "month_to_date",
        start_date: "2026-01-01",
      }).error,
    ).not.toBeNull();
    expect(parseReportingState({ mode: "custom", start_date: "2026-01-01" }).error).not.toBeNull();
    expect(
      parseReportingState({ mode: "custom", start_date: "2026-02-02", end_date: "2026-02-01" })
        .error,
    ).not.toBeNull();
  });

  it("rejects page overflow and non-positive pages", () => {
    expect(parseReportingState({ coverage_page: "100001" }).error).not.toBeNull();
    expect(parseReportingState({ coverage_page: "0" }).error).not.toBeNull();
    expect(parseReportingState({ coverage_page: "1e309" }).error).not.toBeNull();
    expect(parseReportingState({ tag_in_page: "2" }).state.tagInPage).toBe(2);
  });

  it("round-trips a bounded Overview context without private search", () => {
    const state: ReportingState = {
      view: "categories",
      mode: "calendar",
      preset: "last_three_months",
      accounts: ["00000000-0000-0000-0000-0000000000bb"],
      merchantTag: "untagged",
    };
    const encoded = encodeOverviewContext(state);
    const decoded = decodeOverviewContext(encoded);

    expect(decoded).toEqual({ state, surface: "home" });
    expect(encoded).not.toContain("search");
    expect(decodeOverviewContext("not-base64!")).toBeNull();
  });

  it("parses, sorts and canonicalizes multiple accounts", () => {
    const accountA = "00000000-0000-0000-0000-0000000000aa";
    const accountB = "00000000-0000-0000-0000-0000000000bb";
    const parsed = parseReportingState({
      view: "categories",
      account: `${accountB},${accountA.toUpperCase()}`,
    });

    expect(parsed.error).toBeNull();
    expect(parsed.state.accounts).toEqual([accountA, accountB]);
    expect(reportingHref(parsed.state)).toBe(
      `/home?view=categories&account=${accountA}%2C${accountB}`,
    );
  });

  it("rejects malformed, duplicate, empty or over-limit account selections", () => {
    const accountA = "00000000-0000-0000-0000-0000000000aa";
    const tooMany = Array.from(
      { length: 21 },
      (_, index) => `00000000-0000-0000-0000-${String(index + 1).padStart(12, "0")}`,
    ).join(",");

    for (const account of [
      "not-a-uuid",
      `${accountA},`,
      `,${accountA}`,
      `${accountA},${accountA}`,
      `${accountA},${accountA.toUpperCase()}`,
      tooMany,
    ]) {
      expect(parseReportingState({ account }).error).not.toBeNull();
    }
  });

  it("decodes legacy singular overview contexts and encodes account arrays", () => {
    const account = "00000000-0000-0000-0000-0000000000bb";
    const legacy = btoa(
      JSON.stringify({
        v: 1,
        state: {
          view: "categories",
          mode: "calendar",
          preset: "last_three_months",
          account,
          merchantTag: "untagged",
        },
      }),
    );
    expect(decodeOverviewContext(legacy)?.state).toEqual({
      view: "categories",
      mode: "calendar",
      preset: "last_three_months",
      accounts: [account],
      merchantTag: "untagged",
    });

    const accountA = "00000000-0000-0000-0000-0000000000aa";
    const encoded = encodeOverviewContext({
      view: "overview",
      mode: "salary_cycle",
      accounts: [accountA, account],
    });
    expect(decodeOverviewContext(encoded)?.state.accounts).toEqual([accountA, account]);
  });

  it("round-trips the maximum account selection in the bounded context", () => {
    const accounts = Array.from(
      { length: 20 },
      (_, index) => `00000000-0000-0000-0000-${String(index + 1).padStart(12, "0")}`,
    );
    const state: ReportingState = {
      view: "summary",
      mode: "calendar",
      preset: "last_three_months",
      accounts,
      category: "00000000-0000-0000-0000-0000000000aa",
      direction: "out",
    };

    expect(decodeOverviewContext(encodeOverviewContext(state))?.state).toEqual(state);
  });

  it("round-trips the Budgets surface and rejects an unknown surface", () => {
    const state: ReportingState = { view: "summary", mode: "calendar", preset: "previous_month" };
    const encoded = encodeOverviewContext(state, "budgets");

    expect(decodeOverviewContext(encoded)).toEqual({ state, surface: "budgets" });
    expect(decodeOverviewContext(encoded)?.surface).toBe("budgets");
    expect(
      decodeOverviewContext(btoa(JSON.stringify({ v: 1, surface: "admin", state: {} }))),
    ).toBeNull();
  });

  it("builds a query parameter record with the same canonical keys", () => {
    const state = parseReportingState({
      mode: "salary_cycle",
      cycle_start_id: "00000000-0000-0000-0000-0000000000cc",
      view: "categories",
    }).state;

    expect(paramsFrom(state)).toEqual({
      view: "categories",
      cycle_start_id: "00000000-0000-0000-0000-0000000000cc",
    });
  });
});
