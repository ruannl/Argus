"use client";

import { Fragment, useState } from "react";

import type { FinancialAccount } from "@/lib/server/backend-client";
import {
  archiveAccountAction,
  createAccountAction,
  renameAccountAction,
  restoreAccountAction,
  updateAccountInstitutionAction,
} from "@/lib/server/finance-actions";
import type { FinanceActionResult } from "@/lib/server/finance-actions";

import FormResult from "./form-result";
import {
  BUTTON_CLASS,
  COMPACT_BUTTON_CLASS,
  COMPACT_ROW_CLASS,
  COMPACT_TABLE_CLASS,
  COMPACT_TD_CLASS,
  COMPACT_TH_CLASS,
  EDITOR_ROW_CLASS,
  EMPTY_STATE_CLASS,
  FIELD_CLASS,
  FILTER_LABEL_CLASS,
  LABEL_CLASS,
  PRIMARY_BUTTON_CLASS,
  STATUS_TD_CLASS,
  STATUS_TH_CLASS,
  TABLE_WRAPPER_CLASS,
} from "./settings-ui";
import { SettingsTablePager, useTablePage } from "./settings-table";
import StatusIcon from "./status-icon";

function TransactionCount({ count }: { count: number }) {
  return (
    <span className="tabular-nums">
      {count} {count === 1 ? "transaction" : "transactions"}
    </span>
  );
}

function AccountRow({ account }: { account: FinancialAccount }) {
  const [editing, setEditing] = useState(false);
  const [result, setResult] = useState<FinanceActionResult | null>(null);
  const nameId = `account-name-${account.id}`;
  const institutionId = `account-institution-${account.id}`;
  const editorId = `account-editor-${account.id}`;

  return (
    <Fragment>
      <tr className={COMPACT_ROW_CLASS}>
        <td data-label="Status" className={STATUS_TD_CLASS}>
          <StatusIcon active={!account.is_archived} />
        </td>
        <td data-label="Account" className={COMPACT_TD_CLASS}>
          <p className="text-xs font-semibold text-ink">{account.display_name}</p>
          <p className="mt-0.5 text-[10px] text-muted">ZAR</p>
        </td>
        <td data-label="Institution" className={`${COMPACT_TD_CLASS} text-xs text-muted`}>
          {account.institution ?? "—"}
        </td>
        <td data-label="Transactions" className={`${COMPACT_TD_CLASS} text-xs text-muted`}>
          <TransactionCount count={account.transaction_count} />
        </td>
        <td data-label="Actions" className={COMPACT_TD_CLASS}>
          <div className="flex flex-wrap justify-end gap-1.5">
            <button
              aria-controls={editorId}
              aria-expanded={editing}
              aria-label={`${editing ? "Close" : "Edit"} ${account.display_name}`}
              className={COMPACT_BUTTON_CLASS}
              onClick={() => setEditing((current) => !current)}
              type="button"
            >
              {editing ? "Close" : "Edit"}
            </button>
            <form
              action={async (formData) => {
                setResult(
                  await (account.is_archived
                    ? restoreAccountAction(formData)
                    : archiveAccountAction(formData)),
                );
              }}
            >
              <input name="id" type="hidden" value={account.id} />
              <button
                aria-label={`${account.is_archived ? "Restore" : "Archive"} ${account.display_name}`}
                className={COMPACT_BUTTON_CLASS}
                type="submit"
              >
                {account.is_archived ? "Restore" : "Archive"}
              </button>
            </form>
          </div>
        </td>
      </tr>

      <tr className={EDITOR_ROW_CLASS} hidden={!editing} id={editorId}>
        <td className="px-2 py-2" colSpan={5}>
          <div className="grid gap-4 sm:grid-cols-2">
            <form
              action={async (formData) => {
                setResult(await renameAccountAction(formData));
              }}
            >
              <label className={LABEL_CLASS} htmlFor={nameId}>
                Rename {account.display_name}
              </label>
              <input
                className={FIELD_CLASS}
                defaultValue={account.display_name}
                id={nameId}
                name="display_name"
                required
              />
              <input name="id" type="hidden" value={account.id} />
              <button className={`${BUTTON_CLASS} mt-3`} type="submit">
                Save name
              </button>
            </form>

            <form
              action={async (formData) => {
                setResult(await updateAccountInstitutionAction(formData));
              }}
            >
              <label className={LABEL_CLASS} htmlFor={institutionId}>
                Institution for {account.display_name} (clear to remove)
              </label>
              <input
                className={FIELD_CLASS}
                defaultValue={account.institution ?? ""}
                id={institutionId}
                name="institution"
              />
              <input name="display_name" type="hidden" value={account.display_name} />
              <input name="id" type="hidden" value={account.id} />
              <button className={`${BUTTON_CLASS} mt-3`} type="submit">
                Save institution
              </button>
            </form>
          </div>

          <FormResult result={result} />
        </td>
      </tr>
    </Fragment>
  );
}

