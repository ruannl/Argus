# Database baseline and maintenance

The supported history is exactly `20261230150000_0001_initial_baseline`
followed by `20270101124150_StatementReconciliationEvidence`. The first creates
the original tables, indexes, constraints, functions, policies and grants.
The second adds import decisions and nullable review state and count detail.
It does not infer decisions from past imports or modify financial rows. The
only migration authority is owner-controlled `__EFMigrationsHistory`, which
the runtime role can read but cannot write. Migrate creates no accounts.

## Prepare or validate a target

1. Provision only a new, dedicated PostgreSQL database. For local development,
   follow the [bootstrap runbook](bootstrap-runbook.md). Do not point bootstrap
   at a database that contains old Argus data.
2. Use the separate `argus_migrator` login assuming the non-login `argus_owner`
   role. Verify the effective host, port, database, and role before running
   maintenance. Run `dotnet run -- migrate` from `backend/`.
3. Run `dotnet run -- seed` separately only for local development accounts.
   It validates a complete baseline first and creates only missing accounts
   and defaults. It never migrates or changes existing account passwords.
4. Start the backend with the restricted `argus_runtime` login. Normal startup
   reads and validates the complete catalog before serving or starting cleanup.
   Optional operational-health maintenance also requires a valid business
   baseline; it does not install one.

`dotnet run -- validate-baseline` performs read-only maintenance validation
using the migrator connection. It starts no web host and does not seed or
migrate. Missing baseline, unsupported history, drift and wrong roles are
different refusals. Check the target and role before interpreting a refusal as
permission to apply anything.

## Install, retry and recovery

The migrator holds one advisory lock on a dedicated PostgreSQL session. It
checks the actual catalog and EF history under that lock before applying SQL.
It installs only into a pristine target, or one with exactly the empty,
owner-created EF history table left by an interrupted attempt. The migration
commits its objects, security policies and history row together. The second
migration requires the exact validated first catalog, including grants and
policies. Only explicit `migrate` can advance a database at that boundary.
An already complete target is validated without replay.

For an existing first-only installation, verify a backup and stop all writers.
Confirm the target and maintenance role as above. Run `dotnet run -- migrate`,
then `dotnet run -- validate-baseline`, then start only matching binaries.
Bootstrap, seed and the web host cannot perform this upgrade.

After interruption, fix the reported connection or provisioning problem and
retry only the same verified target. An empty target can install; an intact
first-only target can advance under the same checks; a
complete one validates; an inconsistent target stops. Do not stamp, delete
or edit history, repair ownership to force admission, disable RLS, run
generated SQL against a database, or use `dotnet ef database update`. Prefer
a forward fix. Never downgrade over saved decisions or restore without separate
authorization. Offline
model and migration-script generation are separate from the supported apply
path.

**Every pre-baseline database is incompatible**, even one with all 26 former
migrations. Leave it unchanged and keep its old binary and database together.
Prefer a separate, fresh target or a forward fix. Never point an old binary
at the new schema. Any later move of accounts or data requires separate
authorisation, verified destinations, a restorable backup and a rollback
procedure. The standalone ownership-transfer script is an explicit DBA tool,
not an upgrade route.

Future migrations must append to this lineage with explicit prior-state
checks. Do not rewrite this baseline to change a database that has accepted
it. The baseline's inputs include its table SQL, function definitions and
isolation inventory. Preserve those inputs when adding migrations; version
the new expectations separately rather than changing what the baseline
installs. Normal startup admits only the exact supported latest state.

See [Thread #40 baseline evidence](evidence/thread-40/baseline.md) for the
independent old-catalog reference and test obligations, and the
[historical Thread #8 runbook](evidence/thread-8/historical-persistence-runbook.md)
for the retired in-place adoption work.
