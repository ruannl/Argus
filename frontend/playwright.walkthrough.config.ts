import { defineConfig, devices } from "@playwright/test";

/**
 * Real composition walkthrough: the operator-provided local frontend, ASP.NET
 * backend and isolated PostgreSQL are already running. This config starts no
 * fixture server and substitutes no backend.
 */
export default defineConfig({
  testDir: "./tests/e2e/walkthrough",
  testMatch: "*.spec.ts",
  timeout: 120_000,
  workers: 1,
  reporter: "list",
  use: {
    baseURL: process.env.ARGUS_WALKTHROUGH_BASE_URL ?? "http://127.0.0.1:3000",
    trace: "retain-on-failure",
    ...devices["Desktop Chrome"],
    launchOptions: { executablePath: process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH },
  },
});
