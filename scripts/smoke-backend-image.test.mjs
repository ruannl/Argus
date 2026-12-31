import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const smoke = fileURLToPath(new URL("./smoke-backend-image.sh", import.meta.url));
const image = `sha256:${"a".repeat(64)}`;
const cluster = `argus_smoke_${"b".repeat(32)}`;
const missingBaseline = "database baseline is missing; initialize a verified empty database";

// Stub only the external Docker/HTTP boundary. The real smoke driver,
// including its state checks and ordering, runs for every case.
const docker = `#!/usr/bin/env bash
set -euo pipefail
case "$1" in
  context) if [[ $2 == show ]]; then echo default; else echo unix:///var/run/docker.sock; fi ;;
  image) echo "$IMAGE" ;;
  port) echo "127.0.0.1:34567" ;;
  run)
    if [[ " $* " == *" -U argus_runtime "* ]]; then
      echo "argus_smoke|\${PROBE_CLUSTER:-$CLUSTER}|argus_runtime|argus_runtime"
    elif [[ \${*: -1} == migrate ]]; then
      echo migration >>"$TRACE"
    fi
    ;;
  exec)
    if [[ " $* " == *" id -u "* ]]; then echo "\${WEB_UID:-10001}"
    elif [[ " $* " == *" sh -ec "* ]]; then echo "argus_smoke|$CLUSTER"
    elif [[ " $* " == *" -f - "* ]]; then
      sql=$(cat)
      if [[ $sql == *"SELECT 1 FROM pg_catalog.pg_roles"* ]]; then echo 0
      elif [[ $sql == *"WITH application_roles AS"* && $sql != *"BEGIN;"* ]]; then echo 1; fi
    fi
    ;;
  inspect)
    if [[ $2 == --type ]]; then exit 1; fi
    case "$3" in
      '{{.Image}}')
        if [[ $4 == *-app ]]; then echo "\${WEB_IMAGE:-$IMAGE}"; else echo "$IMAGE"; fi ;;
      '{{.State.Running}} {{.State.Health.Status}}')
        if [[ $4 == *-before ]]; then echo 'false unhealthy'; else echo "true \${WEB_HEALTH:-healthy}"; fi ;;
      '{{range .State.Health.Log}}{{.ExitCode}} {{end}}') echo "\${BEFORE_PROBE:-}" ;;
      *) exit 90 ;;
    esac
    ;;
  wait) if [[ $2 == *-before ]]; then echo "\${BEFORE_EXIT:-1}"; else echo "\${MIGRATE_EXIT:-0}"; fi ;;
  logs) echo "\${BEFORE_LOG:-$MISSING_BASELINE}" ;;
  container)
    [[ $* == "container ls --all --quiet --no-trunc --filter label=argus.backend-smoke=\${CLUSTER#argus_smoke_}" ]] || exit 90
    if [[ \${CLEANUP_LIST_ERROR:-0} == 1 ]]; then exit 124; fi
    printf '%s\\n' "\${CLEANUP_ID:-}"
    ;;
  rm)
    [[ $2 == -f && $3 == "$CLEANUP_ID" ]] || exit 90
    exit 1
    ;;
  *) exit 90 ;;
esac
`;

function run(t, { noMigration = false, ...extra } = {}) {
  const dir = mkdtempSync(path.join(os.tmpdir(), "argus-image-test-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const trace = path.join(dir, "trace");
  const tools = {
    docker,
    ss: "#!/usr/bin/env bash\nexit 0\n",
    openssl: "#!/usr/bin/env bash\nprintf '%0*d' \"$((2*$3))\" 0 | tr '0' 'b'\n",
    curl: "#!/usr/bin/env bash\nprintf '%s' \"${WEB_HTTP:-200}\"\n",
  };
  for (const [name, contents] of Object.entries(tools)) {
    writeFileSync(path.join(dir, name), contents, { mode: 0o700 });
  }
  const result = spawnSync("bash", [smoke, image], {
    encoding: "utf8",
    env: {
      PATH: `${dir}${path.delimiter}${process.env.PATH}`,
      TMPDIR: dir,
      IMAGE: image,
      CLUSTER: cluster,
      TRACE: trace,
      MISSING_BASELINE: missingBaseline,
      ...extra,
    },
    timeout: 10_000,
  });
  assert.equal(existsSync(trace), !noMigration, result.stderr);
  return result;
}

test("accepts only a successful migration and exact healthy runtime", (t) => {
  const result = run(t);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /Unmigrated start:.*exit=1.*missing database baseline/);
  assert.match(result.stdout, /Normal start:.*health=healthy uid=10001 http=200/);
});

for (const [title, env, diagnostic] of [
  ["rejects a different database", { PROBE_CLUSTER: "wrong", noMigration: true }, /forwarded database/],
  ["rejects a successful unmigrated start", { BEFORE_EXIT: "0", noMigration: true }, /did not exit nonzero/],
  ["rejects a prior successful probe before migration", { BEFORE_PROBE: "0 ", noMigration: true }, /previously passed/],
  ["rejects an unrelated unmigrated failure", { BEFORE_LOG: "some other error", noMigration: true }, /missing database baseline/],
  ["rejects a migration failure", { MIGRATE_EXIT: "1" }, /migration failed/],
  ["rejects a substituted image", { WEB_IMAGE: `sha256:${"c".repeat(64)}` }, /different image/],
  ["rejects unhealthy, which contains the text healthy", { WEB_HEALTH: "unhealthy" }, /unhealthy status/],
  ["rejects the wrong process UID", { WEB_UID: "0" }, /UID 10001/],
  ["rejects HTTP success other than 200", { WEB_HTTP: "204" }, /HTTP 200/],
]) {
  test(title, (t) => {
    const result = run(t, env);
    assert.equal(result.status, 1, result.error ?? result.stdout);
    assert.match(result.stderr, diagnostic);
    assert.doesNotMatch(result.stdout, /Normal start:/);
  });
}

test("fails cleanup when Docker cannot confirm which containers are owned", (t) => {
  const result = run(t, { CLEANUP_LIST_ERROR: "1" });
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, new RegExp(`could not list owned containers.*${cluster}`));
});

test("fails cleanup when an owned container cannot be removed", (t) => {
  const result = run(t, { CLEANUP_ID: "e".repeat(64) });
  assert.equal(result.status, 1, result.stderr);
  assert.match(result.stderr, /could not remove owned container/);
});
