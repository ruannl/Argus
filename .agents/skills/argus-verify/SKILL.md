---
name: argus-verify
description: Select and run Argus verification for backend, frontend, or cross-stack changes, including PostgreSQL isolation and Playwright checks.
---

The Verification section of [AGENTS.md](../../../AGENTS.md) lists the full pre-push suite. Use the affected project and behavior to choose earlier focused checks.

- For a pure backend change, select relevant database-free tests with `dotnet test tests/argus.Server.Tests --filter <expression> -warnaserror` from `backend/`. Read the test class first. A class using the API test base or PostgreSQL needs the isolation database.
- During implementation and correction, run only the focused filter. Do not run the full backend suite after each change; reserve the full default suite for pre-publication, push, pull request, or CI.
- Run PostgreSQL-backed tests with `node scripts/run-backend-tests.mjs` from the repository root; it provisions a fresh Docker cluster and the test harness verifies its identity. Pass any `--filter` to that launcher. Never use a configured URL, a development or production cluster, or the development bootstrap to provision an isolation-test target.
- The default backend run excludes tests marked `Category=Performance`. Run `node scripts/run-backend-tests.mjs --filter "Category=Performance"` when the change affects bulk import, large transaction queries, or migration performance.
- For frontend logic and components, run `npm run format:check`, `npm run lint`, and `npm run test` from `frontend/`. Include the production build for App Router, configuration, or server-only changes. Use `npm run test:e2e` for browser flows with Chromium installed. Playwright builds and serves the app itself.
- For a bug fix, verify the regression fails against the old behavior and passes with the fix where feasible. Report the exact checks run and any prerequisites that blocked coverage.
