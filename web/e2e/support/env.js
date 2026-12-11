// Settings shared by the Playwright configuration, the smoke test, the SQL probe invocation and the latency
// report, so all of them use one application URL and one connection string.
//
// Importing this module never throws and never touches the network or the file system: `npm run lint` loads
// playwright.config.js, and therefore this file, through `playwright test --list` with no database and no
// variables set. Invalid settings are reported only when a caller requires a value.
//
// As in tests/EpiInfo.Api.Tests/Infrastructure/TestDatabase.cs, only an absent ConnectionStrings__EpiInfo
// selects the fallback. An empty or whitespace-only setting is rejected; a nonblank setting is passed
// unchanged to SqlClient for validation.
//
// No message built here holds the sa secret, a connection string, or the supplied E2E_BASE_URL value.
// Database errors show only a diagnostic label for SQL_HOST; URL errors name only the setting.

import process from 'node:process';
import { URL } from 'node:url';

const DEFAULT_BASE_URL = 'http://localhost:5000';
const DEFAULT_API_PORT = 5000;
const DEFAULT_SQL_HOST = 'localhost,1433';

// The WHATWG URL parser reports an empty port for a URL without one and for the scheme's default port alike.
const HTTP_DEFAULT_PORT = 80;

// Mirror string.IsNullOrWhiteSpace in TestDatabase.cs, including U+0085 but not U+FEFF.
function isBlank(value) {
  return typeof value !== 'string' || /^[\t\n\v\f\r\u0085\p{Zs}\u2028\u2029]*$/u.test(value);
}

/** The raw `E2E_BASE_URL`, or http://localhost:5000 when it is unset or empty. */
export const baseURL = process.env.E2E_BASE_URL || DEFAULT_BASE_URL;

const validatedBaseURL = (() => {
  try {
    // The URL parser erases empty user info, empty query/fragment delimiters and dot segments.
    if (!/^http:\/\/(?:localhost|127\.0\.0\.1)(?::[1-9][0-9]{0,4})?\/?$/i.test(baseURL)) return null;

    const url = new URL(baseURL);
    const port = url.port === '' ? HTTP_DEFAULT_PORT : Number(url.port);
    if (url.protocol !== 'http:' || (url.hostname !== 'localhost' && url.hostname !== '127.0.0.1') ||
        url.username !== '' || url.password !== '' || url.pathname !== '/' || url.search !== '' || url.hash !== '' ||
        !Number.isInteger(port) || port < 1 || port > 65535) {
      return null;
    }
    return { origin: url.origin, port };
  } catch {
    return null;
  }
})();

/** The validated loopback origin, or null when no server should be started. */
export const validBaseURL = validatedBaseURL?.origin ?? null;

/**
 * Returns the normalised HTTP loopback origin with a usable fixed port, or throws without exposing the
 * configured URL.
 *
 * @returns {string}
 */
export function requireValidBaseURL() {
  if (validatedBaseURL === null) {
    throw new Error(
      'E2E_BASE_URL must be a credential-free http origin on localhost or 127.0.0.1 with a fixed port, ' +
        'such as http://localhost:5000',
    );
  }
  return validatedBaseURL.origin;
}

/** The validated port (80 for default HTTP), or 5000 to keep this module importable on invalid input. */
export const apiPort = validatedBaseURL?.port ?? DEFAULT_API_PORT;

/**
 * The API origin as an IPv4 literal. `localhost` may resolve to ::1, where the API, bound to 127.0.0.1 only,
 * does not listen.
 */
export const apiOrigin = `http://127.0.0.1:${apiPort}`;

/**
 * The readiness probe of the started API. `/health` answers 503 while SQL Server is unreachable, and Playwright
 * counts only 200 to 403 as ready, so a server without its database never passes as ready.
 */
export const readinessURL = `${apiOrigin}/health`;

/**
 * The raw data source used to build the connection string: `SQL_HOST`, or localhost,1433 when blank.
 * It is never placed directly in a diagnostic message.
 */
export const sqlHost = isBlank(process.env.SQL_HOST) ? DEFAULT_SQL_HOST : process.env.SQL_HOST;

