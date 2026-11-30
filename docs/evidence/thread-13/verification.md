# Thread #13 implementation verification

Date: 2026-11-30. Branch: `feat/savings-goals` (local, uncommitted; baseline
`d44bd69bb94a722e61d114972a6f535e55d5d880`). Implementation is not published,
committed, deployed or merged.

Environment: Linux; .NET SDK 10.0.115; Node 26.10.0; npm 11.19.1; Next.js
16.4.6; PostgreSQL 16.15 in a local disposable container. The repository states
Node 22 as its prerequisite; this run used Node 26.10.0. All reported checks
passed under that version, but CI's Node version was not exercised here.

Isolated walkthrough target: database `argus_walkthrough` on the local test
PostgreSQL instance, provisioned with the existing local owner/migrator/runtime
roles. Synthetic accounts from `dotnet run -- seed`: `dev@example.test` and
`user@example.test`; the browser walkthrough used the non-admin
`user@example.test`. No real customer data, production database, credential or
external service was used.

## Checks performed

### Backend

- Focused backend battery (the Plan phase 1/2 command) → 100 passed, 0 failed, 0 skipped (57 s). After review fixes, the goal contract/recovery/domain suites passed 64/64, then the added authorization/lock/independence cases passed 4/4.
- Four `dotnet format` checks (project and test project, plus `IDE0005` style
  passes) → no changes required.
- `dotnet ef migrations has-pending-model-changes` → no pending model changes.
- `dotnet build -c Release -warnaserror` → succeeded with 0 warnings and 0 errors.
- Full `node scripts/run-backend-tests.mjs` → 628 passed, 0 failed, 1 intentionally skipped (`Category=Performance`), 5 m 59 s. The earlier 625/1 run covered the pre-review tree; this is the final review-fix tree.
- `Category=Performance` suite → 11 passed, 0 failed, 0 skipped (6 m 7 s).
- `BootstrapHostIntegrationTests` process opt-in (`ARGUS_BOOTSTRAP_HOST_INTEGRATION=1`)
  → **NOT RUN**; it requires a separately authorized direct invocation and is
  not forwarded by the scoped launcher. A green default count is not process
  evidence.

### Frontend

- `npm run format:check` → all matched files use Prettier style.
- `npm run lint` → passed with `--max-warnings 0`.
- `npm run test` → 47 files, 433 tests passed after the review fixes.
- `npm run build` → production build passed.
- `npm run test:e2e` → 19 passed (default smoke; the real-stack walkthrough is
  excluded from this config and runs under its own config).
- `npm run test:e2e:finance` → 28 passed after the review fixes, including all four goal journeys and the shared navigation/keyboard cases.
- Goal fixture suite alone: 4 passed (lifecycle, uncertain save, sign-in
  recovery, keyboard/reflow/forced colours).

### Real composition walkthrough

- `npx playwright test --config playwright.walkthrough.config.ts` (ordered specs
  `01-goals-real`, `02-goals-real-after-restart`, `03-goals-real-visual`) →
  3 passed against the real Next.js → ASP.NET → restricted runtime login →
  isolated PostgreSQL path. Covered: both goal meanings, exact amounts,
  metadata edit without changing confirmation time, paired reconfirmation,
  reload, second-tab stale save refusal, archive/restore, report money
  unchanged before/after goals, URL/storage privacy, a backend stop/restart
  re-read of the same stored goal, and desktop/mobile/dark screenshots.
- Screenshots inspected directly: `walkthrough-desktop.png` (1280px) and
  `walkthrough-mobile.png` (375px). Text amounts, reachability labels,
  reserve/planned meaning, funded-not-available disclosure and 375px reflow are
  visible; no page overflow was observed.
- Backend stdout after the walkthrough contains the `audit.goal_*` events with
  only customer and goal ids. A grep for the canary name, its amount,
  `Walkthrough holiday` and the stale-tab name over the backend, restarted
  backend and frontend logs returned 0 matches.
- The browser URL and local/session storage assertions contained no canary name
  or amount; only the recovery goal id may appear in the URL.

## Evidence limits

- The interrupted-save browser flow was exercised with the fixture backend
  (dropped create response) plus deterministic backend pre-commit faults and a
  real backend restart. A real service was not killed mid-commit; the Plan
  allows deterministic supplements but that is not browser-induced proof.
- The privacy captures came from `next start` (production build), not a fresh
  `next dev` server, and covered successful saves plus the deterministic
  rejected/uncertain branches in tests. A fresh development-log capture for an
  uncertain save remains unperformed.
