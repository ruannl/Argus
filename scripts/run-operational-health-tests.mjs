#!/usr/bin/env node
/**
 * Real-composition verification for operational-health telemetry.
 *
 * This runner owns a disposable PostgreSQL 16 container and a real serving
 * composition: ordinary roles, business schema, the explicit DBA namespace,
 * restricted maintenance installation, independently launched backend and
 * Next.js processes, and one canonical loopback origin per deployment.
 *
 * It never reads an ambient database URL, .env file or listener. Every target
 * connection is checked against the per-run cluster identity, database and
 * login/assumed role before fixture mutations.
 *
 * Evidence is written only under the run's artifact directory, with every
 * known secret redacted before persistence. Launch proofs, verifiers, seed
 * passwords, cookies and request bodies are never retained.
 */
import { spawn, spawnSync as defaultSpawnSync } from "node:child_process";
import { createHash, randomBytes, randomUUID } from "node:crypto";
import {
  copyFileSync,
  cpSync,
  existsSync,
  readlinkSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { mkdtemp } from "node:fs/promises";
import http from "node:http";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { provisionRoles } from "./provision-db-roles.mjs";
import { provisionOperationalHealthSchema } from "./provision-operational-health-schema.mjs";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const RUN_PREFIX = "argus_oh_";

const PROCESS_ENV_KEYS = [
  "PATH", "HOME", "USER", "USERPROFILE", "SystemRoot", "TMPDIR", "TEMP", "TMP",
  "LANG", "LC_ALL", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64",
  "DOTNET_CLI_HOME", "NUGET_PACKAGES", "DOTNET_NOLOGO", "DOTNET_CLI_TELEMETRY_OPTOUT",
  "DOTNET_USE_POLLING_FILE_WATCHER", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS",
  "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH",
  "PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH",
];

function select(source, keys) {
  const picked = {};
  for (const key of keys) {
    if (source[key] !== undefined) picked[key] = source[key];
  }
  return picked;
}

export function processEnvironment(source = process.env) {
  return select(source, PROCESS_ENV_KEYS);
}

export function readBrand(root = ROOT) {
  const brand = readFileSync(path.join(root, "backend", "Brand.cs"), "utf8");
  const token = brand.match(/ProductToken\s*=\s*"([^"]+)"/)?.[1];
  const slug = brand.match(/ProductSlug\s*=\s*"([^"]+)"/)?.[1];
  if (!token || !slug) throw new Error("could not read the product brand");
  return {
    token,
    slug,
    applicationSecretHeader: `X-${token}-Application-Secret`,
    sessionHeader: `X-${token}-Session`,
    frontendOriginHeader: `X-${token}-Frontend-Origin`,
    credentialHeader: `X-${token}-Operational-Health-Credential`,
    assignmentHeader: `X-${token}-Operational-Health-Assignment`,
    correlationHeader: `X-${token}-Operational-Health-Correlation`,
  };
}

export function redactUrl(value) {
  try {
    const url = new URL(value);
    if (url.password) url.password = "[redacted]";
    return url.toString();
  } catch {
    return "[redacted-url]";
  }
}

export function sanitizeOutput(value) {
  // Never attempt to enumerate all possible cookie, token or error formats.
  // Only seed completion markers are needed from raw child diagnostics.
  const text = String(value ?? "");
  const markers = ["seed: created dev@example.test", "seed: created user@example.test"]
    .filter((marker) => text.includes(marker));
  if (text.includes("PGPASSWORD=")) markers.push("PGPASSWORD=[redacted]");
  return markers.join("\n") || "[redacted]";
}

export function diagnosticLeak(output, secrets, sensitive, accountId, reviewId) {
  // The existing audit stream deliberately identifies the entity created.
  // Permit only that ID on the matching audit event, not other sentinels
  // on the same line or the ID in operational-health diagnostics.
  return output.split(/\r?\n/).some((line) => {
    if ([...secrets].some((secret) => line.includes(secret))) return true;
    return [...sensitive].some((value) => {
      if (!line.includes(value)) return false;
      if (value === accountId && /audit\[0\] audit\.finance_account_created /.test(line)) {
        return !line.endsWith(` account_id=${value}`) || line.split(value).length !== 2;
      }
      if (value === reviewId && /audit\[0\] audit\.import_review_created /.test(line)) {
        return !line.includes(` review_id=${value} rows=`) || line.split(value).length !== 2;
      }
      return true;
    });
  });
}

export function parseTargetUrl(rawUrl) {
  let url;
  try {
    url = new URL(rawUrl);
  } catch {
    throw new Error("database URL is not a valid URL");
  }
  if (url.protocol !== "postgres:" && url.protocol !== "postgresql:") {
    throw new Error("database URL must use postgres:// or postgresql://");
  }
  const target = {
    host: url.hostname,
    port: url.port || "5432",
    database: decodeURIComponent(url.pathname.replace(/^\//, "")),
    loginRole: decodeURIComponent(url.username),
    assumedRole: url.searchParams.get("role") ?? undefined,
    sslmode: url.searchParams.get("sslmode") ?? undefined,
  };
  if (!target.database || !target.loginRole) {
    throw new Error("database URL must name a database and a login role");
  }
  if ([...url.searchParams.keys()].some((key) =>
    !["role", "sslmode"].includes(key) || url.searchParams.getAll(key).length !== 1)) {
    throw new Error("unexpected database URL options");
  }
  return target;
}

export function assertTarget(target, expected) {
  for (const key of ["host", "port", "database", "loginRole", "assumedRole", "sslmode"]) {
    if (Object.hasOwn(expected, key) && target[key] !== expected[key]) {
      throw new Error(`${key} mismatch`);
    }
  }
}

export function assertClusterIdentity(actual, expected) {
  if (expected.name !== undefined && actual.name !== expected.name) {
    throw new Error("target cluster name mismatch");
  }
  if (expected.identifier !== undefined && actual.identifier !== expected.identifier) {
    throw new Error("target cluster identity mismatch");
  }
}

export function inventoryJson(instances) {
  const expected = {};
  for (const service of ["frontend", "backend"]) {
    const names = instances[service] ?? [];
    if (names.length > 0) expected[service] = [...names].sort();
  }
  return JSON.stringify(expected);
}

export function formatTimestamp(utc) {
  return utc.toISOString();
}

function hex(bytes) {
  return randomBytes(bytes).toString("hex");
}

function reference(prefix) {
  return `${prefix}-${hex(8)}`;
}

function requireBuildArtifacts(root = ROOT) {
  const assembly = path.join(root, "backend", "bin", "Release", "net10.0", "argus.Server.dll");
  const next = path.join(root, "frontend", "node_modules", "next", "dist", "bin", "next");
  const buildId = path.join(root, "frontend", ".next", "BUILD_ID");
  const missing = [assembly, next, buildId].filter((candidate) => !existsSync(candidate));
  if (missing.length > 0) {
    throw new Error(
      "serving artifacts are missing; run `dotnet build -c Release` in backend/ and `npm run build` in frontend/ first",
    );
  }
}

function assertNoEnvFiles(root, label) {
  const stack = [root];
  let visited = 0;
  while (stack.length > 0) {
    const current = stack.pop();
    visited += 1;
    if (visited > 20000) throw new Error(`${label} app root is unexpectedly large`);
    for (const entry of readdirSync(current, { withFileTypes: true })) {
      const full = path.join(current, entry.name);
      if (entry.name === ".env" || entry.name.startsWith(".env.")) {
        throw new Error(`${label} app root contains ${path.relative(root, full)}; refusing to start`);
      }
      if (entry.isDirectory() && !entry.isSymbolicLink()) stack.push(full);
    }
  }
}

/**
 * Prepares an app root with no .env files. The real launcher derives its root
 * from its own location, so the copied launcher and symlinked artifacts give
 * the serving children an isolated working directory without editing them.
 */
export function prepareAppRoots(sourceRoot, targetRoot) {
  mkdirSync(path.join(targetRoot, "scripts"), { recursive: true });
  copyFileSync(
    path.join(sourceRoot, "scripts", "run-with-operational-health-launch.mjs"),
    path.join(targetRoot, "scripts", "run-with-operational-health-launch.mjs"),
  );

  const backend = path.join(targetRoot, "backend");
  mkdirSync(backend, { recursive: true });
  symlinkSync(path.join(sourceRoot, "backend", "bin"), path.join(backend, "bin"), "dir");

  const frontend = path.join(targetRoot, "frontend");
  mkdirSync(frontend, { recursive: true });
  const skip = new Set([".env", ".next", "node_modules", "tests", ".git", "AGENTS.md"]);
  for (const entry of readdirSync(path.join(sourceRoot, "frontend"), { withFileTypes: true })) {
    if (skip.has(entry.name) || entry.name.startsWith(".env.")) continue;
    symlinkSync(
      path.join(sourceRoot, "frontend", entry.name),
      path.join(frontend, entry.name),
      entry.isDirectory() ? "dir" : "file",
    );
  }
  symlinkSync(path.join(sourceRoot, "frontend", "node_modules"), path.join(frontend, "node_modules"), "dir");
  symlinkSync(path.join(sourceRoot, "frontend", ".next"), path.join(frontend, ".next"), "dir");
  assertNoEnvFiles(targetRoot, "isolated");
  return targetRoot;
}

export function prepareDevRoot(sourceRoot, targetRoot) {
  const frontend = path.join(sourceRoot, "frontend");
  mkdirSync(targetRoot, { recursive: true });
  for (const name of [
    "package.json", "package-lock.json", "next.config.ts", "tsconfig.json",
    "next-env.d.ts", "postcss.config.mjs",
  ]) {
    const source = path.join(frontend, name);
    if (existsSync(source)) copyFileSync(source, path.join(targetRoot, name));
  }
  for (const name of ["src", "public"]) {
    const source = path.join(frontend, name);
    if (existsSync(source)) cpSync(source, path.join(targetRoot, name), { recursive: true });
  }
  // Turbopack resolves packages inside the project root and does not follow a
  // symlinked node_modules tree outside it. Copy the tree for the dev root so
  // the dev-mode privacy check runs the same build with an isolated root.
  cpSync(path.join(frontend, "node_modules"), path.join(targetRoot, "node_modules"), {
    recursive: true,
  });
  return targetRoot;
}

function dockerEnvironment() {
  return processEnvironment(process.env);
}

function dockerSync(args, options = {}) {
  const result = defaultSpawnSync("docker", args, {
    encoding: "utf8",
    env: { ...dockerEnvironment(), ...(options.env ?? {}) },
    ...options.spawn,
  });
  if (result.error && result.status === undefined) {
    return { status: 1, stdout: result.stdout ?? "", stderr: result.error.message };
  }
  return result;
}

function docker(args, options = {}) {
  return new Promise((resolve) => {
    const child = spawn("docker", args, {
      env: { ...dockerEnvironment(), ...(options.env ?? {}) },
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    const limit = options.limit ?? 16 * 1024 * 1024;
    child.stdout.setEncoding("utf8").on("data", (chunk) => {
      if (stdout.length < limit) stdout += chunk;
    });
    child.stderr.setEncoding("utf8").on("data", (chunk) => {
      if (stderr.length < limit) stderr += chunk;
    });
    child.once("error", () => resolve({ status: 1, stdout, stderr, error: true }));
    child.once("close", (status) => resolve({ status, stdout, stderr }));
  });
}

function sqlOptions(container, database, user) {
  return {
    args: [
      "exec", "-i", "-e", "PGPASSWORD", container, "psql",
      "-U", user, "-d", database, "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", "-f", "-",
    ],
  };
}

async function sql(container, database, user, password, statement) {
  return new Promise((resolve) => {
    const child = spawn("docker", sqlOptions(container, database, user).args, {
      env: { ...dockerEnvironment(), PGPASSWORD: password },
      stdio: ["pipe", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => {
      if (stdout.length < 8 * 1024 * 1024) stdout += chunk;
    });
    child.stderr.setEncoding("utf8").on("data", (chunk) => {
      if (stderr.length < 256 * 1024) stderr += chunk;
    });
    child.once("error", () => resolve({ ok: false, stdout, stderr }));
    child.once("close", (status) => resolve({
      ok: status === 0,
      stdout: stdout.trim(),
      stderr: sanitizeOutput(stderr),
    }));
    child.stdin.end(statement);
  });
}

let runSignal = null;

function sleep(milliseconds) {
  return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

async function waitUntil(description, check, timeoutMs = 30_000, intervalMs = 250, cleanup = false) {
  const deadline = Date.now() + timeoutMs;
  let lastError;
  while (Date.now() < deadline) {
    if (!cleanup && runSignal?.aborted) throw new Error("interrupted");
    try {
      const value = await check();
      if (value) return value;
    } catch (error) {
      lastError = error;
    }
    await new Promise((resolve) => setTimeout(resolve, intervalMs));
  }
  throw new Error(`timed out waiting for ${description}${lastError ? `: ${sanitizeOutput(lastError.message)}` : ""}`);
}

function freePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.unref();
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const address = server.address();
      const port = typeof address === "object" && address ? address.port : 0;
      server.close(() => resolve(port));
    });
  });
}

// Match the listening socket inode to a member of this launcher's private
// Linux process group. A successful HTTP response is not identity evidence.
function listenerSockets(port) {
  return readFileSync("/proc/net/tcp", "utf8").trim().split("\n").slice(1)
    .map((line) => line.trim().split(/\s+/))
    .filter((fields) => fields[3] === "0A" && Number.parseInt(fields[1].split(":")[1], 16) === port)
    .map((fields) => `socket:[${fields[9]}]`);
}

export function ownsListener(child, port) {
  const sockets = listenerSockets(port);
  if (!child.pid || child.exitCode !== null || child.signalCode !== null || sockets.length !== 1) return false;
  for (const pid of readdirSync("/proc").filter((name) => /^\d+$/.test(name))) {
    try {
      const stat = readFileSync(`/proc/${pid}/stat`, "utf8");
      if (Number(stat.slice(stat.lastIndexOf(")") + 2).split(" ")[2]) !== child.pid) continue;
      for (const fd of readdirSync(`/proc/${pid}/fd`)) {
        if (readlinkSync(`/proc/${pid}/fd/${fd}`) === sockets[0]) return true;
      }
    } catch {
      // A process or descriptor may have disappeared during enumeration.
    }
  }
  return false;
}

export function refusalProxy() {
  let refused = 0;
  const server = http.createServer((_, response) => response.writeHead(403).end());
  server.on("connect", (request, socket) => {
    if (request.url === "api.resend.com:443") refused++;
    socket.end("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n");
  });
  return { server, refused: () => refused };
}

function listen(server, port) {
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(port, "127.0.0.1", () => resolve());
  });
}

function closeServer(server) {
  return new Promise((resolve) => {
    server.close(() => resolve());
    server.closeAllConnections?.();
  });
}

async function httpJson(url, options = {}) {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), options.timeoutMs ?? 5000);
  try {
    const response = await fetch(url, {
      method: options.method ?? "GET",
      headers: options.headers,
      body: options.body,
      redirect: "error",
      cache: "no-store",
      signal: controller.signal,
    });
    const text = await response.text();
    let json;
    try {
      json = text.length > 0 ? JSON.parse(text) : undefined;
    } catch {
      json = undefined;
    }
    return { status: response.status, headers: response.headers, text, json };
  } finally {
    clearTimeout(timeout);
  }
}

