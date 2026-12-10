// Playwright configuration for the one browser smoke test, e2e/smoke.spec.js ("SC-2 Data Entry workflow").
//
// The test drives the built client (web/dist, so `npm run build` comes first) served by the API this
// configuration starts, against the seeded EpiRehearsal database. The URLs and the API's environment come from
// e2e/support/env.js, which the spec and the SQL probe also read, so all three use one URL and one connection
// string.
//
// `npm run lint` lists tests without starting the web server or a browser, even with invalid settings.
// With an invalid E2E_BASE_URL or a missing or blank SQL connection setting, Playwright starts no API
// server and the smoke test reports the configuration error when run. A nonblank but malformed or
// unusable connection setting is passed unchanged to the API; SqlClient rejects it, so Playwright
// fails while waiting for /health to report ready.

import { fileURLToPath, URL } from 'node:url';
import { defineConfig, devices } from '@playwright/test';
import { validBaseURL, readinessURL, apiEnvironment, tryConnectionString } from './e2e/support/env.js';

const clientDistPath = fileURLToPath(new URL('./dist', import.meta.url));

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
    baseURL: validBaseURL ?? undefined,
    // These artifacts can contain record and search values from requests or the page.
    trace: 'off',
    screenshot: 'off',
    video: 'off',
  },

  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],

  webServer: validBaseURL === null || tryConnectionString() === null ? undefined : {
    // Runs from web/, the configuration's directory. `dotnet run --project` makes src/EpiInfo.Api the content
    // root, so appsettings.json resolves there.
    command: 'dotnet run --project ../src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile',
    // An IPv4 literal, because `localhost` may resolve to ::1, where the loopback-bound API does not listen.
    // Playwright counts only 200 to 403 as ready, so the 503 /health answers without SQL Server never passes.
    url: readinessURL,
    // Override inherited settings so the server uses the selected port, database and this checkout's client.
    env: apiEnvironment(undefined, clientDistPath),
    // Use only the API started here, with this build and database. If /health already answers as ready,
    // Playwright fails with "already used". If /health isn't ready but the listen address is taken, the API
    // fails to bind and the run fails before the test.
    reuseExistingServer: false,
    timeout: 180_000,
    stdout: 'pipe',
    stderr: 'pipe',
  },
});
