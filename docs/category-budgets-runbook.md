# Category budgets runbook

The category plan is a non-enforcing planning aid: one standing ZAR amount per
owned Expense category, compared with recorded spending for one supported
period on the Budgets page. It is not available money, a spending limit, a forecast or a
per-account/per-period plan.

## Surface and navigation

Budgets is its own destination at `/budgets`, listed after Goals in the
persistent navigation. The Overview keeps a compact card for the selected
period: the planned total, the recorded net, the difference wording and a link
to the page. The card never renders the plan editor or the full comparison.

The page carries the period choice — salary cycle, month to date, previous
month, last three months, last six months, a named month or custom dates — and
the confirmed salary-cycle choice. Overview account, category, merchant-tag and
direction filters are not used: they are dropped from the page's state before
any link or backend call, because the comparison is always all accounts in both
money directions. Multi-month presets and nonmatching custom ranges still return
`unsupported_period`, and the page offers supported period choices without
snapping the dates.

Transaction drill-down links carry a return context back to the Budgets page.
The transactions list and the transaction detail show "Back to Budgets" when
that context names the Budgets surface, and "Back to Overview" otherwise. The
context carries only allowlisted navigation state and is never authorization.

## Storage and authority

Two protected relations carry the plan:

- `budget_plan_state` holds one positive workspace revision per customer. A
  missing row reads as revision zero; a cleared plan keeps the revision row so
  an old save cannot become current again.
- `category_budget_plans` holds one positive `numeric(18,2)` amount per
  `(customer_id, category_id)`. `changed_revision` records the workspace
  revision that last changed that amount. Absence of the row means no plan.

`category_kind` is a constrained constant `Expense` and the composite foreign
key references the `(customer_id, id, kind)` unique key on `categories`. The
foreign key is non-deferrable and uses `NO ACTION` for update and delete, so a
plan cannot outlive its category, cannot name a non-Expense kind, and blocks a
category kind change or deletion until the plan row is removed in the same
transaction. Runtime may update only the state revision and the plan amount or
changed revision, may insert both rows, may delete a plan row, and may never
delete the state row. Both relations use forced row-level security with the
shared runtime and owner maintenance policies.

## HTTP surface

| Method | Path | Contract |
| --- | --- | --- |
| `GET` | `/v1/finance/budgets` | No query and no body; either is `invalid_request`. Returns `{currency, revision, categories}` with every owned non-system Expense category, active then archived, by display name and id. `planned_amount` is a canonical amount or null. `suggested_amount` is the three-complete-month recorded-spending average as a canonical amount, or null when the window has no positive recorded net. |
| `PATCH` | `/v1/finance/budgets` | `{expected_revision, changes:[{category_id, planned_amount}]}` with 1–100 distinct changes; a null amount clears. Applies every accepted change or none, increments the revision once for an effective batch, and returns the saved roster. A matching-revision no-op does not increment. |
| `POST` | `/v1/finance/budgets/query` | A JSON object with optional `period` and `coverage_page` only; an empty body, a query string, an explicit `null` period or a `null` `cycle_start_id` is `invalid_request`. Returns the `ready` comparison envelope, or `unsupported_period` with no comparison for a multi-month preset or a custom range that matches no single supported window. Upserts nothing and reads no Overview filters. |
| `GET` | `/v1/finance/categories/{id}/budget-impact` | No query and no body. `{category, planned_amount, confirmation}` for the owned non-system category. `confirmation` is `{category_id}:{changed_revision}` or `{category_id}:none`. |
| `PATCH` | `/v1/finance/categories/{id}` | Existing body plus an optional `X-Argus-Budget-Impact` header. An Expense-to-non-Expense change that removes a plan requires the current confirmation. |
| `DELETE` | `/v1/finance/categories/{id}` | Bodyless, and no query string; a supplied body or query is `invalid_request`. A category with a plan requires the current confirmation. |

