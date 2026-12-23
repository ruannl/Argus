"use server";

import "server-only";

import { cookies } from "next/headers";

import {
  accountTokenCookieName,
  accountTokenCookieOptions,
  ACCOUNT_LINK_CHANGED_MESSAGE,
  decodeAccountTokenCookie,
  type AccountTokenFlow,
} from "@/lib/account-token";
import {
  loginAccount,
  logoutSession,
  registerAccount,
  requestPasswordReset,
  resendVerification,
  resetPassword,
  verifyEmail,
} from "@/lib/server/backend-client";
import { auth, signIn, signOut } from "@/auth";
import { parseReturnPath } from "@/lib/goal-return";
import { markOperationFailure, observeOperation } from "./operational-health/observations";
import type {
  AccountRequestResult,
  AcceptedResponse,
  LoginResponse,
  PasswordResetResponse,
  VerifiedResponse,
} from "@/lib/server/backend-client";

const REGISTER_SUCCESS_MESSAGE = "Check your email for the next step.";
const REGISTER_INVALID_REQUEST_MESSAGE = "That email could not be accepted.";
const RATE_LIMITED_MESSAGE = "Please try again later.";
const UNAVAILABLE_MESSAGE = "Something went wrong. Please try again later.";
const VERIFY_SUCCESS_MESSAGE = "Your email is verified. You can sign in.";
const LOGIN_INVALID_MESSAGE = "We could not sign you in with those details.";
const INVALID_TOKEN_MESSAGE = "This verification link is invalid or has expired.";
const REQUEST_PASSWORD_RESET_EMPTY_MESSAGE = "Enter your email.";
const REQUEST_PASSWORD_RESET_SUCCESS_MESSAGE =
  "If that email can receive a reset link, we sent one.";
const RESET_PASSWORD_SUCCESS_MESSAGE = "Your password has been reset. You can sign in.";
const RESET_PASSWORD_POLICY_MESSAGE = "That password could not be accepted.";
const RESET_PASSWORD_INVALID_TOKEN_MESSAGE = "This reset link is invalid or has expired.";

type AccountActionResult =
  { ok: true; message: string; email?: string } | { ok: false; message: string; email?: string };

type PasswordResetActionResult = { ok: true; message: string } | { ok: false; message: string };

type VerifyActionResult =
  { ok: true; message: string } | { ok: false; message: string; retryable: boolean };

function formString(formData: FormData, name: string): string | null {
  const value = formData.get(name);
  return typeof value === "string" ? value : null;
}

function unreachable(value: never): never {
  void value;
  throw new Error("unrecognized account result kind");
}

function registerMessage(result: AccountRequestResult<AcceptedResponse>): string {
  if (result.ok) {
    return REGISTER_SUCCESS_MESSAGE;
  }

  switch (result.kind) {
    case "invalid_request":
      return REGISTER_INVALID_REQUEST_MESSAGE;
    case "invalid_token":
      return UNAVAILABLE_MESSAGE;
    case "rate_limited":
      return RATE_LIMITED_MESSAGE;
    case "unavailable":
      return UNAVAILABLE_MESSAGE;
  }

  return unreachable(result.kind);
}

function verifyMessage(result: AccountRequestResult<VerifiedResponse>): string {
  if (result.ok) {
    return VERIFY_SUCCESS_MESSAGE;
  }

  switch (result.kind) {
    case "invalid_request":
      return RESET_PASSWORD_POLICY_MESSAGE;
    case "invalid_token":
      return INVALID_TOKEN_MESSAGE;
    case "rate_limited":
      return RATE_LIMITED_MESSAGE;
    case "unavailable":
      return UNAVAILABLE_MESSAGE;
  }

  return unreachable(result.kind);
}

