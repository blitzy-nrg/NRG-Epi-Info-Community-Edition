// Generates the client's two committed contract artefacts from the API, and checks them for staleness:
//
//   openapi/openapi.json   the running API's /openapi/v1.json, re-serialised with 2-space indentation and one
//                          trailing newline;
//   src/api/schema.d.ts    openapi-typescript output over that document, with no flags.
//
// Run with generate to publish both validated files (`npm run api:generate`), or with check to compare them
// byte for byte and name stale files (`npm run lint`). Both modes stage outside the checkout and stop the API
// before generating types. Paths resolve from this file, so any working directory works.
//
// Run with --help or -h for prerequisites, environment handling and exit codes.
//
// The document is written exactly as served apart from the re-serialisation: no key sorting and no edits. Its
// determinism belongs to the API (src/EpiInfo.Api/OpenApi/StableDocumentTransformer.cs), so a difference
// between two generations is fixed there, never here.

import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { constants } from 'node:fs';
import {
  copyFile, lstat, mkdir, mkdtemp, open, readdir, readFile, realpath, rename, rm, stat, unlink, writeFile,
} from 'node:fs/promises';
import { get } from 'node:http';
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { finished } from 'node:stream/promises';
import { setImmediate as nextTurn, setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath, pathToFileURL } from 'node:url';

const webDir = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

// Build and project evaluation run from webDir, as the documented build command does.
const apiProjectArg = '../src/EpiInfo.Api/EpiInfo.Api.csproj';

const targets = [
  { label: 'openapi/openapi.json', path: path.join(webDir, 'openapi', 'openapi.json') },
  { label: 'src/api/schema.d.ts', path: path.join(webDir, 'src', 'api', 'schema.d.ts') },
];

const READY_TIMEOUT_MS = 120_000;
const POLL_INTERVAL_MS = 500;
const REQUEST_TIMEOUT_MS = 5_000;
const DOCUMENT_LIMIT_BYTES = 16 * 1024 * 1024;
const STOP_GRACE_MS = 10_000;
const GROUP_POLL_MS = 100;
const BUILD_TIMEOUT_MS = 600_000;
const QUERY_TIMEOUT_MS = 120_000;
const GENERATOR_TIMEOUT_MS = 120_000;
const TASKKILL_TIMEOUT_MS = 30_000;
const CAPTURE_DRAIN_MS = 1_000;
const CAPTURE_LIMIT_BYTES = 1024 * 1024;
const HANDSHAKE_LINE_BYTES = 64 * 1024;
const LOCK_TIMEOUT_MS = 30_000;
const LOCK_STALE_MS = 120_000;
const LOCK_LABEL = 'web/openapi/.openapi-publish.lock.tmp';
const lockPath = path.join(webDir, 'openapi', '.openapi-publish.lock.tmp');
const USAGE = 'usage: node scripts/openapi.mjs <generate|check>';
const HELP = `${USAGE}

  generate  Build the API and publish both validated contract files.
  check     Regenerate in staging, compare byte for byte and name stale files.
  --help, -h  Show this help.

Exit codes: 0 success or up to date, 1 stale or failed, 2 usage error, 130 interrupted.

Prerequisites: Node 22, the .NET SDK 10.0.4xx and npm ci in web/. No database is needed.
The API runs on a system-assigned 127.0.0.1 port. Inherited connection strings, listen URLs,
ports, Kestrel endpoints and logging settings are removed from the API environment.
Child output is private. TMPDIR (TEMP and TMP on Windows) must resolve outside the repository.`;

// The port settings src/EpiInfo.Api/Hosting/LoopbackGuard.cs refuses to start with unless they are empty. Each is
// passed as an empty string, so no inherited value can add a listener or stop the API from starting.
const PORT_VARIABLES = [
  'ASPNETCORE_HTTP_PORTS',
  'ASPNETCORE_HTTPS_PORTS',
  'DOTNET_HTTP_PORTS',
  'DOTNET_HTTPS_PORTS',
  'HTTP_PORTS',
  'HTTPS_PORTS',
];

const shutdown = new AbortController();
const cleanupFailures = [];
let interrupted = false;

/** A diagnostic assembled by the script from fixed text and controlled values. */
class Failure extends Error {}

/** Formats only a system error code, never its accompanying message. */
function diagnosticCode(error) {
  const code = error?.code;
  return typeof code === 'string' && /^[A-Z][A-Z0-9_]*$/.exec(code)?.[0] === code ? ` (${code})` : '';
}

function describeExit({ code, signal }) {
  return code === null ? `signal ${signal ?? 'unknown'}` : `exit ${code}`;
}

function spawnError(command, label, error) {
  if (error?.code === 'ENOENT' && command === 'dotnet') {
    return new Failure('dotnet was not found on PATH; install the .NET SDK 10.0.4xx');
  }
  return new Failure(`could not start ${label}${diagnosticCode(error)}`);
}

