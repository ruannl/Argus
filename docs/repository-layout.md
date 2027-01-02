# Repository layout

One git repository, two independently buildable trees. There is no root
package manifest, no root solution file, and no monorepo orchestrator: run
commands with the working directory inside the relevant tree.

## Tree

```text
.
├── .github/workflows/        ci.yml, kit-verify.yml, publish-backend.yml
├── AGENTS.md                 installed agent guidance (ships in instances)
├── LICENSE                   MIT
├── README.md                 front door
├── backend/
│   ├── Brand.cs              canonical brand/header/env constants
│   ├── Configuration/        fail-closed prefixed configuration
│   ├── Data/                 Npgsql connection, migrations, Store, FinanceStore,
│   │                         BudgetStore, CategoryGroupStore, StatementImportStore
│   │                         and StatementImportStore.Reconciliation,
│   │                         TransactionStore, ReportStore, SalaryCycleStore,
│   │                         CustomerDbScope, isolation contract/validators,
│   │                         cleanup services
│   ├── Reporting/            period/comparison/bucket rules, reporting clock,
│   │                         report DTOs, limits and fault seam
│   ├── Transactions/         filter/action/limit contracts, fault seam, shared DTOs
│   ├── Finance/              merchant-key, alias/history and tag-token suggestion helpers shared with imports
│   ├── Imports/              bounded FNB/generic CSV parsers, production
│   │                         Standard Bank PDF, FNB Private Wealth credit-card
│   │                         and FNB Fusion cheque PDF profiles/guards, identity
│   │                         and fingerprint code, StatementReconciliationPolicy,
│   │                         and the PDF parser/child runner
│   ├── Security/             argon2id, tokens, policy, rate limiter, HIBP
│   ├── Budgets/              strict plan JSON, amounts, revisions and error codes
│   ├── Http/                 error bodies, trust checks, account, finance, budget,
│   │                         import and transaction endpoints, bounded bodies
│   ├── Mail/                 Resend mailer and local-development outbox mailer
│   ├── Billing/              HMAC webhook verification and event parsing
│   ├── OperationalHealth/    optional telemetry collector, storage, launch and clock guards
│   ├── Seed.cs               idempotent dev-account seeding under an owner context
│   ├── MaintenanceProgram.cs offline migrate/seed entry point
│   ├── Program.cs            host, logging, middleware, routes, startup validation
│   ├── data/common-passwords.txt
│   ├── argus.Server.csproj
│   ├── Dockerfile            non-root image with health check
│   ├── .env.example          runtime-only template
│   ├── .env.maintenance.example  migrator template
│   └── tests/argus.Server.Tests/   xunit isolation tests
├── frontend/
│   ├── src/app/              App Router routes (landing, auth, workspace)
│   ├── src/app/settings/     Accounts, Categories, Expense groups, Merchant tags, Profile
│   ├── src/app/imports/      upload/confirm workspace, review pages, statement detail
│   ├── src/app/transactions/ list/filter/bulk workspace, detail drawer/standalone page
│   ├── src/app/home/         Overview Summary/Charts, category/tag/untagged detail,
│   │                         Period Comparison and salary-cycle management
│   ├── src/components/       app shell, account details, session clearing
│   ├── src/lib/server/       server-only backend client, finance/import/transaction actions
│   ├── src/lib/brand.ts      canonical brand constants
│   ├── tests/                Vitest; tests/e2e and tests/operational-health-e2e are Playwright
│   ├── playwright.operational-health.config.ts  real-composition browser checks
│   ├── package.json / package-lock.json
│   └── .env.example
├── scripts/
│   ├── bootstrap-dev.mjs / .test.mjs      first-run database, roles, env, migrate, seed
│   ├── provision-db-roles.mjs / .test.mjs role provisioning and drift checks
│   ├── provision-operational-health-schema.mjs / .test.mjs  explicit DBA namespace prerequisite
│   ├── run-with-operational-health-launch.mjs / .test.mjs  per-spawn launch supervisor
│   ├── run-operational-health-tests.mjs / .test.mjs  real composition and browser verification
│   ├── adopt-db-objects.mjs / .test.mjs   bounded previous-owner transfer
│   └── run-backend-tests.mjs / .test.mjs  disposable PostgreSQL cluster launcher
├── docs/                     operational documentation (ships)
└── documentation/            published developer documentation (kit-only)
```

