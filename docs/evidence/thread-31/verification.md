# Thread #31 verification

Thread #31 — “Finish classification in one statement review”. Governing
Requirement: version 2 (accepted, SHA-256 prefix `01a5ad02d946`). Governing
Plan: version 2 (accepted 2026-12-09, SHA-256 prefix `0393c32fad7b`). Source
baseline: `6b82b0f4ff20befdd7754b62a83d2038711233ff`.

## Phase 1 — current-workflow baseline: COMPLETE

Phase 1 recorded the shortest scope-safe current-workflow path for accepting a
correct suggestion, assigning one shared category to several chosen rows, and
assigning different categories to adjacent rows, in both a first import and a
later statement with more than 100 rows. Both Phase 1 criteria are met; the
remaining twelve Plan criteria are still unchecked.

### Isolated real target

The walkthrough ran on a fresh disposable stack, not the development services:

- PostgreSQL 16 container `argus_walkthrough_t31_2fdfc70098e5` on
  `127.0.0.1:32768` (private loopback port), database
  `argus_walkthrough_t31_20261209_101509`, with the owner, migrator and
  restricted `argus_runtime` roles. Migrations ended at
  `20261130133306_0015_category_budget_plans`; the non-admin
  `user@example.test` account was seeded.
- ASP.NET backend process on `127.0.0.1:3101` using the restricted
  `argus_runtime` login.
- Next.js 16.4.6 frontend on `localhost:3100`, pointing only at the isolated
  backend.
- The operator approved the alternate 3100/3101 origin. The normal development
  frontend and backend at `3000`/`3001` and the development `argus` database
  were not touched.

Tool versions: .NET SDK 10.0.115; Node 26.10.0; Playwright 1.65.2; Chromium
builds under `~/.cache/ms-playwright`.

### Fixture manifest

`docs/evidence/thread-31/fixture-manifest.json` records run
`0fabd81a-d290-4251-aa6b-27548d4c1bc8`.

- Six cases: three tasks in a first-import scenario and three in a later
  scenario.
- Every first-import case used a new account with **0 previous imports**, 8
  measured rows and a distinct customer-level synthetic alias. Every later case
  used a new account with **1 committed prior import** (2 rows), 120 measured
  rows, and the same kind of correct alias.
- The shared alias tag `T31 ALIAS TAG 0FABD81A` was active and owned, with six
  owned aliases linked to the active `Groceries` category. Each case's alias row
  returned `suggested_category_id = Groceries` and a
  `suggested_tag_ids` containing the tag. The alias row kept
  `category_decided = false` before the task.
- Descriptions carry the run and case in the first merchant-key word
  (`T1F0FABD81A …`, `T2L0FABD81A …`). This prevents one case or run from leaking
  a suggestion into another through the first-two-words history key.
- A read-only SQL verification against the isolated database returned:
  - first-import accounts: 1 statement each (the measured statement);
  - later accounts: 2 statements each (1 prior + 1 measured);
  - measured statements: 8 or 120 total rows, 8 or 120 imported, 0 suppressed,
    and the matching transaction count;
  - six active aliases with the active tag and `Groceries` category;
  - 24 final rows: the target rows confirmed in their intended categories, the
    untouched alias rows unconfirmed, and every no-evidence row
    `Uncategorised` and unconfirmed.

### Six baseline ledgers

The measured task metric is category-control activations plus deliberate
classification-only navigation. The ordinary import commit and verification
navigation are recorded but excluded from the total.

| Case | Task | Scenario | Category controls | Classification navigation | Total | Commit | Verification navigation |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| T1F | Accept one correct suggestion | First import, 8 rows | 1 | 1 | **2** | 1 | 0 |
| T1L | Accept one correct suggestion | Later, 120 rows | 1 | 1 | **2** | 1 | 0 |
| T2F | One shared category for 3 chosen rows | First import, 8 rows | 6 | 0 | **6** | 1 | 1 |
| T2L | One shared category for 3 chosen rows | Later, 120 rows | 6 | 1 | **7** | 1 | 1 |
| T3F | Different categories on 2 adjacent rows | First import, 8 rows | 4 | 0 | **4** | 1 | 1 |
| T3L | Different categories on 2 adjacent rows | Later, 120 rows | 4 | 1 | **5** | 1 | 1 |

Observed paths and outcomes:

- **T1F/T1L — accept one correct suggestion.** The current shortest reliable
  path is the Transactions one-click row confirmation: the review commit
  (ordinary, excluded), opening the statement's Transactions workspace
  (1 navigation), and clicking the row's `Unconfirmed` category button
  (1 category control). The final target was `Groceries (Expense) Confirmed`;
  the untouched no-evidence and shared rows stayed `Uncategorised`. The review
  category dropdown was not used: the suggestion is preselected, so re-selecting
  it is not a clean single deliberate accept. A controls-only comparison can
  therefore tie at one confirmation control; the end-to-end current path is two
  deliberate actions.
- **T2F/T2L — one shared category for three chosen rows.** The current path is
  one review category picker per target: three targets, each opened and chosen,
  for 6 category controls. The later case additionally opened review page 3
  (the default 50-row page size over 120 rows), for 1 navigation. The final
  targets were `Dining and takeaways (Expense) Confirmed`; the untouched alias
  row remained `Groceries (Expense) Unconfirmed`; the no-evidence row stayed
  `Uncategorised`. The Transactions bulk alternative needs 3 row selections,
  the category picker (2 controls), `Review change` and `Apply`, plus opening
  Transactions: 8 deliberate actions for the same three targets, so it was not
  the shortest baseline. A page-size shortcut costs 2 native-picker actions
  versus the 1 page link.
- **T3F/T3L — different categories on two adjacent rows.** The current path is
  one review category picker per adjacent row: 4 category controls. The later
  case additionally opened review page 3, for 1 navigation. The final targets
  were `Dining and takeaways (Expense) Confirmed` and
  `Travel (Expense) Confirmed`; the untouched alias row remained unconfirmed;
  the no-evidence row stayed `Uncategorised`. The Transactions inline-editor
  path is longer per row (open editor, pick, save), so it was not used.

