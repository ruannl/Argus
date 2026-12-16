import { render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { redirect } from "next/navigation";
import { auth } from "@/auth";
import { getCurrentAccount, getOperationalHealth } from "@/lib/server/backend-client";
import { GET } from "@/app/admin/operational-health/data/route";
import Page from "@/app/admin/operational-health/page";
import { sample } from "./sample";

vi.mock("@/auth", () => ({ auth: vi.fn() }));
vi.mock("@/lib/server/backend-client", () => ({
  getCurrentAccount: vi.fn(),
  getOperationalHealth: vi.fn(),
}));
vi.mock("@/app/admin/operational-health/operational-health-view", () => ({
  default: ({ initialTab }: { initialTab: string }) => (
    <div data-initial-tab={initialTab} data-testid="operational-health-view" />
  ),
}));

afterEach(() => vi.resetAllMocks());
const path = "https://app.test/admin/operational-health/data";

describe("read-only admin route", () => {
  it("rejects cross-site and missing sessions, ignoring asserted admin headers", async () => {
    expect(
      (await GET(new Request(path, { headers: { "sec-fetch-site": "cross-site" } }))).status,
    ).toBe(403);
    expect((await GET(new Request(path, { headers: { admin: "true" } }))).status).toBe(401);
    expect(getOperationalHealth).not.toHaveBeenCalled();
  });
  it("uses only the server session and never returns error bodies", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real", admin: true } } as never);
    vi.mocked(getOperationalHealth)
      .mockResolvedValueOnce({ status: 403 })
      .mockResolvedValueOnce({ status: 200, snapshot: sample });
    const denied = await GET(new Request(path + "?window=1h", { headers: { session: "forged" } }));
    expect(denied.status).toBe(403);
    expect(await denied.text()).toBe("");
    expect(denied.headers.get("cache-control")).toContain("no-store");
    expect(getOperationalHealth).toHaveBeenCalledWith("real", new URLSearchParams("window=1h"));
    const accepted = await GET(new Request(path));
    expect(accepted.headers.get("cache-control")).toBe("private, no-store");
    expect(await accepted.json()).toEqual(sample);
  });
  it("uses backend capability for the shell and does not embed a snapshot", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real", admin: true } } as never);
    vi.mocked(getCurrentAccount)
      .mockResolvedValueOnce({ admin: false } as never)
      .mockRejectedValueOnce(new Error("private"));
    await Page();
    expect(redirect).toHaveBeenCalledWith("/home");
    render(await Page());
    expect(screen.getByText(/access unavailable/)).toBeVisible();
    expect(getOperationalHealth).not.toHaveBeenCalled();
  });

  it("uses a wider report card and defaults to the first section", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real", admin: true } } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue({ admin: true } as never);

    render(await Page());

    expect(screen.getByTestId("operational-health-view").parentElement).toHaveClass(
      "operational-health-card",
    );
    expect(screen.getByTestId("operational-health-view")).toHaveAttribute(
      "data-initial-tab",
      "failures",
    );
  });

  it("honors a requested operational-health section", async () => {
    vi.mocked(auth).mockResolvedValue({ user: { backendToken: "real", admin: true } } as never);
    vi.mocked(getCurrentAccount).mockResolvedValue({ admin: true } as never);

    render(await Page({ searchParams: Promise.resolve({ tab: "operations" }) }));

    expect(screen.getByTestId("operational-health-view")).toHaveAttribute(
      "data-initial-tab",
      "operations",
    );
  });
});
