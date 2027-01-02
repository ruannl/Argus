#!/usr/bin/env node
/**
 * First-run after placement: databases, roles, aligned env files, migrations
 * and seed. Same command on Ubuntu 24.04 and native Windows 11 PowerShell:
 *   node scripts/bootstrap-dev.mjs
 *
 * The parent process never spreads its environment into children. Each child
 * receives only the values it needs: migrate/seed receive the migrator URL
 * and the normal runtime receives only the restricted runtime URL. Tests
 * provision their own cluster independently.
 */
import { spawnSync as defaultSpawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { databaseName, databaseRoles, provisionRoles, requireSafeProvisioningRoles, roleExists, runAdminSql, sanitizeToolError } from "./provision-db-roles.mjs";

const DB_URL_DEFAULT = "postgres://postgres@127.0.0.1:5432/argus";
const FRONTEND_URL_DEFAULT = "http://127.0.0.1:3000";
const BACKEND_URL_DEFAULT = "http://127.0.0.1:3001";
const DOCKER_CONTAINER_DEFAULT = "postgres_db";
// Mirrors AppSettings.DevelopmentResendApiKey in backend/Configuration/AppSettings.cs.
const DEV_RESEND_API_KEY = "dev-placeholder-key-not-for-production";
const DEV_MAIL_OUTBOX_PATH = ".dev-mail/outbox.jsonl";

export function dbNameOf(url) {
  return databaseName(url);
}

export function setEnvKey(file, key, value) {
  if (/[\r\n\0]/.test(value)) throw new Error("environment values must occupy one line");
  if (!fs.existsSync(file)) {
    fs.writeFileSync(file, "", { encoding: "utf8", mode: 0o600 });
  }
  const text = fs.readFileSync(file, "utf8");
  const lines = text.length === 0 ? [] : text.split(/\r?\n/);
  if (lines.some((line) => {
    const separator = line.indexOf("=");
    return separator > 0 && line.slice(0, separator).trim() === key;
  })) {
    return "kept";
  }
  const prefix = text.length === 0 || text.endsWith("\n") ? "" : "\n";
  fs.appendFileSync(file, `${prefix}${key}=${value}\n`, "utf8");
  return "wrote";
}

export function readEnvFile(file) {
  if (!fs.existsSync(file)) {
    return {};
  }
  const values = Object.create(null);
  for (const line of fs.readFileSync(file, "utf8").split(/\r?\n/)) {
    const trimmed = line.trim();
    if (trimmed.length === 0 || trimmed.startsWith("#") || !trimmed.includes("=")) {
      continue;
    }
    const separator = trimmed.indexOf("=");
    const key = trimmed.slice(0, separator).trim();
    if (key === "ARGUS_DATABASE_URL" && Object.hasOwn(values, key)) {
      throw new Error("saved environment file contains duplicate database URLs");
    }
    values[key] = trimmed.slice(separator + 1).trim();
  }
  return values;
}

function missingBin(result) {
  return Boolean(result.error && result.error.code === "ENOENT");
}

function hasCommand(spawn, cmd, args) {
  const result = spawn(cmd, args, { encoding: "utf8", env: childEnvironment(process.env, {}) });
  return !missingBin(result) && result.status === 0;
}

function dockerHasContainer(spawn, container) {
  const result = spawn("docker", ["ps", "--format", "{{.Names}}"], {
    encoding: "utf8",
    env: childEnvironment(process.env, {}),
  });
  if (missingBin(result) || result.status !== 0) {
    return false;
  }
  return (result.stdout ?? "").split(/\r?\n/).map((line) => line.trim()).includes(container);
}

export function checkTools(spawn, container = DOCKER_CONTAINER_DEFAULT) {
  if (!hasCommand(spawn, "openssl", ["version"])) {
    return { ok: false, tool: "openssl" };
  }
  if (!hasCommand(spawn, "dotnet", ["--version"])) {
    return { ok: false, tool: "dotnet" };
  }
  const docker = container !== null && dockerHasContainer(spawn, container);
  const psql = hasCommand(spawn, "psql", ["--version"]);
  if (!docker && !psql) {
    return { ok: false, tool: "postgres" };
  }
  return { ok: true, docker };
}

function opensslHex(spawn) {
  const result = spawn("openssl", ["rand", "-hex", "32"], {
    encoding: "utf8",
    env: childEnvironment(process.env, {}),
  });
  const value = (result.stdout ?? "").trim();
  if (result.status !== 0 || !/^[0-9a-f]{64}$/.test(value)) {
    throw new Error("openssl rand failed");
  }
  return value;
}

function replaceUserInfo(url, userName, password) {
  const parsed = new URL(url);
  parsed.username = userName;
  parsed.password = password;
  return parsed.toString();
}

function addSearchPath(url, schema = "public") {
  const parsed = new URL(url);
  parsed.searchParams.set("search_path", schema);
  return parsed.toString();
}

function roleOf(url) {
  try {
    return decodeURIComponent(new URL(url).username);
  } catch {
    return "";
  }
}

function adminMaintenanceUrl(url) {
  const parsed = new URL(url);
  parsed.pathname = "/postgres";
  return parsed.toString();
}

function adminSql(spawn, url, useDocker, container, sql) {
  const result = runAdminSql(spawn, `SET search_path TO pg_catalog, pg_temp;\n${sql}`, {
    adminUrl: url,
    dockerContainer: useDocker ? container : undefined,
  });
  if (result.error || result.status !== 0) throw new Error("database admin probe or preparation failed");
  return (result.stdout ?? "").trim();
}

function targetUrl(url, expectedRole, allowedRole = undefined) {
  const parsed = new URL(url);
  const database = databaseName(url);
  const login = roleOf(url);
  if (!["127.0.0.1", "localhost", "[::1]"].includes(parsed.hostname) || parsed.hash ||
      !/^[a-z][a-z0-9_]{0,62}$/.test(login) ||
      ["postgres", "template0", "template1", "argus_test"].includes(database)) {
    throw new Error("bootstrap requires a dedicated loopback database and a simple login");
  }
  if (expectedRole && login !== expectedRole) throw new Error(`saved database URL is not the ${expectedRole} login`);
  const seen = new Set();
  for (const [key, value] of parsed.searchParams) {
    if (seen.has(key) || !(
      (key === "search_path" && value === "public") ||
      (key === "sslmode" && ["disable", "prefer", "require", "verify-ca", "verify-full"].includes(value)) ||
      (key === "role" && allowedRole && value === allowedRole)
    )) throw new Error("bootstrap database URL has conflicting or unsupported connection options");
    seen.add(key);
  }
  return [parsed.hostname, parsed.port || "5432", database, parsed.searchParams.get("sslmode") ?? "prefer"].join("|");
}

const identitySql = `
  SELECT system_identifier::text || '|' || pg_catalog.current_database() || '|' ||
         d.oid::text || '|' || COALESCE(n.oid::text, '-') || '|' || session_user || '|' || current_user
  FROM pg_catalog.pg_control_system(), pg_catalog.pg_database d
  LEFT JOIN pg_catalog.pg_namespace n ON n.nspname = 'public'
  WHERE d.datname = pg_catalog.current_database()`;

function verifyIdentity(value, database, login) {
  const fields = value.split("|");
  if (fields.length !== 6 || !/^[1-9]\d*$/.test(fields[0]) || fields[1] !== database ||
      !/^[1-9]\d*$/.test(fields[2]) || !/^[1-9]\d*$/.test(fields[3]) ||
      fields[4] !== login || fields[5] !== login) {
    throw new Error("database identity could not be verified");
  }
  return fields;
}

function checkedProbe(spawn, backend, mode, url, env, prefix) {
  const result = spawn("dotnet", ["run", "--no-launch-profile", "--", mode], {
    encoding: "utf8", cwd: backend, env: childEnvironment(env, { ARGUS_DATABASE_URL: url }),
  });
  const matches = (result.stdout ?? "").split(/\r?\n/).filter(line => line.startsWith(`${prefix} `));
  if (result.error || result.status !== 0 || matches.length !== 1) {
    throw new Error("database connection identity or credentials could not be verified");
  }
  return matches[0].slice(prefix.length + 1);
}

function emptyTargetGuard(cluster, db, dbOid, schemaOid, admin) {
  // Values passed here were verified as identifiers or unsigned numbers.
  // This transaction shares the coordinator's lock. Provisioning is offline:
  // an already connected worker or a competing bootstrap causes refusal.
  return `
    SET LOCAL search_path TO pg_catalog, pg_temp;
    DO $bootstrap$
    BEGIN
      IF NOT pg_catalog.pg_try_advisory_xact_lock(${0x41524755}, ${0x53494e49}) THEN
        RAISE EXCEPTION 'database provisioning is already in progress';
      END IF;
      IF NOT EXISTS (
          SELECT 1 FROM pg_catalog.pg_control_system(), pg_catalog.pg_database d, pg_catalog.pg_namespace n
          WHERE system_identifier::text = '${cluster}' AND pg_catalog.current_database() = '${db}'
            AND d.datname = '${db}' AND d.oid = ${dbOid}::oid AND n.nspname = 'public' AND n.oid = ${schemaOid}::oid
            AND session_user = '${admin}' AND current_user = '${admin}'
            AND pg_catalog.pg_get_userbyid(n.nspowner) IN ('pg_database_owner', '${admin}')
        ) OR EXISTS (
          SELECT 1 FROM pg_catalog.pg_stat_activity WHERE datname = '${db}' AND pid <> pg_catalog.pg_backend_pid()
        ) OR EXISTS (
          SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspname NOT IN ('public', 'pg_catalog', 'pg_toast', 'information_schema')
        ) OR EXISTS (
          SELECT 1 FROM pg_catalog.pg_class WHERE relnamespace = ${schemaOid}::oid
          UNION ALL
          SELECT 1 FROM pg_catalog.pg_proc WHERE pronamespace = ${schemaOid}::oid
          UNION ALL
          SELECT 1 FROM pg_catalog.pg_type WHERE typnamespace = ${schemaOid}::oid
        ) OR EXISTS (SELECT 1 FROM pg_catalog.pg_event_trigger) THEN
        RAISE EXCEPTION 'database target is not verified empty or is in use';
      END IF;
    END
    $bootstrap$;`;
}

function childEnvironment(baseEnv, extra) {
  const allowed = [
    "PATH", "HOME", "USER", "TMPDIR", "TEMP", "TMP", "LANG", "LC_ALL",
    "DOCKER_HOST", "DOCKER_CONFIG",
    "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "DOTNET_NOLOGO",
    "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_USE_POLLING_FILE_WATCHER",
  ];
  const env = {};
  for (const key of allowed) {
    if (baseEnv[key] !== undefined) {
      env[key] = baseEnv[key];
    }
  }
  return { ...env, ...extra };
}

function runDotnet(spawn, backend, args, extraEnv, baseEnv, output, error) {
  const result = spawn("dotnet", ["run", "--no-launch-profile", "--", ...args], {
    encoding: "utf8",
    cwd: backend,
    env: childEnvironment(baseEnv, extraEnv),
  });
  if (result.stdout) {
    output(result.stdout);
  }
  if (result.error || result.status !== 0) {
    if (result.stderr) {
      error(sanitizeToolError(result.stderr, "dotnet maintenance command failed") + "\n");
    }
    return false;
  }
  return true;
}

export function runBootstrap(options = {}) {
  const root = options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  let lock;
  const lockName = path.join(root, "backend", ".env.bootstrap.lock");
  const acquire = () => {
    if (lock !== undefined) return;
    try {
      lock = fs.openSync(lockName, "wx", 0o600);
    } catch {
      throw new Error("bootstrap needs exclusive access; another bootstrap may be running");
    }
  };
  try {
    return bootstrap({ ...options, root }, acquire);
  } catch (error) {
    const message = error instanceof Error ? error.message : "bootstrap failed";
    (options.error ?? ((text) => process.stderr.write(text)))(`${message}\n`);
    return { ok: false, message };
  } finally {
    if (lock !== undefined) {
      fs.closeSync(lock);
      fs.unlinkSync(lockName);
    }
  }
}

function bootstrap(options, acquire) {
  const spawn = options.spawnSync ?? defaultSpawnSync;
  const log = options.log ?? ((message) => process.stdout.write(`${message}\n`));
  const output = options.output ?? ((message) => process.stdout.write(message));
  const error = options.error ?? ((message) => process.stderr.write(message));
  const fail = (message) => {
    error(`${message}\n`);
    return { ok: false, message };
  };
  const root = options.root;
  const env = options.env ?? process.env;
  const skipSeed = options.skipSeed === true;
  const backend = path.join(root, "backend");
  const frontend = path.join(root, "frontend");
  const container = env.ARGUS_DOCKER_CONTAINER === "none"
    ? null
    : env.ARGUS_DOCKER_CONTAINER ?? DOCKER_CONTAINER_DEFAULT;
  if (container !== null && !/^[a-zA-Z0-9][a-zA-Z0-9_.-]*$/.test(container)) {
    return fail("error: invalid PostgreSQL container name");
  }

  const tools = checkTools(spawn, container);
  if (!tools.ok) {
    if (tools.tool === "openssl") {
      return fail("error: missing openssl");
    }
    if (tools.tool === "dotnet") {
      return fail("error: missing dotnet");
    }
    return fail(
      "error: no PostgreSQL container and no psql; start PostgreSQL or set ARGUS_DOCKER_CONTAINER",
    );
  }
  if (container !== null && env.ARGUS_DOCKER_CONTAINER !== undefined && !tools.docker) {
    return fail("error: the selected PostgreSQL container is not running or could not be verified");
  }

  const backendEnvFile = path.join(backend, ".env");
  const backendMaintenanceFile = path.join(backend, ".env.maintenance");
  const frontendEnvFile = path.join(frontend, ".env");
  const existingRuntime = readEnvFile(backendEnvFile);
  const existingMaintenance = readEnvFile(backendMaintenanceFile);

  for (const key of [
    "ARGUS_TEST_DATABASE_URL",
    "ARGUS_MAINTENANCE_DATABASE_URL",
    "ARGUS_MIGRATOR_DATABASE_URL",
    "ARGUS_ADMIN_DATABASE_URL",
  ]) {
    if (existingRuntime[key] !== undefined) {
      return fail(
        `error: ${backendEnvFile} contains ${key}; an authorized operator must remove it from the runtime file before startup`,
      );
    }
  }

  const adminUrl = env.ARGUS_DATABASE_URL ?? DB_URL_DEFAULT;
  const frontendUrl = env.ARGUS_FRONTEND_URL ?? FRONTEND_URL_DEFAULT;
  const backendUrl = env.ARGUS_BACKEND_URL ?? BACKEND_URL_DEFAULT;
  if ([frontendUrl, backendUrl].some(value => /[\r\n\0]/.test(value))) {
    return fail("error: frontend and backend URLs must occupy one line");
  }
  const roles = databaseRoles(root);
  const target = targetUrl(adminUrl);
  const name = dbNameOf(adminUrl);
  const admin = roleOf(adminUrl);
  const savedRuntime = existingRuntime.ARGUS_DATABASE_URL;
  const savedMaintenance = existingMaintenance.ARGUS_DATABASE_URL;

  if (savedRuntime !== undefined && targetUrl(savedRuntime, roles.runtime) !== target) {
    return fail("error: saved runtime URL selects a different database target");
  }
  if (savedMaintenance !== undefined && targetUrl(savedMaintenance, roles.migrator, roles.owner) !== target) {
    return fail("error: saved maintenance URL selects a different database target");
  }

  const adminQuery = (url, sql) => adminSql(spawn, url, tools.docker, container, sql);
  const maintenanceAdmin = adminMaintenanceUrl(adminUrl);
  const sqlCluster = adminQuery(maintenanceAdmin, identitySql);
  const [cluster] = verifyIdentity(sqlCluster, "postgres", admin);
  const childProbe = (mode, url, prefix) => checkedProbe(spawn, backend, mode, url, env, prefix);
  const tcpCluster = childProbe("probe-bootstrap-target", maintenanceAdmin, "bootstrap-target");
  if (!["empty", "existing"].some(state => tcpCluster === `${sqlCluster}|${state}`)) {
    return fail("error: admin transport and backend TCP connect to different PostgreSQL targets");
  }
  const existenceSql = `SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_database WHERE datname = '${name}') THEN '1' ELSE '0' END`;
  const exists = adminQuery(maintenanceAdmin, existenceSql);
  if (exists !== "0" && exists !== "1") return fail("error: could not verify database existence");
  const sqlOptions = { adminUrl: maintenanceAdmin, dockerContainer: tools.docker ? container : "none" };
  const existingRole = role => roleExists(spawn, role, sqlOptions);
  const runtimeExists = existingRole(roles.runtime);
  const migratorExists = existingRole(roles.migrator);
  const runtimePassword = env.ARGUS_RUNTIME_PASSWORD || ((!runtimeExists && !savedRuntime) ? opensslHex(spawn) : null);
  const migratorPassword = env.ARGUS_MIGRATOR_PASSWORD || ((!migratorExists && !savedMaintenance) ? opensslHex(spawn) : null);
  const runtimeUrl = savedRuntime ?? (runtimePassword && addSearchPath(replaceUserInfo(adminUrl, roles.runtime, runtimePassword)));
  const maintenanceUrl = savedMaintenance ?? (migratorPassword && addSearchPath(replaceUserInfo(adminUrl, roles.migrator, migratorPassword)));
  if (!runtimeUrl || !maintenanceUrl || (savedRuntime && !runtimeExists) || (savedMaintenance && !migratorExists)) {
    return fail("error: database credentials are missing or no longer match provisioned roles; refusing to create replacement credentials");
  }

  const verifyLogin = (url, database, oid, schemaOid, login) => {
    const destination = new URL(url);
    const effective = login === roles.migrator ? roles.owner : login;
    if (login === roles.migrator) destination.searchParams.set("role", roles.owner);
    if (childProbe("probe-bootstrap-login", destination.toString(), "bootstrap-login") !== `${database}|${oid}|${schemaOid}|${login}|${effective}`) {
      throw new Error("database login connected to an unexpected target or role");
    }
  };
  if (exists === "0") {
    // Authenticate existing roles before even creating a database. These URLs
    // use the already reconciled endpoint; only the database name changes.
    requireSafeProvisioningRoles(spawn, roles, sqlOptions);
    const [, , postgresOid, postgresSchema] = verifyIdentity(sqlCluster, "postgres", admin);
    if (runtimeExists) verifyLogin(adminMaintenanceUrl(runtimeUrl), "postgres", postgresOid, postgresSchema, roles.runtime);
    if (migratorExists) verifyLogin(adminMaintenanceUrl(maintenanceUrl), "postgres", postgresOid, postgresSchema, roles.migrator);
    acquire();
    if (adminQuery(maintenanceAdmin, identitySql) !== sqlCluster || adminQuery(maintenanceAdmin, existenceSql) !== "0") {
      return fail("error: database destination changed while checking creation");
    }
    adminQuery(maintenanceAdmin, `CREATE DATABASE "${name}" TEMPLATE template0`);
  }
  const sqlTarget = adminQuery(adminUrl, identitySql);
  const [targetCluster, , dbOid, schemaOid] = verifyIdentity(sqlTarget, name, admin);
  const tcpTarget = childProbe("probe-bootstrap-target", adminUrl, "bootstrap-target");
  if (cluster !== targetCluster || !["empty", "existing"].some(state => tcpTarget === `${sqlTarget}|${state}`)) {
    return fail("error: admin transport and backend TCP connect to different database or schema identities");
  }
  if (runtimeExists) verifyLogin(runtimeUrl, name, dbOid, schemaOid, roles.runtime);
  if (migratorExists) verifyLogin(maintenanceUrl, name, dbOid, schemaOid, roles.migrator);

  const run = (command, values = { ARGUS_DATABASE_URL: maintenanceUrl }) => runDotnet(
    spawn, backend, [command], values, env, output, error,
  );
  function seed() {
    const values = { ARGUS_DATABASE_URL: maintenanceUrl };
    for (const key of ["ARGUS_SEED_DEV_PASSWORD", "ARGUS_SEED_USER_PASSWORD"]) {
      if (env[key]) values[key] = env[key];
    }
    return run("seed", values);
  }
  if (tcpTarget.endsWith("|existing")) {
    if (!savedRuntime || !savedMaintenance || !runtimeExists || !migratorExists) {
      return fail("error: existing database is not an admitted baseline with the saved runtime and maintenance settings; nothing was provisioned");
    }
    const state = childProbe("inspect-bootstrap-baseline", maintenanceUrl, "bootstrap-baseline");
    if (state === "empty") {
      // The backend accepted the exact empty EF history skeleton. Do not
      // reprovision anything; reclassify under the coordinator lock to write.
      if (skipSeed) return { ok: true };
      if (!run("migrate")) return fail("error: dotnet run -- migrate failed");
    } else if (state !== "complete") {
      return fail("error: existing database state was not verified; an initial-only baseline requires explicit maintenance migrate (see docs/persistence-migration-runbook.md)");
    }
    if (!run("validate-runtime-database", { ARGUS_DATABASE_URL: runtimeUrl })) {
      return fail("error: existing database failed restricted-runtime validation");
    }
    if (!skipSeed && !seed()) return fail("error: dotnet run -- seed failed");
    log("==> Existing baseline validated; roles, grants and environment files kept");
    return { ok: true };
  }

  acquire();
  const provisioned = provisionRoles({
    spawnSync: spawn,
    root,
    adminUrl,
    dockerContainer: tools.docker ? container : "none",
    migratorPassword,
    runtimePassword,
    bootstrapGuard: emptyTargetGuard(cluster, name, dbOid, schemaOid, admin),
    bootstrapExpected: { runtimeExists, migratorExists },
    log,
  });
  if (provisioned.created.runtime === runtimeExists || provisioned.created.migrator === migratorExists) {
    return fail("error: provisioning observed competing role changes");
  }
  verifyLogin(runtimeUrl, name, dbOid, schemaOid, roles.runtime);
  verifyLogin(maintenanceUrl, name, dbOid, schemaOid, roles.migrator);

  log("==> [4/6] Environment files");
  const apiSecret = existingRuntime.ARGUS_API_SECRET ?? opensslHex(spawn);
  const resendApiKey = existingRuntime.ARGUS_RESEND_API_KEY ?? DEV_RESEND_API_KEY;
  const backendKeys = [
    ["ARGUS_DATABASE_URL", runtimeUrl],
    ["ARGUS_HOST", "127.0.0.1"],
    ["ARGUS_PORT", "3001"],
    ["ARGUS_API_SECRET", apiSecret],
    ["ARGUS_FRONTEND_URL", frontendUrl],
    ["ARGUS_RESEND_API_KEY", DEV_RESEND_API_KEY],
    ["ARGUS_RESEND_FROM", "local@example.com"],
    ["ARGUS_BILLING_WEBHOOK_SECRET", existingRuntime.ARGUS_BILLING_WEBHOOK_SECRET ?? opensslHex(spawn)],
  ];
  if (resendApiKey === DEV_RESEND_API_KEY) {
    backendKeys.push(["ARGUS_DEV_MAIL_OUTBOX", DEV_MAIL_OUTBOX_PATH]);
  }
  const frontendKeys = [
    ["ARGUS_BACKEND_URL", backendUrl],
    ["ARGUS_API_SECRET", apiSecret],
    ["ARGUS_FRONTEND_URL", frontendUrl],
    ["ARGUS_AUTH_SECRET", opensslHex(spawn)],
    ["ARGUS_AUTH_TRUST_HOST", "true"],
  ];
  for (const [key, value] of backendKeys) {
    const action = setEnvKey(backendEnvFile, key, value);
    log(`     ${action === "wrote" ? "wrote" : "kept "} ${key} ${action === "wrote" ? `to ${backendEnvFile}` : "(already set)"}`);
  }
  for (const [key, value] of frontendKeys) {
    const action = setEnvKey(frontendEnvFile, key, value);
    log(`     ${action === "wrote" ? "wrote" : "kept "} ${key} ${action === "wrote" ? `to ${frontendEnvFile}` : "(already set)"}`);
  }
  const maintenanceAction = setEnvKey(backendMaintenanceFile, "ARGUS_DATABASE_URL", maintenanceUrl);
  log(`     ${maintenanceAction === "wrote" ? "wrote" : "kept "} ARGUS_DATABASE_URL in ${backendMaintenanceFile}`);

  if (!skipSeed) {
    log("==> [5/6] Migrations");
    if (!run("migrate")) {
      return fail("error: dotnet run -- migrate failed");
    }

    log("==> [6/6] Seed accounts");
    if (!seed()) {
      return fail("error: dotnet run -- seed failed");
    }
  }

  log("==> Ready");
  log("");
  log("  Backend:   cd backend");
  log("             dotnet run");
  log("  Frontend:  cd frontend");
  log("             npm ci");
  log(`             npm run dev   (open ${frontendUrl})`);
  log("  Backend tests:  node scripts/run-backend-tests.mjs");
  log("  Seed prints passwords for newly created accounts only.");
  if (resendApiKey === DEV_RESEND_API_KEY) {
    log("  Local signup and reset link: backend/.dev-mail/latest-link.txt (git-ignored)");
  }
  return { ok: true };
}

const invoked = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (invoked) {
  try {
    const result = runBootstrap();
    if (!result.ok) {
      process.exit(1);
    }
  } catch (err) {
    process.stderr.write(`${err instanceof Error ? err.message : "bootstrap failed"}\n`);
    process.exit(1);
  }
}
