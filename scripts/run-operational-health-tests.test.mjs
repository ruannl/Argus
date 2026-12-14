import assert from "node:assert/strict";
import { lstatSync, mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import {
  assertClusterIdentity,
  assertTarget,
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
  ].join("\n");
  const sanitized = sanitizeOutput(output, [
    "Dev-abcdef", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "credential-sentinel-value", "pw-sentinel", "pg-sentinel",
  ]);
  assert.doesNotMatch(sanitized, /Dev-abcdef|A{20,}|credential-sentinel-value|pw-sentinel|pg-sentinel/);
  assert.match(sanitized, /\[redacted\]/);
  assert.match(sanitized, /PGPASSWORD=\[redacted\]/);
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
