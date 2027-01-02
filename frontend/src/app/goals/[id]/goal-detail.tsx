"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState, useTransition } from "react";
import type { FormEvent, RefObject } from "react";

import {
  goalMeaningLabel,
  hasGoalErrors,
  mergeGoalEntries,
  validateGoalDraft,
  validateGoalEntryDraft,
} from "@/lib/goal-contract";
import type {
  Goal,
  GoalDraft,
  GoalEntry,
  GoalEntryDraft,
  GoalEntryFieldErrors,
  GoalEntryKind,
  GoalFieldErrors,
} from "@/lib/goal-contract";
import { PRODUCT_NAME } from "@/lib/brand";
import { goalDetailHref, goalHref } from "@/lib/goal-return";
import { formatMoney } from "@/lib/money-format";
import {
  addGoalEntryAction,
  archiveGoalAction,
  loadGoalAction,
  loadGoalEntriesAction,
  restoreGoalAction,
  reverseGoalEntryAction,
  updateGoalMetadataAction,
} from "@/lib/server/goal-actions";
import type { GoalActionFailureKind } from "@/lib/server/goal-actions";

type Failure = {
  ok: false;
  kind: GoalActionFailureKind;
  message: string;
  fieldErrors?: GoalEntryFieldErrors | GoalFieldErrors;
};

type PendingOperation =
  | { kind: "entry"; entryId: string; draft: GoalEntryDraft }
  | { kind: "reversal"; entryId: string; reversalId: string; occurredOn: string; note: string };

type UncertainState = { message: string; operation: PendingOperation };

type DetailErrors = GoalFieldErrors | GoalEntryFieldErrors;

function DetailErrorSummary({
  errors,
  fieldIds,
  prefix,
  summaryRef,
}: {
  errors: DetailErrors;
  fieldIds: Record<string, string>;
  prefix: string;
  summaryRef: RefObject<HTMLDivElement | null>;
}) {
  const entries = Object.entries(errors).filter(
    (entry): entry is [string, string] => typeof entry[1] === "string",
  );
  if (entries.length === 0) {
    return null;
  }

  return (
    <div
      aria-labelledby={`${prefix}-error-title`}
      className="rounded-2xl border border-warning-line bg-warning-soft p-4"
      ref={summaryRef}
      role="alert"
      tabIndex={-1}
    >
      <h3 className="text-base font-semibold text-warning-ink" id={`${prefix}-error-title`}>
        Check these fields
      </h3>
      <ul className="mt-2 list-disc space-y-1 pl-5 text-sm text-warning-ink">
        {entries.map(([field, message]) => {
          const targetId = fieldIds[field] ?? fieldIds.name;
          return (
            <li key={field}>
              <a
                className="font-semibold underline underline-offset-4"
                href={`#${targetId}`}
                onClick={(event) => {
                  event.preventDefault();
                  document.getElementById(targetId)?.focus();
                }}
              >
                {message}
              </a>
            </li>
          );
        })}
      </ul>
    </div>
  );
}

function FieldError({ error, id }: { error: string | undefined; id: string }) {
  return error ? (
    <p className="mt-1 text-sm font-semibold text-warning-ink" id={id}>
      {error}
    </p>
  ) : null;
}

function timestamp(value: string | null): string {
  if (!value) {
    return "No movements recorded";
  }
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? value
    : new Intl.DateTimeFormat("en-ZA", {
        dateStyle: "medium",
        timeStyle: "short",
        timeZone: "Africa/Johannesburg",
      }).format(date);
}

function emptyEntry(kind: GoalEntryKind = "contribution"): GoalEntryDraft {
  return {
    kind,
    amount: "",
    source: "",
    refund_retained: "",
    occurred_on: new Date().toISOString().slice(0, 10),
    note: "",
  };
}

function metadataDraft(goal: Goal): GoalDraft {
  return {
    goal_kind: goal.goal_kind,
    name: goal.name,
    target_amount: goal.target_amount,
    target_date: goal.target_date ?? "",
    set_aside_amount: "0.00",
    paid_amount: "0.00",
  };
}

