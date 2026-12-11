"use client";

import { Fragment, useState } from "react";

import { sortByDisplayName } from "@/lib/display-order";
import {
  createAliasAction,
  deleteAliasAction,
  updateAliasAction,
} from "@/lib/server/alias-actions";
import type { AliasActionResult } from "@/lib/server/alias-actions";
import type { Category, MerchantAlias, MerchantTag } from "@/lib/server/backend-client";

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
  TABLE_WRAPPER_CLASS,
} from "./settings-ui";
import { SettingsTablePager, useTablePage } from "./settings-table";

const MAX_ALIASES = 100;

function AliasEditorFields({
  alias,
  categories,
  tags,
  disabled = false,
}: {
  alias?: MerchantAlias;
  categories: Category[];
  tags: MerchantTag[];
  disabled?: boolean;
}) {
  return (
    <div className="grid gap-4 sm:grid-cols-3">
      <div>
        <label className={LABEL_CLASS} htmlFor={`alias-name-${alias?.id ?? "new"}`}>
          Alias text
        </label>
        <input
          className={FIELD_CLASS}
          defaultValue={alias?.display_alias ?? ""}
          disabled={disabled}
          id={`alias-name-${alias?.id ?? "new"}`}
          name="display_alias"
          placeholder="e.g. apteek"
          required
        />
      </div>
      <div>
        <label className={LABEL_CLASS} htmlFor={`alias-tag-${alias?.id ?? "new"}`}>
          Suggests tag
        </label>
        <select
          className={FIELD_CLASS}
          defaultValue={alias?.merchant_tag_id ?? ""}
          disabled={disabled}
          id={`alias-tag-${alias?.id ?? "new"}`}
          name="merchant_tag_id"
          required
        >
          <option disabled value="">
            Choose a tag
          </option>
          {sortByDisplayName(tags)
            .filter((tag) => !tag.is_archived || tag.id === alias?.merchant_tag_id)
            .map((tag) => (
              <option key={tag.id} value={tag.id}>
                {tag.display_name}
                {tag.is_archived ? " (archived)" : ""}
              </option>
            ))}
        </select>
      </div>
      <div>
        <label className={LABEL_CLASS} htmlFor={`alias-category-${alias?.id ?? "new"}`}>
          Suggests category (optional)
        </label>
        <select
          className={FIELD_CLASS}
          defaultValue={alias?.category_id ?? ""}
          disabled={disabled}
          id={`alias-category-${alias?.id ?? "new"}`}
          name="category_id"
        >
          <option value="">No specific category</option>
          {sortByDisplayName(categories)
            .filter(
              (category) =>
                !category.is_system &&
                (!category.is_archived || category.id === alias?.category_id),
            )
            .map((category) => (
              <option key={category.id} value={category.id}>
                {category.display_name}
                {category.is_archived ? " (archived)" : ""}
              </option>
            ))}
        </select>
      </div>
    </div>
  );
}

