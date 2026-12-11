#!/usr/bin/env node
/**
 * Create the empty operational-health schema for one Argus database.
 *
 * This is the explicit database-administrator prerequisite for the telemetry
 * installer. It creates only the schema and assigns ownership to the existing
 * no-login application owner; it makes no grants, changes no existing schema,
 * and never runs from the normal bootstrap or web host.
 *
 * CLI:
 *   ARGUS_ADMIN_DATABASE_URL=postgres://... \
 *   ARGUS_OPERATIONAL_HEALTH_DATABASE=argus \
 *   node scripts/provision-operational-health-schema.mjs
 *
 * Set ARGUS_DOCKER_CONTAINER=argus_pg16_t10 to use the container's psql when
 * no local psql client is installed.
 */
import { spawnSync as defaultSpawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
  databaseName,
  productSlug,
  runAdminSql,
  sanitizeToolError,
} from "./provision-db-roles.mjs";

const _identifierPattern = /^[a-z][a-z0-9_]*$/;

function requireIdentifier(value, name) {
  if (!_identifierPattern.test(value)) {
    throw new Error(`${name} must be a lowercase identifier`);
  }
  return value;
}

function quoteIdentifier(value) {
  return `"${String(value).replaceAll('"', '""')}"`;
}

function queryValue(spawn, sql, options, fallback) {
  const result = runAdminSql(spawn, sql, options);
  if (result.error || result.status !== 0) {
    throw new Error(sanitizeToolError(result.stderr, fallback));
  }
  return (result.stdout ?? "").trim();
}

export function provisionOperationalHealthSchema(options = {}) {
  const spawn = options.spawnSync ?? defaultSpawnSync;
  const log = options.log ?? ((message) => process.stdout.write(`${message}\n`));
  const root = options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const adminUrl = options.adminUrl ?? process.env.ARGUS_ADMIN_DATABASE_URL;
  if (!adminUrl) {
    throw new Error("ARGUS_ADMIN_DATABASE_URL is required");
  }

  const slug = options.slug ?? productSlug(root);
  const owner = options.owner ?? `${slug}_owner`;
  const schema = requireIdentifier(
    options.schema ?? process.env.ARGUS_OPERATIONAL_HEALTH_SCHEMA ?? `${slug}_operational_health`,
    "operational-health schema",
  );
  const expectedDatabase =
    options.expectedDatabase ?? process.env.ARGUS_OPERATIONAL_HEALTH_DATABASE;
  const configuredContainer =
    options.dockerContainer ?? process.env.ARGUS_DOCKER_CONTAINER;
  const sqlOptions = {
    adminUrl,
    dockerContainer: configuredContainer === "none" ? undefined : configuredContainer,
  };

  const actualDatabase = queryValue(
    spawn,
    "SELECT current_database()",
    sqlOptions,
    "could not read the target database",
  );
  const urlDatabase = databaseName(adminUrl);
  if (expectedDatabase && actualDatabase !== expectedDatabase) {
    throw new Error(
      `target database mismatch: connected to ${actualDatabase}, expected ${expectedDatabase}`,
    );
  }
  if (urlDatabase && urlDatabase !== actualDatabase) {
    throw new Error(
      `target database mismatch: URL names ${urlDatabase}, server reports ${actualDatabase}`,
    );
  }

  const identifier = quoteIdentifier(schema);
  const existingOwner = queryValue(
    spawn,
    `SELECT coalesce(pg_get_userbyid(n.nspowner), '') AS owner
       FROM pg_namespace n
      WHERE n.nspname = '${schema.replaceAll("'", "''")}'`,
    sqlOptions,
    "could not read the operational-health schema",
  );

  let created = false;
  if (existingOwner === "") {
    const result = runAdminSql(
      spawn,
      `CREATE SCHEMA ${identifier} AUTHORIZATION ${quoteIdentifier(owner)};`,
      sqlOptions,
    );
    if (result.error || result.status !== 0) {
      throw new Error(sanitizeToolError(result.stderr, "could not create the operational-health schema"));
    }
    created = true;
  } else if (existingOwner !== owner) {
    throw new Error(
      `operational-health schema ${schema} is owned by ${existingOwner}, expected ${owner}; refusing to adopt it`,
    );
  }

  log(
    `==> operational-health schema ${schema} ${created ? "created" : "already present"} ` +
      `on ${actualDatabase} (owner ${owner})`,
  );

  return { schema, owner, database: actualDatabase, created };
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
