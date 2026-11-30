"use client";

import { useEffect, useRef } from "react";

import { endSessionAction } from "@/lib/server/account-actions";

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
    void Promise.resolve(endSessionAction(formData)).catch(() => undefined);
  }, [returnTo]);

  return (
    <p
      aria-live="polite"
      className="rounded-2xl bg-warning-soft px-5 py-4 text-base leading-7 font-semibold text-warning-ink"
    >
      Your session has expired. Please sign in again.
    </p>
  );
}
