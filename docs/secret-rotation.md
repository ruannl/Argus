# Secret rotation

## Inventory

| Secret | Where it lives | Protects |
| --- | --- | --- |
| Application secret (`ARGUS_API_SECRET`) | `backend/.env`, `frontend/.env` | Proves the caller is the trusted frontend |
| Auth.js secret (`ARGUS_AUTH_SECRET`) | `frontend/.env` | Encrypts the frontend session cookie |
| Billing webhook secret (`ARGUS_BILLING_WEBHOOK_SECRET`) | `backend/.env`, provider dashboard | Verifies provider webhook signatures |
| Resend API key (`ARGUS_RESEND_API_KEY`) | `backend/.env`, Resend dashboard | Sends verification and reset email |
| Optional telemetry collector credential | Frontend instance's private server environment and its entry in the backend `ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS` registry | Authenticates one frontend instance to the private collector |
| Optional telemetry launch proof | Private launch supervisor output and the assigned process only | Authorizes one boot and that producer's batches |
| Runtime database password (`argus_runtime`) | `backend/.env` `ARGUS_DATABASE_URL` | Normal web database access |
| Migrator database password (`argus_migrator`) | ignored `backend/.env.maintenance` or a maintenance-child environment | Offline migrate/seed |
| Test-maintenance database password | generated anew by the disposable test-cluster launcher | Isolation test fixtures |

No secret is ever committed. `.env` files are git-ignored; the packed kit
archive excludes `.env` and key/certificate material. The origin record
contains project identity only, never secrets.

## Application secret

1. Generate a new value: `openssl rand -hex 32`.
2. Update `ARGUS_API_SECRET` in `backend/.env` and `frontend/.env` to
   the same value.
3. Restart the backend and the frontend. Sessions are unaffected; a mismatch
   between the two fails closed with `401 unauthorized`.

Rotate after any suspected exposure, and whenever the frontend's server
environment may have leaked.

## Auth.js secret

1. Generate a new value: `openssl rand -hex 32`.
2. Update `ARGUS_AUTH_SECRET` in `frontend/.env` and restart the
   frontend.
3. Every frontend session cookie becomes unreadable; users sign in again.
   Backend sessions remain valid until their own expiry or revocation.

## Billing webhook secret

1. Generate and set the new secret in the provider's webhook settings.
2. Update `ARGUS_BILLING_WEBHOOK_SECRET` and restart the backend.
3. Any webhook signed with the old secret receives `401` and is retried by
   the provider with the new signature. Apply both changes together to avoid
   a window of rejected deliveries.

## Resend API key

1. Create a new key in Resend and verify the sender domain.
2. Update `ARGUS_RESEND_API_KEY` and `ARGUS_RESEND_FROM` and
   restart the backend.
3. Delete the old key. Delivery failures are logged, never surfaced to
   account flows, so monitor backend logs after rotating.

## Operational health

1. Generate a distinct random credential for the affected frontend instance.
   Never reuse the application secret or another instance's credential.
2. Replace that instance's entry in every backend collector's registry and
   update only the corresponding frontend's private credential. Restart the
   affected services with fresh launch grants. Until all collectors have
   restarted, an old credential may still work on an old replica.
3. Check that the old credential is refused and the new instance can report.
   A mismatch interrupts telemetry, not business traffic. Do not change
   inventory or mark an interrupted interval as quiet to hide that gap.

If a launch proof leaks, stop the affected producer and activate a replacement
with a fresh grant for the same slot. Reserving a grant or waiting for the
start deadline does **not** revoke an already active writer. Confirm that the
new generation is active. Keep the proof out of logs and command arguments.
See `docs/tls-deployment-contract.md` for the clock recovery procedure if
reservation or activation is paused.

## Database passwords

`argus_owner` is `NOLOGIN` and has no password. Rotate the two login roles
separately; never copy a migrator or test URL into `backend/.env`.

### Runtime login

1. Change the `argus_runtime` password under administrator authority.
2. Update the runtime `ARGUS_DATABASE_URL` in `backend/.env` and restart the
   backend. A non-local URL must include the password and
   `sslmode=require` or `sslmode=verify-full`.
3. Confirm the host validates the runtime role and starts; a privileged URL is
   rejected.

### Migrator login

1. Change the `argus_migrator` password under administrator authority.
2. Update only `backend/.env.maintenance` (or the next maintenance child's
   scoped environment).
3. Run `dotnet run -- migrate` in a separate process; the normal host must
   never receive or persist this value.

### Test-maintenance login

Run `node scripts/run-backend-tests.mjs` to create a fresh cluster with a new
password. There is no test password to rotate in the project. Old `.env.test`
files are ignored; if one contains a still-valid credential from the old
setup, rotation follows the policy for the system that issued that credential.

The database URL for every non-local host must include a password and TLS.
Rotate after suspected exposure, and treat any runtime environment containing
owner, migrator or test-maintenance values as a layout defect to cut over, not
as a harmless ignored key.
