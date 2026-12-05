import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({
  confirmVerification: vi.fn(),
}));

import ConfirmControl from "@/app/verify/confirm-control";
import { confirmVerification } from "@/lib/server/account-actions";

const token = "a".repeat(64);
const password = "my-mailbox-setup-password";
const submit = { name: "Set password and verify email" };

describe("verification confirm control", () => {
  beforeEach(() => {
    window.history.replaceState(null, "", `/verify?token=${token}`);
    vi.mocked(confirmVerification).mockReset();
  });

  afterEach(() => {
    window.history.replaceState(null, "", "/verify");
  });

  it.each([
    ["success", { ok: true, message: "Your email is verified. You can sign in." }],
    [
      "invalid token",
      { ok: false, message: "This verification link is invalid or has expired.", retryable: false },
    ],
  ] as const)("renders the terminal %s result", async (_name, result) => {
    vi.mocked(confirmVerification).mockResolvedValue(result);
    const user = userEvent.setup();
    render(<ConfirmControl />);

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", submit));

    expect(await screen.findByText(result.message)).toBeInTheDocument();
    expect(screen.queryByRole("button", submit)).not.toBeInTheDocument();
    expect(confirmVerification).toHaveBeenCalledWith(token, password);
    expect(window.location.search).toBe("");
    if (result.ok) {
      expect(screen.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/login");
    } else {
      expect(screen.getByRole("link", { name: "Request a new verification link" })).toHaveAttribute(
        "href",
        "/register",
      );
    }
  });

  it("does not submit without a password and lets the user retry a rejected password", async () => {
    vi.mocked(confirmVerification)
      .mockResolvedValueOnce({
        ok: false,
        message: "That password could not be accepted.",
        retryable: true,
      })
      .mockResolvedValueOnce({ ok: true, message: "Your email is verified. You can sign in." });
    const user = userEvent.setup();
    render(<ConfirmControl />);
    const button = screen.getByRole("button", submit);
    const input = screen.getByLabelText("New password");

    await user.click(button);
    expect(confirmVerification).not.toHaveBeenCalled();
    await user.type(input, "password-that-is-rejected");
    await user.click(button);
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "That password could not be accepted.",
    );
    expect(window.location.search).toBe(`?token=${token}`);
    await user.clear(input);
    await user.type(input, password);
    await user.click(button);
    expect(await screen.findByRole("link", { name: "Sign in" })).toBeInTheDocument();
    expect(confirmVerification).toHaveBeenLastCalledWith(token, password);
  });

  it("disables while pending and keeps the first result on a double-submit", async () => {
    let resolveFirst!: (result: { ok: true; message: string }) => void;
    vi.mocked(confirmVerification).mockReturnValueOnce(
      new Promise((resolve) => {
        resolveFirst = resolve;
      }),
    );
    vi.mocked(confirmVerification).mockResolvedValueOnce({
      ok: false,
      message: "This verification link is invalid or has expired.",
      retryable: false,
    });

    const user = userEvent.setup();
    render(<ConfirmControl />);
    const button = screen.getByRole("button", submit);
    await user.type(screen.getByLabelText("New password"), password);

    const firstClick = user.click(button);
    await waitFor(() => expect(button).toBeDisabled());
    await user.click(button);
    expect(confirmVerification).toHaveBeenCalledTimes(1);

    resolveFirst({ ok: true, message: "Your email is verified. You can sign in." });
    await firstClick;
    expect(await screen.findByText("Your email is verified. You can sign in.")).toBeInTheDocument();
    expect(
      screen.queryByText("This verification link is invalid or has expired."),
    ).not.toBeInTheDocument();
  });
});
