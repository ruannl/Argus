# CSV and PDF reconciliation — synthetic measurements

## Before production changes, 2027-01-01

At `dd901dd4`, with only the new `StatementImportReconciliationTests` harness,
Node 26.10.0, .NET SDK 10.0.405 and a launcher-created disposable PostgreSQL cluster:

```
node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~StatementImportReconciliationTests" --logger "console;verbosity=detailed"
```

43 executions: 21 passed, 22 failed on the desired monthly money assertions.
The first harness run incorrectly assumed an empty report always had a current
object. The recorded run checks empty months against the visible transaction
query and compares nonempty months with the real overview endpoint. All runs
use fresh customers, owned accounts and included expense categories. Each
`both` row reports identical results **per order**, not a pooled sample.

`FileRows` and `HardNegatives` define source occurrences; matching labels are
the independent truth, not inferred from dates or matcher output. A1 includes
the PDF's B1, not B2. F1–4 recur in P, D-race and E. P1/P2, A2/B2, S2 and
O2/O3 are separate; R1/R2 are distinct even with identical text. CSV and
readable Standard Bank PDF use multipart prepare. Missing-primary PDFs in F,
P, T, D-race and E use parsed FNB cheque rows with the missing-text warning
and explicit keep-without-description. N IDs and amount use injected parsed
rows on both sides. Decisions, refresh, replay and lifecycle use the store.

Warnings are existing **rows/singles/ambiguous/pairs**, deduplicated per
incoming occurrence and target. `I` counts incoming rows with same-file near
warnings. Every candidate total fit the preview (at most two, checked against
the full total). `M` counts true non-exact copies without a warning; `D`
counts distinct-event pairs warned about. `N/E/S` = new/exact/explicit skip.
`Twice` counts copies counted again. `Lost` counts deliberate exclusions of a
distinct event, **none silent**. Amounts are count/ZAR spend. All runs had
zero selectable cross-format pairs, confirmations and pending cross-format
decisions: confirmation, explicit separate, competition enforcement and
correction were unavailable. Results are defaults except the named skips
and repeat acknowledgements. A warning, skip or exact is not a confirmation.

|Run / first source|Warnings|I|M|D|N/E/S|Twice|Lost|Observed|Wanted after requested decisions|
|---|---|---:|---:|---:|---|---:|---:|---|---|
|F both|1/1/0/1|0|2|0|3/1/0|3|0|7/153|4/82.50|
|P both confirm|1/1/0/1|0|2|0|4/1/0|3|0|9/180|6/109.50|
|P both default|1/1/0/1|0|2|0|4/1/0|3|0|9/180|9/180|
|A both undecided (keep branch)|0/0/0/0|2|1|0|2/0/0|1|0|4/20|refuse, then 3/15|
|A both skip distinct|0/0/0/0|2|1|0|1/0/1|1|1|3/15|2/10|
|S CSV|2/2/0/2|2|0|1|2/0/0|1|0|3/27|2/18|
|S exact CSV|0/0/0/0|0|0|0|0/2/0|0|0|2/10|2/10|
|T both|1/1/0/1|0|1|0|2/0/0|2|0|4/68|2/34|
|X 31/03 both|0/0/0/0|0|1|0|1/0/0|1|0|2/78|1/39|
|X 30/02 both|0/0/0/0|0|0|0|1/0/0|0|0|2/78|2/78|
|X 30/03 both|0/0/0/0|0|0|0|1/0/0|0|0|2/78|2/78|
|X 31/03 30/03 both|0/0/0/0|0|0|0|1/0/0|0|0|2/78|2/78|
|R CSV identical, CRLF and PDF each|0/0/0/0|0|0|0|0/2/0|0|0|2/10|2/10|
|O both|0/0/0/0|0|0|0|1/1/0|0|0|3/23|3/23|
|N other account CSV|0/0/0/0|0|0|0|1/0/0|0|0|2/40|2/40|
|N other customer CSV|0/0/0/0|0|0|0|1/0/0|0|0|1/20 each|1/20 each|
|N credit CSV|0/0/0/0|0|0|0|1/0/0|0|0|2/20|2/20|
|N conflicting IDs CSV|0/0/0/0|0|0|0|1/0/0|0|0|2/40|2/40|
|N changed amount CSV|1/1/0/1|0|0|1|1/0/0|0|0|2/41|2/41, warning only|
|N week CSV|0/0/0/0|0|0|0|1/0/0|0|0|2/40|2/40|
|D retry CSV tagged F2|0/0/0/0|0|1|0|1/0/0|1|0|2/47|1/23.50|
|D keep CSV refresh|0/0/0/0|2|1|0|2/0/0|1|0|4/20|3/15|
|D skip CSV refresh|0/0/0/0|2|1|0|1/0/1|1|1|3/15|2/10|
|D remove CSV|0/0/0/0|2|1|0|stale|0|0|0/0|0/0|
|D add CSV|0/0/0/0|0|1|0|stale|0|0|2/47|2/47|
|D abandon CSV|0/0/0/0|0|1|0|none|0|0|1/23.50|1/23.50|
|D race CSV refreshed|1/1/0/1|0|2|0|3/1/0|3|0|7/153|4/82.50|
|E remove support both before deletion|1/1/0/1|0|2|0|3/1/0|3|0|7/153|4/82.50|
|E remove owner both before deletion|1/1/0/1|0|2|0|3/1/0|3|0|7/153|4/82.50|
|C CSV default only|2/2/0/2|2|0|1|2/0/0|1|0|3/27|wrong 1/9, missing file unchanged, corrected 2/18|

