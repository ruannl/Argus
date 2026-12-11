import assert from "node:assert/strict";
import { test } from "node:test";
import { provisionOperationalHealthSchema } from "./provision-operational-health-schema.mjs";

function ok(stdout = "") {
  return { status: 0, stdout, stderr: "" };
}

function fakeSpawn({ database = "argus_test", schemaOwner = "" } = {}) {
  const calls = [];
  const spawn = (command, args, options = {}) => {
    const sql = options.input ?? "";
    calls.push({ command, args, options, sql });
    if (sql.includes("SELECT current_database()")) {
      return ok(database);
    }
    if (sql.includes("pg_get_userbyid(n.nspowner)")) {
      return ok(schemaOwner);
    }
    return ok();
  };
  return { spawn, calls };
}

const root = new URL("..", import.meta.url).pathname;

test("creates only the empty schema owned by the existing application owner", () => {
  const { spawn, calls } = fakeSpawn();
  const lines = [];
  const result = provisionOperationalHealthSchema({
    spawnSync: spawn,
    root,
    adminUrl: "postgres://postgres:admin-secret@127.0.0.1:5432/argus_test",
    expectedDatabase: "argus_test",
    log: (line) => lines.push(line),
  });

  assert.deepEqual(result, {
    schema: "argus_operational_health",
    owner: "argus_owner",
    database: "argus_test",
    created: true,
  });
  const sql = calls.map((call) => call.sql).join("\n");
  assert.match(sql, /CREATE SCHEMA "argus_operational_health" AUTHORIZATION "argus_owner"/);
  assert.doesNotMatch(sql, /GRANT|REVOKE|ALTER SCHEMA|CREATE ROLE|CREATE DATABASE/);
  const output = lines.join("\n");
  assert.match(output, /schema argus_operational_health created on argus_test \(owner argus_owner\)/);
  assert.doesNotMatch(output, /admin-secret|postgres:\/\//);
  for (const call of calls) {
    assert.doesNotMatch(call.args.join(" "), /admin-secret/);
  }
});

test("keeps a correctly owned schema without changing it", () => {
  const { spawn, calls } = fakeSpawn({ schemaOwner: "argus_owner" });
  const result = provisionOperationalHealthSchema({
    spawnSync: spawn,
    root,
    adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
    expectedDatabase: "argus_test",
    log: () => {},
  });

  assert.equal(result.created, false);
  const sql = calls.map((call) => call.sql).join("\n");
  assert.doesNotMatch(sql, /CREATE SCHEMA|GRANT|REVOKE|ALTER SCHEMA/);
});

test("refuses a schema owned by another role rather than adopting it", () => {
  const { spawn, calls } = fakeSpawn({ schemaOwner: "someone_else" });

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        expectedDatabase: "argus_test",
        log: () => {},
      }),
    /owned by someone_else, expected argus_owner/,
  );
  assert.doesNotMatch(calls.map((call) => call.sql).join("\n"), /CREATE SCHEMA|ALTER SCHEMA/);
});

test("refuses a connection to the wrong database before any schema write", () => {
  const { spawn, calls } = fakeSpawn({ database: "argus_other" });

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_other",
        expectedDatabase: "argus_test",
        log: () => {},
      }),
    /target database mismatch/,
  );
  assert.doesNotMatch(calls.map((call) => call.sql).join("\n"), /CREATE SCHEMA/);
});

test("rejects an unsafe schema identifier", () => {
  const { spawn } = fakeSpawn();

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        schema: "argus; DROP SCHEMA public",
        log: () => {},
      }),
    /must be a lowercase identifier/,
  );
});
