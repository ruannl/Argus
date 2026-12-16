import { afterEach, expect, it, vi } from "vitest";
import { ProducerQueue, startProducer } from "@/lib/server/operational-health/producer";
import {
  operationalObservations,
  type Observation,
} from "@/lib/server/operational-health/observations";
import {
  OPERATIONAL_HEALTH_ASSIGNMENT_HEADER,
  OPERATIONAL_HEALTH_CREDENTIAL_HEADER,
  OPERATIONAL_HEALTH_PROBE_HEADER,
} from "@/lib/brand";
import { GET } from "@/app/internal/operational-health/ping/route";

const configuration = {
  NODE_ENV: "test" as const,
  ARGUS_OPERATIONAL_HEALTH_ENABLED: "true",
  ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: "disposable-test",
  ARGUS_OPERATIONAL_HEALTH_INSTANCE: "web-test",
  ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: "c".repeat(40),
  ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "a".repeat(43),
  ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION: "1",
  ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH: "20000000-0000-4000-8000-000000000001",
  ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN: "https://collector.invalid",
  ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN: "http://127.0.0.1:4310",
};

function sample(at: number): Observation {
  return {
    observed_at: new Date(at).toISOString(),
    boundary: "frontend_operation",
    operation: "page.home.data",
    outcome: "success",
    status: null,
    duration_ms: 3,
    failure_category: null,
    correlation_ref: null,
    customer_ref: null,
  };
}

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

it("retries only the identical start and does not report coverage before acknowledgement", async () => {
  vi.useFakeTimers();
  vi.stubGlobal("argusOperationalHealth", undefined);
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(Response.json({ status: "unavailable" }, { status: 503 }))
    .mockResolvedValueOnce(Response.json({ status: "active" }))
    .mockImplementationOnce((url: URL, init: RequestInit) =>
      Promise.resolve(GET(new Request(url, init))),
    )
    .mockResolvedValueOnce(Response.json({ status: "accepted" }));
  vi.stubGlobal("fetch", fetch);
  startProducer(configuration);
  await vi.advanceTimersByTimeAsync(0);
  operationalObservations()?.record(sample(Date.now()));
  expect(fetch).toHaveBeenCalledTimes(1);
  await vi.advanceTimersByTimeAsync(1100);
  expect(fetch).toHaveBeenCalledTimes(3);
  const [start, retry, ping] = fetch.mock.calls;
  expect(String(start[0])).toBe("https://collector.invalid/internal/operational-health/starts");
  expect(start[1].body).toBe(retry[1].body);
  for (const [, request] of [start, retry]) {
    expect(new Headers(request.headers).get(OPERATIONAL_HEALTH_ASSIGNMENT_HEADER)).toBe(
      "disposable-test:web-test",
    );
  }
  expect(new Headers(start[1].headers).get(OPERATIONAL_HEALTH_CREDENTIAL_HEADER)).toBe(
    configuration.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL,
  );
  expect(new Headers(ping[1].headers).get(OPERATIONAL_HEALTH_CREDENTIAL_HEADER)).toBeNull();
  expect(new Headers(ping[1].headers).get(OPERATIONAL_HEALTH_PROBE_HEADER)).toMatch(
    /^[a-f0-9]{64}$/,
  );
  expect(String(ping[0])).toBe("http://127.0.0.1:4310/internal/operational-health/ping");
  expect(GET(new Request(ping[0])).status).toBe(404);
  await vi.advanceTimersByTimeAsync(10_000);
  expect(fetch).toHaveBeenCalledTimes(4);
  const [, batch] = fetch.mock.calls[3];
  expect(JSON.parse(batch.body)).toMatchObject({
    count: 1,
    disposition: "partial",
    observations: [{ boundary: "http_probe", outcome: "success" }],
  });
});

it("does not start from build, cleartext remote or refused launch inputs", async () => {
  vi.useFakeTimers();
  vi.stubGlobal("argusOperationalHealth", undefined);
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(Response.json({ status: "rejected" }, { status: 409 }));
  vi.stubGlobal("fetch", fetch);
  startProducer({ ...configuration, NEXT_PHASE: "phase-production-build" });
  startProducer({
    ...configuration,
    ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN: "http://collector.invalid",
  });
  expect(operationalObservations()).toBeUndefined();
  startProducer(configuration);
  await vi.advanceTimersByTimeAsync(130_000);
  expect(fetch).toHaveBeenCalledTimes(1);
});

it("does not submit probes or coverage when the collector refuses a copied launch for the configured assignment", async () => {
  vi.useFakeTimers();
  vi.stubGlobal("argusOperationalHealth", undefined);
  const fetch = vi.fn().mockResolvedValue(Response.json({ status: "rejected" }, { status: 409 }));
  vi.stubGlobal("fetch", fetch);
  startProducer({ ...configuration, ARGUS_OPERATIONAL_HEALTH_INSTANCE: "different-frontend" });
  await vi.advanceTimersByTimeAsync(130_000);
  expect(fetch).toHaveBeenCalledTimes(1);
  const [, start] = fetch.mock.calls[0];
  expect(new Headers(start.headers).get(OPERATIONAL_HEALTH_ASSIGNMENT_HEADER)).toBe(
    "disposable-test:different-frontend",
  );
  expect(JSON.parse(start.body).proof).toBe(configuration.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF);
});

