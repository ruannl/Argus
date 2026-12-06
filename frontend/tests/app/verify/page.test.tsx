import { render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { testCookieStore } from "../../../vitest.setup";

vi.mock("@/lib/server/backend-client", () => ({
  registerAccount: vi.fn(),
  resendVerification: vi.fn(),
  verifyEmail: vi.fn(),
}));

vi.mock("@/lib/server/account-actions", () => ({
  confirmVerification: vi.fn(),
}));

import VerifyPage from "@/app/verify/page";
import { accountTokenCookieName, encodeAccountTokenCookie } from "@/lib/account-token";
import { verifyEmail } from "@/lib/server/backend-client";

const cookieName = accountTokenCookieName("verify");
const token = "a".repeat(64);
const deliveryId = "b".repeat(32);

async function renderVerify(
  deliveredToken?: string,
  searchParams: { delivery?: string | string[] } = { delivery: deliveryId },
) {
  testCookieStore.get.mockImplementation((name: string) =>
    name === cookieName && deliveredToken !== undefined
      ? { name: cookieName, value: encodeAccountTokenCookie(deliveryId, deliveredToken) }
      : undefined,
  );
  const props = { searchParams: Promise.resolve(searchParams) };
  render(await VerifyPage(props));
}

describe("verify page", () => {
  beforeEach(() => {
    testCookieStore.get.mockReset();
  });

  it.each([undefined, "", "abc", "a".repeat(63), "A".repeat(64)])(
    "shows the invalid-link copy and does not call the backend for %#",
    async (delivered) => {
      await renderVerify(delivered);

      expect(
        screen.getByText("This verification link is invalid or has expired."),
      ).toBeInTheDocument();
      expect(screen.queryByLabelText("New password")).not.toBeInTheDocument();
      expect(verifyEmail).not.toHaveBeenCalled();
    },
  );

  it.each([{}, { delivery: "c".repeat(32) }, { delivery: [deliveryId, deliveryId] }])(
    "shows no password form when the page request does not identify the stored delivery (%#)",
    async (searchParams) => {
      await renderVerify(token, searchParams);

      expect(
        screen.getByText("This verification link is invalid or has expired."),
      ).toBeInTheDocument();
      expect(screen.queryByLabelText("New password")).not.toBeInTheDocument();
      expect(verifyEmail).not.toHaveBeenCalled();
    },
  );

  it("shows a confirm control for the matching delivery without consuming its token on GET", async () => {
    await renderVerify(token);

    expect(screen.getByLabelText("New password")).toHaveAttribute("autocomplete", "new-password");
    expect(
      screen.getByRole("button", { name: "Set password and verify email" }),
    ).toBeInTheDocument();
    expect(verifyEmail).not.toHaveBeenCalled();
    expect(document.body.innerHTML).not.toContain(token);
  });
});