F/P warnings were F3 only; T warned about T2 only. F CSV started March
4/82.50, April 0/0; PDF started March 3/43.50, April 1/39. Both ended
March 6/114, April 1/39. For each X suffix, CSV `ARROW CAFE` on March 31
and PDF `ARROW CAFE <suffix>` on April 1 parsed unchanged (2026, −R39).
CSV first started March 1/39, April 0/0; PDF first started March 0/0,
April 1/39. Every run ended at 1/39 in **each** month. No date explanation
or matching action. Only 31/03 is labelled a true copy.

R refused both ordinary CSV repeats; explicit statement acknowledgement and
receipt replay added nothing. D-race failed stale before refresh; D-remove
deleted the whole initial statement, D-add independently added a third label.
Replay here is in-process, not restart proof. E hiding retained four exact
protections, left 3/70.50 visible and restoring returned 7/153. Deleting
support left 4/82.50; deleting owner left 3/70.50 and zero exact protections
for its fresh review. No old matched decision existed to remove, swap or retry.
No inference about production frequency or accuracy follows.

## Database upgrade and isolation, 2027-01-01

From the repository root, using the same disposable database launcher:

```
node scripts/capture-baseline-reference.mjs <new-output-directory> --compare
node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~BaselineAdmission|FullyQualifiedName~PersistenceMigration|FullyQualifiedName~PersistenceModel|FullyQualifiedName~BootstrapHostIntegration|FullyQualifiedName~DatabaseCustomerIsolation|FullyQualifiedName~CustomerDbScope|FullyQualifiedName~StatementImportCleanup"
node --test scripts/provision-db-roles.test.mjs scripts/adopt-db-objects.test.mjs scripts/bootstrap-dev.test.mjs scripts/run-backend-tests.test.mjs scripts/smoke-backend-image.test.mjs scripts/verify-maintenance-target.test.mjs
```

The independent first-only capture matched the saved catalog (including
tables, functions, policies and grants), logical data, category order and
four negative controls. Its supporting test run passed 38 tests. Capture
mode targets migration one only; ordinary `FreshReferenceThroughCoordinatorAndSeed`
exercises latest. The focused database run passed 89/89, including:

- `InterruptedInstallationRequiresExactCatalogAndPreservesReceipts` checks
  both durable boundaries, old startup and bootstrap refusal without writes,
  first-only privilege drift, populated upgrade, unchanged receipt and
  unknown prior counts. Each targeted EF call commits its history-table
  probe before the actual migration; the test checks the exact history at
  the interruption, not just the callback number.
- `ConcurrentInitializersSerializeOnTheSessionAdvisoryLock` checks competing
  startup paths. Both fresh and upgraded databases pass the same latest model
  and isolation validation and exact history checks.
- `ReconciliationRequiresOwnedEndpointsAndUniqueConsistentDecisions` checks
  cross-customer and cross-account rejection, malformed decisions, slot and
  target uniqueness, two independent supports, denied updates and cascades.
  `UnfilteredSelectsSeeOnlyTheAuthenticatedCustomer` and the authority and
  mutation tests include the new table. `ExpiredReviewRetainsTerminalHeaderAndOldTerminalHeadersArePruned`
  verifies purge of a row containing temporary state.