- Automated contrast/keyboard/reflow assertions and inspected screenshots are
  not a WCAG certification. Forced-colour behavior was exercised in the
  fixture browser suite. Real-stack screenshots were inspected in light 1280/375
  and dark 320/1280; a goal-specific numeric contrast measurement was not added
  beyond the existing finance suite thresholds.
- CI currently skips isolation/performance suites on pull requests; the local
  results above, not PR status, are the evidence.
- The independent Specialist implementation review returned NO-GO for the pre-fix workspace hash with two HIGH recovery/re-entry blockers and six MEDIUM notes. Both blockers and the bounded validation/recovery/accessibility notes were corrected in the tree; the new tests and reruns above are the correction evidence. A second review of the same gate was not requested; the operator decides whether one is needed.

## Final status

All 31 Plan criteria are checked with the evidence above. The working tree is uncommitted on `feat/savings-goals` at baseline `d44bd69`; nothing was committed, pushed, opened as a pull request, deployed or merged. The final independent review of the pre-fix tree was NO-GO; the two blockers and bounded findings were corrected and re-tested, but a fresh independent review of the corrected tree was not requested. The operator decides whether one is wanted.

## Ledger increment (2026-11-30)

The operator accepted Requirement v2 (`7713f37e8363`), Design v3 (`f9df6e5a1471`) and Plan v4 (`2ac974a95e07`) and separately directed Phase 5 execution. This section supersedes the total-only evidence above; the earlier section remains historical. Post-acceptance Plan edits are progress and evidence only; no accepted meaning changed, and the record still pins accepted v4.

Implementation: metadata-only `savings_goals`, immutable `savings_goal_entries`, prefix-14 migration/backfill of old totals into opening contribution and outside-paid entries, forced RLS with INSERT/SELECT-only entry grants, typed append/reverse API, derived totals, `/goals/[id]`, a fifth navigation destination, and customer-supplied opening/reversal dates and notes. The development `argus` database and the isolated `argus_walkthrough` database are at `20261130070738_0014_savings_goal_ledger`; normal startup health returned 200. No production database, customer data, publication or deployment was touched.

The final independent implementation review returned NO-GO for the ledger tree: 2 HIGH blockers, 6 MEDIUM findings and 1 LOW note. The two blockers and every fixable note were corrected:

- SG-L01: the metadata editor captures its opening revision; movement recovery and current-state retrieval no longer rebase an open draft; Save is frozen on an uncertain outcome, and closing and reopening is the explicit rebase. Regression: open editor -> uncertain movement -> newer retrieval -> Save sends the original expected revision.
- SG-L02: movement and reversal identities are retained in memory and in `/goals/<goalId>?recover=<entryId>`, validated by `goalDetailHref`/`parseGoalReturnPath`, and preserved through sign-in. A reload requires current-state retrieval and an explicit Retry/Start-new choice. An occupied recovered identity returns `entry_exists`, clears the draft and reports that the movement was already stored. Backend tests cover held-lock append/reverse, a competing append winner, committed lost-response retry and a delayed original read/retry.
- SG-L03: account-read failure distinguishes unauthorized from unavailable/rate-limited; the detail return path is accepted by the proxy/login validator; metadata and archive unknown outcomes freeze and offer retrieval; all detail forms freeze on uncertainty.
- SG-L04: projection uses arbitrary-precision BigInteger cents; the frontend derived-amount validator accepts accumulated balances above one movement maximum while movement and target amounts stay individually bounded. Domain and frontend regressions cover ten maximum contributions.
- SG-L05: entry response validation enforces kind/source/retention/reversal/note relationships; year 0000 is rejected; malformed tests cover the typed contract.
- SG-L06: the create form has an opening movement date; a reversal form collects the customer's occurrence date and optional note. Residual limit: an original whose reversal is on an unloaded timeline page can still show the reverse action; the backend refuses the second reversal and the UI then marks it. A goal-level reversed-entry index was not added.
- SG-L07: accessible summaries, field links, focus and `aria-invalid`/`aria-describedby` cover the metadata, movement and reversal forms.
- SG-L08: added lock/race/committed-retry/delayed-original, populated prefix-13 coordinator re-entry, expanded imports/classifications/salary-cycle/report independence, non-retained refund walkthrough, restart timeline/reversal, reload/occupied identity and detail accessibility tests. Limits: no injected backfill-failure preservation, no browser-induced dropped entry response, no large-ledger performance bound and no exhaustive per-route rejection matrix.
- SG-L09: the runbook no longer lists retained refunds as a reserve movement.

In addition, goal reads and writes now retry PostgreSQL serialization failures, deadlocks and lock timeouts. The real walkthrough exposed transient `40001` and `55P03` responses while pages refreshed after movements; the retry corrected them and the walkthrough passed.

Checks on the final tree:

