import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import {
  childEnvironments,
  localDevelopmentEnvironment,
  readGrant,
  superviseDefaultDevelopment,
  supervise,
  superviseDevelopment,
} from "./run-with-operational-health-launch.mjs";

const keys = {
  ARGUS_OPERATIONAL_HEALTH_ENABLED: "true",
  ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: "disposable",
  ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "maintenance-url-sentinel",
  ARGUS_DATABASE_URL: "runtime-url-sentinel",
  ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS: "registry-sentinel",
  ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: "registry-member-sentinel",
  ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "parent-stale-proof-sentinel",
  ARGUS_API_SECRET: "application-secret-sentinel",
  UNRELATED_TOKEN: "unrelated-sentinel",
};
function wireGrant(value = "A", generation = 1) {
  return { proof: value.repeat(43), epoch: "00000000-0000-4000-8000-000000000001",
    generation, expires_at: new Date(Date.now() + 60_000).toISOString() };
}

function localSettings() {
  const root = mkdtempSync(join(tmpdir(), "argus-local-telemetry-"));
  const backend = join(root, "backend");
  const frontend = join(root, "frontend");
  mkdirSync(backend);
  mkdirSync(frontend);
  writeFileSync(join(backend, ".env"), [
    "ARGUS_DATABASE_URL=postgres://argus_runtime:runtime-sentinel@127.0.0.1:5432/argus",
    "ARGUS_API_SECRET=application-secret-sentinel",
    "ARGUS_FRONTEND_URL=http://127.0.0.1:3000",
    "ARGUS_PORT=3001",
    "ARGUS_OPERATIONAL_HEALTH_ENABLED=true",
    "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev",
    "ARGUS_OPERATIONAL_HEALTH_INSTANCE=backend-local",
    `ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS={"frontend-local":"${"F".repeat(40)}"}`,
    "UNRELATED_TOKEN=unrelated-env-sentinel",
  ].join("\n"));
  writeFileSync(join(backend, ".env.maintenance"),
    "ARGUS_DATABASE_URL=postgres://argus_migrator:maintenance-sentinel@127.0.0.1:5432/argus\n" +
      "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev\n");
  writeFileSync(join(frontend, ".env"), [
    "ARGUS_API_SECRET=application-secret-sentinel",
    "ARGUS_FRONTEND_URL=http://127.0.0.1:3000",
    "ARGUS_BACKEND_URL=http://127.0.0.1:3001",
    `ARGUS_AUTH_SECRET=${"S".repeat(40)}`,
    "ARGUS_AUTH_TRUST_HOST=true",
    "ARGUS_OPERATIONAL_HEALTH_ENABLED=true",
    "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev",
    "ARGUS_OPERATIONAL_HEALTH_INSTANCE=frontend-local",
    "ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN=http://127.0.0.1:3001",
    `ARGUS_OPERATIONAL_HEALTH_CREDENTIAL=${"F".repeat(40)}`,
  ].join("\n"));
  return {
    root,
    close: () => rmSync(root, { recursive: true, force: true }),
  };
}

test("maintenance and the two serving environments have separate allowlists", () => {
  const backend = childEnvironments(keys, "backend", "backend-1", 4321, wireGrant());
  assert.equal(backend.maintenance.ARGUS_DATABASE_URL, keys.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL);
  assert.equal(backend.maintenance.ARGUS_API_SECRET, undefined);
  assert.equal(backend.maintenance.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, undefined);
  assert.equal(backend.maintenance.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, undefined);
  assert.equal(backend.runtime.ARGUS_DATABASE_URL, keys.ARGUS_DATABASE_URL);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, keys.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL, undefined);
  assert.equal(backend.runtime.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, "A".repeat(43));
  assert.equal(backend.runtime.UNRELATED_TOKEN, undefined);
  const frontend = childEnvironments(keys, "frontend", "frontend-1", 4322);
  assert.equal(frontend.runtime.ARGUS_DATABASE_URL, undefined);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS, undefined);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL, keys.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL);
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, "disabled");
  assert.equal(frontend.runtime.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN, "http://127.0.0.1:4322");
  assert.throws(() => childEnvironments({ ...keys, ARGUS_DATABASE_URL: keys.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL }, "backend", "backend-1", 4321));
});