The picker convention is explicit: the browser automation clicks the native
category select (one physical pointer activation) and then selects the option
programmatically because the operating-system popup is not addressable. Each
category choice is therefore counted as **two** category-control activations
(open + choose). The same convention will be applied to the proposed workflow
in Phases 3–4; no picker step is silently counted as zero.

### Commands and artifacts

Fixture and browser run, from `frontend/`:

```text
ARGUS_WALKTHROUGH_BASE_URL=http://localhost:3100 \
T31_API_SECRET=<isolated app secret> \
T31_WALKTHROUGH_ISOLATED=1 \
T31_FRONTEND_ORIGIN=http://127.0.0.1:3100 \
T31_BACKEND_URL=http://127.0.0.1:3101 \
npx playwright test --config playwright.walkthrough.config.ts \
  tests/e2e/walkthrough/06-import-classification-real.spec.ts
```

The isolation flag is required by the corrected fixture guard. The baseline
spec reads a confirmed row through the candidate `data-confirmed` attribute or
the baseline's separate `Confirmed` badge, so the same measurement script runs
against both revisions. The historical baseline measurement below is unchanged.

Result: 1 passed (23.2 s). The spec writes the manifest after each case through
`frontend/tests/e2e/walkthrough/06-import-classification-fixture.mjs`; the
current review page supplies the reviewed rows and the Transactions workspace
supplies the confirmation and final outcome.

The walkthrough configuration now accepts
`ARGUS_WALKTHROUGH_BASE_URL`, defaulting to the existing
`http://127.0.0.1:3000`, so the operator-approved alternate origin is explicit
rather than a source edit. The spec and fixture are test artifacts; no
production code changed in Phase 1.

SQL verification was read-only against the isolated database; it used the
manifest's synthetic account, statement and description identifiers and printed
no credentials. The raw query/result capture is in the private
`argus-31-walkthrough` temporary directory, not the repository.

### Limits

- The walkthrough ran on a local synthetic stack at an operator-approved
  alternate origin, not production and not the normal development stack.
- Only the current workflow was measured. No proposed review controls,
  interaction savings, keyboard journey, or timing target is claimed; those
  remain Phase 3–4 work.
- The native select’s operating-system popup is not directly clickable by the
  automation; its two-action convention is disclosed above and must be used for
  both sides of the Phase 4 comparison.
- The six cases share the seeded customer but use new accounts and run/case
  merchant keys. Customer-level history from earlier cases is therefore not
  presented as a first-import decision, and the no-evidence controls remained
  `Uncategorised`.
- The measurement is one local run. No publication, deployment, commit or
  development-database change was made.

## Phase 2 — scoped category writes and coherent reads: COMPLETE

### Implementation

- **Category-only PATCH lane.** `StatementImportStore.PatchReviewAsync` now
  detects the isolated category lane: nonempty decisions, no
  `statement_override`, no skip/override/within-file/tag field, and exactly one
  of an explicit `selected_category_id` (a UUID or explicit null) or
  `reset_category_to_suggestion` per decision. After the existing
  quota → account → review-header lock order and editable check, the lane
  validates that every target row belongs to the review, validates every
  explicitly assigned non-null category with the existing owned, active,
  non-system category lock, and updates **only** the target rows'
  `selected_category_id` and `category_decided`. Stored suggestions, duplicate
  state, inclusion, tags, source fields, the account import version and the
  statement override are left unchanged. The review version, summary hash,
  payload accounting and derived counts update in the same transaction. Clear
  writes deliberate null; Restore copies the target row's stored suggestion and
  marks it undecided; a Set of the displayed suggestion still marks deliberate
  provenance. Mixed category/tag/inclusion/group/override requests and explicit
  refresh keep the legacy whole-review path.
- **Coherent review read.** `GetReviewAsync` takes a `FOR SHARE` lock on the
  review header in a separate statement before projecting the header, page and
  filtered total. It takes no account or quota lock on the read path and keeps
  the existing missing/expired/invalid states. A writer's header `FOR UPDATE`
  therefore waits and the read cannot mix a header from one version with rows
  from another.
- **Test-only read seam.** `IImportReviewReadObserver` is a no-op singleton in
  production and is injected only by the test host. The test host pauses between
  the header projection and the row/count reads to prove the lock serializes a
  competing writer. There is no request or environment toggle.

### Tests added

- `StatementImportContractTests.CategoryOnlyMultiRowAssignmentWritesExactlyItsExplicitTargets`
  — a two-row assignment in one request, with the third row's alias evidence
  changed after preparation; both targets change and the neighbor snapshot does
  not.
- `StatementImportContractTests.CategoryOnlyPatchWritesOnlyExplicitTargetsAndPreservesNeighborEvidence`
  — Set, Clear and Restore with evidence changed for the other row before each
  action; full row snapshots; explicit refresh recomputes the new alias evidence
  independently; accepting the displayed suggestion still moves version and
  provenance.
- `StatementImportContractTests.CategoryOnlyPatchValidationFailuresLeaveTheReviewUnchanged`
  — missing, duplicate and foreign row IDs; stale version; mixed valid/invalid
  categories; foreign, system, archived and deleted categories; every refusal
  leaves version, hash and rows unchanged, and a later valid deliberate choice
  still succeeds.
- `StatementImportContractTests.CategoryOnlyPatchRejectsCategoryArchivedBeforeCommit`
  — a successful PATCH followed by category archival is rejected at commit
  without statements or transactions.
- `StatementImportConcurrencyTests.PagedReadWaitsForCompetingWriterAndReturnsOneVersion`
  — two sessions for one customer; the read pauses after its header, the
  competing PATCH waits on the header, the read returns the old coherent version
  and zero categorised rows, then the PATCH returns version 2 with one
  categorised row.

### Failing-before and passing-after evidence

A temporary pre-fix source removed the category-only branch dispatch and made
the header-lock helper a no-op while keeping the new tests and seam. The two
regression tests then failed for the intended reasons:

