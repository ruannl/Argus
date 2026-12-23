"use client";

import { useEffect, useRef } from "react";

import { endSessionAction } from "@/lib/server/account-actions";
import { announceSessionChange, SESSION_CHANGE_SIGNAL } from "@/lib/session-change-signal";

export default function ClearSession({ returnTo = null }: { returnTo?: string | null }) {
  const started = useRef(false);

  useEffect(() => {
    if (started.current) {
      return;
    }

    started.current = true;
    const formData = new FormData();
    if (returnTo) {
      formData.set("returnTo", returnTo);
    }
    announceSessionChange(SESSION_CHANGE_SIGNAL.invalidated);
    void Promise.resolve(endSessionAction(formData)).catch(() => undefined);
  }, [returnTo]);

  return (
    <p aria-live="polite" className="account-feedback account-feedback-warning font-semibold">
      Your session has expired. Please sign in again.
    </p>
  );
}
