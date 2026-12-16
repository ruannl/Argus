"use client";

import { Fragment, useEffect, useRef, useState } from "react";
import SectionTabs from "@/components/section-tabs";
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
type Tone = "neutral" | "success" | "warning" | "danger";
const initial = { window: "1h", service: "", operation: "", category: "", cursor: "" };
const DEFAULT_AUTO_REFRESH_MS = 15000;
const autoRefreshChoices = [
  { value: 15000, label: "15 seconds" },
  { value: 30000, label: "30 seconds" },
  { value: 60000, label: "1 minute" },
  { value: 300000, label: "5 minutes" },
  { value: 0, label: "Off" },
] as const;
const card = "mt-3 rounded-lg border border-[var(--line)] p-3";
const heading = "mt-6 text-xl font-bold";
const tableWrapper = "mt-3 overflow-x-auto rounded-lg border border-[var(--line)]";
const table = "w-full border-collapse text-left text-sm";
const tableHead = "bg-[var(--surface-elevated)]";
const tableHeading =
  "px-3 py-2 text-xs font-semibold tracking-[0.06em] whitespace-nowrap text-muted uppercase";
const tableCell = "border-t border-[var(--line)] px-3 py-2 align-top";
const toneClasses: Record<Tone, string> = {
  neutral: "",
  success: "font-semibold text-status-active",
  warning: "font-semibold text-warning-ink",
  danger: "font-semibold text-[var(--danger-ink)]",
};

const sastFormatter = new Intl.DateTimeFormat("en-GB", {
  timeZone: "Africa/Johannesburg",
  year: "numeric",
  month: "2-digit",
  day: "2-digit",
  hour: "2-digit",
  minute: "2-digit",
  second: "2-digit",
  hourCycle: "h23",
});

function formatSast(value: string): string {
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return value;
  const parts = sastFormatter.formatToParts(new Date(timestamp));
  const part = (type: Intl.DateTimeFormatPartTypes) =>
    parts.find((item) => item.type === type)?.value ?? "";
  return `${part("year")}-${part("month")}-${part("day")} ${part("hour")}:${part("minute")}:${part("second")} SAST`;
}

function outcomeTone(row: Snapshot["metrics"][number]): Tone {
  if (row.failures > 0) return "danger";
  if (row.total === 0) return "neutral";
  return row.completed === row.total ? "success" : "warning";
}

function stale(asOf: string, time: string) {
  return Date.parse(asOf) - Date.parse(time) > 120000;
}

type ProbeDescription = {
  label: string;
  details: string | null;
  tone: Tone;
};

function describeProbe(probe: Source["http"], asOf: string): ProbeDescription {
  if (!probe) {
    return {
      label: "Missing",
      details: "Never observed in retained history",
      tone: "warning",
    };
  }

  const isStale = stale(asOf, probe.observed_at);
  return {
    label: `${isStale ? "Stale · " : ""}${probe.outcome === "success" ? "Responded" : "Failed"}`,
    details: `${probe.duration_ms} ms · ${formatSast(probe.observed_at)}`,
    tone: probe.outcome === "system_failure" ? "danger" : isStale ? "warning" : "success",
  };
}

function ProbeValue({ probe, asOf }: { probe: Source["http"]; asOf: string }) {
  const description = describeProbe(probe, asOf);
  return (
    <div>
      <span className={toneClasses[description.tone]}>{description.label}</span>{" "}
      {description.details && (
        <span className="block text-xs text-muted">{description.details}</span>
      )}
    </div>
  );
}

function intervalLabel(kind: string) {
  const name = kind.replace(/^extra_/, "");
  const label = name === "zero_traffic" ? "No traffic" : name.replaceAll("_", " ");
  return kind === name ? label : `Outside roster · ${label}`;
}

function intervalTone(kind: string): Tone {
  if (kind.startsWith("extra_")) return "warning";
  if (kind === "covered") return "success";
  if (kind === "zero_traffic" || kind === "roster_change" || kind === "no_history") {
    return "neutral";
  }
  if (kind === "gap" || kind === "epoch_change_gap" || kind === "overlapping") {
    return "danger";
  }
  return "warning";
}

const intervalPriority: Record<string, number> = {
  covered: 1,
  zero_traffic: 2,
  no_history: 3,
  unknown: 4,
  unsealed: 5,
  partial: 6,
  gap: 7,
  epoch_change_gap: 8,
  overlapping: 9,
  roster_change: 10,
};

function intervalRank(kind: string): number {
  const name = kind.replace(/^extra_/, "");
  return (intervalPriority[name] ?? 5) + (kind.startsWith("extra_") ? 100 : 0);
}

