import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const handlers = vi.hoisted(() => ({
  GET: vi.fn(async () => new Response("session", { status: 200 })),
  POST: vi.fn(async () => new Response("signed-in", { status: 200 })),
}));

vi.mock("@/auth", () => ({ handlers }));

import { GET, POST } from "@/app/api/auth/[...nextauth]/route";
import { canonicalHost, isForeignHost, requestHost } from "@/lib/server/auth-host";

const canonicalOrigin = "https://app.example.test";

function authRequest(headers: Record<string, string>): { headers: Headers } {
  return { headers: new Headers(headers) };
}

beforeEach(() => {
  process.env.ARGUS_FRONTEND_URL = canonicalOrigin;
  delete process.env.ARGUS_AUTH_TRUST_HOST;
  handlers.GET.mockClear();
  handlers.POST.mockClear();
});

afterEach(() => {
  delete process.env.ARGUS_FRONTEND_URL;
  delete process.env.ARGUS_AUTH_TRUST_HOST;
});

describe("auth route host rejection", () => {
  it("serves the configured canonical host", async () => {
    const response = await GET(authRequest({ host: "app.example.test" }) as never);

    expect(response.status).toBe(200);
    expect(handlers.GET).toHaveBeenCalledTimes(1);
  });

  it("rejects a foreign host before Auth.js runs", async () => {
    const response = await GET(authRequest({ host: "evil.example.test" }) as never);

    expect(response.status).toBe(400);
    expect(await response.text()).toBe("");
    expect(handlers.GET).not.toHaveBeenCalled();
  });

  it("rejects a lookalike suffix host", async () => {
    const response = await GET(authRequest({ host: "app.example.test.evil.test" }) as never);

    expect(response.status).toBe(400);
  });

  it("rejects a foreign POST", async () => {
    const response = await POST(authRequest({ host: "evil.example.test" }) as never);

    expect(response.status).toBe(400);
    expect(handlers.POST).not.toHaveBeenCalled();
  });

  it("fails closed when the frontend origin is missing", async () => {
    delete process.env.ARGUS_FRONTEND_URL;

    const response = await GET(authRequest({ host: "app.example.test" }) as never);

    expect(response.status).toBe(400);
  });

  it("reads X-Forwarded-Host only in the explicit trusted-proxy mode", async () => {
    const forwarded = authRequest({
      host: "internal:3000",
      "x-forwarded-host": "app.example.test",
    });

    expect((await GET(forwarded as never)).status).toBe(400);

    process.env.ARGUS_AUTH_TRUST_HOST = "true";

    expect((await GET(forwarded as never)).status).toBe(200);
  });

  it("still rejects a forged X-Forwarded-Host in trusted-proxy mode", async () => {
    process.env.ARGUS_AUTH_TRUST_HOST = "true";

    const forged = authRequest({
      host: "app.example.test",
      "x-forwarded-host": "evil.example.test",
    });

    expect((await GET(forged as never)).status).toBe(400);
  });
});

describe("host policy helpers", () => {
  it("normalises case and keeps the port", () => {
    expect(canonicalHost("https://App.Example.Test:8443/path")).toBe("app.example.test:8443");
    expect(canonicalHost("not a url")).toBeNull();
    expect(canonicalHost(undefined)).toBeNull();
  });

  it("takes the first value of a comma-separated host list", () => {
    expect(requestHost(new Headers({ host: "App.Example.Test, proxy" }), undefined)).toBe(
      "app.example.test",
    );
  });

  it("treats a missing host as foreign", () => {
    expect(
      isForeignHost(new Headers(), { frontendUrl: canonicalOrigin, trustHost: undefined }),
    ).toBe(true);
  });
});