## Commands

```bash
# Backend (from backend/)
dotnet run                    # validate prepared schema/role, then serve on 127.0.0.1:3001
dotnet run -- migrate         # install or validate the baseline as owner
dotnet run -- seed            # validate and seed missing local defaults as owner
dotnet build -c Release

# Repository root
node scripts/bootstrap-dev.mjs
node scripts/run-backend-tests.mjs
node scripts/run-operational-health-tests.mjs

# Frontend (from frontend/)
npm ci
npm run dev                   # serve on 127.0.0.1:3000
npm run test
npm run build
npm run test:e2e
```

## HTTP surface

Signup starts with email only. The emailed link opens a form; it does not
consume the token on GET. The proxy moves the `?token=` value into a
path-scoped HttpOnly cookie and redirects to a page URL that contains only a
non-secret delivery identifier, not the token. Neither token is rendered into
the HTML or the Next.js router payload. The page renders a password form only
when the URL identifier matches the cookie's delivery. The server action checks
that match again on submission, so replacing the cookie cannot make an already
open form act on another link. The verification POST checks the chosen
password with the normal policy, then consumes the token, installs the
password and activates the account in one transaction. An unexpired link issued
before this change still works in the new form; a password stored by an old
*unverified* signup is replaced rather than activated. Existing verified
credentials and the backend password-reset contract are unchanged. Release the
frontend and backend together: older clients submit a password to the wrong
endpoint, and an older backend would still allow token-only activation until it
stops serving traffic.

In local development with the bootstrap placeholder, the backend can write
outgoing account mail to the git-ignored `backend/.dev-mail/outbox.jsonl` when
`ARGUS_DEV_MAIL_OUTBOX` is set, so signup and password reset can be completed
without a mailbox. The newest verification or password-reset link is also
written alone to `backend/.dev-mail/latest-link.txt` for direct opening. The
capture is compiled only in Debug local development builds and its
configuration is rejected unless the Resend key is the development
placeholder, `ARGUS_FRONTEND_URL` is a loopback origin and `ARGUS_DATABASE_URL`
is local; Release builds reject the setting. The outbox contains live one-time
links and is never sent to Resend.

