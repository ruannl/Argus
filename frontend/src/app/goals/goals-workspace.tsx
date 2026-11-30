"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState, useTransition } from "react";
import type { FormEvent, RefObject } from "react";

import { goalMeaningLabel, hasGoalErrors, validateGoalDraft } from "@/lib/goal-contract";
import type {
  Goal,
  GoalDraft,
  GoalEntryFieldErrors,
  GoalFieldErrors,
  GoalKind,
  GoalPage,
} from "@/lib/goal-contract";
import { goalHref } from "@/lib/goal-return";
import type { GoalListStatus } from "@/lib/goal-return";
import { formatMoney } from "@/lib/money-format";
import {
  archiveGoalAction,
  createGoalAction,
  loadGoalAction,
  restoreGoalAction,
} from "@/lib/server/goal-actions";
import type { GoalActionFailureKind } from "@/lib/server/goal-actions";

type RecoveryState =
  { kind: "none" } | { kind: "found"; goal: Goal } | { kind: "missing" } | { kind: "unavailable" };

type GoalFailure = {
  ok: false;
  kind: GoalActionFailureKind;
  message: string;
  fieldErrors?: GoalFieldErrors | GoalEntryFieldErrors;
};

const IDEAS: ReadonlyArray<{
  key: string;
  label: string;
  kind: GoalKind;
  name: string;
}> = [
  { key: "emergency", label: "Emergency buffer", kind: "reserve", name: "Emergency buffer" },
  { key: "education", label: "Education", kind: "planned_expense", name: "Education" },
  { key: "purchase", label: "Planned purchase", kind: "planned_expense", name: "Planned purchase" },
  { key: "holiday", label: "Holiday", kind: "planned_expense", name: "Holiday" },
];

function emptyDraft(kind: GoalKind = "reserve"): GoalDraft {
  return {
    goal_kind: kind,
    name: "",
    target_amount: "",
    target_date: "",
    set_aside_amount: "0.00",
    paid_amount: "0.00",
    opening_date: new Date().toISOString().slice(0, 10),
  };
}

function formatTimestamp(value: string): string {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) {
    return value;
  }

  return new Intl.DateTimeFormat("en-ZA", {
    dateStyle: "medium",
    timeStyle: "short",
    timeZone: "Africa/Johannesburg",
  }).format(date);
}

function fieldId(prefix: string, field: string): string {
  return `${prefix}-${field}`;
}