export function startHttpRouter(canonicalPort, targets, isServing) {
  let next = 0;
  const server = http.createServer((request, response) => {
    const available = targets.filter(isServing);
    if (!available.length) {
      response.writeHead(503).end();
      return;
    }
    const target = available[next++ % available.length];
    const headers = { ...request.headers };
    for (const name of ["x-forwarded-host", "x-forwarded-proto", "forwarded", "x-real-ip"]) {
      delete headers[name];
    }
    headers.host = `127.0.0.1:${server.address().port}`;
    const upstream = http.request(
      { host: "127.0.0.1", port: target, method: request.method, path: request.url, headers, agent: false },
      (reply) => {
        response.writeHead(reply.statusCode ?? 502, reply.headers);
        reply.pipe(response);
      },
    );
    upstream.once("error", () => {
      if (!response.headersSent) response.writeHead(502);
      response.end();
    });
    request.pipe(upstream);
  });
  return listen(server, canonicalPort).then(() => server);
}

export function startHoldingProxy(targetUrl, holdPath, options = {}) {
  const target = new URL(targetUrl);
  const holdAfter = options.holdAfter ?? 0;
  let matches = 0;
  let held = false;
  const heldSignal = Promise.withResolvers();
  const releaseSignal = Promise.withResolvers();
  let releasedStatus = null;
  const server = http.createServer((request, response) => {
    if (options.observe && request.url === "/internal/operational-health/batches") {
      const chunks = [];
      request.on("data", (chunk) => chunks.push(chunk));
      request.once("end", () => options.observe(Buffer.concat(chunks).toString("utf8")));
    }
    const forward = (body) => {
      const headers = { ...request.headers, host: target.host };
      if (body) headers["content-length"] = String(body.length);
      const upstream = http.request(
        {
          host: target.hostname,
          port: target.port || "80",
          method: request.method,
          path: request.url,
          headers,
          agent: false,
        },
        (reply) => {
          if (body) releasedStatus = reply.statusCode ?? 0;
          if (response.destroyed) {
            reply.resume();
            return;
          }
          response.writeHead(reply.statusCode ?? 502, reply.headers);
          reply.pipe(response);
        },
      );
      upstream.once("error", () => {
        if (body && releasedStatus === null) releasedStatus = 0;
        if (response.destroyed) return;
        if (!response.headersSent) response.writeHead(502);
        response.end();
      });
      upstream.end(body ?? undefined);
    };

    if (held) {
      request.resume();
      response.writeHead(503).end();
      return;
    }
    if (request.url?.startsWith(holdPath) && matches++ === holdAfter) {
      held = true;
      const chunks = [];
      request.on("data", (chunk) => chunks.push(chunk));
      request.once("end", () => {
        const body = Buffer.concat(chunks);
        try {
          const value = JSON.parse(body);
          if (!/^[0-9a-f-]{36}$/.test(value.epoch) || !/^[A-Za-z0-9_-]{43}$/.test(value.proof) ||
              request.headers[options.header] !== options.credential ||
              (options.assignment && request.headers[options.assignment.header] !== options.assignment.value)) throw new Error();
          heldSignal.resolve({
            epoch: value.epoch, generation: value.generation, sequence: value.sequence,
            count: value.count, observations: value.observations?.length,
            start: Date.parse(value.start), end: Date.parse(value.end),
            verifier: createHash("sha256").update(value.proof).digest("hex"),
          });
          void releaseSignal.promise.then(() => forward(body));
        } catch {
          response.writeHead(400).end();
          heldSignal.resolve(null);
        }
      });
      return;
    }

    request.pipe(
      http.request(
        {
          host: target.hostname,
          port: target.port || "80",
          method: request.method,
          path: request.url,
          headers: { ...request.headers, host: target.host },
          agent: false,
        },
        (reply) => {
          response.writeHead(reply.statusCode ?? 502, reply.headers);
          reply.pipe(response);
        },
      ).once("error", () => {
        if (!response.headersSent) response.writeHead(502);
        response.end();
      }),
    );
  });
  return {
    server,
    held: heldSignal.promise,
    release: () => releaseSignal.resolve(),
    releasedStatus: () => releasedStatus,
    close: () => closeServer(server),
  };
}

export function disruptedInterval(snapshot, service, instance, start, end, restart = false) {
  const source = snapshot?.sources?.find((s) => s.service === service && s.instance === instance);
  if (!source || !(Date.parse(source.last_observed) > end)) return null;
  return source.intervals.find((span) => {
    const from = Date.parse(span.start);
    const to = Date.parse(span.end);
    if (!(to > from && to > start && from < end)) return false;
    return restart
      ? span.kind.endsWith("epoch_change_gap") && from <= start && to >= end
      : /^(gap|epoch_change_gap|partial)$/.test(span.kind);
  });
}

function spawnLogged(command, args, options, logStore, name) {
  const child = spawn(command, args, {
    detached: true,
    cwd: options.cwd,
    env: options.env,
    stdio: ["ignore", "pipe", "pipe"],
  });
  if (logStore.has(name)) name += `#${logStore.size}`;
  logStore.set(name, { child, stdout: "", stderr: "" });
  const entry = logStore.get(name);
  child.stdout.setEncoding("utf8").on("data", (chunk) => {
    if (entry.stdout.length < 4 * 1024 * 1024) entry.stdout += chunk;
    else entry.truncated = true;
  });
  child.stderr.setEncoding("utf8").on("data", (chunk) => {
    if (entry.stderr.length < 4 * 1024 * 1024) entry.stderr += chunk;
    else entry.truncated = true;
  });
  child.once("error", (error) => {
    entry.stderr += `${error.message}\n`;
  });
  return child;
}

async function stopChild(child, timeoutMs = 15_000) {
  if (!child || child.exitCode !== null || child.signalCode !== null) return;
  const exited = new Promise((resolve) => child.once("close", resolve));
  child.kill("SIGTERM");
  const timer = setTimeout(() => killGroup(child), timeoutMs);
  await exited;
  clearTimeout(timer);
}

function killGroup(child, signal = "SIGKILL") {
  if (!child.pid) return false;
  try {
    process.kill(-child.pid, signal);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    throw error;
  }
}

export async function finalize(operations) {
  const failed = [];
  for (const [name, action] of operations) {
    try {
      await action();
    } catch {
      failed.push(name);
    }
  }
  return failed;
}