| Method | Path                                               | Purpose                                                                          |
| ------ | -------------------------------------------------- | -------------------------------------------------------------------------------- |
| GET    | `/health`                                          | Liveness; origin-checked, no secret required                                     |
| GET    | `/v1/me`                                           | Current account from the presented session                                       |
| GET    | `/v1/admin/operational-health`                     | Read-only operational snapshot for a live administrator session                  |
| POST   | `/v1/login`                                        | Password sign-in; returns session token + expiry                                 |
| POST   | `/v1/logout`                                       | Revokes the presented session (idempotent)                                       |
| POST   | `/v1/register`                                     | Takes `{email}`; sends next steps and returns the same `202 {"status":"accepted"}` for new, pending, and verified accounts |
| POST   | `/v1/verify`                                       | Takes `{token,password}`; consumes the mailbox token and sets the initial password while activating the account |
| POST   | `/v1/verification/resend`                          | Non-enumerating verification resend                                              |
| POST   | `/v1/password/reset/request`                       | Non-enumerating reset request                                                    |
| POST   | `/v1/password/reset`                               | Consumes a reset token and revokes sessions                                      |
| POST   | `/v1/billing/webhook`                              | Provider HMAC-signed entitlement events                                          |
| GET    | `/v1/finance/accounts`                             | List the customer's ZAR financial accounts                                       |
| POST   | `/v1/finance/accounts`                             | Create a ZAR financial account                                                   |
| PATCH  | `/v1/finance/accounts/{id}`                        | Rename or update an account's institution                                        |
| POST   | `/v1/finance/accounts/{id}/archive`                | Archive an account (idempotent)                                                  |
| POST   | `/v1/finance/accounts/{id}/restore`                | Restore an account (idempotent)                                                  |
| GET    | `/v1/finance/categories`                           | List categories; seeds defaults on first use                                     |
| POST   | `/v1/finance/categories`                           | Create a custom category                                                         |
| PATCH  | `/v1/finance/categories/{id}`                      | Rename or change kind; a kind-away plan removal requires the disclosed impact header |
| POST   | `/v1/finance/categories/{id}/archive`              | Archive a category                                                               |
| POST   | `/v1/finance/categories/{id}/restore`              | Restore a category                                                               |
| DELETE | `/v1/finance/categories/{id}`                      | Delete a category, reassign to Uncategorised and remove a disclosed plan          |
| GET    | `/v1/finance/categories/{id}/budget-impact`        | Current owned category and plan amount for confirmation                          |
| GET    | `/v1/finance/category-groups`                      | Owned expense group snapshot with revision and Expense roster                    |
| POST   | `/v1/finance/category-groups`                      | Create a group at the presented revision                                         |
| PATCH  | `/v1/finance/category-groups/{id}`                 | Rename a group at the presented revision                                         |
| DELETE | `/v1/finance/category-groups/{id}`                 | Remove a group and ungroup its categories at the presented revision              |
| PATCH  | `/v1/finance/category-groups/memberships/{categoryId}` | Set one group id or clear the membership at the presented revision           |
| POST   | `/v1/finance/category-groups/suggested`            | Add one named suggested group and match ungrouped default categories at the presented revision |
| GET    | `/v1/finance/budgets`                              | Standing Expense plan roster and workspace revision                              |
| PATCH  | `/v1/finance/budgets`                              | Versioned atomic set/clear of up to 100 plan amounts                             |
| POST   | `/v1/finance/budgets/query`                        | One all-account comparison, or an explicit unsupported-period result             |
| GET    | `/v1/finance/merchant-tags`                        | List merchant tags                                                               |
| POST   | `/v1/finance/merchant-tags`                        | Create a merchant tag                                                            |
| PATCH  | `/v1/finance/merchant-tags/{id}`                   | Rename a merchant tag                                                            |
| POST   | `/v1/finance/merchant-tags/{id}/archive`           | Archive a merchant tag                                                           |
| POST   | `/v1/finance/merchant-tags/{id}/restore`           | Restore a merchant tag                                                           |
| DELETE | `/v1/finance/merchant-tags/{id}`                   | Delete a tag and remove its assignments                                          |
| GET    | `/v1/finance/merchant-aliases`                     | List the customer's suggestion aliases                                           |
| POST   | `/v1/finance/merchant-aliases`                     | Create an alias that maps a description to a tag and optional category           |
| PATCH  | `/v1/finance/merchant-aliases/{id}`                | Update an alias                                                                  |
| DELETE | `/v1/finance/merchant-aliases/{id}`                | Delete an alias                                                                  |
| GET    | `/v1/finance/suggestion-exclusions`                | List the customer's ignored suggestion keywords                                  |
| POST   | `/v1/finance/suggestion-exclusions`                | Add an ignored suggestion keyword                                                |
| PATCH  | `/v1/finance/suggestion-exclusions/{id}`           | Update an ignored suggestion keyword                                             |
| DELETE | `/v1/finance/suggestion-exclusions/{id}`           | Delete an ignored suggestion keyword                                             |
| POST   | `/v1/finance/imports/inspect`                      | Inspect a statement file; stateless preview/mapping                              |
| POST   | `/v1/finance/imports/reviews`                      | Prepare a durable, expiring review; optional correction support id/version       |
| GET    | `/v1/finance/imports/reviews`                      | List the customer's open reviews                                                 |
| GET    | `/v1/finance/imports/reviews/{id}`                 | Read a paged review with counts, evidence and decisions                          |
| POST   | `/v1/finance/imports/reviews/{id}/query`           | Private filtered/pending-only review query or bounded row-specific candidate page |
| PATCH  | `/v1/finance/imports/reviews/{id}`                 | Save up to 200 explicit row decisions, including reconciliation and acknowledgement of exact protection during correction |
| POST   | `/v1/finance/imports/reviews/{id}/refresh`         | Recompute duplicate and comparison evidence under the account lock                |
| POST   | `/v1/finance/imports/reviews/{id}/commit`          | Atomically commit or replay the same receipt, including reconciliation evidence   |
| POST   | `/v1/finance/imports/reviews/{id}/abandon`         | Purge a review without importing                                                 |
| GET    | `/v1/finance/imports`                              | Committed-only history with historical reconciliation counts and active decision count |
| GET    | `/v1/finance/imports/{id}`                         | Statement summary, paged owned rows and separately paged active evidence          |
| POST   | `/v1/finance/imports/{id}/hide`                    | Hide the parent statement layer                                                  |
| POST   | `/v1/finance/imports/{id}/restore`                 | Restore the parent statement layer                                               |
| DELETE | `/v1/finance/imports/{id}`                         | Delete the statement and exactly its owned transactions                          |
| GET    | `/v1/finance/transactions/health`                  | All visible owned transaction health counts for the menu indicator                |
| POST   | `/v1/finance/transactions/query`                   | Owned list with filters, counts and pagination                                   |
| GET    | `/v1/finance/transactions/{id}`                    | Owned detail with unapplied tag and category suggestions and category provenance |
| PATCH  | `/v1/finance/transactions/{id}`                    | Versioned category/tag/hide/confirm-category metadata edit                       |
| POST   | `/v1/finance/transactions/operations/prepare`      | Freeze an explicit or all-matching bulk scope                                    |
| GET    | `/v1/finance/transactions/operations/{id}`         | Safe operation status and receipt recovery                                       |
| POST   | `/v1/finance/transactions/operations/{id}/apply`   | Apply a saved scope atomically once                                              |
| POST   | `/v1/finance/transactions/operations/{id}/abandon` | Abandon a prepared operation                                                     |
| POST   | `/v1/finance/reports/query`                        | One repeatable-read Overview/detail report snapshot                              |
| GET    | `/v1/finance/salary-cycles`                        | Confirmed salary-cycle dates and sequence revision                               |
| POST   | `/v1/finance/salary-cycles/preview`                | Confirm/remove impact preview; no write                                          |
| POST   | `/v1/finance/salary-cycles`                        | Confirm an eligible receipt date                                                 |
| DELETE | `/v1/finance/salary-cycles/{id}`                   | Remove one confirmed boundary                                                    |
| GET    | `/v1/finance/goals`                                | Active or archived goal list with a bounded cursor                               |
| GET    | `/v1/finance/goals/{id}`                            | One owned goal with derived ledger totals                                         |
| POST   | `/v1/finance/goals`                                | Create a reserve or planned-expense goal with optional opening movements          |
| PATCH  | `/v1/finance/goals/{id}`                           | Versioned metadata edit; amounts are never edited directly                        |
| POST   | `/v1/finance/goals/{id}/archive`                   | Archive a goal without changing its movement times                                |
| POST   | `/v1/finance/goals/{id}/restore`                   | Restore a goal without reconfirming its ledger                                    |
| GET    | `/v1/finance/goals/{id}/entries`                   | Bounded immutable movement timeline                                               |
| POST   | `/v1/finance/goals/{id}/entries`                   | Append a contribution, withdrawal, paid cost or refund                            |
| POST   | `/v1/finance/goals/{id}/entries/{entryId}/reverse` | Append the one permitted reversal of an original movement                         |

