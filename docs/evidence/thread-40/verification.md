# Thread #40 — Baseline implementation verification

Scope: accepted Plan v2, source revision
`4e25a551734e5ccd410c7150e7fb053d115e67b5` plus uncommitted implementation
on `work/argus-40-database-baseline`. Execution on 2026-12-30, session
`ses_1798634626287604359_8baabef9`. The working tree changes were not staged
or committed. No development database, real data, credentials or existing
Docker volume was used.

## Catalog and logical contents

From the repository root, run
`node scripts/capture-baseline-reference.mjs "$scratch/current" --compare`
with a new output directory. It invokes the normal verified disposable
PostgreSQL launcher and exports the result of the actual coordinator and seed.
The post-review new-lineage comparison ran 38 tests with no skips or
failures on PostgreSQL 16.15 and repeated the earlier 35-test match. Schema,
role membership and logical data matched, including category sort order for
both seeded accounts.
The only differences were removal of `schema_migrations` and `data_migrations`
(tables, keys, grants and markers), and replacement of the 26 history rows with
`20261230150000_0001_initial_baseline`. Every business table was empty before
seed; after seed there were two accounts, 76 categories, two groups, ten
memberships and two group state records. No financial records were seeded.
Changing a default, index column order, a grant or a category's sort order
individually made the comparison fail. The reference files were not regenerated.

## Verification commands

Run from the repository root unless otherwise indicated. The process marker is
required even if the test runner reports a pass.

```bash
node --test scripts/bootstrap-dev.test.mjs scripts/provision-db-roles.test.mjs scripts/adopt-db-objects.test.mjs scripts/smoke-backend-image.test.mjs
ARGUS_BOOTSTRAP_HOST_INTEGRATION=1 node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~MigrationTests|FullyQualifiedName~Persistence|FullyQualifiedName~DatabaseCustomerIsolationTests|FullyQualifiedName~OperationalHealthStartupTests|FullyQualifiedName~BootstrapHostIntegrationTests|FullyQualifiedName~BaselineAdmissionTests|FullyQualifiedName~DatabaseRoleConfigurationTests|FullyQualifiedName~LiveProvisionerAndInstallerCreateOnlyTheEmptyOwnedSchema' --logger 'console;verbosity=normal'
ARGUS_BOOTSTRAP_HOST_INTEGRATION=1 node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~OperationalHealthStartupTests|FullyQualifiedName~BootstrapHostIntegrationTests|FullyQualifiedName~DatabaseCustomerIsolationTests|FullyQualifiedName~CustomerDbScopeTests|FullyQualifiedName~GoalLedgerRecoveryTests' --logger 'console;verbosity=normal'
node scripts/run-backend-tests.mjs --filter '(FullyQualifiedName~GenericCsvInspectAndCommit|FullyQualifiedName~RepeatedCommitReplaysTheSameReceipt|FullyQualifiedName~WithinFileRepeatsRequireAGroupDecision|FullyQualifiedName~ReplacementRejectsUnknownOrReadableHistoricalDescriptions|FullyQualifiedName~ReviewPreselectsHistoryCategoryAndCommitRecordsProvenance|FullyQualifiedName~StatementImportCleanupTests|FullyQualifiedName~TransactionMutationTests|FullyQualifiedName~BudgetCategoryContractTests|FullyQualifiedName~BudgetPlanContractTests|FullyQualifiedName~CategoryGroupContractTests|FullyQualifiedName~GoalLedgerContractTests)&Category!=Performance'
node scripts/run-backend-tests.mjs --filter 'Category=Performance'
```

```bash
cd backend
dotnet build -c Release -warnaserror
dotnet build tests/argus.Server.Tests/argus.Server.Tests.csproj -warnaserror
dotnet format argus.Server.csproj --verify-no-changes
dotnet format style argus.Server.csproj --diagnostics IDE0005 --severity info --verify-no-changes
dotnet format tests/argus.Server.Tests/argus.Server.Tests.csproj --verify-no-changes
dotnet format style tests/argus.Server.Tests/argus.Server.Tests.csproj --diagnostics IDE0005 --severity info --verify-no-changes
```