function intervalBackground(kind: string): string {
  switch (kind.replace(/^extra_/, "")) {
    case "covered":
      return "var(--status-active)";
    case "zero_traffic":
      return "var(--muted)";
    case "partial":
      return "var(--warning-ink)";
    case "unsealed":
      return "repeating-linear-gradient(135deg, var(--warning-ink) 0 3px, var(--surface) 3px 6px)";
    case "no_history":
      return "repeating-linear-gradient(135deg, var(--faint) 0 3px, var(--surface-elevated) 3px 6px)";
    case "unknown":
      return "var(--faint)";
    case "gap":
      return "var(--danger-ink)";
    case "epoch_change_gap":
      return "repeating-linear-gradient(135deg, var(--danger-ink) 0 3px, var(--surface) 3px 6px)";
    case "overlapping":
      return "repeating-linear-gradient(45deg, var(--danger-ink) 0 2px, var(--surface) 2px 5px, var(--danger-ink) 5px 7px, var(--surface) 7px 10px)";
    case "roster_change":
      return "var(--ink)";
    default:
      return "var(--warning-ink)";
  }
}

function formatDuration(milliseconds: number): string {
  if (milliseconds <= 0) return "0s";
  const seconds = Math.round(milliseconds / 1000);
  if (seconds === 0) return "<1s";
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) {
    return seconds % 60 ? `${minutes}m ${seconds % 60}s` : `${minutes}m`;
  }
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return minutes % 60 ? `${hours}h ${minutes % 60}m` : `${hours}h`;
  const days = Math.floor(hours / 24);
  return hours % 24 ? `${days}d ${hours % 24}h` : `${days}d`;
}

type TimelineSegment = {
  kind: string;
  startMs: number;
  endMs: number;
  left: number;
  width: number;
};

type TimelineMarker = {
  kind: string;
  atMs: number;
  left: number;
};

type TimelineSummary = {
  kind: string;
  durationMs: number;
};

type CoverageTimelineData = {
  segments: TimelineSegment[];
  markers: TimelineMarker[];
  summary: TimelineSummary[];
};

function buildCoverageTimeline(
  intervals: Source["intervals"],
  from: string,
  to: string,
): CoverageTimelineData {
  const windowStart = Date.parse(from);
  const windowEnd = Date.parse(to);
  const windowDuration = windowEnd - windowStart;
  if (
    intervals.length === 0 ||
    !Number.isFinite(windowStart) ||
    !Number.isFinite(windowEnd) ||
    windowDuration <= 0
  ) {
    return { segments: [], markers: [], summary: [] };
  }

  const events: { at: number; kind: string; delta: number }[] = [];
  const markers: TimelineMarker[] = [];
  for (const span of intervals) {
    const rawStart = Date.parse(span.start);
    const rawEnd = Date.parse(span.end);
    if (!Number.isFinite(rawStart) || !Number.isFinite(rawEnd)) continue;
    if (rawEnd <= rawStart) {
      if (
        span.kind.replace(/^extra_/, "") === "roster_change" &&
        rawStart >= windowStart &&
        rawStart <= windowEnd
      ) {
        markers.push({
          kind: span.kind,
          atMs: rawStart,
          left: ((rawStart - windowStart) / windowDuration) * 100,
        });
      }
      continue;
    }
    const start = Math.max(windowStart, rawStart);
    const end = Math.min(windowEnd, rawEnd);
    if (end <= start) continue;
    events.push({ at: start, kind: span.kind, delta: 1 });
    events.push({ at: end, kind: span.kind, delta: -1 });
  }
  if (events.length === 0) {
    return { segments: [], markers, summary: [] };
  }
  events.sort((left, right) => left.at - right.at);

  const active = new Map<string, number>();
  const rawSegments: { kind: string; startMs: number; endMs: number }[] = [];
  function addSegment(startMs: number, endMs: number, kind: string) {
    if (endMs <= startMs) return;
    const last = rawSegments[rawSegments.length - 1];
    if (last && last.kind === kind && last.endMs === startMs) last.endMs = endMs;
    else rawSegments.push({ kind, startMs, endMs });
  }
  function activeKind(): string | null {
    let best: string | null = null;
    for (const [kind, count] of active) {
      if (count <= 0) continue;
      if (best === null || intervalRank(kind) > intervalRank(best)) best = kind;
    }
    return best;
  }

  let cursor = windowStart;
  let current: string | null = null;
  let index = 0;
  while (index < events.length) {
    const at = events[index].at;
    if (at > cursor) addSegment(cursor, at, current ?? "unknown");
    while (index < events.length && events[index].at === at) {
      const event = events[index++];
      active.set(event.kind, (active.get(event.kind) ?? 0) + event.delta);
    }
    current = activeKind();
    cursor = at;
  }
  if (cursor < windowEnd) addSegment(cursor, windowEnd, current ?? "unknown");

  const summary: TimelineSummary[] = [];
  for (const segment of rawSegments) {
    const durationMs = segment.endMs - segment.startMs;
    const existing = summary.find((item) => item.kind === segment.kind);
    if (existing) existing.durationMs += durationMs;
    else summary.push({ kind: segment.kind, durationMs });
  }
  return {
    segments: rawSegments.map((segment) => ({
      ...segment,
      left: ((segment.startMs - windowStart) / windowDuration) * 100,
      width: ((segment.endMs - segment.startMs) / windowDuration) * 100,
    })),
    markers,
    summary,
  };
}

