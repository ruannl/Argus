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
2. creates the development database;
3. provisions the non-login owner, migrator and restricted-runtime roles;
4. writes a runtime-only `backend/.env`, an ignored `backend/.env.maintenance`
   for the migrator URL, and `frontend/.env`; it generates the application
   secret, the billing webhook secret and the Auth.js secret, and writes the
   development Resend placeholder;
5. runs `dotnet run -- migrate` and `dotnet run -- seed` in separate maintenance
   children that receive only the migrator URL.

It is idempotent. Existing keys are never overwritten, and re-running it
preserves your secrets, role passwords and accounts. To use pinned seed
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
before serving; it refuses to start if maintenance is pending or the role
configuration drifted. The backend serves on `http://127.0.0.1:3001`; the
frontend on `http://127.0.0.1:3000`.

## Step 3: sign in and verify

The bootstrap prints the seeded account passwords. Sign in at
`http://127.0.0.1:3000/login`:

- `dev@example.test` — admin and lifetime account;
- `user@example.test` — verified subscriber.

For signup, enter an email address, open the verification link, and then
choose the password. Opening the link alone does not activate the account.
To exercise signup or password reset with a real mailbox, configure a valid
Resend key and verified sender. The development placeholder does not deliver
mail, and the backend does not log verification or reset links.

## Step 4: verify the installation

```bash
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
  `ARGUS_FRONTEND_URL`, or a non-local database URL without a password
  and TLS is rejected on purpose.
