"use client";

import Link from "next/link";
import { type FormEvent, useEffect, useRef, useState } from "react";

import { confirmVerification } from "@/lib/server/account-actions";

const UNAVAILABLE_MESSAGE = "Something went wrong. Please try again later.";

type ConfirmControlProps = {
  deliveryId: string | null;
  hasValidToken: boolean;
};

export default function ConfirmControl({ deliveryId, hasValidToken }: ConfirmControlProps) {
  const [pending, setPending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [terminalMessage, setTerminalMessage] = useState<string | null>(null);
  const [successful, setSuccessful] = useState(false);
  const inFlight = useRef(false);
  const settled = useRef(false);
  const terminalRef = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    if (terminalMessage !== null) {
      terminalRef.current?.focus();
    }
  }, [terminalMessage]);

  if (terminalMessage !== null) {
    return (
      <div className="mt-6 space-y-4">
        <p
          className={`rounded-2xl px-5 py-4 text-base leading-7 font-semibold ${successful ? "bg-success-soft text-success-ink" : "bg-elevated text-ink"}`}
          ref={terminalRef}
          role={successful ? "status" : "alert"}
          tabIndex={-1}
        >
          {terminalMessage}
        </p>
        {successful ? (
          <Link
            className="inline-flex w-full items-center justify-center rounded-full bg-ink px-6 py-3.5 text-base font-bold text-page transition hover:bg-ink-hover"
            href="/login"
          >
            Sign in
          </Link>
        ) : (
          <Link className="font-semibold text-ink underline underline-offset-4" href="/register">
            Request a new verification link
          </Link>
        )}
      </div>
    );
  }

  if (!hasValidToken) {
    return (
      <p className="rounded-2xl bg-elevated px-5 py-4 text-base leading-7 font-semibold text-ink">
        This verification link is invalid or has expired.
      </p>
    );
  }

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (inFlight.current || settled.current) {
      return;
    }

    const password = new FormData(event.currentTarget).get("password");
    if (typeof password !== "string" || password.length === 0) {
      return;
    }

    inFlight.current = true;
    setPending(true);
    setError(null);

    void confirmVerification(password, deliveryId ?? "")
      .then((result) => {
        inFlight.current = false;
        setPending(false);
        if (!result.ok && result.retryable) {
          setError(result.message);
          return;
        }

        settled.current = true;
        setSuccessful(result.ok);
        setTerminalMessage(result.message);
      })
      .catch(() => {
        inFlight.current = false;
        setError(UNAVAILABLE_MESSAGE);
        setPending(false);
      });
  }

  return (
    <form className="mt-6 space-y-5" method="post" onSubmit={handleSubmit}>
      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="verify-password">
          New password
        </label>
        <input
          aria-describedby="verify-password-hint"
          autoComplete="new-password"
          className="mt-2 block w-full rounded-2xl border border-line bg-surface px-4 py-3 text-base text-ink outline-none transition placeholder:text-faint focus:border-accent focus:ring-4 focus:ring-accent-ring"
          id="verify-password"
          minLength={12}
          name="password"
          readOnly={pending}
          required
          type="password"
        />
        <p className="mt-2 text-sm leading-6 text-muted" id="verify-password-hint">
          Use at least 12 characters.
        </p>
      </div>
      {error ? (
        <p role="alert" className="rounded-2xl bg-elevated px-5 py-4 text-base text-ink">
          {error}
        </p>
      ) : null}
      <button
        aria-busy={pending}
        className="inline-flex w-full items-center justify-center rounded-full bg-accent px-6 py-3.5 text-base font-bold text-accent-ink transition hover:bg-accent-hover disabled:cursor-not-allowed disabled:opacity-60"
        disabled={pending}
        type="submit"
      >
        Set password and verify email
      </button>
    </form>
  );
}
