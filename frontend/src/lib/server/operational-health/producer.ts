import "server-only";

import { createHash, randomBytes, timingSafeEqual } from "node:crypto";
import {
  OPERATIONAL_HEALTH_ASSIGNMENT_HEADER,
  OPERATIONAL_HEALTH_CREDENTIAL_HEADER,
  OPERATIONAL_HEALTH_PROBE_HEADER,
} from "@/lib/brand";
import {
  installObservations,
  operationalObservations,
  recordProbe,
  type Observation,
  type Observations,
} from "./observations";

const INTERNAL = "/internal/operational-health";
const SLICE_MS = 10_000;
const PROBE_MS = 20_000;
// Matches the backend clock guard disagreement allowance (2 seconds) plus a
// small dispatch margin. Slice boundaries stay behind host wall time so a
// producer clock lead cannot put a just-sealed end ahead of PostgreSQL.
const SEAL_MARGIN_MS = 2_250;
const MAX_SAMPLES = 500; // A slice of maximum-length allowed values fits the 256 KiB collector limit.
const MAX_REPLY = 512;
const LOOPBACK = new Set(["127.0.0.1", "[::1]"]);

function origin(value: string | undefined, probe: boolean): URL | null {
  try {
    const url = new URL(value ?? "");
    if (
      url.username ||
      url.password ||
      url.pathname !== "/" ||
      url.search ||
      url.hash ||
      (probe && (url.protocol !== "http:" || !LOOPBACK.has(url.hostname) || !url.port)) ||
      (url.protocol !== "https:" && (url.protocol !== "http:" || !LOOPBACK.has(url.hostname)))
    ) {
      return null;
    }
    return url;
  } catch {
    return null;
  }
}

export class ProducerQueue {
  #events: Observation[] = [];
  #interrupted = true;
  #lostThrough = -Infinity;

  record(event: Observation) {
    if (this.#events.length < MAX_SAMPLES) this.#events.push(event);
    else {
      this.#interrupted = true;
      const at = Date.parse(event.observed_at);
      if (Number.isFinite(at)) this.#lostThrough = Math.max(this.#lostThrough, at);
    }
  }

  interrupt() {
    this.#interrupted = true;
  }

  beginCoverage() {
    this.#events = [];
    this.#interrupted = true;
    this.#lostThrough = -Infinity;
  }

  seal(start: number, end: number) {
    const observations: Observation[] = [];
    const pending: Observation[] = [];
    let partial = this.#interrupted || this.#lostThrough >= start;
    for (const event of this.#events) {
      const at = Date.parse(event.observed_at);
      if (at >= end) pending.push(event);
      else if (at >= start) observations.push(event);
      else partial = true;
    }
    // Observations at the cutoff (including loss) belong to the next slice.
    this.#events = pending;
    if (this.#lostThrough < end) this.#lostThrough = -Infinity;
    this.#interrupted = false;
    return { observations, disposition: partial ? "partial" : "complete" } as const;
  }
}

async function acknowledgement(response: Response): Promise<string | undefined> {
  if (!response.body) return;
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let count = 0;
  let reply = "";
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      count += value.byteLength;
      if (count > MAX_REPLY) return;
      reply += decoder.decode(value, { stream: true });
    }
    const parsed = JSON.parse(reply + decoder.decode()) as { status?: unknown };
    return typeof parsed.status === "string" ? parsed.status : undefined;
  } catch {
    return;
  } finally {
    await reader.cancel().catch(() => undefined);
  }
}

function configuration(env: NodeJS.ProcessEnv) {
  if (
    env.ARGUS_OPERATIONAL_HEALTH_ENABLED?.toLowerCase() !== "true" ||
    env.NEXT_PHASE === "phase-production-build"
  )
    return;
  const collector = origin(env.ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN, false);
  const ping = origin(env.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN, true);
  const deployment = env.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT ?? "";
  const instance = env.ARGUS_OPERATIONAL_HEALTH_INSTANCE ?? "";
  const credential = env.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL ?? "";
  const proof = env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF ?? "";
  const epoch = env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH ?? "";
  const generation = Number(env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION);
  const reference = /^[A-Za-z0-9_.-]{1,128}$/;
  if (
    !collector ||
    !reference.test(deployment) ||
    !reference.test(instance) ||
    !/^[!-~]{32,256}$/.test(credential) ||
    credential === env.ARGUS_API_SECRET ||
    !/^[A-Za-z0-9_-]{43}$/.test(proof) ||
    !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(epoch) ||
    !Number.isSafeInteger(generation) ||
    generation <= 0
  )
    return;
  return { collector, ping, deployment, instance, credential, proof, epoch, generation };
}

