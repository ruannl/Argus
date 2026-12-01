"use client";

import { useSyncExternalStore } from "react";

import type { FinanceActionResult } from "@/lib/server/finance-actions";

import FormResult from "./form-result";

type Notice = {
  customerId: string;
  result: FinanceActionResult;
};

/**
 * A transient, in-memory notice for a category mutation. The category table can
 * re-render or lose the mutated row while the server action revalidates; this
 * store survives the React remount, is scoped to the authenticated customer and
 * is never written to a URL, local storage or session storage.
 */
let current: Notice | null = null;

const listeners = new Set<() => void>();

function emit() {
  for (const listener of listeners) {
    listener();
  }
}

export function publishCategoryMutationNotice(customerId: string, result: FinanceActionResult) {
  current = { customerId, result };
  emit();
}

export function clearCategoryMutationNotice() {
  if (current) {
    current = null;
    emit();
  }
}

export default function CategoryMutationNotice({ customerId }: { customerId: string }) {
  const result = useSyncExternalStore(
    (listener) => {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    () => (current?.customerId === customerId ? current.result : null),
    () => null,
  );

  return <FormResult result={result} />;
}
