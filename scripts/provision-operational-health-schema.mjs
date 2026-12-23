#!/usr/bin/env node
/**
 * Create the empty operational-health schema for one Argus database.
 *
 * This is the explicit database-administrator prerequisite for the telemetry
 * installer. It verifies the intended database, canonical namespace, existing
 * roles and schema owner, then creates only the empty namespace owned by the
 * existing no-login application owner in one transaction. It makes no grants,
 * changes no existing schema, and never runs from the normal bootstrap or web
 * host.
 *
 * CLI:
 *   ARGUS_ADMIN_DATABASE_URL=postgres://... \
 *   ARGUS_OPERATIONAL_HEALTH_DATABASE=argus \
 *   node scripts/provision-operational-health-schema.mjs
 *
 * Set ARGUS_DOCKER_CONTAINER=argus_pg16_t10 to use the container's psql when
 * no local psql client is installed. This also requires the verified
 * ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME and ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID;
 * the database name and cluster identity are verified inside that client.
 */
import { spawnSync as defaultSpawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  productSlug,
  runAdminSql,
  sanitizeToolError,
} from "./provision-db-roles.mjs";

const _identifierPattern = /^[a-z][a-z0-9_]*$/;

function requireIdentifier(value, name) {
  if (!_identifierPattern.test(value) || value.length > 63) {
    throw new Error(`${name} must be a lowercase PostgreSQL identifier`);
  }
  return value;
}

function quoteIdentifier(value) {
  return `"${String(value).replaceAll('"', '""')}"`;
}

function literal(value) {
  return `'${String(value).replaceAll("'", "''")}'`;
}

