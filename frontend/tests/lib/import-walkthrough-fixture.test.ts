import { afterEach, describe, expect, it, vi } from "vitest";

import {
  assertIsolatedTarget,
  createFixtureSession,
} from "../e2e/walkthrough/06-import-classification-fixture.mjs";

const isolated = {
  T31_WALKTHROUGH_ISOLATED: "1",
  T31_BACKEND_URL: "http://127.0.0.1:3101",
  T31_FRONTEND_ORIGIN: "http://127.0.0.1:3100",
  T31_API_SECRET: "test-secret",
};

describe("import walkthrough fixture safety", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it("refuses an unset, development or unmarked target before any request", () => {
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    expect(() => assertIsolatedTarget({})).toThrow(/T31_WALKTHROUGH_ISOLATED/);
    expect(() =>
      assertIsolatedTarget({
        ...isolated,
        T31_BACKEND_URL: "http://127.0.0.1:3001",
        T31_FRONTEND_ORIGIN: "http://127.0.0.1:3000",
      }),
    ).toThrow(/refuses backend/);
    expect(() =>
      assertIsolatedTarget({ ...isolated, T31_FRONTEND_ORIGIN: "http://127.0.0.1:3000" }),
    ).toThrow(/refuses frontend origin/);
    expect(assertIsolatedTarget(isolated)).toEqual({
      backend: "http://127.0.0.1:3101",
      origin: "http://127.0.0.1:3100",
    });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("refuses an existing open review without abandoning it", async () => {
    const calls: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        calls.push(`${init?.method ?? "GET"} ${url}`);
        if (url.endsWith("/v1/login")) {
          return new Response(JSON.stringify({ token: "session-token" }), { status: 200 });
        }
        if (url.endsWith("/v1/finance/imports/reviews")) {
          return new Response(JSON.stringify({ reviews: [{ id: "existing", version: 1 }] }), {
            status: 200,
          });
        }
        return new Response("unexpected", { status: 500 });
      }),
    );

    await expect(createFixtureSession(isolated)).rejects.toThrow(/open review/);
    expect(calls.some((call) => call.includes("/abandon"))).toBe(false);
    expect(calls).toEqual([
      "POST http://127.0.0.1:3101/v1/login",
      "GET http://127.0.0.1:3101/v1/finance/imports/reviews",
    ]);
  });
});
