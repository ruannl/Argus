import { afterEach, expect, it, vi } from "vitest";
import {
  frameworkDiagnostic,
  installObservations,
  markCustomer,
  markOperation,
  observeCall,
  observeOperation,
} from "@/lib/server/operational-health/observations";
import { observeFrameworkError } from "@/lib/server/operational-health/framework";
import { OPERATIONAL_HEALTH_CORRELATION_HEADER } from "@/lib/brand";
import { observationSink } from "./test-sink";

afterEach(() => vi.unstubAllGlobals());

it("keeps the customer's value and thrown error even if recording and loss signalling fail", async () => {
  vi.stubGlobal("argusOperationalHealth", undefined);
  const fault = new Error("synthetic-emitter-fault");
  const businessError = new Error("synthetic-business-fault");
  const interrupt = vi.fn(() => {
    throw fault;
  });
  installObservations({
    probeProof: "a".repeat(64),
    record: () => {
      throw fault;
    },
    interrupt,
  });
  const value = { ok: true };
  await expect(observeOperation("page.home.data", async () => value)).resolves.toBe(value);
  await expect(
    observeOperation("page.home.data", async () => {
      throw businessError;
    }),
  ).rejects.toBe(businessError);
  expect(interrupt).toHaveBeenCalledTimes(2);
});

it.each([false, true])(
  "counts an owned throw once after provisional success=%s",
  async (provisional) => {
    const { events } = observationSink();
    const error = new Error("synthetic-private-runtime-message");
    await expect(
      observeOperation("action.imports.commit", async () => {
        if (provisional) markOperation({ outcome: "success" });
        throw error;
      }),
    ).rejects.toBe(error);

    observeFrameworkError(error, "/imports/review/[id]", "action");
    observeFrameworkError(error, "/imports/review/[id]", "render");
    observeFrameworkError(error, "/imports/review/private-id?token=secret-query", "render");
    expect(events.filter((entry) => entry.boundary === "frontend_operation")).toMatchObject([
      {
        operation: "action.imports.commit",
        outcome: "system_failure",
        failure_category: "runtime",
      },
    ]);
    expect(events.filter((entry) => entry.boundary === "frontend_diagnostic")).toMatchObject([
      { operation: "framework.action.import_review", duration_ms: null },
      { operation: "framework.render.import_review", duration_ms: null },
    ]);
    expect(JSON.stringify(events)).not.toMatch(/private-runtime|private-id|secret-query/);
  },
);

it("attaches the authenticated customer reference only to failure observations", async () => {
  const { events } = observationSink();
  const customerId = "11111111-1111-4111-8111-111111111111";

  await observeOperation("page.home.data", async () => {
    markCustomer(customerId);
    return { ok: false, kind: "unavailable" };
  });
  await observeOperation("page.home.data", async () => {
    markCustomer(customerId);
    return { ok: true };
  });

  expect(events).toMatchObject([
    { outcome: "system_failure", customer_ref: customerId },
    { outcome: "success", customer_ref: null },
  ]);
});

it("does not assign a framework notification to a recent or concurrent owning scope", async () => {
  const { events } = observationSink();
  const value = await observeOperation("page.home.data", async () => {
    frameworkDiagnostic("framework.render.home", new Error("parallel-render-error"));
    return { ok: true };
  });
  expect(value).toEqual({ ok: true });
  expect(events).toMatchObject([
    { boundary: "frontend_diagnostic", outcome: "system_failure", duration_ms: null },
    { boundary: "frontend_operation", outcome: "success" },
  ]);
});

it("keeps refused, failed, cancelled and unresolved calls separate", async () => {
  const { events } = observationSink();
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(new Response(null, { status: 429 }))
    .mockResolvedValueOnce(new Response(null, { status: 503 }))
    .mockResolvedValueOnce(new Response("invalid", { status: 200 }))
    .mockRejectedValueOnce(new Error("synthetic-network-sentinel"))
    .mockRejectedValueOnce(new Error("aborted"));
  vi.stubGlobal("fetch", fetch);
  const call = (signal?: AbortSignal) =>
    observeCall("imports.commit", async (send) => {
      try {
        await send("https://internal.test/private-synthetic-path", {
          method: "POST",
          cache: "no-store",
          signal,
          headers: {
            "X-Request-Id": "caller-synthetic-id",
            [OPERATIONAL_HEALTH_CORRELATION_HEADER]: "caller-chosen",
          },
        });
      } catch {
        // Equivalent to a server-only client collapsing transport/response errors.
      }
      return { ok: false, kind: "unavailable" };
    });
  for (let index = 0; index < 4; index++) await call();
  await call(AbortSignal.abort());
  await observeOperation("action.imports.commit", async () => ({
    ok: false,
    ownershipUnverified: true,
  }));
  const refs = fetch.mock.calls.map(([, request]) =>
    new Headers(request.headers).get(OPERATIONAL_HEALTH_CORRELATION_HEADER),
  );
  expect(new Set(refs).size).toBe(5);
  expect(refs.every((ref) => /^[a-f0-9]{32}$/.test(ref ?? ""))).toBe(true);
  expect(events.map((event) => [event.outcome, event.failure_category])).toEqual([
    ["expected_refusal", "rate_limit"],
    ["system_failure", "upstream"],
    ["system_failure", "invalid_response"],
    ["system_failure", "transport"],
    ["cancelled", null],
    ["unknown_completion", null],
  ]);
  expect(events.slice(0, 5).map((event) => event.correlation_ref)).toEqual(refs);
  expect(JSON.stringify(events)).not.toMatch(/caller-synthetic|private-synthetic|network-sentinel/);
});
