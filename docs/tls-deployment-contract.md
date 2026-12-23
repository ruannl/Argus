# TLS and public deployment contract

The kit is a foundation, not a deployment platform. This contract states what
must hold before anything is exposed publicly. The operator owns the hosting,
the certificates, and the network boundary.

## Required conditions

1. **TLS terminates in front of both services.** The frontend and the backend
   must be reachable only over HTTPS in production. The backend should not be
   exposed directly to the internet; put it behind the same ingress or a
   private network as the frontend server.
2. **Exact origins are configured.** `ARGUS_FRONTEND_URL` must be the
   exact public frontend origin. It is used for the backend's origin rule,
   the CORS allowlist, and the links in verification and reset emails. A
   mismatch fails closed with `403`.
3. **Cookies are secure in production.** The Auth.js session cookie is
   `httpOnly`, `sameSite=lax`, and `secure` when `NODE_ENV=production`. Do not
   disable that.
4. **Host trust is explicit and the public host is enforced.** The Auth.js
   route accepts a request only when its `Host` (or a trusted proxy's
   `X-Forwarded-Host`) matches the host of `ARGUS_FRONTEND_URL`. Any other host
   is rejected with an empty `400` before Auth.js runs, so the request never
   reaches callback or cookie handling. `ARGUS_AUTH_TRUST_HOST=true` is for
   local development and trusted proxies: the route then reads
   `X-Forwarded-Host` first, so the proxy must strip or overwrite any
   client-supplied value with the public host. Leave the variable unset in
   production. `ARGUS_FRONTEND_URL` is also pinned as the Auth.js public URL, so
   incoming request origins are rewritten to it as a second control. Setting
   the variable to `false` makes Auth.js reject every host and is not the
   production setting.
5. **The runtime database URL is restricted and requires TLS off-localhost.**
   A non-local `ARGUS_DATABASE_URL` without a password, or without
   `sslmode=require`/`verify-full`, is rejected at startup. The URL must be the
   `argus_runtime` login; a superuser, owner or migrator URL is rejected even
   on localhost. Migrator credentials belong only to maintenance processes;
   test credentials belong only to the disposable test cluster and test process.
   Neither belongs in the web host.
6. **Secrets live in the platform's secret store**, not in committed files,
   image layers, or environment defaults. The container reads configuration
   from environment variables only. Normal startup performs read-only schema
   and role validation; migrations run in a separate, explicitly invoked
   maintenance process with the migrator credential.
7. **Health checks and non-root runtime.** The backend image runs as uid
   10001 and exposes `GET /health` for the platform's health probe.
8. **Email is real before launch.** Replace the bootstrap's development
   Resend placeholder with a real key and a verified sender; otherwise users
   never receive verification or reset links.

## Operational-health deployment requirements

Telemetry is opt-in. When it is enabled, these conditions apply in addition to
the general contract above.

1. **The namespace is an explicit administrator prerequisite.** After ordinary
   database and role provisioning, an administrator authorized to create a
   schema runs `node scripts/provision-operational-health-schema.mjs` against
   the verified target database. Set `ARGUS_ADMIN_DATABASE_URL` and
   `ARGUS_OPERATIONAL_HEALTH_DATABASE` explicitly; the database name must
   match the URL and the connected database. When using the container's
   client, also set `ARGUS_DOCKER_CONTAINER`, `ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME`
   and `ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID` from the intended cluster's
   verified identity. The command creates only
   `argus_operational_health`, owned by `argus_owner`, and makes no grants. Do
   not give `argus_owner`, `argus_migrator` or `argus_runtime` database-level
   `CREATE`, and do not create the namespace from the web host or normal
   bootstrap.
2. **Installation remains with the restricted maintenance authority.** The
   existing `argus_migrator` login acting as `argus_owner` runs
   `dotnet run -- operational-health install` with the deployment reference
   configured. The runtime login receives only schema usage, telemetry reads
   and proof-checked function execution; it never receives DDL, inventory
   writes or launch-verifier access. Installation verifies the PostgreSQL 16
   object definitions and effective permissions before making changes.
   If it refuses a changed schema, leave telemetry disabled and investigate
   the mismatch rather than granting broader rights or dropping history.
3. **Each serving process has one private launch grant.** Before every spawn,
   the launch supervisor runs
   `dotnet run -- operational-health reserve-launch <service> <instance>`. The
   proof, generation and epoch travel only to that process, never through
   command arguments, logs, images or the repository. A delayed or superseded
   start is refused without ownership writes; do not retry by asking the old
   process to rediscover its predecessor. While a replacement is pending,
   its predecessor can still report, but that interval remains partial even
   after the replacement starts or the grant expires.
4. **Collector ingress is private.** The `/internal/operational-health/*`
   endpoints accept only per-instance telemetry credentials over the private
   frontend-to-backend path. Use TLS off loopback, keep the application secret,
   session tokens and database credentials out of this registry, and never
   expose the endpoints through the public ingress.