/** Spawns a private child and records completion independently of pipe closure. */
function spawnOwned(command, args, { cwd, env, label, capture }) {
  const child = spawn(command, args, {
    cwd,
    env,
    stdio: ['ignore', capture ? 'pipe' : 'ignore', 'ignore'],
    // Keep Windows children out of the parent's Ctrl+C group so taskkill can still find the tree.
    detached: true,
    windowsHide: true,
  });
  const owned = { child, label, exitStatus: null, error: null, exited: null, groupEmptyAtExit: false };
  owned.exited = new Promise((resolve) => {
    const settle = (status) => {
      owned.exitStatus = status;
      resolve(status);
    };
    child.once('exit', (code, signal) => {
      if (process.platform !== 'win32') {
        // Record an empty group now so cleanup won't touch its PGID after reuse.
        owned.groupEmptyAtExit = !groupAlive(child.pid);
      }
      settle({ code, signal });
    });
    child.on('error', (error) => {
      // A spawn failure has no pid and will not emit exit. A later kill error is handled by stop verification.
      if (child.pid === undefined) {
        owned.error = spawnError(command, label, error);
        settle({ code: null, signal: null });
      }
    });
  });
  return owned;
}

/** Races a wait against cancellation, removing the listener even when the wait fails. */
async function waitOrAbort(promise, signal) {
  signal.throwIfAborted();
  let onAbort;
  const aborted = new Promise((_, reject) => {
    onAbort = () => reject(signal.reason);
    signal.addEventListener('abort', onAbort, { once: true });
  });
  try {
    return await Promise.race([promise, aborted]);
  } finally {
    signal.removeEventListener('abort', onAbort);
  }
}

/**
 * Runs a private command with a finite budget. Successful builds may leave persistent build servers;
 * only cancellation, timeout or a capture failure stops the process group.
 *
 * @param {string} command
 * @param {string[]} args
 * @param {{ cwd?: string, env: NodeJS.ProcessEnv, label: string, timeoutMs: number,
 *           capture?: boolean, tree?: boolean, signal?: AbortSignal | null }} options
 */
async function run(command, args, {
  cwd, env, label, timeoutMs, capture = false, tree = true, signal = shutdown.signal,
}) {
  signal?.throwIfAborted();
  const owned = spawnOwned(command, args, { cwd, env, label, capture });
  const { stdout } = owned.child;
  const deadline = AbortSignal.timeout(timeoutMs);
  const outputLimit = new AbortController();
  const cancel = AbortSignal.any([deadline, outputLimit.signal, ...(signal ? [signal] : [])]);
  const chunks = [];
  let length = 0;
  stdout?.on('data', (chunk) => {
    if (!outputLimit.signal.aborted) {
      length += chunk.length;
      if (length > CAPTURE_LIMIT_BYTES) {
        outputLimit.abort(new Failure(`${label} exceeded its output limit`));
      } else {
        chunks.push(chunk);
      }
    }
  });
  // A pipe error is a capture failure, not a diagnostic to forward from the child.
  stdout?.on('error', () => outputLimit.abort(new Failure(`could not capture ${label} output`)));
  try {
    const status = await waitOrAbort(owned.exited, cancel);
    if (owned.error !== null) {
      throw owned.error;
    }
    if (stdout !== null) {
      // Exit can precede the last bytes, but a descendant may keep the pipe open indefinitely.
      const drain = AbortSignal.any([cancel, AbortSignal.timeout(CAPTURE_DRAIN_MS)]);
      await finished(stdout, { writable: false, cleanup: true, signal: drain }).catch(() => undefined);
    }
    // Pipe errors, overflow, interruption and the command deadline are still enforced during the drain.
    cancel.throwIfAborted();
    return { ...status, stdout: Buffer.concat(chunks).toString('utf8') };
  } catch (error) {
    if (cancel.aborted) {
      await reportCleanup(() => terminate(owned, { tree, windowsTree: tree }), `could not stop ${label}`);
      if (cancel.reason === deadline.reason) {
        throw new Failure(`${label} did not finish within ${timeoutMs / 1000} s`);
      }
    }
    throw error;
  } finally {
    stdout?.destroy();
  }
}

/** Attempts cleanup even after cancellation, retaining any fixed failure for main to report. */
async function reportCleanup(action, fallback) {
  try {
    await action();
    return true;
  } catch (error) {
    cleanupFailures.push(error instanceof Failure ? error.message : fallback);
    return false;
  }
}

