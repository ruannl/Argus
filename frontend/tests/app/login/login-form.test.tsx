import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("next/navigation", () => ({ useRouter: () => ({ replace: vi.fn() }) }));
vi.mock("@/lib/server/account-actions", () => ({
  endSessionAction: vi.fn(),
  loginAction: vi.fn(),
}));

import LoginForm from "@/app/login/login-form";
import { loginAction } from "@/lib/server/account-actions";
import { installSessionChangeChannel } from "../../support/session-change-channel";

afterEach(() => vi.unstubAllGlobals());

describe("login session-change signal", () => {
  beforeEach(() => vi.mocked(loginAction).mockReset());

  it("notifies other windows only after a successful sign-in", async () => {
    const channel = installSessionChangeChannel();
    vi.mocked(loginAction).mockResolvedValue({
      ok: true,
      message: "",
      email: "admin@example.test",
    });
    const user = userEvent.setup();
    render(<LoginForm />);

    await user.type(screen.getByLabelText("Email"), "admin@example.test");
    await user.type(screen.getByLabelText("Password"), "valid password");
    await user.click(screen.getByRole("button", { name: "Sign in" }));

    await waitFor(() =>
      expect(channel.posted("argus-session-change")).toEqual([
        { name: "argus-session-change", data: "session-established" },
      ]),
    );
  });

  it("does not announce an unsuccessful sign-in", async () => {
    const channel = installSessionChangeChannel();
    vi.mocked(loginAction).mockResolvedValue({
      ok: false,
      message: "We could not sign you in with those details.",
      email: "admin@example.test",
    });
    const user = userEvent.setup();
    render(<LoginForm />);

    await user.type(screen.getByLabelText("Email"), "admin@example.test");
    await user.type(screen.getByLabelText("Password"), "invalid password");
    await user.click(screen.getByRole("button", { name: "Sign in" }));
    await screen.findByText("We could not sign you in with those details.");

    expect(channel.posted("argus-session-change")).toEqual([]);
  });
});
