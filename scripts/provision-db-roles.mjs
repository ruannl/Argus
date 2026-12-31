#!/usr/bin/env node
/**
 * Provision the three database roles for one Argus database. It creates a
 * missing role once; an existing role must already match the contract, or the
 * script reports drift and stops without changing its password. Passwords are
 * read from the process environment and are never written to stdout.
 *
 * CLI:
 *   ARGUS_ADMIN_DATABASE_URL=postgres://... \
 *   ARGUS_MIGRATOR_PASSWORD=... ARGUS_RUNTIME_PASSWORD=... \
 *   node scripts/provision-db-roles.mjs
 *
 * Set ARGUS_DOCKER_CONTAINER=argus_pg16_t10 to use the container's psql when
 * no local psql client is installed.
 */
import { spawnSync as defaultSpawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

export function productSlug(root) {
  const brand = fs.readFileSync(path.join(root, "backend", "Brand.cs"), "utf8");
  const match = brand.match(/ProductSlug\s*=\s*"([^"]+)"/);
  if (!match) {
    throw new Error("could not read ProductSlug from backend/Brand.cs");
  }
  return match[1];
}

export function databaseName(url) {
  const parsed = new URL(url);
  const database = parsed.pathname.slice(1);
  if (!["postgres:", "postgresql:"].includes(parsed.protocol) ||
      !/^[a-z][a-z0-9_]{0,62}$/.test(database)) {
    throw new Error("expected a PostgreSQL URL with a single lowercase database identifier");
  }
  return database;
}

export function databaseRoles(root, slug = productSlug(root)) {
  if (!/^[a-z][a-z0-9_]{0,52}$/.test(slug)) {
    throw new Error("expected a lowercase database role prefix");
  }
  return { owner: `${slug}_owner`, migrator: `${slug}_migrator`, runtime: `${slug}_runtime` };
}

const _toolEnvironmentKeys = [
  "PATH", "HOME", "USER", "TMPDIR", "TEMP", "TMP", "LANG", "LC_ALL",
  "DOCKER_HOST", "DOCKER_CONFIG",
];

function toolEnvironment(extra = {}) {
  const env = {};
  for (const key of _toolEnvironmentKeys) {
    if (process.env[key] !== undefined) {
      env[key] = process.env[key];
    }
  }
  return { ...env, ...extra };
}

function parseDatabaseUrl(url) {
  const parsed = new URL(url);
  return {
    host: parsed.hostname || undefined,
    port: parsed.port || undefined,
    user: parsed.username ? decodeURIComponent(parsed.username) : undefined,
    password: parsed.password ? decodeURIComponent(parsed.password) : undefined,
    database: databaseName(url),
    sslmode: parsed.searchParams.get("sslmode") ?? undefined,
  };
}

/**
 * Runs admin SQL without putting SQL or credentials in process arguments.
 * SQL travels on stdin; the password travels in the child environment only.
 */
export function sanitizeToolError(stderr, fallback) {
  const first = String(stderr ?? "")
    .split(/\r?\n/)
    .map((line) => line.trim())
    .find((line) => line.length > 0) ?? "";
  const safe = first
    .replace(/postgres(?:ql)?:\/\/\S+/gi, "[redacted-url]")
    .replace(/PGPASSWORD=.*$/gi, "PGPASSWORD=[redacted]")
    .replace(/PASSWORD\s+'(?:[^']|'')*'/gi, "PASSWORD '[redacted]'")
    .slice(0, 160);
  return safe.length > 0 ? `${fallback}: ${safe}` : fallback;
}

export function runAdminSql(spawn, input, options) {
  const connection = parseDatabaseUrl(options.adminUrl);
  const dockerContainer = options.dockerContainer === "none" ? undefined : options.dockerContainer;
  if (dockerContainer) {
    const env = toolEnvironment();
    if (connection.password !== undefined) {
      env.PGPASSWORD = connection.password;
    }
    const args = ["exec", "-i"];
    if (connection.password !== undefined) {
      args.push("-e", "PGPASSWORD");
    }
    args.push(
      dockerContainer,
      "psql",
      "-U",
      connection.user ?? "postgres",
      "-d",
      connection.database,
      "-X",
      "-q",
      "-t",
      "-A",
      "-v",
      "ON_ERROR_STOP=1",
      "-f",
      "-",
    );
    return spawn("docker", args, { encoding: "utf8", env, input });
  }

  const env = toolEnvironment();
  if (connection.host !== undefined) env.PGHOST = connection.host;
  if (connection.port !== undefined) env.PGPORT = connection.port;
  if (connection.user !== undefined) env.PGUSER = connection.user;
  if (connection.password !== undefined) env.PGPASSWORD = connection.password;
  if (connection.database !== "") env.PGDATABASE = connection.database;
  if (connection.sslmode !== undefined) env.PGSSLMODE = connection.sslmode;

  return spawn("psql", ["-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", "-f", "-"], {
    encoding: "utf8",
    env,
    input,
  });
}

