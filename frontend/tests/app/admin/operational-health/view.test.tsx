import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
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
  render(<OperationalHealthView />);
  return fetch;
}

describe("operational health", () => {
  it("separates import milestones, the failed delivery and per-source evidence", async () => {
    serve(sample);
    expect(await screen.findByText(/Partial coverage/)).toBeVisible();
    for (const line of [
      "Inspected: 8 · Prepared: 7",
      "First successful commits: 1",
      "Replayed commit attempts: 1",
      "Expected rejections: 2",
      "Import system failures: 0",
      "imports.commit · post commit response",
    ]) {
      expect(screen.getByText(line)).toBeVisible();
    }
    expect(screen.getByText(/Database: Stale · Failed/)).toHaveTextContent(sample.from);
    expect(screen.getByText(/Application: Responded/)).toBeVisible();
    expect(screen.getByText(/Roster: missing/)).toBeVisible();
    expect(screen.getByText(/p95: 18 ms/)).toBeVisible();
    expect(screen.getByText(/Rate: 50%/)).toBeVisible();
  });

  it("does not turn missing history or membership into zeros", async () => {
    serve({
      ...sample,
      membership: "unknown",
      sources: [],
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
    expect(screen.getByText(/Coverage unknown/)).toBeVisible();
    expect(screen.getByText(/Import activity unknown/)).toBeVisible();
    expect(screen.queryByText(/0 system failures/)).toBeNull();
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
    expect(screen.getByText(/0 system failures · Rate: 0%/)).toBeVisible();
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
    render(<OperationalHealthView />);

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

  it("preserves an expanded source interval and focused control across a successful automatic poll", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    const intervalSummary = screen.getAllByText(/Intervals ·/)[0];
    const details = intervalSummary.closest("details");
    expect(details).not.toBeNull();
    fireEvent.click(intervalSummary);
    fireEvent(details!, new Event("toggle"));
    const service = screen.getByLabelText("Failure service");
    service.focus();

    const pending = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(pending.promise);
    await act(() => vi.advanceTimersByTimeAsync(15000));
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(screen.getByText(/Loading operational health/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
    expect(screen.queryByText(/Intervals ·/)).toBeNull();
    expect(document.activeElement).toBe(service);

    await act(async () => pending.resolve(Response.json(sample)));
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    expect(screen.getAllByText(/Intervals ·/)[0].closest("details")!.open).toBe(true);
    expect(document.activeElement).toBe(service);

    const denied = Promise.withResolvers<Response>();
    fetch.mockReturnValueOnce(denied.promise);
    await act(() => vi.advanceTimersByTimeAsync(15000));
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

  it("polls in place every fifteen seconds with no stale fallback", async () => {
    vi.useFakeTimers();
    const fetch = serve(sample);
    await act(() => vi.advanceTimersByTimeAsync(0));
    expect(screen.getByText(/deployment-one/)).toBeVisible();
    fetch.mockResolvedValueOnce(new Response(null, { status: 503 }));
    await act(() => vi.advanceTimersByTimeAsync(15000));
    expect(fetch).toHaveBeenCalledTimes(2);
    expect(screen.getByText(/Telemetry unavailable/)).toBeVisible();
    expect(screen.queryByText(/deployment-one/)).toBeNull();
  });
});