- Full backend suite: 613 passed, 0 failed, 1 intentional performance skip (5 m 48 s).
- Performance category: 11 passed, 0 failed (6 m 52 s).
- Recovery suite: 9 passed, 0 failed; domain and migration selection: 39 passed, 0 failed.
- Four `dotnet format`/`IDE0005` checks, `dotnet build -c Release -warnaserror` and `has-pending-model-changes`: passed, no pending model changes.
- Frontend: 443 unit tests passed; format, lint and production build passed; default smoke 19 passed; authenticated finance suite 28 passed, including the four goal journeys.
- Real stack: three ordered walkthrough specs passed against the isolated PostgreSQL walkthrough database and restricted runtime login. They cover opening amounts and date, contributions, withdrawals, reserve-funded payment, retained and non-retained refunds, reversal through the form, stale append refusal, archive/restore, reload, backend-restart timeline and reversal persistence, report independence and URL/storage privacy. Screenshots were refreshed at `walkthrough-desktop.png`, `walkthrough-mobile.png`, `walkthrough-dark-320.png` and `walkthrough-dark-1280.png`.

## Fresh review of the corrected ledger tree (2026-11-30)

The operator chose a fresh independent review before publication. The Specialist reviewed the corrected uncommitted tree at `d44bd69`; both fingerprints matched at the start and end. Verdict: NO-GO with 0 CRITICAL, 1 HIGH, 3 MEDIUM and 0 LOW. The earlier stale-metadata-draft, BigInteger-total, typed-entry, accessibility and runbook findings were confirmed resolved.

The HIGH finding was that the failed-timeline "Reload movements" link dropped an existing recovery entry id, and a reversal kept its identity only in component state. The three MEDIUM findings were: rejected metadata/archive Server Action promises escaped to the error boundary; an original offered a reverse action when its reversal was on an unloaded timeline page; and the verification claims were narrower than the checked criteria.

Corrections in the tree:

- The detail URL now carries `recover=<operation-entry-id>` and, only with it, `reverse=<original-entry-id>` for a reversal. The failed-timeline reload link, sign-in return path and recovery panel preserve both. A reloaded reversal can retry with the same reversal id and target. Regressions cover uncertain append -> failed timeline read -> reload link -> reload, and uncertain reversal -> reload -> same-operation retry.
- Metadata and archive handlers catch client-side action rejection and enter the same frozen uncertainty/retrieval state; read calls also catch rejection. Tests reject the mocked promise rather than returning an error result.
- Each timeline entry now carries a derived `reversed` boolean computed across the whole goal; the client validates it strictly. A multi-page backend test and a frontend unit case prove the status is visible without loading the reversal page.
- Verification additions: a per-route authority matrix over all nine goal routes (missing secret, evil origin, unknown session, foreign and admin 404, oversized body on every write route, chunked actual-read cap, unknown/repeated query keys), a goal-route rate-limit case, a `pg_stat_activity` lock barrier replacing fixed delays, and a delayed-original test that retries from the earlier read while the original is still unresolved.
- Evidence wording now distinguishes a committed replay (duplicate refusal) from a lost response, and records that the backend restart between the ordered walkthrough specs is an external operator step; the spec starts no service.

Checks after the corrections:

- Full backend suite: 616 passed, 0 failed, 1 intentional performance skip (6 m 27 s).
- Four `dotnet format`/`IDE0005` checks, `dotnet build -c Release -warnaserror` and `has-pending-model-changes`: passed; no pending model changes.
- Frontend: 449 unit tests passed; format, lint and production build passed.
- Default smoke: 19 passed.
- Authenticated finance fixture suite: 28 passed (1.1 m), including the four goal journeys against the updated fixture.
- Performance category: 11 passed, 0 failed (6 m 10 s).
- Real-stack walkthrough: not rerun after the correction; the earlier three-spec run applies to the pre-fix tree, and its backend restart was an external operator step. The corrected composition remains unverified.

Limits: the fresh review was NO-GO on the corrected tree; the HIGH and MEDIUM findings are corrected and retested above, and no second review of this new state was requested. `BootstrapHostIntegrationTests` process opt-in remains NOT RUN. A real service was not killed mid-commit. The privacy capture uses `next start`, not a fresh `next dev` server. Goal-specific numeric contrast was not separately measured. Node 26.10.0 was used although the repository states Node 22. Large-ledger performance, injected backfill-failure preservation, a browser-induced dropped entry response and a paged reversal index remain unproven or unimplemented as described above. The real-stack walkthrough was not rerun after the correction. The tree is uncommitted on `feat/savings-goals` at baseline `d44bd69`; no commit, push, pull request, merge or deployment was performed. The operator stopped all local Argus application servers after these checks, so the walkthrough environment is no longer running.
