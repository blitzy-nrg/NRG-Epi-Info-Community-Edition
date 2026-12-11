// Playwright configuration for the one browser smoke test, e2e/smoke.spec.js ("SC-2 Data Entry workflow").
//
// The test drives the built client (web/dist, so `npm run build` comes first) served by the API this
// configuration starts, against the seeded EpiRehearsal database. The URLs and the API's environment come from
// e2e/support/env.js, which the spec and the SQL probe also read, so all three use one URL and one connection
// string.
//
// `npm run lint` lists tests without starting the web server or a browser, even with invalid settings.
// With an invalid E2E_BASE_URL or a missing or blank SQL connection setting, Playwright starts no API
// server and the smoke test reports the configuration error when run. A nonblank connection setting is
// passed unchanged to the API and SQL probe. A response before launch means the port is already held.
// Otherwise the first 503 during polling runs the read-only SQL identity probe once and reports a safe
// diagnostic; Playwright keeps polling until ready or timed out. Occupancy and readiness use only the direct
// answer from the IPv4 loopback listener: the runner bypasses proxies and refuses redirects.
// The API child inherits the bypass, and test workers keep their existing HTTP agent behavior.

import { execFileSync } from 'node:child_process';
import { subscribe } from 'node:diagnostics_channel';
import http from 'node:http';
import process from 'node:process';
import { fileURLToPath, URL } from 'node:url';
import { defineConfig, devices } from '@playwright/test';
import {
  validBaseURL, readinessURL, apiPort, apiEnvironment, probeEnvironment, probeFailure, sqlHostLabel,
  stopProbeTree, tryConnectionString,
} from './e2e/support/env.js';

const webDir = fileURLToPath(new URL('.', import.meta.url));
const clientDistPath = fileURLToPath(new URL('./dist', import.meta.url));
const configureWebServer = validBaseURL !== null && tryConnectionString() !== null;
const readinessHost = new URL(readinessURL).hostname;
const PROBE_TIMEOUT_MS = 90_000;

function withReadinessBypass({ no_proxy, NO_PROXY }, separator) {
  const hostAndPort = `${readinessHost}:${apiPort}`;
  function appendIfNeeded(value) {
    const bypassesReadiness = value.split(separator).some((entry) => {
      const token = entry.trim();
      return token === '*' || token === readinessHost || token === hostAndPort;
    });
    if (bypassesReadiness) return value;
    return value ? `${value},${readinessHost}` : readinessHost;
  }

  // Keep both spellings and their entries; fill an unset spelling from the one already in use.
  return {
    no_proxy: appendIfNeeded(no_proxy || NO_PROXY || ''),
    NO_PROXY: appendIfNeeded(NO_PROXY || no_proxy || ''),
  };
}

/** Explains a post-launch 503 using only the SQL identity probe's safe outcome. */
function sqlReadinessDiagnosis() {
  let env;
  try {
    env = probeEnvironment();
  } catch {
    return '; sql-probe --identity: database configuration unavailable';
  }

  try {
    execFileSync('dotnet', ['run', 'e2e/support/sql-probe.cs', '--', '--identity'], {
      cwd: webDir,
      env,
      encoding: 'utf8',
      timeout: PROBE_TIMEOUT_MS,
      killSignal: 'SIGKILL',
      detached: process.platform !== 'win32',
      stdio: ['ignore', 'pipe', 'pipe'],
    });
  } catch (error) {
    let reason = probeFailure(error, PROBE_TIMEOUT_MS);
    if (process.platform !== 'win32' && Number.isInteger(error.pid) && error.pid > 0) {
      const cleanupFailure = '; the probe process tree could not be stopped';
      try {
        if (!stopProbeTree(error.pid)) {
          reason += cleanupFailure;
        }
      } catch {
        reason += cleanupFailure;
      }
    }
    return `; sql-probe --identity: ${reason}`;
  }
  return `, but sql-probe --identity reached EpiRehearsal (SQL_HOST=${sqlHostLabel()}); ` +
    "the API's SQL failure may be transient";
}

class ReadinessAgent extends http.Agent {
  #preStartRequest;
  #foreignListener = false;
  #redirectPending = false;
  #reportedRedirect = false;
  #scheduledSqlDiagnosis = false;

