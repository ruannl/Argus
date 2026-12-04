import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const handlers = vi.hoisted(() => ({
  GET: vi.fn(async () => new Response("session", { status: 200 })),
  POST: vi.fn(async () => new Response("signed-in", { status: 200 })),
}));

vi.mock("@/auth", () => ({ handlers }));

import { GET, POST } from "@/app/api/auth/[...nextauth]/route";
import { canonicalOrigin, isForeignHost, requestAuthority } from "@/lib/server/auth-host";

const canonicalOriginUrl = "https://app.example.test";

function authRequest(headers: Record<string, string>): { headers: Headers } {
  return { headers: new Headers(headers) };
}

beforeEach(() => {
  process.env.ARGUS_FRONTEND_URL = canonicalOriginUrl;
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
    expect(response.headers.get("set-cookie")).toBeNull();
    expect(handlers.GET).not.toHaveBeenCalled();
  });

  it("rejects a lookalike suffix host", async () => {
    const response = await GET(authRequest({ host: "app.example.test.evil.test" }) as never);

    expect(response.status).toBe(400);
  });

  it("rejects a comma-delimited Host even when the first value is canonical", async () => {
    const response = await GET(
      authRequest({ host: "app.example.test, evil.example.test" }) as never,
    );

    expect(response.status).toBe(400);
    expect(response.headers.get("set-cookie")).toBeNull();
    expect(handlers.GET).not.toHaveBeenCalled();
  });

  it("rejects a Host carrying userinfo or a path", async () => {
    for (const host of ["user@app.example.test", "app.example.test/evil"]) {
      const response = await GET(authRequest({ host }) as never);

      expect(response.status).toBe(400);
    }
    expect(handlers.GET).not.toHaveBeenCalled();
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

  it("accepts an explicit default port and normalises it away", async () => {
    process.env.ARGUS_FRONTEND_URL = "https://app.example.test:443";

    expect((await GET(authRequest({ host: "app.example.test:443" }) as never)).status).toBe(200);
    expect(handlers.GET).toHaveBeenCalledTimes(1);

    expect((await GET(authRequest({ host: "app.example.test" }) as never)).status).toBe(200);
  });

  it("keeps a non-default port part of the comparison", async () => {
    process.env.ARGUS_FRONTEND_URL = "https://app.example.test:8443";

    expect((await GET(authRequest({ host: "app.example.test:8443" }) as never)).status).toBe(200);
    expect((await GET(authRequest({ host: "app.example.test" }) as never)).status).toBe(400);
    expect((await GET(authRequest({ host: "app.example.test:443" }) as never)).status).toBe(400);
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

  it("rejects an ambiguous forwarded host instead of trusting its prefix", async () => {
    process.env.ARGUS_AUTH_TRUST_HOST = "true";

    const ambiguous = authRequest({
      host: "app.example.test",
      "x-forwarded-host": "app.example.test, evil.example.test",
    });

    expect((await GET(ambiguous as never)).status).toBe(400);
    expect(handlers.GET).not.toHaveBeenCalled();
  });
});

describe("host policy helpers", () => {
  it("normalises case and keeps a non-default port", () => {
    expect(canonicalOrigin("https://App.Example.Test:8443/path")).toEqual({
      scheme: "https",
      host: "app.example.test:8443",
    });
  });

  it("drops an explicit default port and rejects other schemes", () => {
    expect(canonicalOrigin("https://app.example.test:443")).toEqual({
      scheme: "https",
      host: "app.example.test",
    });
    expect(canonicalOrigin("http://app.example.test:80")).toEqual({
      scheme: "http",
      host: "app.example.test",
    });
    expect(canonicalOrigin("ftp://app.example.test")).toBeNull();
    expect(canonicalOrigin("not a url")).toBeNull();
    expect(canonicalOrigin(undefined)).toBeNull();
  });

  it("returns only a single authority", () => {
    expect(requestAuthority(new Headers({ host: "App.Example.Test" }), undefined)).toBe(
      "app.example.test",
    );
    expect(requestAuthority(new Headers({ host: "a.test, b.test" }), undefined)).toBeNull();
    expect(requestAuthority(new Headers(), undefined)).toBeNull();
  });

  it("treats a missing host as foreign", () => {
    expect(
      isForeignHost(new Headers(), {
        frontendUrl: canonicalOriginUrl,
        trustHost: undefined,
      }),
    ).toBe(true);
  });
});