/** Resolves the built entrypoint without starting a dotnet run launcher. */
async function apiEntrypoint() {
  const args = ['msbuild', apiProjectArg, '-getProperty:TargetPath', '-getProperty:RunWorkingDirectory'];
  const result = await run('dotnet', args, {
    cwd: webDir, env: sdkEnvironment(), label: 'dotnet msbuild', timeoutMs: QUERY_TIMEOUT_MS, capture: true,
  });
  if (result.code !== 0) {
    throw new Failure(`dotnet msbuild failed (${describeExit(result)})`);
  }
  const invalid = new Failure('dotnet msbuild did not report a usable API assembly');
  let properties;
  try {
    properties = JSON.parse(result.stdout)?.Properties;
  } catch {
    throw invalid;
  }
  const dll = properties?.TargetPath;
  const directory = properties?.RunWorkingDirectory;
  if (typeof dll !== 'string' || !path.isAbsolute(dll) || !dll.endsWith('.dll')) {
    throw invalid;
  }
  shutdown.signal.throwIfAborted();
  const assembly = await stat(dll).catch(() => null);
  if (!assembly?.isFile()) {
    throw invalid;
  }
  const cwd = typeof directory === 'string' && path.isAbsolute(directory)
    ? directory
    : path.dirname(path.resolve(webDir, apiProjectArg));
  return { dll, cwd };
}

/**
 * The absolute path of an installed package's binary script, run with this Node rather than through the
 * node_modules/.bin shim, which on Windows is a .cmd file that cannot be spawned without a shell.
 *
 * @param {string} pkg
 * @param {string} binName
 * @returns {Promise<string>}
 */
async function packageBin(pkg, binName) {
  const packageDir = path.join(webDir, 'node_modules', pkg);
  let manifest;
  try {
    manifest = JSON.parse(await readFile(path.join(packageDir, 'package.json'), 'utf8'));
  } catch (error) {
    if (error?.code === 'ENOENT') {
      throw new Failure(`${pkg} is not installed; run npm ci in web/`);
    }
    throw error;
  }

  const bin = typeof manifest.bin === 'string' ? manifest.bin : manifest.bin?.[binName];
  if (typeof bin !== 'string' || bin === '') {
    throw new Failure(`${pkg} declares no ${binName} binary; run npm ci in web/`);
  }
  return path.resolve(packageDir, bin);
}

// The lower-cased configuration key .NET reads from an environment variable name: the legacy connection-string
// prefixes (SQLCONNSTR_ and the rest) become ConnectionStrings:, `__` becomes `:`, and the ASPNETCORE_ and
// DOTNET_ prefixes are dropped, because WebApplication.CreateBuilder reads the prefixed variables as well.
function configurationKey(name) {
  return name
    .toLowerCase()
    .replace(/^(?:aspnetcore|dotnet)_/, '')
    .replace(
      /^(?:mysql|sqlazure|sql|postgresql|apihub|docdb|eventhub|notificationhub|rediscache|servicebus|custom)connstr_/,
      'connectionstrings:',
    )
    .replaceAll('__', ':');
}

const passwordName = /pass(?:word|wd)|(?:^|_)pwd$/i;

/** Keeps SDK settings, including NuGet tokens, but not connection strings or password variables. */
function sdkEnvironment() {
  return Object.fromEntries(
    Object.entries(process.env).filter(([name]) =>
      !passwordName.test(name) && !configurationKey(name).startsWith('connectionstrings:'),
    ),
  );
}

/** Gives the generator and the Windows cleanup helper only basic execution and temp settings. */
function generatorEnvironment() {
  return Object.fromEntries(
    Object.entries(process.env).filter(([name]) => /^(?:path|systemroot|windir|temp|tmp|tmpdir)$/i.test(name)),
  );
}

/**
 * The API's environment excludes credential names and settings for connection strings, listeners and logging.
 * Supply the loopback URL and the JSON readiness logger instead.
 *
 * @returns {NodeJS.ProcessEnv}
 */
function apiEnvironment() {
  const env = Object.fromEntries(
    Object.entries(process.env).filter(([name]) => {
      const key = configurationKey(name);
      return !(
        passwordName.test(name) ||
        /secret|token/i.test(name) ||
        key.startsWith('connectionstrings:') ||
        key === 'urls' ||
        /^(?:(?:aspnetcore|dotnet)_)?https?_ports$/.test(key) ||
        key === 'kestrel:endpoints' ||
        key.startsWith('kestrel:endpoints:') ||
        key.startsWith('logging:')
      );
    }),
  );

  // The unprefixed variable overrides appsettings.json; port 0 lets Kestrel acquire the port atomically.
  env.Urls = 'http://127.0.0.1:0';
  for (const name of PORT_VARIABLES) {
    env[name] = '';
  }
  env.Logging__Console__FormatterName = 'json';
  env['Logging__LogLevel__Microsoft.Hosting.Lifetime'] = 'Information';
  return env;
}

