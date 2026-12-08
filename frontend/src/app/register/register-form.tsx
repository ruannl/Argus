"use client";

import { useActionState } from "react";

import { registerAccountAction, resendVerificationAction } from "@/lib/server/account-actions";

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

function stateFromActionResult(result: {
  ok: boolean;
  message: string;
  email?: string;
}): FormState {
  return {
    status: result.ok ? "success" : "error",
    message: result.message,
    email: result.email ?? "",
  };
}

export default function RegisterForm() {
  const [registerState, registerFormAction, registerPending] = useActionState(
    async (_previousState: FormState, formData: FormData) =>
      stateFromActionResult(await registerAccountAction(formData)),
    initialState,
  );
  const [resendState, resendFormAction, resendPending] = useActionState(
    async (_previousState: FormState, formData: FormData) =>
      stateFromActionResult(await resendVerificationAction(formData)),
    initialState,
  );

  if (registerState.status === "success") {
    return (
      <div className="mt-8 space-y-8">
        <p aria-live="polite" className="account-feedback account-feedback-success font-semibold">
          {registerState.message}
        </p>

        <form action={resendFormAction} className="space-y-5">
          <div>
            <label className="block text-sm font-semibold text-ink" htmlFor="resend-email">
              Email
            </label>
            <input
              autoComplete="email"
              className="account-input mt-2 block w-full"
              defaultValue={resendState.email || registerState.email}
              id="resend-email"
              name="email"
              required
              type="email"
            />
          </div>
          {resendState.message ? (
            <p
              aria-live="polite"
              className={`account-feedback ${
                resendState.status === "error"
                  ? "account-feedback-error"
                  : resendState.status === "success"
                    ? "account-feedback-success"
                    : "account-feedback-neutral"
              } font-semibold`}
            >
              {resendState.message}
            </p>
          ) : null}
          <button
            className="argus-primary-action account-primary-action disabled:cursor-not-allowed disabled:opacity-60"
            disabled={resendPending}
            type="submit"
          >
            Resend verification email
          </button>
        </form>
      </div>
    );
  }

  return (
    <form action={registerFormAction} className="mt-8 space-y-5">
      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="register-email">
          Email
        </label>
        <input
          autoComplete="email"
          className="account-input mt-2 block w-full"
          id="register-email"
          name="email"
          required
          type="email"
        />
      </div>

      {registerState.message ? (
        <p
          aria-live="polite"
          className={`account-feedback ${
            registerState.status === "error" ? "account-feedback-error" : "account-feedback-neutral"
          } font-semibold`}
        >
          {registerState.message}
        </p>
      ) : null}
      <button
        className="argus-primary-action account-primary-action disabled:cursor-not-allowed disabled:opacity-60"
        disabled={registerPending}
        type="submit"
      >
        Create account
      </button>
    </form>
  );
}