export function provisionOperationalHealthSchema(options = {}) {
  const spawn = options.spawnSync ?? defaultSpawnSync;
  const log = options.log ?? ((message) => process.stdout.write(`${message}\n`));
  const root = options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const adminUrl = options.adminUrl ?? process.env.ARGUS_ADMIN_DATABASE_URL;
  if (!adminUrl) {
    throw new Error("ARGUS_ADMIN_DATABASE_URL is required");
  }

  const expectedDatabase =
    options.expectedDatabase ?? process.env.ARGUS_OPERATIONAL_HEALTH_DATABASE;
  if (!expectedDatabase) {
    throw new Error("ARGUS_OPERATIONAL_HEALTH_DATABASE is required");
  }
  const expectedClusterName =
    options.expectedClusterName ?? process.env.ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME;
  const expectedClusterId =
    options.expectedClusterId ?? process.env.ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID;
  if (!/^[a-z][a-z0-9_]{0,62}$/.test(expectedDatabase)) {
    throw new Error("ARGUS_OPERATIONAL_HEALTH_DATABASE must be a lowercase identifier");
  }
  if (expectedClusterName && !/^[A-Za-z0-9_]{1,63}$/.test(expectedClusterName)) {
    throw new Error("ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME must be an alphanumeric identifier");
  }
  if (expectedClusterId && !/^[0-9]{1,20}$/.test(expectedClusterId)) {
    throw new Error("ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID must be numeric");
  }

  const slug = requireIdentifier(options.slug ?? productSlug(root), "product slug");
  const owner = `${slug}_owner`;
  if (options.owner !== undefined && options.owner !== owner) {
    throw new Error("the existing application owner is required");
  }
  const migrator = `${slug}_migrator`;
  const runtime = `${slug}_runtime`;
  const canonicalSchema = `${slug}_operational_health`;
  const schema = requireIdentifier(
    options.schema ?? process.env.ARGUS_OPERATIONAL_HEALTH_SCHEMA ?? canonicalSchema,
    "operational-health schema",
  );
  if (schema !== canonicalSchema) {
    throw new Error(`operational-health schema must be the canonical ${canonicalSchema}`);
  }

  const configuredContainer =
    options.dockerContainer ?? process.env.ARGUS_DOCKER_CONTAINER;
  const dockerContainer = configuredContainer === "none" ? undefined : configuredContainer;
  if (dockerContainer && (!expectedClusterName || !expectedClusterId)) {
    throw new Error(
      "Docker provisioning requires ARGUS_OPERATIONAL_HEALTH_CLUSTER_NAME and ARGUS_OPERATIONAL_HEALTH_CLUSTER_ID",
    );
  }
  const target = new URL(adminUrl);
  if (!["postgres:", "postgresql:"].includes(target.protocol) ||
      !target.hostname || !target.username || target.pathname !== `/${expectedDatabase}`) {
    throw new Error("target database mismatch or incomplete administrator URL");
  }
  if (dockerContainer && !/^[a-zA-Z0-9][a-zA-Z0-9_.-]*$/.test(dockerContainer)) {
    throw new Error("invalid database container name");
  }
  const sqlOptions = { adminUrl, dockerContainer };

  const sql = `
DO $provision$
DECLARE
    v_database text := current_database();
    v_owner_ok boolean;
    v_migrator_ok boolean;
    v_runtime_ok boolean;
    v_schema_owner text;
BEGIN
    SET LOCAL search_path = pg_catalog, pg_temp;
    IF v_database <> ${literal(expectedDatabase)} THEN
        RAISE EXCEPTION 'target database mismatch: %', v_database;
    END IF;
    ${
      expectedClusterName
        ? `IF current_setting('cluster_name', true) <> ${literal(expectedClusterName)} THEN
        RAISE EXCEPTION 'target cluster name mismatch: %', current_setting('cluster_name', true);
    END IF;`
        : ""
    }
    ${
      expectedClusterId
        ? `IF (SELECT system_identifier::text FROM pg_control_system()) <> ${literal(expectedClusterId)} THEN
        RAISE EXCEPTION 'target cluster identity mismatch';
    END IF;`
        : ""
    }

    SELECT (NOT rolcanlogin AND NOT rolsuper AND NOT rolbypassrls AND NOT rolinherit
            AND NOT rolcreatedb AND NOT rolcreaterole)
      INTO v_owner_ok FROM pg_roles WHERE rolname = ${literal(owner)};
    IF v_owner_ok IS NOT TRUE THEN
        RAISE EXCEPTION 'owner role % is missing or has unexpected attributes', ${literal(owner)};
    END IF;

    SELECT (rolcanlogin AND NOT rolsuper AND NOT rolbypassrls AND NOT rolinherit
            AND NOT rolcreatedb AND NOT rolcreaterole)
      INTO v_migrator_ok FROM pg_roles WHERE rolname = ${literal(migrator)};
    IF v_migrator_ok IS NOT TRUE THEN
        RAISE EXCEPTION 'migrator role % is missing or has unexpected attributes', ${literal(migrator)};
    END IF;

    SELECT (rolcanlogin AND NOT rolsuper AND NOT rolbypassrls AND NOT rolinherit
            AND NOT rolcreatedb AND NOT rolcreaterole)
      INTO v_runtime_ok FROM pg_roles WHERE rolname = ${literal(runtime)};
    IF v_runtime_ok IS NOT TRUE THEN
        RAISE EXCEPTION 'runtime role % is missing or has unexpected attributes', ${literal(runtime)};
    END IF;
    IF has_database_privilege(${literal(owner)}, v_database, 'CREATE')
       OR has_database_privilege(${literal(migrator)}, v_database, 'CREATE')
       OR has_database_privilege(${literal(runtime)}, v_database, 'CREATE') THEN
        RAISE EXCEPTION 'unexpected application database privileges';
    END IF;

    SELECT pg_get_userbyid(n.nspowner) INTO v_schema_owner
      FROM pg_namespace n WHERE n.nspname = ${literal(schema)};
    IF v_schema_owner IS NULL THEN
        EXECUTE 'CREATE SCHEMA ${quoteIdentifier(schema)} AUTHORIZATION ${quoteIdentifier(owner)}';
    ELSIF v_schema_owner <> ${literal(owner)} THEN
        RAISE EXCEPTION 'operational-health schema % is owned by %, expected %',
            ${literal(schema)}, v_schema_owner, ${literal(owner)};
    END IF;
    IF EXISTS (SELECT FROM pg_namespace n, aclexplode(n.nspacl)
                WHERE n.nspname = ${literal(schema)} AND grantee <> n.nspowner AND
                      (grantee <> ${literal(runtime)}::regrole OR privilege_type <> 'USAGE' OR is_grantable)) THEN
        RAISE EXCEPTION 'unsafe operational-health namespace privileges';
    END IF;
END
$provision$;
`;

  const result = runAdminSql(spawn, sql, sqlOptions);
  if (result.error || result.status !== 0) {
    throw new Error(sanitizeToolError(result.stderr, "could not provision the operational-health schema"));
  }

  log(
    `==> operational-health schema ${schema} ready on ${expectedDatabase} ` +
      `(owner ${owner})`,
  );

  return { schema, owner, database: expectedDatabase };
}

function main() {
  try {
    provisionOperationalHealthSchema();
    return 0;
  } catch (error) {
    process.stderr.write(`${error instanceof Error ? error.message : String(error)}\n`);
    return 1;
  }
}

const isMain = process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href;
if (isMain) {
  process.exitCode = main();
}
