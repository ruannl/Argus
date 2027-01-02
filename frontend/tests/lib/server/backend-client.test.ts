import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("server-only", () => ({}));

import { BUDGET_IMPACT_HEADER, PRODUCT_TOKEN } from "@/lib/brand";
import { observationSink } from "./operational-health/test-sink";
import { sample } from "../../app/admin/operational-health/sample";
import type { BudgetReportResponse } from "@/lib/server/backend-client";
import {
  abandonTransactionOperation,
  applySuggestedCategoryGroup,
  applyTransactionOperation,
  archiveCategory,
  archiveFinancialAccount,
  archiveMerchantTag,
  createCategory,
  createCategoryGroup,
  createFinancialAccount,
  createMerchantTag,
  commitImportReview,
  deleteCategory,
  deleteCategoryGroup,
  deleteImportStatement,
  inspectImportFile,
  deleteMerchantTag,
  getBackendHealth,
  getBudgetPlan,
  getCategoryBudgetImpact,
  getCurrentAccount,
  getOperationalHealth,
  getTransactionHealth,
  getImportReviewOwnership,
  getImportStatement,
  getTransaction,
  getTransactionOperation,
  listCategories,
  listCategoryGroups,
  listFinancialAccounts,
  listImportHistory,
  listMerchantTags,
  listOpenImportReviews,
  loginAccount,
  logoutSession,
  patchTransaction,
  patchImportReview,
  prepareImportReview,
  prepareTransactionOperation,
  queryBudget,
  queryImportCandidates,
  queryImportReview,
  queryReport,
  queryTransactions,
  renameCategoryGroup,
  requestPasswordReset,
  registerAccount,
  resendVerification,
  resetPassword,
  restoreCategory,
  restoreFinancialAccount,
  restoreMerchantTag,
  saveBudgetPlan,
  setCategoryGroupMembership,
  updateCategory,
  updateFinancialAccount,
  updateMerchantTag,
  verifyEmail,
} from "@/lib/server/backend-client";

const APPLICATION_SECRET_HEADER = `X-${PRODUCT_TOKEN}-Application-Secret`;
const SESSION_HEADER = `X-${PRODUCT_TOKEN}-Session`;
const FRONTEND_ORIGIN_HEADER = `X-${PRODUCT_TOKEN}-Frontend-Origin`;
const REQUEST_ID_HEADER = "X-Request-Id";

const fetchMock = vi.fn<typeof fetch>();
const originalFetch = globalThis.fetch;

