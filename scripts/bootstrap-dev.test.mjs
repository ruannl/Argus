import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { runBootstrap } from "./bootstrap-dev.mjs";

const ADMIN_URL = "postgres://postgres:admin-secret@127.0.0.1:55432/argus_bootstrap_t10";
const TEST_URL = "postgres://postgres:admin-secret@127.0.0.1:55432/argus_test";

function ok(stdout = "") {
  return { status: 0, stdout, stderr: "" };
}

function makeRoot(brand = 'public static class Brand { public const string ProductSlug = "argus"; }') {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "argus-bootstrap-"));
  fs.mkdirSync(path.join(root, "backend"), { recursive: true });
  fs.mkdirSync(path.join(root, "frontend"), { recursive: true });
  fs.writeFileSync(path.join(root, "backend", "Brand.cs"), brand);
  return root;
}

function makeSpawn({ roleExists = false, populated = false, differentCluster = false, refuseBaseline = false, failedExistence = false, unsafeRoles = false } = {}) {
  let hexCounter = 0;
  const calls = [];
  const spawn = (command, args, options = {}) => {
    calls.push({ command, args, options });
    if (command === "openssl") {
      if (args[0] === "version") {
        return ok("OpenSSL 3.0.0");
      }
      hexCounter += 1;
      return ok(hexCounter.toString(16).padStart(64, "0"));
    }
    if (command === "dotnet" && args[0] === "--version") {
      return ok("10.0.0");
    }
    if (command === "docker" && args[0] === "ps") {
      return ok("argus_pg16_t10\npostgres_db\n");
    }
    if (command === "docker" && args[0] === "exec") {
      const sql = options.input ?? "";
      if (sql.includes("SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = ")) {
        return ok(roleExists ? "1" : "0");
      }
      if (sql.includes("WITH application_roles AS") && !sql.includes("BEGIN;")) {
        return ok(unsafeRoles ? "0" : "1");
      }
      if (sql.includes("pg_catalog.pg_database WHERE datname")) {
        if (failedExistence) return { status: 1, stdout: "", stderr: "probe failed" };
        return ok(populated ? "1" : "0");
      }
      if (sql.includes("pg_catalog.pg_control_system()") && !sql.includes("BEGIN;")) {
        const database = args[args.indexOf("-d") + 1];
        return ok(`100|${database}|${database === "postgres" ? 5 : 11}|2200|postgres|postgres`);
      }
      return ok();
    }
    if (command === "dotnet" && args[0] === "run") {
      const url = new URL(options.env.ARGUS_DATABASE_URL);
      const database = url.pathname.slice(1);
      const oid = database === "postgres" ? 5 : 11;
      if (args.at(-1) === "probe-bootstrap-target") {
        return ok(`bootstrap-target ${differentCluster ? 999 : 100}|${database}|${oid}|2200|postgres|postgres|${populated ? "existing" : "empty"}`);
      }
      if (args.at(-1) === "probe-bootstrap-login") {
        return ok(`bootstrap-login ${database}|${oid}|2200|${url.username}|${url.searchParams.get("role") ?? url.username}`);
      }
      if (args.at(-1) === "inspect-bootstrap-baseline" && refuseBaseline) {
        return { status: 1, stdout: "", stderr: "database migration history is invalid or belongs to an unsupported lineage" };
      }
      if (args.at(-1) === "inspect-bootstrap-baseline") return ok("bootstrap-baseline complete");
      return ok("");
    }
    return ok();
  };
  return { spawn, calls };
}

function dotnetRuns(calls) {
  return calls.filter((call) => call.command === "dotnet" && call.args[0] === "run");
}