test("local development reads only the service settings and keeps the maintenance URL supervisor-only", () => {
  const local = localSettings();
  try {
    const environment = {
      PATH: "/synthetic/bin",
      HOME: "/synthetic/home",
      UNRELATED_TOKEN: "unrelated-env-sentinel",
    };
    const backend = localDevelopmentEnvironment("backend", environment, local.root);
    const frontend = localDevelopmentEnvironment("frontend", environment, local.root);
    assert.equal(backend.ARGUS_OPERATIONAL_HEALTH_ENABLED, "true");
    assert.equal(frontend.ARGUS_OPERATIONAL_HEALTH_ENABLED, "true");
    assert.equal(backend.PATH, environment.PATH);
    assert.equal(frontend.HOME, environment.HOME);
    assert.equal(backend.ARGUS_OPERATIONAL_HEALTH_INSTANCE, "backend-local");
    assert.equal(frontend.ARGUS_OPERATIONAL_HEALTH_INSTANCE, "frontend-local");
    assert.equal(backend.ARGUS_OPERATIONAL_HEALTH_LOCAL_DATABASE_MATCH, "true");
    assert.equal(frontend.ARGUS_OPERATIONAL_HEALTH_LOCAL_DATABASE_MATCH, "true");
    assert.equal(backend.UNRELATED_TOKEN, undefined);

    const backendEnvironments = childEnvironments(
      backend,
      "backend",
      backend.ARGUS_OPERATIONAL_HEALTH_INSTANCE,
      3001,
      wireGrant(),
    );
    assert.equal(backendEnvironments.maintenance.ARGUS_DATABASE_URL, backend.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL);
    assert.equal(backendEnvironments.runtime.ARGUS_DATABASE_URL, backend.ARGUS_DATABASE_URL);
    assert.equal(backendEnvironments.runtime.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL, undefined);
    assert.equal(backendEnvironments.runtime.PATH, environment.PATH);
    assert.equal(backendEnvironments.maintenance.HOME, environment.HOME);
    assert.doesNotMatch(JSON.stringify(backendEnvironments.runtime), /maintenance-sentinel/);

    const frontendEnvironments = childEnvironments(
      frontend,
      "frontend",
      frontend.ARGUS_OPERATIONAL_HEALTH_INSTANCE,
      3000,
      wireGrant(),
    );
    assert.equal(frontendEnvironments.runtime.ARGUS_DATABASE_URL, undefined);
    assert.equal(frontendEnvironments.runtime.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL, "F".repeat(40));
    assert.equal(frontendEnvironments.runtime.PATH, environment.PATH);
    assert.equal(frontendEnvironments.runtime.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL, undefined);
    assert.doesNotMatch(JSON.stringify(frontendEnvironments.runtime), /maintenance-sentinel/);
    assert.equal(frontend.UNRELATED_TOKEN, undefined);
  } finally {
    local.close();
  }
});