describe("server backend client", () => {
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

  it("reads telemetry through the trusted boundary without caching, redirects or browser credentials", async () => {
    vi.stubEnv("ARGUS_OPERATIONAL_HEALTH_ENABLED", "true");
    vi.stubEnv("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT", sample.deployment);
    fetchMock.mockResolvedValue(Response.json(sample));
    expect(await getOperationalHealth("current", new URLSearchParams("service=backend"))).toEqual({
      status: 200,
      snapshot: sample,
    });
    expect(fetchMock).toHaveBeenCalledWith(
      "http://backend.test/v1/admin/operational-health?service=backend",
      expect.objectContaining({
        cache: "no-store",
        redirect: "error",
        headers: expect.objectContaining({
          [SESSION_HEADER]: "current",
          [APPLICATION_SECRET_HEADER]: "application-secret",
          [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
        }),
      }),
    );
  });

  it("fails closed on deployment, wire, diagnostic or transport uncertainty", async () => {
    vi.stubEnv("ARGUS_OPERATIONAL_HEALTH_ENABLED", "true");
    vi.stubEnv("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT", sample.deployment);
    const read = () => getOperationalHealth("current", new URLSearchParams());
    for (const body of [
      { ...sample, version: 2 },
      { ...sample, deployment: "other" },
      { ...sample, failures: [{ ...sample.failures[0], private: "do not forward" }] },
      { ...sample, failures: [{ ...sample.failures[0], category: "exception content" }] },
      { ...sample, failures: [{ ...sample.failures[0], operation: "private.filename" }] },
      { ...sample, failures: [{ ...sample.failures[0], customer_ref: "not-a-uuid" }] },
      { ...sample, metrics: [{ ...sample.metrics[0], failure_rate: 0 }] },
    ]) {
      fetchMock.mockResolvedValueOnce(Response.json(body));
      expect(await read()).toEqual({ status: 503 });
    }
    fetchMock.mockRejectedValueOnce(new Error("sensitive"));
    expect(await read()).toEqual({ status: 503 });
    for (const status of [400, 401, 403, 503]) {
      fetchMock.mockResolvedValueOnce(Response.json(sample, { status }));
      expect(await read()).toEqual({ status });
    }
  });

  it("requests public health without customer credentials", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify({ status: "ok" }), { status: 200 }));

    await expect(getBackendHealth()).resolves.toEqual({ status: "ok" });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/health", {
      method: "GET",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
      },
      cache: "no-store",
    });
  });

  it("keeps an account denial and malformed success separate without changing client errors", async () => {
    const sink = observationSink();
    try {
      fetchMock
        .mockResolvedValueOnce(Response.json({ error: "unauthorized" }, { status: 401 }))
        .mockResolvedValueOnce(
          Response.json({ email: "private@example.test", token: "private-token" }),
        );
      await expect(getCurrentAccount("private-session")).rejects.toMatchObject({
        kind: "unauthorized",
      });
      await expect(getCurrentAccount("private-session")).rejects.toMatchObject({
        kind: "unavailable",
      });
      expect(sink.events).toMatchObject([
        { operation: "account.current", outcome: "expected_refusal", failure_category: "access" },
        {
          operation: "account.current",
          outcome: "system_failure",
          failure_category: "invalid_response",
        },
      ]);
      expect(JSON.stringify(sink.events)).not.toContain("private");
    } finally {
      sink.restore();
    }
  });

  it("sends the application, session, and expected-origin headers to /v1/me", async () => {
    const account = {
      id: "00000000-0000-0000-0000-000000000001",
      email: "customer@example.test",
      email_verified: false,
      subscriber_active: false,
      subscription_started_at: null,
      next_billing_at: null,
      lifetime: false,
      admin: false,
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(account), { status: 200 }));

    await expect(getCurrentAccount("opaque-session-token")).resolves.toEqual(account);
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/me", {
      method: "GET",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      cache: "no-store",
    });
  });

  it("does not expose backend failure bodies and rejects empty session tokens", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "unauthorized", detail: "PRIVATE-CANARY" }), {
        status: 401,
      }),
    );
    await expect(getCurrentAccount("bad-token")).rejects.toMatchObject({
      kind: "unauthorized",
      message: "Account check failed.",
    });
    await expect(getCurrentAccount("")).rejects.toThrow("session token is required");
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("preserves successful account responses with additional fields", async () => {
    const account = {
      id: "00000000-0000-0000-0000-000000000001",
      email: "customer@example.test",
      email_verified: true,
      subscriber_active: true,
      subscription_started_at: null,
      next_billing_at: null,
      lifetime: false,
      admin: false,
      extra_field: "additional backend data",
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(account), { status: 200 }));

    await expect(getCurrentAccount("opaque-session-token")).resolves.toEqual(account);
  });

  it.each([
    [401, "unauthorized"],
    [429, "rate_limited"],
    [403, "unavailable"],
    [500, "unavailable"],
    [204, "unavailable"],
  ] as const)(
    "normalizes /v1/me status %i to %s without returning its body",
    async (status, kind) => {
      const body =
        status === 401
          ? { error: "unauthorized", detail: "PRIVATE-CANARY" }
          : { error: "PRIVATE-CANARY" };
      fetchMock.mockResolvedValue(
        new Response(status === 204 || status === 403 ? null : JSON.stringify(body), { status }),
      );
      await expect(getCurrentAccount("opaque-session-token")).rejects.toMatchObject({
        kind,
        message: "Account check failed.",
      });
    },
  );

  it.each([
    JSON.stringify({ error: "unexpected", detail: "PRIVATE-CANARY" }),
    "not-json PRIVATE-CANARY",
    "",
  ])("does not treat a noncanonical 401 body as confirmed denial", async (body) => {
    fetchMock.mockResolvedValue(new Response(body, { status: 401 }));
    await expect(getCurrentAccount("opaque-session-token")).rejects.toMatchObject({
      kind: "unavailable",
      message: "Account check failed.",
    });
  });

  it("treats malformed, unexpected and unreachable /v1/me bodies as unavailable", async () => {
    fetchMock.mockResolvedValueOnce(new Response("not-json", { status: 200 }));
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ id: "unexpected-only" }), { status: 200 }),
    );
    fetchMock.mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          id: "account-id",
          email: "customer@example.test",
          email_verified: "true",
          subscriber_active: true,
          subscription_started_at: null,
          next_billing_at: null,
          lifetime: false,
          admin: false,
        }),
        { status: 200 },
      ),
    );
    fetchMock.mockRejectedValueOnce(new Error("PRIVATE-CANARY backend origin"));
    for (let index = 0; index < 4; index += 1) {
      await expect(getCurrentAccount("opaque-session-token")).rejects.toMatchObject({
        kind: "unavailable",
        message: "Account check failed.",
      });
    }
  });

  it("registers accounts through the trusted backend route", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ status: "accepted" }), { status: 202 }),
    );

    await expect(registerAccount("customer@example.test")).resolves.toEqual({
      ok: true,
      value: { status: "accepted" },
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/register", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({ email: "customer@example.test" }),
      cache: "no-store",
    });
  });

  it("verifies email tokens through the trusted backend route", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ status: "verified" }), { status: 200 }),
    );

    const password = "a-compliant-password";
    await expect(verifyEmail("a".repeat(64), password)).resolves.toEqual({
      ok: true,
      value: { status: "verified" },
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/verify", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({ token: "a".repeat(64), password }),
      cache: "no-store",
    });
  });

  it("resends verification through the trusted backend route", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ status: "accepted" }), { status: 202 }),
    );

    await expect(resendVerification("customer@example.test")).resolves.toEqual({
      ok: true,
      value: { status: "accepted" },
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/verification/resend", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({ email: "customer@example.test" }),
      cache: "no-store",
    });
  });

  it("requests a password reset through the trusted backend route", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ status: "accepted" }), { status: 202 }),
    );

    await expect(requestPasswordReset("customer@example.test")).resolves.toEqual({
      ok: true,
      value: { status: "accepted" },
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/password/reset/request", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({ email: "customer@example.test" }),
      cache: "no-store",
    });
  });

  it("consumes a password reset through the trusted backend route", async () => {
    const response = { status: "reset" as const };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(response), { status: 200 }));

    await expect(resetPassword("a".repeat(64), "a compliant reset passphrase")).resolves.toEqual({
      ok: true,
      value: response,
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/password/reset", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({
        token: "a".repeat(64),
        password: "a compliant reset passphrase",
      }),
      cache: "no-store",
    });
  });

  it("classifies password reset request and consume failures by backend error kind", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "invalid_request" }), { status: 400 }),
    );
    await expect(requestPasswordReset("not-an-email")).resolves.toEqual({
      ok: false,
      kind: "invalid_request",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "invalid_token" }), { status: 400 }),
    );
    await expect(resetPassword("b".repeat(64), "a compliant reset passphrase")).resolves.toEqual({
      ok: false,
      kind: "invalid_token",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "rate_limited" }), { status: 429 }),
    );
    await expect(requestPasswordReset("customer@example.test")).resolves.toEqual({
      ok: false,
      kind: "rate_limited",
    });
  });

  it("logs in through the trusted backend route and returns the pinned shape", async () => {
    const response = {
      token: "opaque-session-token",
      expires_at: "2026-08-23T05:32:00Z",
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(response), { status: 200 }));

    await expect(loginAccount("customer@example.test", "a-compliant-password")).resolves.toEqual({
      ok: true,
      value: response,
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/login", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      body: JSON.stringify({ email: "customer@example.test", password: "a-compliant-password" }),
      cache: "no-store",
    });
  });

  it("classifies login credential failures without exposing backend details", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "invalid_credentials" }), { status: 401 }),
    );

    await expect(loginAccount("customer@example.test", "wrong-password")).resolves.toEqual({
      ok: false,
      kind: "invalid_credentials",
    });
  });

  it("classifies login structural failures and rate limits", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "invalid_request" }), { status: 400 }),
    );
    await expect(loginAccount("customer@example.test", "password")).resolves.toEqual({
      ok: false,
      kind: "invalid_request",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "not exposed" }), { status: 429 }),
    );
    await expect(loginAccount("customer@example.test", "password")).resolves.toEqual({
      ok: false,
      kind: "rate_limited",
    });
  });

  it("collapses other login 401 responses to unavailable", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "unauthorized" }), { status: 401 }),
    );

    await expect(loginAccount("customer@example.test", "password")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("logs out with the session header and no JSON body", async () => {
    fetchMock.mockResolvedValue(new Response(null, { status: 204 }));

    await expect(logoutSession("opaque-session-token")).resolves.toEqual({
      ok: true,
      value: null,
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/logout", {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        "Content-Type": "application/json",
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      cache: "no-store",
    });
  });

  it("collapses every non-204 logout response to unavailable", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "unauthorized" }), { status: 401 }),
    );

    await expect(logoutSession("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("classifies a 400 invalid request from the backend", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "invalid_request" }), { status: 400 }),
    );

    await expect(registerAccount("not-an-email")).resolves.toEqual({
      ok: false,
      kind: "invalid_request",
    });
  });

  it("classifies a 400 invalid token from the backend", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "invalid_token" }), { status: 400 }),
    );

    await expect(verifyEmail("a".repeat(64), "a-compliant-password")).resolves.toEqual({
      ok: false,
      kind: "invalid_token",
    });
  });

  it("classifies rate limits before inspecting the response body", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ error: "backend detail" }), { status: 429 }),
    );

    await expect(resendVerification("customer@example.test")).resolves.toEqual({
      ok: false,
      kind: "rate_limited",
    });
  });

  it("collapses unknown 400 bodies and other HTTP failures to unavailable", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "other" }), { status: 400 }),
    );
    await expect(registerAccount("customer@example.test")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "sensitive backend detail" }), { status: 500 }),
    );
    await expect(resendVerification("customer@example.test")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 400 }));
    await expect(verifyEmail("a".repeat(64), "a-compliant-password")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("returns unavailable instead of throwing for missing environment", async () => {
    vi.stubEnv("ARGUS_BACKEND_URL", "");

    await expect(registerAccount("customer@example.test")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("returns unavailable instead of throwing when fetch rejects", async () => {
    fetchMock.mockRejectedValue(new Error("network failure with secret details"));

    await expect(verifyEmail("a".repeat(64), "a-compliant-password")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });
});

describe("server finance client", () => {
  function postNoBodyInit() {
    return {
      method: "POST",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      cache: "no-store",
    };
  }

  const account = {
    id: "00000000-0000-0000-0000-0000000000aa",
    display_name: "Cheque",
    institution: "FNB",
    currency: "ZAR",
    is_archived: false,
    transaction_count: 0,
    created_at: "2026-01-01T00:00:00.0000000Z",
    updated_at: "2026-01-01T00:00:00.0000000Z",
  };

  const category = {
    id: "00000000-0000-0000-0000-0000000000bb",
    display_name: "Groceries",
    kind: "Expense",
    is_system: false,
    is_default: true,
    is_archived: false,
    transaction_count: 0,
    created_at: "2026-01-01T00:00:00.0000000Z",
    updated_at: "2026-01-01T00:00:00.0000000Z",
  };

  const tag = {
    id: "00000000-0000-0000-0000-0000000000cc",
    display_name: "Woolworths",
    is_archived: false,
    transaction_count: 0,
    created_at: "2026-01-01T00:00:00.0000000Z",
    updated_at: "2026-01-01T00:00:00.0000000Z",
  };

  function getInit() {
    return {
      method: "GET",
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      },
      cache: "no-store",
    };
  }

  function writeInit(method: string, body: unknown) {
    const init: Record<string, unknown> = {
      method,
      headers: {
        [REQUEST_ID_HEADER]: expect.any(String),
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
        "Content-Type": "application/json",
      },
      cache: "no-store",
    };
    if (body !== undefined) {
      init.body = JSON.stringify(body);
    }
    return init;
  }

  function impactWriteInit(method: string, body: unknown, impact: string) {
    const init = writeInit(method, body) as { headers: Record<string, unknown> };
    return { ...init, headers: { ...init.headers, [BUDGET_IMPACT_HEADER]: impact } };
  }

  function impactDeleteInit(impact: string) {
    const init = postNoBodyInit() as { headers: Record<string, unknown> };
    return {
      ...init,
      method: "DELETE",
      headers: { ...init.headers, [BUDGET_IMPACT_HEADER]: impact },
    };
  }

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

  it("lists financial accounts with the session headers and no body", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ accounts: [account] }), { status: 200 }),
    );

    await expect(listFinancialAccounts("opaque-session-token")).resolves.toEqual({
      ok: true,
      value: { accounts: [account] },
    });
    expect(fetchMock).toHaveBeenCalledWith("http://backend.test/v1/finance/accounts", getInit());
  });

  it("creates an account with an institution and omits it when absent", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(account), { status: 201 }));

    await createFinancialAccount("opaque-session-token", {
      display_name: "Cheque",
      institution: "FNB",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/accounts",
      writeInit("POST", { display_name: "Cheque", institution: "FNB" }),
    );

    await createFinancialAccount("opaque-session-token", { display_name: "Cheque" });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/accounts",
      writeInit("POST", { display_name: "Cheque" }),
    );
  });

  it("preserves institution on a rename-only update and clears it when null", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(account), { status: 200 }));

    await updateFinancialAccount("opaque-session-token", account.id, {
      display_name: "Main cheque",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/accounts/${account.id}`,
      writeInit("PATCH", { display_name: "Main cheque" }),
    );

    await updateFinancialAccount("opaque-session-token", account.id, {
      display_name: "Main cheque",
      institution: null,
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/accounts/${account.id}`,
      writeInit("PATCH", { display_name: "Main cheque", institution: null }),
    );
  });

  it("archives and restores accounts", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(account), { status: 200 }));

    await archiveFinancialAccount("opaque-session-token", account.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/accounts/${account.id}/archive`,
      postNoBodyInit(),
    );

    await restoreFinancialAccount("opaque-session-token", account.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/accounts/${account.id}/restore`,
      postNoBodyInit(),
    );
  });

  it("creates and updates categories with an explicit kind confirmation", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(category), { status: 201 }));

    await createCategory("opaque-session-token", {
      display_name: "Groceries",
      kind: "Expense",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/categories",
      writeInit("POST", { display_name: "Groceries", kind: "Expense" }),
    );

    await updateCategory("opaque-session-token", category.id, {
      display_name: "Groceries",
      kind: "Income",
      confirm_kind_change: true,
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}`,
      writeInit("PATCH", {
        display_name: "Groceries",
        kind: "Income",
        confirm_kind_change: true,
      }),
    );
  });

  it("lists, archives, restores, and deletes categories", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ categories: [category] }), { status: 200 }),
    );
    await listCategories("opaque-session-token");
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/categories",
      getInit(),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(category), { status: 200 }));
    await archiveCategory("opaque-session-token", category.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}/archive`,
      postNoBodyInit(),
    );

    await restoreCategory("opaque-session-token", category.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}/restore`,
      postNoBodyInit(),
    );

    fetchMock.mockResolvedValue(
      new Response(
        JSON.stringify({
          deleted: true,
          reassigned_transaction_count: 2,
          uncategorised_category_id: "00000000-0000-0000-0000-0000000000dd",
          removed_planned_amount: null,
        }),
        { status: 200 },
      ),
    );
    await expect(deleteCategory("opaque-session-token", category.id)).resolves.toEqual({
      ok: true,
      value: {
        deleted: true,
        reassigned_transaction_count: 2,
        uncategorised_category_id: "00000000-0000-0000-0000-0000000000dd",
        removed_planned_amount: null,
      },
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}`,
      {
        method: "DELETE",
        headers: {
          [REQUEST_ID_HEADER]: expect.any(String),
          [APPLICATION_SECRET_HEADER]: "application-secret",
          [SESSION_HEADER]: "opaque-session-token",
          [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
        },
        cache: "no-store",
      },
    );
  });

  it("lists, creates, updates, archives, restores, and deletes merchant tags", async () => {
    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ merchant_tags: [tag] }), { status: 200 }),
    );
    await listMerchantTags("opaque-session-token");
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/merchant-tags",
      getInit(),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(tag), { status: 201 }));
    await createMerchantTag("opaque-session-token", "Woolworths");
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/merchant-tags",
      writeInit("POST", { display_name: "Woolworths" }),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(tag), { status: 200 }));
    await updateMerchantTag("opaque-session-token", tag.id, "Woolworths");
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/merchant-tags/${tag.id}`,
      writeInit("PATCH", { display_name: "Woolworths" }),
    );

    await archiveMerchantTag("opaque-session-token", tag.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/merchant-tags/${tag.id}/archive`,
      postNoBodyInit(),
    );

    await restoreMerchantTag("opaque-session-token", tag.id);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/merchant-tags/${tag.id}/restore`,
      postNoBodyInit(),
    );

    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ deleted: true, unassigned_transaction_count: 3 }), {
        status: 200,
      }),
    );
    await expect(deleteMerchantTag("opaque-session-token", tag.id)).resolves.toEqual({
      ok: true,
      value: { deleted: true, unassigned_transaction_count: 3 },
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/merchant-tags/${tag.id}`,
      {
        method: "DELETE",
        headers: {
          [REQUEST_ID_HEADER]: expect.any(String),
          [APPLICATION_SECRET_HEADER]: "application-secret",
          [SESSION_HEADER]: "opaque-session-token",
          [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
        },
        cache: "no-store",
      },
    );
  });

  it("classifies finance failures by backend error kind", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "duplicate_name" }), { status: 409 }),
    );
    await expect(createMerchantTag("opaque-session-token", "Woolworths")).resolves.toEqual({
      ok: false,
      kind: "duplicate_name",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "system_category_immutable" }), { status: 400 }),
    );
    await expect(
      createCategory("opaque-session-token", { display_name: "X", kind: "Expense" }),
    ).resolves.toEqual({ ok: false, kind: "system_category_immutable" });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "kind_change_confirmation_required" }), {
        status: 400,
      }),
    );
    await expect(
      updateCategory("opaque-session-token", category.id, {
        display_name: "Groceries",
        kind: "Income",
      }),
    ).resolves.toEqual({ ok: false, kind: "kind_change_confirmation_required" });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "invalid_request" }), { status: 400 }),
    );
    await expect(
      createCategory("opaque-session-token", { display_name: "", kind: "Expense" }),
    ).resolves.toEqual({ ok: false, kind: "invalid_request" });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "not_found" }), { status: 404 }),
    );
    await expect(deleteCategory("opaque-session-token", category.id)).resolves.toEqual({
      ok: false,
      kind: "not_found",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "rate_limited" }), { status: 429 }),
    );
    await expect(listFinancialAccounts("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "rate_limited",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "unauthorized" }), { status: 401 }),
    );
    await expect(listFinancialAccounts("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "unauthorized",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "sensitive backend detail" }), { status: 500 }),
    );
    await expect(listCategories("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("reads the category plan impact and sends the removal confirmation header", async () => {
    const impact = {
      category,
      planned_amount: "5000.00",
      confirmation: `${category.id}:1`,
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(impact), { status: 200 }));
    await expect(getCategoryBudgetImpact("opaque-session-token", category.id)).resolves.toEqual({
      ok: true,
      value: impact,
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}/budget-impact`,
      getInit(),
    );

    fetchMock.mockResolvedValue(
      new Response(JSON.stringify({ ...category, removed_planned_amount: "5000.00" }), {
        status: 200,
      }),
    );
    await updateCategory(
      "opaque-session-token",
      category.id,
      { display_name: "Groceries", kind: "Income", confirm_kind_change: true },
      impact.confirmation,
    );
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}`,
      impactWriteInit(
        "PATCH",
        {
          display_name: "Groceries",
          kind: "Income",
          confirm_kind_change: true,
        },
        impact.confirmation,
      ),
    );

    fetchMock.mockResolvedValue(
      new Response(
        JSON.stringify({
          deleted: true,
          reassigned_transaction_count: 0,
          uncategorised_category_id: "00000000-0000-0000-0000-0000000000dd",
          removed_planned_amount: null,
        }),
        { status: 200 },
      ),
    );
    await deleteCategory("opaque-session-token", category.id, impact.confirmation);
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/categories/${category.id}`,
      impactDeleteInit(impact.confirmation),
    );
  });

  it("classifies budget conflict and size failures", async () => {
    const failures: Array<[number, string, string]> = [
      [409, "budget_version_conflict", "budget_version_conflict"],
      [409, "budget_category_ineligible", "budget_category_ineligible"],
      [409, "budget_impact_confirmation_required", "budget_impact_confirmation_required"],
      [409, "budget_impact_changed", "budget_impact_changed"],
      [409, "budget_busy", "budget_busy"],
      [413, "request_too_large", "request_too_large"],
    ];

    for (const [status, error, kind] of failures) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ error }), { status }));
      await expect(
        updateCategory("opaque-session-token", category.id, {
          display_name: "Groceries",
          kind: "Income",
        }),
      ).resolves.toEqual({ ok: false, kind });
    }
  });

  it("treats malformed, lost and failed impact responses as unavailable", async () => {
    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 200 }));
    await expect(getCategoryBudgetImpact("opaque-session-token", category.id)).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockRejectedValueOnce(new Error("lost response"));
    await expect(getCategoryBudgetImpact("opaque-session-token", category.id)).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "sensitive backend detail" }), { status: 500 }),
    );
    await expect(
      updateCategory("opaque-session-token", category.id, {
        display_name: "Groceries",
        kind: "Income",
      }),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ id: category.id }), { status: 200 }),
    );
    await expect(
      updateCategory("opaque-session-token", category.id, {
        display_name: "Groceries",
        kind: "Income",
      }),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });

    fetchMock.mockRejectedValueOnce(new Error("lost write response"));
    await expect(deleteCategory("opaque-session-token", category.id)).resolves.toEqual({
      ok: false,
      kind: "unknown_outcome",
    });
  });

  it("returns unavailable without fetching when the session token is empty", async () => {
    await expect(listFinancialAccounts("")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  const groupSnapshot = {
    revision: "3",
    groups: [
      { id: "00000000-0000-0000-0000-0000000000e1", display_name: "Transport" },
      { id: "00000000-0000-0000-0000-0000000000e2", display_name: "Essentials" },
    ],
    categories: [
      {
        id: "00000000-0000-0000-0000-0000000000e3",
        display_name: "Fuel",
        is_archived: false,
        group_id: "00000000-0000-0000-0000-0000000000e1",
      },
      {
        id: "00000000-0000-0000-0000-0000000000e4",
        display_name: "Groceries",
        is_archived: true,
        group_id: null,
      },
    ],
    suggested_groups: [
      {
        display_name: "Transport",
        already_exists: true,
        categories: ["Fuel", "Public transport and rides"],
      },
      {
        display_name: "Health",
        already_exists: false,
        categories: ["Medical aid", "Medical insurance", "Medical expenses"],
      },
    ],
  };

  it("lists and mutates expense groups with the presented revision", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(groupSnapshot), { status: 200 }));

    await expect(listCategoryGroups("opaque-session-token")).resolves.toEqual({
      ok: true,
      value: groupSnapshot,
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/category-groups",
      getInit(),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(groupSnapshot), { status: 201 }));
    await createCategoryGroup("opaque-session-token", {
      display_name: "Transport",
      expected_revision: "3",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/category-groups",
      writeInit("POST", { display_name: "Transport", expected_revision: "3" }),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(groupSnapshot), { status: 200 }));
    await renameCategoryGroup("opaque-session-token", groupSnapshot.groups[0].id, {
      display_name: "Travel",
      expected_revision: "3",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/category-groups/${groupSnapshot.groups[0].id}`,
      writeInit("PATCH", { display_name: "Travel", expected_revision: "3" }),
    );

    await setCategoryGroupMembership("opaque-session-token", groupSnapshot.categories[0].id, {
      group_id: null,
      expected_revision: "3",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/category-groups/memberships/${groupSnapshot.categories[0].id}`,
      writeInit("PATCH", { group_id: null, expected_revision: "3" }),
    );

    await deleteCategoryGroup("opaque-session-token", groupSnapshot.groups[0].id, "3");
    expect(fetchMock).toHaveBeenLastCalledWith(
      `http://backend.test/v1/finance/category-groups/${groupSnapshot.groups[0].id}`,
      writeInit("DELETE", { expected_revision: "3" }),
    );

    fetchMock.mockResolvedValue(new Response(JSON.stringify(groupSnapshot), { status: 200 }));
    await applySuggestedCategoryGroup("opaque-session-token", {
      display_name: "Health",
      expected_revision: "3",
    });
    expect(fetchMock).toHaveBeenLastCalledWith(
      "http://backend.test/v1/finance/category-groups/suggested",
      writeInit("POST", { display_name: "Health", expected_revision: "3" }),
    );
  });

  it("refuses an unusable group snapshot instead of reporting success", async () => {
    const orphaned = {
      ...groupSnapshot,
      categories: [{ ...groupSnapshot.categories[0], group_id: groupSnapshot.groups[1].id + "f" }],
    };
    const duplicate = {
      ...groupSnapshot,
      groups: [
        groupSnapshot.groups[0],
        { ...groupSnapshot.groups[1], id: groupSnapshot.groups[0].id },
      ],
    };

    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(orphaned), { status: 200 }));
    await expect(listCategoryGroups("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(duplicate), { status: 200 }));
    await expect(
      createCategoryGroup("opaque-session-token", {
        display_name: "Transport",
        expected_revision: "3",
      }),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });

    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 200 }));
    await expect(
      deleteCategoryGroup("opaque-session-token", groupSnapshot.groups[0].id, "3"),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });
  });

  it("accepts server-normalized Unicode names without reinterpreting them", async () => {
    const unicodeSnapshot = {
      revision: "1",
      groups: [{ id: "00000000-0000-0000-0000-0000000000e1", display_name: "\uFEFF" }],
      categories: [
        {
          id: "00000000-0000-0000-0000-0000000000e3",
          display_name: "Fuel",
          is_archived: false,
          group_id: "00000000-0000-0000-0000-0000000000e1",
        },
      ],
      suggested_groups: [],
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(unicodeSnapshot), { status: 200 }));

    await expect(listCategoryGroups("opaque-session-token")).resolves.toEqual({
      ok: true,
      value: unicodeSnapshot,
    });
  });

  it("rejects a revision above the backend signed 64-bit bound", async () => {
    const oversized = { ...groupSnapshot, revision: "9223372036854775808" };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(oversized), { status: 200 }));

    await expect(listCategoryGroups("opaque-session-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValue(new Response(JSON.stringify(oversized), { status: 200 }));
    await expect(
      createCategoryGroup("opaque-session-token", {
        display_name: "Transport",
        expected_revision: "3",
      }),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });
  });

  it("classifies distinct group conflicts and transport failures", async () => {
    const failures: Array<[number, string, string]> = [
      [409, "category_group_version_conflict", "category_group_version_conflict"],
      [409, "duplicate_group_name", "duplicate_group_name"],
      [409, "category_group_category_ineligible", "category_group_category_ineligible"],
      [409, "category_group_busy", "category_group_busy"],
      [404, "not_found", "not_found"],
      [400, "invalid_request", "invalid_request"],
    ];

    for (const [status, error, kind] of failures) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ error }), { status }));
      await expect(
        renameCategoryGroup("opaque-session-token", groupSnapshot.groups[0].id, {
          display_name: "Travel",
          expected_revision: "3",
        }),
      ).resolves.toEqual({ ok: false, kind });
    }

    fetchMock.mockRejectedValueOnce(new Error("lost response"));
    await expect(
      setCategoryGroupMembership("opaque-session-token", groupSnapshot.categories[0].id, {
        group_id: null,
        expected_revision: "3",
      }),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });
  });
});