- The category test failed because the legacy whole-review refresh changed the
  neighbor's `suggested_category_id` after the alias evidence changed.
- The concurrency test failed because the competing PATCH completed with HTTP
  200 and version 2 while the read was paused, so the read would project a mixed
  state.

The final source restored both tests and they passed (2/2). The focused import,
concurrency, fault and customer-scope suite passed; the final-run result is
recorded below. Format and the Release build were clean.

### Verification results

```text
format: dotnet format both projects --verify-no-changes -> clean
format: style IDE0005 both projects --severity info -> clean
build: dotnet build -c Release -warnaserror -> 0 warnings, 0 errors
focused: node scripts/run-backend-tests.mjs --filter "FullyQualifiedName~StatementImportContractTests|FullyQualifiedName~StatementImportConcurrencyTests|FullyQualifiedName~StatementImportFaultTests|FullyQualifiedName~CustomerDbScopeTests"
```

The final focused run passed **110/110** in 3 m 22 s, 0 failed and 0 skipped.
The earlier run passed 109/109 before the multi-row category test was added. The
existing import policy and fault suites are unchanged and pass, covering the
Phase 2 preservation criteria for ordinary rejection, skipped/suppressed rows,
all-suppressed commits and the failed/ambiguous commit boundaries.

### Limits

- The category-only lane still reads the full review to preserve the existing
  digest and counts; it writes only target rows. That read is bounded by the
  existing review-size limit and is not a new latency target.
- The read seam is a production-assembly interface but resolves to a no-op in
  the normal host; only the test host injects a pausing observer.
- The frontend has not yet been wired to new category controls; that is Phase 3.
- This is local synthetic evidence, not production, deployment or publication.


## Phase 3 — review controls and same-attempt recovery: COMPLETE

### Implementation

- **One client owner across views.** `page.tsx` no longer remounts
  `ReviewWorkspace` with a key. The workspace reconciles new server data into
  its state when the incoming version is at least the confirmed version; a
  stale view is re-read once instead of replacing newer local decisions. Page,
  sort and filter changes keep batch selections and clear a row target that is
  no longer displayed.
- **Deliberate suggestion acceptance.** A row with an unconfirmed suggestion
  shows a named `Accept <category>` control. It sends the suggestion UUID
  captured by the displayed row, even when the row's selected category UUID is
  different. The row then shows `Saved for import`; an untouched suggestion
  shows `Not confirmed`. Ordinary commit remains available with unresolved
  categories.
- **Eligible UUID selection.** A new Select column and the Quick category panel
  hold explicit row UUIDs. Only rows that can become transactions are
  selectable: skipped, invalid, and suppressed-without-override rows are
  disabled. A row made ineligible by a skip or group decision leaves the
  selection; selected rows on other pages stay selected. One batch is capped at
  the backend's 200-decision limit and has an explicit Clear selection action.
- **Persistent quick chooser.** Choosing a row's Quick choose opens a persistent
  category panel. A category click sends only that row's UUID, and on success
  advances the target to the next undecided eligible row on the page without
  reopening the chooser. A second rapid activation while the first request is
  in flight is ignored, and a view change prevents a delayed response from
  advancing the target onto a hidden row.
- **Stale and uncertain changes.** Every PATCH is bound to the last confirmed
  review version. A version conflict shows a manual Reload review action and
  never retries by itself. An unavailable reply is reported as unconfirmed, is
  not applied locally, and the next deliberate action stays bound to the same
  confirmed version. An unavailable category is not applied to the target or a
  neighbor.
- **Exact-attempt commit recovery.** Before every normal or repeat-confirmed
  commit, the exact `(review id, expected version, confirmed summary hash)`
  tuple is stored as one opaque base64url `sessionStorage` token. If the browser
  cannot store it, the commit is not sent. The recovery panel offers only the
  same tuple; a confirmed receipt re-applies the commit, while a deleted,
  conflicting, expired or otherwise definitive receipt is reported without
  routing. Auth interruption, malformed/lost replies and unavailable storage
  keep the record and never claim success or failure. No category, row or
  statement data is stored with the record.
- **Sign-in return journey.** The proxy, login page and session-expiry action
  now validate and preserve `/imports/review/<uuid>` with its page, sort and
  filter options. After an absent-session sign-in the customer returns to the
  same review view, where the recovery tuple is still in this tab. Goal return
  destinations are unchanged.

### Tests added

`frontend/tests/app/imports/review/page.test.tsx`:

- Named suggestion acceptance with differing suggestion and selected UUIDs.
- Selection and opening the chooser do not write.
- Quick chooser advances across two different categories without reopening.
- Rapid in-flight category activation is ignored.
- Off-page selection survives page and filter changes and sends exactly the two
  selected UUIDs.
- The 200-row cap refuses the 201st selection, and Clear removes the target.
- A view change prevents a delayed response from advancing the chooser.
- An uncertain PATCH does not resubmit; the next deliberate request uses the
  same confirmed version.
- A version conflict offers manual reload and never retries.
- An unavailable category changes neither the target nor a neighbor.
- Only eligible rows are selectable; a skipped row leaves the selection.
- Clear and Restore send deliberate null/reset payloads and leave a neighbor
  untouched; Restore leaves the stored suggestion unconfirmed.
- Ordinary commit stays available with unresolved categories.
- One opaque tuple is saved before commit, is the only recovery record, and is
  cleared on verified success.
- Reload while the first commit reply is outstanding recovers with the frozen
  tuple even when the reloaded review reports a different version and hash.
- A missing review read still recovers through the tuple.
- Auth interruption keeps the tuple and offers a sign-in return to the review.
- Unavailable and rate-limited checks keep the attempt and never resubmit a
  replacement request.
- Storage-set and storage-read failures block or warn without a request.
- Deleted and conflicting receipts are terminal and never report success.
- Expiry is terminal and does not encourage re-upload.
- Rejected and uncertain repeat overrides send no commit; a confirmed override
  freezes the post-override tuple for recovery.
- Absent-session and expired-backend-session redirects preserve the review view.

