# Thread #15 implementation verification

Date: 2026-11-30. Branch: `feat/category-budgets` (local, uncommitted; baseline
`ea14ab1`). Implementation is not committed, pushed, deployed or merged. The
approved uncommitted `docs/product-brief.md` amendment remains unchanged.

Environment: Linux; .NET SDK 10.0.15; Node 26.10.0; Next.js 16.4.6; PostgreSQL
16.15 in the local disposable cluster `argus_pg16_t15` on `127.0.0.1:55433`.
The repository states Node 22 as its prerequisite; this run used Node 26.10.0.
All reported checks passed under that version, but CI's Node version was not
exercised here.

Isolation targets: fixture and contract tests use `argus_test` on the disposable
cluster with an explicit test URL. The real-stack walkthrough uses a separate
`argus_walkthrough_t15` database on the same disposable cluster, the existing
owner/migrator/runtime roles, the restricted `argus_runtime` login, and the
seeded non-admin `user@example.test` account. No production database, real
customer data, credential or external service was used. The development `argus`
database was not an intended target; see the disclosure below.

## Phase 1–3 evidence

- Backend pure period, calculation and reporting tests: 39 passed, 0 failed.
- Backend reporting/comparison suite against `argus_test`: 38 passed, 0 failed,
  covering the comparison contract, reconciliation examples, coverage, rate
  limiting and concurrency.
- Backend build and all four format/IDE0005 checks: clean.
- Frontend unit suite: 487 passed across 50 files on the final tree; the Budgets
  component file passed 14/14 in its focused rerun.
- Frontend format check, lint and production build: clean.
- Default Playwright suite: 19 passed.
- Finance Playwright suite: 41 passed. The Budgets browser spec alone passed
  11/11 on the final tree, covering 320/375/1280 pixels in light and dark,
  200% text, forced colours, keyboard entry, error focus, unsupported periods,
  independent failures, plan-only recovery, uncertain/stale saves and exact
  links.

## Real composition walkthrough

- `04-budgets-real.spec.ts` → 1 passed against the real Next.js development
  server → ASP.NET backend → restricted runtime login → PostgreSQL walkthrough
  database. It saved Groceries R5,200, Travel R800 and Dining R1,200, refused a
  second-tab stale save, reloaded the canonical plan and saved again, opened the
  exact recorded and suggested Groceries transaction lists, deleted the Dining
  category with its confirmed R1,200 plan, and confirmed the report and Goals
  surfaces stayed independent. Screenshots were written to this directory.
- Backend restart: pre-restart application pid 994579; post-restart application
  pid 995877. Both used `argus_runtime` on `argus_walkthrough_t15`; the migration
  was `20261130133306_0015_category_budget_plans`. The restart was an external
  process stop/start, not a fault injected mid-commit.
- `05-budgets-real-after-restart.spec.ts` → 1 passed after that restart, using
  the portable state artifact at the approved temporary path. It re-read the
  surviving Groceries and Travel plans, the removed Dining category, the
  Uncategorised R300, the report totals and the exact transaction links. The
  state artifact records the same run identifier; the post-restart artifact is
  `budget-walkthrough-state-after-restart.json`.
- Performance category: 11 passed, 0 failed, 0 skipped in 5 m 51 s. The focused
  `BUDGET_PERF` run reported 5 samples, p50 89.6 ms, p95 92.4 ms, max 92.4 ms,
  average response 8,714 bytes.
- Performance (`ReportingPerformanceTests`, PostgreSQL 16.15, 16 processors):
  20,000 fixture rows, 5 planned categories. Budget comparison: 5 samples,
  p50 89.6 ms, p95 92.4 ms, max 92.4 ms, average response 8,714 bytes, with
  `scope=all_accounts`, `imported_row_count=20,000`, five planned rows and no
  `transactions` response member. Existing report context on the same fixture:
  overall p50 154.6 ms, p95 386.6 ms across the three report modes. These are
  synthetic local measurements, not production capacity evidence.
- Privacy: the fresh development frontend log contained 0 matches for
  `Walkthrough`, `walkthrough`, `5200`, `5300`, `5400`, `1200`, `Dining` or
  `suggested pack`. Backend and audit logs contained only customer/category IDs
  and counts, with 0 matches for the same names and amounts. URL and
  local/session-storage assertions in the walkthrough and the separate success/
  refusal canary flow found no plan name or amount. The uncertain-outcome path
  was exercised by the fixture/backend fault tests, not by killing a real
  service mid-commit; no such outage is claimed.
