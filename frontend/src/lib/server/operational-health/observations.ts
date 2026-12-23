import "server-only";

import { AsyncLocalStorage } from "node:async_hooks";
import { randomUUID } from "node:crypto";
import { isRedirectError } from "next/dist/client/components/redirect-error";
import { isHTTPAccessFallbackError } from "next/dist/client/components/http-access-fallback/http-access-fallback";
import { OPERATIONAL_HEALTH_CORRELATION_HEADER } from "@/lib/brand";

type Boundary = "frontend_operation" | "frontend_call" | "frontend_diagnostic" | "http_probe";
type Outcome =
  "success" | "expected_refusal" | "system_failure" | "cancelled" | "unknown_completion";
type Category =
  | "transport"
  | "runtime"
  | "invalid_response"
  | "upstream"
  | "access"
  | "validation"
  | "lifecycle"
  | "rate_limit"
  | "probe_failed";

export type Observation = {
  boundary: Boundary;
  operation: string;
  outcome: Outcome;
  observed_at: string;
  status: number | null;
  duration_ms: number | null;
  failure_category: Category | null;
  correlation_ref: string | null;
  customer_ref: string | null;
};

export type Observations = {
  probeProof: string;
  record: (observation: Observation) => void;
  interrupt: () => void;
};

type CustomerContext = { customerId: string | null };

const processState = globalThis as typeof globalThis & {
  argusOperationalHealth?: Observations;
  argusOperationOwner?: AsyncLocalStorage<Attempt>;
  argusOperationCustomer?: AsyncLocalStorage<CustomerContext>;
};

export function installObservations(sink: Observations): boolean {
  if (processState.argusOperationalHealth) return false;
  processState.argusOperationalHealth = sink;
  return true;
}

export function operationalObservations(): Observations | undefined {
  return processState.argusOperationalHealth;
}

type Disposition = { outcome: Outcome; status?: number; category?: Category };
const owner = (processState.argusOperationOwner ??= new AsyncLocalStorage<Attempt>());
const customer = (processState.argusOperationCustomer ??= new AsyncLocalStorage<CustomerContext>());

function statusResult(status: number): Disposition {
  if (status >= 500) return { outcome: "system_failure", status, category: "upstream" };
  if (status < 400) return { outcome: "success", status };
  const category =
    status === 401 || status === 403
      ? "access"
      : status === 404 || status === 409 || status === 410
        ? "lifecycle"
        : status === 429
          ? "rate_limit"
          : "validation";
  return { outcome: "expected_refusal", status, category };
}

function handled(value: unknown): Disposition {
  if (value instanceof Response) return statusResult(value.status);
  if (value !== null && typeof value === "object" && "ok" in value && value.ok === false) {
    if ("authRequired" in value && value.authRequired === true) return refusal("access");
    if ("ownershipUnverified" in value && value.ownershipUnverified === true)
      return { outcome: "unknown_completion" };
    return handledFailure(
      "kind" in value ? value.kind : "errorKind" in value ? value.errorKind : undefined,
    );
  }
  return { outcome: "success" };
}

function refusal(category: Category): Disposition {
  return { outcome: "expected_refusal", category };
}

function handledFailure(kind: unknown): Disposition {
  switch (kind) {
    case "unavailable":
    case "service_unavailable":
    case "internal_error":
      return { outcome: "system_failure", category: "runtime" };
    case "unknown_outcome":
      return { outcome: "unknown_completion" };
    case "session_expired":
    case "unauthorized":
    case "invalid_credentials":
    case "forbidden":
      return refusal("access");
    case "rate_limited":
    case "import_busy":
    case "budget_busy":
      return refusal("rate_limit");
    case "not_found":
    case "version_conflict":
    case "review_expired":
    case "review_stale":
    case "import_deleted":
    case "conflict":
      return refusal("lifecycle");
    default:
      return refusal("validation");
  }
}

class Attempt {
  readonly began = performance.now();
  readonly ref: string | null;
  status: number | undefined;
  signal: AbortSignal | null | undefined;
  transport: Disposition | undefined;
  provisional: Disposition | undefined;
  failed = false;
  closed = false;

  constructor(
    readonly sink: Observations,
    readonly boundary: Boundary,
    readonly operation: string,
  ) {
    this.ref = boundary === "frontend_call" ? randomUUID().replaceAll("-", "") : null;
  }

  async fetch(input: string, init: RequestInit): Promise<Response> {
    // All callers use static headers plus server config. Do not forward browser headers.
    const headers = new Headers(init.headers);
    headers.set(OPERATIONAL_HEALTH_CORRELATION_HEADER, this.ref!);
    this.signal = init.signal;
    try {
      const response = await fetch(input, { ...init, headers });
      this.status = response.status;
      return response;
    } catch (error) {
      this.transport = init.signal?.aborted
        ? { outcome: "cancelled" }
        : { outcome: "system_failure", category: "transport" };
      throw error;
    }
  }

