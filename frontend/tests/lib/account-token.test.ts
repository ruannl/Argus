import { describe, expect, it } from "vitest";

import {
  ACCOUNT_TOKEN_PATTERN,
  accountTokenCookieName,
  accountTokenCookieOptions,
  decodeAccountTokenCookie,
  encodeAccountTokenCookie,
  takeDeliveredToken,
} from "@/lib/account-token";

const token = "a".repeat(64);
const deliveryId = "b".repeat(32);

describe("account token delivery", () => {
  it("moves a well-formed token out of the URL for both flows", () => {
    expect(takeDeliveredToken("/verify", `?token=${token}`)).toEqual({ flow: "verify", token });
    expect(takeDeliveredToken("/reset", `?token=${token}`)).toEqual({ flow: "reset", token });
  });

  it("reports a malformed token so the proxy can strip it before rendering", () => {
    expect(takeDeliveredToken("/verify", "?token=abc")).toEqual({ flow: "verify", token: null });
    expect(takeDeliveredToken("/reset", "?token=ABC")).toEqual({ flow: "reset", token: null });
  });

  it("rejects ambiguous delivery URLs rather than choosing one token", () => {
    for (const flow of ["verify", "reset"]) {
      expect(takeDeliveredToken(`/${flow}`, `?token=${token}&token=${token}`)).toEqual({
        flow,
        token: null,
      });
    }
  });

  it("ignores other paths and requests without a delivered token", () => {
    expect(takeDeliveredToken("/login", `?token=${token}`)).toBeNull();
    expect(takeDeliveredToken("/verify", "")).toBeNull();
  });

  it("round-trips the token and its delivery identifier through the cookie value", () => {
    expect(decodeAccountTokenCookie(encodeAccountTokenCookie(deliveryId, token))).toEqual({
      token,
      deliveryId,
    });
  });

  it("rejects a cookie that does not carry one valid delivery and token pair", () => {
    expect(decodeAccountTokenCookie(undefined)).toBeNull();
    expect(decodeAccountTokenCookie("")).toBeNull();
    expect(decodeAccountTokenCookie(token)).toBeNull();
    expect(decodeAccountTokenCookie(`${deliveryId}:${"a".repeat(63)}`)).toBeNull();
    expect(decodeAccountTokenCookie(`${deliveryId}:${"A".repeat(64)}`)).toBeNull();
    expect(decodeAccountTokenCookie(`${"b".repeat(31)}:${token}`)).toBeNull();
    expect(decodeAccountTokenCookie(`${deliveryId}:${token}:extra`)).toBeNull();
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
