"use client";

import { Fragment, useState } from "react";

import {
  createSuggestionExclusionAction,
  deleteSuggestionExclusionAction,
  updateSuggestionExclusionAction,
} from "@/lib/server/suggestion-exclusion-actions";
import { PRODUCT_NAME } from "@/lib/brand";
import type { SuggestionExclusionActionResult } from "@/lib/server/suggestion-exclusion-actions";
import type { SuggestionExclusion } from "@/lib/server/backend-client";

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

const MAX_EXCLUSIONS = 100;

function ExclusionRow({ exclusion }: { exclusion: SuggestionExclusion }) {
  const [editing, setEditing] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [result, setResult] = useState<SuggestionExclusionActionResult | null>(null);
  const editorId = `exclusion-editor-${exclusion.id}`;

  return (
    <Fragment>
      <tr className={COMPACT_ROW_CLASS}>
        <td data-label="Keyword" className={`${COMPACT_TD_CLASS} text-xs font-semibold text-ink`}>
          {exclusion.keyword}
        </td>
        <td data-label="Actions" className={COMPACT_TD_CLASS}>
          <div className="flex flex-wrap justify-end gap-1.5">
            <button
              aria-controls={editorId}
              aria-expanded={editing}
              aria-label={`${editing ? "Close" : "Edit"} ignored keyword ${exclusion.keyword}`}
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
                    setResult(await deleteSuggestionExclusionAction(formData));
                  }}
                >
                  <input name="id" type="hidden" value={exclusion.id} />
                  <button
                    aria-label={`Confirm delete ignored keyword ${exclusion.keyword}`}
                    className="inline-flex items-center justify-center rounded-md border border-warning-line bg-warning-soft px-2 py-1 text-xs font-semibold text-warning-ink"
                    type="submit"
                  >
                    Confirm delete
                  </button>
                </form>
              </div>
            ) : (
              <button
                aria-label={`Delete ignored keyword ${exclusion.keyword}`}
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
          <td className="px-2 pb-2" colSpan={2}>
            <FormResult result={result} />
          </td>
        </tr>
      ) : null}
      <tr className={EDITOR_ROW_CLASS} hidden={!editing} id={editorId}>
        <td className="px-2 py-2" colSpan={2}>
          <form
            action={async (formData) => {
              setResult(await updateSuggestionExclusionAction(formData));
            }}
          >
            <label className={LABEL_CLASS} htmlFor={`exclusion-keyword-${exclusion.id}`}>
              Keyword
            </label>
            <input
              className={FIELD_CLASS}
              defaultValue={exclusion.keyword}
              id={`exclusion-keyword-${exclusion.id}`}
              name="keyword"
              required
            />
            <input name="id" type="hidden" value={exclusion.id} />
            <button className={`${BUTTON_CLASS} mt-4`} type="submit">
              Save keyword
            </button>
          </form>
        </td>
      </tr>
    </Fragment>
  );
}

