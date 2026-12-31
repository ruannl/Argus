#!/usr/bin/env node
// Test evidence only. Run the normal isolation launcher; neither a supplied
// database URL nor any development settings can select the capture source.
import { spawn, spawnSync } from "node:child_process";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import { runBackendTests } from "./run-backend-tests.mjs";

const output = process.argv[2];
const assessment = process.argv[3] === "--assessment";
const compare = process.argv[3] === "--compare";
if (!output || process.argv.length !== (assessment || compare ? 4 : 3)) {
  throw new Error("usage: node scripts/capture-baseline-reference.mjs <new-output-directory> [--assessment|--compare]");
}
const directory = path.resolve(output);
mkdirSync(directory);

const database = "argus_baseline_reference";
const filter = "FullyQualifiedName~PersistenceModelTests|FullyQualifiedName~PersistenceMigrationTests|FullyQualifiedName~DatabaseCustomerIsolationTests";
const dockerKeys = ["PATH", "HOME", "USER", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH"];
const dockerEnv = Object.fromEntries(dockerKeys.filter((key) => process.env[key] !== undefined).map((key) => [key, process.env[key]]));
const docker = (args) => {
  const result = spawnSync("docker", args, { env: dockerEnv, encoding: "utf8", timeout: 60_000 });
  if (result.status !== 0) {
    throw new Error("Disposable PostgreSQL capture command failed.", { cause: result.error });
  }
  return result.stdout;
};

function collect(name, clusterId) {
  if (!/^argus_test_[a-f0-9]{32}$/.test(name) || !/^[0-9]{1,20}$/.test(clusterId)) {
    throw new Error("Capture requires the isolation launcher's cluster identity.");
  }
  const container = docker(["inspect", "--type", "container", "--format", "{{.Id}}", name]).trim();
  if (!/^[0-9a-f]{64}$/.test(container)) {
    throw new Error("Capture requires the isolation launcher's container.");
  }
  const pg = (...args) => docker([
    "exec", container, "sh", "-ec", 'export PGPASSWORD="$POSTGRES_PASSWORD"; exec "$@"', "argus-capture", ...args,
  ]);
  const psql = (db, sql) => pg("psql", "-XAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1", "-U", "postgres", "-d", db, "-c", sql);
  const identitySql = "SELECT current_database(), system_identifier, current_setting('cluster_name') FROM pg_catalog.pg_control_system()";
  if (psql("argus_test", identitySql).trim() !== `argus_test|${clusterId}|${name}` ||
      psql(database, identitySql).trim() !== `${database}|${clusterId}|${name}`) {
    throw new Error("Capture database identity did not match the verified isolation cluster.");
  }
  const write = (file, contents) => writeFileSync(path.join(directory, file), contents);
  const dump = pg("pg_dump", "--schema-only", "--quote-all-identifiers", "-h", "127.0.0.1", "-U", "postgres", "-d", database);
  // The paired psql meta-commands have a new random key for every dump.
  write("catalog.sql", dump.replace(/^\\(un)?restrict [A-Za-z0-9]+\n/gm, ""));
  write("catalog-details.txt", psql(database, `
    SET search_path = pg_catalog;
    SELECT 'server|' || current_setting('server_version_num');
    SELECT 'database|' || jsonb_build_array(pg_get_userbyid(datdba), pg_encoding_to_char(encoding),
             datcollate, datctype, datlocprovider, datacl)::text
    FROM pg_database WHERE datname = current_database();
    SELECT 'schema|' || jsonb_build_array(nspname, pg_get_userbyid(nspowner), nspacl)::text
    FROM pg_namespace WHERE nspname NOT LIKE 'pg_toast%' AND nspname NOT LIKE 'pg_temp_%'
    ORDER BY nspname COLLATE "C";
    SELECT 'extension|' || jsonb_build_array(e.extname, e.extversion, n.nspname,
             pg_get_userbyid(e.extowner), e.extrelocatable)::text
    FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace
    ORDER BY e.extname COLLATE "C";
    SELECT 'role|' || (to_jsonb(r) - 'oid' - 'rolpassword')::text
    FROM pg_roles r ORDER BY rolname COLLATE "C";
    SELECT 'membership|' || jsonb_build_array(pg_get_userbyid(roleid), pg_get_userbyid(member),
             pg_get_userbyid(grantor), admin_option, inherit_option, set_option)::text AS item
    FROM pg_auth_members ORDER BY item;
    SELECT 'constraint|' || jsonb_build_array(n.nspname, c.relname, k.conname, k.contype, k.convalidated,
             k.condeferrable, k.condeferred, k.confupdtype, k.confdeltype, k.confmatchtype)::text AS item
    FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid
    JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' ORDER BY item;
    SELECT 'index|' || jsonb_build_array(n.nspname, t.relname, c.relname, i.indisunique, i.indisprimary,
             i.indnullsnotdistinct, i.indisvalid, i.indisready, i.indislive, i.indisreplident, i.indisclustered)::text AS item
    FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_class t ON t.oid = i.indrelid
    JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' ORDER BY item;
    SELECT 'relation|' || jsonb_build_array(n.nspname, c.relname, c.relkind, pg_get_userbyid(c.relowner),
             c.relpersistence, c.relrowsecurity, c.relforcerowsecurity, c.relreplident)::text AS item
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' ORDER BY item;
    SELECT 'ef|' || jsonb_build_array("MigrationId", "ProductVersion")::text
    FROM public."__EFMigrationsHistory" ORDER BY "MigrationId" COLLATE "C";
    ${compare ? "" : `SELECT 'old-schema|' || name FROM public.schema_migrations ORDER BY name COLLATE "C";
    SELECT 'old-data|' || name FROM public.data_migrations ORDER BY name COLLATE "C";`}
  `).replace(/^SET\n/, ""));
  if (assessment) {
    const probe = new URL("../docs/evidence/thread-40/statement-index-probe.sql", import.meta.url);
    write("statement-index-probe.txt", psql(database, readFileSync(probe, "utf8")));
  }
  if (compare) compareReference();
}

function compareReference() {
  const readReference = name => readFileSync(new URL(
    `../backend/tests/argus.Server.Tests/Fixtures/baseline-reference/${name}`, import.meta.url,
  ), "utf8");
  const readActual = name => readFileSync(path.join(directory, name), "utf8");
  const dumpSections = (text, reference) => text.split(/\n(?=--\n-- Name: )/)
    .filter(section => !reference || !/^-- Name: (?:schema_migrations|data_migrations); Type: TABLE;/m.test(section))
    .filter(section => !reference || !/^-- Name: TABLE "(?:schema_migrations|data_migrations)"; Type: ACL;/m.test(section))
    .filter(section => !reference || !/^-- Name: (?:schema_migrations|data_migrations) (?:schema_migrations_pkey|data_migrations_pkey); Type: CONSTRAINT;/m.test(section))
    .map(section => section.replace(/\n*--\n-- PostgreSQL database dump complete\n--\n[\s\S]*$/, "").trim())
    .sort();
  const matchesReference = (reference, actual) => JSON.stringify(reference) === JSON.stringify(actual);
  const assertSame = (description, reference, actual) => {
    if (!matchesReference(reference, actual)) {
      throw new Error(`Baseline does not match the frozen reference: ${description}. See the capture directory.`);
    }
  };
  const referenceSql = readReference("catalog.sql");
  const actualSql = readActual("catalog.sql");
  const expected = dumpSections(referenceSql, true);
  const actual = dumpSections(actualSql, false);
  assertSame("schema, defaults, indexes, owners, functions, policies and grants", expected, actual);
  // Negative controls prove the comparator notices semantic changes instead
  // of discarding whole SQL statements or matching only object names.
  for (const [from, to] of [
    ["DEFAULT 'unknown'::\"text\"", "DEFAULT 'readable'::\"text\""],
    [
      '"transactions_statement_children_idx" ON "public"."transactions" USING "btree" ("customer_id", "statement_import_id", "source_row_number")',
      '"transactions_statement_children_idx" ON "public"."transactions" USING "btree" ("customer_id", "source_row_number", "statement_import_id")',
    ],
    ['GRANT SELECT ON TABLE "public"."__EFMigrationsHistory"', 'GRANT UPDATE ON TABLE "public"."__EFMigrationsHistory"'],
  ]) {
    if (!actualSql.includes(from) || matchesReference(expected, dumpSections(actualSql.replace(from, to), false))) {
      throw new Error("Schema comparison negative control did not detect drift.");
    }
  }
  const details = "catalog-details.txt";
  const detailLines = text => text.trimEnd().split("\n");
  const currentDetails = detailLines(readActual(details));
  const oldLedgerDetail = /^(?:constraint|index|relation)\|\["public", "(?:schema_migrations|data_migrations)(?:_pkey)?",/;
  assertSame("catalog metadata", detailLines(readReference(details))
    .filter(line => !line.startsWith("ef|") && !line.startsWith("old-") && !oldLedgerDetail.test(line)),
  currentDetails.filter(line => !line.startsWith("ef|")));
  const history = currentDetails.filter(line => line.startsWith("ef|"));
  if (history.length !== 1 || !/^ef\|\["20261230150000_0001_initial_baseline", "[0-9.]+"]$/.test(history[0])) {
    throw new Error("Baseline capture did not contain exactly the new EF history row.");
  }
  for (const name of ["before-seed.txt", "after-seed.txt"]) {
    assertSame(name, detailLines(readReference(name)).filter(line => !/^count\|(?:schema_migrations|data_migrations)\|/.test(line))
      .map(line => line === "count|__EFMigrationsHistory|26" ? "count|__EFMigrationsHistory|1" : line),
      detailLines(readActual(name)).filter(line => name === "before-seed.txt" || !line.startsWith("category-order|")));
  }
  // Independently transcribed from the pinned old seed source. Combine it
  // with the original database capture; do not change the old captured rows.
  const sortOrder = new Map(detailLines(readReference("category-sort-order.txt")).map(line => {
    const [order, name] = line.split("|");
    return [name, Number(order)];
  }));
  const oldCategories = detailLines(readReference("after-seed.txt")).filter(line => line.startsWith("category|"));
  const expectedOrder = oldCategories.map(line => {
    const [account, name] = JSON.parse(line.slice("category|".length));
    if (!sortOrder.has(name)) throw new Error("Frozen category has no source order.");
    return JSON.stringify([account, name, sortOrder.get(name)]);
  }).sort();
  const actualOrder = detailLines(readActual("after-seed.txt")).filter(line => line.startsWith("category-order|"))
    .map(line => JSON.stringify(JSON.parse(line.slice("category-order|".length)))).sort();
  assertSame("seeded category order", expectedOrder, actualOrder);
  const changedOrder = actualOrder.map((line, index) => {
    if (index !== 0) return line;
    const [account, name, order] = JSON.parse(line);
    return JSON.stringify([account, name, order + 1]);
  }).sort();
  if (matchesReference(expectedOrder, changedOrder)) {
    throw new Error("Seed comparison negative control did not detect changed category order.");
  }
  console.log("Baseline reference matched: catalog, logical data including category order, and four negative controls.");
}

const stop = new AbortController();
const interrupt = () => stop.abort();
process.once("SIGINT", interrupt);
process.once("SIGTERM", interrupt);
try {
  const result = await runBackendTests({
    args: ["--filter", filter],
    signal: stop.signal,
    async runDotnet(args, options) {
      const status = await new Promise((resolve) => {
        const child = spawn("dotnet", args, {
          ...options,
          env: { ...options.env, ARGUS_TEST_BASELINE_CAPTURE: directory },
        });
        child.on("error", () => {});
        child.once("close", resolve);
      });
      if (status === 0 && !stop.signal.aborted) {
        collect(options.env.ARGUS_TEST_CLUSTER_NAME, options.env.ARGUS_TEST_CLUSTER_ID);
      }
      return status;
    },
  });
  if (!result.ok) {
    throw new Error(result.message);
  }
} finally {
  process.off("SIGINT", interrupt);
  process.off("SIGTERM", interrupt);
}