Account routes require the trusted-frontend application-secret header and
independently validate the acting user's session. Error bodies are
`{"error":"<kind>"}`; origin rejection and webhook failures are bodyless.

Finance and import routes apply the same caller proof plus a verified active
subscriber session, scope every SQL statement by `customer_id`, and return the
same `404 {"error":"not_found"}` for unknown and foreign-owned ids. User-defined
account, institution, category, merchant-tag and transaction-description text
is never written to logs, audit events, or URL path segments. CORS allows
`GET`, `POST`, `PATCH`, and `DELETE` for the workspace.

Statement imports bound every file and request before buffering: 10 MB per file
and decompressed ZIP payload, 20,000 rows, 200 PDF pages, a 10.1 MB multipart
envelope, a 30-second parser deadline, and two concurrent parsers per process
shared by CSV and PDF. Standard Bank PDF import uses the approved production
profile: 612x792 pages, one fixed masthead asset, empty-user AES-256 V5/R6 with
the originals' disabled text-copy bit accepted, and the documented
metadata/table/postamble forms. A different layout, image, protection profile or
nonempty user password rejects safely with no review or finance effect. Two
operator-accepted limitations apply to crafted files: a crafted empty-owner PDF
may be opened by the library through the owner path, and crafted extra words in
metadata, opening-balance value, postal/address or postamble slots may be
omitted. No owner password is supplied or permission changed. Raw uploads and
real bank preamble metadata are request-local and never persisted. The durable
review stores only sanitized mapped rows and expires after 24 hours; committed
receipts retain identifiers and counts for retry safety. Cross-format CSV/PDF
review adds compact per-row candidate evidence, pending-only and candidate
queries, explicit match/separate/skip decisions, and a customer-scoped
`statement_reconciliations` evidence table; the two-migration lineage and its
runtime grants are described in
[customer isolation](customer-isolation-runbook.md) and
[database baseline and maintenance](persistence-migration-runbook.md). No
reporting predicate changes: a confirmed event remains one transaction on its
original first counted date. See `docs/statement-import-runbook.md`.

