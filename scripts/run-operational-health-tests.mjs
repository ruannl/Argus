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
import { randomBytes, randomUUID } from "node:crypto";
import {
  copyFileSync,
  cpSync,
  existsSync,
  lstatSync,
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
import { fileURLToPath } from "node:url";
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

export function sanitizeOutput(value, secrets = []) {
  let text = String(value ?? "");
  for (const secret of secrets) {
    if (typeof secret === "string" && secret.length >= 8) {
      text = text.split(secret).join("[redacted]");
    }
  }
  text = text.replace(/postgres(?:ql)?:\/\/[^\s"']+/gi, (match) => redactUrl(match));
  text = text.replace(/PGPASSWORD=\S+/gi, "PGPASSWORD=[redacted]");
  text = text.replace(/(proof|credential|verifier)[=:]\s*[A-Za-z0-9_-]{32,}/gi, "$1=[redacted]");
  return text;
}

export function parseTargetUrl(rawUrl, expected = {}) {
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
  return { ...target, ...expected };
}

export function assertTarget(target, expected) {
  for (const key of ["host", "port", "database", "loginRole", "assumedRole"]) {
    if (expected[key] !== undefined && target[key] !== expected[key]) {
      throw new Error(
        `${key} mismatch for ${target.database}: expected ${JSON.stringify(expected[key])}, got ${JSON.stringify(target[key])}`,
      );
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

function sqlOptions(container, database, user, password) {
  return {
    args: [
      "exec", "-i", "-e", `PGPASSWORD=${password}`, container, "psql",
      "-U", user, "-d", database, "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", "-f", "-",
    ],
  };
}

function sqlSync(container, database, user, password, sql) {
  const { args } = sqlOptions(container, database, user, password);
  const result = defaultSpawnSync("docker", args, {
    encoding: "utf8",
    input: sql,
    env: dockerEnvironment(),
  });
  if (result.error || result.status !== 0) {
    throw new Error(sanitizeOutput(result.stderr || "database command failed", [password]));
  }
  return (result.stdout ?? "").trim();
}

async function sql(container, database, user, password, statement) {
  return new Promise((resolve) => {
    const child = spawn("docker", sqlOptions(container, database, user, password).args, {
      env: dockerEnvironment(),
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
      stderr: sanitizeOutput(stderr, [password]),
    }));
    child.stdin.end(statement);
  });
}

let runSignal = null;

function sleep(milliseconds) {
  return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

async function waitUntil(description, check, timeoutMs = 30_000, intervalMs = 250) {
  const deadline = Date.now() + timeoutMs;
  let lastError;
  while (Date.now() < deadline) {
    if (runSignal?.aborted) throw new Error("interrupted");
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

function startHttpRouter(canonicalPort, targets) {
  let next = 0;
  const server = http.createServer((request, response) => {
    const target = targets[next++ % targets.length];
    const headers = { ...request.headers };
    for (const name of ["x-forwarded-host", "x-forwarded-proto", "forwarded", "x-real-ip"]) {
      delete headers[name];
    }
    headers.host = `127.0.0.1:${canonicalPort}`;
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

function startHoldingProxy(targetUrl, holdPath, options = {}) {
  const target = new URL(targetUrl);
  const holdAfter = options.holdAfter ?? 0;
  let matches = 0;
  let held = false;
  const heldSignal = Promise.withResolvers();
  const releaseSignal = Promise.withResolvers();
  let releasedStatus = null;
  const server = http.createServer((request, response) => {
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

    if (!held && request.url?.startsWith(holdPath) && matches++ === holdAfter) {
      held = true;
      const chunks = [];
      request.on("data", (chunk) => chunks.push(chunk));
      request.once("end", () => {
        heldSignal.resolve();
        void releaseSignal.promise.then(() => forward(Buffer.concat(chunks)));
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

function spawnLogged(command, args, options, logStore, name) {
  const child = spawn(command, args, {
    cwd: options.cwd,
    env: options.env,
    stdio: ["ignore", "pipe", "pipe"],
  });
  logStore.set(name, { child, stdout: "", stderr: "" });
  const entry = logStore.get(name);
  child.stdout.setEncoding("utf8").on("data", (chunk) => {
    if (entry.stdout.length < 4 * 1024 * 1024) entry.stdout += chunk;
  });
  child.stderr.setEncoding("utf8").on("data", (chunk) => {
    if (entry.stderr.length < 4 * 1024 * 1024) entry.stderr += chunk;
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
  const timer = setTimeout(() => child.kill("SIGKILL"), timeoutMs);
  await exited;
  clearTimeout(timer);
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
    limits: [],
  };

  const record = (stage, detail = {}) => {
    report.stages.push({ stage, at: new Date().toISOString(), ...detail });
    log(`==> ${stage}`);
  };
  const note = (message) => {
    report.limits.push(message);
    log(`    note: ${message}`);
  };
  const failStage = (message) => {
    throw new Error(message);
  };
  const rememberSecret = (value) => {
    if (typeof value === "string" && value.length >= 8) secrets.add(value);
    return value;
  };
  const step = async (name, action) => {
    const began = Date.now();
    try {
      const result = await action();
      report.timings[name] = Date.now() - began;
      return result;
    } catch (error) {
      report.scenarios[name] = { ok: false, error: sanitizeOutput(error.message, secrets) };
      throw error;
    }
  };

  const password = rememberSecret(hex(32));
  const migratorPassword = rememberSecret(hex(32));
  const runtimePassword = rememberSecret(hex(32));
  const apiSecret = rememberSecret(hex(32));
  const authSecret = rememberSecret(hex(32));
  const seedAdminPassword = rememberSecret(`Dev-${hex(12)}!aA1`);
  const seedUserPassword = rememberSecret(`Usr-${hex(12)}!aA1`);
  const billingSecret = rememberSecret(hex(32));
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

  async function verifyAdminTarget(database) {
    const url = adminUrl(database);
    const target = parseTargetUrl(url, { host: "127.0.0.1", port: String(publishedPort), database, loginRole: "postgres" });
    assertTarget(target, { host: "127.0.0.1", port: String(publishedPort), database, loginRole: "postgres" });
    const row = await sql(containerId, database, "postgres", password,
      "SELECT current_database(), current_setting('cluster_name'), (SELECT system_identifier::text FROM pg_control_system())");
    if (!row.ok) failStage(`could not verify target database ${database}`);
    const [actualDatabase, actualClusterName, actualClusterId] = row.stdout.split("|");
    if (actualDatabase !== database) failStage(`target database mismatch: ${actualDatabase}`);
    assertClusterIdentity(
      { name: actualClusterName, identifier: actualClusterId },
      { name: clusterName, identifier: clusterId },
    );
  }

  async function verifyRoleTarget(database, loginRole, loginPassword, assumedRole) {
    const url = roleUrl(database, loginRole, loginPassword, assumedRole);
    const target = parseTargetUrl(url, {
      host: "127.0.0.1",
      port: String(publishedPort),
      database,
      loginRole,
      assumedRole,
    });
    assertTarget(target, { host: "127.0.0.1", port: String(publishedPort), database, loginRole, assumedRole });
    const prefix = assumedRole ? `SET ROLE ${assumedRole}; ` : "";
    const row = await sql(containerId, database, loginRole, loginPassword,
      `${prefix}SELECT current_database(), session_user, current_user, current_setting('cluster_name')`);
    if (!row.ok) failStage(`could not verify ${loginRole} target on ${database}`);
    const [actualDatabase, sessionUser, currentUser, actualClusterName] = row.stdout.split("|");
    if (actualDatabase !== database) failStage(`role target database mismatch: ${actualDatabase}`);
    if (sessionUser !== loginRole) failStage(`role target login mismatch: ${sessionUser}`);
    if (assumedRole && currentUser !== assumedRole) failStage(`role target assumption mismatch: ${currentUser}`);
    if (!assumedRole && currentUser !== loginRole) failStage(`role target current user mismatch: ${currentUser}`);
    if (actualClusterName !== clusterName) failStage("role target cluster name mismatch");
  }

  async function maintenance(description, args, {
    database, deployment, extraEnv = {}, timeoutMs = 240_000, returnRaw = false,
  }) {
    const command = dotnetCommand();
    const childEnv = {
      ...baseChildEnvironment(),
      ARGUS_DATABASE_URL: roleUrl(database, "argus_migrator", migratorPassword, "argus_owner"),
      ...(deployment ? { ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: deployment } : {}),
      ...extraEnv,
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
    const safe = sanitizeOutput(stdout + stderr, secrets);
    if (status !== 0) {
      failStage(`${description} failed: ${safe.trim().split(/\r?\n/).slice(-3).join(" | ")}`);
    }
    report.timings[description] = Date.now() - started;
    return returnRaw ? stdout : safe;
  }

  async function startServing(deployment, service, instance, port, deploymentConfig, options = {}) {
    const launcher = spawnLogged(
      process.execPath,
      [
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
              ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: roleUrl(
                deploymentConfig.database,
                "argus_migrator",
                migratorPassword,
                "argus_owner",
              ),
            }),
          ...(service === "backend"
            ? {
              ARGUS_DATABASE_URL: roleUrl(deploymentConfig.database, "argus_runtime", runtimePassword),
              ARGUS_API_SECRET: deploymentConfig.apiSecret,
              ARGUS_FRONTEND_URL: deploymentConfig.origin,
              ARGUS_RESEND_API_KEY: "disposable-test-resend-key-not-real",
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
    const record = { child: launcher, deployment, service, instance, port, stopping: false };
    processes.set(options.recordKey ?? `${deployment}:${service}:${instance}`, record);
    const healthPath = service === "backend" ? "/health" : "/login";
    await waitUntil(`${service} ${instance} listening`, async () => {
      const response = await httpJson(`http://127.0.0.1:${port}${healthPath}`);
      return response.status === 200;
    }, 90_000, 400);
    return record;
  }

  async function stopServing(key) {
    const record = processes.get(key);
    if (!record || record.stopping) return;
    record.stopping = true;
    await stopChild(record.child);
    const path = record.service === "frontend" ? "/login" : "/health";
    await waitUntil(`${key} closed`, async () => {
      try {
        await httpJson(`http://127.0.0.1:${record.port}${path}`, { timeoutMs: 1000 });
        return false;
      } catch {
        return true;
      }
    }, 15_000, 250);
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
    return response.json.token;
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
            send(result.ok ? 200 : 503, {
              ok: result.ok,
              ...(result.ok ? {} : { reason: sanitizeOutput(result.stderr, secrets).slice(0, 200) }),
            });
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

  async function runPlaywright(config) {
    const executable = path.join(root, "frontend", "node_modules", ".bin", "playwright");
    const output = path.join(artifacts, "playwright");
    const playwrightArguments = ["test", "--config", "playwright.operational-health.config.ts"];
    if (env.ARGUS_OH_E2E_GREP) playwrightArguments.push("--grep", env.ARGUS_OH_E2E_GREP);
    const child = spawn(executable, playwrightArguments, {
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
    const timeout = setTimeout(() => child.kill("SIGKILL"), 900_000);
    const status = await new Promise((resolve) => {
      child.once("error", () => resolve(127));
      child.once("close", (code) => resolve(code));
    });
    clearTimeout(timeout);
    const safe = sanitizeOutput(stdout + stderr, secrets);
    writeFileSync(path.join(artifacts, "playwright.log"), safe, "utf8");
    // Playwright's failure snapshots can include filled form values (including
    // the synthetic admin password). Only the sanitized text log is retained.
    rmSync(output, { recursive: true, force: true });
    if (status !== 0) {
      failStage("browser verification failed; inspect the sanitized playwright log");
    }
    return safe;
  }

  const deploymentConfigs = {};
  try {
    requireBuildArtifacts(root);
    isolatedRoot = await mkdtemp(path.join(os.tmpdir(), "argus-oh-app-"));
    prepareAppRoots(root, isolatedRoot);
    record("isolated app roots", { root: isolatedRoot });

    record("disposable PostgreSQL 16 container");
    containerName = `${RUN_PREFIX}${hex(16)}`;
    const started = dockerSync([
      "run", "--detach", "--rm", "--name", containerName, "--publish", "127.0.0.1::5432",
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
    const ready = await waitUntil("disposable PostgreSQL readiness", async () => {
      const probe = await sql(containerId, databaseNames.setup, "postgres", password,
        "SELECT current_database(), current_setting('cluster_name'), (SELECT system_identifier::text FROM pg_control_system())");
      if (!probe.ok) return false;
      const [database, name, identifier] = probe.stdout.split("|");
      if (database !== databaseNames.setup || name !== clusterName) return false;
      clusterId = identifier;
      return true;
    }, 90_000, 500);
    report.cluster = { name: clusterName, identifier: clusterId, port: publishedPort };
    await verifyAdminTarget(databaseNames.setup);

    record("verified databases and ordinary roles");
    for (const database of [databaseNames.primary, databaseNames.isolated, databaseNames.clock]) {
      const created = await sql(containerId, "postgres", "postgres", password,
        `CREATE DATABASE "${database}"`);
      if (!created.ok) failStage(`could not create ${database}`);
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
        log: (message) => log(`    ${message}`),
      });
      await verifyRoleTarget(database, "argus_migrator", migratorPassword, "argus_owner");
      await verifyRoleTarget(database, "argus_runtime", runtimePassword, undefined);
      await sql(containerId, database, "postgres", password,
        "GRANT USAGE, CREATE ON SCHEMA public TO argus_owner; " +
        "GRANT USAGE ON SCHEMA public TO argus_runtime; " +
        "REVOKE CREATE ON SCHEMA public FROM PUBLIC;");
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
        log: (message) => log(`    ${message}`),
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
    routers.set("primary", await startHttpRouter(primaryCanonical, primaryFrontendPorts));
    routers.set("isolated", await startHttpRouter(isolatedCanonical, [isolatedFrontendPort]));

    for (const [index, backendPort] of primaryBackendPorts.entries()) {
      await startServing(primaryDeployment, "backend", `backend-${index + 1}`, backendPort, deploymentConfigs.primary);
    }
    await startServing(isolatedDeployment, "backend", "iso-backend-1", isolatedBackendPort, deploymentConfigs.isolated);
    for (const [index, frontendPort] of primaryFrontendPorts.entries()) {
      await startServing(primaryDeployment, "frontend", `frontend-${index + 1}`, frontendPort, deploymentConfigs.primary);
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
    let wrongTargetRefused = false;
    try {
      assertTarget(
        parseTargetUrl(adminUrl(primary.database), {
          host: "127.0.0.1", port: String(publishedPort), database: primary.database, loginRole: "postgres",
        }),
        { database: isolated.database },
      );
    } catch {
      wrongTargetRefused = true;
    }
    if (!wrongTargetRefused) failStage("a mismatched target database was not refused");
    let wrongClusterRefused = false;
    try {
      assertClusterIdentity({ name: clusterName, identifier: clusterId }, { name: `${clusterName}-wrong` });
    } catch {
      wrongClusterRefused = true;
    }
    if (!wrongClusterRefused) failStage("a mismatched cluster name was not refused");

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
      mismatchedTargetRefused: wrongTargetRefused,
      mismatchedClusterRefused: wrongClusterRefused,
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
    const holding = startHoldingProxy(primary.collectorOrigin, "/internal/operational-health/starts");
    await listen(holding.server, delayProxyPort);
    extraServers.add(holding.server);
    const delayedAKey = `${primaryDeployment}:frontend:frontend-delayed:a`;
    await startServing(primaryDeployment, "frontend", "frontend-delayed", await freePort(), primary, {
      collectorOrigin: `http://127.0.0.1:${delayProxyPort}`,
      recordKey: delayedAKey,
    });
    await Promise.race([
      holding.held,
      new Promise((_, reject) => setTimeout(() => reject(new Error("held start did not arrive")), 15_000)),
    ]);
    const heldAt = Date.now();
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
    holding.release();
    const releasedStatus = await waitUntil("held start response", async () => {
      const status = holding.releasedStatus();
      return status === null ? false : status;
    }, 15_000, 200);
    const heldMilliseconds = Date.now() - heldAt;
    const afterHeldGeneration = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    if (releasedStatus !== 409) {
      failStage(`held prior start was not refused by the collector (${releasedStatus})`);
    }
    if (afterHeldGeneration !== replacementGeneration) {
      failStage("held prior start changed active ownership");
    }
    await sleep(1200);
    await stopServing(delayedAKey);
    const delayedCountBefore = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.observation " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    await sleep(12_000);
    const delayedCountAfter = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.observation " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-delayed'");
    if (Number(delayedCountAfter) <= Number(delayedCountBefore)) {
      failStage("replacement did not continue accumulating observations");
    }
    await holding.close();
    extraServers.delete(holding.server);
    report.scenarios.delayedStart = {
      ok: true,
      held_milliseconds: heldMilliseconds,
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
      { holdAfter: 1 },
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
    await rawHttp({ port: restartA.port, path: "/login", headers: { host: restartCanonicalHost } });
    await Promise.race([
      restartHolding.held,
      new Promise((_, reject) => setTimeout(() => reject(new Error("held batch did not arrive")), 30_000)),
    ]);
    const generationBeforeRestart = await ownerScalar(primary.database,
      "SELECT coalesce(active_generation, 0) FROM argus_operational_health.source_state " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    const slicesBeforeRestart = await ownerScalar(primary.database,
      "SELECT count(*) FROM argus_operational_health.coverage_slice " +
      "WHERE service = 'frontend' AND instance_ref = 'frontend-restart'");
    await stopServing(restartAKey);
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
    if (!restartKinds.some((kind) => kind.includes("gap") || kind.includes("partial"))) {
      note("the held-flush restart did not expose a gap marker in this read");
    }
    await restartHolding.close();
    extraServers.delete(restartHolding.server);
    report.scenarios.restart = {
      ok: true,
      held_status: restartReleasedStatus,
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
    await sleep(15_000);
    const restore = await sql(containerId, primary.database, "argus_migrator", migratorPassword,
      "SET ROLE argus_owner; GRANT USAGE ON SCHEMA argus_operational_health TO argus_runtime");
    if (!restore.ok) failStage("could not restore telemetry runtime usage");
    const recovered = await waitUntil("telemetry recovery", async () => {
      const response = await adminSnapshot(primary, adminToken2);
      return response.status === 200 ? response : false;
    }, 90_000, 1000);
    if ((recovered.json?.sources ?? []).some((source) => source.service === "frontend" && source.instance === "frontend-1" && !source.last_observed)) {
      failStage("recovered snapshot lost the frontend-1 observation time");
    }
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
    };
    record("outage metadata", report.scenarios.outage);

    record("browser composition");
    const browserOutput = await runPlaywright(primary);
    report.scenarios.browser = { ok: true, log_excerpt: browserOutput.split(/\r?\n/).filter(Boolean).slice(-8) };
    record("browser metadata", { lines: report.scenarios.browser.log_excerpt.length });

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
    const sentinelQuery = rememberSecret(`${sentinelPrefix}-query`);
    const primaryBackend = `http://127.0.0.1:${primary.backendPorts[0]}`;
    const privacyRegister = await httpJson(`${primaryBackend}/v1/register`, {
      method: "POST",
      headers: backendHeaders(primary),
      body: JSON.stringify({ email: sentinelEmail }),
    });
    if (privacyRegister.status !== 202) failStage(`privacy registration returned ${privacyRegister.status}`);
    const privacyLogin = await httpJson(`${primaryBackend}/v1/login`, {
      method: "POST",
      headers: backendHeaders(primary),
      body: JSON.stringify({ email: sentinelEmail, password: sentinelPassword }),
    });
    if (privacyLogin.status !== 401) failStage(`privacy refused login returned ${privacyLogin.status}`);
    const privacyAccount = await httpJson(`${primaryBackend}/v1/finance/accounts`, {
      method: "POST",
      headers: backendHeaders(primary, adminToken2),
      body: JSON.stringify({ display_name: sentinelAccount, institution: sentinelInstitution }),
    });
    if (privacyAccount.status !== 201) failStage(`privacy finance account returned ${privacyAccount.status}`);
    const privacyImport = await httpJson(`${primaryBackend}/v1/finance/imports/inspect`, {
      method: "POST",
      headers: backendHeaders(primary, adminToken2),
      body: JSON.stringify({ filename: sentinelFilename, content: sentinelAccount }),
    });
    if (privacyImport.status < 400) {
      failStage(`privacy refused import returned ${privacyImport.status}`);
    }
    const privacyQuery = await adminSnapshot(primary, adminToken2, `window=1h&${sentinelQuery}=1`);
    if (privacyQuery.status !== 400 || privacyQuery.text.includes(sentinelPrefix)) {
      failStage("invalid query input was accepted or echoed");
    }
    const telemetrySentinelRows = await ownerScalar(primary.database, `
      SELECT count(*) FROM (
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
      ) rows WHERE row LIKE '%${sentinelPrefix}%'`);
    if (Number(telemetrySentinelRows) !== 0) {
      failStage("a privacy sentinel reached persisted telemetry");
    }
    const privacySnapshot = await adminSnapshot(primary, adminToken2, "window=1h");
    const privacyPayload = JSON.stringify(privacySnapshot.json);
    if (privacySnapshot.status !== 200 || privacyPayload.includes(sentinelPrefix)) {
      failStage("a privacy sentinel reached the admin payload");
    }
    let privacyLogLeak = false;
    for (const entry of logs.values()) {
      if (`${entry.stdout}${entry.stderr}`.includes(sentinelPrefix)) privacyLogLeak = true;
    }
    if (privacyLogLeak) failStage("a privacy sentinel reached process output");
    const safeObservationsPresent = /"operation":"[a-z_.]+"/.test(privacyPayload) && /"boundary":"(?:frontend_|backend_)/.test(privacyPayload);
    if (!safeObservationsPresent) failStage("admin payload lacked the expected safe operations");
    report.scenarios.privacy = {
      ok: true,
      register: privacyRegister.status,
      refused_login: privacyLogin.status,
      finance_account: privacyAccount.status,
      refused_import: privacyImport.status,
      invalid_query: privacyQuery.status,
      telemetry_sentinel_rows: Number(telemetrySentinelRows),
      admin_payload_sentinel: false,
      process_output_sentinel: false,
      safe_observations_present: safeObservationsPresent,
    };
    record("privacy metadata", report.scenarios.privacy);

    record("dev-mode privacy output");
    const devRootPath = await mkdtemp(path.join(os.tmpdir(), "argus-oh-dev-"));
    prepareDevRoot(root, devRootPath);
    const devPort = await freePort();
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
        const response = await httpJson(`http://127.0.0.1:${devPort}/login`, { timeoutMs: 10_000 });
        return response.status === 200;
      }, 120_000, 500);
      await httpJson(`http://127.0.0.1:${devPort}/reset?token=${sentinelQuery}`).catch(() => undefined);
      await httpJson(`http://127.0.0.1:${devPort}/verify?token=${sentinelQuery}`).catch(() => undefined);
      await sleep(500);
      const devOutput = `${logs.get(devKey)?.stdout ?? ""}${logs.get(devKey)?.stderr ?? ""}`;
      if (devOutput.includes(sentinelPrefix)) {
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
    try {
      const response = await httpJson(
        `http://127.0.0.1:${primary.backendPorts[0]}/v1/admin/operational-health`,
        { headers: backendHeaders(primary, adminToken2), timeoutMs: 10_000 },
      );
      readDuringDisconnect = response.status;
    } catch {
      readDuringDisconnect = "timeout";
    }
    const unpaused = dockerSync(["unpause", containerId], { spawn: { timeout: 30_000 } });
    if (unpaused.status !== 0) failStage("could not resume the disposable database");
    const recoveredFromDisconnect = await waitUntil("database recovery", async () => {
      const response = await adminSnapshot(primary, adminToken2);
      return response.status === 200 ? response : false;
    }, 90_000, 1000);
    const preservedAfter = await ownerScalar(primary.database,
      "SELECT observation_id || '|' || to_char(observed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"') " +
      `FROM argus_operational_health.observation WHERE observation_id = ${preservedObservation.split("|")[0]}`);
    if (preservedAfter !== preservedObservation) failStage("a database disconnect rewrote retained observation times");
    const disconnectIntervals = (recoveredFromDisconnect.json?.sources ?? []).flatMap(
      (source) => source.intervals.map((interval) => interval.kind),
    );
    if (!disconnectIntervals.some((kind) => kind.includes("gap") || kind.includes("partial") || kind.includes("unsealed"))) {
      note("the database disconnect did not leave a visible interval marker in this read");
    }
    report.scenarios.disconnect = {
      ok: true,
      business_during: businessDuringDisconnect,
      read_during: readDuringDisconnect,
      recovered: recoveredFromDisconnect.status,
      preserved_observation: preservedAfter === preservedObservation,
      intervals: [...new Set(disconnectIntervals)].sort(),
    };
    record("disconnect metadata", report.scenarios.disconnect);
    report.ok = true;
  } finally {
    if (runSignal?.aborted) {
      report.aborted = true;
    }
    for (const key of [...processes.keys()].reverse()) {
      await stopServing(key).catch(() => undefined);
    }
    for (const server of routers.values()) {
      await closeServer(server);
    }
    if (controlServer) {
      await closeServer(controlServer);
    }
    for (const server of extraServers) {
      await closeServer(server);
    }
    if (devRoot) {
      rmSync(devRoot, { recursive: true, force: true });
    }
    const logsDir = path.join(artifacts, "logs");
    mkdirSync(logsDir, { recursive: true });
    for (const [name, entry] of logs.entries()) {
      const safe = sanitizeOutput(entry.stdout + entry.stderr, secrets);
      writeFileSync(path.join(logsDir, `${name.replaceAll(/[/:]/g, "_")}.log`), safe, "utf8");
    }
    if (isolatedRoot) {
      rmSync(isolatedRoot, { recursive: true, force: true });
    }
    const containerRemoved = containerId
      ? dockerSync(["rm", "-f", containerId], { spawn: { timeout: 20_000 } }).status === 0
      : true;
    if (!containerRemoved) report.limits.push(`disposable container ${containerId} could not be removed`);
    report.finished_at = new Date().toISOString();
    report.cluster = report.cluster ?? null;
    report.ok = report.ok === true;
    writeFileSync(path.join(artifacts, "report.json"), `${JSON.stringify(report, null, 2)}\n`, "utf8");
    log(`==> sanitized evidence: ${artifacts}`);
  }
  return { ok: report.ok === true, artifacts, report };
}

const invoked = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (invoked) {
  const stop = new AbortController();
  const interrupt = () => stop.abort();
  process.once("SIGINT", interrupt);
  process.once("SIGTERM", interrupt);
  try {
    const result = await runOperationalHealthComposition({ signal: stop.signal });
    if (!result.ok) process.exitCode = 1;
  } catch (error) {
    process.stderr.write(`${sanitizeOutput(error instanceof Error ? error.message : String(error))}\n`);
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