`frontend/tests/lib/goal-return.test.ts` adds review return validation and
canonicalization. `frontend/tests/lib/server/import-actions.test.ts` adds
`authRequired` for a missing session and maps a thrown commit transport to
`unavailable`. `frontend/tests/lib/server/backend-client.test.ts` proves a
malformed 200 commit body and a lost request map to `unavailable`.

### R31-07 and R31-08 disposition

- **R31-07 (real sign-in return journey).** Addressed in this phase at the
  component/helper level: the review page builds a validated return path, the
  proxy and login page preserve it, the session-expiry action keeps it, and
  component/helper tests cover the round trip. The tuple survives the same-tab
  sign-in because it is stored in `sessionStorage`.
  **Closed (2026-12-10):** the repeat Phase 4 recovery run cleared the session
  cookie after the held reply, returned through the login page with the review
  return path, signed in as the same account, and recovered the statement from
  the same frozen tuple. The earlier retained walkthrough did not exercise that
  round trip.
- **R31-08 (deleted-operation retry proof).** Addressed in this phase: a
  same-tuple check returning `import_deleted` is terminal, routes nowhere,
  clears the record and offers no further attempt. Phase 4 records the
  corresponding database/API fault evidence on the real stack.

### Verification results

```text
frontend: npm run test -- tests/app/imports/review/page.test.tsx tests/app/transactions/transactions-workspace.test.tsx tests/lib/server/import-actions.test.ts tests/lib/server/backend-client.test.ts tests/lib/goal-return.test.ts
```

The Plan's focused command passed **188/188** in 7.5 s across 5 files. The full
frontend unit suite passed **604/604** in 15.8 s across 55 files. The 200-row cap
test is a deliberate stress case and has a 20 s timeout so it is not timing out
under the full suite's parallel load.

```text
frontend format: npm run format:check -> clean
frontend lint: npm run lint (max-warnings 0) -> clean
frontend build: npm run build -> succeeded
```

### Limits

- These are component and server-action tests with mocked backend calls. They
  prove intent, payloads, ordering and recovery behavior; they do not prove the
  real-stack interaction saving or persistence. Phase 4 performs the matched
  real-stack comparison.
- The sign-in return test exercises the page's redirect/return path and the
  helper's validation, not a live browser sign-in. The real journey is part of
  Phase 4's browser work.
- `sessionStorage` is jsdom storage. The tests use the same helper the browser
  uses, including opaque encoding and strict decoding, but browser quota and
  privacy-mode behavior are simulated only by throwing accessors.
- Suggestion/selected mismatch is synthetic to prove the acceptance payload is
  the displayed suggestion UUID; normal server data keeps them equal while a
  suggestion is untouched.
- No backend source changed in Phase 3. No commit, push, deployment or
  development-database change was made.

## Independent review correction pass

The independent implementation review of the uncommitted Phases 1–3 tree
returned NO-GO with five blocking, three medium and one low finding. The
blocking findings were corrected before Phase 4 was run:

- **Fixture safety.** The walkthrough now requires
  `T31_WALKTHROUGH_ISOLATED=1`, the exact isolated backend
  `http://127.0.0.1:3101` and frontend origin `http://127.0.0.1:3100` before
  any login or mutation. It refuses a target that already has open reviews,
  never lists-and-abandons another draft, and cleans up only review IDs recorded
  by this exact run. The browser origin is also required to be the isolated
  `:3100` origin before the mutating specs call the fixture. Unit tests prove a
  wrong/unmarked target sends no request and an existing open review is refused
  without an abandon call. The recorded Phase 1 measurements remain the
  baseline; the cleanup change does not alter the measured current-workflow
  path, and Phase 4 used the corrected fixture.
- **Stale targeting and acknowledgements.** A successful mutation now clears
  the batch selection and row target; a newer version invalidates targeting
  made at the old version; an older acknowledgement is rejected when a newer
  read has already been adopted; a version or identity conflict, incomplete
  response, unavailable write or auth loss stops editing and commit until a
  real review read succeeds. The filtered-view category path no longer forces a
  refresh.
- **Activation authority.** A category activation is bound to the target that
  was actually pressed (pointer-down target / keyboard repeat and detail
  checks). A repeated pointer or keyboard activation after the chooser advances
  is ignored; a deliberate new activation for the newly presented row remains
  allowed. The chooser does not cross a page boundary.
- **Commit proof.** The commit client now requires a body-confirmed outcome: a
  well-formed statement UUID for success, or a known error code in the response
  body for a refusal. Non-JSON 404/410, malformed 201 bodies, 429 and generic
  statuses stay unavailable. Initial and repeat-confirmed commits share that
  interpreter. A deleted receipt is reported as not proving the exact attempt;
  a different tuple receives the same deleted marker, and a new backend test
  records that fact. Normal and recovery navigation require verified success.
- **Recovery availability and key.** The exact tuple is saved before the
  request. A blocked storage read/write falls back to mounted-page memory
  without overwriting an unreadable record; a different existing record blocks
  another commit until it is checked. The review URL key is canonicalized, so
  an alternate UUID spelling finds the same record. The unavailable-review copy
  no longer advises re-upload when a commit may be unsettled.
- **Eligibility and inspection.** The new controls exclude skipped, invalid,
  suppressed-without-override and unresolved repeated rows, and no longer offer
  Accept for an archived or missing suggestion. Selected rows can be inspected,
  counted on/off the page and deselected individually. A page-wide selection
  that would exceed 200 is refused as a whole, not truncated.
- **Auth and evidence.** A real backend 401 is marked as an access interruption
  and offers a sign-in return to the current review view. The concurrency suite
  now races a membership-changing filter (untagged) against a paused read and
  checks the header, rows and `page.total` together. The lost-reply replay test
  now makes a category choice, compares transaction IDs/categories/confirmed
  flags/versions, applies a later transaction category edit and proves the
  replay leaves that edit untouched.

The review's blocking gates were therefore addressed before the Phase 4 run.
This was a correction pass, not a second independent review; the operator
decides whether another review is wanted.

