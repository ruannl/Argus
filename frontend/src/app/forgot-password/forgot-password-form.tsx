"use client";

import Link from "next/link";
import { useActionState } from "react";

import { requestPasswordResetAction } from "@/lib/server/account-actions";

type FormState = {
  status: "idle" | "success" | "error";
  message: string;
  email: string;
};

const initialState: FormState = {
  status: "idle",
  message: "",
  email: "",
};

export default function ForgotPasswordForm() {
  const [state, formAction, pending] = useActionState(
    async (_previousState: FormState, formData: FormData) => {
      const result = await requestPasswordResetAction(formData);
      return {
        status: result.ok ? ("success" as const) : ("error" as const),
        message: result.message,
        email: result.email ?? "",
      };
    },
    initialState,
  );

  if (state.status === "success") {
    return (
      <div className="mt-8 space-y-6">
        <p aria-live="polite" className="account-feedback account-feedback-success font-semibold">
          {state.message}
        </p>
        <Link className="argus-primary-action account-primary-action" href="/login">
          Sign in
        </Link>
      </div>
    );
  }

  return (
    <form action={formAction} className="mt-8 space-y-5">
      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="forgot-password-email">
          Email
        </label>
        <input
          autoComplete="email"
          className="account-input mt-2 block w-full"
          defaultValue={state.email}
          id="forgot-password-email"
          name="email"
          required
          type="email"
        />
      </div>

      {state.message ? (
        <p
          aria-live="polite"
          className={`account-feedback ${
            state.status === "error" ? "account-feedback-error" : "account-feedback-neutral"
          } font-semibold`}
        >
          {state.message}
        </p>
      ) : null}
      <button
        className="argus-primary-action account-primary-action disabled:cursor-not-allowed disabled:opacity-60"
        disabled={pending}
        type="submit"
      >
        Request password reset
      </button>
      <p className="text-center text-sm leading-6 text-muted">
        Remember your password?{" "}
        <Link className="font-semibold text-ink underline underline-offset-4" href="/login">
          Sign in
        </Link>
      </p>
    </form>
  );
}
