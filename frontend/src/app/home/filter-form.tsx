"use client";

import { useState } from "react";
import Link from "next/link";
import { useRouter } from "next/navigation";

import type { Category, FinancialAccount, MerchantTag } from "@/lib/server/backend-client";
import { accountFilterLabel } from "@/lib/account-label";
import { sortByDisplayName } from "@/lib/display-order";
import { canonicalAccountIds, MAX_ACCOUNT_FILTERS, reportingHref } from "@/lib/reporting-state";
import type { ReportingState } from "@/lib/reporting-state";

type FilterFormProps = {
  state: ReportingState;
  accounts: FinancialAccount[];
  categories: Category[];
  tags: MerchantTag[];
};

/**
 * Explicit filter form. Empty selects and unchecked account choices are omitted
 * before navigation, so the strict URL parser still rejects malformed/repeated
 * parameters while an ordinary "All" choice means absence rather than an empty
 * string.
 */
export default function FilterForm({ state, accounts, categories, tags }: FilterFormProps) {
  const router = useRouter();
  const [selectedAccounts, setSelectedAccounts] = useState<string[]>(() =>
    canonicalAccountIds(state.accounts),
  );
  const [category, setCategory] = useState(state.category ?? "");
  const [merchantTag, setMerchantTag] = useState(state.merchantTag ?? "");
  const [direction, setDirection] = useState(state.direction ?? "");

  function toggleAccount(id: string, checked: boolean) {
    setSelectedAccounts((current) =>
      canonicalAccountIds(checked ? [...current, id] : current.filter((item) => item !== id)),
    );
  }

  return (
    <form
      className="finance-unboxed"
      onSubmit={(event) => {
        event.preventDefault();
        const nextAccounts = canonicalAccountIds(selectedAccounts);
        const next: ReportingState = {
          ...state,
          accounts: nextAccounts.length > 0 ? nextAccounts : undefined,
          category: category || undefined,
          merchantTag: merchantTag || undefined,
          direction: direction ? (direction as ReportingState["direction"]) : undefined,
          transactionsPage: undefined,
          tagInPage: undefined,
          tagOutPage: undefined,
          coveragePage: undefined,
          comparisonCoveragePage: undefined,
          categoryChangesPage: undefined,
        };
        router.push(reportingHref(next));
      }}
    >
      <fieldset className="min-w-0">
        <legend className="text-sm font-semibold text-ink">Account</legend>
        <div className="mt-1 max-h-44 overflow-y-auto rounded-xl border border-line bg-page p-2.5">
          {accounts.length === 0 ? (
            <p className="px-1 py-1 text-xs text-muted">No accounts are available.</p>
          ) : (
            <div className="grid gap-x-4 gap-y-2 sm:grid-cols-2 lg:grid-cols-3 2xl:grid-cols-4">
              {accounts.map((item) => {
                const checked = selectedAccounts.includes(item.id);
                const disabled = !checked && selectedAccounts.length >= MAX_ACCOUNT_FILTERS;
                return (
                  <label
                    className="flex min-h-8 cursor-pointer items-center gap-2 text-sm font-medium text-ink"
                    key={item.id}
                  >
                    <input
                      checked={checked}
                      disabled={disabled}
                      onChange={(event) => toggleAccount(item.id, event.target.checked)}
                      type="checkbox"
                      value={item.id}
                    />
                    <span>
                      {accountFilterLabel(item)}
                      {item.is_archived ? " (archived)" : ""}
                    </span>
                  </label>
                );
              })}
            </div>
          )}
        </div>
        <p className="mt-1 text-xs text-muted">Leave all unchecked to include every account.</p>
        {selectedAccounts.length >= MAX_ACCOUNT_FILTERS ? (
          <p aria-live="polite" className="mt-1 text-xs text-muted">
            Up to {MAX_ACCOUNT_FILTERS} accounts can be selected.
          </p>
        ) : null}
      </fieldset>
      <div className="mt-3 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        <label className="text-sm font-semibold text-ink">
          Category
          <select
            className="mt-1 min-h-10 w-full rounded-xl border border-line bg-page px-3 text-sm text-ink"
            onChange={(event) => setCategory(event.target.value)}
            value={category}
          >
            <option value="">All categories</option>
            {sortByDisplayName(categories).map((item) => (
              <option key={item.id} value={item.id}>
                {item.display_name}
                {item.is_archived ? " (archived)" : ""}
              </option>
            ))}
          </select>
        </label>
        <label className="text-sm font-semibold text-ink">
          Merchant tag
          <select
            className="mt-1 min-h-10 w-full rounded-xl border border-line bg-page px-3 text-sm text-ink"
            onChange={(event) => setMerchantTag(event.target.value)}
            value={merchantTag}
          >
            <option value="">All tags</option>
            <option value="untagged">Untagged</option>
            {sortByDisplayName(tags).map((item) => (
              <option key={item.id} value={item.id}>
                {item.display_name}
                {item.is_archived ? " (archived)" : ""}
              </option>
            ))}
          </select>
        </label>
        <label className="text-sm font-semibold text-ink">
          Direction
          <select
            className="mt-1 min-h-10 w-full rounded-xl border border-line bg-page px-3 text-sm text-ink"
            onChange={(event) => setDirection(event.target.value)}
            value={direction}
          >
            <option value="">In and out</option>
            <option value="in">Money in</option>
            <option value="out">Money out</option>
            <option value="zero">Zero-value</option>
          </select>
        </label>
      </div>
      <div className="mt-3 flex flex-wrap items-center gap-2">
        <button
          className="min-h-10 rounded-full bg-ink px-4 text-sm font-bold text-page"
          type="submit"
        >
          Apply filters
        </button>
        <Link
          className="text-sm font-semibold text-accent-text underline underline-offset-4"
          href="/home"
        >
          Reset
        </Link>
        {state.accounts?.length || state.category || state.merchantTag || state.direction ? (
          <span className="ml-auto text-xs text-muted">
            Active filters stay visible as chips below on every Overview tab.
          </span>
        ) : null}
      </div>
    </form>
  );
}