function queryValue(spawn, sql, options) {
  const result = runAdminSql(spawn, sql, options);
  if (result.error || result.status !== 0) {
    throw new Error(sanitizeToolError(result.stderr, "role query failed"));
  }
  return (result.stdout ?? "").trim();
}

export function roleExists(spawn, role, options) {
  if (!/^[a-z][a-z0-9_]{0,62}$/.test(role)) {
    throw new Error("expected a lowercase database role identifier");
  }
  const found = queryValue(
    spawn,
    `SELECT CASE WHEN EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = '${role}') THEN '1' ELSE '0' END`,
    options,
  );
  if (found !== "1" && found !== "0") throw new Error("role existence was not verified");
  return found === "1";
}

function quoteLiteral(value) {
  return `'${String(value).replaceAll("'", "''")}'`;
}

function quoteIdentifier(value) {
  return `"${String(value).replaceAll('"', '""')}"`;
}

const roleContractRefusal = "database roles, memberships, or privileges do not match the provisioning contract";

// The preflight and both sides of the provisioning transaction use the
// same predicate. Missing roles are allowed only before provisioning.
function provisioningRoleContract(roles, { complete = false, checkDatabase = false } = {}) {
  const { owner, migrator, runtime } = roles;
  const names = [owner, migrator, runtime];
  if (names.some(name => !/^[a-z][a-z0-9_]{0,62}$/.test(name))) {
    throw new Error("invalid provisioning role identifier");
  }
  return `(
    WITH application_roles AS (
      SELECT oid, rolname, rolcanlogin, rolsuper, rolbypassrls, rolinherit, rolcreatedb, rolcreaterole, rolreplication
      FROM pg_catalog.pg_roles WHERE rolname IN (${names.map(quoteLiteral).join(", ")})
    ), memberships AS (
      SELECT (pg_catalog.pg_get_userbyid(m.roleid) = '${owner}' AND
              pg_catalog.pg_get_userbyid(m.member) = '${migrator}' AND
              m.set_option AND NOT m.admin_option AND NOT m.inherit_option) AS valid
      FROM pg_catalog.pg_auth_members m
      WHERE m.roleid IN (SELECT oid FROM application_roles) OR m.member IN (SELECT oid FROM application_roles)
    )
    SELECT NOT EXISTS (
      SELECT 1 FROM application_roles
      WHERE rolcanlogin <> (rolname <> '${owner}') OR rolsuper OR rolbypassrls OR rolinherit
         OR rolcreatedb OR rolcreaterole OR rolreplication
    ) AND NOT EXISTS (SELECT 1 FROM memberships WHERE NOT valid)
      AND (SELECT count(*) FROM memberships) ${complete ? "= 1" : "<= 1"}
      ${complete ? "AND (SELECT count(*) FROM application_roles) = 3" : ""}
      ${checkDatabase ? `AND NOT EXISTS (
        SELECT 1 FROM application_roles
        WHERE pg_catalog.has_database_privilege(oid, pg_catalog.current_database(), 'CREATE')
          OR pg_catalog.has_database_privilege(oid, pg_catalog.current_database(), 'CONNECT WITH GRANT OPTION')
          OR pg_catalog.has_database_privilege(oid, pg_catalog.current_database(), 'TEMPORARY WITH GRANT OPTION')
      ) AND NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_database d
        CROSS JOIN LATERAL pg_catalog.aclexplode(COALESCE(d.datacl, pg_catalog.acldefault('d', d.datdba))) a
        WHERE d.datname = pg_catalog.current_database()
          AND ((a.grantee = 0 AND a.privilege_type = 'CREATE') OR
               (a.grantee IN (SELECT oid FROM application_roles) AND (a.privilege_type <> 'CONNECT' OR a.is_grantable)))
      )` : ""}
  )`;
}

export function requireSafeProvisioningRoles(spawn, roles, sqlOptions, checkDatabase = false) {
  const sql = provisioningRoleContract(roles, { checkDatabase });
  if (queryValue(spawn, `SELECT CASE WHEN ${sql} THEN '1' ELSE '0' END`, sqlOptions) !== "1") {
    throw new Error(roleContractRefusal);
  }
}

function assertRoleContractSql(roles, options) {
  return `DO $role_contract$
    BEGIN
      IF NOT ${provisioningRoleContract(roles, options)} THEN
        RAISE EXCEPTION '${roleContractRefusal}';
      END IF;
    END
    $role_contract$;`;
}