  finish(disposition: Disposition) {
    if (this.closed) return;
    this.closed = true;
    let observed = this.failed
      ? ({ outcome: "system_failure", category: "runtime" } as const)
      : (this.provisional ?? disposition);
    if (
      this.boundary === "frontend_operation" &&
      observed.outcome !== "cancelled" &&
      observed.outcome !== "unknown_completion"
    ) {
      observed = { ...observed, status: disposition.status };
    }
    if (this.boundary === "frontend_call") {
      if (this.transport) observed = this.transport;
      else if (this.status !== undefined) {
        observed =
          this.status >= 400
            ? statusResult(this.status)
            : observed.outcome === "success" && this.status >= 200 && this.status < 300
              ? statusResult(this.status)
              : this.signal?.aborted
                ? { outcome: "cancelled" }
                : { outcome: "system_failure", status: this.status, category: "invalid_response" };
      }
    }
    record(this.sink, this.boundary, this.operation, observed, this.ref, this.began);
    return observed;
  }
}

function record(
  sink: Observations,
  boundary: Boundary,
  operation: string,
  observed: Disposition,
  correlation: string | null,
  began: number | null,
) {
  try {
    sink.record({
      boundary,
      operation,
      outcome: observed.outcome,
      observed_at: new Date().toISOString(),
      status: observed.status ?? null,
      failure_category: observed.category ?? null,
      correlation_ref: correlation,
      customer_ref:
        observed.outcome === "system_failure" ? (customer.getStore()?.customerId ?? null) : null,
      duration_ms:
        began === null
          ? null
          : Math.max(0, Math.min(86_400_000, Math.floor(performance.now() - began))),
    });
  } catch {
    try {
      sink.interrupt();
    } catch {
      // An observation failure must not replace a customer result or exception.
    }
  }
}

type Run<T> = () => Promise<T>;
type Send = (input: string, init: RequestInit) => Promise<Response>;

export async function observeOperation<T>(operation: string, run: Run<T>): Promise<T> {
  const sink = operationalObservations();
  if (!sink) return run();
  const attempt = new Attempt(sink, "frontend_operation", operation);
  return customer.run({ customerId: null }, () =>
    owner.run(attempt, async () => {
      let result: Disposition = { outcome: "unknown_completion" };
      try {
        const value = await run();
        result = handled(value);
        return value;
      } catch (error) {
        if (isRedirectError(error)) result = { outcome: "success" };
        else if (isHTTPAccessFallbackError(error))
          result = { outcome: "expected_refusal", category: "access" };
        else attempt.failed = true;
        throw error;
      } finally {
        attempt.finish(result);
      }
    }),
  );
}

/** Records the opaque authenticated customer for failure observations in this operation. */
export function markCustomer(customerId: string): void {
  const context = customer.getStore();
  if (
    context !== undefined &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(customerId)
  ) {
    context.customerId = customerId;
  }
}

export function markOperation(disposition: Disposition): void {
  const attempt = owner.getStore();
  const rank: Record<Outcome, number> = {
    success: 0,
    expected_refusal: 1,
    cancelled: 2,
    unknown_completion: 3,
    system_failure: 4,
  };
  if (
    attempt &&
    !attempt.closed &&
    (!attempt.provisional || rank[disposition.outcome] >= rank[attempt.provisional.outcome])
  ) {
    attempt.provisional = disposition;
  }
}

export function markOperationFailure(kind: unknown = "unavailable"): void {
  markOperation(handledFailure(kind));
}

export async function observeCall<T>(
  operation: string,
  run: (send: Send) => Promise<T>,
  options?: { reportFailureToOwner?: boolean },
): Promise<T> {
  const sink = operationalObservations();
  if (!sink) return run(fetch);
  const attempt = new Attempt(sink, "frontend_call", operation);
  let result: Disposition = { outcome: "unknown_completion" };
  try {
    const value = await run((input, init) => attempt.fetch(input, init));
    result =
      attempt.status === undefined
        ? { outcome: "system_failure", category: "runtime" }
        : value === "ambiguous"
          ? { outcome: "unknown_completion" }
          : handled(value);
    return value;
  } catch (error) {
    attempt.failed = true;
    throw error;
  } finally {
    const observed = attempt.finish(result);
    // The upload and commit wrappers preserve their public result even when
    // it collapses an upstream cause. Pass only the typed cause to the owner,
    // never the call's HTTP status, timing, or correlation reference.
    if (options?.reportFailureToOwner && observed && observed.outcome !== "success") {
      markOperation({ outcome: observed.outcome, category: observed.category });
    }
  }
}

export function frameworkDiagnostic(operation: string, error: unknown): void {
  // The framework notification carries no operation invocation identity.
  // Scope inheritance by itself does not prove ownership of this error.
  if (isRedirectError(error) || isHTTPAccessFallbackError(error)) return;
  const sink = operationalObservations();
  if (sink)
    record(
      sink,
      "frontend_diagnostic",
      operation,
      { outcome: "system_failure", category: "runtime" },
      null,
      null,
    );
}

export function markAccountReadFailure(error: unknown): void {
  const kind =
    typeof error === "object" && error !== null && "kind" in error ? error.kind : undefined;
  markOperationFailure(kind ?? "unavailable");
}

export function recordProbe(sink: Observations, began: number, ok: boolean): void {
  record(
    sink,
    "http_probe",
    "health.http",
    ok ? { outcome: "success" } : { outcome: "system_failure", category: "probe_failed" },
    null,
    began,
  );
}