/** Reads only the Kestrel lifetime record; other lines, including overlong lines, are discarded. */
function readListener(stdout) {
  return new Promise((resolve) => {
    let line = Buffer.alloc(0);
    let overlong = false;
    let done = false;
    const finish = (port) => {
      done = true;
      line = Buffer.alloc(0);
      resolve(port);
    };
    stdout.on('error', () => finish(null));
    stdout.on('data', (chunk) => {
      for (let start = 0; !done && start < chunk.length;) {
        const newline = chunk.indexOf(10, start);
        const end = newline === -1 ? chunk.length : newline;
        overlong ||= line.length + end - start > HANDSHAKE_LINE_BYTES;
        if (!overlong) {
          line = Buffer.concat([line, chunk.subarray(start, end)]);
        }
        if (newline === -1) {
          break;
        }
        if (!overlong) {
          let entry;
          try {
            entry = JSON.parse(line.toString('utf8'));
          } catch {
            // Discard non-JSON lines from startup.
          }
          if (entry?.Category === 'Microsoft.Hosting.Lifetime' && entry.EventId === 14) {
            const address = entry.State?.address;
            const match = typeof address === 'string' && /^http:\/\/127\.0\.0\.1:([1-9][0-9]{0,4})$/.exec(address);
            const port = match && match[0] === address ? Number(match[1]) : null;
            finish(port !== null && port <= 65535 ? port : null);
          }
        }
        line = Buffer.alloc(0);
        overlong = false;
        start = newline + 1;
      }
    });
  });
}

/** Starts the built API itself and begins the deadline for its listener and document. */
function startApi({ dll, cwd }) {
  const deadline = AbortSignal.timeout(READY_TIMEOUT_MS);
  const inactive = new AbortController();
  const owned = spawnOwned('dotnet', ['exec', dll], { cwd, env: apiEnvironment(), label: 'the API', capture: true });
  void owned.exited.then(() => inactive.abort());
  return {
    owned,
    listener: readListener(owned.child.stdout),
    deadline,
    signal: AbortSignal.any([deadline, inactive.signal, shutdown.signal]),
    stopping: null,
  };
}

/** True when the promise settles within the given time; the timer never outlives the call. */
async function settlesWithin(promise, ms) {
  const timer = new AbortController();
  try {
    return await Promise.race([promise.then(() => true), delay(ms, false, { signal: timer.signal })]);
  } finally {
    timer.abort();
  }
}

function signalGroup(pgid, signal) {
  try {
    process.kill(-pgid, signal);
    return true;
  } catch (error) {
    if (error?.code === 'ESRCH') {
      return false;
    }
    throw error;
  }
}

function groupAlive(pgid) {
  try {
    process.kill(-pgid, 0);
    return true;
  } catch (error) {
    return error?.code !== 'ESRCH';
  }
}

// Waits for the child to exit and then verifies that the group is empty. Polling stops at the first ESRCH:
// while any member lives, the group id cannot be reused by another process.
async function groupEndsWithin(owned, pgid, ms) {
  const deadline = performance.now() + ms;
  if (!(await settlesWithin(owned.exited, ms))) {
    return false;
  }
  if (owned.groupEmptyAtExit) {
    return true;
  }
  while (groupAlive(pgid)) {
    if (performance.now() >= deadline) {
      return false;
    }
    await delay(GROUP_POLL_MS);
  }
  return true;
}

/** Stops and verifies an owned child, including its process group where applicable. */
async function terminate(owned, { tree, windowsTree }) {
  const { child, label } = owned;
  const { pid } = child;
  if (pid === undefined) {
    return;
  }
  if (process.platform === 'win32' && windowsTree && owned.exitStatus !== null) {
    throw new Failure(`could not verify that ${label} stopped`);
  }
  const failure = new Failure(`could not stop ${label}`);
  try {
    if (process.platform !== 'win32' && tree) {
      if (owned.groupEmptyAtExit) {
        return;
      }
      for (const signal of ['SIGTERM', 'SIGKILL']) {
        if (!signalGroup(pid, signal)) {
          if (await settlesWithin(owned.exited, STOP_GRACE_MS)) {
            return;
          }
          break;
        }
        if (await groupEndsWithin(owned, pid, STOP_GRACE_MS)) {
          return;
        }
      }
    } else {
      let helperFailed = false;
      if (process.platform === 'win32' && windowsTree) {
        try {
          const result = await run('taskkill', ['/pid', String(pid), '/T', '/F'], {
            env: generatorEnvironment(), label: 'taskkill', timeoutMs: TASKKILL_TIMEOUT_MS, tree: false, signal: null,
          });
          helperFailed = result.code !== 0;
        } catch (error) {
          cleanupFailures.push(error instanceof Failure ? error.message : 'could not run taskkill');
          helperFailed = true;
        }
        if (!helperFailed && await settlesWithin(owned.exited, STOP_GRACE_MS)) {
          return;
        }
        helperFailed = true;
      }
      if (owned.exitStatus === null) {
        child.kill(process.platform === 'win32' ? 'SIGKILL' : 'SIGTERM');
        if (!(await settlesWithin(owned.exited, STOP_GRACE_MS))) {
          child.kill('SIGKILL');
        }
      }
      if (await settlesWithin(owned.exited, STOP_GRACE_MS) && !helperFailed) {
        return;
      }
    }
  } catch {
    // A failed kill is reported below just like an unverified exit.
  }
  // Don't let an unkillable child keep the CLI alive after the bounded stop has failed.
  child.unref();
  throw failure;
}

