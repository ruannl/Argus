import { afterEach, describe, expect, it, vi } from "vitest";

import { auth } from "@/auth";
import { getTransactionHealth } from "@/lib/server/backend-client";
import { GET } from "@/app/api/transactions/health/route";

vi.mock("@/auth", () => ({ auth: vi.fn() }));
vi.mock("@/lib/server/backend-client", () => ({ getTransactionHealth: vi.fn() }));

afterEach(() => {
  vi.resetAllMocks();
  vi.unstubAllEnvs();
});

const path = "https://app.test/api/transactions/health";
const health = { total: 6, attention: 2, unconfirmed: 1, uncategorised: 2 };

describe("transaction health data route", () => {
  it("rejects cross-site requests and missing sessions without calling the backend", async () => {
    vi.stubEnv("ARGUS_FRONTEND_URL", "https://app.test");

    expect(
      (await GET(new Request(path, { headers: { "sec-fetch-site": "cross-site" } }))).status,
    ).toBe(403);
    expect(
      (
        await GET(
          new Request(path, {
            headers: { origin: "https://evil.test", "sec-fetch-site": "same-origin" },
          }),
        )
      ).status,
    ).toBe(403);
    expect((await GET(new Request(path, { headers: { session: "forged" } }))).status).toBe(401);
    expect(getTransactionHealth).not.toHaveBeenCalled();
  });

  it("uses only the server session and returns the validated health snapshot", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real" } } as never);
    vi.mocked(getTransactionHealth).mockResolvedValue({ ok: true, value: health });

    const response = await GET(new Request(path));

    expect(response.status).toBe(200);
    expect(response.headers.get("cache-control")).toBe("private, no-store");
    expect(await response.json()).toEqual(health);
    expect(getTransactionHealth).toHaveBeenCalledWith("real");
  });

  it("maps backend failures to sanitized empty responses", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real" } } as never);
    vi.mocked(getTransactionHealth)
      .mockResolvedValueOnce({ ok: false, kind: "unauthorized" })
      .mockResolvedValueOnce({ ok: false, kind: "rate_limited" })
      .mockResolvedValueOnce({ ok: false, kind: "unavailable" })
      .mockRejectedValueOnce(new Error("private backend detail"));

    for (const [status, message] of [
      [401, "unauthorized"],
      [429, "rate_limited"],
      [503, "unavailable"],
      [503, "private"],
    ] as const) {
      const response = await GET(new Request(path));
      const body = await response.text();
      expect(response.status).toBe(status);
      expect(response.headers.get("cache-control")).toBe("private, no-store");
      expect(body).toBe("");
      expect(body).not.toContain(message);
    }
  });
});