The script checks passed 38/38, including the exact missing-baseline smoke
diagnostic, a failed existence probe, mismatched SQL and TCP server identity,
malformed database names and refusal to provision an incompatible database
even with `skipSeed`. An explicitly selected unavailable Docker container
does not fall back to local PostgreSQL. Both builds passed with zero warnings
and errors, and the four format checks reported no changes.
After the review corrections, the same script command passed 39/39; it
also checks refusal before creating a missing database when existing cluster
roles are unsafe. Both builds and all four format checks passed again.

The first combined migration selection ran 100 cases. It reported the
required bootstrap marker, but had ten failures. The live telemetry
installation case returned `unstable_samples` during a real-clock recovery
attempt. An isolated retest passed 30/30, with `operational-health: resumed`
and `operational-health: ok`. No retry, clock assertion or clock window was
changed.

The other nine failures exposed a separate admission bug. The performance
calibration creates a temporary relation, and the catalog check incorrectly
rejected later business hosts for another session's standard PostgreSQL
temporary namespaces. A dedicated test first reproduced the startup refusal.
The fix excludes other sessions' temporary namespaces only from completed
business catalog checks; it does not relax pristine-target checks or the
handling of persistent schemas and old ledgers. The initial focused regression
selection below passed 47/47, including runtime and migrate retry while an
independent connection held a temporary table, live telemetry maintenance,
the populated old-latest refusal, and refusal of a sequence posing as a
history index or of disabled foreign-key triggers.

```bash
node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~BaselineAdmissionTests|FullyQualifiedName~LiveProvisionerAndInstallerCreateOnlyTheEmptyOwnedSchema' --logger 'console;verbosity=normal'
node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~CompleteBaselineAdmissionIgnoresTemporaryObjectsInAnotherSession' --logger 'console;verbosity=minimal'
node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~BaselineAdmissionTests|FullyQualifiedName~PersistenceMigrationTests|FullyQualifiedName~LiveProvisionerAndInstallerCreateOnlyTheEmptyOwnedSchema' --logger 'console;verbosity=minimal'
```

An earlier staged process and isolation selection passed 45/45 before the
temporary-namespace correction. The first standalone performance selection
had nine passes and two startup failures before either report or
transaction-query measurement. It ran the temporary-table calibration before
those failures. The second performance selection passed both timing tests
but ended with ten passes and one failure: the client aborted while reading
a response in `PersistencePerformanceTests.BaselineLeanFiftyThousandMemberBulk`.
That same 50,000-member test passed in the 104-case selection below. The
second selection's minimal log does not establish the origin of the abort.
The bulk path, test assertions and time limits were not changed.

The first post-temporary-namespace combined selection passed 104/104 and
emitted the bootstrap marker. This was before the review corrections. In
the following staged run, some review tests were already present but their
role-provisioning fix was not yet in place; three new refusal cases failed
and 46 tests passed. The isolated fail-before run reproduced all four
write-before-refusal variants. The subsequent post-review focused run passed
57/57 with no skips or failures, including all four no-change role cases,
damaged empty history, all five telemetry command refusals, the four
initializer contention variants, and the complete bootstrap marker again:

```bash
ARGUS_BOOTSTRAP_HOST_INTEGRATION=1 node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~BaselineAdmissionTests|FullyQualifiedName~PersistenceMigrationTests|FullyQualifiedName~BootstrapHostIntegrationTests|FullyQualifiedName~LiveProvisionerAndInstallerCreateOnlyTheEmptyOwnedSchema' --logger 'console;verbosity=normal'
```

### Post-review aggregate results

