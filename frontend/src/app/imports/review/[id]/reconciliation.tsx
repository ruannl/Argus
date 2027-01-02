"use client";

import { useState } from "react";
import Link from "next/link";
import {
  importSourceKindLabel,
  reconciliationPendingText,
  reconciliationPreviousText,
} from "@/lib/import-review-view";
import type {
  ImportCandidatePage,
  ImportReviewDecision,
  ImportReviewRow,
  ImportReviewSummary,
} from "@/lib/server/backend-client";
import { queryImportCandidatesAction } from "@/lib/server/import-actions";

const button =
  "rounded-full border border-line bg-surface px-3 py-2 font-semibold disabled:opacity-50";
const primaryButton =
  "rounded-full border border-accent-text bg-accent-soft px-3 py-2 font-bold text-accent-text disabled:opacity-50";
const pill = "rounded-full border px-2 py-0.5 text-[11px] font-semibold whitespace-nowrap";
const samePill = `${pill} border-success-line bg-success-soft text-success-ink`;
const differentPill = `${pill} border-warning-line bg-warning-soft text-warning-ink`;
const neutralPill = `${pill} border-line bg-page text-muted`;

/** Presentation only: finds the standalone date token already present in the authorized text. */
function dateClue(text: string): string | null {
  const tokens = text.trim().split(/\s+/).filter(Boolean);
  const matches = tokens.filter((token) => /^\d{1,2}\/\d{1,2}(?:\/\d{4})?$/.test(token));
  return matches.length === 1 ? matches[0] : null;
}

function normalizedText(value: string | null | undefined): string {
  return (value ?? "").trim().replace(/\s+/g, " ").toLowerCase();
}

function normalizedAmount(value: string | null | undefined): string {
  return (value ?? "").replace(/[\s,]/g, "");
}

function dayGap(first: string | null, second: string | null): number | null {
  if (!first || !second) return null;
  const firstTime = Date.parse(`${first}T00:00:00Z`);
  const secondTime = Date.parse(`${second}T00:00:00Z`);
  if (Number.isNaN(firstTime) || Number.isNaN(secondTime)) return null;
  return Math.abs(Math.round((firstTime - secondTime) / 86_400_000));
}

function dateDifferenceLabel(incoming: string | null, saved: string): string {
  const gap = dayGap(incoming, saved);
  if (gap === 0) return "Same date";
  if (gap === 1) return "Dates differ by 1 day";
  return "Dates differ";
}

function reasonText(
  code: string,
  row: ImportReviewRow,
  incomingKind: string,
  item?: ImportCandidatePage["items"][number],
): string {
  const incoming = formatSource(incomingKind);
  switch (code) {
    case "incoming_date_clue": {
      const clue = dateClue(row.description);
      const saved = item
        ? `the ${formatSource(item.source)} row dated ${item.date}`
        : "the saved row's date";
      return `The ${incoming} description includes ${clue ?? "a date"}, which agrees with ${saved}. This is a clue, not a verified purchase date.`;
    }
    case "existing_date_clue": {
      const clue = dateClue(item?.description ?? "");
      return `The ${item ? formatSource(item.source) : "saved"} description includes ${clue ?? "a date"}, which agrees with the ${incoming} row dated ${row.transaction_date}. This is a clue, not a verified purchase date.`;
    }
    case "adjacent_text":
      return "Same text and amount, one day apart.";
    default:
      if (item && normalizedText(row.description) !== normalizedText(item.description)) {
        return "Same date and amount; the description text differs.";
      }
      return item
        ? "Same date, amount and description."
        : "Same date and amount. Compare the saved purchase's description before matching.";
  }
}

function formatSource(kind: string): string {
  const label = importSourceKindLabel(kind);
  return kind === "generic_csv" ? "CSV" : label.endsWith(" PDF") ? "PDF" : label;
}

function distinctReasons(reasons: string[]): string[] {
  return [...new Set(reasons)];
}

function FieldRow({
  label,
  value,
  differs,
  unavailable,
}: {
  label: string;
  value: string;
  differs?: boolean;
  unavailable?: boolean;
}) {
  return (
    <div
      className={
        differs
          ? "grid grid-cols-[5.5rem_1fr] gap-2 rounded bg-warning-soft/50 px-1.5 py-1 text-warning-ink"
          : "grid grid-cols-[5.5rem_1fr] gap-2 px-1.5 py-1"
      }
    >
      <dt className="font-semibold text-muted">{label}</dt>
      <dd className="break-words">
        {value}
        {unavailable ? (
          <span className="ml-1 font-semibold text-warning-ink">
            (primary description unavailable)
          </span>
        ) : null}
      </dd>
    </div>
  );
}