function ErrorSummary({
  errors,
  prefix,
  fieldIds,
  summaryRef,
}: {
  errors: GoalFieldErrors;
  prefix: string;
  fieldIds: Partial<Record<keyof GoalFieldErrors, string>>;
  summaryRef: RefObject<HTMLDivElement | null>;
}) {
  const entries = Object.entries(errors) as Array<[keyof GoalFieldErrors, string]>;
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
          const targetId = fieldIds[field] ?? fieldId(prefix, field);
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

function GoalCard({
  goal,
  busy,
  onArchive,
  onRestore,
}: {
  goal: Goal;
  busy: boolean;
  onArchive: () => void;
  onRestore: () => void;
}) {
  const planned = goal.goal_kind === "planned_expense";

  return (
    <article className="rounded-[1.75rem] border border-line bg-surface p-5 card-shadow">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h3 className="text-xl font-semibold text-ink">{goal.name}</h3>
          <p className="mt-1 text-sm font-semibold text-muted">
            {goalMeaningLabel(goal.goal_kind)}
          </p>
        </div>
        <p className="rounded-full border border-line px-3 py-1 text-sm font-semibold text-ink">
          {goal.target_reached ? "Target reached" : "Target not yet reached"}
        </p>
      </div>

      <dl className="mt-4 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        <div>
          <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">Target</dt>
          <dd className="text-lg font-semibold text-ink">{formatMoney(goal.target_amount)}</dd>
        </div>
        <div>
          <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
            Money still set aside
          </dt>
          <dd className="text-lg font-semibold text-ink">{formatMoney(goal.set_aside_amount)}</dd>
        </div>
        {planned ? (
          <div>
            <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
              Net costs already paid
            </dt>
            <dd className="text-lg font-semibold text-ink">{formatMoney(goal.paid_amount)}</dd>
          </div>
        ) : null}
        <div>
          <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
            {planned ? "Funded toward the target" : "Progress"}
          </dt>
          <dd className="text-lg font-semibold text-ink">{formatMoney(goal.progress_amount)}</dd>
        </div>
        <div>
          <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
            Remaining
          </dt>
          <dd className="text-lg font-semibold text-ink">{formatMoney(goal.remaining_amount)}</dd>
        </div>
        <div>
          <dt className="text-xs font-semibold tracking-[0.08em] text-muted uppercase">
            Target date
          </dt>
          <dd className="text-lg font-semibold text-ink">
            {goal.target_date ?? "No date — this is optional"}
          </dd>
        </div>
      </dl>

      <p className="mt-4 text-sm leading-6 text-muted">
        {goal.last_recorded_at ? (
          <>
            Last movement recorded{" "}
            <time dateTime={goal.last_recorded_at}>{formatTimestamp(goal.last_recorded_at)}</time>.
          </>
        ) : (
          "No movements recorded yet."
        )}
        {goal.target_date
          ? " The date is an aim only; Argus does not forecast a savings schedule or close the goal automatically."
          : " No date is required."}
        {planned
          ? " Funded progress is not available savings; only the still set-aside amount is money held."
          : " Using money from a reserve when needed is not treated as failure."}
      </p>

      <div className="mt-4 flex flex-wrap gap-2">
        <Link
          className="rounded-full bg-accent px-4 py-2 text-sm font-bold text-accent-ink"
          href={`/goals/${goal.id}`}
        >
          Open goal and movements
        </Link>
        {goal.is_archived ? (
          <button
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
            disabled={busy}
            onClick={onRestore}
            type="button"
          >
            {busy ? "Working…" : "Restore goal"}
          </button>
        ) : (
          <button
            className="rounded-full border border-warning-line px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={busy}
            onClick={onArchive}
            type="button"
          >
            {busy ? "Working…" : "Archive"}
          </button>
        )}
      </div>
      {goal.is_archived ? (
        <p className="mt-3 text-sm leading-6 text-muted">
          Restoring keeps the ledger and movement times. It does not reconfirm or verify them.
          Restore before adding movements.
        </p>
      ) : null}
    </article>
  );
}

function RecoveryPanel({
  recovery,
  recoverId,
  busy,
  onRetrieve,
  onRetryCreate,
  onClose,
}: {
  recovery: RecoveryState;
  recoverId: string | null;
  busy: boolean;
  onRetrieve: () => void;
  onRetryCreate: (id: string) => void;
  onClose: () => void;
}) {
  if (recoverId === null || recovery.kind === "none") {
    return null;
  }

  return (
    <section
      aria-labelledby="goal-recovery-title"
      className="mt-6 rounded-[1.75rem] border border-line bg-elevated p-5"
    >
      <h2 className="text-xl font-semibold text-ink" id="goal-recovery-title">
        Stored values now
      </h2>
      {recovery.kind === "found" ? (
        <>
          <p className="mt-2 text-sm leading-6 text-muted">
            This is the current stored goal at this reference, revision {recovery.goal.version}. It
            is not proof that an earlier save attempt succeeded.
          </p>
          <dl className="mt-3 grid gap-2 text-sm text-ink sm:grid-cols-2">
            <div>
              <dt className="font-semibold">Name</dt>
              <dd>{recovery.goal.name}</dd>
            </div>
            <div>
              <dt className="font-semibold">Still set aside</dt>
              <dd>{formatMoney(recovery.goal.set_aside_amount)}</dd>
            </div>
            <div>
              <dt className="font-semibold">Archived</dt>
              <dd>{recovery.goal.is_archived ? "Yes" : "No"}</dd>
            </div>
            <div>
              <dt className="font-semibold">Last movement recorded</dt>
              <dd>
                {recovery.goal.last_recorded_at ? (
                  <time dateTime={recovery.goal.last_recorded_at}>
                    {formatTimestamp(recovery.goal.last_recorded_at)}
                  </time>
                ) : (
                  "No movements"
                )}
              </dd>
            </div>
          </dl>
        </>
      ) : null}
      {recovery.kind === "missing" ? (
        <p className="mt-2 text-sm leading-6 text-muted" role="status">
          No goal is currently visible at this reference; the earlier save may still be in flight.
          Argus will not claim the save failed.
        </p>
      ) : null}
      {recovery.kind === "unavailable" ? (
        <p className="mt-2 text-sm leading-6 text-muted" role="status">
          The stored values could not be read. That does not prove this save failed or that the
          session expired.
        </p>
      ) : null}
      <div className="mt-4 flex flex-wrap gap-2">
        <button
          className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
          disabled={busy}
          onClick={onRetrieve}
          type="button"
        >
          {busy ? "Retrieving…" : "Retrieve stored values"}
        </button>
        {recovery.kind === "missing" ? (
          <button
            className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink disabled:opacity-60"
            disabled={busy}
            onClick={() => onRetryCreate(recoverId)}
            type="button"
          >
            Create with this same reference
          </button>
        ) : null}
        <button
          className="rounded-full border border-line px-4 py-2 text-sm font-bold text-muted"
          onClick={onClose}
          type="button"
        >
          Close recovery
        </button>
      </div>
    </section>
  );
}

export default function GoalsWorkspace({
  initialPage,
  status,
  cursor,
  recoverId,
  recovery,
}: {
  initialPage: GoalPage;
  status: GoalListStatus;
  cursor: string | null;
  recoverId: string | null;
  recovery: RecoveryState;
}) {
  const router = useRouter();
  const [busy, startTransition] = useTransition();
  const [createDraft, setCreateDraft] = useState<GoalDraft>(emptyDraft());
  const [createErrors, setCreateErrors] = useState<GoalFieldErrors>({});
  const [message, setMessage] = useState<{ tone: "status" | "error"; text: string } | null>(null);
  const [uncertain, setUncertain] = useState<{ id: string; message: string } | null>(null);
  const [retryCreateId, setRetryCreateId] = useState<string | null>(null);
  const [recoveryNotice, setRecoveryNotice] = useState<string | null>(null);
  const [savedRows, setSavedRows] = useState<Record<string, Goal>>({});
  const createSummaryRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (hasGoalErrors(createErrors)) {
      createSummaryRef.current?.focus();
    }
  }, [createErrors]);

  const frozen = uncertain !== null;
  const displayItems = mergeGoalRows(initialPage.items, savedRows, status);

  function setRecovery(id: string) {
    window.history.replaceState(null, "", goalHref({ recover: id, status, cursor }));
  }

  function clearRecovery() {
    if (recoverId !== null || window.location.search.includes("recover=")) {
      window.history.replaceState(null, "", goalHref({ status, cursor }));
    }
  }

  function runMutation<T extends Goal>(
    call: () => Promise<{ ok: true; value: T } | GoalFailure>,
    options: {
      recoverId: string;
      onSuccess?: (value: T) => void;
      onFailure?: (failure: GoalFailure) => void;
    },
  ) {
    startTransition(async () => {
      let result: { ok: true; value: T } | GoalFailure;
      try {
        result = await call();
      } catch {
        setRecovery(options.recoverId);
        setUncertain({
          id: options.recoverId,
          message: "The save outcome is uncertain. Retrieve stored values before trying again.",
        });
        setMessage(null);
        return;
      }

      if (result.ok) {
        setSavedRows((current) => ({ ...current, [result.value.id]: result.value }));
        setUncertain(null);
        setMessage({ tone: "status", text: "Saved. The returned stored values are shown." });
        options.onSuccess?.(result.value);
        clearRecovery();
        router.refresh();
        return;
      }

      if (result.kind === "unknown_outcome") {
        setRecovery(options.recoverId);
        setUncertain({ id: options.recoverId, message: result.message });
        setMessage(null);
        return;
      }

      if (result.kind === "version_conflict" || result.kind === "goal_exists") {
        setRecovery(options.recoverId);
      }
      options.onFailure?.(result);
      setMessage({ tone: "error", text: result.message });
    });
  }

  function retrieve(id: string) {
    startTransition(async () => {
      const result = await loadGoalAction(id);
      if (result.ok) {
        setUncertain(null);
        setRecoveryNotice(`Stored values now at revision ${result.value.version}.`);
      } else if (result.kind === "not_found") {
        setUncertain(null);
        setRecoveryNotice(
          "No goal is currently visible at this reference; the earlier save may still be in flight.",
        );
      } else {
        setRecoveryNotice(result.message);
      }
      router.refresh();
    });
  }

  function retryWithReference(id: string | null) {
    if (id === null) {
      return;
    }
    setRetryCreateId(id);
    setUncertain(null);
    setRecoveryNotice(
      "The retained reference is active for the create form. Submitting uses this same reference; if the earlier save arrives later, Argus reads it back instead of creating a duplicate. Close recovery to start a different goal.",
    );
    document.getElementById("create-name")?.focus();
  }

  function submitCreate(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const errors = validateGoalDraft(createDraft);
    setCreateErrors(errors);
    if (hasGoalErrors(errors)) {
      return;
    }

    const id = retryCreateId ?? crypto.randomUUID();
    setRetryCreateId(id);
    setRecovery(id);
    runMutation(() => createGoalAction({ id, draft: createDraft }), {
      recoverId: id,
      onSuccess: () => {
        setCreateDraft(emptyDraft());
        setCreateErrors({});
        setRetryCreateId(null);
      },
      onFailure: (failure) => {
        if (failure.fieldErrors) {
          setCreateErrors(failure.fieldErrors as GoalFieldErrors);
        }
        if (failure.kind === "invalid_input") {
          setRetryCreateId(null);
        }
      },
    });
  }

  function archive(goal: Goal) {
    setRecovery(goal.id);
    runMutation(() => archiveGoalAction({ id: goal.id, expectedVersion: goal.version }), {
      recoverId: goal.id,
      onSuccess: () => setMessage({ tone: "status", text: "Goal archived." }),
    });
  }

  function restore(goal: Goal) {
    setRecovery(goal.id);
    runMutation(() => restoreGoalAction({ id: goal.id, expectedVersion: goal.version }), {
      recoverId: goal.id,
      onSuccess: () =>
        setMessage({
          tone: "status",
          text: "Goal restored. The recorded movements and times were not reconfirmed.",
        }),
    });
  }

  function setCreateField(field: keyof GoalDraft, value: string) {
    setCreateDraft((current) => ({ ...current, [field]: value }));
  }

  return (
    <div className="mt-6">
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
        <section
          aria-labelledby="goal-uncertain-title"
          className="mt-4 rounded-[1.75rem] border border-warning-line bg-warning-soft p-5"
        >
          <h2 className="text-xl font-semibold text-warning-ink" id="goal-uncertain-title">
            The save outcome is uncertain
          </h2>
          <p className="mt-2 text-sm leading-6 text-warning-ink" role="alert">
            {uncertain.message}
          </p>
          <p className="mt-1 text-sm leading-6 text-warning-ink">
            Keep this reference. Retrieve the stored values before trying again; Argus will not
            automatically repeat the save or generate a new goal identity.
          </p>
          <button
            className="mt-3 rounded-full border border-warning-line bg-surface px-4 py-2 text-sm font-bold text-warning-ink disabled:opacity-60"
            disabled={busy}
            onClick={() => retrieve(uncertain.id)}
            type="button"
          >
            {busy ? "Retrieving…" : "Retrieve stored values"}
          </button>
        </section>
      ) : null}

      {recoveryNotice ? (
        <p
          aria-live="polite"
          className="mt-4 rounded-2xl border border-line bg-elevated px-5 py-4 text-sm leading-6 text-ink"
          role="status"
        >
          {recoveryNotice}
        </p>
      ) : null}

      <RecoveryPanel
        busy={busy}
        onClose={() => {
          setRecoveryNotice(null);
          setRetryCreateId(null);
          clearRecovery();
          router.refresh();
        }}
        onRetrieve={() => recoverId && retrieve(recoverId)}
        onRetryCreate={retryWithReference}
        recoverId={recoverId}
        recovery={recovery}
      />

      <nav aria-label="Goal lists" className="mt-6 flex flex-wrap items-center gap-2">
        <Link
          aria-current={status === "active" ? "page" : undefined}
          className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink aria-[current=page]:bg-accent aria-[current=page]:text-accent-ink"
          href={goalHref({ status: "active", recover: recoverId })}
        >
          Active goals
        </Link>
        <Link
          aria-current={status === "archived" ? "page" : undefined}
          className="rounded-full border border-line px-4 py-2 text-sm font-bold text-ink aria-[current=page]:bg-accent aria-[current=page]:text-accent-ink"
          href={goalHref({ status: "archived", recover: recoverId })}
        >
          Archived goals
        </Link>
        <span className="ml-auto text-sm text-muted">
          {displayItems.length} shown
          {cursor ? " · later page" : ""}
        </span>
      </nav>

      {displayItems.length === 0 ? (
        <p className="mt-6 rounded-2xl border border-line bg-surface px-5 py-6 text-base leading-7 text-muted">
          {status === "archived"
            ? "No archived goals yet."
            : "No active goals yet. Create one below, or restore an archived goal."}
        </p>
      ) : (
        <div className="mt-4 grid gap-4">
          {displayItems.map((goal) => (
            <GoalCard
              busy={busy}
              goal={goal}
              key={goal.id}
              onArchive={() => archive(goal)}
              onRestore={() => restore(goal)}
            />
          ))}
        </div>
      )}

      {initialPage.next_cursor ? (
        <p className="mt-4">
          <Link
            className="inline-flex rounded-full border border-line px-4 py-2 text-sm font-bold text-ink"
            href={goalHref({ status, cursor: initialPage.next_cursor, recover: recoverId })}
          >
            Next page
          </Link>
        </p>
      ) : null}

      <section
        aria-labelledby="goal-create-title"
        className="mt-8 rounded-[2rem] border border-line bg-surface p-5 card-shadow sm:p-6"
      >
        <h2 className="text-2xl font-semibold text-ink" id="goal-create-title">
          Create a goal
        </h2>
        <p className="mt-1 max-w-3xl text-sm leading-6 text-muted">
          Choose a meaning and your own name, target and optional date. The opening amounts become
          the first ledger movements; later changes are added as contributions, withdrawals, paid
          costs or refunds on the goal page. Ideas only suggest a name and meaning.
        </p>
        {retryCreateId ? (
          <p
            className="mt-2 rounded-2xl border border-line bg-elevated px-4 py-3 text-sm leading-6 text-ink"
            role="status"
          >
            A retained recovery reference is active for this create. Submitting uses that same
            reference. Close recovery to start a different goal.
          </p>
        ) : null}
        <div className="mt-3 flex flex-wrap gap-2">
          {IDEAS.map((idea) => (
            <button
              className="rounded-full border border-line px-3 py-1.5 text-sm font-semibold text-ink"
              key={idea.key}
              onClick={() => {
                setCreateDraft((current) => ({
                  ...current,
                  goal_kind: idea.kind,
                  name: idea.name,
                  paid_amount: idea.kind === "reserve" ? "0.00" : current.paid_amount,
                }));
              }}
              type="button"
            >
              {idea.label}
            </button>
          ))}
          <button
            className="rounded-full border border-line px-3 py-1.5 text-sm font-semibold text-muted"
            onClick={() => setCreateDraft((current) => ({ ...current, name: "" }))}
            type="button"
          >
            Custom goal
          </button>
        </div>

        <form className="mt-5" noValidate onSubmit={submitCreate}>
          <ErrorSummary
            errors={createErrors}
            fieldIds={{
              name: "create-name",
              target_amount: "create-target",
              target_date: "create-date",
              set_aside_amount: "create-set-aside",
              paid_amount: "create-paid",
              opening_date: "create-opening-date",
            }}
            prefix="create"
            summaryRef={createSummaryRef}
          />
          <fieldset className="mt-4">
            <legend className="text-sm font-semibold text-ink">What does this goal measure?</legend>
            <div className="mt-2 grid gap-2 sm:grid-cols-2">
              <label className="flex gap-2 rounded-2xl border border-line bg-elevated px-4 py-3 text-sm text-ink">
                <input
                  checked={createDraft.goal_kind === "reserve"}
                  name="goal-kind"
                  onChange={() =>
                    setCreateDraft((current) => ({
                      ...current,
                      goal_kind: "reserve",
                      paid_amount: "0.00",
                    }))
                  }
                  type="radio"
                  value="reserve"
                />
                <span>
                  <span className="block font-semibold">Reserve</span>
                  Money still set aside, such as an emergency buffer.
                </span>
              </label>
              <label className="flex gap-2 rounded-2xl border border-line bg-elevated px-4 py-3 text-sm text-ink">
                <input
                  checked={createDraft.goal_kind === "planned_expense"}
                  name="goal-kind"
                  onChange={() =>
                    setCreateDraft((current) => ({ ...current, goal_kind: "planned_expense" }))
                  }
                  type="radio"
                  value="planned_expense"
                />
                <span>
                  <span className="block font-semibold">Planned expense</span>
                  Money still set aside plus net costs already paid toward the purpose.
                </span>
              </label>
            </div>
            <FieldError
              error={createErrors.goal_kind}
              id={`${fieldId("create", "goal_kind")}-error`}
            />
          </fieldset>

          <div className="mt-4 grid gap-4 sm:grid-cols-2">
            <div>
              <label className="block text-sm font-semibold text-ink" htmlFor="create-name">
                Goal name
              </label>
              <input
                aria-describedby={`${fieldId("create", "name")}-error`}
                aria-invalid={Boolean(createErrors.name)}
                className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                id="create-name"
                onChange={(event) => setCreateField("name", event.target.value)}
                required
                value={createDraft.name}
              />
              <FieldError error={createErrors.name} id={`${fieldId("create", "name")}-error`} />
            </div>
            <div>
              <label className="block text-sm font-semibold text-ink" htmlFor="create-target">
                Target amount (ZAR)
              </label>
              <input
                aria-describedby={`${fieldId("create", "target_amount")}-error`}
                aria-invalid={Boolean(createErrors.target_amount)}
                className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                id="create-target"
                inputMode="decimal"
                onChange={(event) => setCreateField("target_amount", event.target.value)}
                required
                value={createDraft.target_amount}
              />
              <FieldError
                error={createErrors.target_amount}
                id={`${fieldId("create", "target_amount")}-error`}
              />
            </div>
            <div>
              <label className="block text-sm font-semibold text-ink" htmlFor="create-date">
                Target date (optional)
              </label>
              <input
                aria-describedby={`${fieldId("create", "target_date")}-error`}
                aria-invalid={Boolean(createErrors.target_date)}
                className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                id="create-date"
                onChange={(event) => setCreateField("target_date", event.target.value)}
                placeholder="yyyy-mm-dd"
                value={createDraft.target_date}
              />
              <FieldError
                error={createErrors.target_date}
                id={`${fieldId("create", "target_date")}-error`}
              />
            </div>
          </div>

          <fieldset className="mt-4">
            <legend className="text-sm font-semibold text-ink">Opening ledger movements</legend>
            <div className="mt-2">
              <label className="block text-sm font-semibold text-ink" htmlFor="create-opening-date">
                Opening movement date
              </label>
              <input
                aria-describedby={`${fieldId("create", "opening_date")}-error`}
                aria-invalid={Boolean(createErrors.opening_date)}
                className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                id="create-opening-date"
                onChange={(event) => setCreateField("opening_date", event.target.value)}
                placeholder="yyyy-mm-dd"
                value={createDraft.opening_date ?? ""}
              />
              <FieldError
                error={createErrors.opening_date}
                id={`${fieldId("create", "opening_date")}-error`}
              />
            </div>
            <div className="mt-2 grid gap-4 sm:grid-cols-2">
              <div>
                <label className="block text-sm font-semibold text-ink" htmlFor="create-set-aside">
                  Opening money still set aside
                </label>
                <input
                  aria-describedby={`${fieldId("create", "set_aside_amount")}-error`}
                  aria-invalid={Boolean(createErrors.set_aside_amount)}
                  className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                  id="create-set-aside"
                  inputMode="decimal"
                  onChange={(event) => setCreateField("set_aside_amount", event.target.value)}
                  required
                  value={createDraft.set_aside_amount}
                />
                <FieldError
                  error={createErrors.set_aside_amount}
                  id={`${fieldId("create", "set_aside_amount")}-error`}
                />
              </div>
              {createDraft.goal_kind === "planned_expense" ? (
                <div>
                  <label className="block text-sm font-semibold text-ink" htmlFor="create-paid">
                    Opening costs already paid from outside
                  </label>
                  <input
                    aria-describedby={`${fieldId("create", "paid_amount")}-error`}
                    aria-invalid={Boolean(createErrors.paid_amount)}
                    className="mt-1 w-full rounded-2xl border border-line bg-surface px-4 py-2 text-base text-ink"
                    id="create-paid"
                    inputMode="decimal"
                    onChange={(event) => setCreateField("paid_amount", event.target.value)}
                    required
                    value={createDraft.paid_amount}
                  />
                  <FieldError
                    error={createErrors.paid_amount}
                    id={`${fieldId("create", "paid_amount")}-error`}
                  />
                </div>
              ) : (
                <p className="rounded-2xl border border-line bg-elevated px-4 py-3 text-sm leading-6 text-muted">
                  A reserve counts only money still set aside. Money you use from it is recorded as
                  a withdrawal and is not treated as failure.
                </p>
              )}
            </div>
          </fieldset>

          <p className="mt-4 max-w-3xl text-sm leading-6 text-muted">
            Argus records your statements. It does not move money, cannot verify a bank balance and
            cannot detect the same money being counted in two goals. Every later movement is kept in
            the timeline and is never silently edited.
          </p>

          <button
            className="mt-4 inline-flex rounded-full bg-accent px-5 py-2.5 text-sm font-bold text-accent-ink disabled:opacity-60"
            disabled={busy || frozen}
            type="submit"
          >
            {busy ? "Saving…" : "Create goal"}
          </button>
        </form>
      </section>
    </div>
  );
}

function mergeGoalRows(
  rows: Goal[],
  overlay: Record<string, Goal>,
  status: GoalListStatus,
): Goal[] {
  const seen = new Set(rows.map((goal) => goal.id));
  const merged = rows.map((goal) => {
    const saved = overlay[goal.id];
    return saved && BigInt(saved.version) > BigInt(goal.version) ? saved : goal;
  });
  for (const goal of Object.values(overlay)) {
    if (seen.has(goal.id)) {
      continue;
    }
    if ((status === "active" && !goal.is_archived) || (status === "archived" && goal.is_archived)) {
      merged.push(goal);
    }
  }

  return merged;
}
