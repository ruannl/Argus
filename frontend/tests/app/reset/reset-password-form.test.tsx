import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({
  resetPasswordAction: vi.fn(),
}));

import ResetPasswordForm from "@/app/reset/reset-password-form";
import { resetPasswordAction } from "@/lib/server/account-actions";
import { installSessionChangeChannel } from "../../support/session-change-channel";

const deliveryId = "c".repeat(32);
const password = "a compliant password";
const successMessage = "Your password has been reset. You can sign in.";

function renderForm(hasValidToken = true) {
  return render(
    <ResetPasswordForm
      deliveryId={hasValidToken ? deliveryId : null}
      hasValidToken={hasValidToken}
    />,
  );
}

describe("reset password form", () => {
  afterEach(() => vi.unstubAllGlobals());

  beforeEach(() => {
    vi.mocked(resetPasswordAction).mockReset();
  });

  it("submits the delivery identifier and keeps the token in the page cookie", async () => {
    const channel = installSessionChangeChannel();
    vi.mocked(resetPasswordAction).mockResolvedValue({
      ok: true,
      message: successMessage,
    });
    const user = userEvent.setup();
    renderForm();

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", { name: "Reset password" }));

    const terminal = await screen.findByText(successMessage);
    expect(terminal).toHaveAttribute("role", "status");
    expect(terminal).toHaveFocus();
    expect(resetPasswordAction).toHaveBeenCalledWith(password, deliveryId);
    expect(screen.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/login");
    expect(screen.queryByRole("button", { name: "Reset password" })).not.toBeInTheDocument();
    expect(channel.posted("argus-session-change")).toEqual([
      { name: "argus-session-change", data: "session-invalidated" },
    ]);
  });

  it("shows the invalid-link copy instead of a form when the cookie is absent", () => {
    renderForm(false);

    expect(screen.getByText("This reset link is invalid or has expired.")).toBeInTheDocument();
    expect(screen.queryByLabelText("New password")).not.toBeInTheDocument();
  });

  it("announces and focuses a terminal invalid-link result", async () => {
    vi.mocked(resetPasswordAction).mockResolvedValue({
      ok: false,
      message: "This reset link is invalid or has expired.",
    });
    const user = userEvent.setup();
    renderForm();

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", { name: "Reset password" }));

    const terminal = await screen.findByRole("alert");
    expect(terminal).toHaveTextContent("This reset link is invalid or has expired.");
    expect(terminal).toHaveFocus();
  });

  it("keeps the terminal result when the server clears the cookie", async () => {
    vi.mocked(resetPasswordAction).mockResolvedValue({ ok: true, message: successMessage });
    const user = userEvent.setup();
    const { rerender } = renderForm();

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", { name: "Reset password" }));
    expect(await screen.findByText(successMessage)).toBeInTheDocument();

    rerender(<ResetPasswordForm deliveryId={null} hasValidToken={false} />);

    expect(screen.getByText(successMessage)).toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveFocus();
    expect(
      screen.queryByText("This reset link is invalid or has expired."),
    ).not.toBeInTheDocument();
  });

  it.each([
    ["policy", { ok: false, message: "That password could not be accepted." }],
    ["rate limit", { ok: false, message: "Please try again later." }],
  ] as const)("keeps the form for a retryable %s result", async (_name, result) => {
    vi.mocked(resetPasswordAction).mockResolvedValueOnce(result).mockResolvedValueOnce({
      ok: true,
      message: successMessage,
    });
    const user = userEvent.setup();
    renderForm();
    const input = screen.getByLabelText("New password");

    await user.type(input, password);
    await user.click(screen.getByRole("button", { name: "Reset password" }));
    expect(await screen.findByText(result.message)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Reset password" })).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Reset password" }));
    expect(await screen.findByText(successMessage)).toBeInTheDocument();
    expect(resetPasswordAction).toHaveBeenCalledTimes(2);
  });

  it("does not call the action for an empty password", async () => {
    renderForm();
    const form = screen.getByRole("button", { name: "Reset password" }).closest("form");

    form?.dispatchEvent(new SubmitEvent("submit", { bubbles: true, cancelable: true }));

    expect(await screen.findByText("That password could not be accepted.")).toBeInTheDocument();
    expect(resetPasswordAction).not.toHaveBeenCalled();
  });

  it("keeps the first terminal result when a second submit is attempted while pending", async () => {
    let resolveFirst!: (result: { ok: true; message: string }) => void;
    vi.mocked(resetPasswordAction).mockReturnValueOnce(
      new Promise((resolve) => {
        resolveFirst = resolve;
      }),
    );
    vi.mocked(resetPasswordAction).mockResolvedValueOnce({
      ok: false,
      message: "This reset link is invalid or has expired.",
    });
    const user = userEvent.setup();
    renderForm();
    const input = screen.getByLabelText("New password");
    const button = screen.getByRole("button", { name: "Reset password" });

    await user.type(input, password);
    const firstSubmit = user.click(button);
    await waitFor(() => expect(button).toBeDisabled());
    await user.click(button);
    expect(resetPasswordAction).toHaveBeenCalledTimes(1);

    resolveFirst({ ok: true, message: successMessage });
    await firstSubmit;
    expect(await screen.findByText(successMessage)).toBeInTheDocument();
    expect(
      screen.queryByText("This reset link is invalid or has expired."),
    ).not.toBeInTheDocument();
  });
});