- Configuration protections inspected: `backend/Program.cs` keeps the
  `Microsoft.EntityFrameworkCore` logging filter at `None`; the Next.js server
  action path is not configured to log request bodies. A Playwright screenshot
  caret-style injection can still make React log a benign hydration diff in the
  development terminal; that diff was checked and contained no plan name or
  amount on the final run.

## Native checks performed

```text
backend: dotnet ef migrations has-pending-model-changes -> no pending model changes
backend: four dotnet format / IDE0005 checks -> clean
backend: dotnet build -c Release -warnaserror -> 0 warnings, 0 errors
backend: full default suite -> 690 passed, 0 failed, 1 skipped (6 m 30 s)
backend: Category=Performance suite -> 11 passed, 0 failed (5 m 51 s)
frontend: format:check, lint, test, build -> 487/487 and clean
frontend: test:e2e -> 19 passed
frontend: test:e2e:finance -> 41 passed
walkthrough: 04 and 05 -> 1/1 each, with the restart described above
```

The full backend suite's first run reported 689 passed, 1 failed, 1 skipped:
`CustomerDbScopeTests.FinalAdmissionRejectsExpiryAfterTentativeWriteAndRollsItBack`,
a timing test that expires a session after three seconds. It passed alone in
five seconds and the full suite rerun passed 690/690 with the same single
intentional skip, so it is recorded as a transient load-sensitive failure, not
as a pass in the first run.

## Development-database disclosure and read-only inspection

During initial Phase 4 setup, the first `migrate` and `seed` invocation exported
the walkthrough URLs under `ARGUS_MIGRATOR_DATABASE_URL` and
`ARGUS_RUNTIME_DATABASE_URL` instead of `ARGUS_DATABASE_URL`. The maintenance
commands therefore fell back to the development `.env.maintenance` URL on
`127.0.0.1:5432`. Further access was stopped once this was found.

The operator then authorized a read-only inspection. It ran inside
`BEGIN TRANSACTION READ ONLY` as `argus_owner` and established:

- The development database is at `20261130133306_0015_category_budget_plans`,
  after `0013_savings_goals` and `0014_savings_goal_ledger`.
- `budget_plan_state`, `category_budget_plans` and the
  `categories_customer_id_id_kind_key` key exist.
- `budget_plan_state` and `category_budget_plans` both contain **0 rows**; no
  customer plan data was written.
- The database has 3 customers and 88 categories; all 3 customers are seeded,
  with 20–48 categories per customer. These are consistent with existing custom
  categories; no duplicate or loss is visible, but no pre-incident count exists
  to prove the category set is unchanged.

The likely effect is that the uncommitted prefix-15 migration was applied to the
development database by the misdirected command; the tables are empty. This
leaves the development schema ahead of a baseline/prefix-14 binary. No repair,
rollback or deletion was performed. The operator's disposition on keeping the
schema at 0015 or preparing an authorized repair is still required.

**Superseded by the 2026-12-01 decision below: this disposition was later
settled. A read-only inspection of the development database on 2026-12-01
found it at 0015 with one `budget_plan_state` row (revision 9) and 17
`category_budget_plans` rows for one customer — live plans entered after the
earlier empty inspection. Both tables were exported to
`dev-budget-plan-state-backup.csv` and `dev-category-budget-plans-backup.csv`
in the approved temporary folder, and the operator decided to keep prefix 0015
and all 17 plans. No repair, rollback or write was performed on the
development database.**

A fail-closed preflight now exists at `scripts/verify-maintenance-target.mjs`.
It reads only the process `ARGUS_DATABASE_URL`, never falls back to
`.env.maintenance`, compares host/port/database/role with explicit expected
values, prints no password, and exits nonzero on a mismatch. The runbook
requires it immediately before any maintenance child.

## Evidence limits

- The real walkthrough ran against a development Next.js server and a local
  synthetic PostgreSQL database; it is not a production or capacity test.
- The performance numbers are one local run on this machine, not a regression
  threshold for deployment.
- The uncertain-save browser path was not produced by killing a real service
  mid-commit. Deterministic backend and fixture fault tests cover the frozen
  retry/recovery behavior; the real restart covers persistence, not an
  ambiguous commit.