Both backend projects passed format and unused-using verification with
`--no-restore`. `git diff --check` passed. The six script suites passed 51/51.
Neither `node scripts/verify-kit-declaration.mjs` nor
`node scripts/verify-kit-declaration.test.mjs` could run (`MODULE_NOT_FOUND`).
This checkout does not include kit-only tooling, `kit.json` or the kit
workflow. Script tests do not verify a kit declaration. No matching or
customer-facing behavior is established by these database checks.

## Internal store and reporting, 2027-01-01

`StatementImportReconciliationTests` passed 56/56 through the isolated
launcher. A follow-up filter `FullyQualifiedName~IndistinguishableCopies|FullyQualifiedName~DenseComparisonLimit`
passed 2/2 (one new case and one rerun). These runs used the internal
reconciliation store, not the public upload endpoint. Readable inputs used
the real parsers directly; missing primary text and trusted IDs used parsed
rows as above. `Money` checks the real transaction and overview HTTP queries.

The following compares the same labelled events. Offers are incoming rows /
single-choice rows / multiple-choice rows / pairs, before customer decisions.
Distinct counts offered pairs between **different** events. No true
non-exact copy in these labelled examples was missed. A suggestion is not
proof: accepting every suggestion would be wrong. The default partial-overlap
example still counts three copies twice. No confirmed copy was counted twice.

|Example|Offers|Distinct|Initially pending|Confirmed|Before count/ZAR|After count/ZAR|
|---|---|---:|---:|---:|---|---|
|Full overlap, both orders|3/3/0/3|0|0|3|7/153|4/82.50|
|Partial overlap, both orders|3/3/0/3|0|0|3|9/180|6/109.50|
|Partial overlap, defaults|3/3/0/3|0|0|0|9/180|9/180|
|Two possible owners, keep distinct|2/0/2/4|3|2|1|4/20|3/15|
|Two possible owners, explicitly skip distinct|2/0/2/4|3|2|1|3/15|2/10|
|Two rows compete for one owner|2/2/0/2|1|0|1|3/27|2/18|
|Two exact occurrences, repeats and line-ending changes|0/0/0/0|0|0|0|2/10|2/10|
|Long or missing primary text|2/2/0/2|0|0|2|4/68|2/34|
|31/03 in the April description|1/1/0/1|0|0|1|2/78|1/39|
|30/02, 30/03 or two dates, each|0/0/0/0|0|0|0|2/78|2/78|
|Overlap with a distinct same-day purchase|1/1/0/1|1|0|0|3/23|3/23|
|Correction of the wrong competing row|2/2/0/2|1|2|1|3/27 by default|1/9 before correction, then 2/18|

Full overlap retained March 4/82.50 and April 0/0 with CSV first, or
March 3/43.50 and April 1/39 with PDF first. The date clue alone retained
March 1/39 or April 1/39 respectively, with the other month empty. The
supporting date differed from the unchanged owner's date. Hard negatives
offered zero pairs. Ambiguity blocked both before and after one choice;
claiming the single shared target also blocked its undecided competitor.
Reset did not silently release that obligation. `SixthTargetCompetesWithDateClueAndRollbackPreservesChoices`
selected beyond the preview, injected a failure after evidence writes and
verified the original six transactions and zero decisions before retry.
Restart preserved choices and replay; the tagged owner retained its category,
confirmation, tag, visibility and version. Hiding support left money unchanged;
hiding the owner removed it from visible totals without releasing protection.
Deleting the owner removed the links, not a second set of transactions.
Deleting support left owner totals intact and replay refused the deleted import.
Neither expiry nor an all-skip correction retired the original choices.
`SupportControlsOnlyItsCoverageAndConflictingHistoryNeverSelectsATarget`
passed separately: visible support extended April coverage from one to 30
days, hiding it restored one day without changing March spend, and conflicting
prior choices left both rows pending with no selected target. The first
broader run (`StatementImport`, `ReportingReconciliation`, `ReportingCoverage`
and `TransactionMutation` fully qualified name filters) passed 210 tests;
the 50,000-member bulk performance test was skipped, not counted as passed.

## Phase 4 — Initial execution, 2027-01-01

Execution session `ses_1798810579790468073_ffc41eb6`, baseline `dd901dd4`,
feature branch `feature/statement-reconciliation-44`, all changes local and
uncommitted. The initial logs record 290 backend cases, 12 performance cases,
833 Vitest cases, 64 synthetic finance Chromium cases and 35 standard Chromium
cases passing. The targeted privacy rerun passed once. The independent review
found later working-tree edits than those logs and did not treat the counts as
verification of the reviewed tree. The initial synthetic comparison browser
used two advisory rows for partial overlap and a separate March/April
reaffirmation case; neither proved the full partial-overlap test nor the May
wrong-match correction. The initial performance test cancelled before entering
commit. The separate fault-injection test, not that cancellation, proved
rollback after tentative evidence writes.

