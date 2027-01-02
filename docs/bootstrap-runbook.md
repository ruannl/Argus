# Bootstrap runbook

First run in a placed project, through verified local development. This is the
same sequence printed by the CLI and by the bootstrap itself.

## Prerequisites

None of these is installed for you.

- **.NET 10 SDK (dotnet)** — builds and runs the backend.
- **Node.js 26.x and npm** — runs the bootstrap, repository scripts, and the
  Next.js frontend. The root `.nvmrc` selects the same major as CI. Check
  `node --version` before running the bootstrap.
- **PostgreSQL** — a running Docker container named `postgres_db`, or a local
  PostgreSQL with `psql` and `createdb` on `PATH`.
- **openssl** — used to generate local secrets.

## Step 1: run the bootstrap

```text
node scripts/bootstrap-dev.mjs
```

The bootstrap:

1. verifies `openssl`, `dotnet`, and PostgreSQL availability;
2. checks that admin SQL, backend TCP and any saved URLs refer to the same
   loopback database, schema and expected logins;
3. creates the intended database if absent and provisions the non-login
   owner, migrator and restricted runtime only on a verified empty target;
4. writes a runtime-only `backend/.env`, an ignored `backend/.env.maintenance`
   for the migrator URL, and `frontend/.env`; it generates the application
   secret, the billing webhook secret and the Auth.js secret, and writes the
   development Resend placeholder. While that placeholder is in use it also
   sets `ARGUS_DEV_MAIL_OUTBOX=.dev-mail/outbox.jsonl` for local mail capture;
5. runs `dotnet run -- migrate` and `dotnet run -- seed` in separate maintenance
   children that receive only the migrator URL.

An installation with only the initial baseline needs explicit maintenance
`dotnet run -- migrate` before bootstrap; follow the backup and writer shutdown
steps in the [maintenance runbook](persistence-migration-runbook.md).
On an existing current schema bootstrap validates both saved connections and the catalog
before running seed. It does not reprovision roles, change grants or rewrite
environment files. A foreign, conflicting, unverified, drifted or pre-baseline
target is refused. Keep the database offline during provisioning. After an
interruption, retry only the same verified target with matching credentials;
missing credentials require separate recovery, never a password reset.
See [database maintenance](persistence-migration-runbook.md) for refusal and recovery.
To use pinned seed
passwords, set `ARGUS_SEED_DEV_PASSWORD` and `ARGUS_SEED_USER_PASSWORD` before
the first run; the bootstrap forwards them only to the seed child.

## Step 2: start the servers

```text
cd backend
dotnet run

cd frontend
npm ci
npm run dev
```

The backend validates the prepared schema and the restricted runtime role
before serving; it refuses to start if the baseline is missing or the catalog
or role configuration drifted. The backend serves on `http://127.0.0.1:3001`; the
frontend on `http://127.0.0.1:3000`.

## Step 3: sign in and verify

The bootstrap prints the seeded account passwords. Sign in at
`http://127.0.0.1:3000/login`:

- `dev@example.test` — admin and lifetime account;
- `user@example.test` — verified subscriber.

For signup, enter an email address and open the verification link, then
choose the password. Opening the link alone does not activate the account.
With the default bootstrap placeholder, verification, password-reset,
already-registered and suspicious-sign-in mail is appended as JSON lines to
the git-ignored `backend/.dev-mail/outbox.jsonl` instead of being sent. The
newest verification or password-reset link is also written on its own line to
`backend/.dev-mail/latest-link.txt`; open that URL directly. Do not click URLs
inside the raw JSON fields in `outbox.jsonl`, because trailing JSON characters
can become part of the URL and make the link appear invalid. Both files
contain live one-time links, so do not share them or commit them. The outbox
capture exists only in Debug local development builds; Release builds reject
`ARGUS_DEV_MAIL_OUTBOX`. The backend does not log verification or reset links.

To exercise signup or password reset with a real mailbox, configure a valid
Resend key and verified sender and remove `ARGUS_DEV_MAIL_OUTBOX`. The
backend refuses to start with both a real key and the local outbox, or when
the outbox is enabled with a non-loopback frontend origin or non-local
database.

## Step 4: verify the installation

```bash
cd backend
dotnet build -c Release -warnaserror

cd ..
node scripts/run-backend-tests.mjs

cd frontend
npm run lint
npm run test
npm run build
```

`run-backend-tests.mjs` requires Docker. It starts a fresh PostgreSQL 16
cluster, publishes it only on a temporary loopback port, and removes the
container when the run finishes, fails or handles an interrupt. It also
attempts removal by the per-run container name when Docker created the
container but the launch result was lost or the process was interrupted,
and it targets only that name or the returned container ID. If a hard kill
prevents cleanup, use `docker ps -a --filter name=argus_test_` to identify the
container for that run and remove only that container. The fixture
checks PostgreSQL's system identifier and the launcher's per-run cluster name
before any role setup or table reset. It ignores configured test URLs and
does not read or change any old `.env.test` file or development-cluster database.

Maintenance commands are explicit:

```text
cd backend
dotnet run -- migrate
dotnet run -- seed
```

They read `backend/.env.maintenance` or a process-scoped `ARGUS_DATABASE_URL`
and never start the web host.

## Optional: operational health

Telemetry is opt-in and never part of the normal bootstrap. With the ordinary
database, roles and business migrations already prepared, the order is:

