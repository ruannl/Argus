"use client";

import Link from "next/link";
import { type FormEvent, useEffect, useRef, useState } from "react";

import { resetPasswordAction } from "@/lib/server/account-actions";
import { announceSessionChange, SESSION_CHANGE_SIGNAL } from "@/lib/session-change-signal";

const POLICY_MESSAGE = "That password could not be accepted.";
const RATE_LIMITED_MESSAGE = "Please try again later.";
const UNAVAILABLE_MESSAGE = "Something went wrong. Please try again later.";
const SUCCESS_MESSAGE = "Your password has been reset. You can sign in.";
const INVALID_RESET_LINK_MESSAGE = "This reset link is invalid or has expired.";

type ResetActionResult = {
  ok: boolean;
  message: string;
};

function isRetryableMessage(message: string): boolean {
  return message === POLICY_MESSAGE || message === RATE_LIMITED_MESSAGE;
}

type ResetPasswordFormProps = {
  deliveryId: string | null;
  hasValidToken: boolean;
};

export default function ResetPasswordForm({ deliveryId, hasValidToken }: ResetPasswordFormProps) {
  const [pending, setPending] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [successful, setSuccessful] = useState(false);
  const [terminal, setTerminal] = useState(false);
  const inFlight = useRef(false);
  const settled = useRef(false);
  const terminalRef = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    if (terminal) {
      terminalRef.current?.focus();
    }
  }, [terminal]);

  if (message !== null && terminal) {
    return (
      <div className="mt-6 space-y-4">
        <p
          className={`account-feedback font-semibold ${
            successful ? "account-feedback-success" : "account-feedback-error"
          }`}
          ref={terminalRef}
          role={successful ? "status" : "alert"}
          tabIndex={-1}
        >
          {message}
        </p>
        {successful ? (
          <Link className="argus-primary-action account-primary-action" href="/login">
            Sign in
          </Link>
        ) : null}
      </div>
    );
  }

  if (!hasValidToken) {
    return (
      <p className="account-feedback account-feedback-warning font-semibold">
        {INVALID_RESET_LINK_MESSAGE}
      </p>
    );
  }

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();

    if (inFlight.current || settled.current) {
      return;
    }

    const formData = new FormData(event.currentTarget);
    const passwordValue = formData.get("password");
    const password = typeof passwordValue === "string" ? passwordValue : "";

    if (password.length === 0) {
      setMessage(POLICY_MESSAGE);
      return;
    }

    inFlight.current = true;
    setPending(true);

    void resetPasswordAction(password, deliveryId ?? "")
      .then((result: ResetActionResult) => {
        if (settled.current) {
          return;
        }

        if (result.ok) announceSessionChange(SESSION_CHANGE_SIGNAL.invalidated);

        inFlight.current = false;
        setPending(false);

        if (!result.ok && isRetryableMessage(result.message)) {
          setMessage(result.message);
          return;
        }

        settled.current = true;
        setTerminal(true);
        setSuccessful(result.ok && result.message === SUCCESS_MESSAGE);
        setMessage(result.message);
      })
      .catch(() => {
        if (settled.current) {
          return;
        }

        inFlight.current = false;
        settled.current = true;
        setTerminal(true);
        setSuccessful(false);
        setMessage(UNAVAILABLE_MESSAGE);
        setPending(false);
      });
  }

  return (
    <form className="mt-6 space-y-5" method="post" onSubmit={handleSubmit}>
      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="reset-password">
          New password
        </label>
        <input
          autoComplete="new-password"
          className="account-input mt-2 block w-full"
          id="reset-password"
          minLength={12}
          name="password"
          required
          type="password"
        />
        <p className="mt-2 text-sm leading-6 text-muted">Use at least 12 characters.</p>
      </div>

      {message !== null ? (
        <p aria-live="polite" className="account-feedback account-feedback-error font-semibold">
          {message}
        </p>
      ) : null}
      <button
        aria-busy={pending}
        className="argus-primary-action account-primary-action disabled:cursor-not-allowed disabled:opacity-60"
        disabled={pending}
        type="submit"
      >
        Reset password
      </button>
    </form>
  );
}