## Phase 4 — Independent review and corrections, 2027-01-02

The Specialist reviewed the uncommitted tree on baseline `dd901dd4` and
returned NO-GO. The reviewed tree allowed a contradictory skip and keep,
could show deleted references again after refresh, and put an unbounded
review mutation behind a display filter. It also lacked a choice for an
unmatched row that needed reconsideration and did not require a separate
decision for a prior match or skip that had become exact. Execution session
`ses_1798867586519864777_89d99edf` addressed those findings and corrected the
test claims. The original independent verdict applies to the original tree.

The regression tests reproduced the old successful PATCH for contradictory
skip/keep and the old write through the filter flag, the old deleted reference
after refresh in both deletion orders, and the missing pending state on a
previous skip that was now exact. The corrected tests check unchanged
versions and rows on rejected writes, candidate and review responses after
either endpoint disappears, an off-page fixture with 201 candidates and
rejection of 201 explicit commands, and fresh acknowledgement of an exact
occurrence in place of an earlier match or skip. Component tests exercise
direct keep/skip controls without any candidate page and an acknowledgement
that doesn't override exact protection. The synthetic Chromium correction
starts with a skipped true copy and a wrongly confirmed distinct May
purchase; with no file it leaves the old result alone. With the later PDF it
matches the true copy, keeps the distinct purchase, accepts the repeat warning
separately, and opens the new statement detail. The real API test separately
commits that swap and checks the real report.

### Consolidated Requirement v3 F–C branches (before and after)

Before values are Phase 1 observations, not a second run of the corrected
matcher. Amounts are transaction count / ZAR spend. "Warnings" are old
existing-occurrence warnings, not selectable matches. "Offers" are current
incoming rows with candidates / single-choice rows / multiple-choice rows /
pairs, before customer decisions. "Missed" is the number of labelled copies
missing from warnings before or offers after, excluding exact protections.
"Distinct" counts pairs between different events. The outcome column
distinguishes committed rows and actions from failed or abandoned reviews.
Skip is never a confirmation. No distinctly labelled purchase was silently
lost, and no correctly confirmed copy counted twice.

