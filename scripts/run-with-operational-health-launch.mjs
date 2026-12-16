import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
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
const backendDevelopmentSettings = [...sharedRuntime, "PORT", "HOST", "DATABASE_URL",
  "OPERATIONAL_HEALTH_INSTANCE", "OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS"];
const frontendDevelopmentSettings = [...sharedRuntime, "BACKEND_URL", "AUTH_SECRET", "AUTH_TRUST_HOST",
  "OPERATIONAL_HEALTH_INSTANCE", "OPERATIONAL_HEALTH_COLLECTOR_ORIGIN", "OPERATIONAL_HEALTH_CREDENTIAL"];
const localDatabaseHosts = new Set(["127.0.0.1", "localhost", "[::1]"]);
const localBindHosts = new Set(["127.0.0.1", "localhost", "::1", "[::1]"]);

function pick(source, keys) {
  return Object.fromEntries(keys.filter((key) => typeof source[key] === "string").map((key) => [key, source[key]]));
}

export function childEnvironments(source, service, instance, port, grant) {
  const base = pick(source, processEnv);
  const maintenanceUrl = source.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL;
  const maintenanceDeployment =
    source.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DEPLOYMENT ?? source.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT;
  const maintenance = {
    ...base,
    ...(maintenanceDeployment ? { ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: maintenanceDeployment } : {}),
    ...(maintenanceUrl ? { ARGUS_DATABASE_URL: maintenanceUrl } : {}),
  };
  const runtime = {
    ...base,
    ...pick(source, [...sharedRuntime, ...(service === "backend" ? backendRuntime : frontendRuntime)].map((key) => `ARGUS_${key}`)),
    ...(instance ? { ARGUS_OPERATIONAL_HEALTH_INSTANCE: instance } : {}),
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

function localEnvironmentValues(path, keys) {
  if (!existsSync(path)) return {};
  const allowed = new Set(keys);
  const values = {};
  for (const line of readFileSync(path, "utf8").split(/\r?\n/)) {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("#")) continue;
    const separator = trimmed.indexOf("=");
    if (separator <= 0) continue;
    const key = trimmed.slice(0, separator).trim();
    if (allowed.has(key)) values[key] = trimmed.slice(separator + 1).trim();
  }
  return values;
}

function mergeLocalSettings(path, keys, environment) {
  return {
    ...localEnvironmentValues(path, keys),
    ...pick(environment, keys),
  };
}

function databaseAddress(value) {
  try {
    const url = new URL(value ?? "");
    const database = decodeURIComponent(url.pathname.slice(1));
    if (!["postgres:", "postgresql:"].includes(url.protocol) ||
        !localDatabaseHosts.has(url.hostname) || !database) return null;
    return {
      host: url.hostname,
      port: url.port || "5432",
      database,
    };
  } catch {
    return null;
  }
}

function sameLocalDatabase(runtimeUrl, maintenanceUrl) {
  const runtime = databaseAddress(runtimeUrl);
  const maintenance = databaseAddress(maintenanceUrl);
  return runtime !== null && maintenance !== null &&
    runtime.host === maintenance.host &&
    runtime.port === maintenance.port &&
    runtime.database === maintenance.database;
}

/**
 * Reads only local development launch settings. The maintenance URL is read
 * from the maintenance file by the supervisor and is never copied to a serving
 * process. Runtime services keep reading their own normal .env files.
 */
export function localDevelopmentEnvironment(
  service,
  environment = process.env,
  root = resolve(fileURLToPath(new URL("..", import.meta.url))),
) {
  if (!["backend", "frontend"].includes(service)) throw new Error("invalid development service");

  const backendPath = resolve(root, "backend");
  const frontendPath = resolve(root, "frontend");
  const backend = mergeLocalSettings(
    resolve(backendPath, ".env"),
    backendDevelopmentSettings.map((key) => `ARGUS_${key}`),
    environment,
  );
  const frontend = mergeLocalSettings(
    resolve(frontendPath, ".env"),
    frontendDevelopmentSettings.map((key) => `ARGUS_${key}`),
    environment,
  );
  const maintenanceFile = localEnvironmentValues(
    resolve(backendPath, ".env.maintenance"),
    ["ARGUS_DATABASE_URL", "ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT"],
  );
  const maintenanceUrl = environment.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL ??
    maintenanceFile.ARGUS_DATABASE_URL;
  const maintenanceDeployment = environment.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DEPLOYMENT ??
    environment.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT ??
    backend.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT;
  const maintenanceDeploymentFile = maintenanceFile.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT;
  const databaseMatches = sameLocalDatabase(backend.ARGUS_DATABASE_URL, maintenanceUrl);
  const deploymentMatches =
    typeof maintenanceDeployment === "string" &&
    backend.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT === maintenanceDeployment &&
    (!maintenanceDeploymentFile || maintenanceDeploymentFile === maintenanceDeployment) &&
    (service === "backend" ||
      (typeof frontend.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT === "string" &&
        frontend.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT === maintenanceDeployment));
  const backendEnabled = /^true$/i.test(backend.ARGUS_OPERATIONAL_HEALTH_ENABLED ?? "");
  const frontendEnabled = /^true$/i.test(frontend.ARGUS_OPERATIONAL_HEALTH_ENABLED ?? "");
  const serviceSettings = service === "backend" ? backend : frontend;
  const telemetryEnabled = service === "backend"
    ? backendEnabled && deploymentMatches && databaseMatches
    : backendEnabled && frontendEnabled && deploymentMatches && databaseMatches;

  return {
    ...pick(environment, processEnv),
    ...serviceSettings,
    ARGUS_OPERATIONAL_HEALTH_ENABLED: telemetryEnabled ? "true" : "false",
    ARGUS_OPERATIONAL_HEALTH_REQUESTED: backendEnabled || frontendEnabled ? "true" : "false",
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: maintenanceUrl,
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DEPLOYMENT: maintenanceDeployment,
    ARGUS_OPERATIONAL_HEALTH_RUNTIME_DATABASE_URL: backend.ARGUS_DATABASE_URL,
    ARGUS_OPERATIONAL_HEALTH_LOCAL_DATABASE_MATCH: databaseMatches ? "true" : "false",
    ...(service === "frontend" && typeof environment.PORT === "string"
      ? { ARGUS_OPERATIONAL_HEALTH_FRONTEND_PORT: environment.PORT }
      : {}),
  };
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

function waitForServingProcess(child, signal, warn) {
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

function defaultDevelopmentEnvironment(environment) {
  return {
    ...environment,
    ARGUS_DATABASE_URL: "",
    ARGUS_MAINTENANCE_DATABASE_URL: "",
    ARGUS_MIGRATOR_DATABASE_URL: "",
    ARGUS_ADMIN_DATABASE_URL: "",
    ARGUS_TEST_DATABASE_URL: "",
    ARGUS_OPERATIONAL_HEALTH_ENABLED: "false",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_GENERATION: "0",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_EPOCH: "00000000-0000-0000-0000-000000000000",
    ARGUS_OPERATIONAL_HEALTH_LAUNCH_PROOF: "disabled",
    ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT: "",
    ARGUS_OPERATIONAL_HEALTH_INSTANCE: "",
    ARGUS_OPERATIONAL_HEALTH_COLLECTOR_ORIGIN: "",
    ARGUS_OPERATIONAL_HEALTH_CREDENTIAL: "",
    ARGUS_OPERATIONAL_HEALTH_PING_ORIGIN: "",
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL: "",
    ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DEPLOYMENT: "",
    ARGUS_OPERATIONAL_HEALTH_RUNTIME_DATABASE_URL: "",
    ARGUS_OPERATIONAL_HEALTH_FRONTEND_CREDENTIALS: "",
    ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH: "",
  };
}

export async function superviseDefaultDevelopment(nextArguments, environment, signal, {
  start = spawn,
  present = existsSync,
  warn = console.error,
} = {}) {
  const nextBin = resolve(root, "frontend/node_modules/next/dist/bin/next");
  if (!present(nextBin)) throw new Error("development serving artifact unavailable");

  const child = start(process.execPath, [nextBin, "dev", ...nextArguments], {
    cwd: resolve(root, "frontend"),
    env: defaultDevelopmentEnvironment(environment),
    stdio: "inherit",
    windowsHide: true,
  });
  return waitForServingProcess(child, signal, warn);
}

export async function superviseDevelopment(service, assemblyArgument, nextArguments, source, signal, {
  start = spawn,
  present = existsSync,
  warn = console.error,
} = {}) {
  if (!["backend", "frontend"].includes(service) || (service === "backend" && nextArguments.length > 0)) {
    throw new Error("invalid development launch arguments");
  }

  const backend = service === "backend";
  const nextBin = resolve(root, "frontend/node_modules/next/dist/bin/next");
  const assembly = resolve(root, assemblyArgument ??
    "backend/bin/Debug/net10.0/argus.Server.dll");
  let configuredPort = backend
    ? Number(source.ARGUS_PORT ?? 3001)
    : Number(source.ARGUS_OPERATIONAL_HEALTH_FRONTEND_PORT ?? 3000);
  const forwardedNextArguments = [];
  const hostOverrides = [];
  let hostOverride;
  if (!backend) {
    for (let index = 0; index < nextArguments.length; index++) {
      const argument = nextArguments[index];
      if (argument === "-p" || argument === "--port") {
        const value = nextArguments[++index];
        if (value === undefined || !/^[0-9]{1,5}$/.test(value)) {
          throw new Error("invalid development port");
        }
        configuredPort = Number(value);
      } else if (argument.startsWith("--port=")) {
        const value = argument.slice("--port=".length);
        if (!/^[0-9]{1,5}$/.test(value)) throw new Error("invalid development port");
        configuredPort = Number(value);
      } else if (argument === "-H" || argument === "--hostname") {
        hostOverride = nextArguments[++index];
        if (hostOverride === undefined) throw new Error("invalid development hostname");
        hostOverrides.push(hostOverride);
      } else if (argument.startsWith("--hostname=") || argument.startsWith("-H=")) {
        hostOverride = argument.slice(argument.indexOf("=") + 1);
        if (!hostOverride) throw new Error("invalid development hostname");
        hostOverrides.push(hostOverride);
      } else {
        forwardedNextArguments.push(argument);
      }
    }
  }
  if (!Number.isInteger(configuredPort) || configuredPort < 1 || configuredPort > 65535) {
    throw new Error("invalid development port");
  }
  if (backend ? !present(assembly) : !present(nextBin)) {
    throw new Error("development serving artifact unavailable");
  }

  const instance = source.ARGUS_OPERATIONAL_HEALTH_INSTANCE;
  const { maintenance } = childEnvironments(source, service, instance, configuredPort);
  const maintenanceUrl = source.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DATABASE_URL;
  const runtimeDatabaseUrl = source.ARGUS_OPERATIONAL_HEALTH_RUNTIME_DATABASE_URL ??
    (backend ? source.ARGUS_DATABASE_URL : undefined);
  const sameDatabase = sameLocalDatabase(runtimeDatabaseUrl, maintenanceUrl);
  const runtimeDeployment = source.ARGUS_OPERATIONAL_HEALTH_DEPLOYMENT;
  const maintenanceDeployment = source.ARGUS_OPERATIONAL_HEALTH_MAINTENANCE_DEPLOYMENT ??
    runtimeDeployment;
  const hostAllowsTelemetry = hostOverrides.every((host) => localBindHosts.has(host));
  let grant = null;
  const canReserve =
    /^true$/i.test(source.ARGUS_OPERATIONAL_HEALTH_ENABLED ?? "") &&
    /^[A-Za-z0-9_.-]{1,128}$/.test(instance ?? "") &&
    /^[A-Za-z0-9_.-]{1,128}$/.test(runtimeDeployment ?? "") &&
    runtimeDeployment === maintenanceDeployment &&
    maintenanceUrl &&
    sameDatabase &&
    hostAllowsTelemetry;
  if (!signal.aborted && canReserve && present(assembly)) {
    grant = await reserve(
      assembly,
      service,
      instance,
      maintenance,
      signal,
      start,
    );
  }
  if (signal.aborted) return 1;
  if (!grant && /^true$/i.test(source.ARGUS_OPERATIONAL_HEALTH_REQUESTED ??
      source.ARGUS_OPERATIONAL_HEALTH_ENABLED ?? "")) {
    warn("Operational-health launch unavailable; starting without producer authority.");
  }

  const { runtime } = childEnvironments(source, service, instance, configuredPort, grant);
  const executable = backend
    ? (runtime.DOTNET_ROOT ? resolve(runtime.DOTNET_ROOT, "dotnet") : "dotnet")
    : process.execPath;
  const servingArgs = backend
    ? [assembly]
    : [nextBin, "dev", "-H", hostOverride ?? "127.0.0.1", "-p", String(configuredPort), ...forwardedNextArguments];
  const child = start(executable, servingArgs, {
    cwd: resolve(root, service),
    env: runtime,
    stdio: "inherit",
    windowsHide: true,
  });
  return waitForServingProcess(child, signal, warn);
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  const shutdown = new AbortController();
  const stop = () => shutdown.abort();
  process.once("SIGINT", stop);
  process.once("SIGTERM", stop);
  try {
    const args = process.argv.slice(2);
    if (args[0] === "--dev") {
      const service = args[1];
      if (!/^true$/i.test(process.env.ARGUS_OPERATIONAL_HEALTH_DEV_LAUNCH ?? "")) {
        if (service !== "frontend") {
          throw new Error("development launch is not enabled");
        }
        process.exitCode = await superviseDefaultDevelopment(
          args.slice(2),
          process.env,
          shutdown.signal,
        );
      } else {
        const source = localDevelopmentEnvironment(service, process.env);
        const assemblyArgument = service === "backend" ? args[2] : undefined;
        const nextArguments = service === "frontend" ? args.slice(2) : [];
        process.exitCode = await superviseDevelopment(
          service,
          assemblyArgument,
          nextArguments,
          source,
          shutdown.signal,
        );
      }
    } else {
      process.exitCode = await supervise(args, process.env, shutdown.signal);
    }
  } catch {
    console.error("Operational-health launcher did not start the server. Usage: <backend|frontend> <instance> <port> [prebuilt backend assembly] or --dev <backend|frontend> [backend assembly]");
    process.exitCode = 1;
  } finally {
    process.removeListener("SIGINT", stop);
    process.removeListener("SIGTERM", stop);
  }
}
