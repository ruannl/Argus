"use client";

import { useEffect, useState } from "react";

import {
  isTransactionHealth,
  transactionHealthPercentage,
  transactionHealthTone,
  type TransactionHealth,
} from "@/lib/transaction-health";

type IndicatorProps = {
  health: TransactionHealth | null;
};

type FetchState =
  { state: "loading" } | { state: "ready"; health: TransactionHealth } | { state: "unavailable" };

function plural(count: number, singular: string, pluralForm: string): string {
  return count === 1 ? singular : pluralForm;
}

function healthLabel(health: TransactionHealth, percentage: number | null): string {
  if (percentage === null) {
    return "Transaction health: no visible transactions in scope.";
  }
  if (health.attention === 0) {
    return `Transaction health: ${percentage}% complete. All ${health.total} visible ${plural(health.total, "transaction has", "transactions have")} a confirmed, categorised assignment.`;
  }
  const overlap =
    health.unconfirmed > 0 && health.uncategorised > 0
      ? " Some transactions may appear in both figures."
      : "";
  return `Transaction health: ${percentage}% complete. ${health.attention} of ${health.total} visible ${plural(health.total, "transaction needs", "transactions need")} attention. ${health.unconfirmed} unconfirmed ${plural(health.unconfirmed, "category assignment", "category assignments")}; ${health.uncategorised} uncategorised ${plural(health.uncategorised, "transaction", "transactions")}.${overlap}`;
}

function HealthIcon() {
  return (
    <svg
      aria-hidden="true"
      className="finance-health-icon"
      fill="none"
      focusable="false"
      stroke="currentColor"
      strokeLinecap="round"
      strokeLinejoin="round"
      strokeWidth="1.8"
      viewBox="0 0 24 24"
    >
      <path d="M3 12h4l2.5-6 5 12 2.5-6h4" />
    </svg>
  );
}

export function TransactionHealthIndicator({ health }: IndicatorProps) {
  if (health === null) {
    return null;
  }

  const tone = transactionHealthTone(health);
  const percentage = transactionHealthPercentage(health);
  const label = healthLabel(health, percentage);
  const value = percentage === null ? "—" : `${percentage}%`;

  return (
    <span
      aria-label={label}
      className="finance-health-indicator"
      data-tone={tone}
      role="img"
      title={label}
    >
      <HealthIcon />
      <span aria-hidden="true" className="finance-health-ratio">
        {value}
      </span>
    </span>
  );
}

function HealthPlaceholder() {
  return (
    <span
      aria-hidden="true"
      className="finance-health-indicator finance-health-placeholder"
      data-tone="unavailable"
    >
      <HealthIcon />
      <span className="finance-health-ratio">100%</span>
    </span>
  );
}

export default function WorkspaceTransactionHealth({
  health,
}: {
  health?: TransactionHealth | null;
}) {
  const [fetched, setFetched] = useState<FetchState>({ state: "loading" });

  useEffect(() => {
    if (health !== undefined) {
      return;
    }
    const controller = new AbortController();
    let active = true;
    void fetch("/api/transactions/health", {
      cache: "no-store",
      credentials: "same-origin",
      headers: { Accept: "application/json" },
      signal: controller.signal,
    })
      .then(async (response) => {
        if (!response.ok) {
          throw new Error("Transaction health request failed.");
        }
        const body: unknown = await response.json();
        if (!active) {
          return;
        }
        setFetched(
          isTransactionHealth(body) ? { state: "ready", health: body } : { state: "unavailable" },
        );
      })
      .catch(() => {
        if (active) {
          setFetched({ state: "unavailable" });
        }
      });
    return () => {
      active = false;
      controller.abort();
    };
  }, [health]);

  if (health === null) {
    return <HealthPlaceholder />;
  }
  if (health !== undefined) {
    return <TransactionHealthIndicator health={health} />;
  }
  if (fetched.state === "ready") {
    return <TransactionHealthIndicator health={fetched.health} />;
  }
  return <HealthPlaceholder />;
}