## Phase 4 — real-stack comparison and recovery evidence

### Isolated stack and revisions

The isolated stack was restarted from the final source for this measurement:
the backend compiles the current `backend/` tree on `127.0.0.1:3101`, the
Next.js dev server serves the current `frontend/` tree on `localhost:3100`, and
the disposable PostgreSQL container remains
`argus_walkthrough_t31_2fdfc70098e5` on `127.0.0.1:32768`. The normal
development services at `3000`/`3001` and the development `argus` database were
not used. The fixture refused any other target before login.

The source baseline is still `6b82b0f4ff20befdd7754b62a83d2038711233ff` plus
the uncommitted Phase 1–3 changes and the review corrections. Nothing was
committed, pushed, deployed or merged.

### Six matched comparisons

The Phase 4 walkthrough
`frontend/tests/e2e/walkthrough/07-import-classification-proposed-real.spec.ts`
used a fresh run and fresh accounts for the same six fixtures. The ordinary
commit and verification navigation are excluded from the task total.

| Case | Task | Scenario | Baseline controls + nav | Proposed controls + nav | Proposed total | Delta |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| T1F | Accept suggestion | First import, 8 rows | 1 + 1 = 2 | 1 + 0 = 1 | **1** | -1 |
| T1L | Accept suggestion | Later, 120 rows | 1 + 1 = 2 | 1 + 1 = 2 | **2** | 0, tie |
| T2F | Shared category, 3 rows | First import, 8 rows | 6 + 0 = 6 | 4 + 0 = 4 | **4** | -2 |
| T2L | Shared category, 3 rows | Later, 120 rows | 6 + 1 = 7 | 4 + 1 = 5 | **5** | -2 |
| T3F | Adjacent different categories | First import, 8 rows | 4 + 0 = 4 | 3 + 0 = 3 | **3** | -1 |
| T3L | Adjacent different categories | Later, 120 rows | 4 + 1 = 5 | 3 + 1 = 4 | **4** | -1 |

Five comparisons are strictly fewer and preserve the intended result. The
later accept comparison ties at 2: the suggestion row is the 113th row, so it
sits on review page 3 at the default 50-row page size. The new review path is
one page-3 navigation plus one Accept control; the baseline is one Transactions
navigation plus one confirmation control. The review's old per-row picker
would be 3 actions, but the baseline's shortest path is 2. Under the Plan's
end-to-end metric this is a tie, not a strict improvement. The Plan's Phase 4
criterion 79 therefore remains **unchecked**. No fixture or page-order change
was used to hide it. The other five comparisons show a strict improvement, and
the proposed workflow is not worse anywhere.

### Row verification across the review

The seventh, non-measured V1L case selected three shared rows by UUID on page 3,
moved to page 1, reversed the date sort to bring the measured rows into view,
applied and cleared the possible-duplicates filter to hide and restore every
selected row, then applied the shared category from page 1. It committed and
verified the same 3 targets plus the untouched alias and no-evidence row. The
ledger records 3 selections, 1 category choice, 1 page-3 open, page-1 open,
sort reversal and both filter actions; the ordinary commit and Transactions
navigation are separate.

Read-only SQL against the isolated database for all seven statements
(six measured plus the traversal) returned:

- 8 or 120 total/imported rows, 0 suppressed or skipped, and exactly matching
  transaction counts;
- 29 expected final rows with **0 mismatches** for category display name and
  `category_confirmed`, including the untouched alias remaining unconfirmed and
  the no-evidence row remaining `Uncategorised`;
- the target transaction descriptions, dates and amounts preserved (for
  example the three shared targets remain `2025-02-23/-30.00`,
  `2025-02-25/-50.00` and `2025-02-28/-80.00`).

The retained 2026-12-09 SQL is a marked-row check. It joins 29 expected
descriptions and reports mismatches only for rows that join; it cannot detect a
missing expected row or an unintended category on one of the other 8/120
statement rows. That is why the earlier evidence did not prove the complete-row
claim. The 2026-12-10 repeat run below replaced it with a full-row verifier.

#### 2026-12-10 repeat run: full-row verification and real sign-in

A fresh disposable PostgreSQL 16 stack was provisioned at the same isolated
3100/3101 target. The normal development stack at 3000/3001 and the development
database were not used. The proposed-workflow walkthrough passed all six
comparisons again with the same totals: accept first 2→1; accept later 2→2 tie;
shared first 6→4; shared later 7→5; adjacent first 4→3; adjacent later 5→4.

The new `verifyStatementRows` fixture function reads every transaction in each
committed measured statement through the real transactions query API, filters by
`statement_import_id` with `visibility=all`, and compares the exact description,
transaction date, amount, financial account id, currency, direction, statement
id, hidden and effective-hidden flags, assigned tag ids, category display name,
category id and `category_confirmed` value with the fixture's full expected row
set. It reports missing, unexpected and mismatched rows and a canonical SHA-256
over those fields. Results for the six measured statements plus the V1L
traversal:

| Case | Scenario | Expected rows | Actual rows | Missing | Unexpected | Mismatches | Expected = actual hash |
| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |
| T1F | First import, 8 rows | 8 | 8 | 0 | 0 | 0 | yes |
| T1L | Later, 120 rows | 120 | 120 | 0 | 0 | 0 | yes |
| T2F | First import, 8 rows | 8 | 8 | 0 | 0 | 0 | yes |
| T2L | Later, 120 rows | 120 | 120 | 0 | 0 | 0 | yes |
| T3F | First import, 8 rows | 8 | 8 | 0 | 0 | 0 | yes |
| T3L | Later, 120 rows | 120 | 120 | 0 | 0 | 0 | yes |
| V1L | Traversal, 120 rows | 120 | 120 | 0 | 0 | 0 | yes |

The full-row verifier is tied to `proposed-manifest.json` run
`1429f5a5-40b9-4920-9041-89da6c6ef720`. It checks every filler row as well as
the marked targets, untouched suggestions and no-evidence rows.

