import { render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({ endSessionAction: vi.fn() }));

import ClearSession from "@/components/clear-session";
import { endSessionAction } from "@/lib/server/account-actions";
import { installSessionChangeChannel } from "../support/session-change-channel";

afterEach(() => vi.unstubAllGlobals());

describe("expired-session invalidation", () => {
  it("announces a cleared session before invoking sign-out", async () => {
    const channel = installSessionChangeChannel();
    render(<ClearSession returnTo="/goals" />);

    expect(screen.getByText("Your session has expired. Please sign in again.")).toBeVisible();
    await waitFor(() => expect(endSessionAction).toHaveBeenCalledTimes(1));
    expect(channel.posted("argus-session-change")).toEqual([
      { name: "argus-session-change", data: "session-invalidated" },
    ]);
    expect(vi.mocked(endSessionAction).mock.calls[0]?.[0]).toBeInstanceOf(FormData);
  });
});