function AliasRow({
  alias,
  categories,
  tags,
}: {
  alias: MerchantAlias;
  categories: Category[];
  tags: MerchantTag[];
}) {
  const [editing, setEditing] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [result, setResult] = useState<AliasActionResult | null>(null);
  const editorId = `alias-editor-${alias.id}`;

  return (
    <Fragment>
      <tr className={COMPACT_ROW_CLASS}>
        <td data-label="Alias" className={`${COMPACT_TD_CLASS} text-xs font-semibold text-ink`}>
          {alias.display_alias}
        </td>
        <td data-label="Suggests tag" className={`${COMPACT_TD_CLASS} text-xs`}>
          {alias.tag_display_name}
        </td>
        <td data-label="Suggests category" className={`${COMPACT_TD_CLASS} text-xs text-muted`}>
          {alias.category_display_name ?? "—"}
        </td>
        <td data-label="Actions" className={COMPACT_TD_CLASS}>
          <div className="flex flex-wrap justify-end gap-1.5">
            <button
              aria-controls={editorId}
              aria-expanded={editing}
              aria-label={`${editing ? "Close" : "Edit"} alias ${alias.display_alias}`}
              className={COMPACT_BUTTON_CLASS}
              onClick={() => setEditing((current) => !current)}
              type="button"
            >
              {editing ? "Close" : "Edit"}
            </button>
            {confirmingDelete ? (
              <div className="flex flex-wrap items-center gap-1.5">
                <button
                  className={COMPACT_BUTTON_CLASS}
                  onClick={() => setConfirmingDelete(false)}
                  type="button"
                >
                  Cancel
                </button>
                <form
                  action={async (formData) => {
                    setResult(await deleteAliasAction(formData));
                  }}
                >
                  <input name="id" type="hidden" value={alias.id} />
                  <button
                    aria-label={`Confirm delete alias ${alias.display_alias}`}
                    className="inline-flex items-center justify-center rounded-md border border-warning-line bg-warning-soft px-2 py-1 text-xs font-semibold text-warning-ink"
                    type="submit"
                  >
                    Confirm delete
                  </button>
                </form>
              </div>
            ) : (
              <button
                aria-label={`Delete alias ${alias.display_alias}`}
                className={COMPACT_BUTTON_CLASS}
                onClick={() => setConfirmingDelete(true)}
                type="button"
              >
                Delete
              </button>
            )}
          </div>
        </td>
      </tr>
      {result ? (
        <tr>
          <td className="px-2 pb-2" colSpan={4}>
            <FormResult result={result} />
          </td>
        </tr>
      ) : null}
      <tr className={EDITOR_ROW_CLASS} hidden={!editing} id={editorId}>
        <td className="px-2 py-2" colSpan={4}>
          <form
            action={async (formData) => {
              setResult(await updateAliasAction(formData));
            }}
          >
            <AliasEditorFields alias={alias} categories={categories} tags={tags} />
            <input name="id" type="hidden" value={alias.id} />
            <button className={`${BUTTON_CLASS} mt-4`} type="submit">
              Save alias
            </button>
          </form>
        </td>
      </tr>
    </Fragment>
  );
}

export default function AliasesSection({
  aliases,
  categories,
  tags,
}: {
  aliases: MerchantAlias[];
  categories: Category[];
  tags: MerchantTag[];
}) {
  const [createResult, setCreateResult] = useState<AliasActionResult | null>(null);
  const [query, setQuery] = useState("");
  const atAliasLimit = aliases.length >= MAX_ALIASES;
  const ordered = [...aliases].sort((left, right) =>
    left.display_alias.localeCompare(right.display_alias, "en", { sensitivity: "base" }),
  );
  const filtered = ordered.filter((alias) => {
    const search = query.trim().toLowerCase();
    if (!search) {
      return true;
    }
    return [alias.display_alias, alias.tag_display_name, alias.category_display_name ?? ""].some(
      (value) => value.toLowerCase().includes(search),
    );
  });
  const table = useTablePage(filtered);

  return (
    <section aria-labelledby="settings-aliases-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-aliases-title"
      >
        Aliases
      </h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">
        Map a bank description to a tag and an optional category. Suggestions use your own aliases
        first, then what you previously chose for the same merchant, then matching name tokens. If
        an alias points to an archived tag or category, choose an active replacement before saving.
      </p>

      <form
        action={async (formData) => {
          setCreateResult(await createAliasAction(formData));
        }}
        className="finance-unboxed mt-5"
      >
        <AliasEditorFields categories={categories} disabled={atAliasLimit} tags={tags} />
        <button
          className={`${PRIMARY_BUTTON_CLASS} mt-4 disabled:opacity-60`}
          disabled={atAliasLimit}
          type="submit"
        >
          Add alias
        </button>
        {atAliasLimit ? (
          <p className="mt-3 text-sm font-semibold text-warning-ink" role="status">
            You have reached the {MAX_ALIASES}-alias limit. Delete an alias before adding another.
          </p>
        ) : null}
      </form>
      <FormResult result={createResult} />

      {ordered.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No aliases yet. Add one above.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[14rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="aliases-search">
                Search aliases
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="aliases-search"
                onChange={(event) => {
                  setQuery(event.target.value);
                  table.resetPage();
                }}
                placeholder="Filter by alias, tag or category"
                type="search"
                value={query}
              />
            </div>
          </div>
          <div className={TABLE_WRAPPER_CLASS}>
            <table
              role="table"
              aria-label="Merchant aliases"
              className={`${COMPACT_TABLE_CLASS} min-w-[46rem]`}
            >
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Alias
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Suggests tag
                  </th>
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Suggests category
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {table.visible.map((alias) => (
                  <AliasRow alias={alias} categories={categories} key={alias.id} tags={tags} />
                ))}
              </tbody>
            </table>
            {table.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">No aliases match these filters.</p>
            ) : null}
          </div>
          <SettingsTablePager
            end={table.end}
            label="aliases"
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