The recovery walkthrough also passed on this stack with the real same-tab access
lapse. After the held reply and reload, the test cleared the Next session
cookie, navigated to the review route, was redirected to
`/login?returnTo=/imports/review/<uuid>`, signed in as the same account, and
found the same opaque tuple in `sessionStorage`. The browser reads the tuple
after `route.fetch()` has returned, so the record is described as present while
the reply was held; the application saves it before the request. The retained
manifest's field was corrected to that label with a provenance note; it does not
claim a pre-request browser observation. Checking it recovered the durable
statement. The run also created a run-owned rollback
category, archived it, received the authoritative `category_unavailable`
screen, and restored it. The recovery manifest run is
`30ec7151-035c-42b0-85ad-d15f881b0da6`.

A read-only SQL check tied to that recovery run returned: the deliberately
deleted lost-reply statement has 0 statements and 0 transactions, its receipt
state is `Deleted`, and the operation has 1 receipt; the rollback account has 0
statements and the rollback operation has 0 receipts. These are the
2026-12-10 repeat-run results, not the 2026-12-09 counts quoted below.

### Recovery, deleted receipt and rollback

`frontend/tests/e2e/walkthrough/08-import-commit-recovery-real.spec.ts` passed
on the same isolated stack:

- **Lost reply after a durable commit.** The first commit's Next server-action
  response was held after the real backend committed. The page was reloaded
  while the reply was outstanding, the opaque tuple was found, and **Check
  earlier commit** replayed the exact tuple to the statement. The API detail
  before the deliberate deletion showed 8 total/imported rows. In the
  2026-12-10 run the session cookie was also cleared, the review route returned
  through the login page, the same account signed in, and the same tuple was
  still present and recovered the statement.
- **Deleted receipt.** The recovered statement was deleted through the API. The
  same tuple in the browser produced `import_deleted` and did not navigate. A
  different tuple (`version + 1`, different hash) also returned HTTP 410
  `import_deleted`, proving the deleted response does not identify the exact
  attempt. The 2026-12-09 run's SQL showed 0 statements and 0 transactions for
  that statement, one tombstoned `Deleted` receipt, and one receipt for the
  operation; the 2026-12-10 repeat run reproduced the same assertions above.
- **Rollback.** A second review selected a category created for that run, the
  category was archived through the real API, and commit returned the
  authoritative `category_unavailable` screen with no statement navigation and
  no recovery tuple. The 2026-12-09 run's SQL showed 0 statements for that
  review's account and 0 receipts for its operation; the 2026-12-10 repeat run
  reproduced the same assertions. The run-owned category was restored
  afterwards; no shared category was mutated.
- **Filtered-membership race.** The backend concurrency suite now pauses a
  `untagged=true` read after the header and lets a competing tag PATCH change
  membership. The read returns the old total/rows under the shared lock; the
  PATCH waits; the later read returns the new total. The earlier category-only
  paused test remains.

The browser fault is a held server-action response after the real backend
commit; it is not a production switch. The rollback is a real archived-category
refusal, not the test-only precommit injector. There is no production pause
hook, so the membership race is proven deterministically in the backend suite
and by the real filtered reads, not by forcing a production interleaving.

### Runbook

`docs/statement-import-runbook.md` now documents the named Accept, explicit
UUID batch selection (200 limit, version invalidation, on/off-page inspection),
the persistent quick chooser, deliberate versus untouched suggestions, the
confirmed-at-commit behaviour, the successful/uncertain/expired/deleted states,
the opaque exact-attempt recovery, the mounted-memory fallback, and the rule
not to re-upload as a substitute for an unverified exact attempt. The old
sentence that import commit never confirms a category was removed. The runbook
was inspected against the implemented client, read and receipt behaviour; no
unmatched runtime check was claimed.

### Phase 4 result

- Criterion 79 — **unchecked**: five of six comparisons are strictly fewer;
  the later accept task ties at 2 actions for the reason above.
- Criterion 80 — **met in the 2026-12-10 repeat run**: the full-row verifier
  checked every transaction in all six measured statements and the V1L
  traversal; all seven statements had 8 or 120 expected and actual rows with 0
  missing, 0 unexpected and 0 category/confirmation/amount mismatches.
- Criterion 81 — **met**: the lost-reply, deleted-receipt and rollback evidence
  distinguish durable success from refusal and tombstone; only the exact tuple
  recovers a success.
- Criterion 82 — **met**: the runbook covers decisions, uncertain/terminal
  states, exact-attempt retry and the re-upload warning, and was corrected on
  2026-12-10 to match the implemented behaviour.

The Phase 4 criterion 79 tie was settled by the operator on 2026-12-09: the
disclosed tie is accepted, the criterion remains unchecked, and no cross-review
suggestion surface is authorized. The 2026-12-10 repeat run restored criterion
80 with full-row verification. The Plan therefore records 13 of 14 criteria
verified, with only the accepted criterion 79 tie unchecked. No publication or
deployment follows from any of this evidence.

### Limits

- The comparison is one local run per workflow on synthetic fixtures, not
  production traffic or a timed performance claim.
- The later accept tie is a genuine end-to-end result; the review does not
  claim a strict saving there.
- The lost-reply simulation holds a real server action response; it does not
  reproduce every proxy or network failure mode.
- The deleted receipt cannot prove which tuple committed; the UI says so. The
  database tombstone is the authoritative terminal state.
- The rollback uses an archived category, not the test-only precommit fault
  injector.
- The membership race's production interleaving is not forced; the
  deterministic backend test and filtered real reads are the evidence.
- No independent re-review of the correction pass, no commit, push,
  deployment or development-database change was made.

## Final independent implementation review and correction pass (2026-12-10)

A final independent Specialist review of the uncommitted working tree returned
NO-GO: 0 critical, 2 high, 6 medium and 2 low findings. Both high findings were
corrected in the working tree. The disposition below is the evidence for that
correction pass; it is not a second review.

### Blocking findings corrected