|Branch|Old warnings → current offers|Missed; distinct (before → after)|Phase 1 outcome → corrected outcome|
|---|---|---|---|
|F: full overlap, both orders|1/1/0/1 → 3/3/0/3|2→0; 0→0|7/153 → 4/82.50, with one exact and three confirmations. The first statement alone and the corrected total agree: CSV first has March 4/82.50 and April 0/0; PDF first has March 3/43.50 and April 1/39.|
|P: partial overlap, both orders, confirm or default|1/1/0/1 → 3/3/0/3|2→0; 0→0|9/180 → 6/109.50 with one exact, three confirmations and one new row. With no choices, one exact and four new rows still give 9/180: three possible copies remain included by default.|
|A: competing candidates, both orders, keep or skip|0/0/0/0 → 2/0/2/4|1→0; 0→3|4/20 default or 3/15 after an explicit skip → 3/15 separate or 2/10 skip. Both unresolved commits are refused, target reuse is rejected, and there is one confirmation. The skip deliberately omits the second distinct purchase in that branch.|
|S: two rows, shared target|2/2/0/2 → 2/2/0/2|0→0; 1→1|3/27 → 2/18 after one confirmation and one new row; an undecided competitor blocks commit after the claim.|
|S exact: two deliberately retained indistinguishable occurrences|0/0/0/0 → 0/0/0/0|0→0; 0→0|2/10 → 2/10 with two exact occurrence reservations.|
|T: short or missing primary text, both orders|1/1/0/1 → 2/2/0/2|1→0; 0→0|4/68 → 2/34 with two confirmations, no exact or new rows. Missing text was not presented as an exact text match.|
|X: matching `31/03` clue, both orders|0/0/0/0 → 1/1/0/1|1→0; 0→0|2/78 → 1/39, with one confirmation and no new row. CSV first counts March; PDF first counts April. Dates and descriptions are unchanged.|
|X: `30/02`, `30/03` or two dates, both orders|0/0/0/0 → 0/0/0/0|0→0; 0→0|2/78 → 2/78, one transaction in each month, with no candidate or suppression.|
|R: exact, line-ending-only and PDF repeat|0/0/0/0 → 0/0/0/0|0→0; 0→0|2/10 → 2/10. Ordinary repeats are refused; explicit statement acknowledgement does not override either exact reservation, and replay returns the saved statement.|
|O: unmatched activity in both sources, both orders|0/0/0/0 → 1/1/0/1|0→0; 0→1|3/23 → 3/23 with one exact, no confirmation and both distinct purchases retained.|
|N: different account/customer, credit, conflicting IDs, changed amount, one week later|0/0/0/0 except 1/1/0/1 changed-amount warning → 0/0/0/0 offers each|0→0; changed-amount warning 1→0 offers|Unchanged from the separate totals in the Phase 1 table: no forbidden match or suppression. The changed amount still warns; it is not a match.|
|D: retry with a classified and tagged owner|0/0/0/0 → 1/1/0/1|1→0; 0→0|2/47 → 1/23.50. Lost-response replay through a fresh host preserves classification, tag, visibility and one active confirmation.|
|D: keep or skip and refresh/restart|0/0/0/0 → 2/0/2/4|1→0; 0→3|4/20 keep or 3/15 skip → 3/15 keep or 2/10 skip. The match and the explicit disposition survive unchanged refresh. Skip deliberately omits one distinct purchase.|
|D: remove the owner after choosing a match|0/0/0/0 → 2/0/2/4 initially, 0/0/0/0 after deletion|1→0 initially; 0→3 initially, 0 after deletion|The owner's deletion leaves 0/0. The stale commit is refused; refresh leaves two rows needing decisions and writes no transactions or evidence.|
|D: add a contender before advisory commit|0/0/0/0 → 1/1/0/1 initially, 1/0/1/2 after addition|1→0; 0→0 initially, 1 after addition|The independent contender leaves 2/47. The stale commit is refused; refresh leaves one unresolved row and another attempt cannot change totals.|
|D: abandon without committing|0/0/0/0 → 1/1/0/1|1→0; 0→0|1/23.50 → 1/23.50; an offered match creates neither a transaction nor evidence.|
|D: two empty-account reviews race|1/1/0/1 after refresh → 3/3/0/3 after refresh|2→0; 0→0|7/153 → 4/82.50, with one exact and three confirmations after stale refusal and re-review.|
|E: hide, restore or delete the source, both orders|1/1/0/1 → 3/3/0/3 before confirmation|2→0; 0→0|7/153 → 4/82.50. Hiding the support only changes its coverage; hiding the owner yields 0/0 but retains protection. Restoring yields 4/82.50. Deleting support leaves 4/82.50 and refuses replay; deleting the owner yields 0/0, removes target links and allows fresh admission.|
|C: wrong May match, then corrected with later PDF|2/2/0/2 → 2/2/0/2 initially and on correction|0→0; 1→1|3/27 old default → 1/9 after intentionally matching the wrong purchase and skipping the true copy. No file leaves 1/9. The HTTP correction requires both row choices and repeat acknowledgement, then records one confirmation, one new row and zero skips (2/18). It retires the old evidence and leaves the owner unchanged.|

`LabelledImports` prepares readable sources over HTTP multipart, uses the
store for most decisions and reads real reports. Its missing-primary FNB rows
in F/P/T/D-race/E use validated parsed-row fixtures; a separate multipart
test uploads real synthetic FNB cheque PDFs in both orders and verifies 1/13.
The corrected May C swap uses the real HTTP PATCH and commit after multipart
prepare. `HttpCorrectionBindingRepeatAcknowledgementAndDeletedSource` is a
separate March/April case proving account, file, version, repeat, replay and
deletion guards, not the May swap. The hard negative comparable cross-format
IDs and conflicting signed cents use parsed-row fixtures; real generic CSV
multipart separately proves stable ID and source-namespace handling. The
Chromium finance server supplies synthetic responses, not a ledger.

### Corrected Phase 4 verification

Run from the repository root against a launcher-created disposable PostgreSQL
cluster:

```sh
node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~StatementImport|FullyQualifiedName~ReportingReconciliation|FullyQualifiedName~ReportingCoverage|FullyQualifiedName~StatementParser|FullyQualifiedName~CustomerDbScope" --logger "console;verbosity=detailed"
```

