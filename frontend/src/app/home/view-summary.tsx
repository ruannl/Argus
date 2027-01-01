"use client";

import { useState } from "react";

import type { ReportingView } from "@/lib/reporting-state";

import { OVERVIEW_VIEW_SUMMARIES } from "./view-summaries";

export default function ViewSummary({
  view,
  dismissed,
  cookieName,
}: {
  view: ReportingView;
  dismissed: boolean;
  cookieName?: string;
}) {
  const [visible, setVisible] = useState(!dismissed);
  if (!visible) {
    return null;
  }

  const { label, summary } = OVERVIEW_VIEW_SUMMARIES[view];

  function dismiss() {
    setVisible(false);
    if (!cookieName) {
      return;
    }

    try {
      const secure = window.location.protocol === "https:" ? "; Secure" : "";
      document.cookie = `${cookieName}=1; Path=/home; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
      // Restricted storage must not prevent dismissing the summary for this page.
    }
  }

  return (
    <section
      aria-label={`${label} tab summary`}
      className="mt-3 flex flex-wrap items-start justify-between gap-3 rounded-xl border border-line bg-surface px-4 py-3"
    >
      <p className="max-w-3xl text-sm leading-6 text-muted">{summary}</p>
      <button
        aria-label={`Dismiss ${label} summary`}
        className="shrink-0 rounded-full border border-line px-3 py-1.5 text-xs font-semibold text-ink transition hover:bg-elevated"
        onClick={dismiss}
        type="button"
      >
        Dismiss
      </button>
    </section>
  );
}