// Mirrors tests/EpiInfo.Api.Tests/Infrastructure/TestDatabase.cs and sql-probe.cs; update all three together.
function hostLabel(value) {
  const redactedHostLabel = '(redacted: not a SQL host value)';
  return typeof value === 'string' && /^(?:[Tt][Cc][Pp]:)?(?:(?![A-Za-z0-9_.-]{254})[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?(?:\.[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?)*|\.|\(local\)|\(localdb\)|\[[0-9A-Fa-f:.]{2,45}\])(?:\\[A-Za-z0-9_$#-]{1,128})?(?:,(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5]))?$/u.test(value)
    ? value : redactedHostLabel;
}

/** Returns only a validated SQL_HOST label from probe stderr, or a safe label for the configured data source. */
export function sqlHostLabel(stderr) {
  const token = typeof stderr === 'string'
    ? /(?:^|[ \t\r\n])SQL_HOST=(\(redacted: not a SQL host value\)|[^ \t\r\n]+)(?=[ \t\r\n]|$)/u.exec(stderr)?.[1]
    : undefined;
  // An exact match preserves a valid endpoint or the probe's fixed redaction marker, never other child output.
  if (token !== undefined && hostLabel(token) === token) return token;
  // SQL_HOST is only the data source if we build the connection string; we never parse the explicit setting.
  return process.env.ConnectionStrings__EpiInfo === undefined
    ? hostLabel(sqlHost) : '(redacted: data source of ConnectionStrings__EpiInfo)';
}

// Encloses a connection-string value in double quotes and doubles each embedded double quote, the form
// SqlConnectionStringBuilder writes and the README's cs_quote helper produces, so ';', '\'' and '"' in the
// secret are read literally.
function csQuote(value) {
  return '"' + value.replaceAll('"', '""') + '"';
}

/** @returns {{ kind: 'resolved', value: string } | { kind: 'invalid' } | { kind: 'unset' }} */
function resolveConnectionString() {
  const explicit = process.env.ConnectionStrings__EpiInfo;
  if (explicit !== undefined) {
    return isBlank(explicit) ? { kind: 'invalid' } : { kind: 'resolved', value: explicit };
  }

  const saSecret = process.env.MSSQL_SA_PASSWORD;
  if (!saSecret) return { kind: 'unset' };

  const dataSource = /["'=;\s\p{Cc}]/u.test(sqlHost) ? csQuote(sqlHost) : sqlHost;
  const value = `Server=${dataSource};Database=EpiRehearsal;User Id=sa;Password=${csQuote(saSecret)};TrustServerCertificate=True`;
  return { kind: 'resolved', value };
}

/**
 * As in TestDatabase.cs, builds the fallback from {@link sqlHost} and `MSSQL_SA_PASSWORD` only when
 * `ConnectionStrings__EpiInfo` is absent. A nonblank explicit setting is returned unchanged for SqlClient
 * to validate. Returns null without throwing for an empty or whitespace-only explicit setting or an
 * unconfigured database.
 *
 * @returns {string | null}
 */
export function tryConnectionString() {
  const result = resolveConnectionString();
  return result.kind === 'resolved' ? result.value : null;
}

/**
 * Returns the connection selected by {@link tryConnectionString}, or throws a redacted diagnostic that
 * distinguishes an empty or whitespace-only explicit setting from an unconfigured database.
 *
 * @returns {string}
 */
export function requireConnectionString() {
  const result = resolveConnectionString();
  if (result.kind === 'invalid') {
    throw new Error(`ConnectionStrings__EpiInfo is not a valid connection string (SQL_HOST=${hostLabel(sqlHost)})`);
  }
  if (result.kind === 'unset') {
    throw new Error(
      `Integration database not configured: set ConnectionStrings__EpiInfo or MSSQL_SA_PASSWORD (SQL_HOST=${hostLabel(sqlHost)})`,
    );
  }
  return result.value;
}

// The .NET environment providers match keys case-insensitively, rewrite connection-string prefixes and
// map double underscores to colons before stripping a host prefix.
function apiConfigurationKey(key) {
  const connectionPrefix = /^(?:mysql|sqlazure|sql|postgresql|apihub|docdb|eventhub|notificationhub|rediscache|servicebus|custom)connstr_/;
  return key.toLowerCase()
    .replace(connectionPrefix, 'connectionstrings:')
    .replaceAll('__', ':')
    .replace(/^(?:aspnetcore|dotnet)_/, '');
}

/**
 * The variables the API under test starts with. Playwright merges them over `process.env` by exact spelling,
 * so inherited aliases that .NET treats as the same setting must carry the same value too.
 *
 * Unprefixed `Urls` overrides appsettings.json. Port variables are cleared because the API refuses to start
 * while any of them holds a value. If no connection string resolves, only inherited aliases are cleared.
 *
 * @param {number} [port] The loopback port to listen on; defaults to {@link apiPort}.
 * @param {string} [clientDistPath] The built client directory to pin for the smoke server only.
 * @returns {Record<string, string>}
 */
export function apiEnvironment(port = apiPort, clientDistPath) {
  const connectionString = tryConnectionString();
  const urls = `http://127.0.0.1:${port}`;
  const env = {
    Urls: urls,
    ...(connectionString === null ? {} : { ConnectionStrings__EpiInfo: connectionString }),
    ...(clientDistPath === undefined ? {} : { Client__DistPath: clientDistPath }),
    ASPNETCORE_HTTP_PORTS: '',
    ASPNETCORE_HTTPS_PORTS: '',
    DOTNET_HTTP_PORTS: '',
    DOTNET_HTTPS_PORTS: '',
    HTTP_PORTS: '',
    HTTPS_PORTS: '',
  };

  for (const key of Object.keys(process.env)) {
    if (key === 'ConnectionStrings__EpiInfo' || Object.hasOwn(env, key)) continue;
    const normalized = apiConfigurationKey(key);
    if (normalized === 'urls') env[key] = urls;
    else if (normalized === 'connectionstrings:epiinfo') env[key] = connectionString ?? '';
    else if (normalized === 'client:distpath' && clientDistPath !== undefined) env[key] = clientDistPath;
    // LoopbackGuard also checks the full host-prefixed port keys.
    else if (/^(?:(?:aspnetcore|dotnet)_)?https?_ports$/.test(normalized)) env[key] = '';
  }

  return env;
}

/**
 * The environment for `dotnet run e2e/support/sql-probe.cs`: the current environment with
 * `ConnectionStrings__EpiInfo` set by the connection rule, so the probe reads the database the API was started
 * with. Throws like {@link requireConnectionString} when no connection is configured.
 *
 * @returns {Record<string, string | undefined>}
 */
export function probeEnvironment() {
  return { ...process.env, ConnectionStrings__EpiInfo: requireConnectionString() };
}

/** Classifies a probe failure from its exit status, signal or spawn error code, not its message. */
export function probeFailureCategory(error, timeoutMs) {
  if (error.code === 'ETIMEDOUT') {
    return `timed out after ${timeoutMs / 1000} s`;
  }
  if (error.code === 'ENOENT') {
    return 'dotnet could not be started';
  }
  switch (error.status) {
    case 1: return 'usage/configuration error';
    case 2: return 'SQL Server unreachable or login refused';
    case 3: return 'wrong database or rehearsal metadata not loaded';
    case 4: return 'query failure';
    default: return typeof error.signal === 'string' && /^SIG[A-Z0-9]+$/.test(error.signal)
      ? `stopped by ${error.signal}` : 'unexpected exit';
  }
}

/** Describes a probe failure and its validated SQL_HOST label without relaying child output. */
export function probeFailure(error, timeoutMs) {
  return `${probeFailureCategory(error, timeoutMs)} (SQL_HOST=${sqlHostLabel(error.stderr)})`;
}

/** Signals only the probe's POSIX process group; ESRCH means no members remain. */
export function signalProbeGroup(pid, signal) {
  try {
    process.kill(-pid, signal);
    return true;
  } catch (error) {
    if (error.code === 'ESRCH') {
      return false;
    }
    throw error;
  }
}

/** Allows up to 2 s for each signal to take effect without busy-waiting. */
export function stopProbeTree(pid) {
  if (!signalProbeGroup(pid, 0)) {
    return true;
  }
  const sleeper = new Int32Array(new SharedArrayBuffer(4));
  for (const signal of ['SIGTERM', 'SIGKILL']) {
    if (!signalProbeGroup(pid, signal)) {
      return true;
    }
    const deadline = performance.now() + 2_000;
    while (signalProbeGroup(pid, 0)) {
      const remaining = deadline - performance.now();
      if (remaining <= 0) {
        break;
      }
      Atomics.wait(sleeper, 0, 0, Math.min(100, remaining));
    }
    if (!signalProbeGroup(pid, 0)) {
      return true;
    }
  }
  return false;
}
