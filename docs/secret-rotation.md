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
2. Update `ARGUS_RESEND_API_KEY` and `ARGUS_RESEND_FROM`; remove the
   local-development `ARGUS_DEV_MAIL_OUTBOX` setting if present (the backend
   refuses a real key and the local outbox together), then restart the
   backend.
3. Delete the old key. Delivery failures are logged, never surfaced to
   account flows, so monitor backend logs after rotating.

## Operational health

A frontend collector credential authenticates one frontend instance to the
private collector. Generate a distinct random value for that instance; never
reuse the application secret or another instance's credential. Changing it
never changes customer application authentication, the expected inventory or
the peer instances.

**Routine rotation.** If a bounded overlap is acceptable, it applies only to
that exact frontend-instance binding and deployment:

1. Generate the replacement credential.
2. Replace only that instance's entry in every backend collector's
   `ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS` registry and restart the
   collectors before switching the frontend. While a collector has not yet
   restarted, the old credential can still reach that old replica; bound that
   overlap deliberately or finish all collector restarts first.
3. Update only the corresponding frontend's private credential, start it with
   a fresh launch grant, and verify the new value is accepted.
4. Remove the old entry from every collector registry and restart each
   collector; verify every collector refuses the old value and that an
   unaffected peer instance still reports. If a collector cannot apply the
   change, isolate it rather than leaving the old value accepted there.

**Suspected compromise.** Remove or disable the affected credential on every
collector with no overlap:

1. Stop the affected producer if it can be stopped.
2. Remove its entry from every collector registry and restart or replace every
   collector. Take a collector that cannot apply the change out of service.
3. Only after the old credential is refused everywhere, issue the new value to
   the same instance and start it with a fresh launch grant.
4. Verify with the synthetic replacement check that the old value is refused
   by all collectors, unaffected peer instances still report, and inventory
   and customer authentication are unchanged.

A credential mismatch or removal interrupts telemetry, not customer traffic.
Do not change the expected inventory or mark the resulting interval quiet to
hide that gap. `scripts/run-operational-health-tests.mjs` exercises these
synthetic credentials only in its disposable composition; no live credential
is rotated there.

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
