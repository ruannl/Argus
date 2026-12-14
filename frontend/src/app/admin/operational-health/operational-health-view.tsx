"use client";

import { useEffect, useRef, useState } from "react";
import { categories, isSnapshot, operations, type Snapshot, windows } from "./contract";
import {
  isSessionChangeSignal,
  SESSION_CHANGE_CHANNEL,
  SESSION_CHANGE_EVENT,
  SESSION_CHANGE_SIGNAL,
} from "@/lib/session-change-signal";

type Source = Snapshot["sources"][number];
type Filters = {
  window: string;
  service: string;
  operation: string;
  category: string;
  cursor: string;
};
type Result = Snapshot | "loading" | "denied" | "unavailable" | "session_changed";
const initial = { window: "1h", service: "", operation: "", category: "", cursor: "" };
const card = "mt-3 rounded-lg border border-[var(--line)] p-3";
const heading = "mt-6 text-xl font-bold";

function stale(asOf: string, time: string) {
  return Date.parse(asOf) - Date.parse(time) > 120000;
}

function describeProbe(probe: Source["http"], asOf: string) {
  if (!probe) return "Missing — never observed in retained history";
  const result = probe.outcome === "success" ? "Responded" : "Failed";
  return `${stale(asOf, probe.observed_at) ? "Stale · " : ""}${result} · ${probe.duration_ms} ms · ${probe.observed_at}`;
}

function intervalLabel(kind: string) {
  const name = kind.replace(/^extra_/, "");
  const label = name === "zero_traffic" ? "No traffic" : name.replaceAll("_", " ");
  return kind === name ? label : `Outside roster · ${label}`;
}

type ReportProps = {
  data: Snapshot;
  expanded: ReadonlySet<string>;
  toggle: (key: string, open: boolean) => void;
};

function Sources({ data, expanded, toggle }: ReportProps) {
  const partial = data.sources.some(
    (source) =>
      source.roster !== "expected" ||
      source.collection !== "reported" ||
      !source.last_observed ||
      stale(data.as_of, source.last_observed) ||
      !source.http ||
      stale(data.as_of, source.http.observed_at) ||
      (source.service === "backend" &&
        (!source.database || stale(data.as_of, source.database.observed_at))) ||
      source.intervals.some(
        (span) => !["covered", "zero_traffic", "roster_change"].includes(span.kind),
      ),
  );
  return (
    <section>
      <h2 className={heading}>Sources and coverage</h2>
      <p>
        {data.membership !== "known" || !data.sources.length
          ? "Coverage unknown"
          : partial
            ? "Partial coverage"
            : "Covered interval"}{" "}
        · Inventory: {data.membership}
      </p>
      <p>Probes show individual round trips, not overall availability. Unsealed time is unknown.</p>
      {data.sources.map((source) => (
        <article key={`${source.service}:${source.instance}`} className={card}>
          <h3 className="font-bold">
            {source.service} · {source.instance}
          </h3>
          <p>
            Roster: {source.roster} · Collection: {source.collection.replaceAll("_", " ")}
          </p>
          <p>
            Last sealed:{" "}
            {!source.last_observed
              ? "Missing"
              : `${stale(data.as_of, source.last_observed) ? "Stale · " : ""}${source.last_observed}`}
          </p>
          <p>Application: {describeProbe(source.http, data.as_of)}</p>
          {source.service === "backend" && (
            <p>Database: {describeProbe(source.database, data.as_of)}</p>
          )}
          <details
            className="mt-2"
            open={expanded.has(`${source.service}:${source.instance}`)}
            onToggle={(event) =>
              toggle(`${source.service}:${source.instance}`, event.currentTarget.open)
            }
          >
            <summary className="cursor-pointer font-bold focus-visible:outline-2">
              Intervals ·{" "}
              {[...new Set(source.intervals.map((span) => intervalLabel(span.kind)))].join(", ")}
            </summary>
            <ul className="max-h-64 overflow-y-auto">
              {source.intervals.map((span, i) => (
                <li key={i}>
                  {intervalLabel(span.kind)} · {span.start} – {span.end}
                </li>
              ))}
            </ul>
          </details>
        </article>
      ))}
    </section>
  );
}