- Automated contrast/keyboard/reflow checks and inspected screenshots are not a
  WCAG certification or an assistive-technology session.
- CI was not run from this local branch. The counts above are local commands,
  not pull-request status.
- The final independent implementation review is requested separately; its
  status is provenance, not a Phase 4 approval criterion.

## Final status

All 33 Plan boxes were checked before review. The independent implementation
review then returned **NO-GO**: 0 critical, 3 high, 7 medium, 1 low. The gate is
not accepted. Corrections were in progress when the operator paused the work:

- High B03: salary-cycle `unauthorized` now takes the expired-session branch;
  a page test was added.
- High B02: the budget editor now locks Save and edits after an unknown outcome
  until a successful canonical read, including failed reloads; new tests cover
  the lock. Category writes now classify ambiguous transport/500/malformed
  success as `unknown_outcome`, validate category outcomes, and lock the
  kind-change and delete forms until a full settings reload; tests were added.
- Medium N01: plan and impact reads use bounded Repeatable Read; budget saves
  use bounded Read Committed. Backend build passed; tests were not rerun.
- Medium N06: renders net refunds, neutral difference amounts, a custom-dates
  label and no empty-plan conclusion. TypeScript passed; tests were not rerun.
- High B01 factual inspection is complete above; the fail-closed preflight and
  its test were added but the test had not yet been run.

The pre-review native evidence (backend 690/690 plus one skip, performance
11/11, frontend 487/487, Playwright 19/19 and 41/41, walkthrough 1/1 + 1/1) is
recorded above but is now **stale for the post-review fixes**. The remaining
medium findings and the full battery must be rechecked after the paused edits.
The working tree remains uncommitted on `feat/category-budgets`; nothing was
committed, pushed, opened as a pull request, deployed or merged. The
development-database disposition and the review corrections remain open.

## Amendment 2026-12-01: three-month average suggestion (operator-approved)

The operator directed a per-category suggestion in the plan editor and accepted
three rules: the window is the previous three complete calendar months divided
by three; the amount uses the comparison's recorded spending (confirmed only,
money out minus money in, hidden/Transfer/Excluded excluded, all accounts); and
it appears as a "3-month average" hint with a Use button, never prefilled or
applied automatically. The `e.g. 5000.00` placeholder that looked like a
suggestion was replaced with `Amount`.

Changed surfaces:

- `backend/Budgets/BudgetSuggestions.cs` (new) owns the window, the division by
  three and the rounding; `BudgetCategoryPlan` gained `suggested_amount`;
  `BudgetStore.ReadSnapshotAsync` aggregates the window with the comparison's
  transaction predicate, so the plan read, save response and comparison
  envelope all carry the value.
- `frontend/src/app/home/budgets-section.tsx` renders the hint and Use action
  in the editor; `backend-client.ts` types the new member; test fixtures were
  extended.
- `docs/category-budgets-runbook.md` documents the window, rule, no-suggestion
  cases and explicit-apply behaviour. `docs/product-brief.md` records the
  operator-approved amendment.

Verification on 2026-12-01:

- backend `BudgetSuggestionTests` and `BudgetPlanContractTests`: 9 passed, 0 failed.
- backend `Budget*` filter covering the suggestion, plan, category, mutation,
  report, reconciliation and migration suites: 79 passed, 0 failed.