it.each(["peer", "absent"])(
  "does not report a successful frontend probe for a %s listener",
  async (target) => {
    vi.useFakeTimers();
    vi.stubGlobal("argusOperationalHealth", undefined);
    const fetch = vi.fn().mockImplementation((url: URL) => {
      if (url.pathname.endsWith("/starts"))
        return Promise.resolve(Response.json({ status: "active" }));
      if (url.pathname.endsWith("/ping")) {
        return Promise.resolve(
          new Response(null, {
            status: 204,
            headers: { [OPERATIONAL_HEALTH_PROBE_HEADER]: "0".repeat(64) },
          }),
        );
      }
      return Promise.resolve(Response.json({ status: "accepted" }));
    });
    vi.stubGlobal("fetch", fetch);
    startProducer({
      ...configuration,
      ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN:
        target === "absent" ? undefined : configuration.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN,
    });
    await vi.advanceTimersByTimeAsync(10_000);
    const requests = fetch.mock.calls.map(([url]) => url.pathname);
    expect(requests).toHaveLength(target === "absent" ? 2 : 3);
    expect(requests.some((path) => path.endsWith("/ping"))).toBe(target === "peer");
    const batch = JSON.parse(fetch.mock.calls.at(-1)![1].body);
    if (target === "absent") expect(batch.observations).toEqual([]);
    else
      expect(batch.observations).toMatchObject([
        { boundary: "http_probe", outcome: "system_failure", failure_category: "probe_failed" },
      ]);
  },
);

it("keeps seals behind host wall time with contiguous slices and original event timestamps", async () => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-12-15T10:00:00.000Z"));
  vi.stubGlobal("argusOperationalHealth", undefined);
  const fetch = vi
    .fn()
    .mockResolvedValueOnce(Response.json({ status: "active" }))
    .mockImplementationOnce((url: URL, init: RequestInit) =>
      Promise.resolve(GET(new Request(url, init))),
    )
    .mockResolvedValueOnce(Response.json({ status: "accepted" }))
    .mockResolvedValueOnce(Response.json({ status: "accepted" }))
    .mockImplementationOnce((url: URL, init: RequestInit) =>
      Promise.resolve(GET(new Request(url, init))),
    );
  vi.stubGlobal("fetch", fetch);
  startProducer(configuration);
  await vi.advanceTimersByTimeAsync(0);
  const observedAt = Date.now();
  operationalObservations()?.record(sample(observedAt));
  await vi.advanceTimersByTimeAsync(10_000);
  const batches = () =>
    fetch.mock.calls
      .filter(([url]) => String(url).endsWith("/batches"))
      .map(([, init]) => JSON.parse(init.body));
  const first = batches()[0];
  const saved = first.observations.find(
    (entry: { operation: string }) => entry.operation === "page.home.data",
  );
  expect(saved?.observed_at).toBe(new Date(observedAt).toISOString());
  expect(first.observations[0]).toMatchObject({ boundary: "http_probe", outcome: "success" });
  expect(Date.parse(first.end)).toBe(Date.now() - 2_250);
  expect(first.disposition).toBe("partial");
  await vi.advanceTimersByTimeAsync(10_000);
  const second = batches()[1];
  expect(Date.parse(second.start)).toBe(Date.parse(first.end));
  expect(Date.parse(second.end) - Date.parse(second.start)).toBe(10_000);
  expect(second.disposition).toBe("complete");
  expect(second.observations).toEqual([]);
});

it("keeps reserved loss state when the queue fills and during a skipped interval", () => {
  const queue = new ProducerQueue();
  for (let index = 0; index < 800; index++) queue.record(sample(1_000));
  const full = queue.seal(900, 2_000);
  expect(full.disposition).toBe("partial");
  expect(full.observations).toHaveLength(500);
  queue.interrupt();
  expect(queue.seal(2_000, 3_000)).toEqual({ observations: [], disposition: "partial" });
  expect(queue.seal(3_000, 4_000)).toEqual({ observations: [], disposition: "complete" });
});

it("keeps a completion stamped exactly at the cutoff for its owning slice", () => {
  const queue = new ProducerQueue();
  const atCutoff = sample(2_000);
  queue.record(atCutoff);
  expect(queue.seal(1_000, 2_000).observations).toEqual([]);
  expect(queue.seal(2_000, 3_000)).toEqual({
    observations: [atCutoff],
    disposition: "complete",
  });
});

it("does not report zero traffic when a full queue drops a completion stamped at the cutoff", () => {
  const queue = new ProducerQueue();
  for (let index = 0; index < 500; index++) queue.record(sample(1_500));
  queue.record(sample(2_000));
  expect(queue.seal(1_000, 2_000).observations).toHaveLength(500);
  expect(queue.seal(2_000, 3_000)).toEqual({ observations: [], disposition: "partial" });
  expect(queue.seal(3_000, 4_000)).toEqual({ observations: [], disposition: "complete" });
});

it("does not keep a pre-acknowledgement event stamped at the coverage floor", () => {
  const queue = new ProducerQueue();
  queue.record({ ...sample(2_000), operation: "page.admin.data" });
  queue.beginCoverage();
  const live = sample(2_000);
  queue.record(live);
  expect(queue.seal(2_000, 3_000)).toEqual({ observations: [live], disposition: "partial" });
});