  constructor(options) {
    super(options);
    subscribe('http.client.request.start', (event) => {
      try {
        // Playwright awaits this first request before launching the API, even if the connection fails.
        const { request } = event;
        if (request.agent === this) this.#preStartRequest ??= request;
      } catch {
        // Diagnostics subscribers must not interrupt Playwright.
        return;
      }
    });
    subscribe('http.client.response.finish', (event) => {
      try {
        const { request, response } = event;
        if (request.agent !== this) return;
        const preStart = request === this.#preStartRequest;
        if (preStart) this.#foreignListener = true;
        const status = response.statusCode;
        if (status >= 300 && status < 400 && response.headers.location) {
          // Playwright follows Location synchronously in its response callback. Route the attempted follow-up
          // back to this agent so even an HTTPS or invalid Location cannot escape the connection refusal.
          this.#redirectPending = true;
          response.headers.location = readinessURL;
        } else if (preStart) {
          if (status < 200 || status > 403) {
            process.stderr.write(`webServer readiness: GET ${readinessURL} answered ${status} before the API started; ` +
              `another process holds ${readinessHost}:${apiPort}.\n`);
          }
        } else if (status === 503 && !this.#foreignListener && !this.#scheduledSqlDiagnosis) {
          this.#scheduledSqlDiagnosis = true;
          // Leave the HTTP callback before running the probe. Synchronous execution keeps polling and the
          // spec's later build of the same file-based app from running concurrently with this probe.
          setImmediate(() => {
            try {
              process.stderr.write(`webServer readiness: GET ${readinessURL} answered 503${sqlReadinessDiagnosis()}. ` +
                'Playwright keeps polling until ready or its webServer timeout.\n');
            } catch {
              // Neither a diagnostic nor its output should interrupt polling.
              return;
            }
          });
        }
      } catch {
        // Diagnostics subscribers must not interrupt Playwright.
        return;
      }
    });
  }

  createConnection(options, callback) {
    if (this.#redirectPending) {
      this.#redirectPending = false;
      if (!this.#reportedRedirect) {
        this.#reportedRedirect = true;
        process.stderr.write(`webServer readiness: GET ${readinessURL} redirected; another process may hold ` +
          `${readinessHost}:${apiPort}. Redirects never count as ready.\n`);
      }
      // Playwright counts a connection error as not ready, including during its pre-start check.
      process.nextTick(callback, new Error('Readiness redirect refused'));
      return undefined;
    }
    if (options.host !== readinessHost || Number(options.port) !== apiPort) {
      process.nextTick(callback, new Error('Non-readiness connection refused'));
      return undefined;
    }
    return super.createConnection(options, callback);
  }
}

if (configureWebServer) {
  // Playwright checks readiness in the runner, before webServer.env is passed to the child.
  Object.assign(process.env, withReadinessBypass(process.env, /[,\s]+/));

  if (process.env.TEST_WORKER_INDEX === undefined) {
    // No proxy options or reused sockets: each readiness poll (and attempted redirect) passes the guard.
    http.globalAgent = new ReadinessAgent({ keepAlive: false });
  } else {
    // Workers use the normal agent for API requests. Node's opt-in proxy uses a startup snapshot.
    const { proxyEnv, ...agentOptions } = http.globalAgent.options;
    if (proxyEnv) {
      http.globalAgent = new http.Agent({
        ...agentOptions,
        proxyEnv: { ...proxyEnv, ...withReadinessBypass(proxyEnv, /,/) },
      });
    }
  }
}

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

  webServer: configureWebServer ? {
    // Runs from web/, the configuration's directory. `dotnet run --project` makes src/EpiInfo.Api the content
    // root, so appsettings.json resolves there.
    command: 'dotnet run --project ../src/EpiInfo.Api/EpiInfo.Api.csproj --no-launch-profile',
    // Use the direct answer from IPv4 loopback; `localhost` may resolve to ::1, where the API does not listen.
    // Our /health never redirects. Playwright counts direct 200 to 403 as ready. The first 503 after launch
    // triggers one SQL identity probe unless a listener answered before launch. Playwright keeps polling.
    url: readinessURL,
    // Override inherited settings so the server uses the selected port, database and this checkout's client.
    env: apiEnvironment(undefined, clientDistPath),
    // A ready answer before launch fails as "already used". A refused redirect or other non-ready answer
    // is diagnosed as an occupied port, not as an API SQL failure. We never reuse the listener.
    reuseExistingServer: false,
    timeout: 180_000,
    stdout: 'pipe',
    stderr: 'pipe',
  } : undefined,
});