function loginMessage(result: AccountRequestResult<LoginResponse>): string {
  if (result.ok) {
    return "";
  }

  switch (result.kind) {
    case "invalid_credentials":
    case "invalid_request":
      return LOGIN_INVALID_MESSAGE;
    case "rate_limited":
      return RATE_LIMITED_MESSAGE;
    case "invalid_token":
    case "unavailable":
      return UNAVAILABLE_MESSAGE;
  }

  return unreachable(result.kind);
}

function requestPasswordResetMessage(result: AccountRequestResult<AcceptedResponse>): string {
  if (result.ok) {
    return REQUEST_PASSWORD_RESET_SUCCESS_MESSAGE;
  }

  switch (result.kind) {
    case "invalid_request":
    case "invalid_token":
    case "unavailable":
      return UNAVAILABLE_MESSAGE;
    case "rate_limited":
      return RATE_LIMITED_MESSAGE;
  }

  return unreachable(result.kind);
}

type ResetPasswordMessageResult =
  AccountRequestResult<PasswordResetResponse> | { ok: false; kind: "invalid_credentials" };

function resetPasswordMessage(result: ResetPasswordMessageResult): string {
  if (result.ok) {
    return RESET_PASSWORD_SUCCESS_MESSAGE;
  }

  switch (result.kind) {
    case "invalid_request":
      return RESET_PASSWORD_POLICY_MESSAGE;
    case "invalid_token":
      return RESET_PASSWORD_INVALID_TOKEN_MESSAGE;
    case "invalid_credentials":
    case "unavailable":
      return UNAVAILABLE_MESSAGE;
    case "rate_limited":
      return RATE_LIMITED_MESSAGE;
  }

  return UNAVAILABLE_MESSAGE;
}

export async function loginAction(formData: FormData): Promise<AccountActionResult> {
  return observeOperation("action.account.login", async () => {
    const email = formString(formData, "email");
    const password = formString(formData, "password");

    if (email === null || password === null || email.length === 0 || password.length === 0) {
      return { ok: false, message: LOGIN_INVALID_MESSAGE, email: email ?? "" };
    }

    try {
      const result = await loginAccount(email, password);
      if (!result.ok) {
        markOperationFailure(result.kind);
        return { ok: false, message: loginMessage(result), email };
      }

      await signIn("credentials", {
        backendToken: result.value.token,
        expiresAt: result.value.expires_at,
        redirect: false,
      });
      return { ok: true, message: "", email };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE, email };
    }
  });
}

export async function endSessionAction(formData?: FormData): Promise<void> {
  return observeOperation("action.account.logout", async () => {
    let backendToken: string | undefined;
    try {
      backendToken = (await auth())?.user?.backendToken;
    } catch {
      markOperationFailure();
      backendToken = undefined;
    }

    if (backendToken) {
      try {
        const result = await logoutSession(backendToken);
        if (!result.ok) markOperationFailure(result.kind);
      } catch {
        markOperationFailure();
        // The frontend session must still be cleared when the backend is unavailable.
      }
    } else {
      markOperationFailure("unauthorized");
    }

    const rawReturnTo = formData?.get("returnTo");
    const returnTo = parseReturnPath(typeof rawReturnTo === "string" ? rawReturnTo : null);
    await signOut({
      redirectTo: returnTo ? `/login?returnTo=${encodeURIComponent(returnTo)}` : "/login",
    });
  });
}

export async function registerAccountAction(formData: FormData): Promise<AccountActionResult> {
  return observeOperation("action.account.register", async () => {
    const email = formString(formData, "email");

    if (email === null || email.length === 0) {
      return { ok: false, message: REGISTER_INVALID_REQUEST_MESSAGE, email: email ?? "" };
    }

    try {
      const result = await registerAccount(email);
      if (result.ok) {
        return { ok: true, message: registerMessage(result), email };
      }
      markOperationFailure(result.kind);
      return { ok: false, message: registerMessage(result), email };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE, email };
    }
  });
}