1. **Database administrator namespace.** Run
   `node scripts/provision-operational-health-schema.mjs` with an explicit
   `ARGUS_ADMIN_DATABASE_URL` and `ARGUS_OPERATIONAL_HEALTH_DATABASE`. Set
   `ARGUS_DOCKER_CONTAINER` plus the verified cluster name and identifier when
   the container's client is used. It creates only the empty
   `argus_operational_health` namespace owned by `argus_owner`.
2. **Restricted installation.** Run
   `dotnet run -- operational-health install` as the migrator assuming
   `argus_owner`, with `ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT` set to the same
   deployment reference the servers use. Do not run the installer as the
   runtime login.
3. **Authoritative inventory.** Apply one generation for the expected roster
   with `dotnet run -- operational-health apply-inventory <generation>
   <from-utc> <to-utc> '<json>'`. The JSON maps `frontend` and `backend` to
   instance references. Renew the effective window before it expires; do not
   derive the roster from traffic. An extra authenticated source is extra
   coverage, never evidence that an expected source is healthy.
4. **Build before reserving.** Build the backend Release assembly and the
   frontend before the first launch reservation. Start each serving process
   through `node scripts/run-with-operational-health-launch.mjs`
   `<backend|frontend> <instance> <port>`; the supervisor reserves one grant
   per actual spawn, and its output carries the proof only to that process.

Restart order is one new reservation and one new process per instance. A
replacement is reserved against the current predecessor; never reuse a grant,
never ask an old process to discover a replacement, and do not route a launch
through the reserving process's standard output. A refused reservation starts
the business server without telemetry rather than with stale authority.

### Local development launch

For manual local testing with the ordinary development commands, first complete
the explicit DBA namespace, restricted installation and inventory steps above.
Keep `ARGUS_OPERATIONAL_HEALTH_ENABLED=true` and the same deployment reference
configured in both runtime `.env` files, assign the backend and frontend
instances that appear in the inventory, and configure the private frontend
credential and backend registry. The runtime URL in `backend/.env` and the
migrator URL in `backend/.env.maintenance` must use different logins for the
same loopback PostgreSQL database.

Start the backend first so `dotnet run` builds the local Debug assembly used by
the frontend's launch supervisor. In separate terminals, run:

```bash
# In backend/
ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH=true dotnet run

# In frontend/
ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH=true npm run dev
```

The launch-only setting is deliberately not stored in either `.env` file. It
asks the local supervisor to reserve a fresh one-boot grant through a separate
maintenance child before starting each development server; the grant reaches
only that serving process. The supervisor reads only the required local
settings, refuses grant issuance unless both database URLs identify the same
loopback database and deployment references agree, and starts the application
without telemetry when a grant cannot be issued. It never provisions the
schema, installs telemetry objects or changes inventory. Without the launch
setting, `npm run dev` retains normal Next.js development behavior and telemetry
is forced off; unflagged `dotnet run` retains its existing behavior.

If the clock guard records an incident, the admin view is unavailable and new
starts, batches, reservations and cleanup pause. Correct both PostgreSQL and
host UTC, wait until real time reaches any persisted future fence, then run
`operational-health resume-clock` as the restricted maintainer. Recovery needs
two stable samples at least one monotonic second apart; running backends
requalify before resuming. Never lower the fence, force expiry or reset the
database to recover sooner.

To disable telemetry in stages, stop the affected producers or remove the
optional settings, then restart the servers; customer routes continue. A
guarded purge uses the same clock admission and seven-day retention as the
normal reader: `operational-health reap` only while UTC is corroborated, and
only through the restricted maintenance login. Do not delete telemetry rows
with ad-hoc SQL. Safe local verification uses the seeded
`dev@example.test` admin account and the view at
`http://127.0.0.1:3000/admin/operational-health`. It shows operational
metadata. A system-failure entry may carry the customer's opaque reference for
support correlation; aggregate operation rows never carry it, and email
addresses, customer content and financial data never enter telemetry.

The full isolated exercise is:

```bash
node scripts/run-operational-health-tests.mjs
```

It requires the backend Release assembly, the frontend production build,
local Linux Docker with host networking, readable `/proc` process and socket
information, Node.js 26 and Chromium. It never reads `backend/.env`,
`frontend/.env`, an ambient database URL or an existing listener. It creates
separate primary, isolated and clock/retention deployments, and it removes
its cluster and processes on success, failure or interrupt. It checks the
published database endpoint against the container's system identifier and
checks listener ownership before serving requests. The test launcher routes
outbound HTTP(S) from the backend to a loopback refusal proxy. Registration
must reach that proxy without establishing a tunnel to the mail service.
The run fails if cleanup cannot be verified. The evidence folder contains
only a structured report, not child output, browser snapshots or traces.

## Troubleshooting

- **`dotnet` not found** — install the .NET 10 SDK so `dotnet --version`
  works.
- **PostgreSQL not found** — start a Docker container named `postgres_db`, or
  install the PostgreSQL client tools so `psql` and `createdb` resolve.
- **Port already in use** — stop the process on 3000/3001, or change
  `ARGUS_PORT` (backend) and the frontend dev port together, then update
  `ARGUS_FRONTEND_URL`/`ARGUS_BACKEND_URL` so the origin check
  still matches.
- **Backend refuses to start with a configuration error** — it is
  fail-closed: a missing or short `ARGUS_API_SECRET`, an invalid
  `ARGUS_FRONTEND_URL`, a non-local database URL without a password
  and TLS, or `ARGUS_DEV_MAIL_OUTBOX` outside loopback local development
  with the development Resend placeholder is rejected on purpose.