/** Stops the API; repeated calls share one stop. */
function stopApi(api) {
  api.stopping ??= terminate(api.owned, { tree: true, windowsTree: false })
    .finally(() => api.owned.child.stdout.destroy());
  return api.stopping;
}

/** Returns a response only from the announced listener; transport failures are retried by the caller. */
async function pollDocument(port, signal) {
  const requestSignal = AbortSignal.any([AbortSignal.timeout(REQUEST_TIMEOUT_MS), signal]);
  try {
    return await new Promise((resolve, reject) => {
      // Do not use the global agent, which can honor proxy settings even for a loopback request.
      const request = get({
        host: '127.0.0.1', port, path: '/openapi/v1.json', agent: false, signal: requestSignal,
      }, (response) => {
        const { socket, statusCode } = response;
        const fail = (message) => {
          reject(new Failure(message));
          response.destroy();
        };
        response.on('error', reject);
        if (socket.remoteAddress !== '127.0.0.1' || socket.remotePort !== port) {
          fail('the OpenAPI response did not come from the API\'s listener');
        } else if (statusCode >= 300 && statusCode < 400) {
          fail('the API answered /openapi/v1.json with a redirect');
        } else if (statusCode !== 200) {
          response.once('end', () => resolve(null));
          response.resume();
        } else {
          const chunks = [];
          let length = 0;
          response.on('data', (chunk) => {
            length += chunk.length;
            if (length > DOCUMENT_LIMIT_BYTES) {
              fail('the OpenAPI response exceeded its size limit');
            } else {
              chunks.push(chunk);
            }
          });
          response.once('end', () => resolve(new TextDecoder().decode(Buffer.concat(chunks))));
        }
      });
      request.once('error', reject);
    });
  } catch (error) {
    if (error instanceof Failure) {
      throw error;
    }
    signal.throwIfAborted();
    return null;
  }
}

/** Uses only the owned child's listener and verifies it is still running after reading the document. */
async function waitForDocument(api) {
  const { owned, signal } = api;
  let announced = false;
  try {
    const port = await waitOrAbort(api.listener, signal);
    if (port === null) {
      throw new Failure('the API announced an invalid loopback listener');
    }
    announced = true;
    for (;;) {
      signal.throwIfAborted();
      const text = await pollDocument(port, signal);
      if (text !== null) {
        await nextTurn();
        if (!owned.child.kill(0)) {
          await waitOrAbort(owned.exited, signal);
        }
        signal.throwIfAborted();
        return text;
      }
      await delay(POLL_INTERVAL_MS, undefined, { signal });
    }
  } catch (error) {
    shutdown.signal.throwIfAborted();
    if (error instanceof Failure) {
      throw error;
    }
    if (owned.error !== null) {
      throw owned.error;
    }
    if (owned.exitStatus !== null) {
      throw new Failure(`the API exited before serving /openapi/v1.json (${describeExit(owned.exitStatus)})`);
    }
    if (api.deadline.aborted) {
      const action = announced ? 'serve /openapi/v1.json' : 'announce a loopback listener';
      throw new Failure(`the API did not ${action} within ${READY_TIMEOUT_MS / 1000} s`);
    }
    throw error;
  }
}

function parseDocument(text) {
  let doc;
  try {
    doc = JSON.parse(text);
  } catch {
    throw new Failure('unexpected OpenAPI document: the response is not JSON');
  }
  if (
    typeof doc !== 'object' ||
    doc === null ||
    typeof doc.openapi !== 'string' ||
    typeof doc.paths !== 'object' ||
    doc.paths === null ||
    Array.isArray(doc.paths)
  ) {
    throw new Failure('unexpected OpenAPI document');
  }
  return doc;
}

/** Tests containment using path segments, not a string prefix. */
function insideRepository(dir, root) {
  const relative = path.relative(root, dir);
  return relative !== '..' && !relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative);
}

