import { describe, expect, it } from "vitest";

import {
  ACCOUNT_TOKEN_PATTERN,
  accountTokenCookieName,
  accountTokenCookieOptions,
  takeDeliveredToken,
} from "@/lib/account-token";

const token = "a".repeat(64);

describe("account token delivery", () => {
  it("moves a well-formed token out of the URL for both flows", () => {
    expect(takeDeliveredToken("/verify", `?token=${token}`)).toEqual({ flow: "verify", token });
    expect(takeDeliveredToken("/reset", `?token=${token}`)).toEqual({ flow: "reset", token });
  });

  it("reports a malformed token so the proxy can strip it before rendering", () => {
    expect(takeDeliveredToken("/verify", "?token=abc")).toEqual({ flow: "verify", token: null });
    expect(takeDeliveredToken("/reset", "?token=ABC")).toEqual({ flow: "reset", token: null });
  });

  it("ignores other paths and requests without a delivered token", () => {
    expect(takeDeliveredToken("/login", `?token=${token}`)).toBeNull();
    expect(takeDeliveredToken("/verify", "")).toBeNull();
  });

  it("scopes each cookie to its page and keeps it unreadable to scripts", () => {
    expect(accountTokenCookieName("verify")).toBe("argus-verify-token");
    expect(accountTokenCookieName("reset")).toBe("argus-reset-token");
    expect(accountTokenCookieOptions("verify")).toMatchObject({
      httpOnly: true,
      path: "/verify",
      sameSite: "lax",
      maxAge: 86_400,
    });
    expect(accountTokenCookieOptions("reset")).toMatchObject({
      httpOnly: true,
      path: "/reset",
      sameSite: "lax",
      maxAge: 3_600,
    });
  });

  it("accepts exactly 64 lowercase hex characters", () => {
    expect(ACCOUNT_TOKEN_PATTERN.test(token)).toBe(true);
    expect(ACCOUNT_TOKEN_PATTERN.test("a".repeat(63))).toBe(false);
    expect(ACCOUNT_TOKEN_PATTERN.test("A".repeat(64))).toBe(false);
  });
});