Passed **297/297**, with no skips. This includes mismatched and over-limit
requests, no-write comparison filtering, revalidation after either endpoint
is deleted, both exact correction histories (earlier match or skip), and the
synthetic privacy sentinel for persisted state, evidence, logs, audit, errors,
URLs and receipts. The dense 710-row case refused with `processing_limit`
without persisting a review. The 2,000-row case measured 1,828,127 bytes before
and 1,840,927 bytes after 200 explicit choices. It checked both cancellation
before entry and cancellation after tentative receipt and evidence writes,
with no new durable effects in either case, then verified commit and replay.
Separate injected failures after evidence writes checked rollback; the
after-commit fault checked recovery of the already committed receipt. The
labelled retry case separately read the same outcome from a new host without
changing the original classification, tags or visibility.

After adding assertions to the May correction test, with no production code
change, `node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~StatementImportReconciliationTests.LabelledImports" --logger "console;verbosity=detailed"`
passed **37/37**. It verified that a wrong re-upload leaves both earlier
decisions and the supporting statement version intact, that the correct
correction swaps the two decisions and retires those earlier decisions, and
that the owner retains its original fields and confirmed category. A narrower
attempt using a quoted display-name filter executed no tests and is not
counted.

The separate `node scripts/run-backend-tests.mjs --filter "Category=Performance" --logger "console;verbosity=detailed"`
run passed **12/12**, including the bounded evidence and cancellation case,
dense-review refresh, the 50,000-member bulk case, and report and transaction
cases with roughly 20,000 rows. This was a local check of the suite's
assertions, not a production timing claim.

From `backend`, `dotnet build -c Release -warnaserror` passed with zero
warnings or errors. `dotnet format PROJECT --verify-no-changes` and
`dotnet format style PROJECT --diagnostics IDE0005 --severity info --verify-no-changes`
passed for `argus.Server.csproj` and
`tests/argus.Server.Tests/argus.Server.Tests.csproj`. `git diff --check` and
whitespace checks of the new feature files passed. The workspace search found
the removed write-only flag only in tests asserting its rejection. The
description and comparison filters remain read-only.

From `frontend`, `npm run format:check`, `npm run lint`, `npm run test`
(**841/841**, 70 files), `npm run build`, `npm run test:e2e:finance`
(**66/66**) and `npm run test:e2e` (**35/35**) passed, run in that order.
Finance Chromium verified all three advisory rows and the source-exclusive
row in both partial-overlap orders, the off-page and competing-decision
blockers, and the May correction through confirmation and the new statement
detail. The browser fixtures did not use the real API or database.

### Operator-requested independent re-review, 2027-01-02

The Specialist returned **GO** on the corrected implementation (Workbench
`wb-2e0afde2cb`), verified that all six original findings were resolved, and
found no blocker. The earlier NO-GO still describes the earlier tree. The
Specialist inspected the corrected source, tests and logs and ran
`git diff --check`; they did not rerun the test suites or render the UI.

The one nonblocking note was that the comparison panel described every
outstanding decision as part of the projected new-purchase count. A row
already protected as an exact repeat adds no purchase, even when correction
requires an explicit decision about it. The panel now displays the projection
separately from the outstanding-decision count. This changes the wording,
not the calculation, the commit blocker, or the saved result.

The new component assertions failed with the old wording and passed with
the change. An exact-only correction shows zero projected new purchases and
one outstanding decision. A mixed correction shows one projected new
purchase and two outstanding decisions; accepting exact protection leaves
the projection at one and commit blocked on the other decision.
After this copy-only change, `npm run format:check`, `npm run lint`,
`npm run test` (**842/842**, 70 files), `npm run build`,
`npm run test:e2e:finance` (**66/66**, synthetic fixtures) and
`npm run test:e2e` (**35/35**) passed in that order. `git diff --check`
passed. No backend code changed in this follow-up; the backend results above
are from the corrected implementation that the Specialist reviewed.

**Honest limits and unverified paths:** no real bank files or production
customer data were used. Supported FNB PDF missing primary and Standard Bank
PDF fixtures are synthetic; trusted-ID/conflicting-field variants beyond the
generic CSV multipart case are explicitly labelled store-injected evidence.
PDF/FNB replacement interaction was store-tested against real PostgreSQL and is
also covered by existing HTTP FNB contract tests. Kit-only descriptor scripts
are absent in this placed project, so the operator-accepted replacement check
used the six tracked script suites and whole-workspace search; kit packaging is
not verified. Real-composition walkthrough Playwright specs were not run in this
session because they require an operator-provided isolated stack; their fixture
safety unit test passed in the full Vitest run. Phase 2 exercised the
first-only upgrade in a disposable database; no live rollout, downgrade,
history edit or decision erasure was performed.
No production accuracy or frequency claim follows from these labelled examples.