function unavailableStaging(error) {
  return new Failure(
    'the temporary directory is not available; set TMPDIR (TEMP and TMP on Windows) '
    + `to an existing writable directory outside the repository${diagnosticCode(error)}`,
  );
}

/** Creates private staging only after resolving and checking the temporary parent. */
async function createStaging() {
  const parent = await realpath(os.tmpdir()).catch((error) => { throw unavailableStaging(error); });
  shutdown.signal.throwIfAborted();
  const root = await realpath(path.resolve(webDir, '..'));
  const inside = new Failure(
    'the temporary directory is inside the repository; set TMPDIR (TEMP and TMP on Windows) to a directory outside it',
  );
  if (insideRepository(parent, root)) {
    throw inside;
  }
  shutdown.signal.throwIfAborted();
  const created = await mkdtemp(path.join(parent, 'epiinfo-openapi-')).catch((error) => {
    throw unavailableStaging(error);
  });
  try {
    shutdown.signal.throwIfAborted();
    const dir = await realpath(created);
    if (insideRepository(dir, root)) {
      throw inside;
    }
    return dir;
  } catch (error) {
    await removeStaging(created);
    throw error;
  }
}

function removeStaging(dir) {
  return reportCleanup(() => rm(dir, { recursive: true, force: true }), 'could not remove the staging directory');
}

/** Selects a cwd the pinned CLI can decode and where it cannot discover a Redocly configuration. */
async function generatorWorkingDirectory(dir) {
  let cwd = path.parse(dir).root;
  try {
    // The CLI decodes its cwd as a file URL even when both arguments are absolute file URLs.
    if (path.resolve(fileURLToPath(new URL(`file://${dir}/`))) === dir) {
      cwd = dir;
    }
  } catch {
    // A malformed escape or URL character in the directory is harmless in the encoded arguments.
  }
  for (const name of ['redocly.yaml', 'redocly.yml', '.redocly.yaml', '.redocly.yml']) {
    try {
      await lstat(path.join(cwd, name));
    } catch (error) {
      if (error?.code === 'ENOENT') {
        continue;
      }
      throw new Failure(`could not check the openapi-typescript working directory${diagnosticCode(error)}`);
    }
    throw new Failure('the openapi-typescript working directory contains a Redocly configuration');
  }
  return cwd;
}

/** Rejects any reference that would make the generator resolve another document. */
function requireInternalReferences(doc) {
  const pending = [doc];
  while (pending.length > 0) {
    const current = pending.pop();
    if (current !== null && typeof current === 'object') {
      if (
        (typeof current.$ref === 'string' && !current.$ref.startsWith('#')) ||
        typeof current.externalValue === 'string'
      ) {
        throw new Failure('unexpected OpenAPI document: external references are not allowed');
      }
      for (const child of Object.values(current)) {
        if (child !== null && typeof child === 'object') {
          pending.push(child);
        }
      }
    }
  }
}

/** Builds, fetches and generates the same validated staged pair for both modes. */
async function generateInto(stagingDir) {
  const openapiPath = path.join(stagingDir, 'openapi.json');
  const schemaPath = path.join(stagingDir, 'schema.d.ts');
  // Resolved first, so a missing `npm ci` fails before the build.
  const generator = await packageBin('openapi-typescript', 'openapi-typescript');

  const build = await run('dotnet', ['build', apiProjectArg, '--nologo'], {
    cwd: webDir, env: sdkEnvironment(), label: 'dotnet build', timeoutMs: BUILD_TIMEOUT_MS,
  });
  if (build.code !== 0) {
    throw new Failure(
      `dotnet build failed (${describeExit(build)}); run dotnet build ${apiProjectArg} in web/ to see the errors`,
    );
  }

  const entrypoint = await apiEntrypoint();
  shutdown.signal.throwIfAborted();
  const api = startApi(entrypoint);
  let stopped;
  try {
    const doc = parseDocument(await waitForDocument(api));
    requireInternalReferences(doc);
    shutdown.signal.throwIfAborted();
    await writeFile(openapiPath, JSON.stringify(doc, null, 2) + '\n', 'utf8');
  } finally {
    stopped = await reportCleanup(() => stopApi(api), 'could not stop the API');
  }
  if (!stopped) {
    throw new Failure('API cleanup failed');
  }

  const args = [generator, pathToFileURL(openapiPath).href, '-o', pathToFileURL(schemaPath).href];
  const generated = await run(process.execPath, args, {
    cwd: await generatorWorkingDirectory(stagingDir),
    env: generatorEnvironment(),
    label: 'openapi-typescript',
    timeoutMs: GENERATOR_TIMEOUT_MS,
    tree: false,
  });
  if (generated.code !== 0) {
    throw new Failure(`openapi-typescript failed (${describeExit(generated)})`);
  }
  shutdown.signal.throwIfAborted();
  const entries = await readdir(stagingDir, { withFileTypes: true });
  shutdown.signal.throwIfAborted();
  if (entries.length !== 2 || !entries.every((entry) =>
    entry.isFile() && (entry.name === 'openapi.json' || entry.name === 'schema.d.ts'),
  ) || (await stat(schemaPath)).size === 0) {
    throw new Failure('openapi-typescript did not produce the expected staged files');
  }
  return [openapiPath, schemaPath];
}