test("bootstrap writes runtime-only backend/.env and delivers secrets per child", () => {
  const root = makeRoot();
  const { spawn, calls } = makeSpawn({ roleExists: false });
  const lines = [];
  const result = runBootstrap({
    spawnSync: spawn,
    root,
    env: {
      ARGUS_DATABASE_URL: ADMIN_URL,
      ARGUS_TEST_DATABASE_URL: TEST_URL,
      ARGUS_DOCKER_CONTAINER: "argus_pg16_t10",
      ARGUS_SEED_DEV_PASSWORD: "dev-seed-password",
      ARGUS_SEED_USER_PASSWORD: "user-seed-password",
    },
    log: (line) => lines.push(line),
    output: (line) => lines.push(line),
    error: (line) => lines.push(line),
  });

  assert.equal(result.ok, true, lines.join("\n"));
  const backendEnv = fs.readFileSync(path.join(root, "backend", ".env"), "utf8");
  const maintenanceEnv = fs.readFileSync(path.join(root, "backend", ".env.maintenance"), "utf8");
  assert.match(backendEnv, /ARGUS_DATABASE_URL=postgres:\/\/argus_runtime:/);
  assert.match(backendEnv, /ARGUS_RESEND_API_KEY=dev-placeholder-key-not-for-production/);
  assert.match(backendEnv, /ARGUS_DEV_MAIL_OUTBOX=\.dev-mail\/outbox\.jsonl/);
  assert.doesNotMatch(backendEnv, /ARGUS_TEST_DATABASE_URL|ARGUS_MAINTENANCE_DATABASE_URL/);
  assert.equal(fs.existsSync(path.join(root, "backend", ".env.test")), false);
  assert.equal(calls.some((call) => call.options.input?.includes("argus_test")), false);
  assert.match(maintenanceEnv, /ARGUS_DATABASE_URL=postgres:\/\/argus_migrator:/);
  assert.equal(fs.statSync(path.join(root, "backend", ".env.maintenance")).mode & 0o777, 0o600);

  const runs = dotnetRuns(calls).filter(call => ["migrate", "seed"].includes(call.args.at(-1)));
  assert.equal(runs.length, 2);
  const migrate = runs[0];
  const seed = runs[1];
  assert.equal(migrate.options.env.ARGUS_DATABASE_URL, maintenanceEnv.trim().slice("ARGUS_DATABASE_URL=".length));
  assert.equal(migrate.options.env.ARGUS_TEST_DATABASE_URL, undefined);
  assert.equal(migrate.options.env.ARGUS_API_SECRET, undefined);
  assert.equal(seed.options.env.ARGUS_SEED_DEV_PASSWORD, "dev-seed-password");
  assert.equal(seed.options.env.ARGUS_SEED_USER_PASSWORD, "user-seed-password");
  assert.doesNotMatch(lines.join("\n"), /postgres:\/\/postgres:admin-secret@/);
});

test("bootstrap preserves existing runtime and maintenance values on a re-run", () => {
  const root = makeRoot();
  fs.writeFileSync(
    path.join(root, "backend", ".env"),
    "ARGUS_DATABASE_URL=postgres://argus_runtime:existing@127.0.0.1:55432/argus_bootstrap_t10?search_path=public\n",
  );
  fs.writeFileSync(
    path.join(root, "backend", ".env.maintenance"),
    "ARGUS_DATABASE_URL=postgres://argus_migrator:existing@127.0.0.1:55432/argus_bootstrap_t10?search_path=public\n",
  );
  const { spawn, calls } = makeSpawn({ roleExists: true, populated: true });
  const result = runBootstrap({
    spawnSync: spawn,
    root,
    env: {
      ARGUS_DATABASE_URL: ADMIN_URL,
      ARGUS_TEST_DATABASE_URL: TEST_URL,
      ARGUS_DOCKER_CONTAINER: "argus_pg16_t10",
    },
    log: () => {},
    output: () => {},
    error: () => {},
  });

  assert.equal(result.ok, true);
  assert.equal(calls.some(call => /GRANT |CREATE ROLE |CREATE DATABASE /.test(call.options.input ?? "")), false);
  assert.deepEqual(dotnetRuns(calls).map(call => call.args.at(-1)).slice(-3), ["inspect-bootstrap-baseline", "validate-runtime-database", "seed"]);
  assert.match(
    fs.readFileSync(path.join(root, "backend", ".env"), "utf8"),
    /ARGUS_DATABASE_URL=postgres:\/\/argus_runtime:existing@/,
  );
  assert.match(
    fs.readFileSync(path.join(root, "backend", ".env.maintenance"), "utf8"),
    /ARGUS_DATABASE_URL=postgres:\/\/argus_migrator:existing@/,
  );
});

