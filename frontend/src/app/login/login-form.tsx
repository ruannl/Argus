"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useActionState, useEffect } from "react";

import { loginAction } from "@/lib/server/account-actions";
import { announceSessionChange, SESSION_CHANGE_SIGNAL } from "@/lib/session-change-signal";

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

export default function LoginForm({ returnTo = null }: { returnTo?: string | null }) {
  const router = useRouter();
  const [state, formAction, pending] = useActionState(
    async (_previousState: FormState, formData: FormData) => {
      const result = await loginAction(formData);
      if (result.ok) announceSessionChange(SESSION_CHANGE_SIGNAL.established);

      return {
        status: result.ok ? ("success" as const) : ("error" as const),
        message: result.message,
        email: result.email ?? "",
      };
    },
    initialState,
  );

  useEffect(() => {
    if (state.status === "success") {
      router.replace(returnTo ?? "/home");
    }
  }, [router, returnTo, state.status]);

  return (
    <form action={formAction} className="mt-8 space-y-5">
      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="login-email">
          Email
        </label>
        <input
          autoComplete="email"
          className="account-input mt-2 block w-full"
          defaultValue={state.email}
          id="login-email"
          name="email"
          required
          type="email"
        />
      </div>

      <div>
        <label className="block text-sm font-semibold text-ink" htmlFor="login-password">
          Password
        </label>
        <input
          autoComplete="current-password"
          className="account-input mt-2 block w-full"
          id="login-password"
          name="password"
          required
          type="password"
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
        Sign in
      </button>
      <p className="text-center text-sm leading-6 text-muted">
        <Link
          className="font-semibold text-ink underline underline-offset-4"
          href="/forgot-password"
        >
          Forgot password?
        </Link>
      </p>
      <p className="text-center text-sm leading-6 text-muted">
        Need an account?{" "}
        <Link className="font-semibold text-ink underline underline-offset-4" href="/register">
          Create an account
        </Link>
      </p>
    </form>
  );
}