async function readIfPresent(file) {
  try {
    return await readFile(file);
  } catch (error) {
    if (error?.code === 'ENOENT') {
      return null;
    }
    throw error;
  }
}

/** Reads the owner and identity of one lock file, even if its directory entry changes while open. */
async function readLock() {
  let handle;
  try {
    handle = await open(lockPath, 'r');
  } catch (error) {
    if (error?.code === 'ENOENT') {
      return null;
    }
    throw error;
  }
  try {
    const buffer = Buffer.alloc(32);
    const { bytesRead } = await handle.read(buffer);
    const text = buffer.toString('utf8', 0, bytesRead).trim();
    const pid = /^[1-9][0-9]{0,9}$/.test(text) && Number(text) <= 0x7fffffff ? Number(text) : null;
    return { pid, file: await handle.stat() };
  } finally {
    await handle.close();
  }
}

function sameFile(a, b) {
  return a.dev === b.dev && a.ino === b.ino && a.birthtimeMs === b.birthtimeMs;
}

/** Age can expire an incomplete lock, but never a readable live owner. */
function staleLock({ pid, file }) {
  if (pid === null) {
    return Date.now() - file.mtimeMs > LOCK_STALE_MS;
  }
  try {
    process.kill(pid, 0);
    return false;
  } catch (error) {
    return error?.code === 'ESRCH';
  }
}

/** Serializes stale removal so two waiters cannot unlink each other's replacement lock. */
async function reapStaleLock(observed) {
  const claim = `${lockPath}.${observed.file.dev}-${observed.file.ino}.reap.tmp`;
  let handle;
  try {
    handle = await open(claim, 'wx');
  } catch (error) {
    if (error?.code === 'EEXIST') {
      return;
    }
    throw error;
  }
  try {
    const current = await readLock();
    if (current !== null && sameFile(current.file, observed.file) && staleLock(current)) {
      await unlink(lockPath);
    }
  } catch (error) {
    if (error?.code !== 'ENOENT') {
      throw error;
    }
  } finally {
    await reportCleanup(() => handle.close(), `could not close the ${LOCK_LABEL} recovery claim`);
    await reportCleanup(() => unlink(claim), `could not remove the ${LOCK_LABEL} recovery claim`);
  }
}

/** Acquires the publication lock exclusively, with a bounded wait and stale-owner recovery. */
async function acquirePublicationLock() {
  const deadline = performance.now() + LOCK_TIMEOUT_MS;
  do {
    shutdown.signal.throwIfAborted();
    let handle;
    try {
      handle = await open(lockPath, 'wx');
    } catch (error) {
      if (error?.code !== 'EEXIST') {
        throw error;
      }
    }
    if (handle !== undefined) {
      try {
        await handle.writeFile(`${process.pid}\n`, 'utf8');
        return await handle.stat();
      } catch (error) {
        await reportCleanup(() => unlink(lockPath), `could not remove ${LOCK_LABEL}`);
        throw error;
      } finally {
        await reportCleanup(() => handle.close(), `could not close ${LOCK_LABEL}`);
      }
    }
    const observed = await readLock();
    if (observed !== null && staleLock(observed)) {
      shutdown.signal.throwIfAborted();
      await reapStaleLock(observed);
    }
    const remaining = deadline - performance.now();
    if (remaining > 0) {
      await delay(Math.min(GROUP_POLL_MS, remaining), undefined, { signal: shutdown.signal });
    }
  } while (performance.now() < deadline);
  throw new Failure(`could not acquire ${LOCK_LABEL} within ${LOCK_TIMEOUT_MS / 1000} s`);
}

/** Deletes only the lock this invocation acquired. */
async function releasePublicationLock(owned) {
  const current = await readLock();
  if (current !== null && current.pid === process.pid && sameFile(current.file, owned)) {
    await unlink(lockPath);
  }
}