Transaction queries and edits reuse the same caller/session/subscriber guard and
owner scoping. Search text travels only in bounded request bodies; list URLs
carry nonsensitive ids, enums, dates and page choices. Bulk scope is frozen in
PostgreSQL operation manifests; apply, abandon, expiry and receipts are
recoverable after reload or restart. See
`docs/transaction-workspace-runbook.md`.

Reporting reuses the same authority chain and returns one repeatable-read
snapshot per response. Salary-cycle dates are separate customer-owned reporting
metadata (migration `0012_salary_cycles`), not edits of source transactions;
they survive source hiding/deletion and are protected by forced RLS and
least-privilege grants. See `docs/reporting-runbook.md`.

In `/v1/finance/reports/query`, `category_trend` is null when the trend does
not apply (for example, salary-cycle setup or no transaction inventory).
When present, every `category_trend.months[]` entry has a `comparison`
describing that period and its immediate predecessor, independently of the
Overview comparison. It includes the inclusive `current_period` and
`prior_period` descriptors (null only when undefined), `label`,
`shorter_prior`, the coverage of each compared slice (`current_coverage`,
`prior_coverage`: `covered`, `partial`, `uncovered`, or null for an undefined
range), and `has_prior_included_data` (including positive or zero-valued
included rows). A predecessor outside the visible columns is still resolved
and read. Completed calendar months use their whole ranges; the current
calendar month uses elapsed days and caps the prior slice at the previous
month's end. Salary cycles use the confirmed start and end dates: a closed
cycle compares the whole previous cycle, and the open cycle compares its start
through today with the whole previous cycle. `availability` is `unavailable`
for undefined ranges, `incomplete_coverage` for a gap in either defined range,
then `unavailable` if no visible included transaction exists in the prior
slice; otherwise it is `available`. `unavailable_reason` is null except when
availability is `unavailable`.

Each category's `category_trend.categories[].months[]` entry contains the
period amount and a `change` with the actual `current_amount` and
`prior_amount` as two-decimal strings (null only for undefined ranges).
Its `state` is `increase`, `decrease`, `unchanged`, `new_spending`,
`no_spending`, `incomplete_coverage`, or `unavailable`. Only the first three
states have a one-decimal `change_percentage` string; otherwise it is null.
The amounts are gross included Money out in each compared slice, scoped only
by the account selection. A gap or unavailable percentage does not erase
recorded amounts.

Each `category_trend.months[]` entry also returns `total_change` with the
same fields and availability rules. It compares all included Money out in
the matched slices, including categories active only in the predecessor
outside the returned window. Clients must not infer it from visible rows.

`category_trend.latest_comparison` and each category's `latest_change` alias
the last displayed month for older consumers. The existing chart period
amounts, totals, and transaction descriptors still cover their original
displayed ranges.

## Operational-health telemetry

Telemetry is optional and disabled unless `ARGUS_OPERATIONAL_HEALTH_ENABLED=true`.
A missing, invalid or incompatible telemetry configuration disables only that
path; normal customer startup, routes and finance behaviour are unchanged.

The account panel at `/admin` links to `/admin/operational-health`. Its shell
checks `/v1/me` but contains no telemetry. The page reads same-origin
`GET /admin/operational-health/data` on entry, on filter changes and every
15 seconds while visible. Every replacement read, including an automatic poll,
hides the previous report and shows a data-free loading state. Filter controls
keep focus and expanded intervals reopen on success. Denial, failure and session
changes clear the report. The server-only client supplies application proof
and the current session to `GET /v1/admin/operational-health`. Both responses
are private and uncached. The backend checks live session validity and current
administrator permission before querying telemetry and again before returning
it. Passive polls never refresh session activity. Denial (401/403), invalid
choices (400 after admission), and unavailable authority or storage (503)
return no observations. An incompatible version or a different deployment
also makes the view unavailable; there is no last-known fallback. A system
failure may include the acting customer's opaque reference for support
correlation; aggregate operation rows do not. Email addresses, customer
content and financial values never enter telemetry.

