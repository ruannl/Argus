import { render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { testCookieStore } from "../../../vitest.setup";

vi.mock("@/lib/server/account-actions", () => ({
  resetPasswordAction: vi.fn(),
}));

import ResetPage from "@/app/reset/page";
import { accountTokenCookieName, encodeAccountTokenCookie } from "@/lib/account-token";
import { resetPasswordAction } from "@/lib/server/account-actions";

const cookieName = accountTokenCookieName("reset");
const token = "a".repeat(64);
const deliveryId = "b".repeat(32);

async function renderReset(deliveredToken?: string) {
  testCookieStore.get.mockImplementation((name: string) =>
    name === cookieName && deliveredToken !== undefined
      ? { name: cookieName, value: encodeAccountTokenCookie(deliveryId, deliveredToken) }
      : undefined,
  );
  render(await ResetPage());
}

describe("reset page", () => {
  beforeEach(() => {
    testCookieStore.get.mockReset();
  });

  it.each([undefined, "", "abc", "a".repeat(63), "A".repeat(64)])(
    "shows invalid-link copy and does not call the action on GET for %#",
    async (delivered) => {
      await renderReset(delivered);

      expect(screen.getByText("This reset link is invalid or has expired.")).toBeInTheDocument();
      expect(screen.queryByLabelText("New password")).not.toBeInTheDocument();
      expect(resetPasswordAction).not.toHaveBeenCalled();
    },
  );

  it("renders the password form for a well-formed token without consuming it or exposing it", async () => {
    await renderReset(token);

    expect(screen.getByLabelText("New password")).toHaveAttribute("autocomplete", "new-password");
    expect(screen.getByLabelText("New password")).toHaveAttribute("minlength", "12");
    expect(screen.getByRole("button", { name: "Reset password" })).toBeInTheDocument();
    expect(resetPasswordAction).not.toHaveBeenCalled();
    expect(document.body.innerHTML).not.toContain(token);
  });
});
