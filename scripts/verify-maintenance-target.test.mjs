import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { test } from "node:test";

const script = new URL("./verify-maintenance-target.mjs", import.meta.url);

function run(env, args) {
  return spawnSync(process.execPath, [script.pathname, ...args], {
    encoding: "utf8",
    env: { ...process.env, ...env },
  });
}

const expected = [
  "--host",
  "127.0.0.1",
  "--port",
  "55433",
  "--database",
  "argus_walkthrough_t15",
  "--role",
  "argus_migrator",
];

test("accepts the explicitly confirmed maintenance target without printing its password", () => {
  const result = run(
    {
      ARGUS_DATABASE_URL:
        "postgres://argus_migrator:secret-not-for-output@127.0.0.1:55433/argus_walkthrough_t15?search_path=public",
    },
    expected,
  );

  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /database=argus_walkthrough_t15/);
  assert.doesNotMatch(result.stdout, /secret-not-for-output/);
  assert.doesNotMatch(result.stderr, /secret-not-for-output/);
});

test("fails closed without an effective URL and never falls back", () => {
  const result = run({ ARGUS_DATABASE_URL: "" }, expected);

  assert.equal(result.status, 1);
  assert.match(result.stderr, /refusing an implicit \.env fallback/);
});

test("rejects a different host, port, database or role", () => {
  for (const args of [
    ["--host", "127.0.0.1", "--port", "5432", "--database", "argus", "--role", "argus_migrator"],
    ["--host", "127.0.0.1", "--port", "55433", "--database", "argus", "--role", "argus_migrator"],
    ["--host", "127.0.0.1", "--port", "55433", "--database", "argus_walkthrough_t15", "--role", "argus_runtime"],
  ]) {
    const result = run(
      {
        ARGUS_DATABASE_URL:
          "postgres://argus_migrator:secret@127.0.0.1:55433/argus_walkthrough_t15?search_path=public",
      },
      args,
    );
    assert.equal(result.status, 1);
    assert.match(result.stderr, /mismatch/);
  }
});

test("rejects missing options and a non-postgres URL", () => {
  const missing = run(
    {
      ARGUS_DATABASE_URL:
        "postgres://argus_migrator:secret@127.0.0.1:55433/argus_walkthrough_t15",
    },
    ["--host", "127.0.0.1"],
  );
  assert.equal(missing.status, 1);
  assert.match(missing.stderr, /missing --port/);

  const wrongProtocol = run(
    {
      ARGUS_DATABASE_URL:
        "postgres://argus_migrator:secret@127.0.0.1:55433/argus_walkthrough_t15",
    },
    ["--host", "127.0.0.1", "--port", "55433", "--database", "x", "--role", "y"],
  );
  assert.equal(wrongProtocol.status, 1);
});