function Report({ data, expanded, toggle }: ReportProps) {
  const imports = data.imports;
  const history =
    data.sources.some((source) => source.last_observed) ||
    data.metrics.length ||
    data.failures.length;
  const importCoverage = data.sources.some(
    (source) =>
      source.service === "backend" &&
      source.intervals.some((span) => ["covered", "zero_traffic"].includes(span.kind)),
  );
  return (
    <>
      <p className="mt-4">
        Deployment: {data.deployment} · As of {data.as_of}
      </p>
      <p>
        Window (UTC): {data.from} – {data.to} (end excluded)
      </p>
      {!history && <p className={card}>No history. Earlier activity is unknown.</p>}
      <Sources data={data} expanded={expanded} toggle={toggle} />
      <section>
        <h2 className={heading}>Observed operations</h2>
        <p>
          Each boundary counts its own attempts, not unique user actions. Service totals include the
          instance rows. Missing time is not counted.
        </p>
        {!data.metrics.length && <p>No operation samples. Failure rate and p95 unknown.</p>}
        {data.metrics.map((row) => (
          <article
            className={card}
            key={`${row.service}:${row.instance ?? ""}:${row.boundary}:${row.operation}`}
          >
            <h3 className="font-bold">
              {row.operation} · {row.service} · {row.instance ?? "All instances"}
            </h3>
            <p>
              {row.boundary.replaceAll("_", " ")} · {row.first_observed} – {row.last_observed}
            </p>
            <p>
              {row.total} attempts · {row.completed} completed · {row.failures} system failures ·
              Rate:{" "}
              {row.failure_rate === null
                ? "Unknown"
                : `${Number((row.failure_rate * 100).toPrecision(4))}%`}
            </p>
            <p>
              p95: {row.p95_ms === null ? "Unknown" : `${row.p95_ms} ms`} · {row.samples} duration
              samples
            </p>
            <p>
              Expected refusals: validation {row.validation}, access {row.access}, lifecycle{" "}
              {row.lifecycle}, rate limit {row.rate_limit}
            </p>
            <p>
              Cancelled {row.cancelled} · Unknown completion {row.unknown}
            </p>
          </article>
        ))}
      </section>
      <section>
        <h2 className={heading}>Backend imports</h2>
        <p>
          Observed only. Preparation is not a commit. A failed response after commit is not a failed
          import.
        </p>
        {!importCoverage && !Object.values(imports).some(Boolean) ? (
          <p>Import activity unknown.</p>
        ) : (
          <ul className={card}>
            <li>
              Inspected: {imports.inspected} · Prepared: {imports.prepared}
            </li>
            <li>First successful commits: {imports.first_commits}</li>
            <li>Replayed commit attempts: {imports.replays}</li>
            <li>Expected rejections: {imports.rejections}</li>
            <li>Import system failures: {imports.failures}</li>
            <li>Unconfirmed outcomes: {imports.unconfirmed}</li>
          </ul>
        )}
      </section>
      <section>
        <h2 className={heading}>Recent system failures</h2>
        {!data.failures.length && <p>No matching observations on this page.</p>}
        {data.failures.map((row, i) => (
          <article key={i} className={card}>
            <h3 className="font-bold">
              {row.operation} · {row.category.replaceAll("_", " ")}
            </h3>
            <p>
              {row.observed_at} · {row.service} · {row.instance} ·{" "}
              {row.boundary.replaceAll("_", " ")}
            </p>
            <p>
              System failure · Status: {row.status ?? "Unknown"} · Duration:{" "}
              {row.duration_ms === null ? "Unknown" : `${row.duration_ms} ms`}
            </p>
            {row.correlation_ref && <p>Correlation: {row.correlation_ref}</p>}
          </article>
        ))}
      </section>
    </>
  );
}

