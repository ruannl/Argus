import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const root = fileURLToPath(new URL("..", import.meta.url));
const processEnv = ["PATH", "HOME", "USERPROFILE", "SystemRoot", "TMP", "TEMP", "TMPDIR",
  "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "SSL_CERT_FILE", "SSL_CERT_DIR", "NODE_EXTRA_CA_CERTS"];
const sharedRuntime = ["API_SECRET", "FRONTEND_URL", "OPERATIONAL_HEALTH_ENABLED", "OPERATIONAL_HEALTH_DEPLOYMENT"];
const backendRuntime = ["DATABASE_URL", "RESEND_API_KEY", "RESEND_FROM", "LOG_LEVEL", "LOG_FORMAT",
  "BILLING_WEBHOOK_SECRET", "OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS"];
const frontendRuntime = ["BACKEND_URL", "AUTH_SECRET", "AUTH_TRUST_HOST",
  "OPERATIONAL_HEALTH_COLLECTOR_ORIGIN", "OPERATIONAL_HEALTH_CREDENTIAL"];

function pick(source, keys) {
  return Object.fromEntries(keys.filter((key) => typeof source[key] === "string").map((key) => [key, source[key]]));
}

export function childEnvironments(source, service, instance, port, grant) {
  const base = pick(source, processEnv);
  const maintenanceUrl = source.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL;
  const maintenance = {
    ...base,
    ...pick(source, ["ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT"]),
    ARGUS_DATABASE_URL: maintenanceUrl,
  };
  const runtime = {
    ...base,
    ...pick(source, [...sharedRuntime, ...(service === "backend" ? backendRuntime : frontendRuntime)].map((key) => `ARGUS_${key}`)),
    ARGUS_OPERATIONAL_HEALTH_INSTANCE: instance,
    ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN: `http://127.0.0.1:${port}`,
    // Explicit invalid values override any stale launch fact in a runtime .env.
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION: String(grant?.generation ?? 0),
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH: grant?.epoch ?? "00000000-0000-0000-0000-000000000000",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: grant?.proof ?? "disabled",
  };
  if (service === "backend") {
    runtime.ARGUS_PORT = String(port);
    runtime.ARGUS_HOST = "127.0.0.1";
    if (maintenanceUrl && runtime.ARGUS_DATABASE_URL === maintenanceUrl) {
      throw new Error("runtime must not use the maintenance URL");
    }
  }
  return { maintenance, runtime };
}

export function readGrant(output, now = Date.now()) {
  try {
    const value = JSON.parse(output);
    const expires = Date.parse(value.expires_at);
    if (!Number.isSafeInteger(value.generation) || value.generation <= 0 ||
        typeof value.epoch !== "string" || !/^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value.epoch) ||
        typeof value.proof !== "string" || !/^[A-Za-z0-9_-]{43}$/.test(value.proof) ||
        !Number.isFinite(expires) || expires <= now || expires > now + 120_000) {
      return null;
    }
    return { generation: value.generation, epoch: value.epoch, proof: value.proof };
  } catch {
    return null;
  }
}

async function reserve(assembly, service, instance, env, signal, start) {
  return new Promise((done) => {
    const child = start(env.DOTNET_ROOT ? resolve(env.DOTNET_ROOT, "dotnet") : "dotnet",
      [assembly, "operational-health", "reserve-launch", service, instance],
      { cwd: resolve(root, "backend"), env, stdio: ["ignore", "pipe", "ignore"], windowsHide: true });
    let output = "";
    let refused = false;
    const stop = () => {
      refused = true;
      child.kill("SIGKILL");
    };
    const timer = setTimeout(stop, 15_000);
    if (signal.aborted) stop();
    signal.addEventListener("abort", stop, { once: true });
    child.stdout.setEncoding("utf8").on("data", (chunk) => {
      if (refused || output.length + chunk.length > 2048) {
        stop();
      } else {
        output += chunk;
      }
    });
    child.on("error", () => { refused = true; });
    child.on("close", (code) => {
      clearTimeout(timer);
      signal.removeEventListener("abort", stop);
      done(!refused && code === 0 ? readGrant(output) : null);
    });
  });
}

export async function supervise(args, source, signal, { start = spawn, present = existsSync, warn = console.error } = {}) {
  const [service, instance, portText, assemblyArgument, ...extra] = args;
  const port = Number(portText);
  if (!["backend", "frontend"].includes(service) || !/^[A-Za-z0-9_.-]{1,128}$/.test(instance ?? "") ||
      !/^[0-9]{1,5}$/.test(portText ?? "") || port < 1 || port > 65535 || extra.length) {
    throw new Error("invalid launch arguments");
  }
  const assembly = resolve(root, assemblyArgument ?? "backend/bin/Release/net10.0/argus.Server.dll");
  const nextBin = resolve(root, "frontend/node_modules/next/dist/bin/next");
  if ((service === "backend" && !present(assembly)) ||
      (service === "frontend" && (!present(nextBin) || !present(resolve(root, "frontend/.next/BUILD_ID"))))) {
    throw new Error("serving artifact unavailable; build before launching");
  }
  const { maintenance } = childEnvironments(source, service, instance, port);
  let grant = null;
  if (!signal.aborted && /^true$/i.test(source.ARGUS_OPERATIONAL_HEALTH_ENABLED ?? "") &&
      /^[A-Za-z0-9_.-]{1,128}$/.test(maintenance.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT ?? "") &&
      maintenance.ARGUS_DATABASE_URL && present(assembly)) {
    grant = await reserve(assembly, service, instance, maintenance, signal, start);
  }
  if (signal.aborted) return 1;
  if (!grant) warn("Operational-health launch unavailable; starting without producer authority.");
  const { runtime } = childEnvironments(source, service, instance, port, grant);
  const backend = service === "backend";
  const executable = backend ? (runtime.DOTNET_ROOT ? resolve(runtime.DOTNET_ROOT, "dotnet") : "dotnet") : process.execPath;
  const child = start(executable, backend ? [assembly] : [nextBin, "start", "-H", "127.0.0.1", "-p", String(port)], {
    cwd: resolve(root, service),
    env: runtime,
    stdio: "inherit",
    windowsHide: true,
  });
  let killDeadline;
  const stop = () => {
    child.kill("SIGTERM");
    killDeadline = setTimeout(() => child.kill("SIGKILL"), 10_000);
  };
  signal.addEventListener("abort", stop, { once: true });
  if (signal.aborted) stop();
  return new Promise((done) => {
    let launchError = false;
    child.on("error", () => {
      launchError = true;
      warn("Serving process could not start.");
    });
    child.on("close", (code) => {
      clearTimeout(killDeadline);
      signal.removeEventListener("abort", stop);
      done(launchError ? 1 : code ?? 1);
    });
  });
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  const shutdown = new AbortController();
  const stop = () => shutdown.abort();
  process.once("SIGINT", stop);
  process.once("SIGTERM", stop);
  try {
    process.exitCode = await supervise(process.argv.slice(2), process.env, shutdown.signal);
  } catch {
    console.error("Operational-health launcher did not start the server. Usage: <backend|frontend> <instance> <port> [prebuilt backend assembly]");
    process.exitCode = 1;
  } finally {
    process.removeListener("SIGINT", stop);
    process.removeListener("SIGTERM", stop);
  }
}
