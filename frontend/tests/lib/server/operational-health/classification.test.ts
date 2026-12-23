import { afterEach, beforeEach, expect, it, vi } from "vitest";

vi.mock("@/auth", () => ({ auth: vi.fn() }));
vi.mock("next/cache", () => ({ revalidatePath: vi.fn() }));

import { POST } from "@/app/imports/upload/route";
import { auth } from "@/auth";
import { createAliasAction } from "@/lib/server/alias-actions";
import { deleteMerchantTagAction } from "@/lib/server/finance-actions";
import { commitImportReviewAction } from "@/lib/server/import-actions";
import { observationSink } from "./test-sink";

const origin = "http://frontend.test";

beforeEach(() => {
  vi.stubEnv("ARGUS_BACKEND_URL", "http://backend.test");
  vi.stubEnv("ARGUS_API_SECRET", "synthetic-application-secret");
  vi.stubEnv("ARGUS_FRONTEND_URL", origin);
  vi.mocked(auth).mockResolvedValue({
    expires: "2030-01-01T00:00:00Z",
    authenticated: true,
    user: { backendToken: "synthetic-token" },
  } as never);
});

afterEach(() => {
  vi.unstubAllEnvs();
  vi.unstubAllGlobals();
});

it("a lost upstream upload response is not a validation refusal even though the public route returns 400", async () => {
  const { events } = observationSink();
  const fetch = vi.fn().mockRejectedValue(new TypeError("synthetic transport failure"));
  vi.stubGlobal("fetch", fetch);
  const boundary = "argus-test-boundary";
  const form = [
    `--${boundary}`,
    'Content-Disposition: form-data; name="options"',
    "Content-Type: application/json",
    "",
    '{"financial_account_id":"synthetic","source_kind":"fnb"}',
    `--${boundary}`,
    'Content-Disposition: form-data; name="file"; filename="statement.csv"',
    "Content-Type: application/octet-stream",
    "",
    "synthetic",
    `--${boundary}--`,
    "",
  ].join("\r\n");
  const response = await POST(
    new Request(`${origin}/imports/upload?mode=inspect`, {
      method: "POST",
      headers: { origin, "content-type": `multipart/form-data; boundary=${boundary}` },
      body: form,
    }),
  );
  expect(response.status).toBe(400);
  expect(await response.json()).toEqual({ error: "unavailable" });
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(events).toMatchObject([
    {
      boundary: "frontend_call",
      operation: "imports.inspect",
      outcome: "system_failure",
      status: null,
      failure_category: "transport",
    },
    {
      boundary: "frontend_operation",
      operation: "route.imports.upload",
      outcome: "system_failure",
      status: 400,
      failure_category: "transport",
      correlation_ref: null,
    },
  ]);
});

it("an upstream commit rate limit stays unavailable to the customer but is an observed refusal", async () => {
  const { events } = observationSink();
  const fetch = vi
    .fn()
    .mockResolvedValue(Response.json({ error: "rate_limited" }, { status: 429 }));
  vi.stubGlobal("fetch", fetch);
  expect(await commitImportReviewAction("review", 1, "hash")).toEqual({
    ok: false,
    errorKind: "unavailable",
    existingImportIds: undefined,
    message: "Something went wrong. Please try again later.",
  });
  expect(fetch).toHaveBeenCalledTimes(1);
  expect(events).toMatchObject([
    {
      boundary: "frontend_call",
      operation: "imports.commit",
      outcome: "expected_refusal",
      status: 429,
      failure_category: "rate_limit",
    },
    {
      boundary: "frontend_operation",
      operation: "action.imports.commit",
      outcome: "expected_refusal",
      status: null,
      failure_category: "rate_limit",
    },
  ]);
});

it("keeps a commit unresolved when the follow-up cannot establish ownership", async () => {
  const { events } = observationSink();
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(Response.json({ error: "not_found" }, { status: 404 }))
    .mockResolvedValueOnce(Response.json({ error: "internal_server_error" }, { status: 500 }));
  vi.stubGlobal("fetch", fetch);
  expect(await commitImportReviewAction("review", 1, "hash")).toMatchObject({
    ok: false,
    errorKind: "not_found",
    ownershipUnverified: true,
  });
  expect(fetch).toHaveBeenCalledTimes(2);
  expect(events.map(({ boundary, operation, outcome }) => [boundary, operation, outcome])).toEqual([
    ["frontend_call", "imports.commit", "expected_refusal"],
    ["frontend_call", "imports.review_ownership", "system_failure"],
    ["frontend_operation", "action.imports.commit", "unknown_completion"],
  ]);
});

it("missing sessions on alias changes and tag deletion refuse access without calling the backend", async () => {
  const { events } = observationSink();
  vi.mocked(auth).mockResolvedValue(null as never);
  const fetch = vi.fn();
  vi.stubGlobal("fetch", fetch);
  const data = new FormData();
  data.set("id", "tag");
  data.set("display_alias", "synthetic");
  data.set("merchant_tag_id", "tag");
  for (const result of [await createAliasAction(data), await deleteMerchantTagAction(data)]) {
    expect(result).toEqual({
      ok: false,
      message: "Your session has expired. Please sign in again.",
      errorKind: "unavailable",
    });
  }
  expect(fetch).not.toHaveBeenCalled();
  expect(
    events.map(({ operation, outcome, failure_category }) => [
      operation,
      outcome,
      failure_category,
    ]),
  ).toEqual([
    ["action.aliases.create", "expected_refusal", "access"],
    ["action.merchant_tags.delete", "expected_refusal", "access"],
  ]);
});
