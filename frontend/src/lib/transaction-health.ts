export type TransactionHealth = {
  total: number;
  attention: number;
  unconfirmed: number;
  uncategorised: number;
};

export type TransactionHealthTone = "healthy" | "attention" | "empty" | "unavailable";

function isNonNegativeInteger(value: unknown): value is number {
  return typeof value === "number" && Number.isInteger(value) && value >= 0;
}

export function isTransactionHealth(value: unknown): value is TransactionHealth {
  if (typeof value !== "object" || value === null || Array.isArray(value)) {
    return false;
  }
  const health = value as Record<string, unknown>;
  return (
    isNonNegativeInteger(health.total) &&
    isNonNegativeInteger(health.attention) &&
    isNonNegativeInteger(health.unconfirmed) &&
    isNonNegativeInteger(health.uncategorised) &&
    health.attention <= health.total &&
    health.unconfirmed <= health.total &&
    health.uncategorised <= health.total
  );
}

export function transactionHealthTone(health: TransactionHealth | null): TransactionHealthTone {
  if (health === null) {
    return "unavailable";
  }
  if (health.total === 0) {
    return "empty";
  }
  return health.attention > 0 ? "attention" : "healthy";
}

export function transactionHealthPercentage(health: TransactionHealth): number | null {
  if (health.total === 0) {
    return null;
  }
  return Math.round(((health.total - health.attention) * 100) / health.total);
}
