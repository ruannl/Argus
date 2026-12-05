import assert from "node:assert/strict";
import { test } from "node:test";
import { runBackendTests } from "./run-backend-tests.mjs";

const containerId = "c".repeat(64);
const target = "127.0.0.1:35432";

async function fixture({ port = target, testStatus = 0, unexpectedCluster = false, interrupt = false } = {}) {
  const calls = [];
  let name;
  const stop = new AbortController();
  const spawnSync = (command, args, options) => {
    calls.push({ command, args, options });
    if (args[0] === "run") name = args.at(-1).slice("cluster_name=".length);
    const reportedName = unexpectedCluster ? `argus_test_${"0".repeat(32)}` : name;
    const stdout = { run: containerId, port, exec: `argus_test|7343816240140989973|${reportedName}` }[args[0]];
    return { status: 0, stdout };
  };
  const result = await runBackendTests({
    spawnSync,
    runDotnet: async (args, options) => {
      calls.push({ command: "dotnet", args, options });
      if (interrupt) stop.abort();
      return testStatus;
    },
    signal: stop.signal,
    env: {
      PATH: "/usr/bin",
      ARGUS_TEST_DATABASE_URL: "postgres://postgres:do-not-use@127.0.0.1:5432/argus_test",
      ARGUS_TEST_CLUSTER_ID: "1111111111111111111",
      ARGUS_API_SECRET: "do-not-use",
    },
    args: ["--filter", "FullyQualifiedName~AccountContractTests"],
  });
  return { result, calls };
}

test("ignores inherited credentials and uses only the new, loopback-published disposable cluster", async () => {
  const { result, calls } = await fixture();
  assert.equal(result.ok, true);
  const [start, port, probe, child, cleanup] = calls;
  assert.equal(start.command, "docker");
  assert.deepEqual(start.args.slice(0, 3), ["run", "--detach", "--rm"]);
  assert.ok(start.args.includes("127.0.0.1::5432"));
  assert.ok(start.args.includes("/var/lib/postgresql/data"));
  assert.ok(start.args.includes("--tmpfs"));
  assert.ok(start.args.includes("postgres:16"));
  assert.deepEqual(port.args, ["port", containerId, "5432/tcp"]);
  assert.equal(probe.args[1], containerId);
  assert.match(probe.args.at(-1), /pg_control_system/);
  assert.equal(child.command, "dotnet");
  assert.deepEqual(child.args, [
    "test", "tests/argus.Server.Tests", "-warnaserror",
    "--filter", "FullyQualifiedName~AccountContractTests",
  ]);
  assert.match(child.options.env.ARGUS_TEST_DATABASE_URL,
    /^postgres:\/\/postgres:[a-f0-9]{64}@127\.0\.0\.1:35432\/argus_test\?sslmode=disable$/);
  assert.equal(child.options.env.ARGUS_TEST_CLUSTER_ID, "7343816240140989973");
  assert.match(child.options.env.ARGUS_TEST_CLUSTER_NAME, /^argus_test_[a-f0-9]{32}$/);
  assert.equal(start.args.at(-1), `cluster_name=${child.options.env.ARGUS_TEST_CLUSTER_NAME}`);
  assert.equal(child.options.env.ARGUS_API_SECRET, undefined);
  assert.equal(child.options.env.PATH, "/usr/bin");
  assert.deepEqual(cleanup.args, ["rm", "-f", containerId]);
});

test("rejects an unexpected port binding before starting dotnet and removes only the new container", async () => {
  const { result, calls } = await fixture({ port: "0.0.0.0:35432" });
  assert.equal(result.ok, false);
  assert.equal(calls.some((call) => call.command === "dotnet"), false);
  assert.deepEqual(calls.at(-1).args, ["rm", "-f", containerId]);
});

test("removes the new container even when tests fail", async () => {
  const { result, calls } = await fixture({ testStatus: 1 });
  assert.equal(result.ok, false);
  assert.deepEqual(calls.at(-1).args, ["rm", "-f", containerId]);
});

test("does not launch tests when the database name matches but the cluster does not", async () => {
  const { result, calls } = await fixture({ unexpectedCluster: true });
  assert.equal(result.ok, false);
  assert.equal(calls.some((call) => call.command === "dotnet"), false);
  assert.deepEqual(calls.at(-1).args, ["rm", "-f", containerId]);
});

test("removes the new container after the test child is interrupted", async () => {
  const { result, calls } = await fixture({ interrupt: true });
  assert.equal(result.ok, false);
  assert.match(result.message, /interrupted/);
  assert.deepEqual(calls.at(-1).args, ["rm", "-f", containerId]);
});
