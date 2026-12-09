// Settings shared by the Playwright configuration, the smoke test, the SQL probe invocation and the latency
// report, so all of them use one application URL and one connection string.
//
// Importing this module never throws and never touches the network or the file system: `npm run lint` loads
// playwright.config.js, and therefore this file, through `playwright test --list` with no database and no
// variables set. Every check that can fail is a function the caller runs when it needs the value.
//
// The connection rule is the one tests/EpiInfo.Api.Tests/Infrastructure/TestDatabase.cs implements, with the
// same precedence, defaults and messages. A change to one belongs in the other.
//
// No message built here ever holds the sa secret or a connection string; messages name only SQL_HOST or the URL.

import process from 'node:process';
import { URL } from 'node:url';

const DEFAULT_BASE_URL = 'http://localhost:5000';
const DEFAULT_API_PORT = 5000;
const DEFAULT_SQL_HOST = 'localhost,1433';

// The WHATWG URL parser reports an empty port for a URL without one and for the scheme's default port alike.
const HTTP_DEFAULT_PORT = 80;

// Blank means unset or white space only, as string.IsNullOrWhiteSpace decides it in TestDatabase.cs.
function isBlank(value) {
  return typeof value !== 'string' || value.trim() === '';
}

/** The application URL the browser opens: `E2E_BASE_URL`, or http://localhost:5000 when it is unset or empty. */
export const baseURL = process.env.E2E_BASE_URL || DEFAULT_BASE_URL;

function parseBaseURL() {
  try {
    return new URL(baseURL);
  } catch {
    return null;
  }
}

/**
 * Returns {@link baseURL} when it is an `http` URL on `localhost` or `127.0.0.1`, the only hosts the
 * loopback-bound API answers on, and throws otherwise.
 *
 * @returns {string}
 */
export function requireValidBaseURL() {
  const url = parseBaseURL();
  if (url === null || url.protocol !== 'http:' || (url.hostname !== 'localhost' && url.hostname !== '127.0.0.1')) {
    throw new Error(`E2E_BASE_URL must be an http URL on localhost or 127.0.0.1 (got ${baseURL})`);
  }
  return baseURL;
}

/** The port of {@link baseURL}: 80 when the URL names none, 5000 when it does not parse. */
export const apiPort = (() => {
  const url = parseBaseURL();
  if (url === null) {
    return DEFAULT_API_PORT;
  }
  return url.port === '' ? HTTP_DEFAULT_PORT : Number(url.port);
})();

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

/** The data source of the built connection string: `SQL_HOST`, or localhost,1433 when it is blank. */
export const sqlHost = isBlank(process.env.SQL_HOST) ? DEFAULT_SQL_HOST : process.env.SQL_HOST;

// Encloses a connection-string value in double quotes and doubles each embedded double quote, the form
// SqlConnectionStringBuilder writes and the README's cs_quote helper produces, so ';', '\'' and '"' in the
// secret are read literally.
function csQuote(value) {
  return '"' + value.replaceAll('"', '""') + '"';
}

/**
 * Applies the connection rule without throwing: `ConnectionStrings__EpiInfo` unchanged when it is not blank,
 * otherwise a string in the testdata/README.md form built from {@link sqlHost} and `MSSQL_SA_PASSWORD`, and null
 * when neither variable is set.
 *
 * @returns {string | null}
 */
export function tryConnectionString() {
  const explicit = process.env.ConnectionStrings__EpiInfo;
  if (!isBlank(explicit)) {
    return explicit;
  }

  const saSecret = process.env.MSSQL_SA_PASSWORD;
  if (!saSecret) return null;

  return `Server=${sqlHost};Database=EpiRehearsal;User Id=sa;Password=${csQuote(saSecret)};TrustServerCertificate=True`;
}

/**
 * Returns the connection string of {@link tryConnectionString}, or throws the message TestDatabase.cs reports when
 * neither variable is set.
 *
 * @returns {string}
 */
export function requireConnectionString() {
  const connectionString = tryConnectionString();
  if (connectionString === null) {
    throw new Error(
      `Integration database not configured: set ConnectionStrings__EpiInfo or MSSQL_SA_PASSWORD (SQL_HOST=${sqlHost})`,
    );
  }
  return connectionString;
}

/**
 * The variables the API under test starts with. Playwright merges them over `process.env`.
 *
 * `Urls` is the unprefixed variable because it overrides appsettings.json, which `ASPNETCORE_URLS` does not. The
 * port variables are cleared because the API refuses to start while any of them holds a value. The connection
 * string is included only when the rule resolves one, so loading the Playwright configuration never requires a
 * database.
 *
 * @param {number} [port] The loopback port to listen on; defaults to {@link apiPort}.
 * @returns {Record<string, string>}
 */
export function apiEnvironment(port = apiPort) {
  const connectionString = tryConnectionString();
  return {
    Urls: `http://127.0.0.1:${port}`,
    ...(connectionString === null ? {} : { ConnectionStrings__EpiInfo: connectionString }),
    ASPNETCORE_HTTP_PORTS: '',
    ASPNETCORE_HTTPS_PORTS: '',
    DOTNET_HTTP_PORTS: '',
    DOTNET_HTTPS_PORTS: '',
    HTTP_PORTS: '',
    HTTPS_PORTS: '',
  };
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