test("bootstrap leaves the local outbox off when a real Resend key is already configured", () => {
  const root = makeRoot();
  fs.writeFileSync(
    path.join(root, "backend", ".env"),
    "ARGUS_DATABASE_URL=postgres://argus_runtime:existing@127.0.0.1:55432/argus_bootstrap_t10?search_path=public\n" +
      "ARGUS_RESEND_API_KEY=re_real_key_1234567890\n",
  );
  fs.writeFileSync(
    path.join(root, "backend", ".env.maintenance"),
    "ARGUS_DATABASE_URL=postgres://argus_migrator:existing@127.0.0.1:55432/argus_bootstrap_t10?search_path=public\n",
  );
  const { spawn } = makeSpawn({ roleExists: true });
  const result = runBootstrap({
    spawnSync: spawn,
    root,
    env: {
      ARGUS_DATABASE_URL: ADMIN_URL,
      ARGUS_TEST_DATABASE_URL: TEST_URL,
      ARGUS_DOCKER_CONTAINER: "argus_pg16_t10",
    },
    log: () => {},
    output: () => {},
    error: () => {},
  });

  assert.equal(result.ok, true);
  const backendEnv = fs.readFileSync(path.join(root, "backend", ".env"), "utf8");
  assert.match(backendEnv, /ARGUS_RESEND_API_KEY=re_real_key_1234567890/);
  assert.doesNotMatch(backendEnv, /ARGUS_DEV_MAIL_OUTBOX=/);
});

test("bootstrap blocks a legacy runtime .env that still carries the test URL", () => {
  const root = makeRoot();
  fs.writeFileSync(
    path.join(root, "backend", ".env"),
    "ARGUS_TEST_DATABASE_URL=postgres://postgres@127.0.0.1:5432/argus_test\n",
  );
  const { spawn, calls } = makeSpawn({ roleExists: true });
  const result = runBootstrap({
    spawnSync: spawn,
    root,
    env: { ARGUS_DOCKER_CONTAINER: "argus_pg16_t10" },
    log: () => {},
    output: () => {},
    error: () => {},
  });

  assert.equal(result.ok, false);
  assert.match(result.message, /remove it from the runtime file/);
  assert.equal(dotnetRuns(calls).length, 0);
});

test("bootstrap blocks a privileged runtime URL instead of silently keeping it", () => {
  const root = makeRoot();
  fs.writeFileSync(
    path.join(root, "backend", ".env"),
    "ARGUS_DATABASE_URL=postgres://postgres:admin-secret@127.0.0.1:55432/argus_bootstrap_t10\n",
  );
  const { spawn, calls } = makeSpawn({ roleExists: true });
  const result = runBootstrap({
    spawnSync: spawn,
    root,
    env: {
      ARGUS_DATABASE_URL: ADMIN_URL,
      ARGUS_DOCKER_CONTAINER: "argus_pg16_t10",
    },
    log: () => {},
    output: () => {},
    error: () => {},
  });

  assert.equal(result.ok, false);
  assert.match(result.message, /not the argus_runtime login/);
  assert.equal(dotnetRuns(calls).length, 0);
});