`window` selects `15m`, `1h` (default), `24h` or `7d`. The UTC start is
inclusive and the end exclusive. Optional `service`, `operation` and `category`
choices narrow only recent system failures. Pages contain at most 25 rows,
newest first. Pass `next_cursor` as `cursor` with unchanged filters and window
to keep the end fixed; current seven-day retention still applies. Rates and
nearest-rank p95 use observed completed operations, not cancellations or
unknown completions. The view shows sealed intervals, collection gaps and
individual application and database probes separately.

Installation is deliberately ordered and uses two different authorities:

1. After ordinary database/role provisioning, a database administrator runs
   `node scripts/provision-operational-health-schema.mjs` against an explicitly
   named database. It creates only the empty `argus_operational_health`
   namespace and assigns it to the existing no-login `argus_owner`; it makes no
   grants and does not change existing roles.
2. The existing maintenance child, logged in as `argus_migrator` and assuming
   `argus_owner`, runs `dotnet run -- operational-health install`. It installs
   the versioned tables and functions inside that namespace and gives
   `argus_runtime` only schema usage, telemetry reads and proof-checked function
   execution. It never creates the namespace and never grants database `CREATE`.
   Re-run this explicit installer before enabling producers against a schema
   installed by the earlier storage-only implementation.
3. Before each serving process spawn, the launch supervisor runs
   `dotnet run -- operational-health reserve-launch <service> <instance>`. The
   command prints one one-boot proof plus its generation and epoch on stdout;
   that proof travels privately to the process and is never logged or committed.
   The process activates it once; a superseded or late start writes nothing.

For an opt-in production-build local or test launch, build the backend assembly
and the frontend before supplying any launch proof. Then run
`node scripts/run-with-operational-health-launch.mjs <backend|frontend> <instance> <port> [prebuilt-backend-assembly]`
from the repository root with separately supplied server settings. The
supervisor alone reads `ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL`;
the backend still uses its ordinary restricted `ARGUS_DATABASE_URL`. Each
serving process receives only its own `ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF`,
`ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION` and
`ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH`. A refused reservation starts the
server without producer authority. The production-build supervisor invocation
remains unchanged.

For manual local development, complete the explicit namespace, installation
and inventory setup first, then run `ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH=true
dotnet run` in `backend/` and `ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH=true npm
run dev` in `frontend/`. Start the backend first so its `dotnet run` builds the
Debug assembly used by the frontend supervisor. Each development process uses
the same one-boot reservation contract; the maintenance URL stays in the
supervisor, and grant issuance requires the runtime and maintenance URLs to
identify the same loopback database and the deployment references to agree.
The development path never provisions or installs telemetry objects or changes
inventory. Without the launch-only setting, `npm run dev` keeps telemetry off
and unflagged `dotnet run` retains its existing behavior.

Set `ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT` and assign a unique
`ARGUS_OPERATIONAL_HEALTH_INSTANCE` to each serving process. The frontend
sends batches only to `ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN`, using its
own `ARGUS_OPERATIONAL_HEALTH_CREDENTIAL`. The backend's server-only
`ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS` maps credentials to frontend
instances. Before activation, the collector checks that the frontend's
configured deployment and instance match the collector deployment and the
instance derived from the credential. That check cannot select a different
storage scope. Use HTTPS off loopback. `ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN`
targets the process's own loopback listener; an absent or invalid target is
not evidence of health. The backend independently checks its runtime
database with a bounded, non-pooled `SELECT 1`.

`operational-health apply-inventory`, `operational-health reap` and
`operational-health resume-clock` require the same migrator/owner proof. Runtime
writers can append only through the active launch tuple; they cannot change
ownership or inventory, clear an incident or lower the clock fence, and cannot
read launch or guard verifiers. Guarded calls may advance the fence and latch an
incident; the runtime status view exposes only the deployment reference and
schema version, not verifiers. The collector endpoints are private, instance-authenticated and
never use the application or session secret:

| Method | Path                                      | Purpose                                      |
| ------ | ----------------------------------------- | -------------------------------------------- |
| POST   | `/internal/operational-health/starts`     | Activate one frontend launch proof           |
| POST   | `/internal/operational-health/batches`    | Append one bounded frontend coverage slice   |
| GET    | `/internal/operational-health/ping`       | Check the serving process without downstream I/O |