describe("server import client", () => {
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

  const review = {
    summary: {
      id: "00000000-0000-0000-0000-000000000001",
      financial_account_id: "00000000-0000-0000-0000-000000000002",
      source_kind: "fnb_csv",
      start_date: "2024-01-01",
      end_date: "2024-01-31",
      version: 1,
      status: "Prepared",
      expires_at: "2030-01-02T00:00:00.0000000Z",
      total_rows: 2,
      imported_count: 2,
      suppressed_count: 0,
      skipped_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      statement_override: false,
      statement_override_count: 0,
      summary_hash: "hash",
    },
    page: { rows: [], total: 0, page: 1, page_size: 100 },
  };

  it("uploads inspect multipart with trust headers and no JSON content type", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          detected_source_kind: "fnb_csv",
          limits: {
            max_file_bytes: 1,
            max_data_rows: 1,
            max_pdf_pages: 1,
            max_description_scalars: 1,
          },
          proposed_start_date: null,
          proposed_end_date: null,
          mapping: {},
          required_confirmations: [],
          warnings: [],
          preview: [],
          preview_truncated: false,
          can_prepare: true,
        }),
        { status: 200 },
      ),
    );

    await expect(
      inspectImportFile("opaque-session-token", new Uint8Array([1, 2, 3]), {
        financial_account_id: "account",
        source_kind: "fnb",
      }),
    ).resolves.toEqual(expect.objectContaining({ ok: true }));

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/inspect");
    expect(init?.method).toBe("POST");
    expect(init?.headers).toEqual(
      expect.objectContaining({
        [APPLICATION_SECRET_HEADER]: "application-secret",
        [SESSION_HEADER]: "opaque-session-token",
        [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
      }),
    );
    expect((init?.headers as Record<string, string>)["Content-Type"]).toBeUndefined();
    expect(init?.body).toBeInstanceOf(FormData);
    const form = init?.body as FormData;
    expect(JSON.parse(String(form.get("options")))).toEqual({
      financial_account_id: "account",
      source_kind: "fnb",
    });
    expect(form.get("file")).toBeInstanceOf(Blob);
  });

  it("queries a review with private description text in the body only", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(review), { status: 200 }));
    const query = {
      page: 1,
      page_size: 50,
      sort_direction: "asc" as const,
      description: "PrivateSpar_7731",
    };

    await expect(queryImportReview("opaque-session-token", "review-id", query)).resolves.toEqual({
      ok: true,
      value: review,
    });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/reviews/review-id/query");
    expect(String(url)).not.toContain("PrivateSpar");
    expect(init?.method).toBe("POST");
    expect(JSON.parse(String(init?.body))).toEqual(query);
  });

  it("prepares a review through the multipart route", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(review), { status: 201 }));

    await expect(
      prepareImportReview("opaque-session-token", new Uint8Array([1]), {
        financial_account_id: "account",
        source_kind: "fnb",
      }),
    ).resolves.toEqual({ ok: true, value: review });
    expect(fetchMock.mock.calls[0][0]).toBe("http://backend.test/v1/finance/imports/reviews");
  });

  it("classifies a deferred PDF upload as a specific error", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "pdf_import_deferred" }), { status: 400 }),
    );

    await expect(
      inspectImportFile("opaque-session-token", new Uint8Array([1]), {
        financial_account_id: "account",
        source_kind: "standard_bank_pdf",
      }),
    ).resolves.toEqual({ ok: false, kind: "pdf_import_deferred" });
  });

  it("returns statement repeat IDs from the commit error body", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          error: "statement_repeat",
          existing_import_ids: ["00000000-0000-0000-0000-000000000010"],
        }),
        { status: 409 },
      ),
    );

    await expect(commitImportReview("opaque-session-token", "review", 2, "hash")).resolves.toEqual({
      ok: false,
      kind: "statement_repeat",
      existingImportIds: ["00000000-0000-0000-0000-000000000010"],
    });
  });

  it("maps a replayed commit and sends the confirmation body", async () => {
    const statement = {
      id: "00000000-0000-0000-0000-000000000010",
      version: 1,
      total_rows: 2,
      imported_count: 2,
    };
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ replayed: true, statement }), { status: 200 }),
    );

    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: true,
      value: { replayed: true, statement },
    });
    expect(fetchMock.mock.calls[0][1]?.body).toBe(
      JSON.stringify({ expected_review_version: 3, confirmed_summary_hash: "hash" }),
    );
  });

  it("only proves review ownership from a matching well-formed 200 or a typed expiry", async () => {
    const reviewId = "00000000-0000-0000-0000-000000000001";
    const summary = {
      id: reviewId,
      financial_account_id: "00000000-0000-0000-0000-000000000002",
      source_kind: "fnb_csv",
      start_date: null,
      end_date: null,
      version: 1,
      status: "Prepared",
      expires_at: "2030-01-02T00:00:00.0000000Z",
      total_rows: 1,
      imported_count: 1,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      categorised_count: 0,
      statement_override: false,
      statement_override_count: 0,
      summary_hash: "a".repeat(64),
    };

    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ summary }), { status: 200 }));
    await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe("owned");

    for (const status of [201, 202, 206]) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ summary }), { status }));
      await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe(
        "ambiguous",
      );
    }

    for (const body of [
      null,
      { summary: { ...summary, id: "00000000-0000-0000-0000-000000000099" } },
    ]) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(body), { status: 200 }));
      await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe(
        "ambiguous",
      );
    }

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "review_expired" }), { status: 410 }),
    );
    await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe(
      "expired",
    );

    for (const [status, body] of [
      [410, "not-json"],
      [410, JSON.stringify({ error: "not_found" })],
      [500, JSON.stringify({ error: "review_expired" })],
      [404, JSON.stringify({ error: "not_found" })],
    ] as const) {
      fetchMock.mockResolvedValueOnce(new Response(body, { status }));
      await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe(
        "ambiguous",
      );
    }

    fetchMock.mockRejectedValueOnce(new Error("transport"));
    await expect(getImportReviewOwnership("opaque-session-token", reviewId)).resolves.toBe(
      "ambiguous",
    );
  });

  it("requires a well-formed commit receipt before treating a commit as successful", async () => {
    const cases: unknown[] = [
      "not json",
      { replayed: false },
      { replayed: false, statement: {} },
      {
        replayed: false,
        statement: { id: "not-a-uuid", version: 1, total_rows: 1, imported_count: 1 },
      },
      { replayed: true, statement: { id: "00000000-0000-0000-0000-000000000010" } },
    ];

    for (const body of cases) {
      fetchMock.mockResolvedValueOnce(
        new Response(typeof body === "string" ? body : JSON.stringify(body), { status: 201 }),
      );
      await expect(
        commitImportReview("opaque-session-token", "review", 3, "hash"),
      ).resolves.toEqual({ ok: false, kind: "unavailable" });
    }
  });

  it("only treats a body-confirmed commit result as a definitive outcome", async () => {
    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 410 }));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 404 }));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "review_expired" }), { status: 410 }),
    );
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "review_expired",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "import_deleted" }), { status: 410 }),
    );
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "import_deleted",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "not_found" }), { status: 404 }),
    );
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "not_found",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "idempotency_conflict" }), { status: 409 }),
    );
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "idempotency_conflict",
    });

    fetchMock.mockResolvedValueOnce(new Response("throttled", { status: 429 }));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    // A known error word with the wrong status is not an authoritative result.
    for (const [status, error] of [
      [500, "not_found"],
      [404, "import_deleted"],
      [410, "not_found"],
      [409, "review_expired"],
    ] as const) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify({ error }), { status }));
      await expect(
        commitImportReview("opaque-session-token", "review", 3, "hash"),
      ).resolves.toEqual({ ok: false, kind: "unavailable" });
    }
  });

  it("marks a backend 401 as an access interruption", async () => {
    fetchMock.mockResolvedValueOnce(new Response("unauthorized", { status: 401 }));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
      authRequired: true,
    });

    fetchMock.mockResolvedValueOnce(new Response("unauthorized", { status: 401 }));
    await expect(patchImportReview("opaque-session-token", "review", 3, [])).resolves.toEqual({
      ok: false,
      kind: "unavailable",
      authRequired: true,
    });
  });

  it("requires a well-formed review summary from a category patch", async () => {
    const summary = {
      id: "00000000-0000-0000-0000-000000000001",
      financial_account_id: "00000000-0000-0000-0000-000000000002",
      source_kind: "fnb_csv",
      start_date: "2024-01-01",
      end_date: "2024-01-31",
      version: 2,
      status: "Prepared",
      expires_at: "2030-01-02T00:00:00.0000000Z",
      total_rows: 2,
      imported_count: 2,
      suppressed_count: 0,
      skipped_count: 0,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      possible_duplicate_count: 0,
      exact_override_count: 0,
      categorised_count: 0,
      statement_override: false,
      statement_override_count: 0,
      summary_hash: "a".repeat(64),
    };
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(summary), { status: 200 }));
    await expect(
      patchImportReview("opaque-session-token", "review", 1, [
        { row_id: "00000000-0000-0000-0000-000000000003", selected_category_id: null },
      ]),
    ).resolves.toEqual({ ok: true, value: summary });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ ...summary, summary_hash: "not-a-hash", version: "2" }), {
        status: 200,
      }),
    );
    await expect(patchImportReview("opaque-session-token", "review", 1, [])).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    for (const missing of ["invalid_unskipped_count", "within_file_pending_count"] as const) {
      const incomplete: Record<string, unknown> = { ...summary };
      delete incomplete[missing];
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(incomplete), { status: 200 }));
      await expect(patchImportReview("opaque-session-token", "review", 1, [])).resolves.toEqual({
        ok: false,
        kind: "unavailable",
      });
    }
  });

  it("treats a malformed commit success body and a lost reply as unavailable", async () => {
    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 200 }));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockRejectedValueOnce(new Error("socket closed after the request was sent"));
    await expect(commitImportReview("opaque-session-token", "review", 3, "hash")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("lists history with account, state, cursor, and limit query values", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ items: [], next_cursor: null }), { status: 200 }),
    );

    await listImportHistory("opaque-session-token", {
      accountId: "account",
      state: "hidden",
      cursor: "next",
      limit: 25,
    });
    expect(fetchMock.mock.calls[0][0]).toBe(
      "http://backend.test/v1/finance/imports?account_id=account&state=hidden&cursor=next&limit=25",
    );
  });

  it("sends DELETE with the confirmation JSON body", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ deleted: true, deleted_transaction_count: 4 }), {
        status: 200,
      }),
    );

    await expect(deleteImportStatement("opaque-session-token", "statement", 2, 4)).resolves.toEqual(
      {
        ok: true,
        value: { deleted: true, deleted_transaction_count: 4 },
      },
    );
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/statement");
    expect(init?.method).toBe("DELETE");
    expect(init?.body).toBe(
      JSON.stringify({
        expected_version: 2,
        expected_transaction_count: 4,
        confirm: true,
      }),
    );
  });

  it("returns unavailable without fetching when the session token is empty", async () => {
    await expect(listOpenImportReviews("")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("posts pending-only queries and never places filter text in the URL", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(review), { status: 200 }));
    const query = { page: 1, page_size: 50, pending_only: true };
    await expect(queryImportReview("opaque-session-token", "review-id", query)).resolves.toEqual({
      ok: true,
      value: review,
    });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/reviews/review-id/query");
    expect(init?.method).toBe("POST");
    expect(JSON.parse(String(init?.body))).toEqual(query);
  });

  it("uploads correction support identity only in the prepare options body", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(review), { status: 201 }));
    await expect(
      prepareImportReview("opaque-session-token", new Uint8Array([1]), {
        financial_account_id: "account",
        source_kind: "standard_bank_pdf",
        correction: { id: "support-id", version: 4 },
      }),
    ).resolves.toEqual({ ok: true, value: review });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/reviews");
    const form = init?.body as FormData;
    expect(JSON.parse(String(form.get("options")))).toMatchObject({
      financial_account_id: "account",
      source_kind: "standard_bank_pdf",
      correction: { id: "support-id", version: 4 },
    });
  });

  it("queries a bounded candidate page and validates its version, count and fields", async () => {
    const rowId = "00000000-0000-0000-0000-000000000003";
    const candidate = {
      row_id: rowId,
      version: 2,
      page: 2,
      total: 6,
      items: [
        {
          id: "00000000-0000-0000-0000-000000000004",
          statement_id: "00000000-0000-0000-0000-000000000005",
          source: "standard_bank_pdf",
          filename: "later.pdf",
          start_date: "2026-03-01",
          end_date: "2026-04-30",
          row: 6,
          page: 2,
          date: "2026-03-31",
          amount: "-39.00",
          description: "SensitiveCandidate_7742",
          missing_primary: true,
          hidden: false,
          occupied: false,
          reason: "incoming_date_clue",
        },
      ],
    };
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(candidate), { status: 200 }));
    await expect(
      queryImportCandidates("opaque-session-token", "review-id", rowId, 2, 2),
    ).resolves.toEqual({ ok: true, value: candidate });
    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/imports/reviews/review-id/query");
    expect(init?.method).toBe("POST");
    expect(JSON.parse(String(init?.body))).toEqual({
      candidate_row_id: rowId,
      expected_review_version: 2,
      page: 2,
    });
    expect(String(url)).not.toContain("SensitiveCandidate_7742");

    for (const malformed of [
      { ...candidate, version: 3 },
      { ...candidate, page: 1 },
      { ...candidate, total: 5 },
      { ...candidate, items: [] },
      { ...candidate, items: [{ ...candidate.items[0], reason: "raw_code" }] },
      { ...candidate, items: [{ ...candidate.items[0], occupied: "yes" }] },
    ]) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(malformed), { status: 200 }));
      await expect(
        queryImportCandidates("opaque-session-token", "review-id", rowId, 2, 2),
      ).resolves.toEqual({ ok: false, kind: "unavailable" });
    }

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "version_conflict" }), { status: 409 }),
    );
    await expect(
      queryImportCandidates("opaque-session-token", "review-id", rowId, 1, 1),
    ).resolves.toEqual({ ok: false, kind: "version_conflict" });
  });

  it("requests separately paged statement evidence and validates reconciliation counts", async () => {
    const statement = {
      statement: {
        id: "statement-id",
        financial_account_id: "financial-account-id",
        source_type: "standard_bank_pdf",
        statement_label: "Statement",
        source_filename: "later.pdf",
        start_date: "2026-03-01",
        end_date: "2026-04-30",
        total_rows: 1,
        imported_count: 0,
        suppressed_count: 1,
        skipped_count: 0,
        possible_duplicate_count: 0,
        exact_override_count: 0,
        statement_override_count: 0,
        is_hidden: false,
        version: 2,
        live_hidden_count: 0,
        created_at: "2026-05-01T00:00:00Z",
        updated_at: "2026-05-01T00:00:00Z",
        reconciliation: {
          candidates: 1,
          singles: 1,
          ambiguous: 0,
          pairs: 1,
          pending: 0,
          exact: 0,
          confirmed: 1,
        },
        active_decisions: 1,
      },
      rows: [],
      page: 1,
      page_size: 200,
      expected_transaction_count: 0,
      evidence_page: 2,
      evidence: [],
    };
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(statement), { status: 200 }));
    await expect(
      getImportStatement("opaque-session-token", "statement-id", 2, 200, 3),
    ).resolves.toEqual({ ok: true, value: statement });
    expect(fetchMock.mock.calls[0][0]).toBe(
      "http://backend.test/v1/finance/imports/statement-id?page=2&page_size=200&evidence_page=3",
    );

    const completeSummary = {
      ...review.summary,
      invalid_unskipped_count: 0,
      within_file_pending_count: 0,
      categorised_count: 0,
      summary_hash: "a".repeat(64),
      reconciliation: {
        candidates: 1,
        singles: 1,
        ambiguous: 0,
        pairs: 1,
        pending: 0,
        exact: 0,
        confirmed: 1,
      },
    };
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ ...completeSummary, reconciliation: { candidates: -1 } }), {
        status: 200,
      }),
    );
    await expect(
      patchImportReview("opaque-session-token", "review", 1, [
        { row_id: "row-id", reconciliation_action: "match", match_target: "target" },
      ]),
    ).resolves.toEqual({ ok: false, kind: "unavailable" });

    fetchMock.mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          ...completeSummary,
          reconciliation: { ...completeSummary.reconciliation, confirmed: 1 },
          needs_refresh: false,
        }),
        { status: 200 },
      ),
    );
    await expect(
      patchImportReview("opaque-session-token", "review", 1, [
        { row_id: "row-id", reconciliation_action: "match", match_target: "target" },
      ]),
    ).resolves.toMatchObject({ ok: true, value: { needs_refresh: false } });
  });
});