export function ChoicePanel({
  row,
  summary,
  patch,
  busy,
  onFailure,
}: {
  row: ImportReviewRow;
  summary: ImportReviewSummary;
  patch: (decision: ImportReviewDecision) => void;
  busy: boolean;
  onFailure: (message: string, auth: boolean) => void;
}) {
  const [page, setPage] = useState<ImportCandidatePage>();
  const [loading, setLoading] = useState(false);
  const state = row.reconciliation;
  if (
    !state ||
    row.replace_transaction_id ||
    !(state.total || state.pending || state.action || state.previous)
  )
    return null;
  const descriptionGuard = row.duplicate_reasons.includes("ambiguous_description_match");
  async function load(next: number) {
    setLoading(true);
    try {
      const result = await queryImportCandidatesAction(
        summary.id,
        row.row_id,
        summary.version,
        next,
      );
      if ("candidates" in result) setPage(result.candidates);
      else onFailure(result.message, !!result.authRequired);
    } catch {
      onFailure("Could not verify the saved purchases. Refresh duplicates before choosing.", false);
    } finally {
      setLoading(false);
    }
  }
  const disabled = busy || loading;
  const previousText = state.previous ? reconciliationPreviousText(state.previous) : null;
  const correctingExact = state.pending === "correction_exact" || state.acknowledged_exact;
  const incomingSource = formatSource(summary.source_kind);
  return (
    <section
      aria-label={`Compare row ${row.source_row_number}`}
      className="mb-4 space-y-3 rounded-xl border border-line bg-page p-4 text-sm text-ink"
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="font-bold">Compare CSV and PDF</h3>
        <span className={neutralPill}>
          {state.total} possible previous import match{state.total === 1 ? "" : "es"}
        </span>
      </div>
      {previousText && (
        <p className="rounded-lg border border-line bg-surface px-3 py-2 text-xs">
          {previousText}
          {state.previous === "match" && state.previous_target
            ? " The earlier saved purchase is marked below when it is shown."
            : ""}{" "}
          No choice was copied.{" "}
          {state.previous_support && (
            <Link className="underline" href={`/imports/${state.previous_support}`}>
              Earlier supporting statement
            </Link>
          )}
        </p>
      )}
      {state.previous === "conflict" && (
        <p className="rounded-lg border border-warning-line bg-warning-soft px-3 py-2 text-xs text-warning-ink">
          Conflicting earlier decisions were not resolved by row order or recency.
        </p>
      )}
      {state.pending && (
        <p
          className="rounded-lg border border-warning-line bg-warning-soft px-3 py-2 text-xs font-semibold text-warning-ink"
          role="status"
        >
          {reconciliationPendingText(state.pending)}{" "}
          {state.pending === "previous" ||
          state.pending === "ambiguous" ||
          state.pending === "claimed"
            ? "Choose explicitly before importing."
            : ""}
        </p>
      )}
      {state.acknowledged_exact && (
        <p className="text-xs font-semibold text-success-ink" role="status">
          Current choice: already represented by an exact occurrence. No money is added.
        </p>
      )}
      {state.action && (
        <p
          className="rounded-lg border border-success-line bg-success-soft px-3 py-2 text-xs font-semibold text-success-ink"
          role="status"
        >
          {state.action === "match"
            ? "Current choice: confirmed match — no new money is added."
            : state.action === "skip"
              ? "Current choice: skip — no new money is added."
              : "Current choice: kept separate — this row will be imported as a new purchase."}
        </p>
      )}
      {!page && state.total > 0 && (
        <>
          <div className="space-y-0.5">
            <p className="text-[11px] font-semibold tracking-[0.12em] text-muted uppercase">
              New {incomingSource} row {row.source_row_number}
              {row.source_page ? ` · page ${row.source_page}` : ""}
            </p>
            <p className="break-words font-semibold">
              {row.transaction_date} · {row.amount} ZAR · {row.description}{" "}
              {row.warnings.includes("description_unavailable")
                ? "(primary description unavailable)"
                : ""}
            </p>
            <p className="text-xs text-muted">
              {importSourceKindLabel(summary.source_kind)} · {summary.start_date} to{" "}
              {summary.end_date}
            </p>
          </div>
          {distinctReasons(state.reasons).map((code) => (
            <p className="text-xs text-muted" key={code}>
              {reasonText(code, row, summary.source_kind)}
            </p>
          ))}
          <button
            type="button"
            className={primaryButton}
            disabled={disabled}
            onClick={() => void load(1)}
          >
            Compare saved purchases
          </button>
        </>
      )}
      {loading && <p role="status">Loading saved purchases and their current claim state…</p>}
      {page && (
        <>
          <div className="grid gap-3">
            {page.items.map((item) => {
              const dateLabel = dateDifferenceLabel(row.transaction_date, item.date);
              const amountSame = normalizedAmount(row.amount) === normalizedAmount(item.amount);
              const descriptionSame =
                normalizedText(row.description) === normalizedText(item.description);
              return (
                <article
                  key={item.id}
                  className="space-y-3 rounded-xl border border-line bg-surface p-3"
                >
                  <div className="flex flex-wrap items-start justify-between gap-2">
                    <div className="min-w-0">
                      <Link
                        href={`/imports/${item.statement_id}`}
                        className="font-semibold text-accent-text underline underline-offset-4"
                      >
                        Saved {formatSource(item.source)} row {item.row}
                        {item.page ? ` · page ${item.page}` : ""}
                      </Link>
                      <p className="mt-0.5 text-xs break-words text-muted">
                        {item.filename || item.statement_id.slice(0, 8)} · {item.start_date} to{" "}
                        {item.end_date} · {item.hidden ? "hidden" : "visible"}
                      </p>
                    </div>
                    <div className="flex flex-wrap gap-1.5">
                      {state.previous === "match" && state.previous_target === item.id && (
                        <span className={neutralPill}>
                          Previously matched to this saved purchase.
                        </span>
                      )}
                      {item.missing_primary && (
                        <span className={differentPill}>Description unavailable</span>
                      )}
                      {item.hidden && <span className={differentPill}>Hidden</span>}
                    </div>
                  </div>
                  <div className="grid gap-2 md:grid-cols-2">
                    <div className="rounded-lg border border-line bg-page p-2.5">
                      <p className="text-[11px] font-semibold tracking-[0.12em] text-muted uppercase">
                        New {incomingSource} row
                      </p>
                      <dl className="mt-1.5 text-xs">
                        <FieldRow
                          label="Date"
                          value={row.transaction_date ?? "—"}
                          differs={dateLabel !== "Same date"}
                        />
                        <FieldRow
                          label="Amount"
                          value={`${row.amount ?? "—"} ZAR`}
                          differs={!amountSame}
                        />
                        <FieldRow
                          label="Description"
                          value={row.description || "—"}
                          differs={!descriptionSame}
                          unavailable={row.warnings.includes("description_unavailable")}
                        />
                      </dl>
                    </div>
                    <div className="rounded-lg border border-line bg-page p-2.5">
                      <p className="text-[11px] font-semibold tracking-[0.12em] text-muted uppercase">
                        Saved {formatSource(item.source)} row {item.row}
                      </p>
                      <dl className="mt-1.5 text-xs">
                        <FieldRow
                          label="Date"
                          value={item.date}
                          differs={dateLabel !== "Same date"}
                        />
                        <FieldRow
                          label="Amount"
                          value={`${item.amount} ZAR`}
                          differs={!amountSame}
                        />
                        <FieldRow
                          label="Description"
                          value={item.description || "—"}
                          differs={!descriptionSame}
                          unavailable={item.missing_primary}
                        />
                      </dl>
                    </div>
                  </div>
                  <div className="flex flex-wrap items-center gap-1.5">
                    <span className={dateLabel === "Same date" ? samePill : differentPill}>
                      {dateLabel}
                    </span>
                    <span className={amountSame ? samePill : differentPill}>
                      {amountSame ? "Same amount" : "Amount differs"}
                    </span>
                    <span className={descriptionSame ? samePill : differentPill}>
                      {descriptionSame ? "Same description" : "Description differs"}
                    </span>
                  </div>
                  <p className="text-xs text-muted">
                    {reasonText(item.reason, row, summary.source_kind, item)}
                  </p>
                  <div className="flex flex-wrap items-center gap-2">
                    <button
                      className={primaryButton}
                      type="button"
                      aria-label={
                        item.occupied
                          ? "Already claimed"
                          : state.target === item.id
                            ? "Confirmed match"
                            : `Confirm same purchase — Match saved row ${item.row} · ${item.date}`
                      }
                      disabled={
                        disabled ||
                        item.occupied ||
                        descriptionGuard ||
                        row.override ||
                        row.skip ||
                        state.target === item.id
                      }
                      onClick={() =>
                        patch({
                          row_id: row.row_id,
                          reconciliation_action: "match",
                          match_target: item.id,
                        })
                      }
                    >
                      {item.occupied
                        ? "Already claimed"
                        : state.target === item.id
                          ? "Confirmed match"
                          : "Confirm same purchase"}
                    </button>
                    <p className="min-w-0 flex-1 text-xs text-muted">
                      Matching keeps {item.date} (reporting month {item.date.slice(0, 7)}), existing
                      tags, category and visibility. No money is added.
                      {item.hidden ? " Hidden purchases stay out of visible totals." : ""}
                    </p>
                  </div>
                </article>
              );
            })}
          </div>
          {page.total > 5 && (
            <div className="flex flex-wrap items-center gap-3">
              <button
                type="button"
                className={button}
                disabled={disabled || page.page === 1}
                onClick={() => void load(page.page - 1)}
              >
                Previous purchases
              </button>
              Page {page.page} of {Math.ceil(page.total / 5)}
              <button
                type="button"
                className={button}
                disabled={disabled || page.page * 5 >= page.total}
                onClick={() => void load(page.page + 1)}
              >
                Next purchases
              </button>
            </div>
          )}
        </>
      )}
      {correctingExact ? (
        <div className="flex flex-wrap gap-2">
          <button
            type="button"
            className={primaryButton}
            disabled={disabled || state.acknowledged_exact}
            onClick={() =>
              patch({ row_id: row.row_id, reconciliation_action: "acknowledge_exact" })
            }
          >
            Accept exact protection
          </button>
          <button
            type="button"
            className={button}
            disabled={disabled}
            onClick={() =>
              patch({ row_id: row.row_id, reconciliation_action: "skip", override: false })
            }
          >
            Skip this purchase
          </button>
        </div>
      ) : (
        (page || state.action || (state.total === 0 && state.pending)) && (
          <>
            <div className="space-y-2 border-t border-line pt-3">
              <div className="flex flex-wrap items-center gap-2">
                <p className="text-xs font-semibold tracking-[0.12em] text-muted uppercase">
                  Not the same purchase?
                </p>
                <button
                  type="button"
                  className={button}
                  aria-pressed={state.action === "separate"}
                  disabled={disabled || (descriptionGuard && !row.override) || row.skip}
                  onClick={() => patch({ row_id: row.row_id, reconciliation_action: "separate" })}
                >
                  Keep separate
                </button>
                <button
                  type="button"
                  className={button}
                  aria-pressed={state.action === "skip"}
                  disabled={disabled}
                  onClick={() =>
                    patch({ row_id: row.row_id, reconciliation_action: "skip", override: false })
                  }
                >
                  Skip this purchase
                </button>
                {state.action && (
                  <button
                    type="button"
                    className={button}
                    disabled={disabled}
                    onClick={() => patch({ row_id: row.row_id, reconciliation_action: "reset" })}
                  >
                    Change decision
                  </button>
                )}
              </div>
              <p className="text-xs text-muted">
                <span className="font-semibold text-ink">Keep separate:</span> keeping separate adds{" "}
                {row.amount} ZAR on {row.transaction_date} as a new purchase.{" "}
                <span className="font-semibold text-ink">Skip this purchase:</span> adds nothing;
                the incoming row is ignored.
              </p>
              {descriptionGuard && !row.override && (
                <p className="text-xs font-semibold text-warning-ink">
                  Because an existing same-format description is unavailable, tick “Include as
                  distinct” in the row actions before choosing keep separate.
                </p>
              )}
            </div>
            <details className="text-xs text-muted">
              <summary className="cursor-pointer font-semibold text-muted">
                Can I change this decision later?
              </summary>
              <p className="mt-1.5">
                To correct a match later, keep this incoming{" "}
                {importSourceKindLabel(summary.source_kind)} file for {summary.start_date} to{" "}
                {summary.end_date}, not the first file. We do not retain uploads.
              </p>
            </details>
          </>
        )
      )}
    </section>
  );
}