Customer observations use fixed labels: backend routes declare them in endpoint
metadata, and frontend actions, page data loads and server-only calls declare
them at their owning boundary. These are separate measurements, not counts of
unique customer actions. The frontend generates a fresh correlation reference
per backend call, and the backend accepts it only after checking application
trust. Static rendering, preflights, unmatched routes and telemetry routes do
not count as customer operations. The existing public `/health` check is
also excluded; the billing webhook has only a backend observation.
Unattributed framework errors remain durationless diagnostics; probes and
import milestones do not count as operation traffic. Statement inspection,
preparation, the first acknowledged commit and a proven receipt replay
are separate observations.

Each report reads one consistent snapshot and checks the deployment, schema
version and clock incident state again before returning data. The clock guard
waits for its locks before sampling PostgreSQL UTC between two host UTC and
monotonic readings. A detected discontinuity records an incident without
advancing the last verified time (the fence). Reads and destructive cleanup
pause until an operator corroborates UTC and runs
`operational-health resume-clock`. Recovery never lowers the fence or
rewrites observation times. See `docs/tls-deployment-contract.md` for the
deployment inputs and private-ingress requirements.

### Real-composition verification surface

`node scripts/run-operational-health-tests.mjs` starts a fresh PostgreSQL 16
container and verifies its per-run cluster name and system identifier before
any write. It then creates three verified databases, provisions the ordinary
roles and migrations, runs the explicit DBA namespace and restricted
telemetry install, seeds the local accounts, applies one inventory generation
to each deployment, starts two frontend and two backend processes in the
primary deployment plus one of each in an isolated deployment, and uses a
separate clock/retention deployment with a grantless read-only backend so
retention and incident checks are not mixed with live history. Every process
is launched by `run-with-operational-health-launch.mjs` from an isolated app
root with no `.env` file. Each producer receives its own one-boot grant;
the clock reader receives neither a maintenance URL nor a grant. A loopback
router serves both primary frontends at one canonical origin. The runner checks direct
authorization and origin refusals, authenticated out-of-roster coverage, and
runs `frontend/playwright.operational-health.config.ts` for the browser
timeline, keyboard, focus, refresh and cross-window checks.

The runner builds nothing. Prepare the backend Release assembly and the
frontend production build first (`dotnet build -c Release` in `backend/` and
`npm run build` in `frontend/`), and make local Linux Docker with host
networking, readable `/proc`, Node.js 26 and Chromium available. The runner
checks each child’s published database target and listener ownership, refuses
outbound mail at a loopback proxy and retains only a structured report.
It removes its containers, processes and temporary app roots on success,
failure and interrupt. Unverified cleanup makes the run fail.

## CI

`.github/workflows/ci.yml` runs on push and pull request to `main`. The required
Backend check passes only when three parallel jobs succeed: PostgreSQL
isolation, PostgreSQL performance, and the existing format, focused
bootstrap/disposable-cluster/account-contract checks and release build.
Pull requests also run
`CustomerDbScopeTests.FinalAdmissionRejectsExpiryAfterTentativeWriteAndRollsItBack`
on the hosted merge candidate and require a fresh TRX report with exactly one
executed, passing result linked to that exact test definition. The workflow
also runs a transitive dependency vulnerability scan, frontend audit, lint,
unit tests, production build, Playwright end-to-end tests and Node contract
scripts. A local pass is not evidence that the hosted candidate ran the
expiry regression.
`.github/workflows/kit-verify.yml` runs the kit-declaration checks.
`.github/workflows/publish-backend.yml` is manual (`workflow_dispatch`) and
never publishes on push. It builds and loads the image without pushing, then
passes its image ID to `bash scripts/smoke-backend-image.sh <local-image-id>`.
The script creates and verifies a fresh loopback-only PostgreSQL 16 target.
The image must refuse to start with the restricted login before migration.
A separate migrator invocation prepares the database; the same image must
then start with the restricted login, report exact Docker status `healthy`,
run as UID 10001 and return HTTP 200 from `/health`. Only a passing smoke
allows registry login and publication of that image. The script can be run
locally on an isolated Linux runner with local Docker, Node.js 26 and exclusive
use of port 3001 for the entire smoke. Do not run it with another smoke or a
development server. It does not publish or reuse development configuration.