function ReversalForm({
  idPrefix,
  draft,
  errors,
  busy,
  frozen,
  summaryRef,
  submitLabel,
  onDraftChange,
  onSubmit,
  onCancel,
}: {
  idPrefix: string;
  draft: { occurred_on: string; note: string };
  errors: GoalEntryFieldErrors;
  busy: boolean;
  frozen: boolean;
  summaryRef: RefObject<HTMLDivElement | null>;
  submitLabel: string;
  onDraftChange: (draft: { occurred_on: string; note: string }) => void;
  onSubmit: (event: FormEvent<HTMLFormElement>) => void;
  onCancel: () => void;
}) {
  const dateId = `reversal-date-${idPrefix}`;
  const noteId = `reversal-note-${idPrefix}`;

  return (
    <form
      className="mt-3 rounded-2xl border border-line bg-surface p-3"
      noValidate
      onSubmit={onSubmit}
    >
      <DetailErrorSummary
        errors={errors}
        fieldIds={{ occurred_on: dateId, note: noteId }}
        prefix="reversal"
        summaryRef={summaryRef}
      />
      <div className="grid gap-3 sm:grid-cols-2">
        <div>
          <label className="block text-sm font-semibold text-ink" htmlFor={dateId}>
            Reversal date
          </label>
          <input
            aria-describedby={errors.occurred_on ? `${dateId}-error` : undefined}
            aria-invalid={Boolean(errors.occurred_on)}
            className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
            disabled={busy || frozen}
            id={dateId}
            onChange={(event) => onDraftChange({ ...draft, occurred_on: event.target.value })}
            placeholder="yyyy-mm-dd"
            value={draft.occurred_on}
          />
          <FieldError error={errors.occurred_on} id={`${dateId}-error`} />
        </div>
        <div>
          <label className="block text-sm font-semibold text-ink" htmlFor={noteId}>
            Note (optional)
          </label>
          <input
            aria-describedby={errors.note ? `${noteId}-error` : undefined}
            aria-invalid={Boolean(errors.note)}
            className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
            disabled={busy || frozen}
            id={noteId}
            onChange={(event) => onDraftChange({ ...draft, note: event.target.value })}
            value={draft.note}
          />
          <FieldError error={errors.note} id={`${noteId}-error`} />
        </div>
      </div>
      <div className="mt-3 flex flex-wrap gap-2">
        <button
          className="rounded-full bg-accent px-4 py-2 text-sm font-bold text-accent-ink disabled:opacity-60"
          disabled={busy || frozen}
          type="submit"
        >
          {busy ? "Saving…" : submitLabel}
        </button>
        <button
          className="rounded-full border border-line px-4 py-2 text-sm font-bold text-muted"
          onClick={onCancel}
          type="button"
        >
          Cancel
        </button>
      </div>
    </form>
  );
}

