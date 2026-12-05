import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@/lib/server/account-actions", () => ({
  confirmVerification: vi.fn(),
}));

import ConfirmControl from "@/app/verify/confirm-control";
import { confirmVerification } from "@/lib/server/account-actions";

const deliveryId = "b".repeat(32);
const password = "my-mailbox-setup-password";
const submit = { name: "Set password and verify email" };
const successMessage = "Your email is verified. You can sign in.";

function renderControl(hasValidToken = true) {
  return render(
    <ConfirmControl deliveryId={hasValidToken ? deliveryId : null} hasValidToken={hasValidToken} />,
  );
}

describe("verification confirm control", () => {
  beforeEach(() => {
    vi.mocked(confirmVerification).mockReset();
  });

  it.each([
    ["success", { ok: true, message: successMessage }],
    [
      "invalid token",
      { ok: false, message: "This verification link is invalid or has expired.", retryable: false },
    ],
  ] as const)("renders the terminal %s result", async (_name, result) => {
    vi.mocked(confirmVerification).mockResolvedValue(result);
    const user = userEvent.setup();
    renderControl();

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", submit));

    const terminal = await screen.findByText(result.message);
    expect(terminal).toBeInTheDocument();
    expect(screen.queryByRole("button", submit)).not.toBeInTheDocument();
    expect(confirmVerification).toHaveBeenCalledWith(password, deliveryId);
    if (result.ok) {
      expect(terminal).toHaveAttribute("role", "status");
      expect(terminal).toHaveFocus();
      expect(screen.getByRole("link", { name: "Sign in" })).toHaveAttribute("href", "/login");
    } else {
      expect(terminal).toHaveAttribute("role", "alert");
      expect(terminal).toHaveFocus();
      expect(screen.getByRole("link", { name: "Request a new verification link" })).toHaveAttribute(
        "href",
        "/register",
      );
    }
  });

  it("shows the invalid-link copy instead of a form when the cookie is absent", () => {
    renderControl(false);

    expect(
      screen.getByText("This verification link is invalid or has expired."),
    ).toBeInTheDocument();
    expect(screen.queryByLabelText("New password")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", submit)).not.toBeInTheDocument();
  });

  it("does not submit without a password and lets the user retry a rejected password", async () => {
    vi.mocked(confirmVerification)
      .mockResolvedValueOnce({
        ok: false,
        message: "That password could not be accepted.",
        retryable: true,
      })
      .mockResolvedValueOnce({ ok: true, message: successMessage });
    const user = userEvent.setup();
    renderControl();
    const button = screen.getByRole("button", submit);
    const input = screen.getByLabelText("New password");

    await user.click(button);
    expect(confirmVerification).not.toHaveBeenCalled();
    await user.type(input, "password-that-is-rejected");
    await user.click(button);
    expect(await screen.findByRole("alert")).toHaveTextContent(
      "That password could not be accepted.",
    );
    await user.clear(input);
    await user.type(input, password);
    await user.click(button);
    expect(await screen.findByRole("link", { name: "Sign in" })).toBeInTheDocument();
    expect(confirmVerification).toHaveBeenLastCalledWith(password, deliveryId);
  });

  it("keeps the terminal result when the server clears the cookie", async () => {
    vi.mocked(confirmVerification).mockResolvedValue({ ok: true, message: successMessage });
    const user = userEvent.setup();
    const { rerender } = renderControl();

    await user.type(screen.getByLabelText("New password"), password);
    await user.click(screen.getByRole("button", submit));
    expect(await screen.findByText(successMessage)).toBeInTheDocument();

    rerender(<ConfirmControl deliveryId={null} hasValidToken={false} />);

    expect(screen.getByText(successMessage)).toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveFocus();
    expect(
      screen.queryByText("This verification link is invalid or has expired."),
    ).not.toBeInTheDocument();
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
    renderControl();
    const button = screen.getByRole("button", submit);
    await user.type(screen.getByLabelText("New password"), password);

    const firstClick = user.click(button);
    await waitFor(() => expect(button).toBeDisabled());
    await user.click(button);
    expect(confirmVerification).toHaveBeenCalledTimes(1);

    resolveFirst({ ok: true, message: successMessage });
    await firstClick;
    expect(await screen.findByText(successMessage)).toBeInTheDocument();
    expect(
      screen.queryByText("This verification link is invalid or has expired."),
    ).not.toBeInTheDocument();
  });
});
