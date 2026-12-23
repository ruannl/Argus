import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import OperationalHealthView from "@/app/admin/operational-health/operational-health-view";
import { announceSessionChange, SESSION_CHANGE_SIGNAL } from "@/lib/session-change-signal";
import { sample } from "./sample";
import { installSessionChangeChannel } from "../../../support/session-change-channel";

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function serve(body: unknown) {
  const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValueOnce(Response.json(body));
  vi.stubGlobal("fetch", fetch);
  render(<OperationalHealthView initialTab="sources" />);
  return fetch;
}

describe("operational health", () => {
  it("separates import milestones, the failed delivery and per-source evidence", async () => {
    serve(sample);
    expect(await screen.findByText("Partial coverage")).toHaveClass("text-warning-ink");
    expect(screen.getByText(/As of 2026-12-14 14:00:00 SAST/)).toBeVisible();
    expect(
      screen.getByText(
        /Window \(SAST\): 2026-12-14 13:00:00 SAST – 2026-12-14 14:00:00 SAST \(end excluded\)/,
      ),
    ).toBeVisible();
    expect(screen.getAllByText(/2026-12-14 13:59:00 SAST/).length).toBeGreaterThan(0);

    expect(screen.getByRole("columnheader", { name: "Roster" })).toBeVisible();
    expect(screen.getByRole("columnheader", { name: "Coverage timeline" })).toBeVisible();
    expect(screen.getByRole("columnheader", { name: "Last sealed (SAST)" })).toBeVisible();
    expect(
      screen.getByRole("img", {
        name: /Coverage for backend backend-a.*covered 59m, unsealed 1m/,
      }),
    ).toBeVisible();
    const backendRow = screen.getByRole("row", { name: /backend backend-a/ });
    expect(within(backendRow).getByText("Stale · Failed")).toHaveClass("text-[var(--danger-ink)]");
    expect(within(backendRow).getByText("Responded")).toHaveClass("text-status-active");
    expect(within(backendRow).getByText("2026-12-14 13:59:00 SAST")).toBeVisible();
    const frontendRow = screen.getByRole("row", { name: /frontend frontend-b/ });
    expect(within(frontendRow).getByText("missing")).toHaveClass("text-warning-ink");

    fireEvent.click(screen.getByRole("tab", { name: "Observed operations" }));
    const commitRow = screen.getByRole("row", { name: /imports\.commit/ });
    const commitCells = within(commitRow).getAllByRole("cell");
    expect(within(commitCells[4]).getByText("2")).toHaveClass("text-[var(--danger-ink)]");
    expect(within(commitCells[5]).getByText("1")).toHaveClass("text-[var(--danger-ink)]");
    expect(within(commitCells[6]).getByText("50%")).toHaveClass("text-[var(--danger-ink)]");
    expect(within(commitCells[7]).getByText("18 ms")).toBeVisible();

    fireEvent.click(screen.getByRole("tab", { name: "Backend imports" }));
    for (const line of [
      "Inspected: 8 · Prepared: 7",
      "First successful commits: 1",
      "Replayed commit attempts: 1",
      "Expected rejections: 2",
      "Import system failures: 0",
    ]) {
      expect(screen.getByText(line)).toBeVisible();
    }
    expect(screen.getByText("First successful commits: 1")).toHaveClass("text-status-active");
    expect(screen.getByText("Expected rejections: 2")).not.toHaveClass("text-warning-ink");

    fireEvent.click(screen.getByRole("tab", { name: "Recent system failures" }));
    expect(screen.getByText("imports.commit · post commit response")).toBeVisible();
    expect(screen.getByText("System failure · Status: 500")).toHaveClass(
      "text-[var(--danger-ink)]",
    );
    expect(
      screen.getByText(`Customer reference: ${sample.failures[0].customer_ref}`),
    ).toBeVisible();
  });

  it("summarizes the coverage timeline, resolves overlaps and shows exact intervals on demand", async () => {
    const source = {
      ...sample.sources[0],
      intervals: [
        { start: sample.from, end: "2026-12-14T11:20:00+00:00", kind: "covered" },
        {
          start: "2026-12-14T11:20:00+00:00",
          end: "2026-12-14T11:30:00+00:00",
          kind: "overlapping",
        },
        {
          start: "2026-12-14T11:20:00+00:00",
          end: "2026-12-14T11:40:00+00:00",
          kind: "covered",
        },
        {
          start: "2026-12-14T11:40:00+00:00",
          end: "2026-12-14T11:45:00+00:00",
          kind: "zero_traffic",
        },
        {
          start: "2026-12-14T11:45:00+00:00",
          end: "2026-12-14T11:45:00+00:00",
          kind: "roster_change",
        },
        {
          start: "2026-12-14T11:45:00+00:00",
          end: "2026-12-14T11:48:00+00:00",
          kind: "partial",
        },
        {
          start: "2026-12-14T11:48:00+00:00",
          end: "2026-12-14T11:50:00+00:00",
          kind: "epoch_change_gap",
        },
        {
          start: "2026-12-14T11:50:00+00:00",
          end: sample.to,
          kind: "unsealed",
        },
      ],
    };
    serve({ ...sample, sources: [source] });

    expect(
      await screen.findByRole("img", {
        name: /Coverage for backend backend-a.*covered 30m, overlapping 10m, No traffic 5m, partial 3m, epoch change gap 2m, unsealed 10m; 1 roster change/,
      }),
    ).toBeVisible();
    const legend = screen.getByRole("group", { name: "Coverage interval states" });
    for (const label of ["covered", "overlapping", "No traffic", "roster change", "partial"]) {
      expect(within(legend).getByText(label)).toBeVisible();
    }

    fireEvent.click(screen.getByRole("button", { name: /Intervals ·/ }));
    const ledger = screen.getByRole("table", { name: "Intervals for backend backend-a" });
    expect(within(ledger).getAllByRole("row")).toHaveLength(9);
    expect(within(ledger).getByText("epoch change gap")).toHaveClass("text-[var(--danger-ink)]");
    expect(within(ledger).getByText("0s")).toBeVisible();
  });

  it("does not turn missing history or membership into zeros", async () => {
    serve({
      ...sample,
      membership: "unknown",
      sources: [sample.sources[1]],
      metrics: [],
      failures: [],
      imports: {
        inspected: 0,
        prepared: 0,
        first_commits: 0,
        replays: 0,
        rejections: 0,
        failures: 0,
        unconfirmed: 0,
      },
    });
    expect(await screen.findByText(/No history/)).toBeVisible();
    expect(screen.getByText("Coverage unknown")).toHaveClass("text-warning-ink");
    expect(screen.getByText("No history. Earlier activity is unknown.")).not.toHaveClass(
      "text-warning-ink",
    );
    fireEvent.click(screen.getByRole("button", { name: /Intervals · no history/ }));
    const ledger = screen.getByRole("table", { name: "Intervals for frontend frontend-b" });
    expect(within(ledger).getByText("no history")).not.toHaveClass("text-warning-ink");
    fireEvent.click(screen.getByRole("tab", { name: "Backend imports" }));
    expect(screen.getByText(/Import activity unknown/)).toBeVisible();
    expect(screen.queryByText(/0 system failures/)).toBeNull();
  });

  it("switches report sections with accessible tabs and keeps the selected section on refresh", async () => {
    const fetch = serve(sample);
    expect(await screen.findByText(/Partial coverage/)).toBeVisible();
    expect(screen.getAllByRole("tab").map((tab) => tab.textContent)).toEqual([
      "Recent system failures",
      "Sources and coverage",
      "Observed operations",
      "Backend imports",
    ]);

    const sourcesTab = screen.getByRole("tab", { name: "Sources and coverage" });
    fireEvent.keyDown(sourcesTab, { key: "ArrowRight" });
    const operationsTab = screen.getByRole("tab", { name: "Observed operations" });
    expect(operationsTab).toHaveAttribute("aria-selected", "true");
    expect(screen.getByText(/Each boundary counts its own attempts/)).toBeVisible();

    fireEvent.click(screen.getByRole("tab", { name: "Backend imports" }));
    expect(screen.getByText("Inspected: 8 · Prepared: 7")).toBeVisible();
    fetch.mockResolvedValueOnce(Response.json(sample));
    fireEvent.change(screen.getByLabelText("Failure service"), { target: { value: "backend" } });
    expect(await screen.findByText("Inspected: 8 · Prepared: 7")).toBeVisible();

    fireEvent.click(screen.getByRole("tab", { name: "Recent system failures" }));
    expect(screen.getByText("imports.commit · post commit response")).toBeVisible();
  });

  it("puts the newest window first and pages through observed operations", async () => {
    const names = [
      "imports.inspect",
      "imports.prepare",
      "imports.commit",
      "imports.abandon",
      "imports.current",
      "imports.list_reviews",
      "imports.get_review",
      "imports.list_history",
      "imports.delete",
      "imports.refresh_review",
      "imports.review_ownership",
      "imports.update_review",
    ];
    const timestamp = (minutesAgo: number) =>
      new Date(Date.UTC(2026, 11, 14, 12, 0, 0) - minutesAgo * 60_000).toISOString();
    const metrics = names.map((operation, index) => ({
      ...sample.metrics[0],
      operation,
      first_observed: timestamp(index + 5),
      last_observed: timestamp(index),
      total: 1,
      completed: 1,
      samples: 1,
      failures: 0,
      failure_rate: 0,
      p95_ms: 10,
      validation: 0,
      access: 0,
      lifecycle: 0,
      rate_limit: 0,
      cancelled: 0,
      unknown: 0,
    }));
    serve({ ...sample, metrics });

    expect(await screen.findByText(/deployment-one/)).toBeVisible();
    fireEvent.click(screen.getByRole("tab", { name: "Observed operations" }));
    const table = screen.getByRole("table", { name: "Observed operations" });
    const windowHeader = within(table).getAllByRole("columnheader")[0];
    expect(windowHeader).toHaveTextContent("Window (SAST)");
    expect(windowHeader).toHaveAttribute("aria-sort", "descending");
    let rows = within(table).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(10);
    expect(rows[0]).toHaveTextContent("imports.inspect");
    expect(rows[0]).toHaveTextContent("2026-12-14 14:00:00 SAST");
    expect(screen.getByText("Showing 1–10 of 12 operations · Page 1 of 2")).toBeVisible();

    fireEvent.click(screen.getByRole("button", { name: "Next operations page" }));
    expect(screen.getByText("Showing 11–12 of 12 operations · Page 2 of 2")).toBeVisible();
    rows = within(table).getAllByRole("row").slice(1);
    expect(rows).toHaveLength(2);
    expect(rows[0]).toHaveTextContent("imports.review_ownership");
    expect(rows[1]).toHaveTextContent("imports.update_review");
    expect(screen.getByRole("button", { name: "Previous operations page" })).toBeEnabled();
    expect(screen.getByRole("button", { name: "Next operations page" })).toBeDisabled();
  });

  it("distinguishes a sealed quiet interval from measured zero failures", async () => {
    serve({
      ...sample,
      sources: [
        {
          ...sample.sources[0],
          intervals: [{ start: sample.from, end: sample.to, kind: "zero_traffic" }],
        },
        sample.sources[1],
      ],
      metrics: [{ ...sample.metrics[0], failures: 0, failure_rate: 0 }],
      failures: [],
    });
    expect(await screen.findByText(/Intervals · No traffic/)).toBeInTheDocument();
    expect(screen.getByText("No traffic")).not.toHaveClass("text-status-active");
    expect(screen.getByText("No traffic")).not.toHaveClass("text-warning-ink");
    fireEvent.click(screen.getByRole("tab", { name: "Observed operations" }));
    const row = screen.getByRole("row", { name: /imports\.commit/ });
    const cells = within(row).getAllByRole("cell");
    expect(within(cells[5]).getByText("0")).toHaveClass("text-status-active");
    expect(within(cells[6]).getByText("0%")).toHaveClass("text-status-active");
  });

  it("colors incomplete evidence as a warning but leaves unknown latency thresholds neutral", async () => {
    const settled = {
      ...sample.metrics[0],
      operation: "imports.inspect",
      validation: 1,
      failures: 0,
      failure_rate: 0,
    };
    const incomplete = {
      ...sample.metrics[0],
      operation: "imports.prepare",
      total: 2,
      completed: 1,
      samples: 1,
      failures: 0,
      failure_rate: 0,
      p95_ms: 5000,
      cancelled: 1,
      unknown: 0,
    };
    const empty = {
      ...sample.metrics[0],
      operation: "imports.commit",
      total: 0,
      completed: 0,
      samples: 0,
      failures: 0,
      failure_rate: null,
      p95_ms: null,
      cancelled: 0,
      unknown: 0,
    };
    serve({ ...sample, metrics: [settled, incomplete, empty] });

    expect(await screen.findByText(/deployment-one/)).toBeVisible();
    fireEvent.click(screen.getByRole("tab", { name: "Observed operations" }));
    expect(screen.getByText(/no automatic slow-request threshold is applied/)).toBeVisible();
    const settledRow = screen.getByRole("row", { name: /imports\.inspect/ });
    const settledCells = within(settledRow).getAllByRole("cell");
    expect(within(settledCells[4]).getByText("2")).toHaveClass("text-status-active");
    const incompleteRow = screen.getByRole("row", { name: /imports\.prepare/ });
    const incompleteCells = within(incompleteRow).getAllByRole("cell");
    expect(within(incompleteCells[4]).getByText("1")).toHaveClass("text-warning-ink");
    const highPercentile = within(incompleteCells[7]).getByText("5000 ms");
    expect(highPercentile).not.toHaveClass("text-status-active");
    expect(highPercentile).not.toHaveClass("text-warning-ink");
    expect(highPercentile).not.toHaveClass("text-[var(--danger-ink)]");
    expect(within(incompleteCells[7]).getByText("1 samples")).toBeVisible();
    const emptyRow = screen.getByRole("row", { name: /imports\.commit/ });
    const emptyCells = within(emptyRow).getAllByRole("cell");
    expect(within(emptyCells[7]).getByText("Unknown")).toBeVisible();
    expect(within(emptyCells[7]).getByText("0 samples")).toBeVisible();
    expect(within(emptyCells[4]).getByText("0")).not.toHaveClass("text-status-active");
    expect(within(emptyCells[4]).getByText("0")).not.toHaveClass("text-warning-ink");
    expect(within(settledCells[8]).getByText(/validation 1/)).not.toHaveClass("text-danger-ink");
  });

  it("colors import failures and uncertain outcomes without flagging expected rejections", async () => {
    serve({
      ...sample,
      imports: {
        ...sample.imports,
        first_commits: 0,
        failures: 2,
        unconfirmed: 1,
      },
    });

    expect(await screen.findByText(/deployment-one/)).toBeVisible();
    fireEvent.click(screen.getByRole("tab", { name: "Backend imports" }));
    expect(screen.getByText("Import system failures: 2")).toHaveClass("text-[var(--danger-ink)]");
    expect(screen.getByText("Unconfirmed outcomes: 1")).toHaveClass("text-warning-ink");
    expect(screen.getByText("Expected rejections: 2")).not.toHaveClass("text-warning-ink");
    expect(screen.getByText("First successful commits: 0")).not.toHaveClass("text-status-active");
  });

  it("clears during filter changes, ignores superseded responses and discards denied data", async () => {
    const fetch = serve({ ...sample, next_cursor: "a".repeat(112) });
    const pending = Promise.withResolvers<Response>();
    fetch
      .mockReturnValueOnce(pending.promise)
      .mockResolvedValueOnce(new Response(null, { status: 403 }));
    fireEvent.click(await screen.findByText("Older failures"));
    expect(screen.getByText(/Loading operational/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(fetch.mock.calls[1][0]).toContain("cursor=");
    fireEvent.change(screen.getByLabelText("Failure service"), { target: { value: "backend" } });
    expect(await screen.findByText(/access denied/)).toBeVisible();
    expect(fetch.mock.calls[2][0]).toBe("/admin/operational-health/data?window=1h&service=backend");
    await act(async () => pending.resolve(Response.json(sample)));
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.getByText(/access denied/)).toBeVisible();
  });

  it("drops previous data on restore, session notification and failed refresh", async () => {
    installSessionChangeChannel();
    const fetch = serve(sample);
    await screen.findByText(/deployment-one/);
    fireEvent(window, new Event("pagehide"));
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    fetch.mockResolvedValueOnce(Response.json(sample));
    fireEvent(window, new Event("pageshow"));
    await screen.findByText(/deployment-one/);
    fetch.mockRejectedValueOnce(new Error("sensitive"));
    act(() => announceSessionChange(SESSION_CHANGE_SIGNAL.established));
    await waitFor(() => expect(screen.getByText(/Telemetry unavailable/)).toBeVisible());
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.queryByText(/sensitive/)).toBeNull();
  });

  it("clears a delayed prior-session result when the replacement session is not an administrator", async () => {
    const channel = installSessionChangeChannel();
    const pending = Promise.withResolvers<Response>();
    const fetch = vi
      .fn<typeof globalThis.fetch>()
      .mockReturnValueOnce(pending.promise)
      .mockResolvedValueOnce(new Response(null, { status: 403 }));
    vi.stubGlobal("fetch", fetch);
    render(<OperationalHealthView initialTab="sources" />);

    expect(await screen.findByText(/Loading operational/)).toBeVisible();
    expect(fetch).toHaveBeenCalledTimes(1);
    announceSessionChange(SESSION_CHANGE_SIGNAL.established);

    expect(await screen.findByText("Administrator access denied.")).toBeVisible();
    expect(channel.posted("argus-session-change")).toEqual([
      { name: "argus-session-change", data: "session-established" },
    ]);
    await act(async () => pending.resolve(Response.json(sample)));
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.getByText("Administrator access denied.")).toBeVisible();
  });

  it("preserves an expanded source interval and focused control across a successful manual refresh", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    const intervalToggle = screen.getByRole("button", {
      name: /Intervals · covered, unsealed/,
    });
    expect(intervalToggle).toHaveAttribute("aria-expanded", "false");
    fireEvent.click(intervalToggle);
    expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
    expect(screen.getByRole("table", { name: "Intervals for backend backend-a" })).toBeVisible();
    const service = screen.getByLabelText("Failure service");
    service.focus();

    const pending = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(pending.promise);
    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(screen.getByText(/Loading operational health/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.queryByText(/Intervals ·/)).toBeNull();
    expect(document.activeElement).toBe(service);

    await act(async () => pending.resolve(Response.json(sample)));
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    expect(screen.getByRole("button", { name: /Intervals · covered, unsealed/ })).toHaveAttribute(
      "aria-expanded",
      "true",
    );
    expect(screen.getByRole("table", { name: "Intervals for backend backend-a" })).toBeVisible();
    expect(document.activeElement).toBe(service);

    const denied = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(denied.promise);
    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    expect(screen.getByText(/Loading operational health/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    await act(async () => denied.resolve(new Response(null, { status: 403 })));
    expect(screen.getByText("Administrator access denied.")).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
  });

  it("hides the current report during a manual refresh and after it fails", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(screen.getByText(/deployment-one/)).toBeVisible();

    const pending = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(pending.promise);
    fireEvent.click(screen.getByRole("button", { name: "Refresh" }));
    expect(screen.getByText(/Loading operational health/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();

    await act(async () => pending.reject(new Error("sensitive-refresh")));
    expect(screen.getByText(/Telemetry unavailable/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.queryByText(/sensitive-refresh/)).toBeNull();
  });

  it("auto refreshes the report at the chosen interval without hiding the view or losing interaction state", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    expect(screen.getByLabelText("Auto refresh")).toHaveValue("15000");

    const intervalToggle = screen.getByRole("button", {
      name: /Intervals · covered, unsealed/,
    });
    fireEvent.click(intervalToggle);
    expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
    const ledger = screen.getByRole("table", { name: "Intervals for backend backend-a" });
    const service = screen.getByLabelText("Failure service");
    fireEvent.click(screen.getByRole("tab", { name: "Observed operations" }));
    expect(screen.getByRole("tab", { name: "Observed operations" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    service.focus();

    fireEvent.change(screen.getByLabelText("Auto refresh"), { target: { value: "30000" } });
    await act(() => vi.advanceTimersByTimeAsync(29_999));
    expect(fetch).toHaveBeenCalledTimes(1);

    const pending = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(pending.promise);
    await act(() => vi.advanceTimersByTimeAsync(1));
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    expect(screen.queryByText(/Loading operational health/)).toBeNull();
    expect(screen.getByRole("tab", { name: "Observed operations" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    expect(
      screen.getByRole("button", {
        hidden: true,
        name: /Intervals · covered, unsealed/,
      }),
    ).toBe(intervalToggle);
    expect(
      screen.getByRole("table", { name: "Intervals for backend backend-a", hidden: true }),
    ).toBe(ledger);
    expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
    expect(document.activeElement).toBe(service);

    await act(async () =>
      pending.resolve(Response.json({ ...sample, as_of: "2026-12-14T12:05:00+00:00" })),
    );
    expect(screen.getByText(/As of 2026-12-14 14:05:00 SAST/)).toBeVisible();
    expect(screen.queryByText(/Loading operational health/)).toBeNull();
    expect(screen.getByRole("tab", { name: "Observed operations" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    expect(
      screen.getByRole("button", {
        hidden: true,
        name: /Intervals · covered, unsealed/,
      }),
    ).toBe(intervalToggle);
    expect(
      screen.getByRole("table", { name: "Intervals for backend backend-a", hidden: true }),
    ).toBe(ledger);
    expect(intervalToggle).toHaveAttribute("aria-expanded", "true");
    expect(document.activeElement).toBe(service);
  });

  it("stops automatic refresh when turned off and keeps the last report after a failed automatic refresh", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));

    const pending = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(pending.promise);
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(fetch).toHaveBeenCalledTimes(2);
    await act(async () => pending.reject(new Error("sensitive-auto")));
    expect(screen.getByRole("status")).toHaveTextContent(
      "Refresh failed. Showing the last updated data.",
    );
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    expect(screen.queryByText(/sensitive-auto/)).toBeNull();

    fetch.mockResolvedValueOnce(Response.json(sample));
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(screen.getByRole("status")).toHaveTextContent("Updated");
    expect(screen.getByText(/deployment-one/)).toBeVisible();

    fireEvent.change(screen.getByLabelText("Auto refresh"), { target: { value: "0" } });
    await act(() => vi.advanceTimersByTimeAsync(600_000));
    expect(fetch).toHaveBeenCalledTimes(3);
  });

  it("clears the report when an automatic refresh loses administrator access", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    fetch.mockResolvedValueOnce(new Response(null, { status: 403 }));
    await act(() => vi.advanceTimersByTimeAsync(15_000));
    expect(screen.getByText("Administrator access denied.")).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
  });
});