export default function AccountsSection({ accounts }: { accounts: FinancialAccount[] }) {
  const [createResult, setCreateResult] = useState<FinanceActionResult | null>(null);
  const [query, setQuery] = useState("");
  const [status, setStatus] = useState("all");
  const filtered = accounts.filter((account) => {
    const search = query.trim().toLowerCase();
    if (search && !account.display_name.toLowerCase().includes(search)) {
      return false;
    }
    if (status === "active" && account.is_archived) {
      return false;
    }
    if (status === "archived" && !account.is_archived) {
      return false;
    }
    return true;
  });
  const table = useTablePage(filtered);

  return (
    <section aria-labelledby="settings-accounts-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-accounts-title"
      >
        Accounts
      </h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">
        Bank and credit-card accounts you import statements from. Every account uses the fixed ZAR
        workspace currency. Accounts are archived, never deleted.
      </p>

      <form
        action={async (formData) => {
          setCreateResult(await createAccountAction(formData));
        }}
        className="finance-unboxed mt-5 flex flex-wrap items-end gap-3"
      >
        <div className="min-w-[12rem] flex-1">
          <label className={LABEL_CLASS} htmlFor="new-account-name">
            Account name
          </label>
          <input
            className={FIELD_CLASS}
            id="new-account-name"
            name="display_name"
            placeholder="e.g. Cheque account"
            required
          />
        </div>
        <div className="min-w-[12rem] flex-1">
          <label className={LABEL_CLASS} htmlFor="new-account-institution">
            Institution (optional)
          </label>
          <input
            className={FIELD_CLASS}
            id="new-account-institution"
            name="institution"
            placeholder="e.g. FNB"
          />
        </div>
        <button className={PRIMARY_BUTTON_CLASS} type="submit">
          Add ZAR account
        </button>
      </form>
      <FormResult result={createResult} />

      {accounts.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>
          No financial accounts yet. Add your first ZAR account above.
        </p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[12rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="accounts-search">
                Search accounts
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="accounts-search"
                onChange={(event) => {
                  setQuery(event.target.value);
                  table.resetPage();
                }}
                placeholder="Filter by account name"
                type="search"
                value={query}
              />
            </div>
            <div>
              <label className={FILTER_LABEL_CLASS} htmlFor="accounts-status-filter">
                Filter by status
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="accounts-status-filter"
                onChange={(event) => {
                  setStatus(event.target.value);
                  table.resetPage();
                }}
                value={status}
              >
                <option value="all">All statuses</option>
                <option value="active">Active</option>
                <option value="archived">Archived</option>
              </select>
            </div>
          </div>
          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Financial accounts"
              className={`${COMPACT_TABLE_CLASS} min-w-[44rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={STATUS_TH_CLASS} scope="col">
                    <span className="sr-only">Status</span>
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Account
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Institution
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Transactions
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {table.visible.map((account) => (
                  <AccountRow account={account} key={account.id} />
                ))}
              </tbody>
            </table>
            {table.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">No accounts match these filters.</p>
            ) : null}
          </div>
          <SettingsTablePager
            end={table.end}
            label="accounts"
            onPage={table.setPage}
            onPageSize={table.setPageSize}
            page={table.page}
            pageCount={table.pageCount}
            pageSize={table.pageSize}
            start={table.start}
            total={filtered.length}
          />
        </>
      )}
    </section>
  );
}