- backend `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors.
- backend format and IDE0005 checks for the host and test projects: clean.
- frontend component test file: 15 passed; full unit suite: 491 passed.
- frontend `format:check`, `lint` and `build`: clean.
- finance browser specs `budget-settings` and `budget-overview`: 13 passed, 0
  failed, on two consecutive runs.

One stale assertion in `budgets-section.test.tsx` expected "R 300.00 net" for a
negative Health net while the component and runbook label a negative net "Net
refund R 300.00". The comparison fixture and `netLabel` are unchanged by this
work, so the assertion could not pass on the current tree; it was corrected to
the contract and is recorded here rather than claimed as a new defect.

The `budget-overview` browser spec also matched "Standing plan" with a
case-insensitive substring, which resolved to three elements (the section
description, the plan-only notice and the heading) and failed intermittently in
strict mode. Those two assertions now target the `Standing plan` heading, which
is what the test intends and is unambiguous.

Limits: the fixture browser suite uses the synthetic backend. The real-stack
walkthrough specs `04`/`05` were not rerun because the operator's development
database is the active target and those specs mutate plan and category data. No
commit, push, deployment or merge was made.

## Amendment 2026-12-01: dedicated Budgets page (operator-approved)

The operator directed that the plan comparison and editor leave the Overview,
which had become cluttered, and accepted a dedicated `/budgets` page with a
sixth persistent destination after Goals, plus a compact planned-versus-recorded
card on the Overview that links to it. The page carries only the period and
salary-cycle choices; Overview account, category, merchant-tag and direction
filters are dropped before any link or backend call, because the comparison is
always all accounts in both money directions.

Changed surfaces:

- `frontend/src/app/budgets/page.tsx` (new) authenticates, seeds the category
  roster by listing categories, reads the comparison and renders the page.
- `frontend/src/app/budgets/budgets-section.tsx` (moved from `app/home`) builds
  its period, coverage and transaction links against `/budgets`.
- `frontend/src/app/budgets/budget-summary-card.tsx` is the compact Overview
  card; `overview-workspace.tsx` and the Overview failure branch render it
  instead of the full section.
- `frontend/src/components/app-shell.tsx` adds the Budgets destination and icon;
  `frontend/src/proxy.ts` protects `/budgets`.
- `frontend/src/app/home/period-controls.tsx` accepts a base path and can hide
  the inventory filter form.
- `reporting-state.ts` and `reporting-links.ts` carry an allowlisted Budgets
  surface in the transaction return context; the transactions list and detail
  render "Back to Budgets" for it.
- The runbook gains a surface and navigation section and updated Overview
  behaviour; the product brief records the operator-approved surface amendment.

Verification on 2026-12-01:

- frontend unit suite: 498 passed across 51 files, including 5 new Budgets page
  tests, the moved Budgets component file and a Budgets return-context test.
- frontend `format:check`, `lint` and `build`: clean.
- finance browser specs `budget-overview` and `budget-settings`: 14 passed on two
  consecutive runs.

Limits: the real-stack walkthrough specs were updated to the new page but not
rerun, because they mutate the operator's development database. No backend or
database change was needed. No commit, push, deployment or merge was made.

### Amendment: add to plan from Outside the plan (2026-12-01)

Unplanned Expense rows now carry an Add-to-plan control: an amount field
prefilled from the category's three-month average, blank when the window has no
positive net, and an Add button that saves that one category through the same
atomic revision-checked plan save. A stale revision or a lost response locks row
adds and the editor until the current plan is read through the canonical reload.
Uncategorised never receives the control, and the plan's storage, comparison and
suggestion rules are unchanged. No backend or database change was needed.

Verification on 2026-12-01:

- frontend unit suite: 502 passed across 51 files, including four new component
  tests: prefill and save, non-positive rejection, stale-revision lock and
  reload, and lost-response lock and reload.
- frontend `format:check`, `lint` and `build`: clean.

Limits: the synthetic finance fixture has no unplanned rows, so the browser
specs do not exercise this control; the component tests cover the interaction
with real DOM events. No commit, push, deployment or merge was made.

### Amendment: planned-versus-recorded chart (2026-12-01)

The Budgets page now shows a stacked bar per planned category between the
period line and the planned-categories table. Each bar spans the category's
planned amount; recorded net spending fills the first segment in green while the
category is within its plan and in blue when it matches the plan exactly, the
unspent plan is the remainder, and only the amount beyond the plan extends past
the bar in red. A net refund draws no fill and is labelled as a refund; a
category with no recorded spending still shows its planned bar. Bars share one
maximum so categories are comparable, follow the table's order, and are omitted
when no category carries a plan. The planned total is a separate card between
the chart and the planned-categories table, omitted with the chart on an empty
plan. The bars are decorative; a disclosure table carries the same planned,
recorded and difference values.

`frontend/src/app/budgets/plan-chart.tsx` owns the chart and its accessible
table; `budgets-section.tsx` renders it in the non-stale branch, so a save that
hides the old comparison also hides the old chart. Percentage widths are derived
from BigInt cents rather than floating point money. No backend or database change
was needed.

Verification on 2026-12-01:

- frontend unit suite: 508 passed across 51 files, including six new component
  tests: chart rows for planned, overspent and net-refund categories with exactly
  one over-plan segment, green, blue and red fill classes for covered, matched
  and exceeded categories, the accessible table values, omission on an empty
  plan, and the chart, planned-total and table order with the total omitted on an
  empty plan.
- finance browser specs `budget-overview` and `budget-settings`: 14 passed,
  including the chart heading and its planned/recorded line at 320, 375 and 1280
  pixels in light and dark.
- frontend `format:check`, `lint` and `build`: clean.

Limits: the chart has no dedicated browser interaction test beyond visibility
and reflow; the component tests cover its values. The real-stack walkthrough was
not rerun. No commit, push, deployment or merge was made.

## Amendment 2026-12-01: independent review corrections and final-tree verification

Session ses_1796116022887137327_a443190b. The final implementation review
returned NO-GO with three high, seven medium and one low finding against the
uncommitted tree at `ea14ab1`. Every finding is now settled on the same
uncommitted tree, which carries the four operator-approved 2026-12-01
amendments above. Nothing was committed, pushed, merged or deployed, and the
development database was not accessed in this pass.

### Finding dispositions

- High B01 (maintenance reached the development database): the factual
  read-only inspection and the fail-closed
  `scripts/verify-maintenance-target.mjs` preflight were already complete. Its
  test now passes 4/4, and every maintenance and fixture command in this pass
  ran only against the dedicated `argus_pg16_t15` cluster on
  `127.0.0.1:55433`. The preflight verified the migrator URL immediately before
  the walkthrough migrate/seed, and the walkthrough backend's effective
  `ARGUS_DATABASE_URL` was read from its process environment before and after
  the restart (host, port, database and `argus_runtime` role; password never
  printed). A later read-only inspection found 17 live plans on the development
  database, so the operator chose to keep prefix 0015 and those plans; no
  repair was performed. After the fixture suite reset the cluster role passwords, the
  walkthrough role passwords were restored from the private environment file
  and the preflight was repeated. No repair, rollback or development-database
  access was performed; the operator decided to keep prefix 0015 and its 17
  plans.
- High B02 (uncertain writes were not interlocked): the plan editor now locks
  Save, Clear/Undo and every amount input after `unknown_outcome` and after a
  known `budget_version_conflict`, keeps the lock through failed canonical
  reads, and releases it only after a successful read. Read-back announces
  "Current plan reloaded", never that an earlier write succeeded. Settings
  classifies write transport, 500 and malformed success as `unknown_outcome`,
  validates category outcomes and locks kind-change, delete and archive/restore
  until a full reload. Component tests assert a second save is not dispatched
  and failed recovery keeps the lock.
- High B03 (proven salary-list denial still rendered finance data): a recognized
  salary-list `unauthorized` now returns the expired-session branch before any
  report or budget rendering; a page regression test covers both branches.
- Medium N01 (weaker read scopes): plan and impact reads use bounded Repeatable
  Read; plan saves use bounded Read Committed. A scope observer on the
  test-only budget fault seam records each path's effective
  `transaction_isolation`, `statement_timeout` and `lock_timeout` inside its
  transaction, and `BudgetPathsOpenTheBoundedScopesTheDesignSpecifies` asserts
  the exact values for the plan read, impact read, plan save and budget
  comparison and the committed final authority check. The overlap tests also
  capture the blocker's backend pid and observe the competing request waiting in
  `pg_stat_activity` behind that exact pid before releasing it.
- Medium N02 (wire drift): the three inventory counts and every flow count are
  now canonical decimal strings; an explicit `null` period, a `null`
  `cycle_start_id`, an empty comparison body, a query string on a body-only
  route, and a body on `GET /budgets`, the impact GET or category DELETE are
  rejected with `invalid_request`. The server client validates canonical
  counts, money (including no negative zero), revisions, UUIDs, dates and the
  full all-account descriptor shape including `suggested_amount`. A new API test
  covers each forbidden input, and client tests reject numeric counts and
  narrowed descriptors.
- Medium N03 (failure privacy): the budget and shared category guard catch-all
  now logs only the operation and exception class, never the exception object.
  Tests inject an ordinary exception and a genuine wrapped `PostgresException`
  and assert the frozen 500 body, `Cache-Control: no-store`, `sql_state`, no
  amount or canary in the logs, and no success audit. Bodyless origin denial is
  asserted for 403, an empty body and no-store.
- Medium N04 (non-deterministic overlap): a blocking fault injector now holds
  the exclusive customer lock in both orderings (save first, kind change first,
  delete first) and the competing request is asserted still waiting before the
  lock is released; each outcome proves both the category/plan rows and the
  revision. A faulted category change proves the plan removal, revision and
  category change roll back together with no success audit, then succeeds on
  retry. The two existing transaction concurrency regressions still pass.
- Medium N05 (drill-down reconciliation): a real two-account test now follows
  the emitted actual, suggestion and Uncategorised descriptors through the
  paged transaction endpoint (25 per page, 29 matching rows on two pages),
  comparing complete ID sets, signed money and excluded hidden/unconfirmed
  rows, proves an out-of-window row is absent from the counts and descriptors,
  and re-checks one descriptor under an additional Overview focus.
- Medium N06 (difference labels): the neutral "Plan less recorded activity"
  amount, "Net refund", "Custom dates" and the absence of a conclusion for an
  empty plan now have rendered assertions; a stale assertion that expected a
  bare negative amount was corrected to the net-refund label.
- Medium N07 (shared coverage paging): the dedicated Budgets page owns its
  period and coverage page. The component test asserts the gap link stays on
  `/budgets`, carries `coverage_page`, and carries no account/category/tag/
  direction filter; the page test asserts those filters never reach the budget
  request or its links.
- Medium N08 (evidence): the walkthrough state artifact is now portable
  (`ARGUS_WALKTHROUGH_STATE`, else the OS temp directory) and survives
  Playwright clearing `test-results`; the restart spec reads the surviving
  amounts back from the editor instead of echoing the file; the walkthrough
  writes Budgets-page screenshots; and the real stack was rerun on this final
  tree.

### Final-tree evidence

Environment: .NET SDK 10.0.15, Node 26.10.0, Next.js 16.4.6, PostgreSQL 16.15
in the dedicated `argus_pg16_t15` cluster. Fixtures used `argus_test` on that
cluster with an explicit exported URL; the walkthrough used the separate
`argus_walkthrough_t15` database and the restricted `argus_runtime` login.

```text
backend: dotnet ef migrations has-pending-model-changes -> no pending model changes
backend: four dotnet format / IDE0005 checks -> clean
backend: dotnet build -c Release -warnaserror -> 0 warnings, 0 errors
backend: full default suite -> 704 passed, 0 failed, 1 intentional skip (6 m 18 s)
backend: Category=Performance suite -> 11 passed, 0 failed (6 m 8 s)
  BUDGET_PERF fixture_rows=20000 planned_categories=5 samples=5 p50_ms=78.4 p95_ms=88.1 max_ms=88.1 avg_bytes=9210
  REPORT_PERF overall samples=30 p50_ms=158.9 p95_ms=331.1