The confirmation header is never authorization; the backend re-reads the owned
plan under the category lock and compares the category, amount identity and
changed revision. A missing header with a removable plan returns
`budget_impact_confirmation_required`; a stale or inapplicable header returns
`budget_impact_changed`. Both are 409. Unknown or foreign categories stay the
same non-disclosing `not_found` response. Budget routes share the finance IP
limit and return `Cache-Control: no-store`; the plan read and comparison are not
cached.

Errors are `{error:code}`: `invalid_request` 400, `unauthorized` 401, bodyless
origin rejection 403, `not_found` 404, `budget_version_conflict` /
`budget_category_ineligible` / `budget_impact_confirmation_required` /
`budget_impact_changed` / `budget_busy` 409, `request_too_large` 413,
`rate_limited` 429, and sanitized `internal_server_error` 500. Amounts and
category text are never logged or returned on error.

## Suggested amounts

The plan editor offers, per category, the average recorded spending of the three
complete calendar months before the month of the reporting "today" — September
to November 2026 for a December 2026 read. The average is always divided by
three, so a month that recorded nothing pulls it down. It uses the comparison's
recorded-spending rule: confirmed rows only, money out minus money in so refunds
reduce it, hidden, Transfer and Excluded rows excluded, and all accounts. It is
rounded half away from zero to two decimals. A category with no recorded spending
in the window, a window whose net is zero or negative, or a refund-only window
shows no suggestion rather than zero. The figure is a hint: applying it is one
explicit action per category, it marks that category as changed, and nothing is
saved, prefilled or adjusted automatically. A saved planned amount and the
suggestion are shown side by side so the current plan stays visible.

## Comparison and Overview behaviour

The comparison is one all-account, both-direction snapshot for one supported
window. A salary request without an eligible confirmed start falls back to
calendar month to date **in Budgets only**; Overview still asks for salary setup.
A closed cycle ends the day before its successor and an open cycle ends today.
Custom dates are accepted only when they equal an open or closed confirmed
salary cycle, the current month-to-date window, or a full named calendar month.
When several windows are identical the label is chosen in this order: open salary
cycle, month to date, closed salary cycle, named month. Three- and six-month
presets and nonmatching custom ranges return `unsupported_period` with
`multi_month` or `custom_not_single_period`; the saved plan is still returned and
remains editable. Nothing is snapped, clipped or prorated.

The `ready` envelope is `{status, plan, as_of, today, time_zone,
rejection_reason, comparison}`. Comparison carries `period`, `scope`
(`all_accounts`), combined `coverage`, imported/visible/included row counts,
planned rows and total, unplanned Expense rows and total, and the Uncategorised
bucket. The new count fields — the three inventory counts and each flow's
`count` — are canonical decimal strings, not JSON numbers. A flow is
`{count, money_out, money_in, net_spending}`. Confirmed money
out minus confirmed money in is recorded spending; a negative net is labelled a
net refund. Unconfirmed suggestions are separate and move into recorded spending
only after category confirmation. Hidden, Transfer and Excluded rows never enter
either. Unplanned Expense and Uncategorised are displayed outside the planned
total; Uncategorised is shown across both confirmation states.

Each actual and suggestion carries the existing report filter descriptor with the
exact inclusive dates, category ID and kind `Expense`, visibility `visible`, scope
`included`, and `category_confirmed` true or false. Account, tag, direction and
the excluded-category list are absent. The Uncategorised descriptor uses the
system bucket with no confirmation constraint or is null when the bucket does not
exist. Transaction links are built from that descriptor, so an active Overview
account/category/tag/direction filter does not leak into the detail list; only the
return context preserves the selected Overview.