const statusPill =
  "inline-flex items-center whitespace-nowrap rounded-full border px-2 py-0.5 text-xs";
const statusPillTone: Record<Tone, string> = {
  neutral: "border-[var(--line)] bg-[var(--surface-elevated)] text-muted",
  success: "border-[var(--status-active)] bg-[var(--surface)] text-status-active",
  warning: "border-[var(--warning-line)] bg-[var(--warning-soft)] text-warning-ink",
  danger: "border-[var(--danger-line)] bg-[var(--danger-soft)] text-[var(--danger-ink)]",
};

type SourcesProps = {
  data: Snapshot;
  expanded: ReadonlySet<string>;
  toggle: (key: string, open: boolean) => void;
};

type ReportProps = {
  data: Snapshot | null;
  initialTab: string;
  expanded: ReadonlySet<string>;
  toggle: (key: string, open: boolean) => void;
};

function CoverageTimeline({
  source,
  from,
  to,
  expanded,
  toggle,
}: {
  source: Source;
  from: string;
  to: string;
  expanded: boolean;
  toggle: (open: boolean) => void;
}) {
  const timeline = buildCoverageTimeline(source.intervals, from, to);
  const kinds = [...new Set(source.intervals.map((span) => span.kind))];
  const ledgerId = `intervals-${source.service}-${source.instance}`.replace(/[^A-Za-z0-9_-]/g, "-");
  const summaryText = timeline.summary
    .map((item) => `${intervalLabel(item.kind)} ${formatDuration(item.durationMs)}`)
    .join(", ");
  const markerText =
    timeline.markers.length > 0
      ? `; ${timeline.markers.length} roster ${timeline.markers.length === 1 ? "change" : "changes"}`
      : "";
  const ariaLabel =
    timeline.segments.length > 0
      ? `Coverage for ${source.service} ${source.instance} from ${formatSast(from)} to ${formatSast(to)}: ${summaryText}${markerText}`
      : `No coverage intervals for ${source.service} ${source.instance}`;

  return (
    <>
      {timeline.segments.length > 0 ? (
        <div
          aria-label={ariaLabel}
          className="relative h-3.5 w-full min-w-[13rem] overflow-hidden rounded-full border border-[var(--line)] bg-[var(--surface-elevated)]"
          role="img"
        >
          {timeline.segments.map((segment) => (
            <span
              aria-hidden="true"
              className="absolute inset-y-0"
              key={`${segment.kind}:${segment.startMs}:${segment.endMs}`}
              style={{
                background: intervalBackground(segment.kind),
                left: `${segment.left}%`,
                minWidth: segment.width < 0.5 ? "1px" : undefined,
                width: `${Math.max(segment.width, 0)}%`,
              }}
              title={`${intervalLabel(segment.kind)} · ${formatSast(new Date(segment.startMs).toISOString())} – ${formatSast(new Date(segment.endMs).toISOString())} · ${formatDuration(segment.endMs - segment.startMs)}`}
            />
          ))}
          {timeline.markers.map((marker, index) => (
            <span
              aria-hidden="true"
              className="absolute inset-y-0 w-0.5 -translate-x-1/2 bg-[var(--ink)]"
              key={`${marker.kind}:${marker.atMs}:${index}`}
              style={{ left: `${marker.left}%` }}
              title={`${intervalLabel(marker.kind)} · ${formatSast(new Date(marker.atMs).toISOString())}`}
            />
          ))}
        </div>
      ) : (
        <span className="text-xs text-muted">No interval data</span>
      )}
      {timeline.summary.length > 0 && (
        <div className="mt-1 flex flex-wrap gap-x-2 gap-y-0.5 text-[0.6875rem] leading-4 text-muted">
          {timeline.summary.map((item) => (
            <span className="inline-flex items-center gap-1 whitespace-nowrap" key={item.kind}>
              <span
                aria-hidden="true"
                className="inline-block h-2 w-2 shrink-0 rounded-full border border-[var(--line)]"
                style={{ background: intervalBackground(item.kind) }}
              />
              {intervalLabel(item.kind)} {formatDuration(item.durationMs)}
            </span>
          ))}
        </div>
      )}
      {source.intervals.length > 0 && (
        <button
          aria-controls={expanded ? ledgerId : undefined}
          aria-expanded={expanded}
          className="mt-1.5 inline-flex max-w-full items-start gap-1 rounded-sm bg-transparent p-0 text-left text-xs font-semibold text-[var(--accent-text)] transition-colors hover:text-[var(--accent-hover)] focus-visible:outline-2 focus-visible:outline-offset-2"
          onClick={() => toggle(!expanded)}
          type="button"
        >
          <svg
            aria-hidden="true"
            className={`mt-0.5 h-3 w-3 shrink-0 transition-transform ${expanded ? "rotate-90" : ""}`}
            fill="currentColor"
            viewBox="0 0 12 12"
          >
            <path d="M4 2.25 8 6l-4 3.75V2.25Z" />
          </svg>
          <span className="min-w-0 break-words">
            Intervals · {kinds.map(intervalLabel).join(", ")}
          </span>
        </button>
      )}
    </>
  );
}