- **R31-F01 — stale page controls.** The review workspace now adopts rows, page
  metadata, filters, version and summary hash as one snapshot. A requested view
  whose read is older than the confirmed version stays read-only: the fieldset,
  row selection, quick chooser, repeat confirmation and commit footer are
  disabled until a coherent read arrives, with a status notice and a manual
  reload. A same-version read after an uncertain write clears the blocked state
  but retires the old batch and chooser target and requires fresh deliberate
  selection. A category-inventory failure also retires the target. Regression
  tests cover a stale page read after a save, an uncertain batch followed by a
  same-version read, and chooser/reactivation ordering.
- **R31-F02 — wrong-customer receipt erasure.** The commit action now re-reads
  the review under the same session before treating `not_found` as
  authoritative. A live or expired owned review keeps the ordinary
  `not_found` outcome; a not-found or unavailable re-read marks the result
  `ownershipUnverified`. The recovery UI and workspace keep the exact tuple and
  report that the attempt cannot be proven under the current sign-in. Commit
  answers are also checked against the endpoint's status/body pairs, and a
  settled record is removed only when it still matches the settled tuple.
  Tests cover the ambiguous 404, the owned 404, an unavailable re-read, a
  wrong-customer check followed by recovery as the original customer, and
  status/body mismatches.

### Nonblocking findings settled

- **R31-F03 — Phase 4 whole-row evidence.** The 2026-12-09 retained SQL was a
  marked-row check. The 2026-12-10 repeat run added the full-row verifier and
  restored criterion 80: all seven statements had 8 or 120 expected and actual
  rows with 0 missing, 0 unexpected and 0 mismatches.
- **R31-F04 — baseline script drift.** The Phase 1 spec reads a confirmed row
  through either `data-confirmed` or the baseline `Confirmed` badge; the
  isolated flag is documented in the command. The guarded spec entry points now
  validate in `test.beforeAll` so discovery is not broken without the flag. The
  recovery rollback creates and archives a run-owned category instead of
  mutating the shared Travel category. The 2026-12-10 repeat run exercised the
  corrected entry points and the run-owned rollback. The Phase 1 baseline script
  was not re-run against the baseline revision, so its historical measurement
  stands.
- **R31-F05 — real sign-in round trip.** Closed by the 2026-12-10 repeat run:
  the session cookie was cleared, the review route redirected through the login
  page with the review return path, the same account signed in, and the same
  frozen tuple was still present and recovered the statement.
- **R31-F06 — acknowledgement validation.** The shared review-summary
  validator now requires every blocker and count field the UI uses; the refresh
  response uses it too. The workspace compares a same-version acknowledgement
  with the hash of the adopted read, not an older render, and the repeat
  override requires a new version, a matching review identity, an active
  `statement_override` and no version gap before it may commit. Tests cover an
  incomplete summary, a matching read adopted while a request is outstanding,
  a repeat override that produces no new version, and a new-version
  acknowledgement with the override inactive.
- **R31-F07 — runbook and no-record screen.** The runbook no longer says import
  commit never confirms a category or directs every classification to
  Transactions. The unavailable-review screen explicitly says when this tab has
  no saved attempt and does not present re-upload as a safe substitute; a
  component test covers the no-record notice.
- **R31-F08 — one-click Transactions state.** The row category chip and the
  inline editor now share in-flight coordination: a pending inline save blocks
  the row chip, and a pending chip or tag save disables the inline editor's
  save and close controls. The confirmed chip keeps the border-only styling
  and now carries a visually hidden `Confirmed` label instead of a visible
  badge. Tests cover both overlap directions.
- **R31-F09 — quick-choice and inspection edges.** Repeat-key suppression is
  cleared by a fresh pointer or non-repeat key gesture, so an unconsumed repeat
  keydown cannot swallow the next activation. Off-page inspection now shows the
  source line and transaction date with the description.
- **R31-F10 — duplicated structural constants.** The review page sizes are
  shared from `frontend/src/lib/import-review-view.ts`, and the commit tuple key
  derives its namespace from `PRODUCT_SLUG`. The existing `argus` key is
  unchanged.

### Verification run after the first correction pass

```text
frontend: npm run test -> 637/637 passed across 56 files
frontend: npm run format:check -> clean
frontend: npm run lint (max-warnings 0) -> clean
frontend: npm run build -> succeeded (Next.js 16.4.6, TypeScript clean)
backend: four dotnet format checks -> clean
backend: dotnet build -c Release -warnaserror -> 0 warnings, 0 errors
backend: focused StatementImportContractTests / StatementImportConcurrencyTests /
         StatementImportFaultTests / CustomerDbScopeTests -> 113/113 passed
phase 4: proposed walkthrough -> 1 passed (28.5 s), six comparisons + V1L full-row
phase 4: recovery walkthrough -> 1 passed (5.5 s), real sign-in and run-owned rollback
phase 4 repeat SQL: deleted statement 0 statements / 0 transactions / Deleted / 1 receipt;
                    rollback account 0 statements / 0 receipts
git: git diff --check -> clean
```

The 2026-12-10 repeat run restored criterion 80 and closed the real sign-in
evidence gap. The disposable stack remained running while the focused re-review
was performed, which the review correctly flagged; it has now been stopped. The
normal development stack at 3000/3001 and the development database were not
used. No commit, push, deployment or development-database change was made.

## Focused re-review and second correction pass (2026-12-10)

The focused Specialist re-review of the corrected tree returned NO-GO with one
high finding (R31-F02 still open), three medium findings (R31-F03, R31-F06,
R31-F11) and two low findings (R31-F12, R31-F13). The dispositions are:

- **R31-F02 — ownership proof made strict.** The generic review GET is no
  longer used as commit-not-found proof. A dedicated
  `getImportReviewOwnership` accepts only a well-formed 200 summary whose id
  matches the requested review, or a 410 whose parsed body explicitly names
  `review_expired`. A bare or malformed 410, a 404, a 500 carrying an expiry
  word, a malformed 200, a different review id and a transport failure are all
  `ambiguous`; the exact tuple is kept and the UI reports that the attempt
  cannot be proved under this sign-in. Tests cover each response shape at the
  client and action boundary, and the original-customer recovery test remains.