frontend: format:check, lint -> clean
frontend: unit suite -> 513 passed across 51 files
frontend: npm run build -> success
frontend: default Playwright -> 19 passed
frontend: finance Playwright -> 42 passed
walkthrough 04-budgets-real -> 1 passed (9.6 s)
uncertain-outcome observation -> UNCERTAIN_FLOW_OK (editor locked, no URL/storage leak)
walkthrough 05-budgets-real-after-restart -> 1 passed (3.0 s)
scripts/verify-maintenance-target.test.mjs -> 4 passed
```

Real-stack restart evidence: pre-restart application pid 1647355;
post-restart application pid 1650599. Both effective targets were
`127.0.0.1:55433/argus_walkthrough_t15` as `argus_runtime`, migration
`20261130133306_0015_category_budget_plans`. Spec 04 saved Groceries 5200,
Travel 800 and Dining 1200, refused a stale second-tab save, reloaded and
saved, opened the exact recorded and suggested transaction lists, and deleted
Dining with its confirmed 1200 plan. The uncertain step then stopped the
backend, saved again with an unknown result (editor and inputs locked, plan
unchanged at revision 3), and a fresh backend read the surviving 5200/800 plan,
the removal, the Uncategorised 300 and the exact links in spec 05, using the
same run id `0875c6ee-b5a7-4b67-a380-5b19622e19c5`.

Privacy channels on this run: the fresh development frontend log and the
walkthrough backend log contained 0 matches for `Walkthrough`, `walkthrough`,
`5200`, `5400`, `1200`, `Dining` or `groceries`; URL and local/session storage
were clean, and the uncertain save produced no logged exception or amount. The
real restart is an external stop/start, not an injected mid-commit outage.

Visual evidence: `walkthrough-desktop.png` and `walkthrough-mobile.png`
(Overview), `walkthrough-budgets-desktop.png`,
`walkthrough-budgets-mobile.png` and `walkthrough-budgets-mobile-chart.png`
(Budgets page and its chart/table at 1280 and 375 pixels), and
`walkthrough-uncertain.png` (locked editor after the lost save).

Limits: the walkthrough ran a development Next.js server and local synthetic
PostgreSQL, not production; the performance figures are one local run; the
uncertain outcome was produced by stopping the real backend, and the
deterministic mid-commit faults remain fixture evidence. No commit, push,
deployment or merge was made, and the approved product-brief amendment remains
uncommitted. The 2026-12-01 month-to-date window is one day: the synthetic walkthrough
rows are dated to the current day because today is the first of a month, so
month-to-date covers a single day.


## Amendment 2026-12-01 (second pass): follow-up review findings settled

The first round of review corrections was itself reviewed and returned NO-GO:
0 critical, 2 high, 4 medium, 1 low. This pass settles every finding on the same
uncommitted tree. Nothing was committed, pushed, merged or deployed, and the
development database was not accessed.

- **B02 residual (HIGH):** the Settings category row now catches a rejected
  browser-to-server action reply and enters the same unknown-outcome lock; the
  shared action wrapper keeps a validated category success even when cache
  revalidation throws, and a thrown write becomes `unknown_outcome` instead of
  a generic failure. The plan editor and Add to plan now share one pending and
  lock state: each disables the other while a write is in flight, an editor
  success no longer clears a lock raised by Add, and both remain locked after a
  lost or stale outcome until a successful canonical read. The stale banner no
  longer says the plan was saved; it says the current plan differs from this
  comparison and that a reloaded read is not a save receipt. Regression tests
  cover a rejected action promise, a known success with failed revalidation,
  overlapping editor/Add writes, a lost row-add reply and a reload at a higher
  revision.
- **B03a (HIGH):** the finance client now preserves a matching
  `401 {error:"unauthorized"}` as `unauthorized`; the Budgets page checks its
  category-inventory result and returns the expired-session view before any
  finance rendering. A mixed-outcome page test proves that an inventory denial
  suppresses the page even when comparison and salary reads succeed.
- **N02 (MEDIUM):** validators now use a per-input amount bound for stored plan
  amounts and a wider exact-cents bound for derived totals, reject revisions and
  counts above signed-bigint max, reject impossible calendar dates, bind every
  actual/suggestion descriptor to its row category, selected dates and
  confirmation state, and use the host's request-body detection feature in
  addition to length/chunked framing. New tests cover a 24-digit derived total,
  an impossible date and a descriptor bound to the wrong category.
- **N01/N03/N04/N05 (MEDIUM):** the scope observer now also records the budget
  comparison transaction, and the scope test asserts all four paths. The
  overlap tests capture the blocker's backend pid and observe the competing
  request waiting in `pg_stat_activity` behind that exact pid before release.
  New wrapped-fault tests cover the comparison and the category mutation with
  `no-store`, frozen bodies and sanitized logs. The two-account reconciliation
  now seeds an out-of-window row and asserts it is absent from the counts and
  descriptors, while the page keeps the separate filter-independence assertion.
- **N06 (MEDIUM):** the Overview card reuses the page's difference semantics:
  neutral "Plan less recorded activity" with its amount for incomplete coverage
  and future periods, "Matches plan/Remaining/Overspent … so far" for an
  in-progress period, no conclusion for an empty plan, and "Net refund" for a
  negative recorded total. A component test covers each branch.
- **N07 (MEDIUM):** the card links to the summarized period and carries a
  validated navigation-only `overview_context`; the Budgets page decodes it for
  the shell's Overview link only, never for its budget request or transaction
  links, and strips it before address parsing. Tests prove the return link and
  request independence, and a finance browser case proves the round trip.
- **N08 (LOW):** the superseded development-database disposition is annotated
  with the keep-0015 decision and its 17 plans, and the walkthrough now captures
  the chart and its closed disclosure control in the 375 px viewport
  (`walkthrough-budgets-mobile-chart.png`); the disclosure table itself is
  covered by the component assertions rather than an opened mobile image.

### Final-tree evidence after the second pass

```text
backend: dotnet ef migrations has-pending-model-changes -> no pending model changes
backend: four dotnet format / IDE0005 checks -> clean
backend: full default suite -> 706 passed, 0 failed, 1 intentional skip (6 m 22 s)
backend: Category=Performance suite -> 11 passed, 0 failed (5 m 59 s)
  BUDGET_PERF fixture_rows=20000 planned_categories=5 samples=5 p50_ms=72.0 p95_ms=74.8 max_ms=74.8 avg_bytes=9210
  REPORT_PERF overall samples=30 p50_ms=146.2 p95_ms=332.2
