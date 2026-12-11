"use client";

import { Fragment, useState } from "react";

import type { MerchantTag } from "@/lib/server/backend-client";
import {
  archiveMerchantTagAction,
  createMerchantTagAction,
  deleteMerchantTagAction,
  restoreMerchantTagAction,
  updateMerchantTagAction,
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

function MerchantTagRow({ tag }: { tag: MerchantTag }) {
  const [editing, setEditing] = useState(false);
  const [result, setResult] = useState<FinanceActionResult | null>(null);
  const nameId = `merchant-tag-name-${tag.id}`;
  const editorId = `merchant-tag-editor-${tag.id}`;

  return (
    <Fragment>
      <tr className={COMPACT_ROW_CLASS}>
        <td data-label="Status" className={STATUS_TD_CLASS}>
          <StatusIcon active={!tag.is_archived} />
        </td>
        <td data-label="Tag" className={COMPACT_TD_CLASS}>
          <p className="text-xs font-semibold text-ink">{tag.display_name}</p>
        </td>
        <td
          data-label="Transactions"
          className={`${COMPACT_TD_CLASS} text-xs text-muted tabular-nums`}
        >
          {tag.transaction_count} {tag.transaction_count === 1 ? "transaction" : "transactions"}{" "}
          assigned
        </td>
        <td data-label="Actions" className={COMPACT_TD_CLASS}>
          <div className="flex flex-wrap justify-end gap-1.5">
            <button
              aria-controls={editorId}
              aria-expanded={editing}
              aria-label={`${editing ? "Close" : "Edit"} ${tag.display_name}`}
              className={COMPACT_BUTTON_CLASS}
              onClick={() => setEditing((current) => !current)}
              type="button"
            >
              {editing ? "Close" : "Edit"}
            </button>
            <form
              action={async (formData) => {
                setResult(
                  await (tag.is_archived
                    ? restoreMerchantTagAction(formData)
                    : archiveMerchantTagAction(formData)),
                );
              }}
            >
              <input name="id" type="hidden" value={tag.id} />
              <button
                aria-label={`${tag.is_archived ? "Restore" : "Archive"} ${tag.display_name}`}
                className={COMPACT_BUTTON_CLASS}
                type="submit"
              >
                {tag.is_archived ? "Restore" : "Archive"}
              </button>
            </form>
          </div>
        </td>
      </tr>

      <tr className={EDITOR_ROW_CLASS} hidden={!editing} id={editorId}>
        <td className="px-2 py-2" colSpan={4}>
          <form
            action={async (formData) => {
              setResult(await updateMerchantTagAction(formData));
            }}
            className="max-w-md"
          >
            <label className={LABEL_CLASS} htmlFor={nameId}>
              Rename {tag.display_name}
            </label>
            <input
              className={FIELD_CLASS}
              defaultValue={tag.display_name}
              id={nameId}
              name="display_name"
              required
            />
            <input name="id" type="hidden" value={tag.id} />
            <button className={`${BUTTON_CLASS} mt-3`} type="submit">
              Save tag
            </button>
          </form>

          <details className="mt-4 max-w-md rounded-2xl border border-warning-line bg-warning-soft p-4">
            <summary className="cursor-pointer text-sm font-bold text-warning-ink">
              Delete tag
            </summary>
            <p className="mt-3 text-sm leading-6 text-warning-ink">
              Deleting this tag removes it from {tag.transaction_count}{" "}
              {tag.transaction_count === 1 ? "transaction" : "transactions"}. The transactions
              themselves are kept. Any suggestion aliases that use this tag are also deleted.
            </p>
            <form
              action={async (formData) => {
                setResult(await deleteMerchantTagAction(formData));
              }}
              className="mt-3"
            >
              <input name="id" type="hidden" value={tag.id} />
              <button className={BUTTON_CLASS} type="submit">
                Confirm delete tag
              </button>
            </form>
          </details>

          <FormResult result={result} />
        </td>
      </tr>
    </Fragment>
  );
}

export default function MerchantTagsSection({ tags }: { tags: MerchantTag[] }) {
  const [createResult, setCreateResult] = useState<FinanceActionResult | null>(null);
  const [query, setQuery] = useState("");
  const [status, setStatus] = useState("all");
  const filtered = tags.filter((tag) => {
    const search = query.trim().toLowerCase();
    if (search && !tag.display_name.toLowerCase().includes(search)) {
      return false;
    }
    if (status === "active" && tag.is_archived) {
      return false;
    }
    if (status === "archived" && !tag.is_archived) {
      return false;
    }
    return true;
  });
  const table = useTablePage(filtered);

  return (
    <section aria-labelledby="settings-merchant-tags-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-merchant-tags-title"
      >
        Tags
      </h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">
        Tags label the shops, services, or people you transact with. Tag names are unique regardless
        of case or surrounding whitespace.
      </p>

      <form
        action={async (formData) => {
          setCreateResult(await createMerchantTagAction(formData));
        }}
        className="finance-unboxed mt-5 flex flex-wrap items-end gap-3"
      >
        <div className="min-w-[12rem] flex-1">
          <label className={LABEL_CLASS} htmlFor="new-merchant-tag-name">
            Tag name
          </label>
          <input
            className={FIELD_CLASS}
            id="new-merchant-tag-name"
            name="display_name"
            placeholder="e.g. Woolworths"
            required
          />
        </div>
        <button className={PRIMARY_BUTTON_CLASS} type="submit">
          Add tag
        </button>
      </form>
      <FormResult result={createResult} />

      {tags.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No tags yet. Add your first tag above.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[12rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="tags-search">
                Search tags
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="tags-search"
                onChange={(event) => {
                  setQuery(event.target.value);
                  table.resetPage();
                }}
                placeholder="Filter by tag name"
                type="search"
                value={query}
              />
            </div>
            <div>
              <label className={FILTER_LABEL_CLASS} htmlFor="tags-status-filter">
                Filter by status
              </label>
              <select
                className="mt-1 block rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="tags-status-filter"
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
              aria-label="Merchant tags"
              className={`${COMPACT_TABLE_CLASS} min-w-[38rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={STATUS_TH_CLASS} scope="col">
                    <span className="sr-only">Status</span>
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Tag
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
                {table.visible.map((tag) => (
                  <MerchantTagRow key={tag.id} tag={tag} />
                ))}
              </tbody>
            </table>
            {table.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">No tags match these filters.</p>
            ) : null}
          </div>
          <SettingsTablePager
            end={table.end}
            label="tags"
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
