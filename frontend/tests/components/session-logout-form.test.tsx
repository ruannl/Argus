import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({ endSessionAction: vi.fn() }));

import SessionLogoutForm from "@/components/session-logout-form";
import { endSessionAction } from "@/lib/server/account-actions";
import { installSessionChangeChannel } from "../support/session-change-channel";

afterEach(() => vi.unstubAllGlobals());

describe("logout session-change signal", () => {
  it("invalidates other windows before submitting the sign-out action", async () => {
    const channel = installSessionChangeChannel();
    const user = userEvent.setup();
    render(<SessionLogoutForm buttonClassName="logout-button" />);

    await user.click(screen.getByRole("button", { name: "Log out" }));

    expect(channel.posted("argus-session-change")).toEqual([
      { name: "argus-session-change", data: "session-invalidated" },
    ]);
    expect(endSessionAction).toHaveBeenCalledTimes(1);
  });
});