frontend: format:check, lint, tsc -> clean
frontend: unit suite -> 529 passed across 52 files
frontend: npm run build -> success
frontend: default Playwright -> 19 passed
frontend: finance Playwright -> 43 passed
walkthrough 04-budgets-real -> 1 passed (11.0 s), including the 375 px chart image
uncertain-outcome observation -> UNCERTAIN_FLOW_OK (editor locked, plan unchanged, no URL/storage/log leak)
walkthrough 05-budgets-real-after-restart -> 1 passed (4.2 s)
scripts/verify-maintenance-target.test.mjs -> 4 passed
```

Real-stack restart evidence for this pass: pre-restart application pid 1793141;
post-restart application pid 1797643. Both effective targets were
`127.0.0.1:55433/argus_walkthrough_t15` as `argus_runtime`, migration
`20261130133306_0015_category_budget_plans`. The run id is
`32d5b08b-7ea5-470b-99a2-25d1c0c811af`; spec 05 read the surviving 5200/800 plan,
the removal, Uncategorised and exact links back from the rendered editor. The
fresh development frontend log contained no match for any synthetic name or
amount on the uncertain path.

Limits are those stated above: local synthetic services, one local performance
run, and a stopped-backend uncertain outcome rather than an interrupted commit.
No commit, push, deployment or merge was made.

## Amendment 2026-12-01 (third pass): GO and its non-blocking notes

The follow-up independent review returned **GO** for the same accepted contract
and uncommitted tree, with two medium and one low non-blocking note. All three
are settled here before publication.

- **Average hint bound:** `suggested_amount` is validated as derived money, so a
  valid average above the stored-plan input bound no longer makes the whole
  plan unreadable. The editor still shows such a hint but omits the Use action
  and marks it as above the per-amount limit, because saving it would be
  rejected. Client and component tests cover a 20-digit hint.
- **Full Overview return context:** the card carries the summarized period plus
  a validated navigation-only `overview_context`. The Budgets page now rebuilds
  the Overview address from the complete decoded state, and the context is
  carried through the page's period links and forms and its coverage-gap and
  supported-period links, while remaining absent from the budget request and
  from transaction predicates. Tests assert a filtered Overview (view, account,
  category, tag, direction and period) is restored and that a Budgets period
  choice keeps the context.
- **Evidence detail:** the disclosure image is described as the chart with its
  closed disclosure control at 375 px (the table itself is covered by component
  assertions), and the superseded development-database sentence no longer calls
  the settled disposition open.

### Final-tree evidence after the third pass

```text
backend: default suite -> 706 passed, 0 failed, 1 intentional skip (6 m 22 s)
backend: Category=Performance -> 11 passed (5 m 59 s), budget p95 74.8 ms
backend: four format/IDE0005 checks -> clean
frontend: unit suite -> 530 passed across 52 files
frontend: format:check, lint, tsc, build -> clean
frontend: default Playwright -> 19 passed
frontend: finance Playwright -> 43 passed
walkthrough 04-budgets-real -> 1 passed (10.6 s)
uncertain-outcome observation -> UNCERTAIN_FLOW_OK (locked, plan unchanged, no leak)
walkthrough 05-budgets-real-after-restart -> 1 passed (4.2 s)
scripts/verify-maintenance-target.test.mjs -> 4 passed
```

Final walkthrough chain: pre-restart application pid 1842811; post-restart
application pid 1846906; both on `127.0.0.1:55433/argus_walkthrough_t15` as
`argus_runtime`, migration `20261130133306_0015_category_budget_plans`; run id
`77dd3a01-5a35-4e3f-a74a-0f3810108cc6`; the restart spec read the surviving
5200/800 plan from the rendered editor. The development frontend log again held
no synthetic name or amount on the uncertain path. The independent review
verdict is GO; this evidence does not authorize a commit, push or deployment.
