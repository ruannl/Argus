#!/usr/bin/env node
/**
 * Run backend tests in a new PostgreSQL cluster. Never consume a configured
 * database URL: fixture SQL can change cluster-wide roles.
 */
import { spawn, spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import path from "node:path";
import { fileURLToPath } from "node:url";

function select(env, keys) {
  return Object.fromEntries(keys.filter((key) => env[key] !== undefined).map((key) => [key, env[key]]));
}

function runDotnet(args, options) {
  return new Promise((resolve) => {
    const child = spawn("dotnet", args, options);
    // "close" follows both an ordinary exit and a spawn/abort error.
    child.on("error", () => {});
    child.once("close", (status) => resolve(status));
  });
}

export async function runBackendTests(options = {}) {
  const runDocker = options.spawnSync ?? spawnSync;
  const runTests = options.runDotnet ?? runDotnet;
  const root = options.root ?? path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
  const env = options.env ?? process.env;
  const args = options.args ?? process.argv.slice(2);
  const base = select(env, ["PATH", "HOME", "USER", "TMPDIR", "TEMP", "TMP", "LANG", "LC_ALL", "SystemRoot", "USERPROFILE"]);
  const password = randomBytes(32).toString("hex");
  const clusterName = `argus_test_${randomBytes(16).toString("hex")}`;
  const dockerEnv = {
    ...base,
    ...select(env, ["DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_CONFIG", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH"]),
  };
  const docker = (args, extra = {}) => runDocker("docker", args, { env: dockerEnv, encoding: "utf8", ...extra });
  const fail = (message) => ({ ok: false, message: `error: ${message}` });

  // The name is per-run random, so cleanup by name can only remove the
  // container this invocation owns, even when Docker created it but the
  // launch result was lost or the process was interrupted mid-launch.
  let cleanupTarget = clusterName;
  let launched = false;
  let result;
  let cleanedUp = false;
  try {
    const started = docker([
      "run", "--detach", "--rm", "--name", clusterName, "--publish", "127.0.0.1::5432",
      "--tmpfs", "/var/lib/postgresql/data",
      "-e", "POSTGRES_USER=postgres", "-e", "POSTGRES_DB=argus_test", "-e", "POSTGRES_PASSWORD",
      "postgres:16", "-c", `cluster_name=${clusterName}`,
    ], { env: { ...dockerEnv, POSTGRES_PASSWORD: password } });
    const id = started.stdout?.trim();
    if (started.status !== 0 || !/^[0-9a-f]{64}$/.test(id ?? "")) {
      result = fail(`could not start a disposable PostgreSQL 16 container; check Docker and remove ${clusterName} if it exists`);
    } else {
      launched = true;
      cleanupTarget = id;
      result = await runInCluster(id);
    }
  } finally {
    const removed = docker(["rm", "-f", cleanupTarget], { timeout: 15_000 }).status === 0;
    // A launch that never succeeded cannot own a container; a failed removal
    // there is not a cleanup failure, so keep the original start error.
    cleanedUp = !launched || removed;
  }

  if (launched && !cleanedUp) {
    return fail(`could not remove disposable container ${cleanupTarget}; remove that container before retrying`);
  }
  return result;

  async function runInCluster(id) {
    const port = docker(["port", id, "5432/tcp"]);
    const binding = /^127\.0\.0\.1:([1-9][0-9]{0,4})$/.exec(port.stdout?.trim() ?? "");
    if (port.status !== 0 || !binding || Number(binding[1]) > 65535) {
      return fail("the disposable PostgreSQL container has no verified loopback binding");
    }

    // Probe via the container ID, not via any URL. A TCP readiness check
    // excludes the temporary socket-only postmaster used during initdb.
    const probe = docker([
      "exec", id, "sh", "-ec",
      'for i in $(seq 1 60); do pg_isready -q -h 127.0.0.1 -U postgres -d argus_test && ' +
        'PGPASSWORD="$POSTGRES_PASSWORD" exec psql -XAt -v ON_ERROR_STOP=1 -h 127.0.0.1 -U postgres -d argus_test -c "$1"; ' +
        'sleep 1; done; exit 1',
      "argus-cluster-probe",
      "SELECT current_database(), system_identifier, current_setting('cluster_name') FROM pg_catalog.pg_control_system()",
    ], { timeout: 70_000 });
    const identity = /^argus_test\|([0-9]{1,20})\|(argus_test_[a-f0-9]{32})$/.exec(probe.stdout?.trim() ?? "");
    if (probe.status !== 0 || !identity || identity[2] !== clusterName) {
      return fail("could not verify the disposable PostgreSQL cluster identity");
    }

    const status = await runTests(["test", "tests/argus.Server.Tests", "-warnaserror", ...args], {
      cwd: path.join(root, "backend"),
      env: {
        ...base,
        ...select(env, [
          "DOTNET_ROOT", "DOTNET_CLI_HOME", "NUGET_PACKAGES", "DOTNET_NOLOGO",
          "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_USE_POLLING_FILE_WATCHER",
          "ARGUS_BOOTSTRAP_HOST_INTEGRATION", "ARGUS_TEST_INSTALL_ROOT",
        ]),
        ARGUS_TEST_DATABASE_URL: `postgres://postgres:${password}@127.0.0.1:${binding[1]}/argus_test?sslmode=disable`,
        ARGUS_TEST_CLUSTER_ID: identity[1],
        ARGUS_TEST_CLUSTER_NAME: clusterName,
      },
      signal: options.signal,
      stdio: "inherit",
    });
    if (options.signal?.aborted) {
      return fail("disposable PostgreSQL test run interrupted");
    }
    return status === 0 ? { ok: true } : fail("dotnet test failed");
  }
}

const invoked = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (invoked) {
  const stop = new AbortController();
  const interrupt = () => stop.abort();
  process.once("SIGINT", interrupt);
  process.once("SIGTERM", interrupt);
  try {
    const result = await runBackendTests({ signal: stop.signal });
    if (!result.ok) {
      process.stderr.write(`${result.message}\n`);
      process.exitCode = 1;
    }
  } finally {
    process.off("SIGINT", interrupt);
    process.off("SIGTERM", interrupt);
  }
}