test("bootstrap does not fall back to local psql when an explicit container is unavailable", () => {
  const root = makeRoot();
  const { spawn, calls } = makeSpawn();
  const result = runBootstrap({
    spawnSync: spawn, root,
    env: { ARGUS_DATABASE_URL: ADMIN_URL, ARGUS_DOCKER_CONTAINER: "not-running" },
    log: () => {}, output: () => {}, error: () => {},
  });
  assert.equal(result.ok, false);
  assert.match(result.message, /selected PostgreSQL container is not running/);
  assert.equal(calls.some(call => call.command === "psql" && call.args[0] !== "--version"), false);
  assert.equal(dotnetRuns(calls).length, 0);
  assert.equal(fs.existsSync(path.join(root, "backend", ".env")), false);
});

test("bootstrap refuses unsafe cluster roles before it creates a missing database", () => {
  const root = makeRoot();
  const { spawn, calls } = makeSpawn({ roleExists: true, unsafeRoles: true });
  const result = runBootstrap({
    spawnSync: spawn, root,
    env: { ARGUS_DATABASE_URL: ADMIN_URL, ARGUS_DOCKER_CONTAINER: "argus_pg16_t10",
      ARGUS_RUNTIME_PASSWORD: "fixture-runtime", ARGUS_MIGRATOR_PASSWORD: "fixture-migrator" },
    log: () => {}, output: () => {}, error: () => {},
  });
  assert.equal(result.ok, false);
  assert.match(result.message, /database roles, memberships, or privileges do not match/);
  assert.equal(calls.some(call => /CREATE DATABASE|CREATE ROLE|GRANT /.test(call.options.input ?? "")), false);
  assert.equal(fs.existsSync(path.join(root, "backend", ".env")), false);
});

for (const [name, adminUrl, runtimeDatabase, mock, skipSeed, error] of [
  ["saved URL for another database", ADMIN_URL, "wrong_database", {}, false, /different database target/],
  ["malformed database name", ADMIN_URL + "%27", "argus_bootstrap_t10", {}, false, /single lowercase database identifier/],
  ["mismatched admin transport", ADMIN_URL, "argus_bootstrap_t10", { differentCluster: true }, false, /different PostgreSQL targets/],
  ["failed database existence probe", ADMIN_URL, "argus_bootstrap_t10", { failedExistence: true }, false, /admin probe or preparation failed/],
  ["old target even when skipSeed is set", ADMIN_URL, "argus_bootstrap_t10", { refuseBaseline: true }, true, /could not be verified/],
]) {
  test(`bootstrap refuses ${name} before any SQL or file mutation`, () => {
    const root = makeRoot();
    const files = new Map([
      ["backend/.env", `ARGUS_DATABASE_URL=postgres://argus_runtime:kept@127.0.0.1:55432/${runtimeDatabase}\n`],
      ["backend/.env.maintenance", "ARGUS_DATABASE_URL=postgres://argus_migrator:kept@127.0.0.1:55432/argus_bootstrap_t10\n"],
      ["frontend/.env", "AUTH_SECRET=kept\n"],
    ]);
    for (const [file, contents] of files) fs.writeFileSync(path.join(root, file), contents);
    const { spawn, calls } = makeSpawn({ roleExists: true, populated: true, ...mock });
    const result = runBootstrap({
      spawnSync: spawn, root, skipSeed,
      env: { ARGUS_DATABASE_URL: adminUrl, ARGUS_DOCKER_CONTAINER: "argus_pg16_t10" },
      log: () => {}, output: () => {}, error: () => {},
    });
    assert.equal(result.ok, false);
    assert.match(result.message, error);
    assert.equal(calls.some(call => /\b(CREATE DATABASE|CREATE ROLE|ALTER ROLE|GRANT|REVOKE)\b/.test(call.options.input ?? "")), false);
    assert.equal(dotnetRuns(calls).some(call => ["migrate", "seed"].includes(call.args.at(-1))), false);
    for (const [file, contents] of files) assert.equal(fs.readFileSync(path.join(root, file), "utf8"), contents);
    assert.equal(fs.existsSync(path.join(root, "backend", ".env.bootstrap.lock")), false);
  });
}