export function startProducer(env = process.env): void {
  const settings = configuration(env);
  if (!settings) return;
  const queue = new ProducerQueue();
  const sink: Observations = {
    probeProof: randomBytes(32).toString("hex"),
    record: (event) => queue.record(event),
    interrupt: () => queue.interrupt(),
  };
  if (!installObservations(sink)) return;

  const { collector, ping, deployment, instance, credential, proof, epoch, generation } = settings;
  const startPayload = JSON.stringify({ wire_version: 1, generation, epoch, proof });
  const began = performance.now();
  let active = false;
  let start = 0;
  let monotonic = 0;
  let probeDue = 0;
  let sequence = 0;
  let lastTick = 0;
  const post = (path: "starts" | "batches", body: string) =>
    fetch(new URL(`${INTERNAL}/${path}`, collector), {
      method: "POST",
      headers: {
        "content-type": "application/json",
        [OPERATIONAL_HEALTH_CREDENTIAL_HEADER]: credential,
        ...(path === "starts" && {
          [OPERATIONAL_HEALTH_ASSIGNMENT_HEADER]: `${deployment}:${instance}`,
        }),
      },
      body,
      redirect: "error",
      cache: "no-store",
      signal: AbortSignal.timeout(5_000),
    });

  function schedule(wait: number) {
    const timer = setTimeout(() => {
      void tick();
    }, wait);
    timer.unref();
  }

  async function tick() {
    try {
      if (!active) {
        if (performance.now() - began >= 120_000) return;
        const reply = await post("starts", startPayload);
        if (reply.status < 500 && reply.status !== 200) {
          await reply.body?.cancel().catch(() => undefined);
          return; // Definitive refusal. Never rediscover a predecessor or reserve a proof.
        }
        if (reply.status !== 200 || (await acknowledgement(reply)) !== "active") {
          if (reply.status !== 200) await reply.body?.cancel().catch(() => undefined);
          schedule(1_100);
          return;
        }
        active = true;
        start = Date.now();
        const beganNow = performance.now();
        // Only the first slice has an unshifted start boundary.
        monotonic = beganNow + SEAL_MARGIN_MS;
        lastTick = beganNow;
        queue.beginCoverage(); // Discard even equal-millisecond pre-acknowledgement events.
      } else {
        const end = Date.now() - SEAL_MARGIN_MS;
        const now = performance.now();
        lastTick = now;
        const slice = queue.seal(start, end);
        if (
          end > start &&
          end - start <= 300_000 &&
          Math.abs(end - start - (now - monotonic)) <= 2_000
        ) {
          const previous = start;
          start = end;
          const skipped = now - monotonic > SLICE_MS + 2_000;
          monotonic = now;
          const body = JSON.stringify({
            wire_version: 1,
            epoch,
            proof,
            sequence: ++sequence,
            start: new Date(previous).toISOString(),
            end: new Date(end).toISOString(),
            count: slice.observations.length,
            observations: slice.observations,
            disposition: skipped ? "partial" : slice.disposition,
          });
          const response = await post("batches", body);
          const status = await acknowledgement(response);
          if (response.status !== 200 || (status !== "accepted" && status !== "duplicate"))
            queue.interrupt();
        } else {
          if (end > start) {
            start = end;
            monotonic = now;
          }
          queue.interrupt();
        }
      }

      if (ping && performance.now() >= probeDue) {
        const before = performance.now();
        probeDue = before + PROBE_MS;
        let ok = false;
        try {
          const reply = await fetch(new URL(`${INTERNAL}/ping`, ping), {
            headers: { [OPERATIONAL_HEALTH_PROBE_HEADER]: sink.probeProof },
            cache: "no-store",
            redirect: "error",
            signal: AbortSignal.timeout(2_000),
          });
          ok =
            reply.status === 204 &&
            reply.headers.get(OPERATIONAL_HEALTH_PROBE_HEADER) === replyProof(sink.probeProof);
          await reply.body?.cancel().catch(() => undefined);
        } catch {
          // Fixed probe result only; network errors can contain host values.
        }
        recordProbe(sink, before, ok);
      }
    } catch {
      queue.interrupt();
    }
    schedule(active ? Math.max(0, SLICE_MS - (performance.now() - lastTick)) : 1_100);
  }

  schedule(0);
}

function replyProof(proof: string): string {
  return createHash("sha256").update(proof).digest("hex");
}

export function ownProbeReply(request: Request): string | null {
  const proof = operationalObservations()?.probeProof;
  const value = request.headers.get(OPERATIONAL_HEALTH_PROBE_HEADER);
  const matches =
    proof !== undefined &&
    value !== null &&
    /^[a-f0-9]{64}$/.test(value) &&
    timingSafeEqual(Buffer.from(value), Buffer.from(proof));
  return matches ? replyProof(proof) : null;
}