export async function runOperationalHealthComposition(options = {}) {
  const root = options.root ?? ROOT;
  const spawnSync = options.spawnSync ?? defaultSpawnSync;
  const env = options.env ?? process.env;
  runSignal = options.signal ?? null;
  const log = options.log ?? ((message) => process.stdout.write(`${message}\n`));
  const artifacts = options.artifacts ?? path.join(
    await mkdtemp(path.join(os.tmpdir(), "argus-oh-evidence-")),
  );
  mkdirSync(artifacts, { recursive: true });
  const brand = readBrand(root);
  const runId = hex(12);
  const secrets = new Set();
  const logs = new Map();
  const processes = new Map();
  const routers = new Map();
  const report = {
    run_id: runId,
    started_at: new Date().toISOString(),
    stages: [],
    scenarios: {},
    timings: {},
    verified_connections: { postgres: 0, argus_migrator: 0, argus_runtime: 0 },
  };

  const record = (stage, detail = {}) => {
    report.stages.push({ stage, at: new Date().toISOString(), ...detail });
    log(`==> ${stage}`);
  };
  const failStage = (message) => {
    throw new Error(message);
  };
  const rememberSecret = (value) => {
    if (typeof value === "string" && value.length >= 8) secrets.add(value);
    return value;
  };
  const mail = refusalProxy();
  const ports = new Set();
  const sensitive = new Set();
  const leaks = (text) => [...secrets, ...sensitive].some((value) => text.includes(value));
  let htmlInspected = false;
  let batchLeak = false;
  const sampledPages = new Set();

  const password = rememberSecret(hex(32));
  const migratorPassword = rememberSecret(hex(32));
  const runtimePassword = rememberSecret(hex(32));
  const apiSecret = rememberSecret(hex(32));
  const authSecret = rememberSecret(hex(32));
  const seedAdminPassword = rememberSecret(`Dev-${hex(12)}!aA1`);
  const seedUserPassword = rememberSecret(`Usr-${hex(12)}!aA1`);
  const billingSecret = rememberSecret(hex(32));
  const mailKey = rememberSecret(`disposable-${hex(24)}`);
  const primaryDeployment = `oh-primary-${hex(4)}`;
  const isolatedDeployment = `oh-isolated-${hex(4)}`;
  const clockDeployment = `oh-clock-${hex(4)}`;
  const databaseNames = {
    setup: "argus_setup",
    primary: "argus_oh_primary",
    isolated: "argus_oh_isolated",
    clock: "argus_oh_clock",
  };
  const instanceNames = {
    primary: { frontend: ["frontend-1", "frontend-2"], backend: ["backend-1", "backend-2"] },
    isolated: { frontend: ["iso-frontend-1"], backend: ["iso-backend-1"] },
    clock: { frontend: ["frontend-retention", "frontend-cursor"], backend: [] },
  };
  const credentials = {
    primary: {
      "frontend-1": rememberSecret(hex(32)),
      "frontend-2": rememberSecret(hex(32)),
      "frontend-extra": rememberSecret(hex(32)),
      "frontend-delayed": rememberSecret(hex(32)),
      "frontend-rotate": rememberSecret(hex(32)),
      "frontend-restart": rememberSecret(hex(32)),
    },
    isolated: { "iso-frontend-1": rememberSecret(hex(32)) },
    clock: { "frontend-retention": rememberSecret(hex(32)) },
  };
  const credentialRegistry = {
    primary: JSON.stringify(credentials.primary),
    isolated: JSON.stringify(credentials.isolated),
    clock: JSON.stringify(credentials.clock),
  };
  const clusterName = `${RUN_PREFIX}${hex(16)}`;
  let containerId = null;
  let containerName = null;
  let setupUrl = null;
  let publishedPort = null;
  let clusterId = null;
  let isolatedRoot = null;
  let devRoot = null;

  const baseChildEnvironment = () => processEnvironment(env);
  const dotnetCommand = () => (env.DOTNET_ROOT ? path.join(env.DOTNET_ROOT, "dotnet") : "dotnet");
  const assembly = path.join(root, "backend", "bin", "Release", "net10.0", "argus.Server.dll");

  function adminUrl(database) {
    return `postgres://postgres:${password}@127.0.0.1:${publishedPort}/${database}?sslmode=disable`;
  }

  function roleUrl(database, loginRole, loginPassword, assumedRole) {
    const query = new URLSearchParams();
    if (assumedRole) query.set("role", assumedRole);
    query.set("sslmode", "disable");
    return `postgres://${loginRole}:${loginPassword}@127.0.0.1:${publishedPort}/${database}?${query.toString()}`;
  }

  // The independent reference comes from docker exec. Probe the published
  // loopback TCP port with a client in the host network, not that socket.
  function hostProbe(url, database, loginRole, assumedRole, identifier = clusterId, create) {
    const target = parseTargetUrl(url);
    assertTarget(target, { host: "127.0.0.1", port: String(publishedPort), database, loginRole, assumedRole, sslmode: "disable" });
    if (!/^\d+$/.test(identifier)) failStage("invalid reference identifier");
    const effective = assumedRole ?? loginRole;
    const input = `${assumedRole ? `SET ROLE ${assumedRole};` : ""}
      SELECT current_database() = '${database}' AND session_user = '${loginRole}'
        AND current_user = '${effective}' AND current_setting('cluster_name') = '${clusterName}'
        AND system_identifier::text = '${identifier}' AS verified FROM pg_control_system() \\gset
      \\if :verified
        ${create ? `CREATE DATABASE "${create}";` : ""}
        \\echo verified
      \\else
        \\echo mismatch
      \\endif`;
    const result = dockerSync([
      "run", "--rm", "-i", "--network", "host", "--label", `argus.oh=${runId}`,
      "-e", "PGPASSWORD", "-e", "PGSSLMODE=disable", "postgres:16", "psql",
      "-XqtA", "-v", "ON_ERROR_STOP=1", "-h", target.host, "-p", target.port,
      "-U", target.loginRole, "-d", target.database, "-f", "-",
    ], { env: { PGPASSWORD: decodeURIComponent(new URL(url).password) }, spawn: { input, timeout: 20_000 } });
    if (result.status !== 0) failStage("host TCP identity probe failed");
    if (result.stdout.trim() !== "verified") failStage("cluster identity mismatch");
    report.verified_connections[loginRole]++;
    return url;
  }

  function verifyAdminTarget(database) {
    return hostProbe(adminUrl(database), database, "postgres");
  }

  async function verifyRoleTarget(database, loginRole, loginPassword, assumedRole) {
    const role = assumedRole ?? loginRole;
    // Only the disposable database grants this inspection privilege. Remove
    // it before starting the child, including on a refused probe.
    const privilege = async (statement) => {
      const result = await sql(containerId, database, "postgres", password, statement);
      if (!result.ok) failStage("could not scope identity inspection privilege");
    };
    await privilege(`GRANT EXECUTE ON FUNCTION pg_control_system() TO ${role}`);
    try {
      return hostProbe(roleUrl(database, loginRole, loginPassword, assumedRole), database, loginRole, assumedRole);
    } finally {
      await privilege(`REVOKE EXECUTE ON FUNCTION pg_control_system() FROM ${role}`);
    }
  }

  async function maintenance(description, args, {
    database, deployment, extraEnv = {}, timeoutMs = 240_000, returnRaw = false,
  }) {
    const command = dotnetCommand();
    const childEnv = {
      ...baseChildEnvironment(),
      ...(deployment ? { ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: deployment } : {}),
      ...extraEnv,
      ARGUS_DATABASE_URL: await verifyRoleTarget(database, "argus_migrator", migratorPassword, "argus_owner"),
    };
    const started = Date.now();
    const child = spawn(command, [assembly, ...args], {
      cwd: path.join(isolatedRoot, "backend"),
      env: childEnv,
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => {
      if (stdout.length < 1024 * 1024) stdout += chunk;
    });
    child.stderr.setEncoding("utf8").on("data", (chunk) => {
      if (stderr.length < 1024 * 1024) stderr += chunk;
    });
    const timeout = setTimeout(() => {
      child.kill("SIGKILL");
    }, timeoutMs);
    const status = await new Promise((resolve) => {
      child.once("error", () => resolve(127));
      child.once("close", (code) => resolve(code));
    });
    clearTimeout(timeout);
    const safe = sanitizeOutput(stdout + stderr);
    if (status !== 0) {
      failStage(`${description} failed`);
    }
    report.timings[description] = Date.now() - started;
    return returnRaw ? stdout : safe;
  }

  async function startServing(deployment, service, instance, port, deploymentConfig, options = {}) {
    ports.add(port);
    const maintenanceUrl = options.omitMaintenance ? null :
      await verifyRoleTarget(deploymentConfig.database, "argus_migrator", migratorPassword, "argus_owner");
    const runtimeUrl = service === "backend" ?
      await verifyRoleTarget(deploymentConfig.database, "argus_runtime", runtimePassword) : null;
    const launcher = spawnLogged(
      process.execPath,
      [
        fileURLToPath(import.meta.url), "--isolated-launch", String(mail.server.address().port),
        path.join(isolatedRoot, "scripts", "run-with-operational-health-launch.mjs"),
        service,
        instance,
        String(port),
        path.join(root, "backend", "bin", "Release", "net10.0", "argus.Server.dll"),
      ],
      {
        cwd: isolatedRoot,
        env: {
          ...baseChildEnvironment(),
          ARGUS_OPERATIONAL_HEALTH_ENABLED: "true",
          ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: deployment,
          ...(options.omitMaintenance
            ? {}
            : {
              ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: maintenanceUrl,
            }),
          ...(service === "backend"
            ? {
              ARGUS_DATABASE_URL: runtimeUrl,
              ARGUS_API_SECRET: deploymentConfig.apiSecret,
              ARGUS_FRONTEND_URL: deploymentConfig.origin,
              ARGUS_RESEND_API_KEY: mailKey,
              ARGUS_RESEND_FROM: "local@example.com",
              ARGUS_BILLING_WEBHOOK_SECRET: billingSecret,
              ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS: deploymentConfig.registry,
            }
            : {
              ARGUS_BACKEND_URL: deploymentConfig.backendUrl,
              ARGUS_API_SECRET: deploymentConfig.apiSecret,
              ARGUS_FRONTEND_URL: deploymentConfig.origin,
              ARGUS_AUTH_SECRET: deploymentConfig.authSecret,
              ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN: options.collectorOrigin ?? deploymentConfig.collectorOrigin,
              ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: options.credential ?? deploymentConfig.credentials[instance],
            }),
        },
      },
      logs,
      `${deployment}/${service}/${instance}`,
    );
    const record = { child: launcher, deployment, service, instance, port, stopping: false, ready: false };
    processes.set(options.recordKey ?? `${deployment}:${service}:${instance}`, record);
    const healthPath = service === "backend" ? "/health" : "/login";
    await waitUntil(`${service} ${instance} listening`, async () => {
      if (!ownsListener(launcher, port)) return false;
      const response = await httpJson(`http://127.0.0.1:${port}${healthPath}`);
      return response.status === 200;
    }, 90_000, 400);
    record.ready = true;
    return record;
  }

  async function stopServing(key) {
    const record = processes.get(key);
    if (!record || record.stopping) return;
    record.stopping = true;
    await stopChild(record.child);
    await waitUntil(`${key} closed`, () => !listenerSockets(record.port).length && !killGroup(record.child, 0), 15_000, 250, true);
  }

  function backendHeaders(deploymentConfig, sessionToken) {
    return {
      "content-type": "application/json",
      [brand.applicationSecretHeader]: deploymentConfig.apiSecret,
      [brand.frontendOriginHeader]: deploymentConfig.origin,
      ...(sessionToken ? { [brand.sessionHeader]: sessionToken } : {}),
    };
  }

  async function login(deploymentConfig, email, passwordValue) {
    const response = await httpJson(`http://127.0.0.1:${deploymentConfig.backendPorts[0]}/v1/login`, {
      method: "POST",
      headers: backendHeaders(deploymentConfig),
      body: JSON.stringify({ email, password: passwordValue }),
    });
    if (response.status !== 200 || typeof response.json?.token !== "string") {
      throw new Error(`login failed for ${email} with status ${response.status}`);
    }
    return rememberSecret(response.json.token);
  }

  async function adminSnapshot(deploymentConfig, sessionToken, query = "") {
    return httpJson(
      `http://127.0.0.1:${deploymentConfig.backendPorts[0]}/v1/admin/operational-health${query ? `?${query}` : ""}`,
      { headers: backendHeaders(deploymentConfig, sessionToken) },
    );
  }

  async function hasSourceObservation(deploymentConfig, service, instance) {
    const row = await sql(containerId, deploymentConfig.database, "argus_migrator", migratorPassword,
      `SET ROLE argus_owner; SELECT count(*) FROM argus_operational_health.observation WHERE service = '${service}' AND instance_ref = '${instance}' AND boundary IN ('http_probe','database_probe')`);
    return Number(row.stdout) > 0;
  }

  async function ownerScalar(database, statement) {
    const row = await sql(containerId, database, "argus_migrator", migratorPassword,
      `SET ROLE argus_owner; ${statement}`);
    if (!row.ok) failStage("owner inspection failed");
    return row.stdout;
  }

  async function ownerExecute(database, statement) {
    const row = await sql(containerId, database, "argus_migrator", migratorPassword,
      `SET ROLE argus_owner; ${statement}`);
    if (!row.ok) failStage("owner command failed");
    return row.stdout;
  }

  function microTimestamp(milliseconds, micros = 0) {
    const iso = new Date(milliseconds).toISOString();
    return `${iso.slice(0, -1)}${String(micros).padStart(3, "0")}Z`;
  }

  async function setDatabaseClockExpression(database, expression) {
    await ownerExecute(database, `
      CREATE OR REPLACE FUNCTION argus_operational_health.test_utc() RETURNS timestamptz
        LANGUAGE sql AS $$ SELECT ${expression} $$;
      REVOKE ALL ON FUNCTION argus_operational_health.test_utc() FROM PUBLIC;
      DO $test$
      DECLARE definition text;
      BEGIN
        SELECT pg_get_functiondef(oid) INTO STRICT definition FROM pg_proc
         WHERE pronamespace = 'argus_operational_health'::regnamespace
           AND proname = 'oh_sample_clock';
        EXECUTE replace(definition, 'v_db := clock_timestamp();',
                        'v_db := argus_operational_health.test_utc();');
      END
      $test$;`);
  }

  async function setDatabaseUtc(database, timestamp) {
    await setDatabaseClockExpression(database, `'${timestamp}'::timestamptz`);
  }

  async function setDatabaseLive(database, offsetMilliseconds = 0) {
    await setDatabaseClockExpression(
      database,
      `clock_timestamp() + interval '${Math.trunc(offsetMilliseconds)} milliseconds'`,
    );
  }

  async function clockRead(config, token, query = "") {
    return adminSnapshot(config, token, query);
  }

  const controlToken = rememberSecret(hex(24));
  const extraServers = new Set();
  let controlServer = null;
  let controlPort = null;

  async function reserveGrant(description, deployment, instance) {
    const raw = await maintenance(`${description} ${deployment} ${instance}`,
      ["operational-health", "reserve-launch", "frontend", instance],
      { database: databaseConfigFor(deployment).database, deployment, returnRaw: true });
    let grant;
    try {
      grant = JSON.parse(raw);
    } catch {
      failStage("launch reservation did not return a grant");
    }
    if (!Number.isSafeInteger(grant.generation) || typeof grant.proof !== "string" ||
        !/^[A-Za-z0-9_-]{43}$/.test(grant.proof) || typeof grant.epoch !== "string") {
      failStage("launch reservation returned an invalid grant");
    }
    rememberSecret(grant.proof);
    return grant;
  }

  function databaseConfigFor(deployment) {
    return deployment === isolatedDeployment ? deploymentConfigs.isolated : deploymentConfigs.primary;
  }

  async function collectorPost(config, path, credential, assignment, body) {
    const response = await httpJson(`${config.collectorOrigin}/internal/operational-health/${path}`, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        [brand.credentialHeader]: credential,
        ...(assignment ? { [brand.assignmentHeader]: assignment } : {}),
      },
      body: JSON.stringify(body),
    });
    return response;
  }

  async function activateRaw(config, instance, grant) {
    const response = await collectorPost(config, "starts", config.credentials[instance],
      `${config.deployment}:${instance}`,
      { wire_version: 1, generation: grant.generation, epoch: grant.epoch, proof: grant.proof });
    return response;
  }

  async function batchRaw(config, instance, grant, sequence, observations, {
    start = new Date(Date.now() - 9_000), end = new Date(), disposition = "complete", credentials,
  } = {}) {
    return collectorPost(config, "batches", credentials ?? config.credentials[instance], undefined, {
      wire_version: 1,
      epoch: grant.epoch,
      proof: grant.proof,
      sequence,
      start: start.toISOString(),
      end: end.toISOString(),
      count: observations.length,
      disposition,
      observations,
    });
  }

  function failureObservation(observedAt, index) {
    return {
      boundary: "frontend_operation",
      operation: "page.home.data",
      outcome: "system_failure",
      status: 500,
      duration_ms: 7 + index,
      failure_category: "runtime",
      correlation_ref: null,
      observed_at: observedAt.toISOString(),
    };
  }

  function multipartBody(fields, file) {
    const boundary = `----argusoh${hex(8)}`;
    const lines = [];
    for (const [name, value] of fields) {
      lines.push(`--${boundary}`, `Content-Disposition: form-data; name="${name}"`, "", value);
    }
    lines.push(
      `--${boundary}`,
      `Content-Disposition: form-data; name="${file.name}"; filename="${file.filename}"`,
      "Content-Type: text/csv",
      "",
      file.content,
      `--${boundary}--`,
      "",
    );
    return { contentType: `multipart/form-data; boundary=${boundary}`, body: lines.join("\r\n") };
  }

  async function rawHttp({ port, path, method = "GET", headers = {}, body }) {
    return new Promise((resolve) => {
      const request = http.request(
        { host: "127.0.0.1", port, method, path, headers },
        (response) => {
          let text = "";
          response.setEncoding("utf8").on("data", (chunk) => {
            if (text.length < 64 * 1024) text += chunk;
          });
          response.once("end", () => resolve({ status: response.statusCode, headers: response.headers, text }));
        },
      );
      request.once("error", () => resolve({ status: 0, headers: {}, text: "" }));
      if (body) request.write(body);
      request.end();
    });
  }

  async function startControlServer() {
    controlPort = await freePort();
    controlServer = http.createServer(async (request, response) => {
      const send = (status, value) => {
        response.writeHead(status, { "content-type": "application/json", "cache-control": "no-store" });
        response.end(JSON.stringify(value));
      };
      if (request.headers.authorization !== `Bearer ${controlToken}`) {
        send(401, { error: "unauthorized" });
        return;
      }
      let text = "";
      request.setEncoding("utf8").on("data", (chunk) => {
        if (text.length < 64 * 1024) text += chunk;
      });
      request.once("end", async () => {
        let body = {};
        try {
          body = text.length > 0 ? JSON.parse(text) : {};
        } catch {
          send(400, { error: "invalid_request" });
          return;
        }
        try {
          if (request.method === "POST" && request.url === "/inspect-html") {
            htmlInspected = typeof body.html === "string" && body.html.includes(deploymentConfigs.primary.deployment)
              && body.html.includes("Observed operations") && !leaks(body.html);
            send(htmlInspected ? 200 : 503, { ok: htmlInspected });
            return;
          }
          if (request.method === "POST" && request.url === "/admin-role" && typeof body.enabled === "boolean") {
            await ownerExecute(deploymentConfigs.primary.database,
              `UPDATE customers SET is_admin = ${body.enabled} WHERE canonical_email = 'dev@example.test'`);
            send(200, { ok: true });
            return;
          }
          if (request.method === "GET" && request.url === "/sources") {
            const config = deploymentConfigs.primary;
            const rows = await sql(containerId, config.database, "argus_migrator", migratorPassword,
              "SET ROLE argus_owner; SELECT service, instance_ref, " +
              "coalesce(to_char(last_observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"'), ''), " +
              "coalesce(to_char(active_since AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"'), '') " +
              "FROM argus_operational_health.source_state ORDER BY service, instance_ref");
            if (!rows.ok) {
              send(503, { error: "unavailable" });
              return;
            }
            const sources = rows.stdout.split(/\r?\n/).filter(Boolean).map((line) => {
              const [service, instance, lastObserved, activeSince] = line.split("|");
              return { service, instance, last_observed: lastObserved, active_since: activeSince };
            });
            send(200, { sources });
            return;
          }
          if (request.method === "POST" && request.url === "/stop-source") {
            const config = deploymentConfigs.primary;
            const key = `${config.deployment}:${body.service}:${body.instance}`;
            if (!processes.has(key)) {
              send(404, { error: "source_not_running" });
              return;
            }
            await stopServing(key);
            send(200, { stopped: true });
            return;
          }
          if (request.method === "POST" && request.url === "/outage") {
            const statement = body.revoked
              ? "REVOKE USAGE ON SCHEMA argus_operational_health FROM argus_runtime"
              : "GRANT USAGE ON SCHEMA argus_operational_health TO argus_runtime";
            const result = await sql(containerId, deploymentConfigs.primary.database,
              "argus_migrator", migratorPassword, `SET ROLE argus_owner; ${statement}`);
            send(result.ok ? 200 : 503, { ok: result.ok });
            return;
          }
          if (request.method === "POST" && request.url === "/start-source") {
            const config = deploymentConfigs.primary;
            const key = `${config.deployment}:${body.service}:${body.instance}`;
            const existing = processes.get(key);
            if (!existing) {
              send(404, { error: "source_unknown" });
              return;
            }
            await startServing(config.deployment, body.service, body.instance, existing.port, config);
            send(200, { started: true });
            return;
          }
          send(404, { error: "not_found" });
        } catch {
          send(503, { error: "unavailable" });
        }
      });
    });
    await listen(controlServer, controlPort);
    return controlPort;
  }

  async function runPlaywright(config, inspectHtml = false) {
    const executable = path.join(root, "frontend", "node_modules", ".bin", "playwright");
    const output = path.join(isolatedRoot, "playwright");
    const playwrightArguments = ["test", "--config", "playwright.operational-health.config.ts"];
    if (inspectHtml) playwrightArguments.push("--grep", "inspect rendered admin");
    else if (env.ARGUS_OH_E2E_GREP) playwrightArguments.push("--grep", env.ARGUS_OH_E2E_GREP);
    else playwrightArguments.push("--grep-invert", "inspect rendered admin");
    const child = spawn(executable, playwrightArguments, {
      detached: true,
      cwd: path.join(root, "frontend"),
      env: {
        ...baseChildEnvironment(),
        ARGUS_OH_E2E_BASE_URL: config.origin,
        ARGUS_OH_E2E_ADMIN_EMAIL: "dev@example.test",
        ARGUS_OH_E2E_ADMIN_PASSWORD: seedAdminPassword,
        ARGUS_OH_E2E_USER_EMAIL: "user@example.test",
        ARGUS_OH_E2E_USER_PASSWORD: seedUserPassword,
        ARGUS_OH_E2E_CONTROL_URL: `http://127.0.0.1:${controlPort}`,
        ARGUS_OH_E2E_CONTROL_TOKEN: controlToken,
        ARGUS_OH_E2E_OUTPUT: output,
        ARGUS_OH_E2E_DEPLOYMENT: config.deployment,
        ARGUS_OH_FORCE_FAILURE: env.ARGUS_OH_FORCE_FAILURE === "1" ? "1" : "",
        ...(env.ARGUS_OH_E2E_GREP ? { ARGUS_OH_E2E_GREP: env.ARGUS_OH_E2E_GREP } : {}),
      },
      stdio: ["ignore", "pipe", "pipe"],
    });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => {
      if (stdout.length < 8 * 1024 * 1024) stdout += chunk;
    });
    child.stderr.setEncoding("utf8").on("data", (chunk) => {
      if (stderr.length < 8 * 1024 * 1024) stderr += chunk;
    });
    const interrupt = () => killGroup(child, "SIGTERM");
    runSignal?.addEventListener("abort", interrupt, { once: true });
    const timeout = setTimeout(() => killGroup(child), 900_000);
    const status = await new Promise((resolve) => {
      child.once("error", () => resolve(127));
      child.once("close", (code) => resolve(code));
    });
    clearTimeout(timeout);
    runSignal?.removeEventListener("abort", interrupt);
    if (killGroup(child, 0)) {
      killGroup(child);
      failStage("browser worker survived its supervisor");
    }
    if (existsSync(output) && readdirSync(output, { recursive: true }).some((file) =>
      file.endsWith("error-context.md") || /\.(zip|png|webm)$/.test(file))) failStage("unsafe browser artifact");
    if (status !== 0) {
      const lines = [...`${stdout}${stderr}`.matchAll(/operational-health\.spec\.ts:(\d+):\d+/g)];
      report.browser_failure_lines = [...new Set(lines.map((match) => Number(match[1])))];
      failStage("browser verification failed");
    }
    if (inspectHtml) {
      if (!htmlInspected) failStage("admin HTML missing");
      return;
    }
    const timing = stdout.match(/operational_health_timeline \{"visibility_ms":(\d+),"staleness_checked_before_ms":(\d+),"staleness_checked_after_ms":(\d+)\}/);
    if (!timing || env.ARGUS_OH_E2E_GREP) failStage("incomplete browser timeline");
    return { visibility_ms: Number(timing[1]), before_ms: Number(timing[2]), after_ms: Number(timing[3]) };
  }

  const deploymentConfigs = {};
  try {
    requireBuildArtifacts(root);
    isolatedRoot = await mkdtemp(path.join(os.tmpdir(), "argus-oh-app-"));
    prepareAppRoots(root, isolatedRoot);
    record("isolated app roots");
    await listen(mail.server, 0);
    extraServers.add(mail.server);

    record("disposable PostgreSQL 16 container");
    containerName = `${RUN_PREFIX}${hex(16)}`;
    const started = dockerSync([
      "run", "--detach", "--rm", "--name", containerName, "--label", `argus.oh=${runId}`, "--publish", "127.0.0.1::5432",
      "--tmpfs", "/var/lib/postgresql/data",
      "-e", "POSTGRES_USER=postgres", "-e", `POSTGRES_DB=${databaseNames.setup}`, "-e", "POSTGRES_PASSWORD",
      "postgres:16", "-c", `cluster_name=${clusterName}`,
    ], { env: { POSTGRES_PASSWORD: password }, spawn: { timeout: 120_000 } });
    const id = started.stdout?.trim();
    if (started.status !== 0 || !/^[0-9a-f]{64}$/.test(id ?? "")) {
      failStage("could not start the disposable PostgreSQL 16 container; check Docker");
    }
    containerId = id;
    const portResult = dockerSync(["port", containerId, "5432/tcp"]);
    const binding = /^127\.0\.0\.1:([1-9][0-9]{0,4})$/.exec(portResult.stdout?.trim() ?? "");
    if (portResult.status !== 0 || !binding || Number(binding[1]) > 65535) {
      failStage("the disposable cluster has no verified loopback binding");
    }
    publishedPort = Number(binding[1]);
    setupUrl = adminUrl(databaseNames.setup);
    await waitUntil("disposable PostgreSQL readiness", async () => {
      const probe = await sql(containerId, databaseNames.setup, "postgres", password,
        "SELECT current_database(), current_setting('cluster_name'), (SELECT system_identifier::text FROM pg_control_system())");
      if (!probe.ok) return false;
      const [database, name, identifier] = probe.stdout.split("|");
      if (database !== databaseNames.setup || name !== clusterName) return false;
      clusterId = identifier;
      return true;
    }, 90_000, 500);
    report.cluster = { name: clusterName, identifier: clusterId, port: publishedPort };
    const createDatabase = (url, identifier, database) =>
      hostProbe(url, databaseNames.setup, "postgres", undefined, identifier, database);
    for (const [url, identifier, reason] of [
      [adminUrl("postgres"), clusterId, "database mismatch"],
      [setupUrl, "0", "cluster identity mismatch"],
    ]) {
      let refused = false;
      try {
        createDatabase(url, identifier, "must_not_exist");
      } catch (error) {
        refused = error.message === reason;
      }
      const check = await sql(containerId, databaseNames.setup, "postgres", password,
        "SELECT count(*) FROM pg_database WHERE datname = 'must_not_exist'");
      if (!refused || !check.ok || check.stdout !== "0") failStage("wrong target reached provisioning");
    }
    record("wrong database and system identifier refused before creation", { writes: 0 });

    record("verified databases and ordinary roles");
    for (const database of [databaseNames.primary, databaseNames.isolated, databaseNames.clock]) {
      createDatabase(setupUrl, clusterId, database);
      await verifyAdminTarget(database);
    }
    for (const database of [databaseNames.primary, databaseNames.isolated, databaseNames.clock]) {
      provisionRoles({
        spawnSync,
        root,
        adminUrl: adminUrl(database),
        dockerContainer: containerId,
        migratorPassword,
        runtimePassword,
        log: () => {},
      });
      await verifyRoleTarget(database, "argus_migrator", migratorPassword, "argus_owner");
      await verifyRoleTarget(database, "argus_runtime", runtimePassword, undefined);
      const schema = await sql(containerId, database, "postgres", password,
        "GRANT USAGE, CREATE ON SCHEMA public TO argus_owner; " +
        "GRANT USAGE ON SCHEMA public TO argus_runtime; " +
        "REVOKE CREATE ON SCHEMA public FROM PUBLIC;");
      if (!schema.ok) failStage("public schema permissions failed");
    }

    record("business migrations");
    for (const database of [databaseNames.primary, databaseNames.isolated, databaseNames.clock]) {
      await maintenance(`migrate ${database}`, ["migrate"], { database });
    }
    record("seed");
    for (const database of [databaseNames.primary, databaseNames.isolated, databaseNames.clock]) {
      const seedOutput = await maintenance(`seed ${database}`, ["seed"], {
        database,
        extraEnv: {
          ARGUS_SEED_DEV_PASSWORD: seedAdminPassword,
          ARGUS_SEED_USER_PASSWORD: seedUserPassword,
        },
      });
      if (!seedOutput.includes("seed: created dev@example.test") || !seedOutput.includes("seed: created user@example.test")) {
        failStage(`seed did not create both accounts on ${database}`);
      }
    }

    record("DBA namespace and restricted telemetry installation");
    for (const [deployment, database] of [
      [primaryDeployment, databaseNames.primary],
      [isolatedDeployment, databaseNames.isolated],
      [clockDeployment, databaseNames.clock],
    ]) {
      provisionOperationalHealthSchema({
        spawnSync,
        root,
        adminUrl: adminUrl(database),
        expectedDatabase: database,
        dockerContainer: containerId,
        expectedClusterName: clusterName,
        expectedClusterId: clusterId,
        log: () => {},
      });
      await maintenance(`install ${deployment}`, ["operational-health", "install"], { database, deployment });
      const now = Date.now();
      const inventory = inventoryJson(
        instanceNames[deployment === primaryDeployment
          ? "primary"
          : deployment === isolatedDeployment ? "isolated" : "clock"],
      );
      const inventoryFrom = deployment === clockDeployment ? now - 8 * 86_400_000 : now - 120_000;
      await maintenance(`inventory ${deployment}`,
        ["operational-health", "apply-inventory", "1",
          formatTimestamp(new Date(inventoryFrom)), formatTimestamp(new Date(now + 4 * 3600_000)), inventory],
        { database, deployment });
    }

    record("canonical origins and real serving processes");
    const primaryCanonical = await freePort();
    const isolatedCanonical = await freePort();
    const primaryFrontendPorts = [await freePort(), await freePort()];
    const primaryBackendPorts = [await freePort(), await freePort()];
    const isolatedFrontendPort = await freePort();
    const isolatedBackendPort = await freePort();
    const clockBackendPort = await freePort();
    const clockOrigin = `http://127.0.0.1:${clockBackendPort}`;
    deploymentConfigs.primary = {
      deployment: primaryDeployment,
      database: databaseNames.primary,
      apiSecret,
      authSecret,
      origin: `http://127.0.0.1:${primaryCanonical}`,
      backendUrl: `http://127.0.0.1:${primaryBackendPorts[0]}`,
      backendPorts: primaryBackendPorts,
      frontendPorts: primaryFrontendPorts,
      canonicalPort: primaryCanonical,
      collectorOrigin: `http://127.0.0.1:${primaryBackendPorts[0]}`,
      registry: credentialRegistry.primary,
      credentials: credentials.primary,
      instances: instanceNames.primary,
    };
    deploymentConfigs.isolated = {
      deployment: isolatedDeployment,
      database: databaseNames.isolated,
      apiSecret: rememberSecret(hex(32)),
      authSecret: rememberSecret(hex(32)),
      origin: `http://127.0.0.1:${isolatedCanonical}`,
      backendUrl: `http://127.0.0.1:${isolatedBackendPort}`,
      backendPorts: [isolatedBackendPort],
      frontendPorts: [isolatedFrontendPort],
      canonicalPort: isolatedCanonical,
      collectorOrigin: `http://127.0.0.1:${isolatedBackendPort}`,
      registry: credentialRegistry.isolated,
      credentials: credentials.isolated,
      instances: instanceNames.isolated,
    };
    deploymentConfigs.clock = {
      deployment: clockDeployment,
      database: databaseNames.clock,
      apiSecret: rememberSecret(hex(32)),
      authSecret: rememberSecret(hex(32)),
      origin: clockOrigin,
      backendUrl: clockOrigin,
      backendPorts: [clockBackendPort],
      frontendPorts: [],
      canonicalPort: null,
      collectorOrigin: clockOrigin,
      registry: credentialRegistry.clock,
      credentials: credentials.clock,
      instances: instanceNames.clock,
    };
    // Deliberately stopped replicas must not receive browser reads. The
    // surviving replica still reports the stopped source's own sealed time.
    const isServing = (port) => [...processes.values()].some((record) =>
      record.service === "frontend" && record.port === port && record.ready && !record.stopping);
    routers.set("primary", await startHttpRouter(primaryCanonical, primaryFrontendPorts, isServing));
    routers.set("isolated", await startHttpRouter(isolatedCanonical, [isolatedFrontendPort], isServing));

    for (const [index, backendPort] of primaryBackendPorts.entries()) {
      await startServing(primaryDeployment, "backend", `backend-${index + 1}`, backendPort, deploymentConfigs.primary);
    }
    await startServing(isolatedDeployment, "backend", "iso-backend-1", isolatedBackendPort, deploymentConfigs.isolated);
    const tap = startHoldingProxy(deploymentConfigs.primary.collectorOrigin, "/never-hold", {
      observe: (body) => {
        try {
          const batch = JSON.parse(body);
          // The authorized transport proof is not an observation. Check all
          // other fields, including any unexpected additions, before disposal.
          const { proof, ...payload } = batch;
          if (leaks(JSON.stringify(payload)) || JSON.stringify(payload).includes(proof)) batchLeak = true;
          if (sensitive.size) {
            for (const sample of batch.observations) sampledPages.add(sample.operation);
          }
        } catch {
          batchLeak = true;
        }
      },
    });
    await listen(tap.server, 0);
    extraServers.add(tap.server);
    for (const [index, frontendPort] of primaryFrontendPorts.entries()) {
      await startServing(primaryDeployment, "frontend", `frontend-${index + 1}`, frontendPort, deploymentConfigs.primary,
        index === 0 ? { collectorOrigin: `http://127.0.0.1:${tap.server.address().port}` } : {});
    }
    await startServing(isolatedDeployment, "frontend", "iso-frontend-1", isolatedFrontendPort, deploymentConfigs.isolated);
    await waitUntil("all backend workers acknowledged", async () => {
      for (const config of [deploymentConfigs.primary, deploymentConfigs.isolated]) {
        for (const instance of config.instances.backend) {
          if (!(await hasSourceObservation(config, "backend", instance))) return false;
        }
      }
      return true;
    }, 120_000, 1000);
    await waitUntil("all frontend workers acknowledged", async () => {
      for (const config of [deploymentConfigs.primary, deploymentConfigs.isolated]) {
        for (const instance of config.instances.frontend) {
          if (!(await hasSourceObservation(config, "frontend", instance))) return false;
        }
      }
      return true;
    }, 120_000, 1000);

    record("canonical admin read");
    const adminToken = await login(deploymentConfigs.primary, "dev@example.test", seedAdminPassword);
    const firstSnapshot = await waitUntil("authorized admin snapshot", async () => {
      const response = await adminSnapshot(deploymentConfigs.primary, adminToken);
      return response.status === 200 ? response : false;
    }, 90_000, 1000);
    const snapshot = firstSnapshot.json;
    if (snapshot?.deployment !== primaryDeployment) failStage("admin snapshot deployment mismatch");
    const sourceKeys = new Set((snapshot?.sources ?? []).map((source) => `${source.service}:${source.instance}`));
    for (const instance of instanceNames.primary.frontend) {
      if (!sourceKeys.has(`frontend:${instance}`)) failStage(`missing frontend source ${instance}`);
    }
    for (const instance of instanceNames.primary.backend) {
      if (!sourceKeys.has(`backend:${instance}`)) failStage(`missing backend source ${instance}`);
    }
    report.scenarios.authorizedSnapshot = {
      ok: true,
      deployment: snapshot.deployment,
      membership: snapshot.membership,
      sources: [...sourceKeys].sort(),
      as_of: snapshot.as_of,
      window: snapshot.window,
      failure_count: snapshot.failures.length,
    };
    record("authorized admin metadata", report.scenarios.authorizedSnapshot);

    if (!String(firstSnapshot.headers.get("cache-control") ?? "").includes("no-store")) {
      failStage("admin snapshot did not carry a no-store cache policy");
    }
    controlPort = await startControlServer();

    record("direct authorization and origin cases");
    const primary = deploymentConfigs.primary;
    const isolated = deploymentConfigs.isolated;
    const userToken = await login(primary, "user@example.test", seedUserPassword);
    const nonAdminRead = await adminSnapshot(primary, userToken);
    if (nonAdminRead.status !== 403) failStage(`non-admin read returned ${nonAdminRead.status}`);
    const anonymousRead = await adminSnapshot(primary, undefined);
    if (anonymousRead.status !== 401) failStage(`anonymous read returned ${anonymousRead.status}`);
    const wrongSecret = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/admin/operational-health`,
      { headers: { ...backendHeaders(primary, adminToken), [brand.applicationSecretHeader]: "wrong-application-secret" } },
    );
    if (wrongSecret.status !== 401) failStage(`wrong application proof returned ${wrongSecret.status}`);
    const foreignBackendOrigin = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/admin/operational-health`,
      { headers: { ...backendHeaders(primary, adminToken), Origin: "http://foreign.invalid" } },
    );
    if (foreignBackendOrigin.status !== 403) failStage(`foreign backend origin returned ${foreignBackendOrigin.status}`);
    const loggedOut = await httpJson(`http://127.0.0.1:${primary.backendPorts[0]}/v1/logout`, {
      method: "POST",
      headers: backendHeaders(primary, adminToken),
    });
    if (loggedOut.status !== 204) failStage(`logout returned ${loggedOut.status}`);
    const revokedRead = await adminSnapshot(primary, adminToken);
    if (revokedRead.status !== 401) failStage(`revoked-session read returned ${revokedRead.status}`);

    const adminToken2 = await login(primary, "dev@example.test", seedAdminPassword);
    await sql(containerId, primary.database, "argus_migrator", migratorPassword,
      "SET ROLE argus_owner; UPDATE customers SET is_admin = false WHERE canonical_email = 'dev@example.test'");
    const roleRevokedRead = await adminSnapshot(primary, adminToken2);
    if (roleRevokedRead.status !== 403) failStage(`role-revoked read returned ${roleRevokedRead.status}`);
    await sql(containerId, primary.database, "argus_migrator", migratorPassword,
      "SET ROLE argus_owner; UPDATE customers SET is_admin = true WHERE canonical_email = 'dev@example.test'");
    const restoredRead = await adminSnapshot(primary, adminToken2);
    if (restoredRead.status !== 200) failStage(`restored admin read returned ${restoredRead.status}`);
    const crossDeployment = await httpJson(
      `${isolated.backendUrl}/v1/admin/operational-health`,
      { headers: backendHeaders(isolated, adminToken2) },
    );
    if (crossDeployment.status !== 401) failStage(`cross-deployment session returned ${crossDeployment.status}`);

    const canonicalHost = new URL(primary.origin).host;
    for (const port of primary.frontendPorts) {
      const pageReply = await rawHttp({ port, path: "/login", headers: { host: canonicalHost } });
      if (pageReply.status !== 200) failStage(`frontend replica ${port} did not serve the canonical origin`);
      const hostileHost = await rawHttp({
        port, path: "/api/auth/session", headers: { host: "hostile.invalid" },
      });
      if (hostileHost.status !== 400) failStage(`frontend replica ${port} accepted a hostile Host (${hostileHost.status})`);
    }
    const isolatedToken = await login(isolated, "dev@example.test", seedAdminPassword);
    const isolatedSnapshot = await adminSnapshot(isolated, isolatedToken);
    if (isolatedSnapshot.status !== 200 || isolatedSnapshot.json?.deployment !== isolatedDeployment) {
      failStage("isolated deployment admin snapshot was not bound to the isolated deployment");
    }
    const isolatedKeys = (isolatedSnapshot.json.sources ?? [])
      .map((source) => `${source.service}:${source.instance}`).sort();
    if (isolatedKeys.join(",") !== "backend:iso-backend-1,frontend:iso-frontend-1") {
      failStage("isolated deployment exposed unexpected sources");
    }
    const crossIsolatedToPrimary = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/admin/operational-health`,
      { headers: backendHeaders(primary, isolatedToken) },
    );
    if (crossIsolatedToPrimary.status !== 401) {
      failStage(`isolated session reached the primary deployment (${crossIsolatedToPrimary.status})`);
    }
    const primaryCredentialToIsolated = await httpJson(
      `${isolated.collectorOrigin}/internal/operational-health/starts`,
      {
        method: "POST",
        headers: {
          "content-type": "application/json",
          [brand.credentialHeader]: primary.credentials["frontend-1"],
          [brand.assignmentHeader]: `${isolatedDeployment}:iso-frontend-1`,
        },
        body: JSON.stringify({ wire_version: 1, generation: 1, epoch: "00000000-0000-4000-8000-000000000001", proof: "A".repeat(43) }),
      },
    );
    if (primaryCredentialToIsolated.status !== 401) {
      failStage(`primary credential reached the isolated collector (${primaryCredentialToIsolated.status})`);
    }

    const writeCounts = async () => {
      const row = await sql(containerId, primary.database, "argus_migrator", migratorPassword,
        "SET ROLE argus_owner; SELECT (SELECT count(*) FROM argus_operational_health.coverage_slice) || '|' || " +
        "(SELECT count(*) FROM argus_operational_health.source_state)");
      return row.stdout;
    };
    const beforeUnauthenticated = await writeCounts();
    const noCredentialStart = await httpJson(
      `${primary.collectorOrigin}/internal/operational-health/starts`,
      {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ wire_version: 1, generation: 1, epoch: "00000000-0000-4000-8000-000000000001", proof: "A".repeat(43) }),
      },
    );
    const noCredentialBatch = await httpJson(
      `${primary.collectorOrigin}/internal/operational-health/batches`,
      {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({
          wire_version: 1, epoch: "00000000-0000-4000-8000-000000000001", proof: "A".repeat(43),
          sequence: 1, start: new Date(Date.now() - 1000).toISOString(), end: new Date().toISOString(),
          count: 0, disposition: "complete", observations: [],
        }),
      },
    );
    if (noCredentialStart.status !== 401 || noCredentialBatch.status !== 401 ||
        (await writeCounts()) !== beforeUnauthenticated) {
      failStage("an unauthenticated identity submission changed telemetry state");
    }
    report.scenarios.directAuthorization = {
      ok: true,
      nonAdmin: nonAdminRead.status,
      anonymous: anonymousRead.status,
      wrongApplicationProof: wrongSecret.status,
      foreignOrigin: foreignBackendOrigin.status,
      revokedSession: revokedRead.status,
      roleRevoked: roleRevokedRead.status,
      restored: restoredRead.status,
      crossDeployment: crossDeployment.status,
      isolatedSources: isolatedKeys,
      isolatedCredentialRefusal: primaryCredentialToIsolated.status,
      unauthenticatedStart: noCredentialStart.status,
      unauthenticatedBatch: noCredentialBatch.status,
      unauthenticatedWrites: 0,
      frontendReplicas: primary.frontendPorts.length,
      hostileHost: 400,
    };
    record("direct authorization metadata", report.scenarios.directAuthorization);

    record("authenticated out-of-roster traffic");
    const extraInstance = "frontend-extra";
    const extraGrant = await reserveGrant("reserve", primaryDeployment, extraInstance);
    const extraStart = await activateRaw(primary, extraInstance, extraGrant);
    if (extraStart.status !== 200 || extraStart.json?.status !== "active") {
      failStage(`out-of-roster activation returned ${extraStart.status}/${extraStart.json?.status ?? "invalid"}`);
    }
    await new Promise((resolve) => setTimeout(resolve, 1500));
    const failureEnd = new Date();
    const failureStart = new Date(failureEnd.getTime() - 1000);
    const failureObservedAt = new Date(failureEnd.getTime() - 300);
    const failures = Array.from({ length: 26 }, (_, index) => failureObservation(failureObservedAt, index));
    const extraBatch = await batchRaw(primary, extraInstance, extraGrant, 1, failures, {
      start: failureStart, end: failureEnd,
    });
    if (extraBatch.status !== 200 || !["accepted", "duplicate"].includes(extraBatch.json?.status)) {
      failStage(`out-of-roster batch returned ${extraBatch.status}/${extraBatch.json?.status ?? "invalid"}`);
    }
    const lastObservedBeforeRegression = await ownerScalar(primary.database,
      "SELECT coalesce(to_char(last_observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"'), '') " +
      "FROM argus_operational_health.producer_clock " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-extra' ORDER BY updated_at DESC LIMIT 1");
    const regressionObservation = {
      boundary: "frontend_operation",
      operation: "page.home.data",
      outcome: "success",
      status: 200,
      duration_ms: 999,
      failure_category: null,
      correlation_ref: null,
      observed_at: failureObservedAt.toISOString(),
    };
    const regressionBatch = await batchRaw(primary, extraInstance, extraGrant, 2, [regressionObservation], {
      start: failureStart, end: failureEnd, disposition: "complete",
    });
    if (regressionBatch.status !== 200 || regressionBatch.json?.status !== "accepted") {
      failStage(`producer regression batch was not accepted as a partial receipt (${regressionBatch.status})`);
    }
    const regressionState = await ownerScalar(primary.database, `
      SELECT
        coalesce((SELECT event_count FROM argus_operational_health.coverage_slice
                   WHERE service = 'frontend' AND instance_ref = 'frontend-extra' AND sequence = 2), -1)
        || '|' || coalesce((SELECT disposition FROM argus_operational_health.coverage_slice
                   WHERE service = 'frontend' AND instance_ref = 'frontend-extra' AND sequence = 2), 'missing')
        || '|' || coalesce((SELECT interrupted::text FROM argus_operational_health.producer_clock
                   WHERE service = 'frontend' AND instance_ref = 'frontend-extra' ORDER BY updated_at DESC LIMIT 1), 'missing')
        || '|' || (SELECT count(*) FROM argus_operational_health.observation
                   WHERE service = 'frontend' AND instance_ref = 'frontend-extra' AND duration_ms = 999)
        || '|' || coalesce((SELECT to_char(last_observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"')
                   FROM argus_operational_health.producer_clock
                   WHERE service = 'frontend' AND instance_ref = 'frontend-extra' ORDER BY updated_at DESC LIMIT 1), '')`);
    const [regressionEventCount, regressionDisposition, regressionInterrupted, regressionDurations, regressionLastObserved] =
      regressionState.split("|");
    if (Number(regressionEventCount) !== 0 || regressionDisposition !== "partial" ||
        regressionInterrupted !== "true" || Number(regressionDurations) !== 0 ||
        regressionLastObserved !== lastObservedBeforeRegression) {
      failStage("producer regression did not preserve history as a partial interval");
    }
    report.scenarios.producerRegression = {
      ok: true,
      event_count: Number(regressionEventCount),
      disposition: regressionDisposition,
      interrupted: regressionInterrupted === "true",
      discarded_observations: Number(regressionDurations),
      freshness_extended: regressionLastObserved !== lastObservedBeforeRegression,
    };
    record("producer-regression metadata", report.scenarios.producerRegression);
    const extraSnapshot = await waitUntil("out-of-roster coverage", async () => {
      const response = await adminSnapshot(primary, adminToken2);
      if (response.status !== 200) return false;
      const source = response.json.sources?.find((item) => item.service === "frontend" && item.instance === extraInstance);
      return source && response.json.failures?.length > 0 ? { response, source } : false;
    }, 60_000, 1000);
    report.scenarios.outOfRoster = {
      ok: true,
      roster: extraSnapshot.source.roster,
      intervals: extraSnapshot.source.intervals.map((interval) => interval.kind),
      failures_returned: extraSnapshot.response.json.failures.length,
      has_next_cursor: typeof extraSnapshot.response.json.next_cursor === "string",
    };
    record("out-of-roster metadata", report.scenarios.outOfRoster);

    record("delayed-start replacement");
    const delayProxyPort = await freePort();
    const holding = startHoldingProxy(primary.collectorOrigin, "/internal/operational-health/starts", {
      header: brand.credentialHeader.toLowerCase(), credential: primary.credentials["frontend-delayed"],
      assignment: { header: brand.assignmentHeader.toLowerCase(), value: `${primaryDeployment}:frontend-delayed` },
    });
    await listen(holding.server, delayProxyPort);
    extraServers.add(holding.server);
    const delayedAKey = `${primaryDeployment}:frontend:frontend-delayed:a`;
    await startServing(primaryDeployment, "frontend", "frontend-delayed", await freePort(), primary, {
      collectorOrigin: `http://127.0.0.1:${delayProxyPort}`,
      recordKey: delayedAKey,
    });
    const oldStart = await Promise.race([
      holding.held,
      new Promise((_, reject) => setTimeout(() => reject(new Error("held start did not arrive")), 15_000)),
    ]);
    const heldAt = Date.now();
    if (!Number.isSafeInteger(oldStart?.generation)) failStage("invalid held start");
    await stopServing(delayedAKey);
    const expires = Number(await ownerScalar(primary.database, `
      SELECT extract(epoch FROM expires_at) * 1000 FROM argus_operational_health.launch_reservation
      WHERE service='frontend' AND instance_ref='frontend-delayed' AND consumed_at IS NULL
        AND generation=${oldStart.generation} AND epoch='${oldStart.epoch}' AND proof_hash='${oldStart.verifier}'`));
    const beforeHeldGeneration = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    await startServing(primaryDeployment, "frontend", "frontend-delayed", await freePort(), primary);
    const replacementGeneration = await waitUntil("replacement activation", async () => {
      const value = await ownerScalar(primary.database,
        "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
        "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
      return Number(value) > 0 ? value : false;
    }, 30_000, 500);
    if (Number(beforeHeldGeneration) || Number(replacementGeneration) <= oldStart.generation ||
        !(expires > Date.now())) failStage("unseen start was not superseded while valid");
    const delayedOwnership = () => ownerScalar(primary.database, `
      SELECT active_generation, active_epoch, active_since, last_issued_generation
        FROM argus_operational_health.source_state WHERE service='frontend' AND instance_ref='frontend-delayed'`);
    const activeOwner = await delayedOwnership();
    holding.release();
    const releasedStatus = await waitUntil("held start response", async () => {
      const status = holding.releasedStatus();
      return status === null ? false : status;
    }, 15_000, 200);
    const heldMilliseconds = Date.now() - heldAt;
    const afterHeldGeneration = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    if (releasedStatus !== 409 || Date.now() >= expires) {
      failStage(`held prior start was not refused by the collector (${releasedStatus})`);
    }
    if (afterHeldGeneration !== replacementGeneration || await delayedOwnership() !== activeOwner) {
      failStage("held prior start changed active ownership");
    }
    await sleep(1200);
    const delayedCountBefore = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.observation " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    await sleep(12_000);
    const delayedCountAfter = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.observation " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    const unexpectedSlices = await ownerScalar(primary.database, `
      SELECT count(*) FROM argus_operational_health.coverage_slice c
        JOIN argus_operational_health.source_state s USING(service,instance_ref)
        WHERE c.service='frontend' AND c.instance_ref='frontend-delayed'
        AND (c.epoch <> s.active_epoch OR c.event_count <> (
          SELECT count(*) FROM argus_operational_health.observation o WHERE o.slice_id=c.slice_id))`);
    if (Number(delayedCountAfter) <= Number(delayedCountBefore) || unexpectedSlices !== "0" ||
        await delayedOwnership() !== activeOwner) {
      failStage("replacement did not continue accumulating observations");
    }
    await holding.close();
    extraServers.delete(holding.server);
    report.scenarios.delayedStart = {
      ok: true,
      held_milliseconds: heldMilliseconds,
      stopped_before_release: true,
      unexpired_at_refusal: true,
      released_status: releasedStatus,
      before_generation: Number(beforeHeldGeneration),
      replacement_generation: Number(replacementGeneration),
      after_generation: Number(afterHeldGeneration),
      observations_before: Number(delayedCountBefore),
      observations_after: Number(delayedCountAfter),
    };
    record("delayed-start metadata", report.scenarios.delayedStart);

    record("held-flush restart");
    const restartInstance = "frontend-restart";
    const restartProxyPort = await freePort();
    const restartHolding = startHoldingProxy(
      primary.collectorOrigin,
      "/internal/operational-health/batches",
      { holdAfter: 1, header: brand.credentialHeader.toLowerCase(), credential: primary.credentials[restartInstance] },
    );
    await listen(restartHolding.server, restartProxyPort);
    extraServers.add(restartHolding.server);
    const restartAKey = `${primaryDeployment}:frontend:frontend-restart:a`;
    const restartA = await startServing(primaryDeployment, "frontend", restartInstance, await freePort(), primary, {
      collectorOrigin: `http://127.0.0.1:${restartProxyPort}`,
      recordKey: restartAKey,
    });
    await sleep(12_000);
    const restartCanonicalHost = new URL(primary.origin).host;
    const restartRequest = await rawHttp({ port: restartA.port, path: "/login", headers: { host: restartCanonicalHost } });
    if (restartRequest.status !== 200) failStage("held-slice login page failed");
    const abandoned = await Promise.race([
      restartHolding.held,
      new Promise((_, reject) => setTimeout(() => reject(new Error("held batch did not arrive")), 30_000)),
    ]);
    if (!(abandoned?.count > 0 && abandoned.count === abandoned.observations &&
        abandoned.end > abandoned.start && abandoned.sequence === 2)) failStage("empty or invalid held batch");
    const retainedSample = () => ownerScalar(primary.database, `
      SELECT c.slice_id, c.slice_end, string_agg(o.observation_id::text, ',' ORDER BY o.observation_id)
      FROM argus_operational_health.coverage_slice c JOIN argus_operational_health.observation o USING(slice_id)
      WHERE c.service='frontend' AND c.instance_ref='frontend-restart' AND c.epoch='${abandoned.epoch}'
        AND c.sequence=1 AND c.event_count>0 GROUP BY c.slice_id HAVING count(*)=c.event_count`);
    const retained = await retainedSample();
    if (!retained || Date.parse(retained.split("|")[1]) !== abandoned.start ||
        await ownerScalar(primary.database, `
          SELECT count(*) FROM argus_operational_health.source_state
          WHERE service='frontend' AND instance_ref='frontend-restart'
            AND active_epoch='${abandoned.epoch}' AND active_proof_hash='${abandoned.verifier}'`) !== "1") {
      failStage("missing retained slice or mismatched held-batch ownership");
    }
    const generationBeforeRestart = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    const slicesBeforeRestart = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.coverage_slice " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    await stopServing(restartAKey);
    await stopServing(`${primaryDeployment}:backend:backend-1`);
    await startServing(primaryDeployment, "backend", "backend-1", primary.backendPorts[0], primary);
    await startServing(primaryDeployment, "frontend", restartInstance, await freePort(), primary);
    const restartReplacementGeneration = await waitUntil("held-flush replacement activation", async () => {
      const value = await ownerScalar(primary.database,
        "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
        "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
      return value !== generationBeforeRestart && Number(value) > Number(generationBeforeRestart) ? value : false;
    }, 30_000, 500);
    const slicesBeforeRelease = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.coverage_slice " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    restartHolding.release();
    const restartReleasedStatus = await waitUntil("held batch response", async () => {
      const status = restartHolding.releasedStatus();
      return status === null ? false : status;
    }, 15_000, 200);
    const slicesAfterRelease = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.coverage_slice " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    const generationAfterRelease = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    if (restartReleasedStatus !== 409) {
      failStage(`held prior batch was not refused (${restartReleasedStatus})`);
    }
    if (slicesAfterRelease !== slicesBeforeRelease || generationAfterRelease !== restartReplacementGeneration) {
      failStage("held prior batch changed ownership or appended a late slice");
    }
    await sleep(13_000);
    const slicesAfterRecovery = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.coverage_slice " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    if (Number(slicesAfterRecovery) <= Number(slicesAfterRelease)) {
      failStage("replacement did not continue sealing slices");
    }
    const restartSnapshot = await adminSnapshot(primary, adminToken2, "window=1h");
    const restartSource = (restartSnapshot.json?.sources ?? []).find(
      (source) => source.service === "frontend" && source.instance === restartInstance,
    );
    const restartKinds = restartSource?.intervals.map((interval) => interval.kind) ?? [];
    if (!disruptedInterval(restartSnapshot.json, "frontend", restartInstance, abandoned.start, abandoned.end, true) ||
        await retainedSample() !== retained || await ownerScalar(primary.database, `
          SELECT count(*) FROM argus_operational_health.coverage_slice WHERE epoch='${abandoned.epoch}'`) !== "1") {
      failStage("restart failed to preserve the retained slice once and leave the held interval uncovered");
    }
    await restartHolding.close();
    extraServers.delete(restartHolding.server);
    report.scenarios.restart = {
      ok: true,
      held_status: restartReleasedStatus,
      abandoned_events: abandoned.count,
      abandoned_start_ms: abandoned.start,
      abandoned_end_ms: abandoned.end,
      before_generation: Number(generationBeforeRestart),
      replacement_generation: Number(restartReplacementGeneration),
      after_release_generation: Number(generationAfterRelease),
      slices_before: Number(slicesBeforeRestart),
      slices_before_release: Number(slicesBeforeRelease),
      slices_after_release: Number(slicesAfterRelease),
      slices_after_recovery: Number(slicesAfterRecovery),
      intervals: [...new Set(restartKinds)].sort(),
    };
    record("restart metadata", report.scenarios.restart);

    record("telemetry outage and recovery");
    const outageStarted = Date.now();
    const outageAccount = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/finance/accounts`,
      {
        method: "POST",
        headers: backendHeaders(primary, adminToken2),
        body: JSON.stringify({ display_name: "Outage import account", institution: "Test" }),
      },
    );
    if (outageAccount.status !== 201 || typeof outageAccount.json?.id !== "string") {
      failStage(`could not create the outage import account (${outageAccount.status})`);
    }
    const revoke = await sql(containerId, primary.database, "argus_migrator", migratorPassword,
      "SET ROLE argus_owner; REVOKE USAGE ON SCHEMA argus_operational_health FROM argus_runtime");
    if (!revoke.ok) failStage("could not revoke telemetry runtime usage");
    const businessDuringOutage = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/me`,
      { headers: backendHeaders(primary, adminToken2) },
    );
    if (businessDuringOutage.status !== 200) failStage("business authorization failed during the telemetry outage");
    const refusedDuringOutage = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/login`,
      {
        method: "POST",
        headers: backendHeaders(primary),
        body: JSON.stringify({ email: "outage-refused-sentinel@example.test", password: "wrong-outage-password" }),
      },
    );
    if (refusedDuringOutage.status !== 401) failStage("a refused business operation changed during the telemetry outage");
    const unavailableResponse = await adminSnapshot(primary, adminToken2);
    const unavailableMilliseconds = Date.now() - outageStarted;
    if (unavailableResponse.status !== 503) failStage(`admin read did not fail closed during outage (${unavailableResponse.status})`);
    const outageParserConfig = {
      format: "generic",
      header_line: 1,
      delimiter: ",",
      date_format: "yyyy-MM-dd",
      decimal_separator: ".",
      thousands_separator: "none",
      amount_mode: "signed",
      date_column: 0,
      description_column: 1,
      amount_column: 2,
      direction: "normal",
      stable_id_column: 3,
      source_namespace: "bank",
    };
    const outageImportOptions = JSON.stringify({
      financial_account_id: outageAccount.json.id,
      source_kind: "generic_csv",
      parser_config: outageParserConfig,
      start_date: "2025-01-01",
      end_date: "2025-01-31",
      currency: "ZAR",
      confirm_zar: true,
    });
    const outageMultipart = multipartBody(
      [["options", outageImportOptions]],
      {
        name: "file",
        filename: "outage-statement.csv",
        content: "Date,Description,Amount,ID\n2025-01-02,Outage shop,-10.00,A\n",
      },
    );
    const outagePrepare = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/finance/imports/reviews`,
      {
        method: "POST",
        headers: { ...backendHeaders(primary, adminToken2), "content-type": outageMultipart.contentType },
        body: outageMultipart.body,
        timeoutMs: 30_000,
      },
    );
    const outageSummary = outagePrepare.json?.summary;
    if (outagePrepare.status !== 201 || typeof outageSummary?.id !== "string") {
      failStage(`import preparation failed during the telemetry outage (${outagePrepare.status})`);
    }
    const outageCommitBody = JSON.stringify({
      expected_review_version: outageSummary.version,
      confirmed_summary_hash: outageSummary.summary_hash,
    });
    const outageCommit = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/finance/imports/reviews/${outageSummary.id}/commit`,
      { method: "POST", headers: backendHeaders(primary, adminToken2), body: outageCommitBody, timeoutMs: 30_000 },
    );
    if (outageCommit.status !== 201 || outageCommit.json?.replayed !== false ||
        typeof outageCommit.json?.statement?.id !== "string") {
      failStage(`import commit failed during the telemetry outage (${outageCommit.status})`);
    }
    const outageReplay = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/finance/imports/reviews/${outageSummary.id}/commit`,
      { method: "POST", headers: backendHeaders(primary, adminToken2), body: outageCommitBody, timeoutMs: 30_000 },
    );
    if (outageReplay.status !== 200 || outageReplay.json?.replayed !== true ||
        outageReplay.json?.statement?.id !== outageCommit.json.statement.id) {
      failStage(`import receipt replay failed during the telemetry outage (${outageReplay.status})`);
    }
    await sleep(22_000);
    const outageEnded = Date.now();
    const restore = await sql(containerId, primary.database, "argus_migrator", migratorPassword,
      "SET ROLE argus_owner; GRANT USAGE ON SCHEMA argus_operational_health TO argus_runtime");
    if (!restore.ok) failStage("could not restore telemetry runtime usage");
    const recovered = await waitUntil("telemetry recovery", async () => {
      const response = await adminSnapshot(primary, adminToken2);
      return response.status === 200 && disruptedInterval(response.json, "frontend", "frontend-1", outageStarted, outageEnded)
        ? response : false;
    }, 90_000, 1000);
    report.scenarios.outage = {
      ok: true,
      business_authorization: businessDuringOutage.status,
      refused_business_operation: refusedDuringOutage.status,
      unavailable_read: unavailableResponse.status,
      unavailable_after_ms: unavailableMilliseconds,
      import_prepare: outagePrepare.status,
      import_commit: outageCommit.status,
      import_replay: outageReplay.status,
      import_replayed: outageReplay.json.replayed === true,
      import_statement_preserved: outageReplay.json.statement.id === outageCommit.json.statement.id,
      recovered: recovered.status,
      recovered_sources: recovered.json.sources.length,
      affected_source: "frontend-1",
      interval: disruptedInterval(recovered.json, "frontend", "frontend-1", outageStarted, outageEnded),
    };
    record("outage metadata", report.scenarios.outage);

    record("saturated exact read");
    // Hold the relation used by the real projection, not the authorization
    // tables. Observe both read slots blocked before issuing the third call.
    const lock = sql(containerId, primary.database, "postgres", password, `
      BEGIN; SET LOCAL application_name='oh_test_lock';
      LOCK TABLE argus_operational_health.observation IN ACCESS EXCLUSIVE MODE;
      SELECT pg_sleep(3); ROLLBACK;`);
    const waiting = async (predicate) => {
      const result = await sql(containerId, primary.database, "postgres", password,
        `SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND ${predicate}`);
      return result.ok ? Number(result.stdout) : 0;
    };
    await waitUntil("projection lock", async () =>
      await waiting("application_name='oh_test_lock' AND wait_event='PgSleep'") === 1, 2000, 50);
    const occupied = Promise.allSettled([adminSnapshot(primary, adminToken2), adminSnapshot(primary, adminToken2)]);
    await waitUntil("two blocked projections", async () =>
      await waiting("application_name='operational_health_read' AND wait_event_type='Lock'") === 2, 2000, 50);
    const busy = await adminSnapshot(primary, adminToken2);
    if (busy.status !== 503 || busy.text || await waiting("application_name='operational_health_read' AND wait_event_type='Lock'") !== 2) {
      failStage("saturated read did not fail closed");
    }
    if (!(await lock).ok || (await occupied).some((read) => read.status !== "fulfilled" || read.value.status !== 200)) {
      failStage("occupied reads did not recover");
    }
    record("two occupied projections; third refused", { status: busy.status });

    record("browser composition");
    const browserOutput = await runPlaywright(primary);
    report.scenarios.browser = { ok: true, ...browserOutput };
    record("browser metadata", report.scenarios.browser);

    record("synthetic collector credential replacement");
    const rotateInstance = "frontend-rotate";
    const oldRotateCredential = primary.credentials[rotateInstance];
    const oldRotateGrant = await reserveGrant("rotate-old", primaryDeployment, rotateInstance);
    const oldRotateStart = await activateRaw(primary, rotateInstance, oldRotateGrant);
    if (oldRotateStart.status !== 200 || oldRotateStart.json?.status !== "active") {
      failStage("could not activate the pre-rotation producer");
    }
    await sleep(1500);
    const generationBeforeRotation = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-rotate'");
    const inventoryBeforeRotation = await ownerScalar(primary.database,
      "SELECT generation || '|' || expected::text FROM argus_operational_health.inventory " +
      "ORDER BY generation DESC LIMIT 1");
    const newRotateCredential = rememberSecret(hex(32));
    primary.credentials[rotateInstance] = newRotateCredential;
    primary.registry = JSON.stringify(primary.credentials);
    for (const index of [0, 1]) {
      const instance = `backend-${index + 1}`;
      await stopServing(`${primaryDeployment}:backend:${instance}`);
      await startServing(primaryDeployment, "backend", instance, primary.backendPorts[index], primary);
    }
    await waitUntil("rotated backend probes", async () => {
      for (const instance of ["backend-1", "backend-2"]) {
        if (!(await hasSourceObservation(primary, "backend", instance))) return false;
      }
      return true;
    }, 90_000, 1000);
    for (const port of primary.backendPorts) {
      const oldReply = await httpJson(
        `http://127.0.0.1:${port}/internal/operational-health/starts`,
        {
          method: "POST",
          headers: {
            "content-type": "application/json",
            [brand.credentialHeader]: oldRotateCredential,
            [brand.assignmentHeader]: `${primaryDeployment}:${rotateInstance}`,
          },
          body: JSON.stringify({
            wire_version: 1,
            generation: oldRotateGrant.generation,
            epoch: oldRotateGrant.epoch,
            proof: oldRotateGrant.proof,
          }),
        },
      );
      if (oldReply.status !== 401) {
        failStage(`old collector credential still accepted (${oldReply.status})`);
      }
    }
    const generationAfterRefusal = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-rotate'");
    if (generationAfterRefusal !== generationBeforeRotation) {
      failStage("old credential refusal changed active ownership");
    }
    const newRotateGrant = await reserveGrant("rotate-new", primaryDeployment, rotateInstance);
    const newRotateStart = await activateRaw(primary, rotateInstance, newRotateGrant);
    if (newRotateStart.status !== 200 || newRotateStart.json?.status !== "active") {
      failStage(`replacement credential was not accepted (${newRotateStart.status})`);
    }
    await sleep(1200);
    const rotateBatch = await batchRaw(primary, rotateInstance, newRotateGrant, 1, [], {
      start: new Date(Date.now() - 500), end: new Date(),
    });
    if (rotateBatch.status !== 200 || !["accepted", "duplicate"].includes(rotateBatch.json?.status)) {
      failStage("replacement credential could not append after rotation");
    }
    const peerFresh = await waitUntil("peer remains reporting", async () => {
      const value = await ownerScalar(primary.database,
        "SELECT to_char(last_observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"') " +
        "FROM argus_operational_health.source_state WHERE service = 'frontend' AND instance_ref = 'frontend-1'");
      const age = Date.now() - Date.parse(value);
      return Number.isFinite(age) && age < 90_000;
    }, 60_000, 1000);
    const inventoryAfterRotation = await ownerScalar(primary.database,
      "SELECT generation || '|' || expected::text FROM argus_operational_health.inventory " +
      "ORDER BY generation DESC LIMIT 1");
    if (inventoryAfterRotation !== inventoryBeforeRotation) {
      failStage("credential rotation changed the authoritative inventory");
    }
    const customerAfterRotation = await httpJson(
      `http://127.0.0.1:${primary.backendPorts[0]}/v1/me`,
      { headers: backendHeaders(primary, adminToken2) },
    );
    if (customerAfterRotation.status !== 200) {
      failStage("customer application authentication changed during credential rotation");
    }
    report.scenarios.rotation = {
      ok: true,
      old_credential_refused: 401,
      new_credential_accepted: newRotateStart.status,
      ownership_unchanged: true,
      peer_fresh: peerFresh,
      inventory_unchanged: true,
      customer_authentication: customerAfterRotation.status,
      overlap: "none",
    };
    record("rotation metadata", report.scenarios.rotation);

    record("privacy sentinels");
    const sentinelPrefix = `privacy-sentinel-${hex(6)}`;
    const sentinelEmail = rememberSecret(`${sentinelPrefix}@example.test`);
    const sentinelPassword = rememberSecret(`Pw-${hex(10)}!aA1`);
    const sentinelAccount = rememberSecret(`${sentinelPrefix}-account`);
    const sentinelInstitution = rememberSecret(`${sentinelPrefix}-bank`);
    const sentinelFilename = rememberSecret(`${sentinelPrefix}.pdf`);
    const sentinelQuery = rememberSecret(hex(32));
    const amount = "735921.43";
    sensitive.add(sentinelPrefix);
    sensitive.add(amount);
    const correlation = hex(16);
    const privacyHeaders = (session) => ({ ...backendHeaders(primary, session), [brand.correlationHeader]: correlation });
    const prior = await ownerScalar(primary.database, "SELECT max(observation_id) FROM argus_operational_health.observation");
    if (!/^\d+$/.test(prior)) failStage("missing privacy baseline");
    async function tokenPages(port) {
      for (const route of ["/reset", "/verify"]) {
        const redirect = await rawHttp({ port, path: `${route}?token=${sentinelQuery}` });
        const cookie = redirect.headers["set-cookie"]?.[0];
        if (redirect.status !== 307 || !cookie?.includes(sentinelQuery) || !cookie.includes("HttpOnly")) {
          failStage("token delivery route failed");
        }
        // Development returns a relative Location. Never follow a supplied
        // authority: the second request stays on this verified listener.
        const location = new URL(redirect.headers.location, `http://127.0.0.1:${port}`);
        if (location.protocol !== "http:" || !["127.0.0.1", "localhost"].includes(location.hostname) ||
            ![port, primary.canonicalPort].includes(Number(location.port)) ||
            location.pathname !== route || !location.searchParams.has("delivery") || leaks(location.href)) {
          failStage("unsafe delivery redirect");
        }
        const landing = await rawHttp({ port, path: location.pathname + location.search, headers: { cookie: cookie.split(";")[0] } });
        if (landing.status !== 200 || leaks(landing.text)) failStage("unsafe token landing");
      }
    }
    await tokenPages(primary.frontendPorts[0]);
    const primaryBackend = `http://127.0.0.1:${primary.backendPorts[0]}`;
    const privacyRegister = await httpJson(`${primaryBackend}/v1/register`, {
      method: "POST",
      headers: privacyHeaders(),
      body: JSON.stringify({ email: sentinelEmail }),
    });
    if (privacyRegister.status !== 202) failStage(`privacy registration returned ${privacyRegister.status}`);
    if (!mail.refused() || [...logs.values()].some((entry) => /mailer\.resend_rejected/.test(entry.stdout + entry.stderr))) {
      failStage("registration did not stop at the local refusal proxy");
    }
    record("mail CONNECT refused locally", { refused: mail.refused() });
    const privacyLogin = await httpJson(`${primaryBackend}/v1/login`, {
      method: "POST",
      headers: privacyHeaders(),
      body: JSON.stringify({ email: sentinelEmail, password: sentinelPassword }),
    });
    if (privacyLogin.status !== 401) failStage(`privacy refused login returned ${privacyLogin.status}`);
    const privacyAccount = await httpJson(`${primaryBackend}/v1/finance/accounts`, {
      method: "POST",
      headers: privacyHeaders(adminToken2),
      body: JSON.stringify({ display_name: sentinelAccount, institution: sentinelInstitution }),
    });
    if (privacyAccount.status !== 201 || !privacyAccount.json?.id) failStage("privacy account failed");
    sensitive.add(privacyAccount.json.id);
    const statement = multipartBody([
      ["options", JSON.stringify({ ...JSON.parse(outageImportOptions), financial_account_id: privacyAccount.json.id })],
    ], {
      name: "file", filename: `${sentinelPrefix}.csv`,
      content: `Date,Description,Amount,ID\n2025-01-02,${sentinelPrefix}-shop,-${amount},${sentinelPrefix}-id\n`,
    });
    const review = await httpJson(`${primaryBackend}/v1/finance/imports/reviews`, {
      method: "POST", headers: { ...privacyHeaders(adminToken2), "content-type": statement.contentType }, body: statement.body,
    });
    if (review.status !== 201 || !review.json?.summary?.id) failStage("privacy statement failed");
    sensitive.add(review.json.summary.id);
    await ownerExecute(primary.database, `
      CREATE FUNCTION public.fail_sample() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION '${sentinelPrefix}-exception'; END $$;
      CREATE TRIGGER fail_sample BEFORE INSERT ON public.financial_accounts
        FOR EACH ROW EXECUTE FUNCTION public.fail_sample();`);
    try {
      const failure = await httpJson(`${primaryBackend}/v1/finance/accounts`, {
        method: "POST", headers: privacyHeaders(adminToken2),
        body: JSON.stringify({ display_name: `${sentinelPrefix}-failure`, institution: sentinelInstitution }),
      });
      if (failure.status !== 500 || leaks(failure.text)) failStage("privacy exception was not safely handled");
    } finally {
      await ownerExecute(primary.database, "DROP TRIGGER fail_sample ON public.financial_accounts; DROP FUNCTION public.fail_sample()");
    }
    const privacyImport = await httpJson(`${primaryBackend}/v1/finance/imports/inspect`, {
      method: "POST",
      headers: privacyHeaders(adminToken2),
      body: JSON.stringify({ filename: sentinelFilename, content: sentinelAccount }),
    });
    if (privacyImport.status < 400 || privacyImport.status >= 500) {
      failStage(`privacy refused import returned ${privacyImport.status}`);
    }
    const privacyQuery = await adminSnapshot(primary, adminToken2, `window=1h&${sentinelQuery}=1`);
    if (privacyQuery.status !== 400 || leaks(privacyQuery.text)) {
      failStage("invalid query input was accepted or echoed");
    }
    await waitUntil("new correlated privacy samples", async () => {
      const rows = await ownerScalar(primary.database, `
        SELECT operation, status FROM argus_operational_health.observation
        WHERE observation_id > ${prior} AND correlation_ref='${correlation}' AND instance_ref='backend-1'`);
      return ["account.register|202", "account.login|401", "accounts.create|201", "accounts.create|500",
        "imports.prepare|201", `imports.inspect|${privacyImport.status}`].every((row) => rows.split("\n").includes(row)) &&
        sampledPages.has("page.reset.data") && sampledPages.has("page.verify.data");
    }, 45_000, 1000);
    const telemetryRows = await ownerScalar(primary.database, `
      SELECT row FROM (
        SELECT row_to_json(t)::text AS row FROM argus_operational_health.observation t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.coverage_slice t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.source_state t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.producer_clock t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.clock_state t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.clock_guard t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.clock_sample t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.clock_resume t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.launch_reservation t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.inventory t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.deployment t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.handoff t
        UNION ALL SELECT row_to_json(t)::text FROM argus_operational_health.schema_version t
      ) rows`);
    if (leaks(telemetryRows) || batchLeak || telemetryRows.length >= 8 * 1024 * 1024) {
      failStage("a privacy sentinel reached persisted telemetry");
    }
    const privacySnapshot = await adminSnapshot(primary, adminToken2, "window=1h");
    const privacyPayload = JSON.stringify(privacySnapshot.json);
    if (privacySnapshot.status !== 200 || leaks(privacyPayload)) {
      failStage("a privacy sentinel reached the admin payload");
    }
    await runPlaywright(primary, true);
    let privacyLogLeak = false;
    for (const entry of logs.values()) {
      if (entry.truncated || diagnosticLeak(`${entry.stdout}\n${entry.stderr}`, secrets, sensitive,
        privacyAccount.json.id, review.json.summary.id)) privacyLogLeak = true;
    }
    if (privacyLogLeak) failStage("a privacy sentinel reached process output");
    const safeObservationsPresent = privacySnapshot.json.failures.some((item) =>
      item.correlation_ref === correlation && item.operation === "accounts.create" && item.status === 500);
    if (!safeObservationsPresent) failStage("admin payload lacked the expected safe operations");
    report.scenarios.privacy = {
      ok: true,
      register: privacyRegister.status,
      refused_login: privacyLogin.status,
      finance_account: privacyAccount.status,
      refused_import: privacyImport.status,
      invalid_query: privacyQuery.status,
      telemetry_sentinel_rows: 0,
      admin_html_checked: htmlInspected,
      frontend_batches_checked: true,
      admin_payload_sentinel: false,
      process_output_sentinel: false,
      safe_observations_present: safeObservationsPresent,
    };
    record("privacy metadata", report.scenarios.privacy);

    record("dev-mode privacy output");
    devRoot = await mkdtemp(path.join(os.tmpdir(), "argus-oh-dev-"));
    const devRootPath = devRoot;
    prepareDevRoot(root, devRootPath);
    const devPort = await freePort();
    ports.add(devPort);
    const devKey = "dev/privacy";
    const devChild = spawnLogged(
      process.execPath,
      [
        path.join(root, "frontend", "node_modules", "next", "dist", "bin", "next"),
        "dev", "-H", "127.0.0.1", "-p", String(devPort),
      ],
      {
        cwd: devRootPath,
        env: {
          ...baseChildEnvironment(),
          ARGUS_FRONTEND_URL: `http://127.0.0.1:${devPort}`,
          ARGUS_BACKEND_URL: `http://127.0.0.1:${primary.backendPorts[0]}`,
          ARGUS_API_SECRET: primary.apiSecret,
          ARGUS_AUTH_SECRET: primary.authSecret,
          ARGUS_OPERATIONAL_HEALTH_ENABLED: "false",
          NEXT_TELEMETRY_DISABLED: "1",
        },
      },
      logs,
      devKey,
    );
    try {
      await waitUntil("dev-mode privacy listener", async () => {
        if (!ownsListener(devChild, devPort)) return false;
        const response = await httpJson(`http://127.0.0.1:${devPort}/login`, { timeoutMs: 10_000 });
        return response.status === 200;
      }, 120_000, 500);
      await tokenPages(devPort);
      await sleep(500);
      const devOutput = `${logs.get(devKey)?.stdout ?? ""}${logs.get(devKey)?.stderr ?? ""}`;
      if (logs.get(devKey).truncated || leaks(devOutput)) {
        failStage("dev-mode output leaked a privacy sentinel");
      }
      report.scenarios.devPrivacy = { ok: true, leaked: false };
      record("dev-mode privacy metadata", report.scenarios.devPrivacy);
    } finally {
      await stopChild(devChild);
      rmSync(devRootPath, { recursive: true, force: true });
    }

    record("clock, retention and recovery");
    const clockConfig = deploymentConfigs.clock;
    const clockReaderKey = `${clockDeployment}:backend:backend-reader`;
    await startServing(clockDeployment, "backend", "backend-reader", clockConfig.backendPorts[0], clockConfig, {
      omitMaintenance: true,
      recordKey: clockReaderKey,
    });
    const clockToken = await login(clockConfig, "dev@example.test", seedAdminPassword);
    await waitUntil("clock reader qualification", async () => {
      const response = await clockRead(clockConfig, clockToken, "window=1h");
      return response.status === 200;
    }, 30_000, 1000);
    const tMs = Math.ceil((Date.now() + 500) / 1000) * 1000;
    const boundaryMs = tMs - 7 * 86_400_000;
    await setDatabaseUtc(clockConfig.database, microTimestamp(tMs));
    const boundaryUs = microTimestamp(boundaryMs - 1, 999);
    const boundary = microTimestamp(boundaryMs);
    const atT = microTimestamp(tMs);
    const retentionSlice = randomUUID();
    const cursorSlice = randomUUID();
    await ownerExecute(clockConfig.database, `
      INSERT INTO argus_operational_health.coverage_slice
        (slice_id, service, instance_ref, epoch, sequence, slice_start, slice_end, event_count, disposition, payload_hash)
      VALUES
        ('${retentionSlice}', 'frontend', 'frontend-retention', gen_random_uuid(), 1,
         '${microTimestamp(boundaryMs - 1000)}', '${microTimestamp(tMs + 1000)}', 3, 'complete', 'retention'),
        ('${cursorSlice}', 'frontend', 'frontend-cursor', gen_random_uuid(), 1,
         '${microTimestamp(tMs - 61_000)}', '${microTimestamp(tMs - 59_000)}', 26, 'complete', 'cursor');
      INSERT INTO argus_operational_health.observation
        (slice_id, service, instance_ref, boundary, operation, outcome, duration_ms, observed_at)
      VALUES
        ('${retentionSlice}', 'frontend', 'frontend-retention', 'frontend_operation', 'page.home.data', 'success', 1, '${boundaryUs}'),
        ('${retentionSlice}', 'frontend', 'frontend-retention', 'frontend_operation', 'page.home.data', 'success', 2, '${boundary}'),
        ('${retentionSlice}', 'frontend', 'frontend-retention', 'frontend_operation', 'page.home.data', 'success', 3, '${atT}');
      INSERT INTO argus_operational_health.observation
        (slice_id, service, instance_ref, boundary, operation, outcome, status, duration_ms, failure_category, observed_at)
      SELECT '${cursorSlice}', 'frontend', 'frontend-cursor', 'frontend_operation', 'page.home.data',
             'system_failure', 500, 1, 'runtime', '${microTimestamp(tMs - 60_000)}'
        FROM generate_series(1, 26);`);
    const retentionAtT = await clockRead(clockConfig, clockToken, "window=7d");
    const retentionMetric = () => (retentionAtT.json?.metrics ?? []).find(
      (metric) => metric.service === "frontend" && metric.instance === "frontend-retention" &&
        metric.operation === "page.home.data",
    );
    if (retentionAtT.status !== 200 || retentionMetric()?.completed !== 1 || retentionMetric()?.p95_ms !== 2) {
      failStage("the seven-day boundary was not visible exactly at the window edge");
    }
    const cursorSnapshot = await clockRead(clockConfig, clockToken, "window=1h");
    const savedCursor = cursorSnapshot.json?.next_cursor;
    if (cursorSnapshot.status !== 200 || typeof savedCursor !== "string") {
      failStage("the saved-cursor fixture did not produce a cursor");
    }
    await setDatabaseUtc(clockConfig.database, microTimestamp(tMs, 1));
    const retentionNextUs = await clockRead(clockConfig, clockToken, "window=7d");
    const nextMetric = (retentionNextUs.json?.metrics ?? []).find(
      (metric) => metric.service === "frontend" && metric.instance === "frontend-retention" &&
        metric.operation === "page.home.data",
    );
    if (retentionNextUs.status !== 200 || nextMetric?.completed !== 1 || nextMetric?.p95_ms !== 3 ||
        Date.parse(nextMetric?.first_observed ?? "") !== Date.parse(atT)) {
      failStage("the boundary row did not expire one microsecond after the window edge");
    }
    const retentionRows = await ownerScalar(clockConfig.database,
      "SELECT count(*) FROM argus_operational_health.observation WHERE instance_ref = 'frontend-retention'");
    await setDatabaseUtc(clockConfig.database, microTimestamp(boundaryMs));
    const backwardFresh = await clockRead(clockConfig, clockToken, "window=7d");
    const backwardCursor = await clockRead(clockConfig, clockToken,
      `window=1h&cursor=${encodeURIComponent(savedCursor)}`);
    if (backwardFresh.status !== 503 || backwardCursor.status !== 503) {
      failStage("a backward clock step did not make fresh and saved-cursor reads unavailable");
    }
    await stopServing(clockReaderKey);
    await startServing(clockDeployment, "backend", "backend-reader", clockConfig.backendPorts[0], clockConfig, {
      omitMaintenance: true,
      recordKey: clockReaderKey,
    });
    await sleep(500);
    const restartIncident = await clockRead(clockConfig, clockToken, "window=7d");
    if (restartIncident.status !== 503) failStage("a reader restart resurrected data during a clock incident");
    let reapBlocked = false;
    try {
      await maintenance("reap during incident", ["operational-health", "reap", "1000"],
        { database: clockConfig.database, deployment: clockDeployment });
    } catch {
      reapBlocked = true;
    }
    if (!reapBlocked) failStage("reaping was not paused during a clock incident");
    const rowsDuringIncident = await ownerScalar(clockConfig.database,
      "SELECT count(*) FROM argus_operational_health.observation WHERE instance_ref = 'frontend-retention'");
    if (rowsDuringIncident !== retentionRows) failStage("a clock incident deleted retained rows");
    await setDatabaseLive(clockConfig.database);
    await maintenance("resume clock", ["operational-health", "resume-clock"],
      { database: clockConfig.database, deployment: clockDeployment });
    const recoveredClock = await waitUntil("clock recovery", async () => {
      const response = await clockRead(clockConfig, clockToken, "window=7d");
      return response.status === 200 ? response : false;
    }, 90_000, 1000);
    const recoveredMetric = (recoveredClock.json?.metrics ?? []).find(
      (metric) => metric.service === "frontend" && metric.instance === "frontend-retention" &&
        metric.operation === "page.home.data",
    );
    if (Date.parse(recoveredMetric?.first_observed ?? "") !== Date.parse(atT)) {
      failStage("recovery did not preserve the original observation time");
    }
    await maintenance("reap after recovery", ["operational-health", "reap", "1000"],
      { database: clockConfig.database, deployment: clockDeployment });
    const rowsAfterReap = await ownerScalar(clockConfig.database,
      "SELECT count(*) FROM argus_operational_health.observation WHERE instance_ref = 'frontend-retention'");
    if (Number(rowsAfterReap) !== 1) failStage("guarded reaping did not remove only expired rows");
    const fenceBeforeForward = await ownerScalar(clockConfig.database,
      "SELECT to_char(fence AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') FROM argus_operational_health.clock_state");
    await setDatabaseLive(clockConfig.database, 8 * 86_400_000);
    const forwardFresh = await clockRead(clockConfig, clockToken, "window=7d");
    if (forwardFresh.status !== 503) failStage("a forward clock step did not fail closed");
    const fenceAfterForward = await ownerScalar(clockConfig.database,
      "SELECT to_char(fence AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') FROM argus_operational_health.clock_state");
    if (fenceAfterForward !== fenceBeforeForward) failStage("a forward clock step moved the persisted fence");
    await stopServing(clockReaderKey);
    await startServing(clockDeployment, "backend", "backend-reader", clockConfig.backendPorts[0], clockConfig, {
      omitMaintenance: true,
      recordKey: clockReaderKey,
    });
    await sleep(500);
    const forwardRestart = await clockRead(clockConfig, clockToken, "window=7d");
    if (forwardRestart.status !== 503) failStage("a restart cleared the forward clock pause");
    let forwardReapBlocked = false;
    try {
      await maintenance("reap during forward incident", ["operational-health", "reap", "1000"],
        { database: clockConfig.database, deployment: clockDeployment });
    } catch {
      forwardReapBlocked = true;
    }
    if (!forwardReapBlocked) failStage("reaping was not paused during the forward clock incident");
    const forwardRowsDuringIncident = await ownerScalar(clockConfig.database,
      "SELECT count(*) FROM argus_operational_health.observation WHERE instance_ref = 'frontend-retention'");
    if (forwardRowsDuringIncident !== rowsAfterReap) {
      failStage("the forward clock incident deleted retained rows");
    }
    await setDatabaseLive(clockConfig.database);
    await maintenance("resume clock forward", ["operational-health", "resume-clock"],
      { database: clockConfig.database, deployment: clockDeployment });
    const forwardRecovered = await waitUntil("forward clock recovery", async () => {
      const response = await clockRead(clockConfig, clockToken, "window=7d");
      return response.status === 200 ? response : false;
    }, 90_000, 1000);
    if (forwardRecovered.status !== 200) failStage("forward clock recovery did not resume reads");
    const forwardMetric = (forwardRecovered.json?.metrics ?? []).find(
      (metric) => metric.service === "frontend" && metric.instance === "frontend-retention" &&
        metric.operation === "page.home.data",
    );
    if (Date.parse(forwardMetric?.first_observed ?? "") !== Date.parse(atT)) {
      failStage("forward clock recovery did not preserve eligible observation times");
    }
    report.scenarios.clock = {
      ok: true,
      boundary_visible_at_edge: true,
      boundary_expired_after_one_microsecond: true,
      retained_rows_during_incident: Number(rowsDuringIncident),
      rows_after_guarded_reap: Number(rowsAfterReap),
      backward_fresh: backwardFresh.status,
      backward_saved_cursor: backwardCursor.status,
      restart_incident: restartIncident.status,
      forward_fresh: forwardFresh.status,
      fence_unchanged: true,
      forward_reap_blocked: forwardReapBlocked,
      forward_rows_retained: Number(forwardRowsDuringIncident),
      forward_recovered: forwardRecovered.status,
      forward_times_preserved: true,
    };
    record("clock metadata", report.scenarios.clock);

    record("database disconnect and recovery");
    const preservedObservation = await ownerScalar(primary.database,
      "SELECT observation_id || '|' || to_char(observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') " +
      "FROM argus_operational_health.observation ORDER BY observation_id DESC LIMIT 1");
    const disconnectStarted = Date.now();
    const paused = dockerSync(["pause", containerId], { spawn: { timeout: 30_000 } });
    if (paused.status !== 0) failStage("could not pause the disposable database");
    let businessDuringDisconnect = "error";
    try {
      const response = await httpJson(`http://127.0.0.1:${primary.backendPorts[0]}/v1/me`,
        { headers: backendHeaders(primary, adminToken2), timeoutMs: 10_000 });
      businessDuringDisconnect = response.status;
    } catch {
      businessDuringDisconnect = "timeout";
    }
    let readDuringDisconnect = "error";
    let exposedDuringDisconnect = false;
    try {
      const response = await httpJson(
        `http://127.0.0.1:${primary.backendPorts[0]}/v1/admin/operational-health`,
        { headers: backendHeaders(primary, adminToken2), timeoutMs: 10_000 },
      );
      readDuringDisconnect = response.status;
      exposedDuringDisconnect = Boolean(response.json?.metrics || response.json?.sources || response.json?.failures);
    } catch {
      readDuringDisconnect = "timeout";
    }
    await sleep(Math.max(0, disconnectStarted + 26_000 - Date.now()));
    const disconnectEnded = Date.now();
    const unpaused = dockerSync(["unpause", containerId], { spawn: { timeout: 30_000 } });
    if (unpaused.status !== 0) failStage("could not resume the disposable database");
    if (exposedDuringDisconnect || ![businessDuringDisconnect, readDuringDisconnect].every((status) => status === "timeout" || status >= 500)) {
      failStage("usable response during database disconnect");
    }
    const recoveredFromDisconnect = await waitUntil("database recovery", async () => {
      const response = await adminSnapshot(primary, adminToken2);
      return response.status === 200 && disruptedInterval(response.json, "backend", "backend-1", disconnectStarted, disconnectEnded)
        ? response : false;
    }, 90_000, 1000);
    const preservedAfter = await ownerScalar(primary.database,
      "SELECT observation_id || '|' || to_char(observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') " +
      `FROM argus_operational_health.observation WHERE observation_id = ${preservedObservation.split("|")[0]}`);
    if (preservedAfter !== preservedObservation) failStage("a database disconnect rewrote retained observation times");
    const disconnectInterval = disruptedInterval(recoveredFromDisconnect.json, "backend", "backend-1", disconnectStarted, disconnectEnded);
    report.scenarios.disconnect = {
      ok: true,
      business_during: businessDuringDisconnect,
      read_during: readDuringDisconnect,
      recovered: recoveredFromDisconnect.status,
      preserved_observation: preservedAfter === preservedObservation,
      source: "backend-1", interval: disconnectInterval,
    };
    record("disconnect metadata", report.scenarios.disconnect);
    report.ok = true;
  } catch (error) {
    const frames = (error instanceof Error ? error.stack ?? "" : "").split("\n");
    report.failure_lines = frames.filter((frame) => !frame.includes("at failStage"))
      .map((frame) => Number(frame.match(/run-operational-health-tests\.mjs:(\d+)/)?.[1]))
      .filter(Number.isSafeInteger).slice(0, 3);
  } finally {
    const operations = [];
    for (const { child } of [...logs.values()].reverse()) {
      operations.push(["worker", async () => {
        await stopChild(child);
        if (killGroup(child, 0)) killGroup(child);
        await waitUntil("worker group exit", () => !killGroup(child, 0), 5000, 100, true);
      }]);
    }
    for (const server of [...routers.values(), controlServer, ...extraServers].filter(Boolean)) {
      operations.push(["server", async () => {
        await closeServer(server);
        if (server.listening) failStage("router still listening");
      }]);
    }
    for (const port of ports) {
      operations.push(["listener", () => {
        if (listenerSockets(port).length) failStage("listener still open");
      }]);
    }
    if (containerName) {
      const remaining = () => {
        const found = dockerSync(["ps", "-aq", "--no-trunc", "--filter", `label=argus.oh=${runId}`], { spawn: { timeout: 20_000 } });
        if (found.status !== 0) failStage("cannot verify removal");
        return found.stdout.trim().split(/\s+/).filter(Boolean);
      };
      operations.push(["container", () => {
        const ids = remaining();
        if (ids.length && dockerSync(["rm", "-f", ...ids], { spawn: { timeout: 20_000 } }).status !== 0) failStage("removal failed");
      }], ["container verification", () => {
        if (remaining().length) failStage("container still present");
      }]);
    }
    for (const directory of [devRoot, isolatedRoot].filter(Boolean)) {
      operations.push(["temporary root", () => rmSync(directory, { recursive: true, force: true })]);
    }
    report.cleanup_failures = await finalize(operations);
    report.aborted = Boolean(runSignal?.aborted);
    report.finished_at = new Date().toISOString();
    report.cluster = report.cluster ?? null;
    report.ok = report.ok === true && !report.aborted && !report.cleanup_failures.length;
    const evidence = `${JSON.stringify(report, null, 2)}\n`;
    if (leaks(evidence) || readdirSync(artifacts).length) {
      failStage("unsafe evidence");
    }
    writeFileSync(path.join(artifacts, "report.json"), evidence, { flag: "wx", mode: 0o600 });
    log(`==> sanitized evidence: ${artifacts}`);
  }
  return { ok: report.ok === true, artifacts, report };
}