export function provisionRoles(options = {}) {
  const spawn = options.spawnSync ?? defaultSpawnSync;
  const log = options.log ?? ((message) => process.stdout.write(`${message}\n`));
  const root = options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const adminUrl = options.adminUrl ?? process.env.ARGUS_ADMIN_DATABASE_URL;
  if (!adminUrl) {
    throw new Error("ARGUS_ADMIN_DATABASE_URL is required");
  }

  const roles = databaseRoles(root, options.slug);
  const configuredContainer = options.dockerContainer ?? process.env.ARGUS_DOCKER_CONTAINER;
  const sqlOptions = {
    adminUrl,
    dockerContainer: configuredContainer === "none" ? undefined : configuredContainer,
  };

  const ownerExists = roleExists(spawn, roles.owner, sqlOptions);
  const migratorExists = roleExists(spawn, roles.migrator, sqlOptions);
  const runtimeExists = roleExists(spawn, roles.runtime, sqlOptions);
  if (options.bootstrapExpected &&
      (options.bootstrapExpected.runtimeExists !== runtimeExists || options.bootstrapExpected.migratorExists !== migratorExists)) {
    throw new Error("database roles changed while checking bootstrap");
  }

  const checkDatabase = options.bootstrapGuard !== undefined;
  requireSafeProvisioningRoles(spawn, roles, sqlOptions, checkDatabase);

  if (!migratorExists && !options.migratorPassword) {
    throw new Error("a missing migrator login role requires a nonempty migrator password");
  }
  if (!runtimeExists && !options.runtimePassword) {
    throw new Error("a missing runtime login role requires a nonempty runtime password");
  }

  const statements = ["BEGIN;"];
  if (options.bootstrapGuard) statements.push(options.bootstrapGuard);
  statements.push(assertRoleContractSql(roles, { checkDatabase }));
  if (!ownerExists) {
    statements.push(`CREATE ROLE ${roles.owner} NOLOGIN NOSUPERUSER NOBYPASSRLS NOINHERIT;`);
  }
  if (!migratorExists) {
    statements.push(
      `CREATE ROLE ${roles.migrator} LOGIN NOSUPERUSER NOBYPASSRLS NOINHERIT PASSWORD ${quoteLiteral(options.migratorPassword)};`,
    );
  }
  if (!runtimeExists) {
    statements.push(
      `CREATE ROLE ${roles.runtime} LOGIN NOSUPERUSER NOBYPASSRLS NOINHERIT NOCREATEDB NOCREATEROLE PASSWORD ${quoteLiteral(options.runtimePassword)};`,
    );
  }
  statements.push(`DO $owner_membership$
    BEGIN
      IF NOT EXISTS (SELECT 1 FROM pg_catalog.pg_auth_members
        WHERE roleid = '${roles.owner}'::pg_catalog.regrole AND member = '${roles.migrator}'::pg_catalog.regrole) THEN
        GRANT ${roles.owner} TO ${roles.migrator};
      END IF;
    END
    $owner_membership$;`);
  statements.push(
    `GRANT CONNECT ON DATABASE ${quoteIdentifier(databaseName(adminUrl))} TO ${roles.owner}, ${roles.migrator}, ${roles.runtime};`,
  );
  if (options.bootstrapGuard) {
    statements.push(
      `GRANT USAGE, CREATE ON SCHEMA public TO ${roles.owner};`,
      `GRANT USAGE ON SCHEMA public TO ${roles.runtime};`,
      "REVOKE CREATE ON SCHEMA public FROM PUBLIC;",
    );
  }
  statements.push(assertRoleContractSql(roles, { complete: true, checkDatabase }), "COMMIT;");

  const result = runAdminSql(spawn, statements.join("\n"), sqlOptions);
  if (result.error || result.status !== 0) {
    throw new Error(sanitizeToolError(result.stderr, "role provisioning failed"));
  }

  log(`==> roles ${roles.owner}/${roles.migrator}/${roles.runtime}`);
  log(`     ${ownerExists ? "kept" : "created"} ${roles.owner}`);
  log(`     ${migratorExists ? "kept" : "created"} ${roles.migrator}`);
  log(`     ${runtimeExists ? "kept" : "created"} ${roles.runtime}`);

  return {
    roles,
    created: {
      owner: !ownerExists,
      migrator: !migratorExists,
      runtime: !runtimeExists,
    },
  };
}

const invoked = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (invoked) {
  try {
    provisionRoles({
      adminUrl: process.env.ARGUS_ADMIN_DATABASE_URL,
      migratorPassword: process.env.ARGUS_MIGRATOR_PASSWORD,
      runtimePassword: process.env.ARGUS_RUNTIME_PASSWORD,
    });
  } catch (error) {
    process.stderr.write(`${error instanceof Error ? error.message : "role provisioning failed"}\n`);
    process.exit(1);
  }
}