export default function OperationalHealthView() {
  const [filters, setFilters] = useState<Filters>(initial);
  const [result, setResult] = useState<Result>("loading");
  const [expanded, setExpanded] = useState(new Set<string>());
  function toggle(key: string, open: boolean) {
    setExpanded((current) => {
      if (current.has(key) === open) return current;
      const next = new Set(current);
      if (open) next.add(key);
      else next.delete(key);
      return next;
    });
  }
  const waitingForSession = useRef(false);
  function change(update: Partial<Filters>) {
    setResult(waitingForSession.current ? "session_changed" : "loading");
    setFilters({ ...filters, cursor: "", ...update });
  }
  useEffect(() => {
    let active: AbortController | undefined;
    let suspended = document.hidden || waitingForSession.current;
    function clear(next: "loading" | "session_changed" = "loading") {
      active?.abort();
      active = undefined;
      setResult(next);
    }
    async function read() {
      if (suspended || waitingForSession.current || active) return;
      const request = new AbortController();
      active = request;
      setResult("loading");
      const params = new URLSearchParams();
      for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
      const timeout = window.setTimeout(() => request.abort(), 5000);
      try {
        const response = await fetch(`/admin/operational-health/data?${params}`, {
          cache: "no-store",
          redirect: "error",
          signal: request.signal,
        });
        const snapshot: unknown = response.ok ? await response.json() : null;
        if (active !== request) return;
        if (request.signal.aborted) {
          setResult("unavailable");
          return;
        }
        setResult(
          response.status === 401 || response.status === 403
            ? "denied"
            : isSnapshot(snapshot) && snapshot.window === filters.window
              ? snapshot
              : "unavailable",
        );
      } catch {
        if (active === request) setResult("unavailable");
      } finally {
        window.clearTimeout(timeout);
        if (active === request) active = undefined;
      }
    }
    function suspend() {
      suspended = true;
      clear();
    }
    function restore() {
      if (waitingForSession.current) {
        suspended = document.hidden;
        clear("session_changed");
        return;
      }

      clear();
      suspended = document.hidden;
      void read();
    }
    function receiveSessionChange(value: unknown) {
      if (!isSessionChangeSignal(value)) return;

      if (value === SESSION_CHANGE_SIGNAL.invalidated) {
        waitingForSession.current = true;
        suspended = true;
        clear("session_changed");
        return;
      }

      waitingForSession.current = false;
      restore();
    }
    function receiveSessionMessage(event: MessageEvent<unknown>) {
      receiveSessionChange(event.data);
    }
    function receiveLocalSessionMessage(event: Event) {
      if (event instanceof CustomEvent) receiveSessionChange(event.detail);
    }
    const authChannel =
      typeof BroadcastChannel === "function" ? new BroadcastChannel("next-auth") : null;
    const sessionChannel =
      typeof BroadcastChannel === "function" ? new BroadcastChannel(SESSION_CHANGE_CHANNEL) : null;
    authChannel?.addEventListener("message", restore);
    sessionChannel?.addEventListener("message", receiveSessionMessage);
    window.addEventListener(SESSION_CHANGE_EVENT, receiveLocalSessionMessage);
    window.addEventListener("pagehide", suspend);
    window.addEventListener("pageshow", restore);
    window.addEventListener("focus", restore);
    document.addEventListener("visibilitychange", restore);
    const timer = window.setInterval(() => void read(), 15000);
    void read();
    return () => {
      active?.abort();
      active = undefined;
      window.clearInterval(timer);
      authChannel?.removeEventListener("message", restore);
      sessionChannel?.removeEventListener("message", receiveSessionMessage);
      window.removeEventListener(SESSION_CHANGE_EVENT, receiveLocalSessionMessage);
      window.removeEventListener("pagehide", suspend);
      window.removeEventListener("pageshow", restore);
      window.removeEventListener("focus", restore);
      document.removeEventListener("visibilitychange", restore);
      authChannel?.close();
      sessionChannel?.close();
    };
  }, [filters]);

  const data = typeof result === "object" ? result : null;
  function select(key: keyof Filters, label: string, options: readonly string[]) {
    return (
      <label className="grid min-w-0 gap-1 font-bold">
        {label}
        <select
          className="min-h-11 w-full min-w-0 rounded border bg-[var(--surface)] p-2"
          value={filters[key]}
          onChange={(event) => change({ [key]: event.target.value })}
        >
          {key !== "window" && <option value="">All</option>}
          {options.map((value) => (
            <option key={value} value={value}>
              {value}
            </option>
          ))}
        </select>
      </label>
    );
  }
  return (
    <div className="mt-5 space-y-3">
      <p>Refreshes every 15 seconds. Filters narrow failures only.</p>
      <div className="grid gap-3 sm:grid-cols-2">
        {select("window", "Window", windows)}
        {select("service", "Failure service", ["frontend", "backend"])}
        {select("operation", "Failure operation", operations)}
        {select("category", "Failure category", categories)}
      </div>
      <button className="admin-secondary-action" type="button" onClick={() => change({})}>
        {filters.cursor ? "Latest failures" : "Refresh"}
      </button>
      <p role="status">
        {result === "loading"
          ? "Loading operational health…"
          : result === "denied"
            ? "Administrator access denied."
            : result === "unavailable"
              ? "Telemetry unavailable."
              : result === "session_changed"
                ? "Session changed. Sign in again to refresh this view."
                : "Updated"}
      </p>
      {data && <Report data={data} expanded={expanded} toggle={toggle} />}
      {data?.next_cursor && (
        <button
          className="admin-secondary-action"
          type="button"
          onClick={() => change({ cursor: data.next_cursor! })}
        >
          Older failures
        </button>
      )}
    </div>
  );
}