- **R31-F03 — full-row verifier strengthened.** The verifier now compares
  transaction date, amount, financial account id, currency, direction, statement
  id, hidden and effective-hidden flags, assigned tag ids, category display
  name, category id and `category_confirmed`; the SHA-256 covers all of those
  fields. It still generates expectations from the exact fixture rows, pages
  the transactions API, and rejects duplicate, missing and unexpected
  descriptions. The repeat proposed run again returned 8/120 expected and
  actual rows with 0 missing, 0 unexpected and 0 mismatches for all seven
  statements, with matching hashes.
- **R31-F06 — repeat and refresh handling.** `confirmRepeat` now blocks if a
  newer review read was adopted while the override PATCH was in flight, before
  it can install the older acknowledgement or start a commit. The explicit
  Refresh duplicates action now requires a complete review summary and sends
  failures through the uncertain-mutation handler, so a lost acknowledgement
  stops edits. Regression tests cover both.
- **R31-F11 — evidence separated by run.** The 2026-12-09 SQL counts are
  labelled as historical; the 2026-12-10 repeat run has its own proposed and
  recovery manifests and a run-matched read-only SQL check. The browser tuple
  marker is now `opaque_tuple_present_while_reply_held`, matching the assertion
  after `route.fetch()` returns.
- **R31-F12 — run state corrected.** The disposable stack was still running
  while the re-review was performed. It has now been stopped, and the evidence
  says so. The retained private repeat-run script now starts the frontend with
  `-H 127.0.0.1`; the 2026-12-10 run itself listened on `*:3100` and that
  operational limit is recorded rather than rewritten.
- **R31-F13 — dependency-inventory command.** The skill no longer tells the
  auditor to invoke `npx`; it prefers the exact-commit CI result or an
  already-installed `./node_modules/.bin/audit-ci`, and reports the local audit
  as not run when neither is available.

Verification after the second correction pass: frontend `npm run test`
**641/641** across 56 files; format:check clean; lint at max-warnings 0 clean;
Next.js build succeeded with TypeScript clean. The backend was unchanged in
this pass; its focused suite remains 113/113 from the prior run. The final
proposed walkthrough passed in 28.5 s and the final recovery walkthrough in
5.5 s on the fresh stack. A third independent review was then requested. No
commit, push, deployment or development-database change was made.

## Third re-review and success-status correction (2026-12-10)

The third focused review returned NO-GO with one high finding, no medium
findings and two low findings. The dispositions are:

- **R31-F02 — exact success status.** The ownership lookup accepted any
  successful HTTP status, so a matching summary delivered with 201, 202 or 206
  could still be treated as proof and clear the exact recovery record. Positive
  proof now requires `response.status === 200`; the typed 410
  `review_expired` path remains; every other status, malformed body, wrong
  review id and transport failure is `ambiguous` and keeps the tuple. The
  client test now covers matching summaries with 201, 202 and 206, and the
  action suite covers the resulting `ownershipUnverified` outcome.
- **R31-F11 — retained marker evidence.** The captured recovery manifest still
  used `opaque_tuple_present_before_request`. It now uses
  `opaque_tuple_present_while_reply_held` with a provenance note explaining
  that the browser read occurred after `route.fetch()` returned while the reply
  was held, not before the request.
- **R31-F12 — future loopback bind.** The retained private repeat-run script
  now starts the frontend with `-H 127.0.0.1`. The 2026-12-10 run's `*:3100`
  listener is recorded as an operational limit rather than rewritten.

The third review confirmed the complete-row verifier (R31-F03) and the
repeat/refresh lifecycle (R31-F06) as resolved. Verification after the status
correction: frontend `npm run test` **641/641** across 56 files; format:check
clean; lint at max-warnings 0 clean; Next.js build succeeded with TypeScript
clean. The backend was unchanged; its focused suite remains 113/113. The
recorded full-row and real-sign-in walkthrough evidence stands. A fourth narrow
independent review was then run. No commit, push, deployment or
development-database change was made.

## Fourth review and implementation-gate closure (2026-12-10)

The fourth narrow independent review returned **GO** with 0 critical, 0 high, 0
medium and 0 low findings. It confirmed that the ownership lookup accepts only
an HTTP 200 with a well-formed summary for the requested review, or a typed 410
`review_expired`. Matching summaries at 201, 202 or 206, malformed bodies, a
different review id, 404, 401, 429, wrong-status expiry and transport failures
all keep the exact tuple and report `ownershipUnverified`. Reverting only the
status check to `response.ok` made 201/202/206 incorrectly definitive, proving
the new tests distinguish the previous implementation. The review also
confirmed the corrected recovery marker, the stopped stack, and the loopback
setup for future runs.

The implementation gate is closed. This GO does not authorise publication. The
previously reviewed 504-row comparison, real same-tab sign-in recovery and
repeat/refresh lifecycle stand. Frontend `npm run test` is **641/641** across 56
files; format, lint and the Next.js build are clean; the unchanged backend's
focused suite remains 113/113.

## Publication (2026-12-10)

The work was committed and opened for review as **PR #64**,
`work/argus-31-import-classification` into `main`, based on `main` `3d6691e`.
Commits:

- `f49328d` backend category write lane and coherent review read;
- `2ccd290` review controls and exact-attempt recovery;
- `59ed811` Transactions refinements;
- `ac3916d` walkthroughs, evidence and runbook;
- `ac0c0ef` working agreement and dependency-inventory skill.

The local pre-push battery passed: frontend format:check, lint, 641/641 unit
tests, production build and 35/35 Playwright end-to-end; backend four format
checks, Release build with 0 warnings/0 errors, full isolation 742 passed with
1 skipped performance test (743 total, 9m16s), and the separate performance
suite 11/11 (5m33s). The isolated Phase 4 proposed walkthrough passed in 28.5 s,
the recovery walkthrough in 5.5 s, and the full-row verifier checked 504/504
rows with 0 missing, 0 unexpected and 0 mismatches.

GitHub checks were pending at publication. No merge or deployment was
performed; merge is the operator's decision.
