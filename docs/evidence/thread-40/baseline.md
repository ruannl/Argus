# Thread #40 — Independent migration reference

## Frozen source

The production source is revision `4e25a551734e5ccd410c7150e7fb053d115e67b5` on
the local work branch `work/argus-40-database-baseline`. The local merge at
`8c323af` has the same tracked tree. No migration was added after the accepted
Plan's inspection point. The last commit touching `MigrationCatalog.cs` was
`58410acb0bba21beac865e7c4d38412e19d856bc`. The migration attributes and
designers, `MigrationCatalog.EfIds`, EF discovery, and the history rows read
after real coordinator execution agree on this order:

```text
20261110000001_0001_customer_accounts
20261110000002_0002_email_verification_tokens
20261110000003_0003_password_reset_tokens
20261110000004_0004_failed_login_lockout
20261110000005_0005_finance_foundation
20261110000006_0006_statement_import
20261110000007_0007_transaction_workspace
20261110000008_0008_suggestion_learning
20261110000009_0009_review_category_suggestion
20261110000010_0010_transaction_category_confirmation
20261114000011_0011_customer_row_security
20261114194247_0012_salary_cycles
20261130051158_0013_savings_goals
20261130070738_0014_savings_goal_ledger
20261130133306_0015_category_budget_plans
20261210171154_0016_category_groups
20261221120000_0017_default_category_backfill
20261222120000_0018_default_category_revision
20261222130000_0019_review_suggestion_evidence
20261222140000_0020_default_category_additions
20261229075709_0021_review_description_decision
20261229120000_0022_filtered_merchant_key
20261229140000_0023_import_source_filename
20261230072527_0024_ambiguous_description_resolution
20261230074926_0025_conservative_fnb_ambiguity_upgrade
20261230080919_0026_description_provenance_compat
```

The model and latest snapshot describe application tables and keys. The old
fresh catalog additionally records database-owned details created by
`LegacySchemaSql`, the versioned migrations and `CustomerIsolationSql`: the
business functions, policy expressions, exact owners and privileges.
`DatabaseIsolationContract` and the current model-backed validator admitted
the real reference before and after its historical backfill. The reference
preserves the required, default-`unknown` provenance column and its restricted
update grant; a seed is a separate operation.

## Reproducing the capture

On 2026-12-30 the unmodified production chain passed 52/52 with:

```bash
node scripts/run-backend-tests.mjs --filter 'FullyQualifiedName~PersistenceModelTests|FullyQualifiedName~PersistenceMigrationTests|FullyQualifiedName~DatabaseCustomerIsolationTests'
```

Then the same filter plus one new `PersistenceModelTests` case ran twice
through the same launcher, with independent containers, 53/53 passed and no
skips each time. The following commands use a new writable scratch directory
and an empty output directory for each run:

```bash
node scripts/capture-baseline-reference.mjs "$scratch/first"
node scripts/capture-baseline-reference.mjs "$scratch/second"
diff -ru "$scratch/first" "$scratch/second"
```

PostgreSQL reported `server_version_num=160015` on both runs. Each launch
started a new `postgres:16` container on a randomized loopback port with a
temporary filesystem. The test verified the launcher's exact `argus_test`
database, cluster name and system identifier before using admin privileges.
It then created a fresh sibling **database inside that verified cluster**, not
a sibling schema in the shared test database, and checked both identities
before applying any database-local grants. It provisioned the same test roles
on both runs, ran the real coordinator as the assumed owner, read the starting
rows, ran the real seed as owner with synthetic passwords and redacted output,
and read the new logical contents. The wrapper verified the container and both
databases again before export. The launcher removed each disposable container
and its sibling database on completion. It did not access a development
database or read any local `.env` file.

`backend/tests/argus.Server.Tests/Fixtures/baseline-reference/` holds the four
byte-identical outputs (the directory comparison produced no diff):

| File | Content |
| --- | --- |
| `catalog.sql` | Reviewable PostgreSQL schema-only export, including definitions, ownership, security, explicit column/table/routine grants and default privileges. |
| `catalog-details.txt` | Server and database properties, schemas, extensions, roles/membership without passwords, constraint/index flags, relations/owners/security, and history and marker values separately. |
| `before-seed.txt` | All application tables are empty. The history has 26 rows, the legacy schema ledger is empty and the separate data ledger has one named marker. |
| `after-seed.txt` | Two synthetic accounts, 76 categories, 2 groups, 10 memberships and 2 group-state rows; other business tables are still empty. Account/category/group values are keyed by stable synthetic labels. |

The exporter omits only the random paired `psql` restriction keys,
environmental identifiers (for example cluster identity and object OIDs), and
generated data identifiers, timestamps and password contents. It retains
literal SQL, policies, grants and key column order. The reference pair was
compared on the same patch release with the same role setup. A redo on another
PostgreSQL release needs a comparison on that same release on both sides, not
loosening the comparison to make a version difference disappear.

The static export plus the exact EF rows and named marker in
`catalog-details.txt` reconstruct the former latest database without the old
production migrator. A refusal test can restore the schema with the synthetic
roles on a disposable cluster, insert the recorded history and old marker,
then add representative synthetic rows. No existing Argus database or account
is part of that fixture.

## Test obligations to carry forward

Historical transformations and the ability to continue an old line are
retired. Present-day behavior still needs a behavioral test.

