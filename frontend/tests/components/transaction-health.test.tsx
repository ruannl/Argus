import { act, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
}));

import AppShell from "@/components/app-shell";
import WorkspaceTransactionHealth, {
  TransactionHealthIndicator,
} from "@/components/transaction-health-indicator";

const account = {
  id: "account-id",
  email: "customer@example.test",
  email_verified: true,
  subscriber_active: true,
  subscription_started_at: "2030-01-01T00:00:00Z",
  next_billing_at: null,
  lifetime: false,
  admin: false,
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("transaction health indicator", () => {
  it("shows the health completion percentage and names both source counts", () => {
    render(
      <TransactionHealthIndicator
        health={{ total: 120, attention: 8, unconfirmed: 6, uncategorised: 3 }}
      />,
    );

    const indicator = screen.getByRole("img", {
      name: /93% complete\. 8 of 120 visible transactions need attention/,
    });
    expect(indicator).toHaveAttribute("data-tone", "attention");
    expect(indicator).toHaveAttribute(
      "title",
      expect.stringContaining(
        "6 unconfirmed category assignments; 3 uncategorised transactions. Some transactions may appear in both figures.",
      ),
    );
    expect(indicator).toHaveTextContent("93%");
  });

  it("uses healthy, empty and hidden unavailable states", () => {
    const { rerender } = render(
      <TransactionHealthIndicator
        health={{ total: 5, attention: 0, unconfirmed: 0, uncategorised: 0 }}
      />,
    );
    const healthy = screen.getByRole("img", {
      name: /100% complete\. All 5 visible transactions have a confirmed, categorised assignment/,
    });
    expect(healthy).toHaveAttribute("data-tone", "healthy");
    expect(healthy).toHaveTextContent("100%");

    rerender(
      <TransactionHealthIndicator
        health={{ total: 0, attention: 0, unconfirmed: 0, uncategorised: 0 }}
      />,
    );
    const empty = screen.getByRole("img", {
      name: "Transaction health: no visible transactions in scope.",
    });
    expect(empty).toHaveAttribute("data-tone", "empty");
    expect(empty).toHaveTextContent("—");

    rerender(<TransactionHealthIndicator health={null} />);
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
  });

  it("loads all-visible health in the menu when no scoped value is passed", async () => {
    const fetchMock = vi
      .fn<typeof globalThis.fetch>()
      .mockResolvedValue(
        Response.json({ total: 12, attention: 2, unconfirmed: 1, uncategorised: 2 }),
      );
    vi.stubGlobal("fetch", fetchMock);

    render(<WorkspaceTransactionHealth />);

    expect(
      await screen.findByRole("img", {
        name: /83% complete\. 2 of 12 visible transactions need attention/,
      }),
    ).toHaveTextContent("83%");
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/transactions/health",
      expect.objectContaining({
        cache: "no-store",
        credentials: "same-origin",
        headers: { Accept: "application/json" },
        signal: expect.any(AbortSignal),
      }),
    );
  });

  it("does not fetch when a scoped value is supplied and hides unavailable results", async () => {
    const fetchMock = vi.fn<typeof globalThis.fetch>();
    vi.stubGlobal("fetch", fetchMock);

    const { container, rerender } = render(<WorkspaceTransactionHealth health={null} />);
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
    expect(container.querySelector(".finance-health-placeholder")).toBeInTheDocument();
    expect(fetchMock).not.toHaveBeenCalled();

    fetchMock.mockRejectedValueOnce(new Error("private backend detail"));
    rerender(<WorkspaceTransactionHealth health={undefined} />);
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(1));
    await act(async () => {
      await Promise.resolve();
    });
    expect(screen.queryByRole("img")).not.toBeInTheDocument();
    expect(container.querySelector(".finance-health-placeholder")).toBeInTheDocument();
  });

  it("renders the indicator on the right and only shows Admin for admin accounts", () => {
    const { rerender } = render(
      <AppShell
        account={account}
        activeNav="overview"
        title="Overview"
        transactionHealth={{ total: 4, attention: 1, unconfirmed: 1, uncategorised: 0 }}
      >
        <p>content</p>
      </AppShell>,
    );

    const nav = screen.getByRole("navigation", { name: "Workspace" });
    expect(within(nav).queryByRole("img")).not.toBeInTheDocument();
    const indicator = screen.getByRole("img", {
      name: /75% complete\. 1 of 4 visible transactions need attention/,
    });
    expect(indicator).toHaveTextContent("75%");
    expect(screen.queryByRole("link", { name: "Admin" })).not.toBeInTheDocument();
    const logout = screen.getByRole("button", { name: "Log out" });
    expect(
      indicator.compareDocumentPosition(logout) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();

    rerender(
      <AppShell
        account={{ ...account, admin: true }}
        activeNav="overview"
        title="Overview"
        transactionHealth={{ total: 4, attention: 1, unconfirmed: 1, uncategorised: 0 }}
      >
        <p>content</p>
      </AppShell>,
    );

    const adminIndicator = screen.getByRole("img", {
      name: /75% complete\. 1 of 4 visible transactions need attention/,
    });
    const adminLink = screen.getByRole("link", { name: "Admin" });
    const adminLogout = screen.getByRole("button", { name: "Log out" });
    expect(
      adminIndicator.compareDocumentPosition(adminLink) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(
      adminLink.compareDocumentPosition(adminLogout) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
  });
});