The UI states the effective dates, all-account scope, current-plan rule and
combined coverage. Complete elapsed coverage shows Remaining, Overspent by the
magnitude, or Matches plan; an open or in-progress window adds "so far". Incomplete
coverage and future windows show neutral "Plan less recorded activity" or
"Future period" wording instead of a final judgement. No imported rows, all-hidden,
Transfer/Excluded-only, empty-plan and no-eligible-category states are explicit
and are never rendered as zero spending. The plan editor groups changed categories
into one revision-checked save, requires Clear to remove a saved amount, and keeps
saved, dirty, pending, stale and unknown states distinct. A stale revision returns
`budget_version_conflict`; a lost or ambiguous write is reported as unconfirmed
and the UI reads the canonical plan before any retry. A save refresh hides the old
comparison rather than blending old and new plan values. Each unplanned Expense
row under Outside the plan also offers a compact add control: an editable amount
prefilled from that category's three-month average, blank when the window has no
positive net, and an Add button that saves just that category in one
revision-checked change. A stale revision or a lost response locks row adds, as
it locks the editor, until the current plan has been read through the same
canonical reload. Uncategorised is a system bucket and never offers the control.

Between the period line and the planned-categories table, a horizontal bar per
planned category represents that category's planned amount: the filled part is
recorded net spending, the remainder is the unspent plan, and spending over the
plan extends beyond the bar in red. The fill is green while the category is
within its plan, blue when recorded spending matches the plan exactly, and only
the amount beyond the plan is red. A net refund draws no fill and is labelled as
a refund, and a category with no recorded spending still shows its full planned
bar. All bars share one scale, set by the largest planned or recorded amount, and
the chart states that scale from R 0.00 to its maximum; the longest bar therefore
always spans the track and raising the largest amount moves the stated scale
rather than that bar. Categories follow the table's order, including archived
ones, and the chart is omitted when no category carries a plan. The bars are
decorative; a disclosure table carries the same planned, recorded and difference
values. The planned total is its own card between that chart and the
planned-categories table, and it is omitted together with the chart when no
category carries a plan. When the comparison read itself fails, the section
offers a plan-only read and editor with no comparison, recorded amount or
coverage value; it never substitutes zero or a carried-forward comparison. While
the plan editor holds unsaved amounts, the comparison states that it shows the
saved plan and offers a save action, so the chart is never mistaken for a
preview of an unsaved draft.

The Budgets page lists categories first, then reads the comparison, so a fresh
account's default roster exists before the plan is read. The page does not load
the Overview report at all, so a report failure cannot affect it. On the
Overview, a failed budget read leaves the report and period controls intact and
the card shows a neutral failure line with a link. Malformed shared URL state or
a proven session expiry suppresses that page's data rather than broadening to a
default. The comparison uses its own 120-per-customer per 15-minute read bucket,
separate from the ordinary Overview report allowance.

## Settings behaviour

Settings loads the live amount on entering the delete disclosure or selecting a
kind away from Expense. The preview names the current amount and explains that
the plan will be removed; no mutation occurs until the operator explicitly
confirms. Changing the proposed kind, cancelling, or refreshing invalidates the
confirmation. A changed amount returns `budget_impact_changed`; the UI reloads
the current amount and requires a fresh confirmation. The success message names
the amount removed from the validated response, and the message survives the
deleted category row disappearing on refresh.

Rename, archive and restore keep the plan. Deleting a budgeted category or
changing its kind away from Expense removes the plan and the category change in
one transaction; the removed amount is not restored by changing the category
back. Any Expense category that leaves eligibility advances the workspace
revision even when it had no plan, so an old draft cannot become current again.

## Recovery

A budget save is atomic and revision-checked. A stale `expected_revision`
returns `budget_version_conflict` and changes nothing; reload the current
roster and reapply deliberately. A lost response, ambiguous failure or malformed
success is not proof of failure: retry only after reading the current plan.
The read shows stored values now, not the outcome of the earlier attempt.
A known rollback after a retryable lock or statement timeout may return
`budget_busy`; an ambiguous commit is never labelled a rollback.

## Maintenance and migration

Before any `migrate` or `seed` command, prove the effective target explicitly.
The check reads only the process environment and never falls back to
`backend/.env.maintenance`:

```bash
export ARGUS_DATABASE_URL='postgres://argus_migrator:<password>@127.0.0.1:55433/argus_walkthrough_t15?search_path=public'
node scripts/verify-maintenance-target.mjs \
  --host 127.0.0.1 --port 55433 \
  --database argus_walkthrough_t15 --role argus_migrator
```

It exits nonzero if the URL is absent, is not PostgreSQL, or its host, port,
database or role differs from the confirmed target. It never prints the
password and never connects. Run it immediately before the maintenance child;
a quiet command or an existing account is not target confirmation.

Migration `0015_category_budget_plans` is additive after prefix 14. Apply it
only through the maintenance coordinator with the migrator login acting as the
owner; normal startup validates the prepared prefix 15 and refuses drift rather
than migrating. The prefix-aware schema validator checks both relations, the
category key, the foreign key's immediate non-cascading actions, and the
least-privilege grants. The isolation validator checks forced RLS, policies,
effective runtime grants, and the absence of PUBLIC table and column grants on
both new relations. Prefixes 11–14 remain frozen and separately inspectable.

There is no seeded plan and no monetary backfill. The runtime does not seed
categories from a budget read. Do not bypass RLS, use a bare EF update, repair
grants through the normal host, or rewrite migration history. An older binary
may reject prefix 15, so rollback is not assumed safe; preserve rows and repair
forward through separately authorized maintenance.

## Verification

```bash
# From backend/
dotnet test tests/argus.Server.Tests -warnaserror --filter "FullyQualifiedName~BudgetInputTests"
dotnet build -c Release -warnaserror

# From the repository root; the launcher provisions a disposable PostgreSQL
# 16 cluster and verifies its identity before the suite runs
node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~BudgetSuggestionTests|FullyQualifiedName~BudgetPlanContractTests|FullyQualifiedName~BudgetCategoryContractTests|FullyQualifiedName~BudgetMutationTests|FullyQualifiedName~BudgetReportContractTests|FullyQualifiedName~BudgetReconciliationTests|FullyQualifiedName~FinanceContractTests|FullyQualifiedName~CustomerDbScopeTests|FullyQualifiedName~DatabaseCustomerIsolationTests"

# From frontend/
npm run test -- tests/lib/server/backend-client.test.ts tests/lib/server/finance-actions.test.ts tests/lib/server/budget-actions.test.ts tests/app/budgets tests/app/home tests/app/settings
npm run format:check
npm run lint
npm run build
npm run test:e2e:finance -- tests/e2e/finance/budget-settings.spec.ts tests/e2e/finance/budget-overview.spec.ts
```

## Real-stack walkthrough and performance

The walkthrough uses a separate synthetic database on the disposable cluster,
the restricted runtime login, the seeded non-admin account and a running
development frontend. It is not the fixture suite and starts no service itself:

```bash
cd frontend
ARGUS_WALKTHROUGH_STATE=/approved/temp/path/budget-walkthrough-state.json \
  npx playwright test --config playwright.walkthrough.config.ts \
  tests/e2e/walkthrough/04-budgets-real.spec.ts

# stop and restart the ASP.NET backend externally, same database/role/schema

ARGUS_WALKTHROUGH_STATE=/approved/temp/path/budget-walkthrough-state.json \
  npx playwright test --config playwright.walkthrough.config.ts \
  tests/e2e/walkthrough/05-budgets-real-after-restart.spec.ts
```

The first spec saves a multi-category plan, refuses a stale concurrent save,
re-reads the canonical plan, opens the exact recorded and suggested transaction
lists, deletes a planned category and records the surviving amounts in the
portable state file. The second spec re-reads that state after the external
restart. The performance fixture seeds 20,000 rows and measures the ordinary
report plus one five-category budget comparison; the budget response contains
aggregates and filters, not raw transactions. These are synthetic local
measurements, not production capacity evidence.
