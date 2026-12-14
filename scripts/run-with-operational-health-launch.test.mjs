import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { test } from "node:test";
import { childEnvironments, readGrant, supervise } from "./run-with-operational-health-launch.mjs";

const keys = {
  ARGUS_OPERATIONAL_HEALTH_ENABLED: "true",
  ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: "disposable",
  ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "maintenance-url-sentinel",
  ARGUS_DATABASE_URL: "runtime-url-sentinel",
  ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS: "registry-sentinel",
  ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: "registry-member-sentinel",
  ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "parent-stale-proof-sentinel",
  ARGUS_API_SECRET: "application-secret-sentinel",
  UNRELATED_TOKEN: "unrelated-sentinel",
};
function wireGrant(value = "A", generation = 1) {
  return { proof: value.repeat(43), epoch: "00000000-0000-4000-8000-000000000001",
    generation, expires_at: new Date(Date.now() + 60_000).toISOString() };
}

test("maintenance and the two serving environments have separate allowlists", () => {
  const backend = childEnvironments(keys, "backend", "backend-1", 4321, wireGrant());
  assert.equal(backend.maintenance.ARGUS_DATABASE_URL, keys.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL);
  assert.equal(backend.maintenance.ARGUS_API_SECRET, undefined);
  assert.equal(backend.maintenance.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, undefined);
  assert.equal(backend.maintenance.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, undefined);
  assert.equal(backend.runtime.ARGUS_DATABASE_URL, keys.ARGUS_DATABASE_URL);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, keys.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL, undefined);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, "A".repeat(43));
  assert.equal(backend.runtime.UNRELATED_TOKEN, undefined);
  const frontend = childEnvironments(keys, "frontend", "frontend-1", 4322);
  assert.equal(frontend.runtime.ARGUS_DATABASE_URL, undefined);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, undefined);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL, keys.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, "disabled");
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN, "http://127.0.0.1:4322");
  assert.throws(() => childEnvironments({ ...keys, ARGUS_DATABASE_URL: keys.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL }, "backend", "backend-1", 4321));
});

test("one reservation per actual serving spawn, with distinct grants and no grant in arguments or output", async () => {
  const calls = [];
  const output = [];
  let issue = 0;
  const start = (_command, args, options) => {
    calls.push({ args, ...options });
    if (args.includes("reserve-launch")) {
      const next = ++issue;
      return spawn(process.execPath, ["-e", `process.stdout.write(${JSON.stringify(JSON.stringify(wireGrant(next === 1 ? "A" : "B", next)))})`], options);
    }
    const expected = issue === 1 ? "A" : "B";
    return spawn(process.execPath, ["-e", `
      if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF !== "${expected.repeat(43)}" ||
          Object.values(process.env).includes("maintenance-url-sentinel")) process.exit(3);
    `], options);
  };
  const options = { present: () => true, start, warn: (value) => output.push(value) };
  assert.equal(await supervise(["backend", "backend-1", "4321"], keys, new AbortController().signal, options), 0);
  assert.equal(await supervise(["frontend", "frontend-1", "4322"], keys, new AbortController().signal, options), 0);
  assert.equal(calls.length, 4);
  assert.deepEqual(calls.filter(({ args }) => args.includes("reserve-launch")).map(({ args }) => args.slice(-2)), [
    ["backend", "backend-1"], ["frontend", "frontend-1"],
  ]);
  assert.deepEqual(output, []);
  assert.equal(calls[3].args.includes("build"), false);
  assert.equal(JSON.stringify(calls.map((call) => call.args)).includes("A".repeat(43)), false);
});

test("withheld and refused reservations start the serving child without proof or retries", async () => {
  for (const source of [keys, { ...keys, ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "" }]) {
    let reservations = 0;
    const messages = [];
    const start = (_command, args, options) => {
      if (args.includes("reserve-launch")) {
        reservations++;
        return spawn(process.execPath, ["-e", `process.stdout.write("synthetic-secret-output"); process.exitCode = 1`], options);
      }
      return spawn(process.execPath, ["-e", `if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION !== "0") process.exit(3)`], options);
    };
    const result = await supervise(["backend", "backend-1", "4321"], source, new AbortController().signal, {
      start, present: () => true, warn: (value) => messages.push(value),
    });
    assert.equal(result, 0);
    assert.equal(reservations, source === keys ? 1 : 0);
    assert.equal(messages.length, 1);
    assert.doesNotMatch(messages[0], /synthetic|sentinel/);
  }
  assert.equal(readGrant("not json"), null);
  assert.equal(readGrant(JSON.stringify(wireGrant()), Date.now() + 120_000), null);
});