const invoked = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (invoked && process.argv[2] === "--isolated-launch") {
  // Use the real launcher's injected spawn seam. Only this test process
  // applies the local refusal proxy; the production launcher is unchanged.
  const [, , , port, launcher, ...args] = process.argv;
  const { supervise } = await import(pathToFileURL(launcher));
  const stop = new AbortController();
  process.once("SIGTERM", () => stop.abort());
  const proxy = `http://127.0.0.1:${port}`;
  process.exitCode = await supervise(args, process.env, stop.signal, {
    start: (command, argv, options) => spawn(command, argv, {
      ...options,
      env: { ...options.env, HTTPS_PROXY: proxy, HTTP_PROXY: proxy, ALL_PROXY: proxy,
        NO_PROXY: "127.0.0.1,localhost", NEXT_TELEMETRY_DISABLED: "1" },
    }),
  });
} else if (invoked) {
  const stop = new AbortController();
  const interrupt = () => stop.abort();
  process.once("SIGINT", interrupt);
  process.once("SIGTERM", interrupt);
  try {
    const result = await runOperationalHealthComposition({ signal: stop.signal });
    if (!result.ok) process.exitCode = 1;
  } catch (error) {
    process.stderr.write("Operational health verification failed.\n");
    process.exitCode = 1;
  } finally {
    process.removeListener("SIGINT", interrupt);
    process.removeListener("SIGTERM", interrupt);
    // The composition has closed every server, child and container before it
    // reaches here. Flush the short status line, then exit explicitly so a
    // lingering client keep-alive socket cannot hold the runner open.
    await Promise.allSettled([
      new Promise((resolve) => process.stdout.write("", resolve)),
      new Promise((resolve) => process.stderr.write("", resolve)),
    ]);
    process.exit(process.exitCode ?? 0);
  }
}