- The migration selection passed 111 of 112. The first staged bootstrap
  child exceeded its three-minute limit, so this selection did not emit the
  success marker. The same test passed in both the 57-test focused selection
  and the 49-test staged selection below. The timeout occurred while the
  preceding standalone performance run was still active, but the partial
  child output does not establish why it timed out. The timeout is not
  counted as a pass. The isolated rerun emitted the full bootstrap marker
  and passed 111, failed zero, and skipped one. That run compiled a new
  working-tree change marking `PersistencePerformanceTests.BaselineLeanFiftyThousandMemberBulk`
  skipped in `PersistencePerformanceTests.cs:575`. This change was not made
  as part of the baseline implementation. The result proves that the
  staged bootstrap completed in the aggregate; it is not an unqualified
  pass of the intended test selection.
- The staged and isolation selection passed 49/49, with the actual
  `BOOTSTRAP_HOST_INTEGRATION stages=bootstrap-first,bootstrap-second,restricted-host,cleanup result=passed`
  marker. Both accounts logged in; repeated setup kept account identities,
  password hashes, settings, categories, memberships, imported rows,
  receipts, goals and balances unchanged. Failed seed rolled back account
  and default creation and succeeded on retry. The restricted host cleaned up
  expired import reviews and transaction operations; the host with damaged
  row security refused startup without touching its expired review.
  Two-customer tests covered own-row access, denied cross-customer operations
  and privilege escalation, and rollback after expiry following a tentative
  write. All nine goal recovery cases passed.
- The business selection passed 48, failed zero and skipped one:
  `TransactionMutationTests.FiftyThousandMemberBulkCommitsAtomically`.
  That existing PR #11 stress fixture is still deferred; this check supplies
  no evidence for that test. The suite covered current CSV import, duplicate
  handling, receipt replay, review and replacement provenance, category
  customization, budgets, goal ledger and transaction mutations.
- Before the skip was compiled in, the standalone performance selection
  passed 11/11 with no skips in
  6m 26s, including the separate lean 50,000-member bulk test, report timing
  and transaction query timing.

The new skip was distinct from the existing PR #11 skip in
`TransactionMutationTests`. It affected the required performance selection
as well as the migration filter, and conflicted with the unchanged
verification scope. The operator authorized removing only that new skip.
`PersistencePerformanceTests.cs` again matches the base revision. The final
isolated migration selection passed **112/112**, with no failures or skips.
It printed all four bootstrap process stages and `result=passed`; the
restored 50,000-member bulk test ran and passed in 2m 45s. The earlier
timed-out and skipped executions are not counted as passing evidence. No
timeouts, assertions or scope were changed.

The passing staged selection exercised the following telemetry cases. In
each case the restricted host served an authorized business request and
did not provision or repair the telemetry schema.

| Telemetry condition | Passing test in `OperationalHealthStartupTests` |
| --- | --- |
| The schema does not exist. | `BusinessHostStartsAndRoutesWithTheTelemetrySchemaMissing` |
| Telemetry is disabled. | `DisabledTelemetryMapsNoCollectorAndDoesNotInstallAnything` |
| The schema is owned by the wrong role. | `BusinessHostStartsWithAWrongOwnerSchema` |
| The schema reports an incompatible version. | `BusinessHostStartsWithAnIncompatibleSchemaVersion` |
| The configured runtime is bound to the wrong deployment. | `BusinessHostStartsWhenTheRuntimeDeploymentIsMisbound` |

## Workspace inspection

The workspace search used the Plan's history, marker, prefix and backfill
terms, excluding generated caches, dependencies and ignored environment
files. Remaining matches are grouped as follows:

- `backend/Data/{BaselineTargetAdmission,InitializationCoordinator,MigrationCatalog,RuntimeDatabaseValidator}.cs`
  and the baseline designer reference the current migration ID or explicitly
  refuse the old ledgers. There is no production old-chain loader.
- `BaselineAdmissionTests`, `LegacyMigrationFixtures` and `PersistenceTestSupport`
  reconstruct unsupported states; `PersistenceMigrationTests`,
  `PersistenceModelTests*`, `BootstrapHostIntegrationTests` and
  `scripts/capture-baseline-reference.mjs` check the new lineage or compare
  with the four frozen capture files and the historical category-order
  supplement under `Fixtures/baseline-reference/`.