5. **Deployment and instance identity are non-secret deployment facts.** Set
   `ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT` and
   `ARGUS_OPERATIONAL_HEALTH_INSTANCE` per environment; do not reuse an
   instance reference for concurrent replicas or share a telemetry database
   between environments. Keep `ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS`
   server-only and out of example values. It maps each assigned frontend
   instance to a distinct secret; it does not establish the expected roster.
   Supply the roster independently with `operational-health apply-inventory`
   and renew its validity before it expires.
6. **Clock references are trusted and corroborated.** PostgreSQL UTC and the
   backend or maintenance host UTC must be synchronized. A detected
   discontinuity pauses telemetry reads, launch reservations, activation,
   new batches and cleanup. A failed reservation leaves the prior grant and
   handoff history intact. Start the business server without telemetry rather
   than reusing a grant.
   Correct both clocks and corroborate UTC independently. If the last verified
   time (the fence) is still in the future, wait until real time reaches it.
   The restricted maintainer then runs `dotnet run -- operational-health resume-clock`,
   which requires two stable samples at least one monotonic second apart.
   Running backends must also establish two fresh clock samples before
   resuming telemetry. Recovery rejects buffered slices that start before
   the verified restart time. Never lower the fence, reset the database to recover sooner, or
   rewrite observation times. A cold start cannot detect two clocks that
   agree on the same incorrect time without an independent reference.

7. **Restart order and inventory are explicit deployment steps.** Reserve one
   new grant and start one new process per instance; never carry a grant
   across a restart or let an old process rediscover its predecessor. Keep one
   instance reference per concurrent replica. Issue a strictly higher inventory
   generation with a renewed window before the current one expires, even if
   membership is unchanged. Treat an authenticated instance outside that
   roster as extra coverage rather than evidence that an expected instance
   is healthy.
8. **Disable and purge in stages.** To stop telemetry, remove the optional
   producer settings or grants and restart the affected servers; the customer
   application keeps serving. Use the restricted maintenance `reap` command
   for retained rows only under corroborated UTC and the normal seven-day
   retention. Never delete telemetry objects or rows with ad-hoc SQL, and
   never rewrite a gap as quiet coverage.
9. **The real composition is verified without a deployment.** Run
   `node scripts/run-operational-health-tests.mjs` after building both trees.
   It creates a disposable verified cluster, three deployments (primary,
   isolated and a clock/retention reader) and real frontend/backend replicas,
   then runs the browser, failure, restart, clock, outage, privacy and
   credential-replacement checks against loopback. It
   never consumes at-rest environment files or an ambient URL and retains only
   sanitized evidence. A passing local run does not prove a hosted deployment;
   the operator still owns the live installation and recovery exercise.

## Statement import deployment requirements

**Current scope:** Standard Bank PDF import is active for the approved
production profile (612x792 pages, one fixed masthead asset, empty-user AES-256
V5/R6, documented metadata/table/postamble forms). The backend launches the
parser child after the account, ZAR, period and upload guards pass, so the
child-process requirements below apply to every deployment that offers the PDF
preset.

9. **The proxy admits the bounded import envelope.** Allow multipart requests up
   to 10,100,000 bytes and JSON review mutations up to 256 KiB. Do not raise
   these limits at the trust boundary to compensate for a larger file; the
   importer rejects anything beyond its frozen service bounds.
10. **Request and parser timeouts are compatible.** The backend enforces a
    30-second parser deadline for CSV and PDF parsing. The ingress request
    timeout must be longer than the parser deadline plus normal database work,
    and the runtime must allow the backend to launch the
    `--parse-statement-pdf` child of its own assembly.
11. **Published output is self-contained.** Deploy the published backend output,
    including the server runtime configuration. The PDF child is launched from
    that output, not only from `dotnet run`.
12. **Parsers are bounded.** Expect at most two concurrent parsers per backend
    process, with CSV and PDF sharing the same admission slots. Each PDF child
    has a 256 MiB managed-heap target, a 384 MiB resident-memory ceiling
    enforced by the parent, bounded stdin and stdout, and whole-tree termination
    on timeout or disconnect. A platform that forbids child processes cannot
    serve the Standard Bank PDF preset.
13. **Import privacy survives infrastructure.** Raw uploads are not persisted.
    Ensure proxy access logs, APM traces, error trackers, and backups do not
    capture request bodies, multipart filenames, or financial source text.
    Database backups may retain committed financial rows; backup retention and
    restore drills are operator responsibilities.

## Operator responsibilities

TLS certificates and renewal, network isolation, backups and restore drills,
PostgreSQL upgrades and tuning, secret storage, log retention and shipping,
alerting, and rate-limit placement at the edge. The kit deliberately keeps
in-process rate limiting and a mock billing provider; a real deployment adds
its own provider integration and edge protections.

## Verification before exposure

- `curl -fsS https://<frontend>/` serves the product with HSTS present.
- `curl -fsS https://<backend-host>/health` returns `{"status":"ok"}` only
  from inside the private network.
- A request with a foreign `Origin` receives `403`.
- Sign-up, verification, login, and reset complete against real email.
- The billing webhook accepts a correctly signed provider event and rejects
  an unsigned one with `401`.
