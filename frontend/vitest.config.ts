import path from "node:path";

import react from "@vitejs/plugin-react";
import { defineConfig } from "vitest/config";

export default defineConfig({
  plugins: [react()],
  test: {
    environment: "jsdom",
    server: {
      deps: {
        inline: ["next-auth", "@auth/core"],
      },
    },
    environmentOptions: {
      jsdom: {
        url: "http://127.0.0.1:3100",
      },
    },
    exclude: [
      "tests/e2e/**",
      "tests/operational-health-e2e/**",
      "node_modules/**",
      "dist/**",
      ".next/**",
    ],
    setupFiles: ["./vitest.setup.ts"],
    css: false,
  },
  resolve: {
    alias: {
      "@": path.resolve(__dirname, "./src"),
      "next/server": path.resolve(__dirname, "./node_modules/next/server.js"),
    },
  },
});
