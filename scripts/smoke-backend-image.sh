#!/usr/bin/env bash
# Verify one local image on an isolated runner with exclusive use of port 3001.
# No registry credentials or existing database are used.
set -euo pipefail
umask 077

fail() { printf 'Backend image smoke: %s\n' "$1" >&2; exit 1; }

[[ $# == 1 && $1 =~ ^sha256:[0-9a-f]{64}$ ]] || fail 'pass the local image ID (sha256:...)'
image=$1
[[ -z ${DOCKER_HOST+x}${DOCKER_CONTEXT+x}${BUILDX_BUILDER+x} ]] ||
  fail 'Docker daemon/context/builder overrides are not allowed'
[[ $(uname -s) == Linux ]] || fail 'a local Linux Docker daemon is required'
context=$(docker context show)
endpoint=$(docker context inspect "$context" --format '{{.Endpoints.docker.Host}}')
[[ $endpoint == unix:///* ]] || fail 'Docker must use a local Unix socket'
[[ $(docker image inspect --format '{{.Id}}' "$image") == "$image" ]] || fail 'local image ID not found'
listeners=$(ss -H -ltn 'sport = :3001')
[[ -z $listeners ]] || fail 'port 3001 must be free'

cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.."
slug=$(node --input-type=module -e 'import {productSlug} from "./scripts/provision-db-roles.mjs"; console.log(productSlug(process.cwd()));')
[[ $slug =~ ^[a-z][a-z0-9_]*$ ]] || fail 'the database role prefix is not a safe SQL identifier'
owner="${slug}_owner"
runtime="${slug}_runtime"
migrator="${slug}_migrator"
db_name=argus_smoke
token=$(openssl rand -hex 16)
db="argus_smoke_$token"
probe="$db-probe"
before="$db-before"
migration="$db-migration"
app="$db-app"
label="argus.backend-smoke=$token"
scratch=$(mktemp -d)

cleanup() {
  local status=$? ids id
  if ids=$(timeout 10s docker container ls --all --quiet --no-trunc --filter "label=$label"); then
    if [[ -n $ids ]]; then
      while IFS= read -r id; do
        if [[ ! $id =~ ^[0-9a-f]{64}$ ]]; then
          printf 'Backend image smoke: invalid container ID while cleaning up %s\n' "$db" >&2
          status=1
        elif ! timeout 15s docker rm -f "$id" >/dev/null; then
          printf 'Backend image smoke: could not remove owned container %s (run %s)\n' "$id" "$db" >&2
          status=1
        fi
      done <<<"$ids"
    fi
  else
    printf 'Backend image smoke: could not list owned containers for %s; check containers with label %s\n' "$db" "$label" >&2
    status=1
  fi
  if ! rm -rf -- "$scratch"; then
    printf 'Backend image smoke: could not remove private scratch directory %s\n' "$scratch" >&2
    status=1
  fi
  exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

admin_password=$(openssl rand -hex 32)
migrator_password=$(openssl rand -hex 32)
runtime_password=$(openssl rand -hex 32)
POSTGRES_PASSWORD=$admin_password docker run -d --name "$db" --label "$label" \
  --tmpfs /var/lib/postgresql/data --publish 127.0.0.1::5432 \
  -e POSTGRES_PASSWORD -e "POSTGRES_DB=$db_name" postgres:16 -c "cluster_name=$db" >/dev/null
binding=$(docker port "$db" 5432/tcp)
[[ $binding =~ ^127\.0\.0\.1:([1-9][0-9]{0,4})$ && ${BASH_REMATCH[1]} -le 65535 ]] ||
  fail 'disposable database did not receive a single loopback port'
port=${BASH_REMATCH[1]}
sql_identity="SELECT current_database(), current_setting('cluster_name')"
ready=$(timeout 70s docker exec "$db" sh -ec '
  for i in $(seq 1 60); do
    if pg_isready -q -h 127.0.0.1 -U postgres -d "$POSTGRES_DB"; then
      PGPASSWORD=$POSTGRES_PASSWORD exec psql -XAt -v ON_ERROR_STOP=1 -h 127.0.0.1 \
        -U postgres -d "$POSTGRES_DB" -c "$1"
    fi
    sleep 1
  done
  exit 1
' smoke-db "$sql_identity") || fail 'disposable database did not become ready'
[[ $ready == "$db_name|$db" ]] || fail 'disposable database identity did not match'

ARGUS_DOCKER_CONTAINER=$db ARGUS_ADMIN_DATABASE_URL="postgres://postgres:$admin_password@127.0.0.1:$port/$db_name?sslmode=disable" \
  ARGUS_MIGRATOR_PASSWORD=$migrator_password ARGUS_RUNTIME_PASSWORD=$runtime_password node scripts/provision-db-roles.mjs
docker exec "$db" psql -Xq -v ON_ERROR_STOP=1 -U postgres -d "$db_name" -c "
  GRANT USAGE, CREATE ON SCHEMA public TO \"$owner\";
  GRANT USAGE ON SCHEMA public TO \"$runtime\";
  REVOKE CREATE ON SCHEMA public FROM PUBLIC;"
identity=$(PGPASSWORD=$runtime_password timeout 30s docker run --rm --network host --name "$probe" \
  --label "$label" -e PGPASSWORD postgres:16 psql -XAt -v ON_ERROR_STOP=1 \
  -h 127.0.0.1 -p "$port" -U "$runtime" -d "$db_name" -c "$sql_identity, session_user, current_user")
[[ $identity == "$db_name|$db|$runtime|$runtime" ]] || fail 'forwarded database or restricted login identity did not match'
printf 'Docker context=%s endpoint=%s DB=%s cluster=%s port=%s login=%s\n' \
  "$context" "$endpoint" "$db_name" "$db" "$port" "$runtime"

cat >"$scratch/runtime.env" <<EOF
ARGUS_DATABASE_URL=postgres://$runtime:$runtime_password@127.0.0.1:$port/$db_name?sslmode=disable
ARGUS_API_SECRET=$(openssl rand -hex 32)
ARGUS_FRONTEND_URL=http://127.0.0.1:3000
ARGUS_RESEND_API_KEY=re_test_key_with_at_least_20_bytes
ARGUS_RESEND_FROM=local@example.com
ARGUS_BILLING_WEBHOOK_SECRET=$(openssl rand -hex 32)
ARGUS_HOST=127.0.0.1
EOF

start_web() {
  docker run -d --name "$1" --label "$label" --network host \
    --env-file "$scratch/runtime.env" "$image" >/dev/null
}

start_web "$before"
[[ $(docker inspect --format '{{.Image}}' "$before") == "$image" ]] || fail 'negative control used a different image'
result=$(timeout 60s docker wait "$before") || fail 'unmigrated start did not exit promptly'
[[ $result =~ ^[1-9][0-9]*$ ]] || fail 'unmigrated start did not exit nonzero'
state=$(docker inspect --format '{{.State.Running}} {{.State.Health.Status}}' "$before")
case "$state" in
  'false starting'|'false unhealthy') ;;
  *) fail 'negative control did not stop in a non-healthy state' ;;
esac
health_exits=$(docker inspect --format '{{range .State.Health.Log}}{{.ExitCode}} {{end}}' "$before")
[[ ! $health_exits =~ (^|[[:space:]])0([[:space:]]|$) ]] ||
  fail 'negative control previously passed a health probe'
docker logs "$before" >"$scratch/before.log" 2>&1
grep -Fq 'schema_migrations and data_migrations must exist after initialization' "$scratch/before.log" ||
  fail 'unmigrated start did not reject the missing migration ledgers'
printf 'Unmigrated start: image=%s exit=%s running/health=%s; missing migration ledgers\n' "$image" "$result" "$state"

ARGUS_DATABASE_URL="postgres://$migrator:$migrator_password@127.0.0.1:$port/$db_name?sslmode=disable" \
  docker run -d --name "$migration" --label "$label" --network host -e ARGUS_DATABASE_URL "$image" migrate >/dev/null
result=$(timeout 120s docker wait "$migration") || fail 'migration did not exit promptly'
[[ $result == 0 ]] || fail "migration failed (container exit $result)"
printf 'Migration: image=%s exit=0\n' "$image"

start_web "$app"
[[ $(docker inspect --format '{{.Image}}' "$app") == "$image" ]] || fail 'normal start used a different image'
deadline=$((SECONDS + 60))
while true; do
  health=$(docker inspect --format '{{.State.Running}} {{.State.Health.Status}}' "$app")
  case "$health" in
    'true healthy') break ;;
    'true starting') (( SECONDS < deadline )) || fail 'normal start never became healthy' ;;
    *) fail 'normal start stopped or reported an unhealthy status' ;;
  esac
  sleep 1
done
uid=$(docker exec "$app" id -u)
[[ $uid == 10001 ]] || fail 'normal start did not run as UID 10001'
status=$(curl --noproxy '*' --silent --show-error --max-time 5 --output /dev/null \
  --write-out '%{http_code}' http://127.0.0.1:3001/health) || fail 'loopback health request failed'
[[ $status == 200 ]] || fail 'loopback health did not return HTTP 200'
printf 'Normal start: image=%s health=healthy uid=%s http=%s\n' "$image" "$uid" "$status"