export default function GoalDetail({
  goal,
  initialEntries,
  initialNextCursor,
  entriesError,
  initialRetainedEntryId,
  initialReversalTargetId = null,
}: {
  goal: Goal;
  initialEntries: GoalEntry[];
  initialNextCursor: string | null;
  entriesError: "rate_limited" | "unavailable" | null;
  initialRetainedEntryId: string | null;
  initialReversalTargetId?: string | null;
}) {
  const router = useRouter();
  const [current, setCurrent] = useState(goal);
  const [entries, setEntries] = useState(initialEntries);
  const [nextCursor, setNextCursor] = useState(initialNextCursor);
  const [busy, startTransition] = useTransition();
  const [message, setMessage] = useState<{ tone: "status" | "error"; text: string } | null>(null);
  const [editOpen, setEditOpen] = useState(false);
  const [editDraft, setEditDraft] = useState<GoalDraft>(metadataDraft(goal));
  const [editErrors, setEditErrors] = useState<GoalFieldErrors>({});
  const [editBaselineVersion, setEditBaselineVersion] = useState<string | null>(null);
  const [entryDraft, setEntryDraft] = useState<GoalEntryDraft>(emptyEntry());
  const [entryErrors, setEntryErrors] = useState<GoalEntryFieldErrors>({});
  const editSummaryRef = useRef<HTMLDivElement>(null);
  const entrySummaryRef = useRef<HTMLDivElement>(null);
  const reversalSummaryRef = useRef<HTMLDivElement>(null);
  const [retainedEntryId, setRetainedEntryId] = useState<string | null>(null);
  const [recovered, setRecovered] = useState<{
    entryId: string;
    reversalTargetId: string | null;
  } | null>(
    initialRetainedEntryId
      ? { entryId: initialRetainedEntryId, reversalTargetId: initialReversalTargetId }
      : null,
  );
  const [recoveredStateRetrieved, setRecoveredStateRetrieved] = useState(false);
  const [confirmedReversedIds, setConfirmedReversedIds] = useState<string[]>([]);
  const [retainedReversal, setRetainedReversal] = useState<{
    entryId: string;
    reversalId: string;
  } | null>(null);
  const [reversalRetry, setReversalRetry] = useState<{
    targetId: string;
    reversalId: string;
  } | null>(null);
  const [reversalTarget, setReversalTarget] = useState<GoalEntry | null>(null);
  const [reversalDraft, setReversalDraft] = useState({
    occurred_on: new Date().toISOString().slice(0, 10),
    note: "",
  });
  const [reversalErrors, setReversalErrors] = useState<GoalEntryFieldErrors>({});
  const [uncertain, setUncertain] = useState<UncertainState | null>(null);
  const [goalUncertain, setGoalUncertain] = useState<{
    message: string;
    kind: "metadata" | "archive";
  } | null>(null);

  const reversedIds = new Set([
    ...confirmedReversedIds,
    ...entries.filter((entry) => entry.reversed).map((entry) => entry.id),
    ...entries
      .filter((entry) => entry.kind === "reversal" && entry.reverses_entry_id)
      .map((entry) => entry.reverses_entry_id as string),
  ]);
  const frozen = uncertain !== null || goalUncertain !== null;
  const recoveryBlocked = recovered !== null;

  useEffect(() => {
    if (Object.keys(editErrors).length > 0) {
      editSummaryRef.current?.focus();
    }
  }, [editErrors]);

  useEffect(() => {
    if (Object.keys(entryErrors).length > 0) {
      entrySummaryRef.current?.focus();
    }
  }, [entryErrors]);

  useEffect(() => {
    if (Object.keys(reversalErrors).length > 0) {
      reversalSummaryRef.current?.focus();
    }
  }, [reversalErrors]);

  function run<T extends { goal: Goal; entry: GoalEntry }>(
    call: () => Promise<{ ok: true; value: T } | Failure>,
    pending: PendingOperation,
    onSuccess?: () => void,
  ) {
    startTransition(async () => {
      let result: { ok: true; value: T } | Failure;
      try {
        result = await call();
      } catch {
        setUncertain({
          message: "The save outcome is uncertain. Retrieve stored values before trying again.",
          operation: pending,
        });
        return;
      }
      if (result.ok) {
        setCurrent(result.value.goal);
        setEntries((currentEntries) => mergeGoalEntries(currentEntries, [result.value.entry]));
        setUncertain(null);
        onSuccess?.();
        setMessage({ tone: "status", text: "Saved. The returned stored values are shown." });
        router.refresh();
        return;
      }
      if (result.kind === "unknown_outcome") {
        setUncertain({ message: result.message, operation: pending });
        return;
      }
      if (result.kind === "entry_exists") {
        if (pending.kind === "entry") {
          setRetainedEntryId(null);
          setRecoveryUrl(null);
          setEntryDraft(emptyEntry());
          setEntryErrors({});
        } else {
          setRetainedReversal(null);
          setReversalTarget(null);
          setReversalRetry(null);
          setRecoveryUrl(null);
          setConfirmedReversedIds((ids) =>
            ids.includes(pending.entryId) ? ids : [...ids, pending.entryId],
          );
        }
        setMessage({
          tone: "status",
          text: "That movement was already stored with this reference. It is not added again. Load more movements if it is not on the current page.",
        });
        return;
      }
      if (result.kind === "entry_already_reversed" && pending.kind === "reversal") {
        setRetainedReversal(null);
        setReversalTarget(null);
        setReversalRetry(null);
        setRecoveryUrl(null);
        setConfirmedReversedIds((ids) =>
          ids.includes(pending.entryId) ? ids : [...ids, pending.entryId],
        );
        setMessage({
          tone: "status",
          text: "That movement was already reversed. No second reversal was added.",
        });
        return;
      }
      if (result.kind === "unauthorized" || result.kind === "unavailable") {
        setMessage({ tone: "error", text: result.message });
        return;
      }
      setRecoveryUrl(null);
      setMessage({ tone: "error", text: result.message });
    });
  }

  function saveMetadata(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (frozen) {
      setMessage({
        tone: "error",
        text: "Retrieve the stored values before saving details; the earlier save outcome is uncertain.",
      });
      return;
    }
    if (!editBaselineVersion) {
      setMessage({
        tone: "error",
        text: "Close and reopen the details editor to load the current stored revision.",
      });
      return;
    }
    const errors = validateGoalDraft(editDraft);
    setEditErrors(errors);
    if (hasGoalErrors(errors)) return;

    startTransition(async () => {
      let result: Awaited<ReturnType<typeof updateGoalMetadataAction>>;
      try {
        result = await updateGoalMetadataAction({
          id: current.id,
          expectedVersion: editBaselineVersion,
          draft: editDraft,
        });
      } catch {
        setGoalUncertain({
          message: "The save outcome is uncertain. Retrieve stored values before trying again.",
          kind: "metadata",
        });
        return;
      }
      if (result.ok) {
        setCurrent(result.value);
        setEditOpen(false);
        setEditBaselineVersion(null);
        setMessage({ tone: "status", text: "Goal details saved." });
        router.refresh();
      } else {
        if (result.fieldErrors) setEditErrors(result.fieldErrors as GoalFieldErrors);
        if (result.kind === "unknown_outcome") {
          setGoalUncertain({ message: result.message, kind: "metadata" });
          return;
        }
        setMessage({ tone: "error", text: result.message });
      }
    });
  }

  function setRecoveryUrl(reference: { entryId: string; reversalTargetId?: string | null } | null) {
    if (typeof window === "undefined") {
      return;
    }
    const path = reference
      ? goalDetailHref(current.id, reference.entryId, reference.reversalTargetId ?? null)
      : goalDetailHref(current.id);
    if (`${window.location.pathname}${window.location.search}` !== path) {
      window.history.replaceState(null, "", path);
    }
  }

  function recoveryHref(): string {
    if (recovered) {
      return goalDetailHref(current.id, recovered.entryId, recovered.reversalTargetId);
    }
    if (uncertain) {
      return uncertain.operation.kind === "entry"
        ? goalDetailHref(current.id, uncertain.operation.entryId)
        : goalDetailHref(current.id, uncertain.operation.reversalId, uncertain.operation.entryId);
    }
    if (retainedReversal) {
      return goalDetailHref(current.id, retainedReversal.reversalId, retainedReversal.entryId);
    }
    if (retainedEntryId) {
      return goalDetailHref(current.id, retainedEntryId);
    }
    return goalDetailHref(current.id);
  }

  function startNewMovement() {
    setRecovered(null);
    setRecoveredStateRetrieved(false);
    setRetainedEntryId(null);
    setRetainedReversal(null);
    setReversalRetry(null);
    setReversalTarget(null);
    setReversalErrors({});
    setRecoveryUrl(null);
    setMessage({
      tone: "status",
      text: "The previous movement reference was set aside. A new movement will use a new reference.",
    });
  }

  function retryRecoveredMovement() {
    if (!recovered) {
      return;
    }
    if (recovered.reversalTargetId) {
      setRetainedReversal({
        entryId: recovered.reversalTargetId,
        reversalId: recovered.entryId,
      });
      setReversalRetry({
        targetId: recovered.reversalTargetId,
        reversalId: recovered.entryId,
      });
      setRecovered(null);
      setRecoveredStateRetrieved(false);
      setReversalTarget(null);
      setReversalDraft({ occurred_on: new Date().toISOString().slice(0, 10), note: "" });
      setReversalErrors({});
      setMessage({
        tone: "status",
        text: "The retained reversal reference is active. Confirm the reversal date to retry; a duplicate is refused.",
      });
      return;
    }
    setRetainedEntryId(recovered.entryId);
    setRecovered(null);
    setRecoveredStateRetrieved(false);
    setMessage({
      tone: "status",
      text: "The retained movement reference is active. Submitting reuses it; a duplicate is refused.",
    });
  }

  function submitEntry(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const errors = validateGoalEntryDraft(entryDraft, current.goal_kind);
    setEntryErrors(errors);
    if (hasGoalErrors(errors)) return;

    const entryId = retainedEntryId ?? crypto.randomUUID();
    setRetainedEntryId(entryId);
    setRecoveryUrl({ entryId });
    const pending: PendingOperation = { kind: "entry", entryId, draft: { ...entryDraft } };
    run(
      () =>
        addGoalEntryAction({
          goalId: current.id,
          entryId,
          expectedVersion: current.version,
          draft: entryDraft,
          goalKind: current.goal_kind,
        }),
      pending,
      () => {
        setRetainedEntryId(null);
        setRecoveryUrl(null);
      },
    );
  }

  function openReversal(entry: GoalEntry) {
    setReversalTarget(entry);
    setReversalRetry(null);
    setReversalDraft({ occurred_on: new Date().toISOString().slice(0, 10), note: "" });
    setReversalErrors({});
  }

  function reversalValidation(): {
    occurredOn: string;
    note: string;
    errors: GoalEntryFieldErrors;
  } {
    const occurredOn = reversalDraft.occurred_on.trim();
    const note = reversalDraft.note.trim();
    const validation = validateGoalEntryDraft(
      { ...emptyEntry(), occurred_on: occurredOn, note },
      current.goal_kind,
    );
    const errors: GoalEntryFieldErrors = {};
    if (validation.occurred_on) errors.occurred_on = validation.occurred_on;
    if (validation.note) errors.note = validation.note;
    return { occurredOn, note, errors };
  }

  function submitReversal(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!reversalTarget || frozen) {
      return;
    }
    const { occurredOn, note, errors } = reversalValidation();
    setReversalErrors(errors);
    if (Object.keys(errors).length > 0) {
      return;
    }
    reverse(reversalTarget.id, occurredOn, note);
  }

  function submitRecoveredReversal(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!reversalRetry || frozen) {
      return;
    }
    const { occurredOn, note, errors } = reversalValidation();
    setReversalErrors(errors);
    if (Object.keys(errors).length > 0) {
      return;
    }
    reverse(reversalRetry.targetId, occurredOn, note);
  }

  function reverse(targetId: string, occurredOn: string, note: string) {
    if (frozen) return;
    const reversalId =
      retainedReversal?.entryId === targetId ? retainedReversal.reversalId : crypto.randomUUID();
    setRetainedReversal({ entryId: targetId, reversalId });
    setRecoveryUrl({ entryId: reversalId, reversalTargetId: targetId });
    const pending: PendingOperation = {
      kind: "reversal",
      entryId: targetId,
      reversalId,
      occurredOn,
      note,
    };
    run(
      () =>
        reverseGoalEntryAction({
          goalId: current.id,
          entryId: targetId,
          reversalId,
          expectedVersion: current.version,
          occurredOn,
          note,
        }),
      pending,
      () => {
        setRetainedReversal(null);
        setReversalTarget(null);
        setReversalRetry(null);
        setRecoveryUrl(null);
      },
    );
  }

  function retrieveStoredValues(onSuccess?: () => void) {
    if (!uncertain && !retainedEntryId && !recovered && !goalUncertain) return;
    startTransition(async () => {
      let goalResult: Awaited<ReturnType<typeof loadGoalAction>>;
      let entriesResult: Awaited<ReturnType<typeof loadGoalEntriesAction>>;
      try {
        [goalResult, entriesResult] = await Promise.all([
          loadGoalAction(current.id),
          loadGoalEntriesAction(current.id, null),
        ]);
      } catch {
        setMessage({
          tone: "error",
          text: "Stored values could not be read. That does not prove the save failed or that your session expired. Try again in a moment.",
        });
        return;
      }
      if (!goalResult.ok || !entriesResult.ok) {
        setMessage({
          tone: "error",
          text: "Stored values could not be read. That does not prove the save failed or that your session expired. Try again in a moment.",
        });
        return;
      }
      setCurrent(goalResult.value);
      setEntries((existing) => mergeGoalEntries(existing, entriesResult.value.items));
      setUncertain(null);
      setGoalUncertain(null);
      onSuccess?.();
      setMessage({
        tone: "status",
        text: "Stored values retrieved. Review the timeline before continuing.",
      });
      router.refresh();
    });
  }

  function loadMore() {
    if (!nextCursor) return;
    startTransition(async () => {
      let result: Awaited<ReturnType<typeof loadGoalEntriesAction>>;
      try {
        result = await loadGoalEntriesAction(current.id, nextCursor);
      } catch {
        setMessage({
          tone: "error",
          text: "Movements could not be loaded. That does not prove none exist. Try again in a moment.",
        });
        return;
      }
      if (result.ok) {
        setEntries((existing) => mergeGoalEntries(existing, result.value.items));
        setNextCursor(result.value.next_cursor);
      } else {
        setMessage({ tone: "error", text: result.message });
      }
    });
  }

  function archive(archived: boolean) {
    if (frozen) return;
    startTransition(async () => {
      let result: Awaited<ReturnType<typeof archiveGoalAction>>;
      try {
        result = archived
          ? await archiveGoalAction({ id: current.id, expectedVersion: current.version })
          : await restoreGoalAction({ id: current.id, expectedVersion: current.version });
      } catch {
        setGoalUncertain({
          message: "The save outcome is uncertain. Retrieve stored values before trying again.",
          kind: "archive",
        });
        return;
      }
      if (result.ok) {
        setCurrent(result.value);
        setMessage({
          tone: "status",
          text: archived
            ? "Goal archived."
            : "Goal restored. The recorded movements and times were not reconfirmed.",
        });
        router.refresh();
      } else {
        if (result.kind === "unknown_outcome") {
          setGoalUncertain({ message: result.message, kind: "archive" });
          return;
        }
        setMessage({ tone: "error", text: result.message });
      }
    });
  }

  const field = (name: keyof GoalEntryDraft) => ({
    value: entryDraft[name],
    onChange: (event: { target: { value: string } }) =>
      setEntryDraft((draft) => ({ ...draft, [name]: event.target.value })),
  });

  return (
    <div className="mt-6 grid gap-6">
      {message ? (
        <p
          aria-live="polite"
          className={`rounded-2xl px-5 py-4 text-base leading-7 font-semibold ${
            message.tone === "error"
              ? "border border-warning-line bg-warning-soft text-warning-ink"
              : "border border-line bg-elevated text-ink"
          }`}
          role={message.tone === "error" ? "alert" : "status"}
        >
          {message.text}
        </p>
      ) : null}

      {uncertain ? (
        <section className="rounded-[1.75rem] border border-warning-line bg-warning-soft p-5">
          <h2 className="text-xl font-semibold text-warning-ink">The save outcome is uncertain</h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink" role="alert">
            {uncertain.message}
          </p>
          <p className="mt-1 text-sm leading-6 text-warning-ink">
            Keep this reference. Retrieve the stored values before submitting again. The next submit
            reuses the same {uncertain.operation.kind === "entry" ? "movement" : "reversal"}{" "}
            reference; if the first attempt was saved, {PRODUCT_NAME} refuses a duplicate instead of
            creating a second one.
          </p>
          <button
            className="mt-3 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={busy}
            onClick={() => retrieveStoredValues()}
            type="button"
          >
            {busy ? "Retrieving…" : "Retrieve stored values"}
          </button>
        </section>
      ) : null}

      {goalUncertain ? (
        <section className="mt-4 rounded-[1.75rem] border border-warning-line bg-warning-soft p-5">
          <h2 className="text-xl font-semibold text-warning-ink">The save outcome is uncertain</h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink" role="alert">
            {goalUncertain.message}
          </p>
          <p className="mt-1 text-sm leading-6 text-warning-ink">
            Keep the open draft. Retrieve the stored values before trying again. For metadata, close
            and reopen the editor to adopt the retrieved revision explicitly.
          </p>
          <button
            className="mt-3 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={busy}
            onClick={() => retrieveStoredValues()}
            type="button"
          >
            {busy ? "Retrieving…" : "Retrieve stored values"}
          </button>
        </section>
      ) : null}

      {!uncertain && recovered ? (
        <section className="mt-4 rounded-[1.75rem] border border-warning-line bg-warning-soft p-5">
          <h2 className="text-xl font-semibold text-warning-ink">
            {recovered.reversalTargetId
              ? "A previous reversal save may be unresolved"
              : "A previous movement save may be unresolved"}
          </h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink">
            This page retained the {recovered.reversalTargetId ? "reversal" : "movement"} reference
            from an earlier attempt. Retrieve the current state and review the timeline before
            retrying. A retry reuses this reference; a duplicate is refused. Starting a new movement
            explicitly abandons the reference.
          </p>
          <div className="mt-3 flex flex-wrap gap-2">
            {!recoveredStateRetrieved ? (
              <button
                className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
                disabled={busy}
                onClick={() => retrieveStoredValues(() => setRecoveredStateRetrieved(true))}
                type="button"
              >
                {busy ? "Retrieving…" : "Retrieve current state"}
              </button>
            ) : (
              <button
                className="rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
                disabled={busy}
                onClick={retryRecoveredMovement}
                type="button"
              >
                Retry with this reference
              </button>
            )}
            <button
              className="rounded-full border border-warning-line px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
              disabled={busy}
              onClick={startNewMovement}
              type="button"
            >
              Start a new movement
            </button>
          </div>
        </section>
      ) : null}

      {reversalRetry ? (
        <section className="mt-4 rounded-[1.75rem] border border-warning-line bg-warning-soft p-5">
          <h2 className="text-xl font-semibold text-warning-ink">
            Retry the reversal with the retained reference
          </h2>
          {current.is_archived ? (
            <p className="mt-2 text-sm leading-6 text-warning-ink">
              Restore the goal before retrying the reversal. The retained reference is not used
              while the goal is archived.
            </p>
          ) : (
            <>
              <p className="mt-2 text-sm leading-6 text-warning-ink">
                The reversal identity and its original movement are retained. Confirm the reversal
                date to retry; if the earlier attempt was stored, {PRODUCT_NAME} refuses a
                duplicate.
              </p>
              <ReversalForm
                busy={busy}
                draft={reversalDraft}
                errors={reversalErrors}
                frozen={frozen}
                idPrefix="recovered"
                onCancel={startNewMovement}
                onDraftChange={setReversalDraft}
                onSubmit={submitRecoveredReversal}
                submitLabel="Retry reversal"
                summaryRef={reversalSummaryRef}
              />
            </>
          )}
        </section>
      ) : null}

      <section className="rounded-[1.75rem] border border-line bg-surface p-5 card-shadow">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <h2 className="text-2xl font-semibold text-ink">{current.name}</h2>
            <p className="mt-1 text-sm font-semibold text-muted">
              {goalMeaningLabel(current.goal_kind)}
            </p>
          </div>
          <p className="rounded-full border border-line px-3 py-1 text-sm font-semibold text-ink">
            {current.target_reached ? "Target reached" : "Target not yet reached"}
          </p>
        </div>
        <dl className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">Target</dt>
            <dd className="text-lg font-semibold text-ink">{formatMoney(current.target_amount)}</dd>
          </div>
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Still set aside
            </dt>
            <dd className="text-lg font-semibold text-ink">
              {formatMoney(current.set_aside_amount)}
            </dd>
          </div>
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Net paid
            </dt>
            <dd className="text-lg font-semibold text-ink">{formatMoney(current.paid_amount)}</dd>
          </div>
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Funded progress
            </dt>
            <dd className="text-lg font-semibold text-ink">
              {formatMoney(current.progress_amount)}
            </dd>
          </div>
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Remaining
            </dt>
            <dd className="text-lg font-semibold text-ink">
              {formatMoney(current.remaining_amount)}
            </dd>
          </div>
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Target date
            </dt>
            <dd className="text-lg font-semibold text-ink">
              {current.target_date ?? "No date — optional"}
            </dd>
          </div>
        </dl>
        <p className="mt-3 text-sm leading-6 text-muted">
          Last movement recorded{" "}
          {current.last_recorded_at ? (
            <time dateTime={current.last_recorded_at}>{timestamp(current.last_recorded_at)}</time>
          ) : (
            "not yet"
          )}
          . Funded progress is not available savings; only the still set-aside amount is money held.
        </p>
        <div className="mt-4 flex flex-wrap gap-2">
          <button
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
            disabled={busy || frozen || current.is_archived}
            onClick={() => {
              if (editOpen) {
                setEditOpen(false);
                setEditBaselineVersion(null);
                return;
              }
              setEditDraft(metadataDraft(current));
              setEditErrors({});
              setEditBaselineVersion(current.version);
              setEditOpen(true);
            }}
            type="button"
          >
            Edit details
          </button>
          {current.is_archived ? (
            <button
              className="rounded-full bg-accent px-4 py-2 text-sm font-bold text-accent-ink"
              disabled={busy || frozen}
              onClick={() => archive(false)}
              type="button"
            >
              Restore to edit
            </button>
          ) : (
            <button
              className="rounded-full border border-warning-line px-4 py-2 text-sm font-bold text-warning-ink"
              disabled={busy || frozen}
              onClick={() => archive(true)}
              type="button"
            >
              Archive goal
            </button>
          )}
          <Link
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            href={goalHref({ status: current.is_archived ? "archived" : "active" })}
          >
            Back to goals
          </Link>
        </div>
        {current.is_archived ? (
          <p className="mt-3 rounded-2xl border border-line bg-elevated px-4 py-3 text-sm leading-6 text-muted">
            Restore before editing or adding movements. Restoring keeps the recorded ledger and does
            not reconfirm it.
          </p>
        ) : null}

        {editOpen && !current.is_archived ? (
          <form
            className="mt-4 rounded-2xl border border-line bg-elevated p-4"
            noValidate
            onSubmit={saveMetadata}
          >
            <h3 className="text-lg font-semibold text-ink">Edit goal details</h3>
            <DetailErrorSummary
              errors={editErrors}
              fieldIds={{
                name: "edit-name",
                target_amount: "edit-target",
                target_date: "edit-date",
              }}
              prefix="edit"
              summaryRef={editSummaryRef}
            />
            <div className="mt-3 grid gap-3 sm:grid-cols-2">
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="edit-name">
                  Goal name
                </label>
                <input
                  aria-describedby={editErrors.name ? "edit-name-error" : undefined}
                  aria-invalid={Boolean(editErrors.name)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="edit-name"
                  onChange={(event) =>
                    setEditDraft((draft) => ({ ...draft, name: event.target.value }))
                  }
                  value={editDraft.name}
                />
                <FieldError error={editErrors.name} id="edit-name-error" />
              </div>
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="edit-target">
                  Target amount
                </label>
                <input
                  aria-describedby={editErrors.target_amount ? "edit-target-error" : undefined}
                  aria-invalid={Boolean(editErrors.target_amount)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="edit-target"
                  inputMode="decimal"
                  onChange={(event) =>
                    setEditDraft((draft) => ({ ...draft, target_amount: event.target.value }))
                  }
                  value={editDraft.target_amount}
                />
                <FieldError error={editErrors.target_amount} id="edit-target-error" />
              </div>
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="edit-date">
                  Target date (optional)
                </label>
                <input
                  aria-describedby={editErrors.target_date ? "edit-date-error" : undefined}
                  aria-invalid={Boolean(editErrors.target_date)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="edit-date"
                  onChange={(event) =>
                    setEditDraft((draft) => ({ ...draft, target_date: event.target.value }))
                  }
                  placeholder="yyyy-mm-dd"
                  value={editDraft.target_date}
                />
                <FieldError error={editErrors.target_date} id="edit-date-error" />
              </div>
            </div>
            <div className="mt-3 flex gap-2">
              <button
                className="rounded-full bg-accent px-4 py-2 text-sm font-bold text-accent-ink disabled:opacity-60"
                disabled={busy || frozen}
                type="submit"
              >
                Save details
              </button>
              <button
                className="rounded-full border border-line px-4 py-2 text-sm font-bold text-muted"
                onClick={() => {
                  setEditOpen(false);
                  setEditBaselineVersion(null);
                }}
                type="button"
              >
                Cancel
              </button>
            </div>
          </form>
        ) : null}
      </section>

      <section className="rounded-[1.75rem] border border-line bg-surface p-5 card-shadow">
        <h2 className="text-2xl font-semibold text-ink">Movements</h2>
        <p className="mt-1 text-sm leading-6 text-muted">
          Contributions and withdrawals change the set-aside balance. Paid costs record money spent
          toward the purpose; choose whether it came from the reserve or outside it. Refunds reduce
          net paid and can be kept for the goal or not. Corrections add a reversal; history is never
          edited.
        </p>
        {entriesError ? (
          <div
            className="mt-4 rounded-2xl border border-warning-line bg-warning-soft px-4 py-3 text-sm leading-6 text-warning-ink"
            role="alert"
          >
            <p>
              {entriesError === "rate_limited"
                ? "Too many movement reads right now. Wait a few minutes, then reload. We did not sign you out."
                : "Your movements could not be read. That is not proof that none exist. Reload to try again."}
            </p>
            <Link
              className="mt-3 inline-flex rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink"
              href={recoveryHref()}
            >
              Reload movements
            </Link>
          </div>
        ) : entries.length === 0 ? (
          <p className="mt-4 rounded-2xl border border-line bg-elevated px-4 py-3 text-sm text-muted">
            No movements recorded yet.
          </p>
        ) : (
          <ol className="mt-4 grid gap-2">
            {entries.map((entry) => {
              const reversed = reversedIds.has(entry.id);
              return (
                <li
                  className="rounded-2xl border border-line bg-elevated px-4 py-3 text-sm text-ink"
                  key={entry.id}
                >
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <p className="font-semibold">
                      {entry.kind.replace("_", " ")} {formatMoney(entry.amount)}
                      {entry.source ? ` · ${entry.source}` : ""}
                      {entry.refund_retained === null
                        ? ""
                        : entry.refund_retained
                          ? " · retained"
                          : " · not retained"}
                    </p>
                    <time className="text-muted" dateTime={entry.recorded_at}>
                      {entry.occurred_on} · recorded {timestamp(entry.recorded_at)}
                    </time>
                  </div>
                  {entry.note ? <p className="mt-1 text-muted">{entry.note}</p> : null}
                  {entry.reverses_entry_id ? (
                    <p className="mt-1 text-muted">Reverses {entry.reverses_entry_id}</p>
                  ) : null}
                  {entry.kind !== "reversal" && !reversed && !current.is_archived ? (
                    <>
                      <button
                        className="mt-2 rounded-full border border-line px-3 py-1.5 text-sm font-bold text-ink disabled:opacity-60"
                        disabled={busy || frozen}
                        onClick={() => openReversal(entry)}
                        type="button"
                      >
                        Reverse this movement
                      </button>
                      {reversalTarget?.id === entry.id ? (
                        <ReversalForm
                          busy={busy}
                          draft={reversalDraft}
                          errors={reversalErrors}
                          frozen={frozen}
                          idPrefix={entry.id}
                          onCancel={() => setReversalTarget(null)}
                          onDraftChange={setReversalDraft}
                          onSubmit={submitReversal}
                          submitLabel="Confirm reversal"
                          summaryRef={reversalSummaryRef}
                        />
                      ) : null}
                    </>
                  ) : null}
                  {reversed ? (
                    <p className="mt-1 font-semibold text-muted">Already reversed</p>
                  ) : null}
                </li>
              );
            })}
          </ol>
        )}
        {!entriesError && nextCursor ? (
          <button
            className="mt-3 rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
            disabled={busy || frozen}
            onClick={loadMore}
            type="button"
          >
            Load more movements
          </button>
        ) : null}

        {!current.is_archived && !entriesError && !recoveryBlocked ? (
          <form
            className="mt-5 rounded-2xl border border-line bg-elevated p-4"
            noValidate
            onSubmit={submitEntry}
          >
            <h3 className="text-lg font-semibold text-ink">Add a movement</h3>
            <DetailErrorSummary
              errors={entryErrors}
              fieldIds={{
                amount: "entry-amount",
                occurred_on: "entry-date",
                source: "entry-source",
                refund_retained: "entry-retained",
                note: "entry-note",
                kind: "entry-kind",
              }}
              prefix="entry"
              summaryRef={entrySummaryRef}
            />
            <div className="mt-3 grid gap-3 sm:grid-cols-2">
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="entry-kind">
                  Movement type
                </label>
                <select
                  aria-describedby={entryErrors.kind ? "entry-kind-error" : undefined}
                  aria-invalid={Boolean(entryErrors.kind)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="entry-kind"
                  onChange={(event) =>
                    setEntryDraft((draft) => ({
                      ...draft,
                      kind: event.target.value as GoalEntryKind,
                      source: "",
                      refund_retained: "",
                    }))
                  }
                  value={entryDraft.kind}
                >
                  <option value="contribution">Contribution</option>
                  <option value="withdrawal">Withdrawal</option>
                  {current.goal_kind === "planned_expense" ? (
                    <>
                      <option value="paid_cost">Paid cost</option>
                      <option value="refund">Refund</option>
                    </>
                  ) : null}
                </select>
                <FieldError error={entryErrors.kind} id="entry-kind-error" />
              </div>
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="entry-amount">
                  Amount
                </label>
                <input
                  aria-describedby={entryErrors.amount ? "entry-amount-error" : undefined}
                  aria-invalid={Boolean(entryErrors.amount)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="entry-amount"
                  inputMode="decimal"
                  {...field("amount")}
                />
                <FieldError error={entryErrors.amount} id="entry-amount-error" />
              </div>
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="entry-date">
                  Occurred on
                </label>
                <input
                  aria-describedby={entryErrors.occurred_on ? "entry-date-error" : undefined}
                  aria-invalid={Boolean(entryErrors.occurred_on)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="entry-date"
                  {...field("occurred_on")}
                />
                <FieldError error={entryErrors.occurred_on} id="entry-date-error" />
              </div>
              {entryDraft.kind === "paid_cost" ? (
                <div>
                  <label className="block text-sm font-semibold text-ink" htmlFor="entry-source">
                    Paid from
                  </label>
                  <select
                    aria-describedby={entryErrors.source ? "entry-source-error" : undefined}
                    aria-invalid={Boolean(entryErrors.source)}
                    className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                    disabled={busy || frozen}
                    id="entry-source"
                    {...field("source")}
                  >
                    <option value="">Choose</option>
                    <option value="reserve">The goal reserve</option>
                    <option value="outside">Outside the reserve</option>
                  </select>
                  <FieldError error={entryErrors.source} id="entry-source-error" />
                </div>
              ) : null}
              {entryDraft.kind === "refund" ? (
                <div>
                  <label className="block text-sm font-semibold text-ink" htmlFor="entry-retained">
                    Refund kept for this goal?
                  </label>
                  <select
                    aria-describedby={
                      entryErrors.refund_retained ? "entry-retained-error" : undefined
                    }
                    aria-invalid={Boolean(entryErrors.refund_retained)}
                    className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                    disabled={busy || frozen}
                    id="entry-retained"
                    {...field("refund_retained")}
                  >
                    <option value="">Choose</option>
                    <option value="true">Yes, retained</option>
                    <option value="false">No, not retained</option>
                  </select>
                  <FieldError error={entryErrors.refund_retained} id="entry-retained-error" />
                </div>
              ) : null}
              <div className="sm:col-span-2">
                <label className="block text-sm font-semibold text-ink" htmlFor="entry-note">
                  Note (optional)
                </label>
                <input
                  aria-describedby={entryErrors.note ? "entry-note-error" : undefined}
                  aria-invalid={Boolean(entryErrors.note)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2"
                  disabled={busy || frozen}
                  id="entry-note"
                  {...field("note")}
                />
                <FieldError error={entryErrors.note} id="entry-note-error" />
              </div>
            </div>
            <button
              className="mt-3 rounded-full bg-accent px-4 py-2 text-sm font-bold text-accent-ink disabled:opacity-60"
              disabled={busy || frozen}
              type="submit"
            >
              {busy ? "Saving…" : "Record movement"}
            </button>
          </form>
        ) : null}
      </section>
    </div>
  );
}