test("local development refuses telemetry grants for remote, mismatched, or disabled configurations", () => {
  const local = localSettings();
  try {
    const remote = localDevelopmentEnvironment("backend", {
      ARGUS_DATABASE_URL: "postgres://argus_runtime:runtime-sentinel@db.example.test:5432/argus",
    }, local.root);
    const databaseMismatch = localDevelopmentEnvironment("backend", {
      ARGUS_DATABASE_URL: "postgres://argus_runtime:runtime-sentinel@127.0.0.1:5432/other",
    }, local.root);
    const maintenanceDeploymentMismatch = localDevelopmentEnvironment("backend", {
      ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: "other-deployment",
    }, local.root);
    writeFileSync(join(local.root, "backend", ".env"),
      readFileSync(join(local.root, "backend", ".env"), "utf8")
        .replace("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev",
          "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=other-deployment"));
    const backendDeploymentMismatch = localDevelopmentEnvironment("frontend", {}, local.root);
    writeFileSync(join(local.root, "backend", ".env"),
      readFileSync(join(local.root, "backend", ".env"), "utf8")
        .replace("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=other-deployment",
          "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev"));
    writeFileSync(join(local.root, "frontend", ".env"),
      readFileSync(join(local.root, "frontend", ".env"), "utf8")
        .replace("ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=local-dev",
          "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT=other-deployment"));
    const frontendDeploymentMismatch = localDevelopmentEnvironment("frontend", {}, local.root);
    const disabled = localDevelopmentEnvironment("backend", {
      ARGUS_OPERATIONAL_HEALTH_ENABLED: "false",
    }, local.root);
    assert.equal(remote.ARGUS_OPERATIONAL_HEALTH_LOCAL_DATABASE_MATCH, "false");
    assert.equal(remote.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
    assert.equal(databaseMismatch.ARGUS_OPERATIONAL_HEALTH_LOCAL_DATABASE_MATCH, "false");
    assert.equal(databaseMismatch.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
    assert.equal(maintenanceDeploymentMismatch.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
    assert.equal(backendDeploymentMismatch.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
    assert.equal(frontendDeploymentMismatch.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
    assert.equal(disabled.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
  } finally {
    local.close();
  }
});

test("one reservation per actual serving spawn, with distinct grants and no grant in arguments or output", async () => {
  const calls = [];
  const output = [];
  let issue = 0;
  const start = (_command, args, options) => {
    calls.push({ args, ...options });
    if (args.includes("reserve-launch")) {
      const next = ++issue;
      return spawn(process.execPath, ["-e", `process.stdout.write(${JSON.stringify(JSON.stringify(wireGrant(next === 1 ? "A" : "B", next)))})`], options);
    }
    const expected = issue === 1 ? "A" : "B";
    return spawn(process.execPath, ["-e", `
      if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF !== "${expected.repeat(43)}" ||
          Object.values(process.env).includes("maintenance-url-sentinel")) process.exit(3);
    `], options);
  };
  const options = { present: () => true, start, warn: (value) => output.push(value) };
  assert.equal(await supervise(["backend", "backend-1", "4321"], keys, new AbortController().signal, options), 0);
  assert.equal(await supervise(["frontend", "frontend-1", "4322"], keys, new AbortController().signal, options), 0);
  assert.equal(calls.length, 4);
  assert.deepEqual(calls.filter(({ args }) => args.includes("reserve-launch")).map(({ args }) => args.slice(-2)), [
    ["backend", "backend-1"], ["frontend", "frontend-1"],
  ]);
  assert.deepEqual(output, []);
  assert.equal(calls[3].args.includes("build"), false);
  assert.equal(JSON.stringify(calls.map((call) => call.args)).includes("A".repeat(43)), false);
});

test("withheld and refused reservations start the serving child without proof or retries", async () => {
  for (const source of [keys, { ...keys, ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "" }]) {
    let reservations = 0;
    const messages = [];
    const start = (_command, args, options) => {
      if (args.includes("reserve-launch")) {
        reservations++;
        return spawn(process.execPath, ["-e", `process.stdout.write("synthetic-secret-output"); process.exitCode = 1`], options);
      }
      return spawn(process.execPath, ["-e", `if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION !== "0") process.exit(3)`], options);
    };
    const result = await supervise(["backend", "backend-1", "4321"], source, new AbortController().signal, {
      start, present: () => true, warn: (value) => messages.push(value),
    });
    assert.equal(result, 0);
    assert.equal(reservations, source === keys ? 1 : 0);
    assert.equal(messages.length, 1);
    assert.doesNotMatch(messages[0], /synthetic|sentinel/);
  }
  assert.equal(readGrant("not json"), null);
  assert.equal(readGrant(JSON.stringify(wireGrant()), Date.now() + 120_000), null);
});

test("ordinary local frontend development preserves the Next arguments and environment without launch proof", async () => {
  const calls = [];
  const environment = {
    ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH: "false",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "ambient-proof-sentinel",
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "maintenance-url-sentinel",
    ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: "ambient-credential-sentinel",
    ARGUS_DATABASE_URL: "runtime-db-sentinel",
    NODE_OPTIONS: "--enable-source-maps",
    UNRELATED_TOKEN: "unchanged-environment-sentinel",
  };
  const result = await superviseDefaultDevelopment(
    ["--webpack", "--port", "4555"],
    environment,
    new AbortController().signal,
    {
      present: () => true,
      start: (command, args, options) => {
        calls.push({ command, args, options });
        return spawn(process.execPath, ["-e", ""], options);
      },
    },
  );
  assert.equal(result, 0);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].command, process.execPath);
  assert.deepEqual(calls[0].args.slice(1), ["dev", "--webpack", "--port", "4555"]);
  assert.notEqual(calls[0].options.env, environment);
  assert.equal(calls[0].options.env.NODE_OPTIONS, environment.NODE_OPTIONS);
  assert.equal(calls[0].options.env.UNRELATED_TOKEN, environment.UNRELATED_TOKEN);
  assert.equal(calls[0].options.env.ARGUS_OPERATIONAL_HEALTH_ENABLED, "false");
  assert.equal(calls[0].options.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF, "disabled");
  assert.equal(calls[0].options.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION, "0");
  assert.equal(calls[0].options.env.ARGUS_OPERATIONAL_HEALTH_CREDENTIAL, "");
  assert.equal(calls[0].options.env.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL, "");
  assert.equal(calls[0].options.env.ARGUS_DATABASE_URL, "");
  assert.ok(calls[0].options.cwd.endsWith("/frontend"));
});

test("local backend and Next development servers get separate one-boot grants", async () => {
  const local = localSettings();
  try {
    const calls = [];
    const output = [];
    let issue = 0;
    const start = (command, args, options) => {
      calls.push({ command, args, env: options.env });
      if (args.includes("reserve-launch")) {
        issue++;
        const grant = wireGrant(issue === 1 ? "B" : "C", issue);
        return spawn(process.execPath, [
          "-e",
          `process.stdout.write(${JSON.stringify(JSON.stringify(grant))})`,
        ], options);
      }
      const expectedProof = issue === 1 ? "B".repeat(43) : "C".repeat(43);
      return spawn(process.execPath, [
        "-e",
        `if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF !== ${JSON.stringify(expectedProof)} || ` +
          `Object.values(process.env).includes("maintenance-sentinel")) process.exit(3);`,
      ], options);
    };
    const options = { start, present: () => true, warn: (message) => output.push(message) };
    const processEnvironment = { PATH: "/synthetic/bin", HOME: "/synthetic/home" };
    const backend = localDevelopmentEnvironment("backend", processEnvironment, local.root);
    const frontend = localDevelopmentEnvironment("frontend", processEnvironment, local.root);
    assert.equal(await superviseDevelopment(
      "backend",
      "/build/argus.Server.dll",
      [],
      backend,
      new AbortController().signal,
      options,
    ), 0);
    assert.equal(await superviseDevelopment(
      "frontend",
      undefined,
      [],
      frontend,
      new AbortController().signal,
      options,
    ), 0);

    const serving = calls.filter(({ args }) => !args.includes("reserve-launch"));
    assert.equal(calls.filter(({ args }) => args.includes("reserve-launch")).length, 2);
    assert.equal(serving[0].command, "dotnet");
    assert.deepEqual(serving[0].args, ["/build/argus.Server.dll"]);
    assert.equal(serving[0].env.ARGUS_OPERATIONAL_HEALTH_INSTANCE, "backend-local");
    assert.equal(serving[0].env.PATH, processEnvironment.PATH);
    assert.equal(serving[1].args[1], "dev");
    assert.deepEqual(serving[1].args.slice(2, 6), ["-H", "127.0.0.1", "-p", "3000"]);
    assert.equal(serving[1].env.ARGUS_OPERATIONAL_HEALTH_INSTANCE, "frontend-local");
    assert.equal(serving[1].env.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN, "http://127.0.0.1:3000");
    assert.equal(serving[1].env.PATH, processEnvironment.PATH);
    assert.equal(serving[1].env.ARGUS_DATABASE_URL, undefined);
    assert.equal(JSON.stringify(calls.map(({ args }) => args)).includes("B".repeat(43)), false);
    assert.doesNotMatch(JSON.stringify(calls.map(({ args }) => args)), /maintenance-sentinel|runtime-sentinel/);
    assert.deepEqual(output, []);
  } finally {
    local.close();
  }
});

test("a local frontend port override is included in the ping origin and grant", async () => {
  const local = localSettings();
  try {
    const calls = [];
    let reservation = 0;
    const source = localDevelopmentEnvironment("frontend", { PORT: "3100" }, local.root);
    const result = await superviseDevelopment(
      "frontend",
      undefined,
      ["--port=3200"],
      source,
      new AbortController().signal,
      {
        present: () => true,
        start: (command, args, options) => {
          calls.push({ command, args, env: options.env });
          if (args.includes("reserve-launch")) {
            reservation++;
            const grant = wireGrant("D");
            return spawn(process.execPath, [
              "-e",
              `process.stdout.write(${JSON.stringify(JSON.stringify(grant))})`,
            ], options);
          }
          return spawn(process.execPath, ["-e", ""], options);
        },
      },
    );
    assert.equal(result, 0);
    const serving = calls.find(({ args }) => !args.includes("reserve-launch"));
    assert.deepEqual(serving.args.slice(2, 6), ["-H", "127.0.0.1", "-p", "3200"]);
    assert.equal(serving.env.ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN, "http://127.0.0.1:3200");
    assert.equal(reservation, 1);
  } finally {
    local.close();
  }
});

test("a non-loopback frontend hostname disables reservation and starts without proof", async () => {
  const local = localSettings();
  try {
    const calls = [];
    const warnings = [];
    const start = (command, args, options) => {
      calls.push({ command, args, env: options.env });
      if (args.includes("reserve-launch")) {
        return spawn(process.execPath, ["-e", "process.exitCode = 1"], options);
      }
      return spawn(process.execPath, [
        "-e",
        `if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF !== "disabled" || ` +
          `Object.values(process.env).includes("maintenance-sentinel")) process.exit(3);`,
      ], options);
    };
    const source = localDevelopmentEnvironment("frontend", {}, local.root);
    assert.equal(await superviseDevelopment(
      "frontend",
      undefined,
      ["--hostname=0.0.0.0"],
      source,
      new AbortController().signal,
      {
        start,
        present: () => true,
        warn: (message) => warnings.push(message),
      },
    ), 0);
    assert.equal(calls.filter(({ args }) => args.includes("reserve-launch")).length, 0);
    const serving = calls.find(({ args }) => !args.includes("reserve-launch"));
    assert.deepEqual(serving.args.slice(2, 6), ["-H", "0.0.0.0", "-p", "3000"]);
    assert.equal(serving.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION, "0");
    assert.equal(warnings.length, 1);
    assert.doesNotMatch(warnings[0], /sentinel|credential|database/);
  } finally {
    local.close();
  }
});

test("a refused local development reservation starts the server once without producer authority", async () => {
  const local = localSettings();
  try {
    const calls = [];
    const warnings = [];
    const start = (command, args, options) => {
      calls.push({ command, args, env: options.env });
      if (args.includes("reserve-launch")) {
        return spawn(process.execPath, [
          "-e",
          "process.stdout.write('synthetic-proof-output'); process.exitCode = 1;",
        ], options);
      }
      return spawn(process.execPath, [
        "-e",
        `if (process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF !== "disabled" || ` +
          `process.env.ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION !== "0" || ` +
          `Object.values(process.env).includes("maintenance-sentinel")) process.exit(3);`,
      ], options);
    };
    const source = localDevelopmentEnvironment("frontend", {}, local.root);
    assert.equal(await superviseDevelopment(
      "frontend",
      undefined,
      [],
      source,
      new AbortController().signal,
      {
        start,
        present: () => true,
        warn: (message) => warnings.push(message),
      },
    ), 0);
    assert.equal(calls.filter(({ args }) => args.includes("reserve-launch")).length, 1);
    assert.equal(calls.filter(({ args }) => !args.includes("reserve-launch")).length, 1);
    assert.equal(warnings.length, 1);
    assert.doesNotMatch(warnings[0], /synthetic|sentinel|credential|database/);
  } finally {
    local.close();
  }
});