- `docs/plans/{01-foundation-and-entities,02-statement-import,03-transactions-and-classification,04-overview-and-charts}.md`
  and the dated amendments in `docs/product-brief.md` record previous plans
  and decisions. `docs/evidence/{thread-8,thread-13,thread-40}/` records
  historical execution or the independent comparison. The live reporting
  runbook uses “backfill” to say no work is needed, not to instruct an upgrade.
  The live setup and recovery runbooks point to a fresh database and forward
  recovery, not old-lineage adoption.
- The standalone ownership-transfer tool is unchanged, is not called by
  bootstrap, and is not an upgrade route. CI still exercises its tests and the
  existing backend checks. Image publication still uses the smoke harness.
- The operational-health harness migrates and seeds the business database
  before creating the telemetry namespace or calling install/inventory.
  The launch wrapper passes `operational-health reserve-launch <service>
  <instance>` with the maintenance connection, which is read-only validated
  before reservation. It does not run migration or seed.

## Limits and review

No development cutover, release, deployment or data transfer was attempted.
The full default suite is reserved for pre-publication or CI by the Plan.
The image-smoke evidence here is from the script harness, not a local image
or hosted publication run.

The initial independent implementation review (`wb-197c41354b`) returned
NO-GO against accepted Plan v2. The two blockers concerned writes before a
refusal, not outstanding test counts. At the operator's request, Specialist
reviewed the corrections (`wb-fa04ac9da0`) and returned **GO**, confirming
that both blockers and all three coverage notes below were resolved, with
no open or newly introduced findings in the corrections. Specialist ran
`git diff --check` and independently compared the historical category-order
fixture with the 38 name/order pairs in the original seed source. Both
checks passed. The follow-up reviewed the recorded database, build and
script results without rerunning them or re-auditing unchanged work. The
implementation review is cleared; that does not authorize publication,
deployment or a database transition.

| Review finding | Correction and regression |
| --- | --- |
| An owner could lose `DELETE` on an empty EF history table and setup could commit an unusable baseline before reporting drift. | The shared admission check now requires the exact owner ACL before reading history or installing, and bootstrap uses the same check. The new test failed on an unchanged-catalog assertion before the fix. It now requires the history-specific refusal and compares the full fingerprint after migrate and bootstrap inspection. |
| An existing runtime login with extra membership or database privileges could receive grants and configuration files before rejection. | The role provisioner checks attributes, memberships in both directions and conflicting database privileges before bootstrap's writes and checks the resulting contract before transaction commit. Before the fix, all four disposable cases changed database state. The same cases now require no changes to roles, memberships, ACLs, relations or files, with and without `skipSeed`. |
| Telemetry refusal tests could succeed for the wrong reason. | All five telemetry commands use valid arguments, must report business-baseline refusal specifically, and must leave their catalogs and rows unchanged. A separate assertion checks mixed-mode rejection. |
| The logical seed comparison did not check category order. | A supplemental fixture transcribed from the pinned old seed source, verified against all 38 source tuples, supplies the expected order for both captured accounts. The comparator checks actual values and has a negative control changing one sort value. The original capture files are unchanged. |
| Synchronous and mixed initializer contention was missing. | The contention test exercises both synchronous callers and both mixed orders alongside the asynchronous pair. It observes the contender's failed PostgreSQL advisory-lock attempt before release. The disposition map records the replacement. |

## Hosted CI follow-up

The first hosted pull-request isolation run on PR #84 failed 16
`OperationalHealthReadTests` cases. That fixture created a random
`oh_test_<guid>` telemetry schema and then started the business host; the new
baseline admission intentionally rejects schemas outside `public` and the
canonical `argus_operational_health` namespace on an existing installation.
The fixture now prepares the business database before creating the canonical
telemetry namespace, and the shared telemetry test base lets the read suite
select that canonical schema. No production admission rule changed.
Operational-health suites passed 123/123 locally after the change, and the
Release build and all four format checks passed. The hosted isolation rerun is
evaluated on the pull request before merge.
