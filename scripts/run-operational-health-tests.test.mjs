import assert from "node:assert/strict";
import { lstatSync, mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import http from "node:http";
import { spawn } from "node:child_process";
import { once } from "node:events";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import {
  assertClusterIdentity,
  assertTarget,
  finalize,
  disruptedInterval,
  diagnosticLeak,
  ownsListener,
  refusalProxy,
  startFaultProxy,
  startHoldingProxy,
  startHttpRouter,
  inventoryJson,
  parseTargetUrl,
  prepareAppRoots,
  processEnvironment,
  readBrand,
  sanitizeOutput,
} from "./run-operational-health-tests.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

test("target preflight names the expected login, assumed role and database without a password", () => {
  const target = parseTargetUrl(
    "postgres://argus_migrator:secret-value@127.0.0.1:55433/argus_oh_primary?role=argus_owner&sslmode=disable",
  );
  assert.equal(target.host, "127.0.0.1");
  assert.equal(target.port, "55433");
  assert.equal(target.database, "argus_oh_primary");
  assert.equal(target.loginRole, "argus_migrator");
  assert.equal(target.assumedRole, "argus_owner");
  assert.equal(parseTargetUrl("postgres://role@localhost/wrong", { database: "expected" }).database, "wrong");
  assert.throws(() => assertTarget(target, { assumedRole: undefined }), /assumedRole mismatch/);
  assert.throws(() => parseTargetUrl("postgres://role@localhost/db?host=remote"), /options/);
  assert.doesNotMatch(JSON.stringify(target), /secret-value/);
  assert.doesNotThrow(() => assertTarget(target, {
    host: "127.0.0.1", port: "55433", database: "argus_oh_primary",
    loginRole: "argus_migrator", assumedRole: "argus_owner",
  }));
  assert.throws(
    () => assertTarget(target, { database: "argus_oh_isolated" }),
    /database mismatch/,
  );
  assert.throws(
    () => assertTarget(target, { assumedRole: "argus_runtime" }),
    /assumedRole mismatch/,
  );
  assert.throws(() => parseTargetUrl("mysql://user:pw@127.0.0.1/db"), /postgres/);
  assert.throws(() => parseTargetUrl("postgres://127.0.0.1/db"), /login role/);
  assert.doesNotThrow(() =>
    assertClusterIdentity({ name: "argus_per_run", identifier: "123" }, { name: "argus_per_run", identifier: "123" }));
  assert.throws(
    () => assertClusterIdentity({ name: "argus_per_run", identifier: "123" }, { name: "another_run" }),
    /cluster name mismatch/,
  );
  assert.throws(
    () => assertClusterIdentity({ name: "argus_per_run", identifier: "123" }, { identifier: "124" }),
    /cluster identity mismatch/,
  );
});

test("local mail sink refuses CONNECT without a tunnel or a message body", async () => {
  const proxy = refusalProxy();
  await new Promise((resolve) => proxy.server.listen(0, "127.0.0.1", resolve));
  try {
    const status = await new Promise((resolve, reject) => {
      const request = http.request({
        host: "127.0.0.1", port: proxy.server.address().port, method: "CONNECT", path: "api.resend.com:443",
      });
      request.on("connect", (response, socket) => {
        socket.destroy();
        resolve(response.statusCode);
      });
      request.on("error", reject);
      request.end();
    });
    assert.equal(status, 403);
    assert.equal(proxy.refused(), 1);
  } finally {
    proxy.server.close();
  }
});

test("cleanup aggregates failures without retaining raw exceptions or skipping removal", async () => {
  let removed = false;
  const failed = await finalize([
    ["worker", () => { throw new Error("cookie-sentinel"); }],
    ["container", async () => { removed = true; }],
    ["verification", async () => { throw new Error("body-sentinel"); }],
  ]);
  assert.equal(removed, true);
  assert.deepEqual(failed, ["worker", "verification"]);
});

test("a listener from another group cannot satisfy readiness", async () => {
  const child = spawn(process.execPath, ["-e", `
    const server = require('node:http').createServer();
    server.listen(0, '127.0.0.1', () => console.log(server.address().port));
  `], { detached: true });
  try {
    const [data] = await once(child.stdout, "data");
    const port = Number(data);
    assert.equal(ownsListener(child, port), true);
    assert.equal(ownsListener({ pid: process.pid, exitCode: null, signalCode: null }, port), false);
  } finally {
    child.kill();
    await once(child, "close");
  }
});

test("fault proxy injects malformed success and drops a request before forwarding once", async () => {
  let forwarded = 0;
  const backend = http.createServer((request, response) => {
    forwarded++;
    request.resume();
    response.writeHead(200, { "content-type": "application/json" }).end('{"ok":true}');
  });
  await new Promise((resolve) => backend.listen(0, "127.0.0.1", resolve));
  const proxy = startFaultProxy(`http://127.0.0.1:${backend.address().port}`);
  await new Promise((resolve) => proxy.server.listen(0, "127.0.0.1", resolve));
  const origin = `http://127.0.0.1:${proxy.server.address().port}`;
  try {
    proxy.arm("malformed-success", {
      method: "GET", path: "/v1/finance/salary-cycles", status: 200, body: "null", oneShot: true,
    });
    const malformed = await fetch(`${origin}/v1/finance/salary-cycles`);
    assert.equal(malformed.status, 200);
    assert.equal(await malformed.text(), "null");
    assert.equal(forwarded, 0);

    const normal = await fetch(`${origin}/v1/finance/accounts`);
    assert.equal(normal.status, 200);
    assert.equal(forwarded, 1);

    proxy.arm("drop-before-forward", { method: "GET", path: "/v1/finance/imports", oneShot: true });
    await assert.rejects(() => fetch(`${origin}/v1/finance/imports`));
    assert.equal(proxy.state.dropped, 1);
    assert.equal(forwarded, 1);
  } finally {
    await proxy.close();
    backend.close();
  }
});

test("the canonical origin removes a stopped target and restores it only after readiness", async () => {
  const replicas = [1, 2].map((number) => http.createServer((request, response) =>
    response.end(`${number} ${request.headers.host}`)));
  for (const replica of replicas) {
    await new Promise((resolve) => replica.listen(0, "127.0.0.1", resolve));
  }
  const ports = replicas.map((replica) => replica.address().port);
  const ready = new Set(ports);
  const router = await startHttpRouter(0, ports, (port) => ready.has(port));
  const host = `127.0.0.1:${router.address().port}`;
  const read = async () => (await fetch(`http://${host}/`)).text();
  try {
    assert.equal(await read(), `1 ${host}`);
    ready.delete(ports[1]);
    assert.equal(await read(), `1 ${host}`);
    assert.equal(await read(), `1 ${host}`);
    ready.add(ports[1]);
    assert.equal(await read(), `2 ${host}`);
    ready.clear();
    assert.equal((await fetch(`http://${host}/`)).status, 503);
  } finally {
    router.close();
    for (const replica of replicas) replica.close();
  }
});

test("a held authenticated request and retries never reach the collector before release", async () => {
  let calls = 0;
  const target = http.createServer((request, response) => {
    calls++;
    request.resume();
    response.writeHead(409).end();
  });
  await new Promise((resolve) => target.listen(0, "127.0.0.1", resolve));
  const proxy = startHoldingProxy(`http://127.0.0.1:${target.address().port}`, "/starts", {
    header: "x-credential", credential: "sample",
  });
  await new Promise((resolve) => proxy.server.listen(0, "127.0.0.1", resolve));
  const post = () => fetch(`http://127.0.0.1:${proxy.server.address().port}/starts`, {
    method: "POST", headers: { "x-credential": "sample" },
    body: JSON.stringify({ epoch: "a".repeat(36), proof: "a".repeat(43), generation: 1 }),
  });
  try {
    const held = post();
    assert.equal((await proxy.held).generation, 1);
    assert.equal((await post()).status, 503);
    assert.equal(calls, 0);
    proxy.release();
    assert.equal((await held).status, 409);
    assert.equal(calls, 1);
  } finally {
    await proxy.close();
    target.close();
  }
});

test("only a recovered source and a nonempty matching gap prove the disruption", () => {
  const time = (n) => new Date(n).toISOString();
  const span = { start: time(1), end: time(2), kind: "epoch_change_gap" };
  const source = { service: "frontend", instance: "a", last_observed: time(30), intervals: [span] };
  const matches = () => disruptedInterval({ sources: [source] }, "frontend", "a", 10, 20, true);
  assert.equal(matches(), undefined);
  span.start = time(10);
  span.end = time(10);
  assert.equal(matches(), undefined);
  span.end = time(20);
  assert.equal(matches(), span);
  source.instance = "b";
  assert.equal(matches(), null);
});

test("inherited application, database and auth configuration never reaches launcher children", () => {
  const inherited = processEnvironment({
    PATH: "/usr/bin",
    HOME: "/home/test",
    DOCKER_HOST: "unix:///run/docker.sock",
    ARGUS_DATABASE_URL: "postgres://runtime:secret@127.0.0.1/argus",
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "postgres://migrator:secret@127.0.0.1/argus",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "A".repeat(43),
    ARGUS_API_SECRET: "application-secret-sentinel",
    ARGUS_AUTH_SECRET: "auth-secret-sentinel",
    PGPASSWORD: "pg-sentinel",
    AUTH_SECRET: "authjs-sentinel",
    NODE_OPTIONS: "--require=sentinel",
  });
  assert.equal(inherited.PATH, "/usr/bin");
  assert.equal(inherited.HOME, "/home/test");
  assert.equal(inherited.DOCKER_HOST, "unix:///run/docker.sock");
  for (const key of [
    "ARGUS_DATABASE_URL", "ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL",
    "ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF", "ARGUS_API_SECRET", "ARGUS_AUTH_SECRET",
    "PGPASSWORD", "AUTH_SECRET", "NODE_OPTIONS",
  ]) {
    assert.equal(inherited[key], undefined, key);
  }
});

test("sanitized artifacts redact seed passwords, collector credentials, proofs and database URLs", () => {
  const output = [
    "seed: created dev@example.test password Dev-abcdef",
    "proof AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
    "X-Operational-Health-Credential: credential-sentinel-value",
    "ARGUS_DATABASE_URL=postgres://argus_runtime:pw-sentinel@127.0.0.1:5432/argus",
    "PGPASSWORD=pg-sentinel",
    "Set-Cookie: auth=unknown-cookie",
    '{"token":"unlisted-token","body":"financial-input"}',
  ].join("\n");
  const sanitized = sanitizeOutput(output);
  assert.doesNotMatch(sanitized, /Dev-abcdef|A{20,}|credential-sentinel-value|pw-sentinel|pg-sentinel|unknown-cookie|unlisted-token|financial-input/);
  assert.match(sanitized, /\[redacted\]/);
  assert.match(sanitized, /PGPASSWORD=\[redacted\]/);
});

test("only the existing matching audit fields may contain synthetic entity identifiers", () => {
  const inspect = (text) => diagnosticLeak(text, ["password-sentinel"], ["account-id", "review-id"], "account-id", "review-id");
  const account = "info: audit[0] audit.finance_account_created customer_id=c account_id=account-id";
  const review = "info: audit[0] audit.import_review_created customer_id=c review_id=review-id rows=1";
  assert.equal(inspect(`${account}\n${review}`), false);
  assert.equal(inspect(`${account}\noperational_health account_id=account-id`), true);
  assert.equal(inspect(`${review} password-sentinel`), true);
  assert.equal(inspect(`${review} account-id`), true);
});

test("the expected roster is sorted, explicit and never inferred from senders", () => {
  assert.equal(
    inventoryJson({ frontend: ["frontend-2", "frontend-1"], backend: ["backend-2", "backend-1"] }),
    '{"frontend":["frontend-1","frontend-2"],"backend":["backend-1","backend-2"]}',
  );
  assert.equal(inventoryJson({ frontend: [], backend: ["backend-1"] }), '{"backend":["backend-1"]}');
});

test("isolated app roots copy the real launcher and contain no at-rest environment file", () => {
  const source = mkdtempSync(path.join(os.tmpdir(), "argus-oh-source-"));
  const target = mkdtempSync(path.join(os.tmpdir(), "argus-oh-target-"));
  try {
    mkdirSync(path.join(source, "scripts"));
    writeFileSync(path.join(source, "scripts", "run-with-operational-health-launch.mjs"), "// launcher\n");
    mkdirSync(path.join(source, "backend", "bin"), { recursive: true });
    mkdirSync(path.join(source, "frontend", "node_modules", "next"), { recursive: true });
    mkdirSync(path.join(source, "frontend", ".next"), { recursive: true });
    writeFileSync(path.join(source, "frontend", "package.json"), "{}\n");
    writeFileSync(path.join(source, "frontend", "next.config.ts"), "export default {};\n");
    writeFileSync(path.join(source, "frontend", ".env"), "ARGUS_API_SECRET=at-rest-sentinel\n");
    writeFileSync(path.join(source, "frontend", ".env.local"), "ARGUS_AUTH_SECRET=at-rest-sentinel\n");
    prepareAppRoots(source, target);
    assert.equal(
      readFileSync(path.join(target, "scripts", "run-with-operational-health-launch.mjs"), "utf8"),
      "// launcher\n",
    );
    const walk = (directory) => readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
      const full = path.join(directory, entry.name);
      return entry.isDirectory() && !entry.isSymbolicLink() ? [full, ...walk(full)] : [full];
    });
    const entries = walk(target);
    assert.equal(entries.some((name) => path.basename(name) === ".env" || path.basename(name).startsWith(".env.")), false);
    assert.equal(
      entries
        .filter((name) => lstatSync(name).isFile())
        .some((name) => readFileSync(name, "utf8").includes("at-rest-sentinel")),
      false,
    );
  } finally {
    rmSync(source, { recursive: true, force: true });
    rmSync(target, { recursive: true, force: true });
  }
});

test("the brand header contract is read from the canonical backend source", () => {
  const brand = readBrand(root);
  assert.equal(brand.slug, "argus");
  assert.match(brand.applicationSecretHeader, /-Application-Secret$/);
  assert.match(brand.credentialHeader, /-Operational-Health-Credential$/);
  assert.match(brand.assignmentHeader, /-Operational-Health-Assignment$/);
});
