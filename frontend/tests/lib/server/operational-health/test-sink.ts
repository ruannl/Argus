import { vi } from "vitest";
import {
  installObservations,
  type Observation,
} from "@/lib/server/operational-health/observations";

export function observationSink() {
  vi.stubGlobal("argusOperationalHealth", undefined);
  const events: Observation[] = [];
  const interrupt = vi.fn();
  installObservations({
    probeProof: "a".repeat(64),
    record: (event) => events.push(event),
    interrupt,
  });
  return { events, interrupt, restore: () => vi.unstubAllGlobals() };
}