function IntervalLedger({ id, source }: { id: string; source: Source }) {
  const intervals = [...source.intervals].sort(
    (left, right) =>
      Date.parse(left.start) - Date.parse(right.start) ||
      Date.parse(left.end) - Date.parse(right.end) ||
      intervalLabel(left.kind).localeCompare(intervalLabel(right.kind)),
  );
  return (
    <div className="overflow-x-auto" id={id}>
      <table
        aria-label={`Intervals for ${source.service} ${source.instance}`}
        className="w-full min-w-[42rem] border-collapse text-left text-xs"
      >
        <caption className="sr-only">
          Coverage intervals for {source.service} {source.instance} in SAST, with state, start, end
          and duration columns.
        </caption>
        <thead>
          <tr className="border-b border-[var(--line)] text-muted">
            <th className="px-2 py-1.5 font-semibold" scope="col">
              State
            </th>
            <th className="px-2 py-1.5 font-semibold" scope="col">
              From (SAST)
            </th>
            <th className="px-2 py-1.5 font-semibold" scope="col">
              To (SAST)
            </th>
            <th className="px-2 py-1.5 font-semibold" scope="col">
              Duration
            </th>
          </tr>
        </thead>
        <tbody>
          {intervals.map((span, index) => (
            <tr
              className="border-t border-[var(--line)] align-top"
              key={`${span.kind}:${span.start}:${span.end}:${index}`}
            >
              <th className="px-2 py-1.5 font-semibold" scope="row">
                <span className="inline-flex items-center gap-1.5">
                  <span
                    aria-hidden="true"
                    className="inline-block h-2.5 w-3.5 shrink-0 rounded-sm border border-[var(--line)]"
                    style={{ background: intervalBackground(span.kind) }}
                  />
                  <span className={toneClasses[intervalTone(span.kind)]}>
                    {intervalLabel(span.kind)}
                  </span>
                </span>
              </th>
              <td className="whitespace-nowrap px-2 py-1.5 tabular-nums">
                {formatSast(span.start)}
              </td>
              <td className="whitespace-nowrap px-2 py-1.5 tabular-nums">{formatSast(span.end)}</td>
              <td className="whitespace-nowrap px-2 py-1.5 tabular-nums">
                {formatDuration(Date.parse(span.end) - Date.parse(span.start))}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function Sources({ data, expanded, toggle }: SourcesProps) {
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
  const coverage =
    data.membership !== "known" || !data.sources.length
      ? "Coverage unknown"
      : partial
        ? "Partial coverage"
        : "Covered interval";
  const coverageTone: Tone = coverage === "Covered interval" ? "success" : "warning";
  const legendKinds = Array.from(
    new Set(data.sources.flatMap((source) => source.intervals.map((span) => span.kind))),
  ).sort(
    (left, right) =>
      intervalRank(left) - intervalRank(right) ||
      intervalLabel(left).localeCompare(intervalLabel(right)),
  );
  return (
    <section>
      <h2 className={heading}>Sources and coverage</h2>
      <p>
        <span className={toneClasses[coverageTone]}>{coverage}</span> · Inventory:{" "}
        <span className={toneClasses[data.membership === "known" ? "success" : "warning"]}>
          {data.membership}
        </span>
      </p>
      <p>
        Coverage timelines span the window from left to right; expand intervals for exact
        boundaries. Probes show individual round trips, not overall availability. Unsealed time is
        unknown.
      </p>
      <div className={tableWrapper}>
        <table aria-label="Sources and coverage" className={`${table} min-w-[82rem]`}>
          <caption className="sr-only">
            One row per expected or observed source, with roster, collection, coverage timeline,
            last sealed time, application probe and database probe columns. Each coverage timeline
            spans the report window from left to right.
          </caption>
          <thead className={tableHead}>
            <tr>
              <th className={tableHeading} scope="col">
                Source
              </th>
              <th className={tableHeading} scope="col">
                Roster
              </th>
              <th className={tableHeading} scope="col">
                Collection
              </th>
              <th className={tableHeading} scope="col">
                Coverage timeline
              </th>
              <th className={tableHeading} scope="col">
                Last sealed (SAST)
              </th>
              <th className={tableHeading} scope="col">
                Application probe
              </th>
              <th className={tableHeading} scope="col">
                Database probe
              </th>
            </tr>
          </thead>
          <tbody>
            {data.sources.map((source) => {
              const sourceKey = `${source.service}:${source.instance}`;
              const isExpanded = expanded.has(sourceKey);
              const ledgerId = `intervals-${source.service}-${source.instance}`.replace(
                /[^A-Za-z0-9_-]/g,
                "-",
              );
              const lastObservedTone: Tone =
                !source.last_observed || stale(data.as_of, source.last_observed)
                  ? "warning"
                  : "success";
              const rosterTone: Tone = source.roster === "expected" ? "success" : "warning";
              const collectionTone: Tone = source.collection === "reported" ? "success" : "warning";
              return (
                <Fragment key={sourceKey}>
                  <tr>
                    <th className={`${tableCell} whitespace-nowrap`} scope="row">
                      <span className="block font-bold">{source.service}</span>{" "}
                      <span className="block text-xs font-normal text-muted">
                        {source.instance}
                      </span>
                    </th>
                    <td className={tableCell}>
                      <span className={`${statusPill} ${statusPillTone[rosterTone]}`}>
                        {source.roster}
                      </span>
                    </td>
                    <td className={tableCell}>
                      <span className={`${statusPill} ${statusPillTone[collectionTone]}`}>
                        {source.collection.replaceAll("_", " ")}
                      </span>
                    </td>
                    <td className={`${tableCell} min-w-[18rem]`}>
                      <CoverageTimeline
                        expanded={isExpanded}
                        from={data.from}
                        source={source}
                        to={data.to}
                        toggle={(open) => toggle(sourceKey, open)}
                      />
                    </td>
                    <td className={`${tableCell} whitespace-nowrap`}>
                      <span className={toneClasses[lastObservedTone]}>
                        {!source.last_observed
                          ? "Missing"
                          : `${stale(data.as_of, source.last_observed) ? "Stale · " : ""}${formatSast(source.last_observed)}`}
                      </span>
                    </td>
                    <td className={`${tableCell} whitespace-nowrap`}>
                      <ProbeValue asOf={data.as_of} probe={source.http} />
                    </td>
                    <td className={`${tableCell} whitespace-nowrap`}>
                      {source.service === "backend" ? (
                        <ProbeValue asOf={data.as_of} probe={source.database} />
                      ) : (
                        <span className="text-muted">—</span>
                      )}
                    </td>
                  </tr>
                  {isExpanded && source.intervals.length > 0 && (
                    <tr className="bg-[var(--surface-elevated)]">
                      <td className={tableCell} colSpan={7}>
                        <IntervalLedger id={ledgerId} source={source} />
                      </td>
                    </tr>
                  )}
                </Fragment>
              );
            })}
          </tbody>
        </table>
      </div>
      {legendKinds.length > 0 && (
        <div
          aria-label="Coverage interval states"
          className="mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted"
          role="group"
        >
          <span className="font-semibold text-ink">Interval states</span>
          {legendKinds.map((kind) => (
            <span className="inline-flex items-center gap-1.5" key={kind}>
              <span
                aria-hidden="true"
                className="inline-block h-2.5 w-3.5 shrink-0 rounded-sm border border-[var(--line)]"
                style={{ background: intervalBackground(kind) }}
              />
              <span>{intervalLabel(kind)}</span>
            </span>
          ))}
        </div>
      )}
    </section>
  );
}

const METRICS_PAGE_SIZE = 10;

function OperationsTable({ rows }: { rows: Snapshot["metrics"] }) {
  const ordered = [...rows].sort(
    (left, right) =>
      Date.parse(right.last_observed) - Date.parse(left.last_observed) ||
      Date.parse(right.first_observed) - Date.parse(left.first_observed) ||
      left.operation.localeCompare(right.operation) ||
      left.service.localeCompare(right.service) ||
      left.boundary.localeCompare(right.boundary) ||
      (left.instance ?? "").localeCompare(right.instance ?? ""),
  );
  const [page, setPage] = useState(0);
  const pageCount = Math.max(1, Math.ceil(ordered.length / METRICS_PAGE_SIZE));
  const currentPage = Math.min(page, pageCount - 1);
  const start = currentPage * METRICS_PAGE_SIZE;
  const visible = ordered.slice(start, start + METRICS_PAGE_SIZE);

  return (
    <>
      <div className={tableWrapper}>
        <table aria-label="Observed operations" className={`${table} min-w-[76rem]`}>
          <caption className="sr-only">
            One row per service, instance, boundary and operation, sorted by the newest window
            first, with attempt, completion, failure, rate, latency, refusal and incomplete outcome
            columns.
          </caption>
          <thead className={tableHead}>
            <tr>
              {(
                [
                  ["Window (SAST)", "descending"],
                  ["Operation", undefined],
                  ["Source", undefined],
                  ["Boundary", undefined],
                  ["Attempts", undefined],
                  ["Completed", undefined],
                  ["Failures", undefined],
                  ["Rate", undefined],
                  ["p95 / samples", undefined],
                  ["Expected refusals", undefined],
                  ["Cancelled / unknown", undefined],
                ] as const
              ).map(([label, sort]) => (
                <th aria-sort={sort ?? undefined} className={tableHeading} key={label} scope="col">
                  {label}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {visible.map((row) => {
              const tone = outcomeTone(row);
              return (
                <tr key={`${row.service}:${row.instance ?? ""}:${row.boundary}:${row.operation}`}>
                  <td className={`${tableCell} whitespace-nowrap`}>
                    <span className="block">{formatSast(row.first_observed)}</span>
                    <span className="block text-xs text-muted">
                      to {formatSast(row.last_observed)}
                    </span>
                  </td>
                  <th className={`${tableCell} whitespace-nowrap`} scope="row">
                    {row.operation}
                  </th>
                  <td className={`${tableCell} whitespace-nowrap`}>
                    <span className="block">{row.service}</span>{" "}
                    <span className="block text-xs text-muted">
                      {row.instance ?? "All instances"}
                    </span>
                  </td>
                  <td className={`${tableCell} whitespace-nowrap`}>
                    {row.boundary.replaceAll("_", " ")}
                  </td>
                  <td className={`${tableCell} tabular-nums`}>{row.total}</td>
                  <td className={`${tableCell} tabular-nums`}>
                    <span className={toneClasses[tone]}>{row.completed}</span>
                  </td>
                  <td className={`${tableCell} tabular-nums`}>
                    <span className={toneClasses[tone]}>{row.failures}</span>
                  </td>
                  <td className={`${tableCell} tabular-nums`}>
                    {row.failure_rate === null ? (
                      <span className={toneClasses[row.total === 0 ? "neutral" : "warning"]}>
                        Unknown
                      </span>
                    ) : (
                      <span className={toneClasses[tone]}>
                        {`${Number((row.failure_rate * 100).toPrecision(4))}%`}
                      </span>
                    )}
                  </td>
                  <td className={`${tableCell} whitespace-nowrap tabular-nums`}>
                    <span className="block">
                      {row.p95_ms === null ? "Unknown" : `${row.p95_ms} ms`}
                    </span>
                    <span className="block text-xs text-muted">{row.samples} samples</span>
                  </td>
                  <td className={`${tableCell} whitespace-nowrap`}>
                    validation {row.validation} · access {row.access} · lifecycle {row.lifecycle} ·
                    rate limit {row.rate_limit}
                  </td>
                  <td className={`${tableCell} whitespace-nowrap`}>
                    Cancelled{" "}
                    <span className={toneClasses[row.cancelled > 0 ? "warning" : "neutral"]}>
                      {row.cancelled}
                    </span>{" "}
                    · Unknown{" "}
                    <span className={toneClasses[row.unknown > 0 ? "warning" : "neutral"]}>
                      {row.unknown}
                    </span>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      <div className="mt-3 flex flex-wrap items-center justify-between gap-3">
        <p aria-live="polite" className="text-sm text-muted">
          Showing {start + 1}–{Math.min(start + METRICS_PAGE_SIZE, ordered.length)} of{" "}
          {ordered.length} operations · Page {currentPage + 1} of {pageCount}
        </p>
        <div className="flex flex-wrap gap-2">
          <button
            className="admin-secondary-action disabled:cursor-not-allowed disabled:opacity-50"
            disabled={currentPage === 0}
            onClick={() => setPage(currentPage - 1)}
            type="button"
          >
            Previous operations page
          </button>
          <button
            className="admin-secondary-action disabled:cursor-not-allowed disabled:opacity-50"
            disabled={currentPage >= pageCount - 1}
            onClick={() => setPage(currentPage + 1)}
            type="button"
          >
            Next operations page
          </button>
        </div>
      </div>
    </>
  );
}

function Report({ data, initialTab, expanded, toggle }: ReportProps) {
  const history =
    data !== null &&
    (data.sources.some((source) => source.last_observed) ||
      data.metrics.length > 0 ||
      data.failures.length > 0);
  const importCoverage =
    data?.sources.some(
      (source) =>
        source.service === "backend" &&
        source.intervals.some((span) => ["covered", "zero_traffic"].includes(span.kind)),
    ) ?? false;
  return (
    <>
      {data && (
        <>
          <p className="mt-4">
            Deployment: {data.deployment} · As of {formatSast(data.as_of)}
          </p>
          <p>
            Window (SAST): {formatSast(data.from)} – {formatSast(data.to)} (end excluded)
          </p>
        </>
      )}
      <div hidden={!data}>
        <SectionTabs
          defaultKey="failures"
          initialTab={initialTab}
          key={initialTab}
          label="Operational health sections"
          tabs={[
            {
              key: "failures",
              label: "Recent system failures",
              panel: data ? (
                <section>
                  <h2 className={heading}>Recent system failures</h2>
                  {!data.failures.length && <p>No matching observations on this page.</p>}
                  {data.failures.map((row, i) => (
                    <article key={i} className={card}>
                      <h3 className="font-bold">
                        {row.operation} · {row.category.replaceAll("_", " ")}
                      </h3>
                      <p>
                        {formatSast(row.observed_at)} · {row.service} · {row.instance} ·{" "}
                        {row.boundary.replaceAll("_", " ")}
                      </p>
                      <p>
                        <span className={toneClasses.danger}>
                          System failure · Status: {row.status ?? "Unknown"}
                        </span>{" "}
                        · Duration: {row.duration_ms === null ? "Unknown" : `${row.duration_ms} ms`}
                      </p>
                      {row.customer_ref && <p>Customer reference: {row.customer_ref}</p>}
                      {row.correlation_ref && <p>Correlation: {row.correlation_ref}</p>}
                    </article>
                  ))}
                </section>
              ) : null,
            },
            {
              key: "sources",
              label: "Sources and coverage",
              panel: data ? (
                <>
                  {!history && <p className={card}>No history. Earlier activity is unknown.</p>}
                  <Sources data={data} expanded={expanded} toggle={toggle} />
                </>
              ) : null,
            },
            {
              key: "operations",
              label: "Observed operations",
              panel: data ? (
                <section>
                  <h2 className={heading}>Observed operations</h2>
                  <p>
                    Each boundary counts its own attempts, not unique user actions. Completed
                    outcomes include expected refusals and system failures, so completion alone is
                    not success. Missing time is not counted. Durations are shown as measured; no
                    automatic slow-request threshold is applied.
                  </p>
                  {!data.metrics.length && (
                    <p>No operation samples. Failure rate and p95 unknown.</p>
                  )}
                  {data.metrics.length > 0 && <OperationsTable rows={data.metrics} />}
                </section>
              ) : null,
            },
            {
              key: "imports",
              label: "Backend imports",
              panel: data ? (
                <section>
                  <h2 className={heading}>Backend imports</h2>
                  <p>
                    Observed only. Preparation is not a commit. A failed response after commit is
                    not a failed import.
                  </p>
                  {!importCoverage && !Object.values(data.imports).some(Boolean) ? (
                    <p className={toneClasses.warning}>Import activity unknown.</p>
                  ) : (
                    <ul className={card}>
                      <li>
                        Inspected: {data.imports.inspected} · Prepared: {data.imports.prepared}
                      </li>
                      <li>
                        <span
                          className={
                            toneClasses[data.imports.first_commits > 0 ? "success" : "neutral"]
                          }
                        >
                          First successful commits: {data.imports.first_commits}
                        </span>
                      </li>
                      <li>Replayed commit attempts: {data.imports.replays}</li>
                      <li>Expected rejections: {data.imports.rejections}</li>
                      <li>
                        <span
                          className={toneClasses[data.imports.failures > 0 ? "danger" : "neutral"]}
                        >
                          Import system failures: {data.imports.failures}
                        </span>
                      </li>
                      <li>
                        <span
                          className={
                            toneClasses[data.imports.unconfirmed > 0 ? "warning" : "neutral"]
                          }
                        >
                          Unconfirmed outcomes: {data.imports.unconfirmed}
                        </span>
                      </li>
                    </ul>
                  )}
                </section>
              ) : null,
            },
          ]}
        />
      </div>
    </>
  );
}

export default function OperationalHealthView({ initialTab }: { initialTab: string }) {
  const [filters, setFilters] = useState<Filters>(initial);
  const [result, setResult] = useState<Result>("loading");
  const [autoRefreshMs, setAutoRefreshMs] = useState(DEFAULT_AUTO_REFRESH_MS);
  const [refreshFailed, setRefreshFailed] = useState(false);
  const [expanded, setExpanded] = useState(new Set<string>());
  const quietRefresh = useRef<(() => void) | null>(null);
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
    setRefreshFailed(false);
    setResult(waitingForSession.current ? "session_changed" : "loading");
    setFilters({ ...filters, cursor: "", ...update });
  }
  useEffect(() => {
    let active: AbortController | undefined;
    let suspended = document.hidden || waitingForSession.current;
    function clear(next: "loading" | "session_changed" = "loading") {
      active?.abort();
      active = undefined;
      setRefreshFailed(false);
      setResult(next);
    }
    async function read(quiet = false) {
      if (suspended || waitingForSession.current || active) return;
      const request = new AbortController();
      active = request;
      if (!quiet) setResult("loading");
      const params = new URLSearchParams();
      for (const [key, value] of Object.entries(filters)) if (value) params.set(key, value);
      const timeout = window.setTimeout(() => request.abort(), 5000);
      const fail = () => {
        if (quiet) setRefreshFailed(true);
        else setResult("unavailable");
      };
      try {
        const response = await fetch(`/admin/operational-health/data?${params}`, {
          cache: "no-store",
          redirect: "error",
          signal: request.signal,
        });
        const snapshot: unknown = response.ok ? await response.json() : null;
        if (active !== request) return;
        if (request.signal.aborted) {
          fail();
          return;
        }
        if (response.status === 401 || response.status === 403) {
          setRefreshFailed(false);
          setResult("denied");
          return;
        }
        if (isSnapshot(snapshot) && snapshot.window === filters.window) {
          setRefreshFailed(false);
          setResult(snapshot);
        } else {
          fail();
        }
      } catch {
        if (active === request) fail();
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
    quietRefresh.current = () => {
      void read(true);
    };
    void read();
    return () => {
      quietRefresh.current = null;
      active?.abort();
      active = undefined;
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

  useEffect(() => {
    if (autoRefreshMs <= 0) return;
    const timer = window.setInterval(() => quietRefresh.current?.(), autoRefreshMs);
    return () => window.clearInterval(timer);
  }, [autoRefreshMs, filters]);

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
      <p>Auto refresh updates the tables in place. Filters narrow failures only.</p>
      <div className="grid gap-3 sm:grid-cols-2">
        {select("window", "Window", windows)}
        {select("service", "Failure service", ["frontend", "backend"])}
        {select("operation", "Failure operation", operations)}
        {select("category", "Failure category", categories)}
      </div>
      <div className="flex flex-wrap items-end gap-3">
        <label className="grid min-w-44 gap-1 font-bold">
          Auto refresh
          <select
            className="min-h-11 w-full min-w-0 rounded border bg-[var(--surface)] p-2"
            value={autoRefreshMs}
            onChange={(event) => setAutoRefreshMs(Number(event.target.value))}
          >
            {autoRefreshChoices.map((choice) => (
              <option key={choice.value} value={choice.value}>
                {choice.label}
              </option>
            ))}
          </select>
        </label>
        <button className="admin-secondary-action" type="button" onClick={() => change({})}>
          {filters.cursor ? "Latest failures" : "Refresh"}
        </button>
      </div>
      <p role="status">
        {result === "loading"
          ? "Loading operational health…"
          : result === "denied"
            ? "Administrator access denied."
            : result === "unavailable"
              ? "Telemetry unavailable."
              : result === "session_changed"
                ? "Session changed. Sign in again to refresh this view."
                : refreshFailed
                  ? "Refresh failed. Showing the last updated data."
                  : "Updated"}
      </p>
      <Report data={data} initialTab={initialTab} expanded={expanded} toggle={toggle} />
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