export default function SuggestionExclusionsSection({
  exclusions,
  builtInKeywords,
}: {
  exclusions: SuggestionExclusion[];
  builtInKeywords: string[];
}) {
  const [createResult, setCreateResult] = useState<SuggestionExclusionActionResult | null>(null);
  const [query, setQuery] = useState("");
  const atLimit = exclusions.length >= MAX_EXCLUSIONS;
  const ordered = [...exclusions].sort((left, right) =>
    left.keyword.localeCompare(right.keyword, "en", { sensitivity: "base" }),
  );
  const filtered = ordered.filter((exclusion) => {
    const search = query.trim().toLowerCase();
    return !search || exclusion.keyword.toLowerCase().includes(search);
  });
  const table = useTablePage(filtered);

  return (
    <section aria-labelledby="settings-ignored-keywords-title">
      <h2
        className="text-2xl leading-tight font-semibold tracking-[-0.03em] text-ink sm:text-3xl"
        id="settings-ignored-keywords-title"
      >
        Ignored keywords
      </h2>
      <p className="mt-3 max-w-2xl text-base leading-7 text-muted">
        Words that are left out when {PRODUCT_NAME} builds merchant keys for suggestions. Bank
        statements often include prefixes, reference labels or fee descriptions that are not part of
        the merchant name. Ignoring a word here does not change stored transaction descriptions,
        does not affect aliases and does not change transaction search. Common banking words such as
        payment, pos, card or debit are already ignored.
      </p>

      {builtInKeywords.length > 0 ? (
        <details className="mt-4 rounded-xl border border-line bg-surface px-4 py-3">
          <summary className="cursor-pointer text-sm font-semibold text-ink">
            Words ignored automatically ({builtInKeywords.length})
          </summary>
          <p className="mt-2 text-sm leading-6 text-muted">
            These common banking words are already left out of merchant keys. You do not need to add
            them here, and an entry containing only these words is refused.
          </p>
          <ul aria-label="Built-in ignored words" className="mt-2 flex flex-wrap gap-1.5">
            {builtInKeywords.map((word) => (
              <li
                className="rounded-full border border-line bg-page px-2 py-0.5 text-xs font-medium text-muted"
                key={word}
              >
                {word}
              </li>
            ))}
          </ul>
        </details>
      ) : null}

      <form
        action={async (formData) => {
          setCreateResult(await createSuggestionExclusionAction(formData));
        }}
        className="finance-unboxed mt-5"
      >
        <div className="max-w-md">
          <label className={LABEL_CLASS} htmlFor="exclusion-keyword-new">
            Keyword to ignore
          </label>
          <input
            className={FIELD_CLASS}
            disabled={atLimit}
            id="exclusion-keyword-new"
            name="keyword"
            placeholder="e.g. magtape"
            required
          />
        </div>
        <button
          className={`${PRIMARY_BUTTON_CLASS} mt-4 disabled:opacity-60`}
          disabled={atLimit}
          type="submit"
        >
          Add keyword
        </button>
        {atLimit ? (
          <p className="mt-3 text-sm font-semibold text-warning-ink" role="status">
            You have reached the {MAX_EXCLUSIONS}-keyword limit. Delete a keyword before adding
            another.
          </p>
        ) : null}
      </form>
      <FormResult result={createResult} />

      {ordered.length === 0 ? (
        <p className={EMPTY_STATE_CLASS}>No ignored keywords yet. Add one above.</p>
      ) : (
        <>
          <div className="mt-3 flex flex-wrap items-end gap-2 rounded-xl border border-line bg-surface p-2">
            <div className="min-w-[14rem] flex-1">
              <label className={FILTER_LABEL_CLASS} htmlFor="exclusions-search">
                Search ignored keywords
              </label>
              <input
                className="mt-1 w-full rounded-lg border border-line bg-page px-2 py-1 text-sm text-ink outline-none focus:border-accent-text focus-visible:ring-2 focus-visible:ring-accent-ring"
                id="exclusions-search"
                onChange={(event) => {
                  setQuery(event.target.value);
                  table.resetPage();
                }}
                placeholder="Filter keywords"
                type="search"
                value={query}
              />
            </div>
          </div>
          <div className={TABLE_WRAPPER_CLASS}>
            <table role="table" aria-label="Ignored keywords" className={COMPACT_TABLE_CLASS}>
              <thead>
                <tr className="border-b border-line bg-elevated">
                  <th className={COMPACT_TH_CLASS} scope="col">
                    Keyword
                  </th>
                  <th className={`${COMPACT_TH_CLASS} text-right`} scope="col">
                    Actions
                  </th>
                </tr>
              </thead>
              <tbody>
                {table.visible.map((exclusion) => (
                  <ExclusionRow exclusion={exclusion} key={exclusion.id} />
                ))}
              </tbody>
            </table>
            {table.visible.length === 0 ? (
              <p className="px-2 py-3 text-sm text-muted">
                No ignored keywords match these filters.
              </p>
            ) : null}
          </div>
          <SettingsTablePager
            end={table.end}
            label="ignored keywords"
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