describe("server transaction client", () => {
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

  const page = {
    transactions: [],
    inventory_count: 0,
    matching_visible_count: 0,
    matching_hidden_count: 0,
    matching_total: 0,
    filtered_total: 0,
    page: 1,
    page_size: 25,
    sort_by: "date",
    sort_direction: "desc",
    transaction_health: { total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 },
  };

  it("queries through a body-only POST with the trusted headers", async () => {
    fetchMock.mockResolvedValue(new Response(JSON.stringify(page), { status: 200 }));

    await expect(
      queryTransactions("opaque-session-token", {
        filters: { search: "private merchant", visibility: "hidden" },
        page: 2,
        page_size: 50,
        sort_by: "amount",
        sort_direction: "asc",
      }),
    ).resolves.toEqual({ ok: true, value: page });

    const [url, init] = fetchMock.mock.calls[0];
    expect(url).toBe("http://backend.test/v1/finance/transactions/query");
    expect(init?.method).toBe("POST");
    expect(init?.headers).toEqual({
      [REQUEST_ID_HEADER]: expect.any(String),
      "Content-Type": "application/json",
      [APPLICATION_SECRET_HEADER]: "application-secret",
      [SESSION_HEADER]: "opaque-session-token",
      [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
    });
    expect(init?.body).toBe(
      JSON.stringify({
        filters: { search: "private merchant", visibility: "hidden" },
        page: 2,
        page_size: 50,
        sort_by: "amount",
        sort_direction: "asc",
      }),
    );
    expect(init?.cache).toBe("no-store");
  });

  it("loads one owned transaction detail by encoded id", async () => {
    const detail = {
      transaction: { id: "transaction-id" },
      suggested_tags: [],
      has_more_suggestions: false,
      source_page: null,
      source_row_number: 4,
    };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(detail), { status: 200 }));

    await expect(getTransaction("opaque-session-token", "transaction/id")).resolves.toEqual({
      ok: true,
      value: detail,
    });
    expect(fetchMock.mock.calls[0][0]).toBe(
      "http://backend.test/v1/finance/transactions/transaction%2Fid",
    );
  });

  it("reads all-visible transaction health and rejects malformed bodies", async () => {
    const health = { total: 6, attention: 2, unconfirmed: 1, uncategorised: 2 };
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(health), { status: 200 }));

    await expect(getTransactionHealth("opaque-session-token")).resolves.toEqual({
      ok: true,
      value: health,
    });
    expect(fetchMock.mock.calls[0][0]).toBe("http://backend.test/v1/finance/transactions/health");
    expect(fetchMock.mock.calls[0][1]).toMatchObject({ method: "GET", cache: "no-store" });

    for (const body of [
      { total: 1 },
      { total: 1, attention: 2, unconfirmed: 0, uncategorised: 0 },
      "not-an-object",
    ]) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(body), { status: 200 }));
      await expect(getTransactionHealth("opaque-session-token")).resolves.toEqual({
        ok: false,
        kind: "unavailable",
      });
    }
  });

  it("patches with expected version and exact action fields", async () => {
    const result = { transaction: {}, selected_count: 1, changed_count: 1, unchanged_count: 0 };
    fetchMock.mockResolvedValue(new Response(JSON.stringify(result), { status: 200 }));

    await expect(
      patchTransaction("opaque-session-token", "transaction-id", {
        expected_version: 3,
        changes: { category_id: "category-id", add_tag_ids: ["tag-a"], remove_tag_ids: ["tag-b"] },
      }),
    ).resolves.toEqual({ ok: true, value: result });
    expect(fetchMock.mock.calls[0][1]?.method).toBe("PATCH");
    expect(fetchMock.mock.calls[0][1]?.body).toBe(
      JSON.stringify({
        expected_version: 3,
        changes: { category_id: "category-id", add_tag_ids: ["tag-a"], remove_tag_ids: ["tag-b"] },
      }),
    );
  });

  it("prepares, applies, and abandons operations", async () => {
    const operation = {
      operation_id: "operation-id",
      status: "Prepared",
      selection_mode: "all_matching",
      captured_at: "2026-01-01T00:00:00Z",
      expires_at: "2026-01-01T00:15:00Z",
      selected_count: 2,
      changed_count: 1,
      unchanged_count: 1,
      confirmation_hash: "hash",
      applied_at: null,
      terminal_at: null,
      action: null,
    };
    fetchMock
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ operation, created: true }), { status: 201 }),
      )
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            operation_id: "operation-id",
            status: "Applied",
            selected_count: 2,
            changed_count: 1,
            unchanged_count: 1,
            applied_at: "2026-01-01T00:01:00Z",
            replayed: false,
          }),
          { status: 200 },
        ),
      )
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ ...operation, status: "Abandoned" }), { status: 200 }),
      );

    await prepareTransactionOperation("opaque-session-token", {
      operation_id: "operation-id",
      selection: { mode: "all_matching", filters: { category_id: "category-id" } },
      changes: { is_hidden_by_user: true },
    });
    expect(fetchMock.mock.calls[0][0]).toBe(
      "http://backend.test/v1/finance/transactions/operations/prepare",
    );

    await applyTransactionOperation("opaque-session-token", "operation-id", "hash", 2);
    expect(fetchMock.mock.calls[1][0]).toBe(
      "http://backend.test/v1/finance/transactions/operations/operation-id/apply",
    );
    expect(fetchMock.mock.calls[1][1]?.body).toBe(
      JSON.stringify({
        confirmation_hash: "hash",
        expected_selected_count: 2,
        confirm: true,
      }),
    );

    await abandonTransactionOperation("opaque-session-token", "operation-id");
    expect(fetchMock.mock.calls[2][0]).toBe(
      "http://backend.test/v1/finance/transactions/operations/operation-id/abandon",
    );
    expect(fetchMock.mock.calls[2][1]?.body).toBe("{}");
  });

  it("maps fixed error codes without leaking bodies", async () => {
    const cases: [number, unknown, string][] = [
      [401, { error: "unauthorized" }, "unauthorized"],
      [404, { error: "not_found" }, "not_found"],
      [409, { error: "version_conflict" }, "version_conflict"],
      [409, { error: "selection_stale" }, "selection_stale"],
      [409, { error: "classification_changed" }, "classification_changed"],
      [409, { error: "parent_hidden" }, "parent_hidden"],
      [409, { error: "idempotency_conflict" }, "idempotency_conflict"],
      [409, { error: "operation_busy" }, "operation_busy"],
      [410, { error: "operation_expired" }, "operation_expired"],
      [410, { error: "operation_abandoned" }, "operation_abandoned"],
      [413, { error: "request_too_large" }, "request_too_large"],
      [429, { error: "operation_quota" }, "rate_limited"],
      [400, { error: "unknown_error" }, "unavailable"],
      [400, { something: "else" }, "unavailable"],
    ];

    for (const [status, body, kind] of cases) {
      fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(body), { status }));
      await expect(queryTransactions("opaque-session-token", {})).resolves.toEqual({
        ok: false,
        kind,
      });
    }
  });

  it("maps 410 and empty session tokens safely", async () => {
    fetchMock.mockResolvedValueOnce(new Response("not json", { status: 410 }));
    await expect(getTransactionOperation("opaque-session-token", "operation-id")).resolves.toEqual({
      ok: false,
      kind: "operation_expired",
    });

    fetchMock.mockRejectedValueOnce(new Error("network failure with secret details"));
    await expect(getTransaction("opaque-session-token", "transaction-id")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    await expect(queryTransactions("", {})).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it("treats only a confirmed unauthorized body as a report session expiry", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "upstream_gateway" }), { status: 401 }),
    );
    await expect(queryReport("backend-token", { view: "overview" })).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "unauthorized" }), { status: 401 }),
    );
    await expect(queryReport("backend-token", { view: "overview" })).resolves.toEqual({
      ok: false,
      kind: "unauthorized",
    });
  });
});

