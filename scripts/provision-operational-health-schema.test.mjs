import assert from "node:assert/strict";
import { test } from "node:test";
import { provisionOperationalHealthSchema } from "./provision-operational-health-schema.mjs";

function ok(stdout = "") {
  return { status: 0, stdout, stderr: "" };
}

function fakeSpawn({ failure } = {}) {
  const calls = [];
  const spawn = (command, args, options = {}) => {
    calls.push({ command, args, options, sql: options.input ?? "" });
    return failure ? { status: 1, stdout: "", stderr: failure } : ok();
  };
  return { spawn, calls };
}

const root = new URL("..", import.meta.url).pathname;

test("rejects incomplete or ambiguous administrator targets before invoking psql", () => {
  const { spawn, calls } = fakeSpawn();
  const options = {
    root,
    adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
    expectedDatabase: "argus_test",
    spawnSync: spawn,
    log: () => {},
  };
  for (const override of [
    { adminUrl: "postgres://postgres@127.0.0.1:5432/" },
    { adminUrl: "postgres://postgres@127.0.0.1:5432/other" },
    { owner: "other" },
    { dockerContainer: "db", expectedClusterName: "", expectedClusterId: "" },
    { dockerContainer: "db", expectedClusterName: "test", expectedClusterId: "" },
    { dockerContainer: "--help", expectedClusterName: "test", expectedClusterId: "1" },
  ]) {
    assert.throws(() => provisionOperationalHealthSchema({ ...options, ...override }));
  }
  assert.equal(calls.length, 0);
});

test("provisions the canonical schema in one verified administrator transaction", () => {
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
  });
  assert.equal(calls.length, 1);
  const sql = calls[0].sql;
  assert.match(sql, /IF v_database <> 'argus_test'/);
  assert.match(sql, /rolcanlogin/);
  assert.match(sql, /CREATE SCHEMA "argus_operational_health" AUTHORIZATION "argus_owner"/);
  assert.doesNotMatch(sql, /GRANT|REVOKE|ALTER SCHEMA|CREATE ROLE|CREATE DATABASE/);
  const output = lines.join("\n");
  assert.match(output, /schema argus_operational_health ready on argus_test \(owner argus_owner\)/);
  assert.doesNotMatch(output, /admin-secret|postgres:\/\//);
  for (const call of calls) {
    assert.doesNotMatch(call.args.join(" "), /admin-secret/);
  }
});

test("requires the explicit expected database", () => {
  const { spawn } = fakeSpawn();

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        log: () => {},
      }),
    /ARGUS_OPERATIONAL_HEALTH_DATABASE is required/,
  );
});

test("refuses a non-canonical schema", () => {
  const { spawn } = fakeSpawn();

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        expectedDatabase: "argus_test",
        schema: "other_schema",
        log: () => {},
      }),
    /canonical argus_operational_health/,
  );
});

test("surfaces a wrong-owner or missing-role refusal without changing the target", () => {
  const { spawn, calls } = fakeSpawn({
    failure: "ERROR: operational-health schema argus_operational_health is owned by someone_else",
  });

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        expectedDatabase: "argus_test",
        log: () => {},
      }),
    /owned by someone_else/,
  );
  assert.equal(calls.length, 1);
});

test("rejects an unsafe schema identifier and a mismatched target", () => {
  const { spawn } = fakeSpawn();

  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_test",
        expectedDatabase: "argus_test",
        schema: "argus; DROP SCHEMA public",
        log: () => {},
      }),
    /must be a lowercase PostgreSQL identifier|canonical/,
  );

  const mismatch = fakeSpawn({ failure: "ERROR: target database mismatch: argus_other" });
  assert.throws(
    () =>
      provisionOperationalHealthSchema({
        spawnSync: mismatch.spawn,
        root,
        adminUrl: "postgres://postgres:secret@127.0.0.1:5432/argus_other",
        expectedDatabase: "argus_test",
        log: () => {},
      }),
    /target database mismatch/,
  );
});