/** Replaces both outputs under the lock, restoring the previous pair if a rename fails. */
async function publish(freshPaths) {
  shutdown.signal.throwIfAborted();
  await mkdir(path.dirname(lockPath), { recursive: true });
  const locked = await acquirePublicationLock();
  const prepared = [];
  try {
    try {
      for (const [index, target] of targets.entries()) {
        shutdown.signal.throwIfAborted();
        const dir = path.dirname(target.path);
        await mkdir(dir, { recursive: true });
        shutdown.signal.throwIfAborted();
        const previous = await readIfPresent(target.path);
        shutdown.signal.throwIfAborted();
        const temporary = path.join(dir, `.${path.basename(target.path)}.${randomUUID()}.tmp`);
        prepared.push({ target, previous, temporary, replaced: false });
        try {
          await copyFile(freshPaths[index], temporary, constants.COPYFILE_EXCL);
        } catch (error) {
          if (error?.code === 'EEXIST') {
            prepared.pop();
          }
          throw error;
        }
      }
      shutdown.signal.throwIfAborted();
      // After the first rename, finish or roll back as a unit even if interrupted.
      for (const entry of prepared) {
        await rename(entry.temporary, entry.target.path);
        entry.replaced = true;
      }
    } catch (error) {
      for (const { target, temporary, previous, replaced } of prepared) {
        if (replaced) {
          await reportCleanup(async () => {
            if (previous === null) {
              await unlink(target.path);
            } else {
              await writeFile(temporary, previous, { flag: 'wx' });
              await rename(temporary, target.path);
            }
          }, `could not restore ${target.label}`);
        }
      }
      shutdown.signal.throwIfAborted();
      throw new Failure(`could not publish the OpenAPI artifacts${diagnosticCode(error)}`);
    } finally {
      for (const { target, temporary } of prepared) {
        await reportCleanup(
          () => rm(temporary, { force: true }),
          `could not remove the staged copy of ${target.label}`,
        );
      }
    }
  } finally {
    await reportCleanup(() => releasePublicationLock(locked), `could not remove ${LOCK_LABEL}`);
  }
}

async function generate(freshPaths) {
  await publish(freshPaths);
  shutdown.signal.throwIfAborted();
  for (const target of targets) {
    console.log(`wrote ${target.label}`);
  }
  return 0;
}

async function check(freshPaths) {
  const staleLines = [];
  for (const [index, target] of targets.entries()) {
    shutdown.signal.throwIfAborted();
    const committed = await readIfPresent(target.path);
    shutdown.signal.throwIfAborted();
    const fresh = await readFile(freshPaths[index]);
    if (committed !== null && committed.equals(fresh)) {
      continue;
    }

    // Still stale: the comparison is byte for byte. The note only saves a search for the cause.
    const onlyLineEndings =
      committed !== null && committed.toString('utf8').replaceAll('\r\n', '\n') === fresh.toString('utf8');
    staleLines.push(`stale: ${target.label}${onlyLineEndings ? ' (line endings differ; check core.autocrlf)' : ''}`);
  }

  shutdown.signal.throwIfAborted();
  if (staleLines.length > 0) {
    for (const line of staleLines) {
      console.error(line);
    }
    console.error('run npm run api:generate');
    return 1;
  }

  console.log(`openapi: ${targets[0].label} and ${targets[1].label} are up to date`);
  return 0;
}

/** Owns the entire staging lifetime, separately from child and publication cleanup. */
async function processArtifacts(mode) {
  const dir = await createStaging();
  try {
    shutdown.signal.throwIfAborted();
    const freshPaths = await generateInto(dir);
    shutdown.signal.throwIfAborted();
    return await (mode === 'generate' ? generate(freshPaths) : check(freshPaths));
  } finally {
    await removeStaging(dir);
  }
}

/** Signals cancellation; the running operation owns and awaits all of its cleanup. */
function onInterrupt() {
  if (!interrupted) {
    interrupted = true;
    shutdown.abort();
  }
}

async function main(argv) {
  const [mode] = argv;
  if (argv.length === 1 && (mode === '--help' || mode === '-h')) {
    console.log(HELP);
    process.exitCode = 0;
    return;
  }
  if (argv.length !== 1 || (mode !== 'generate' && mode !== 'check')) {
    console.error(USAGE);
    process.exitCode = 2;
    return;
  }

  process.on('SIGINT', onInterrupt);
  process.on('SIGTERM', onInterrupt);
  try {
    process.exitCode = await processArtifacts(mode);
  } catch (error) {
    if (!interrupted) {
      const diagnostic = error instanceof Failure ? error.message : `unexpected error${diagnosticCode(error)}`;
      console.error(`openapi.mjs ${mode} failed: ${diagnostic}`);
      process.exitCode = 1;
    }
  } finally {
    for (const diagnostic of cleanupFailures) {
      console.error(`openapi.mjs ${mode} cleanup failed: ${diagnostic}`);
    }
    if (interrupted) {
      console.error(`openapi.mjs ${mode} interrupted`);
      process.exitCode = 130;
    } else if (cleanupFailures.length > 0) {
      process.exitCode = 1;
    }
    process.off('SIGINT', onInterrupt);
    process.off('SIGTERM', onInterrupt);
  }
}

await main(process.argv.slice(2));