export async function resendVerificationAction(formData: FormData): Promise<AccountActionResult> {
  return observeOperation("action.account.resend_verification", async () => {
    const email = formString(formData, "email");

    if (email === null || email.length === 0) {
      return { ok: false, message: REGISTER_INVALID_REQUEST_MESSAGE, email: email ?? "" };
    }

    try {
      const result = await resendVerification(email);
      if (result.ok) {
        return { ok: true, message: registerMessage(result), email };
      }
      markOperationFailure(result.kind);
      return { ok: false, message: registerMessage(result), email };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE, email };
    }
  });
}

export async function confirmVerification(
  password: string,
  deliveryId: string,
): Promise<VerifyActionResult> {
  return observeOperation("action.account.verify", async () => {
    const store = await cookies();
    const delivered = decodeAccountTokenCookie(store.get(accountTokenCookieName("verify"))?.value);
    if (delivered === null) {
      return { ok: false, message: INVALID_TOKEN_MESSAGE, retryable: false };
    }
    if (typeof deliveryId !== "string" || deliveryId !== delivered.deliveryId) {
      // Another link replaced this flow's cookie. Fail closed without clearing
      // the newer delivery's authority.
      return { ok: false, message: ACCOUNT_LINK_CHANGED_MESSAGE, retryable: false };
    }
    if (typeof password !== "string" || password.length === 0) {
      return { ok: false, message: RESET_PASSWORD_POLICY_MESSAGE, retryable: true };
    }

    try {
      const result = await verifyEmail(delivered.token, password);
      if (result.ok) {
        clearAccountToken(store, "verify");
        return { ok: true, message: verifyMessage(result) };
      }

      markOperationFailure(result.kind);
      const retryable = result.kind !== "invalid_token";
      if (!retryable) {
        clearAccountToken(store, "verify");
      }
      return { ok: false, message: verifyMessage(result), retryable };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE, retryable: true };
    }
  });
}

export async function requestPasswordResetAction(formData: FormData): Promise<AccountActionResult> {
  return observeOperation("action.account.request_password_reset", async () => {
    const email = formString(formData, "email");

    if (email === null || email.length === 0) {
      return {
        ok: false,
        message: REQUEST_PASSWORD_RESET_EMPTY_MESSAGE,
        email: email ?? "",
      };
    }

    try {
      const result = await requestPasswordReset(email);
      if (!result.ok) markOperationFailure(result.kind);
      return {
        ok: result.ok,
        message: requestPasswordResetMessage(result),
        email,
      };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE, email };
    }
  });
}

export async function resetPasswordAction(
  password: string,
  deliveryId: string,
): Promise<PasswordResetActionResult> {
  return observeOperation("action.account.reset_password", async () => {
    const store = await cookies();
    const delivered = decodeAccountTokenCookie(store.get(accountTokenCookieName("reset"))?.value);
    if (delivered === null) {
      return { ok: false, message: RESET_PASSWORD_INVALID_TOKEN_MESSAGE };
    }
    if (typeof deliveryId !== "string" || deliveryId !== delivered.deliveryId) {
      // Fail closed without clearing the newer delivery's authority.
      return { ok: false, message: ACCOUNT_LINK_CHANGED_MESSAGE };
    }

    if (typeof password !== "string" || password.length === 0) {
      return { ok: false, message: RESET_PASSWORD_POLICY_MESSAGE };
    }

    try {
      const result = await resetPassword(delivered.token, password);
      if (!result.ok) markOperationFailure(result.kind);
      if (result.ok || result.kind === "invalid_token") {
        clearAccountToken(store, "reset");
      }
      return { ok: result.ok, message: resetPasswordMessage(result) };
    } catch {
      markOperationFailure();
      return { ok: false, message: UNAVAILABLE_MESSAGE };
    }
  });
}

function clearAccountToken(
  store: Awaited<ReturnType<typeof cookies>>,
  flow: AccountTokenFlow,
): void {
  // Overwrite with an expired value on the same path so the browser drops it.
  store.set(accountTokenCookieName(flow), "", {
    ...accountTokenCookieOptions(flow),
    maxAge: 0,
  });
}
