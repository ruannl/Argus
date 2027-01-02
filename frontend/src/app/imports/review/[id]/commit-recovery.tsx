"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState } from "react";

import { commitImportReviewAction } from "@/lib/server/import-actions";
import type { ImportActionResult } from "@/lib/server/import-actions";
import type { ImportErrorKind } from "@/lib/server/backend-client";

import { clearCommitTupleIfMatches, useCommitTuple, type CommitTuple } from "./commit-tuple";

type RecoveryOutcome = {
  tone: "status" | "error";
  text: string;
  signIn?: boolean;
};

type CommitRecoveryProps = {
  reviewId: string;
  disabled?: boolean;
  currentTuple?: CommitTuple | null;
  onSettled?: () => void;
  onStatementRepeat?: (existingImportIds: string[]) => void;
  signInReturnTo?: string | null;
  /** Explain the absence of a record on an unavailable-review screen. */
  showNoRecordNotice?: boolean;
};

const DEFINITIVE_MESSAGES: Partial<Record<ImportErrorKind, string>> = {
  import_deleted:
    "An import for this review was committed and then deleted. This browser cannot prove that it was this exact attempt; no new import was created now.",
  idempotency_conflict:
    "A different commit attempt was confirmed for this review. No new import was created by this attempt. Open Imports to see the result.",
  review_expired:
    "The review expired without a commit being recorded. No import was created by this attempt.",
  version_conflict:
    "The review changed after this attempt was saved, and no import was created by it. Review the current review before committing again.",
  review_stale:
    "The financial account changed after this attempt was saved, and no import was created by it. Refresh before committing again.",
  statement_repeat:
    "This statement matches an import that already exists. No new import was created by this attempt. Confirm a repeat from the review if you intend one.",
  account_archived: "The financial account is archived, so no import was created by this attempt.",
  tag_unavailable:
    "A selected tag is no longer available, so no import was created by this attempt.",
  category_unavailable:
    "A selected category is no longer available, so no import was created by this attempt.",
  invalid_rows: "Invalid rows still block the import, so no import was created by this attempt.",
  duplicate_decision_required:
    "A repeated-row group, uncertain description match or CSV/PDF comparison decision still needs a decision, so no import was created by this attempt.",
  no_included_rows: "Nothing was included, so no import was created by this attempt.",
};

const RETRY_NOT_RUN: ReadonlySet<ImportErrorKind> = new Set([
  "unavailable",
  "rate_limited",
  "import_busy",
]);

function signInHref(reviewId: string, returnTo?: string | null): string {
  const target = returnTo ?? `/imports/review/${reviewId}`;
  return `/login?returnTo=${encodeURIComponent(target)}`;
}

