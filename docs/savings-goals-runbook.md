# Savings goals runbook

Customer-confirmed ZAR goals with an immutable movement ledger in the
authenticated finance workspace. Argus records a customer's statements; it does
not move money, verify a bank balance, or detect the same money being counted in
more than one goal.

## Meaning and ledger rules

- A **reserve** goal records contributions and withdrawals. Its set-aside
  balance is money still held. Money used from it is recorded as a withdrawal
  and is not treated as failure.
- A **planned-expense** goal also records paid costs and refunds. A paid cost
  records whether it came from the goal reserve or from outside it. A refund
  records whether the customer retained it for the goal.
- Set-aside balance = contributions − withdrawals + retained refunds −
  reserve-funded paid costs, with reversals applied. Net paid = paid costs −
  all refunds. Funding progress = set-aside + net paid.
- Remaining = `max(target − progress, 0)`. Over-target amounts stay visible.
  Target reached is recalculated and reverses when progress falls below target.
- A withdrawal or reserve-funded payment that would make set-aside negative is
  rejected. A refund that would make net paid negative is rejected. A reserve
  cannot contain paid costs or refunds.
- The ledger is the only source of amounts. There is no direct balance edit.
  Opening amounts are recorded as the first movements.
- Movements are immutable. A correction appends one reversal of one original
  entry; an entry can be reversed once and a reversal cannot itself be reversed.
- A target date is an optional aim, not expiry or a forecast. Passing it changes
  nothing automatically. Ideas suggest only a neutral name and meaning.

## HTTP surface

All routes use the trusted-frontend application secret, an independently
authorized verified subscriber session, forced row-level security, owner
predicates and the customer's finance rate bucket. Unknown and foreign ids both
return `404 {"error":"not_found"}`. Responses use `Cache-Control: no-store`.

| Method and path | Contract |
| --- | --- |
| `GET /v1/finance/goals?status=active\|archived&cursor=...` | Default active; fixed page size 25; ascending creation order. |
| `GET /v1/finance/goals/{id}` | Current owned goal with derived totals and last recorded time. |
| `POST /v1/finance/goals` | Metadata plus optional `opening {set_aside_amount, paid_amount, occurred_on}`; a reused owned identity returns `409 goal_exists`. |
| `PATCH /v1/finance/goals/{id}` | Full metadata (`name`, `target_amount`, `target_date`, `expected_version`); no amount fields. |
| `POST /v1/finance/goals/{id}/archive` and `/restore` | Require `expected_version`; version before state. |
| `GET /v1/finance/goals/{id}/entries?cursor=...` | Fixed page size 25, ordered by occurrence date, recorded time and id. |
| `POST /v1/finance/goals/{id}/entries` | Requires client `id`, `kind`, exact `amount`, `occurred_on`, `expected_version`; `source` for paid costs and `refund_retained` for refunds; optional note. Duplicate identity returns `409 entry_exists`. |
| `POST /v1/finance/goals/{id}/entries/{entryId}/reverse` | Requires a new reversal `id`, `occurred_on`, `expected_version`; appends one reversal. |

Canonical goal row: `id`, `goal_kind`, `name`, `currency`, `target_amount`,
`target_date`, `set_aside_amount`, `paid_amount`, `progress_amount`,
`remaining_amount`, `target_reached`, `last_recorded_at`, `is_archived`,
`archived_at`, `version`, `created_at`, `updated_at`.

Canonical entry: `id`, `kind`, `amount`, `source`, `refund_retained`,
`occurred_on`, `note`, `reverses_entry_id`, `reversed`, `recorded_at`. The
`reversed` flag is derived from the ledger and is true even when the reversal
row is on a later timeline page; a reversal entry is never itself reversed.
Money inputs are strings with 1–16 whole digits and one or two optional
decimals; no sign, grouping, whitespace, exponent, JSON number or silent
rounding. Versions are positive base-10 bigint strings. Bodies are capped at
16 KiB of actual reads and must reject unknown, duplicate or wrong-typed
members.

Errors: `400 invalid_request|insufficient_set_aside|refund_exceeds_paid|reversal_invalid`,
bodyless `403`, `401 unauthorized`, `404 not_found`,
`409 version_conflict|goal_exists|goal_archived|goal_busy|entry_exists|entry_already_reversed`,
`413 request_too_large`, `429 rate_limited`, sanitized `500 internal_server_error`.

## Storage and maintenance

`savings_goals` holds metadata only. `savings_goal_entries` is the immutable
ledger with a composite `(customer_id,id)` key, a composite goal foreign key,
typed checks, a timeline index and a unique one-reversal-per-entry index.
Runtime may read and insert entries but cannot update or delete them. The goal
row revision advances on every movement, reversal, metadata edit and lifecycle
change.

Migration prefix 14 adds the ledger table and its own forced-RLS policies and
grants, and backfills existing prefix-13 totals into opening contribution and
outside-funded paid-cost entries before removing the old amount columns.
Prefix-11/12/13 inventories stay frozen; prefix-13 validation understands the
pre-ledger goal shape so it can be upgraded. Apply migrations only through the
maintenance coordinator; ordinary startup refuses an outdated prefix, missing
proof, grant drift or schema drift. Never run bare `dotnet ef database update`,
disable RLS, grant runtime ownership or rewrite migration history.

## Customer interaction and recovery

1. Create a goal with a name, meaning, target, optional aim date and opening
   amounts. Opening amounts become ledger movements.
2. Open the goal to see the derived summary and timeline.
3. Add contributions, withdrawals, paid costs (reserve or outside) and refunds
   (retained or not) with an occurrence date and optional note.
4. Correct a mistake by reversing the original movement. Both remain visible.
5. Edit metadata separately from movements. Archive removes the goal from
   active tracking; restore keeps the ledger and movement times and requires no
   reconfirmation. Archived goals are movement-edit locked until restored.

The goal URL carries only the goal UUID and an optional recovery locator. An
uncertain append uses `recover=<entry-id>`; an uncertain reversal uses
`recover=<reversal-id>&reverse=<original-entry-id>` so both the retained
identity and its target survive reload and sign-in. The movement timeline URL
carries only a cursor. Names, amounts, notes, dates, customer ids, sessions and
secrets never enter the URL, local storage or session storage. If a save
outcome is uncertain, keep the same goal or entry reference, retrieve the
current timeline/current state, and do not generate a replacement identity. A
missing row is not proof an in-flight create failed. A successful save followed
by a failed refresh still shows the returned row with a refresh warning rather
than changing the write outcome.

Sign-in recovery preserves only a validated same-origin `/goals` link. A list
link may carry `recover`, `status` and `cursor`; a detail link may carry
`recover` and, only with it, `reverse`. External, protocol-relative, malformed
and extra/private return data falls back to the ordinary login destination.

## Verification pointers

- Backend: `GoalLedgerDomainTests`, `GoalLedgerContractTests`,
  `GoalLedgerMigrationTests`, `GoalLedgerRecoveryTests`, persistence/isolation
  suites, format/build and the performance category.
- Frontend: goal contract/client/action/page/detail tests, the finance fixture
  browser suite, the default smoke redirect and the ordered real-stack
  walkthrough.
- Fixture checks do not prove PostgreSQL persistence or RLS; the composed
  walkthrough records the real service path.
