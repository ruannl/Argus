import { defineConfig, devices } from "@playwright/test";
import { promises as fs } from "node:fs";
import path from "node:path";

// The pinned runner writes error-context.md even with traces disabled.
// Suppress that write before it can serialize a filled form on a failure.
// This config runs only in the dedicated operational-health test processes.
const writeFile = fs.writeFile;
fs.writeFile = async (file, data, options) => {
  if (typeof file === "string" && path.basename(file) === "error-context.md") return;
  return writeFile(file, data, options);
};

/**
 * Real-composition operational-health browser checks. The runner owns the
 * disposable PostgreSQL cluster, both deployments and every serving process;
 * this config only drives a browser against the canonical loopback origin it
 * supplies. No fixture backend substitutes for the real one.
 */
export default defineConfig({
  testDir: "./tests/operational-health-e2e",
  testMatch: "*.spec.ts",
  timeout: 300_000,
  expect: {
    timeout: 20_000,
  },
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: "list",
  outputDir: process.env.ARGUS_OH_E2E_OUTPUT ?? "./test-results/operational-health",
  use: {
    baseURL: process.env.ARGUS_OH_E2E_BASE_URL ?? "http://127.0.0.1:3000",
    trace: "off",
    screenshot: "off",
    video: "off",
    ...devices["Desktop Chrome"],
    launchOptions: { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH },
  },
});
