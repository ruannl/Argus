#!/usr/bin/env node
/**
 * Fail-closed preflight for maintenance commands. It reads only the effective
 * process environment, so a missing URL never falls back to .env.maintenance.
 * It never prints a password and never connects to the target.
 *
 * Usage:
 *   ARGUS_DATABASE_URL=... node scripts/verify-maintenance-target.mjs \
 *     --host 127.0.0.1 --port 55433 --database argus_walkthrough_t15 \
 *     --role argus_migrator
 */
import process from "node:process";

const EXPECTED = new Map([
  ["host", "--host"],
  ["port", "--port"],
  ["database", "--database"],
  ["role", "--role"],
]);

function fail(message) {
  process.stderr.write(`maintenance target check failed: ${message}\n`);
  process.exit(1);
}

function readExpected(argv) {
  const values = {};
  for (let index = 0; index < argv.length; index += 1) {
    const name = argv[index];
    if (!name.startsWith("--")) {
      fail(`unexpected argument ${name}`);
    }
    const key = name.slice(2);
    if (!EXPECTED.has(key)) {
      fail(`unknown option ${name}`);
    }
    const value = argv[index + 1];
    if (value === undefined || value.startsWith("--") || value.length === 0) {
      fail(`missing value for ${name}`);
    }
    values[key] = value;
    index += 1;
  }
  for (const key of EXPECTED.keys()) {
    if (!values[key]) {
      fail(`missing ${EXPECTED.get(key)}`);
    }
  }
  return values;
}

const expected = readExpected(process.argv.slice(2));
const raw = process.env.ARGUS_DATABASE_URL;
if (!raw) {
  fail("ARGUS_DATABASE_URL is required; refusing an implicit .env fallback");
}

let url;
try {
  url = new URL(raw);
} catch {
  fail("ARGUS_DATABASE_URL is not a valid URL");
}
if (url.protocol !== "postgres:" && url.protocol !== "postgresql:") {
  fail("ARGUS_DATABASE_URL must use postgres:// or postgresql://");
}

const actual = {
  host: url.hostname,
  port: url.port || "5432",
  database: decodeURIComponent(url.pathname.replace(/^\//, "")),
  role: decodeURIComponent(url.username),
};
if (!actual.database || !actual.role) {
  fail("ARGUS_DATABASE_URL must name a database and a login role");
}

for (const key of EXPECTED.keys()) {
  if (actual[key] !== expected[key]) {
    fail(
      `${key} mismatch: expected ${JSON.stringify(expected[key])}, effective ${JSON.stringify(actual[key])}`,
    );
  }
}

process.stdout.write(
  `maintenance_target host=${actual.host} port=${actual.port} database=${actual.database} role=${actual.role}\n`,
);