export default function CommitRecovery({
  reviewId,
  disabled = false,
  currentTuple = null,
  onSettled,
  onStatementRepeat,
  signInReturnTo,
  showNoRecordNotice = false,
}: CommitRecoveryProps) {
  const router = useRouter();
  const storedRecord = useCommitTuple(reviewId);
  const record = currentTuple ? ({ state: "found", tuple: currentTuple } as const) : storedRecord;
  const [checking, setChecking] = useState(false);
  const [outcome, setOutcome] = useState<RecoveryOutcome | null>(null);

  function settle(tuple: CommitTuple, result: ImportActionResult) {
    if (result.ok && result.statementId) {
      clearCommitTupleIfMatches(tuple);
      onSettled?.();
      router.push(`/imports/${result.statementId}`);
      return;
    }

    if (result.authRequired) {
      setOutcome({
        tone: "error",
        text: "Your session expired before the earlier commit could be checked. The recovery record is kept in this tab. Sign in again to check the same attempt; do not upload the statement again.",
        signIn: true,
      });
      return;
    }

    if (!result.errorKind || result.errorKind === "unavailable") {
      setOutcome({
        tone: "error",
        text: "The earlier commit's outcome is still unconfirmed. The recovery record is kept in this tab; check it again later. Do not upload the statement again.",
      });
      return;
    }

    if (RETRY_NOT_RUN.has(result.errorKind)) {
      setOutcome({
        tone: "error",
        text: "The check could not run, so the earlier commit's outcome is still unconfirmed. The recovery record is kept in this tab; check it again later. Do not upload the statement again.",
      });
      return;
    }

    if (result.ownershipUnverified) {
      // The same ordinary 404 is returned for a foreign review. It cannot
      // prove this attempt did not create an import, so keep the record.
      setOutcome({
        tone: "error",
        text: "This sign-in cannot prove the earlier commit attempt. The recovery record is kept in this tab. If you started the commit as a different customer, sign in as that customer and check again; otherwise check Imports. Do not upload the statement again.",
      });
      return;
    }

    clearCommitTupleIfMatches(tuple);
    onSettled?.();

    if (result.errorKind === "not_found") {
      setOutcome({
        tone: "error",
        text: "No committed receipt was found for this review, so this attempt did not create an import. Check Imports if you expected a different result.",
      });
      return;
    }

    if (result.errorKind === "statement_repeat") {
      onStatementRepeat?.(result.existingImportIds ?? []);
    }

    setOutcome({
      tone: "error",
      text:
        DEFINITIVE_MESSAGES[result.errorKind] ??
        `${result.message} No new import was created by this attempt.`,
    });
  }

  async function check() {
    if (record.state !== "found" || checking) return;
    const tuple = record.tuple;
    setChecking(true);
    setOutcome(null);
    try {
      const result = await commitImportReviewAction(
        tuple.reviewId,
        tuple.expectedVersion,
        tuple.confirmedSummaryHash,
      );
      settle(tuple, result);
    } catch {
      setOutcome({
        tone: "error",
        text: "The earlier commit's outcome is still unconfirmed. The recovery record is kept in this tab; check it again later. Do not upload the statement again.",
      });
    } finally {
      setChecking(false);
    }
  }

  if (record.state === "unavailable") {
    return (
      <p
        className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
        role="alert"
      >
        This browser cannot read the commit recovery record. If a commit was already started for
        this review, check Imports before uploading the statement again.
      </p>
    );
  }

  if (record.state === "invalid") {
    return (
      <p
        className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
        role="alert"
      >
        The commit recovery record in this browser could not be read, so an earlier attempt cannot
        be checked here. Check Imports before uploading the statement again.
      </p>
    );
  }

  if (record.state === "none" && outcome === null) {
    if (!showNoRecordNotice) return null;
    return (
      <p
        className="rounded-xl border border-warning-line bg-warning-soft p-3 text-sm font-semibold text-warning-ink"
        role="alert"
      >
        No commit attempt is saved in this tab, so this browser cannot verify whether a commit
        created an import. Check Imports before uploading the statement again.
      </p>
    );
  }

  return (
    <section
      aria-labelledby="commit-recovery-title"
      className="rounded-2xl border border-warning-line bg-warning-soft p-4"
    >
      <h2 className="text-lg font-semibold text-warning-ink" id="commit-recovery-title">
        Check the earlier import
      </h2>
      {record.state === "found" ? (
        <>
          <p className="mt-2 max-w-2xl text-sm leading-6 text-warning-ink">
            A commit attempt for this review has no confirmed result. Checking uses the exact saved
            attempt; it will not create a second import or confirm any other category.
          </p>
          <button
            className="mt-3 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={disabled || checking}
            onClick={() => void check()}
            type="button"
          >
            {checking ? "Checking…" : "Check earlier commit"}
          </button>
        </>
      ) : null}
      {outcome ? (
        <p
          className={
            outcome.tone === "error"
              ? "mt-3 rounded-xl border border-warning-line bg-surface p-3 text-sm font-semibold text-warning-ink"
              : "mt-3 rounded-xl border border-line bg-surface p-3 text-sm font-semibold text-ink"
          }
          role={outcome.tone === "error" ? "alert" : "status"}
        >
          {outcome.text}
          {outcome.signIn ? (
            <>
              {" "}
              <Link
                className="font-bold underline underline-offset-4"
                href={signInHref(reviewId, signInReturnTo)}
              >
                Sign in again
              </Link>
            </>
          ) : null}
        </p>
      ) : null}
    </section>
  );
}