describe("server budget client", () => {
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

  const plan = {
    currency: "ZAR",
    revision: "4",
    suggestion_covered_months: "12",
    categories: [
      {
        category_id: "22222222-2222-4222-8222-222222222222",
        display_name: "Groceries",
        is_archived: false,
        planned_amount: "5000.00",
        suggested_amount: null,
      },
    ],
  };
  const flow = { count: "0", money_out: "0.00", money_in: "0.00", net_spending: "0.00" };
  const report = {
    status: "ready",
    plan,
    as_of: "2026-11-20T10:00:00Z",
    today: "2026-11-20",
    time_zone: "Africa/Johannesburg",
    rejection_reason: null,
    comparison: {
      period: {
        mode: "calendar",
        preset: "month_to_date",
        matched_period_label: "Month to date",
        start_date: "2026-11-01",
        end_date: "2026-11-20",
        is_partial: true,
        is_open_salary_cycle: false,
        is_future: false,
        extends_beyond_today: false,
        cycle_start_id: null,
      },
      scope: "all_accounts",
      coverage: {
        total_days: 20,
        covered_days: 20,
        covered_percentage: "100.0",
        partial: false,
        gaps: {
          items: [],
          total: 0,
          page: 1,
          page_size: 25,
          has_more: false,
          next_page: null,
          gap_days: 0,
        },
      },
      imported_row_count: "3",
      visible_row_count: "3",
      included_row_count: "2",
      planned_rows: [],
      planned_total: { planned_amount: "5000.00", actual: flow, difference: "5000.00" },
      unplanned_expense_rows: [],
      unplanned_expense_total: { actual: flow, suggestions: flow },
      uncategorised: { recorded: flow, filter: null },
    },
  };

  it("reads the canonical plan and rejects a malformed snapshot", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(plan), { status: 200 }));

    await expect(getBudgetPlan("backend-token")).resolves.toEqual({ ok: true, value: plan });
    expect(fetchMock).toHaveBeenCalledWith(
      "http://backend.test/v1/finance/budgets",
      expect.objectContaining({
        method: "GET",
        cache: "no-store",
        headers: expect.objectContaining({
          [APPLICATION_SECRET_HEADER]: "application-secret",
          [SESSION_HEADER]: "backend-token",
          [FRONTEND_ORIGIN_HEADER]: "http://frontend.test",
          [REQUEST_ID_HEADER]: expect.any(String),
        }),
      }),
    );

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ ...plan, revision: "four" }), { status: 200 }),
    );
    await expect(getBudgetPlan("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("posts only the period and coverage page for the comparison", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(report), { status: 200 }));

    await expect(
      queryBudget("backend-token", {
        period: { mode: "custom", start_date: "2026-11-01", end_date: "2026-11-20" },
        coverage_page: 2,
      }),
    ).resolves.toEqual({ ok: true, value: report });

    const init = fetchMock.mock.calls[0][1] as RequestInit;
    expect(init.method).toBe("POST");
    expect(init.body).toBe(
      JSON.stringify({
        period: { mode: "custom", start_date: "2026-11-01", end_date: "2026-11-20" },
        coverage_page: 2,
      }),
    );
    expect(init.headers).toMatchObject({ "Content-Type": "application/json" });
  });

  it("rejects non-canonical counts and incomplete budget descriptors", async () => {
    const numericCounts = JSON.parse(JSON.stringify(report)) as typeof report;
    numericCounts.comparison!.imported_row_count = 3 as unknown as string;
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(numericCounts), { status: 200 }));
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const numericFlow = JSON.parse(JSON.stringify(report)) as typeof report;
    numericFlow.comparison!.planned_total.actual.count = 1 as unknown as string;
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(numericFlow), { status: 200 }));
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const narrowDescriptor = JSON.parse(JSON.stringify(report)) as {
      comparison: { uncategorised: { filter: unknown } };
    };
    narrowDescriptor.comparison.uncategorised.filter = {
      start_date: "2026-11-01",
      end_date: "2026-11-20",
      financial_account_id: null,
      category_id: "00000000-0000-4000-8000-0000000000dd",
      merchant_tag: null,
      category_kind: "Uncategorised",
      direction: null,
      visibility: "hidden",
      calculation_scope: "included",
      excluded_category_ids: null,
      category_confirmed: null,
    };
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify(narrowDescriptor), { status: 200 }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const missingSuggestion = JSON.parse(JSON.stringify(plan)) as typeof plan;
    delete (missingSuggestion.categories[0] as { suggested_amount?: string | null })
      .suggested_amount;
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify(missingSuggestion), { status: 200 }),
    );
    await expect(getBudgetPlan("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const missingCoveredMonths = JSON.parse(JSON.stringify(plan)) as {
      suggestion_covered_months?: string;
    };
    delete missingCoveredMonths.suggestion_covered_months;
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify(missingCoveredMonths), { status: 200 }),
    );
    await expect(getBudgetPlan("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const tooManyCoveredMonths = { ...plan, suggestion_covered_months: "13" };
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify(tooManyCoveredMonths), { status: 200 }),
    );
    await expect(getBudgetPlan("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("accepts exact derived totals beyond the input bound but rejects malformed shapes", async () => {
    const wideHint = JSON.parse(JSON.stringify(plan));
    wideHint.categories[0].suggested_amount = "12345678901234567890.00";
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(wideHint), { status: 200 }));
    const hintResult = await getBudgetPlan("backend-token");
    expect(hintResult.ok, "wide hint").toBe(true);

    const wide = JSON.parse(JSON.stringify(report)) as BudgetReportResponse;
    wide.comparison!.planned_total.planned_amount = "123456789012345678901234.00";
    wide.comparison!.planned_total.difference = "123456789012345678901234.00";
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(wide), { status: 200 }));
    const wideResult = await queryBudget("backend-token");
    expect(wideResult.ok, "wide comparison").toBe(true);

    const impossible = JSON.parse(JSON.stringify(report)) as BudgetReportResponse;
    impossible.comparison!.period.start_date = "2026-02-31";
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(impossible), { status: 200 }));
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    const mismatched = JSON.parse(JSON.stringify(report)) as BudgetReportResponse;
    mismatched.comparison!.planned_rows = [
      {
        category_id: "22222222-2222-4222-8222-222222222222",
        planned_amount: "5000.00",
        actual: {
          count: "1",
          money_out: "100.00",
          money_in: "0.00",
          net_spending: "100.00",
        },
        suggestions: {
          count: "0",
          money_out: "0.00",
          money_in: "0.00",
          net_spending: "0.00",
        },
        difference: "4900.00",
        actual_filter: {
          start_date: "2026-11-01",
          end_date: "2026-11-20",
          financial_account_id: null,
          category_id: "33333333-3333-4333-8333-333333333333",
          merchant_tag: null,
          category_kind: "Expense",
          direction: null,
          visibility: "visible",
          calculation_scope: "included",
          excluded_category_ids: null,
          category_confirmed: true,
        },
        suggestion_filter: {
          start_date: "2026-11-01",
          end_date: "2026-11-20",
          financial_account_id: null,
          category_id: "22222222-2222-4222-8222-222222222222",
          merchant_tag: null,
          category_kind: "Expense",
          direction: null,
          visibility: "visible",
          calculation_scope: "included",
          excluded_category_ids: null,
          category_confirmed: false,
        },
      },
    ];
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(mismatched), { status: 200 }));
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("treats a ready envelope without a comparison as unavailable", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ ...report, comparison: null }), { status: 200 }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ ...report, status: "unsupported_period" }), {
        status: 200,
      }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });

  it("sends one atomic change set and classifies stale and uncertain writes", async () => {
    fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(plan), { status: 200 }));
    await expect(
      saveBudgetPlan("backend-token", "3", [
        { category_id: plan.categories[0].category_id, planned_amount: "5000.00" },
      ]),
    ).resolves.toEqual({ ok: true, value: plan });

    const init = fetchMock.mock.calls[0][1] as RequestInit;
    expect(init.method).toBe("PATCH");
    expect(init.body).toBe(
      JSON.stringify({
        expected_revision: "3",
        changes: [{ category_id: plan.categories[0].category_id, planned_amount: "5000.00" }],
      }),
    );

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "budget_version_conflict" }), { status: 409 }),
    );
    await expect(
      saveBudgetPlan("backend-token", "3", [
        { category_id: plan.categories[0].category_id, planned_amount: "1.00" },
      ]),
    ).resolves.toEqual({ ok: false, kind: "budget_version_conflict" });

    fetchMock.mockRejectedValueOnce(new TypeError("socket closed"));
    await expect(
      saveBudgetPlan("backend-token", "3", [
        { category_id: plan.categories[0].category_id, planned_amount: "1.00" },
      ]),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "internal_server_error" }), { status: 500 }),
    );
    await expect(
      saveBudgetPlan("backend-token", "3", [
        { category_id: plan.categories[0].category_id, planned_amount: "1.00" },
      ]),
    ).resolves.toEqual({ ok: false, kind: "unknown_outcome" });
  });

  it("keeps the comparison read and plan write outside the ordinary report allowance", async () => {
    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "rate_limited" }), { status: 429 }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "rate_limited",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "unauthorized" }), { status: 401 }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unauthorized",
    });

    fetchMock.mockResolvedValueOnce(
      new Response(JSON.stringify({ error: "upstream_gateway" }), { status: 401 }),
    );
    await expect(queryBudget("backend-token")).resolves.toEqual({
      ok: false,
      kind: "unavailable",
    });
  });
});
