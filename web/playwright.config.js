// Playwright configuration for the one browser smoke test, e2e/smoke.spec.js ("SC-2 Data Entry workflow").
//
// The test drives the built client (web/dist, so `npm run build` comes first) served by the API this
// configuration starts, against the seeded EpiRehearsal database. The URLs and the API's environment come from
// e2e/support/env.js, which the spec and the SQL probe also read, so all three use one URL and one connection
// string.
//
// Loading this file throws only for an invalid E2E_BASE_URL and needs no database or connection variables.
// `npm run lint` lists the tests through scripts/test-lists.mjs without starting the web server or a browser.

import { defineConfig, devices } from '@playwright/test';
import { requireValidBaseURL, readinessURL, apiEnvironment } from './e2e/support/env.js';

const validBaseURL = requireValidBaseURL();

export default defineConfig({
  // Either testDir or testMatch alone limits discovery to e2e/smoke.spec.js.
  // Removing both makes Playwright try to load Vitest files under src/, which fails discovery.
  testDir: 'e2e',
  testMatch: '*.spec.js',

  // The smoke test writes rows and asserts on them through SQL, so it runs alone, once.
  fullyParallel: false,
  workers: 1,
  retries: 0,
  forbidOnly: true,

  // The HTML reporter serves its report on failure and would hang the unattended `npm run e2e`.
  reporter: 'list',

  // The P0 budget of the one test, which includes the first restore and compile of the file-based
  // e2e/support/sql-probe.cs. The spec extends it for its P1 steps.
  timeout: 300_000,
  expect: { timeout: 10_000 },

  use: {
    baseURL: validBaseURL,
    trace: 'retain-on-failure',
  },

  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],

  webServer: {
    // Runs from web/, the configuration's directory. `dotnet run --project` makes src/EpiInfo.Api the content
    // root, so appsettings.json and Client:DistPath (../../web/dist) resolve.
    command: 'dotnet run --project ../src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile',
    // An IPv4 literal, because `localhost` may resolve to ::1, where the loopback-bound API does not listen.
    // Playwright counts only 200 to 403 as ready, so the 503 /health answers without SQL Server never passes.
    url: readinessURL,
    // Merged over process.env: the unprefixed Urls for the validated port, the connection string when one is
    // configured, and the cleared port variables the API's LoopbackGuard refuses to start with.
    env: apiEnvironment(),
    // Always the server started here, with this build and database; a taken port fails the run as "already used".
    reuseExistingServer: false,
    timeout: 180_000,
    stdout: 'pipe',
    stderr: 'pipe',
  },
});