| Old tests / scope | Replacement obligation |
| --- | --- |
| `PersistenceMigrationTests` tests for adopted legacy prefixes, reconstruction of the missing data ledger, retained empty legacy ledgers, partial EF progress and canonical marker/backfill retries | Reject old, mixed, intermediate and forged states without changes. Show rollback before baseline commit, retry after commit, no writes on repeat validation, and schema/physical-session lock guarantees without backfill. |
| `PersistenceMigrationTests.SyncAndMixedInitializersSerializeOnTheSessionAdvisoryLock` | `ConcurrentInitializersSerializeOnTheSessionAdvisoryLock` checks asynchronous, synchronous and both mixed invocation orders. It observes a failed lock attempt while the installer's lease is held after commit, then releases the lease and verifies both calls complete with one history row. |
| `PersistenceMigrationTests` tests for old-prefix drift and invalid or unsupported EF history | Keep separately malformed, wrong-history and latest-schema mutations with independently observed catalog/data preservation. |
| `PersistenceModelTests` fresh-versus-adopted comparison and adopted API test | Compare the new install to this frozen catalog and assert the active API still reads current rows and denies another customer. |
| `DatabaseCustomerIsolationTests` legacy-no-RLS upgrade and missing backfill marker test | Test read-only refusal of the old catalog, and test the actual business isolation rules in the new baseline. Do not use a synthetic policy-only test in place of the database behavior. |
| `StatementImportMigrationTests` upgrades from prefixes 5, 8, 23, 24 and 25 | Retire historical inference and compatibility rewriting. Keep current duplicate/review and receipt behavior plus the required defaulted provenance column and restricted update grant. |
| `TransactionMigrationTests` populated prefix 6 upgrade | Keep the current manifest/receipt behavior and deliberate lack of a cascading transaction link. |
| `SalaryCycleMigrationTests` prefix 11/12 replay, incompatibility and populated upgrades | Keep active salary tables, catalog, current grants and forced row security and refuse a stored old prefix. |
| `GoalLedgerMigrationTests` prefix 13 totals conversion, historical grants, frozen prefix 11/12 validation | Keep the ledger catalog, current privileges, read/write behavior, latest startup and drift refusal. Retire former totals conversion and old-grant replay. |
| `BudgetMigrationTests` prefix 14/15 additions and frozen 11–14 validation | Keep the latest budget defaults, key restrictions, permissions and business behavior. |
| `CategoryDefaultsMigrationTests` three historical category rewrite waves | Keep current new-account defaults, customization preservation, and non-duplicating repeat seed. No rewrite of existing customers' categories. |
| `CategoryGroupMigrationTests` prefix 15 addition | Keep the current fresh catalog, set of default groups, grants, immediate non-cascading references and expense membership checks. |

## Disposition in the new lineage

| Historical assertion | Active test or retired behavior |
| --- | --- |
| Legacy prefixes can be adopted, ledgers repaired, and backfill resumed or replayed. | That behavior is retired. `BaselineAdmissionTests` exercise the real former-first DDL, mixed and intermediate histories, the frozen former-latest catalog, forged history, and foreign or inconsistent data. Each mode compares catalog, permissions and row evidence before and after refusal. `PersistenceMigrationTests` retain lock, rollback, retry and semantic catalog checks against the new lineage. |
| Fresh and adopted catalogs and APIs converge. | The frozen comparison is now independent of the active installer. `PersistenceModelTests` exercise the new migration and verify that an existing account and finance API see owned records without admitting a foreign owner. |
| Row security is granted during an upgrade from a pre-RLS database, and a marker is required at startup. | The upgrade and marker are retired. `BaselineAdmissionTests` refuse the old line; `DatabaseCustomerIsolationTests`, `CustomerDbScopeTests` and the staged host cover active row security, authority, grants and cleanup. |
| Import transformations rewrite historical fingerprint/occurrence keys, categories and descriptions, or infer FNB ambiguity for old rows and reviews. | Historical rewriting is retired, including the three legacy-only cases removed from `StatementImportContractTests`. Current CSV/FNB preparation, receipts, duplicate decisions, replacement provenance and expiry remain covered by `StatementImportContractTests` and `StatementImportCleanupTests`; the required provenance default and grant are checked by the independent catalog and drift suites. |
| A populated old transaction workspace upgrades without losing rows and its manifests survive target deletion. | The old upgrade is retired. `TransactionMutationTests` cover current operation selection, staleness and receipt replay. `PersistenceModelTests` check the deliberate absence of cascading links to transactions and statements. `BootstrapHostIntegrationTests` compare imported data and receipts across repeat setup. |
| Older salary, goal and budget prefixes admit the corresponding table subset or rewrite historic totals. | Old prefixes and opening-balance conversions are retired. The active migration suites check their full catalog, foreign key actions, grant restrictions and startup drift; budget and goal contract/recovery tests exercise reads, writes, revisions and the goal ledger against the new baseline. |
| Historical category migrations rewrite defaults and renamed/reclassified rows. | The rewrite waves are retired. The reference compares all fresh default categories and groups. The category-order fixture comes from `backend/Data/CategoryDefaults.cs` at `4e25a551734e5ccd410c7150e7fb053d115e67b5`, not the new installer. The comparator combines that fixture with the frozen database's account/category rows to check actual `sort_order` for both seeded accounts. `BootstrapHostIntegrationTests` compare existing defaults, custom categories and group memberships across setup and prove failed-seed rollback and repeatability; `CategoryGroupContractTests` and `BudgetCategoryContractTests` cover current customization. |
