// Generates the client's two committed contract artefacts from the API, and checks them for staleness:
//
//   openapi/openapi.json   the running API's /openapi/v1.json, re-serialised with 2-space indentation and one
//                          trailing newline;
//   src/api/schema.d.ts    openapi-typescript output over that document, with no flags.
//
// Usage: node scripts/openapi.mjs <generate|check>
//   generate  builds and starts the API, then writes both files (`npm run api:generate`).
//   check     generates both files into a temporary directory and compares them byte for byte with the
//             committed ones, naming each stale file (`npm run lint`).
//
// Exit codes: 0 written, or up to date; 1 stale, or generation failed; 2 usage error; 130 interrupted.
//
// Needs the .NET SDK 10.0.4xx (the root global.json selects it) and `npm ci` in web/; no database. The API runs on
// a free 127.0.0.1 port with every connection-string setting removed, so the document depends neither on a
// database nor on the caller's listen settings. Paths resolve from this file, so any working directory works.
//
// The document is written exactly as served apart from the re-serialisation: no key sorting and no edits. Its
// determinism belongs to the API (src/EpiInfo.Api/OpenApi/StableDocumentTransformer.cs), so a difference
// between two generations is fixed there, never here.

import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const webDir = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

// Relative to webDir, the working directory of every child process, as the documented commands write it.
const apiProjectArg = '../src/EpiInfo.Api/EpiInfo.Api.csproj';

const targets = [
  { label: 'openapi/openapi.json', path: path.join(webDir, 'openapi', 'openapi.json') },
  { label: 'src/api/schema.d.ts', path: path.join(webDir, 'src', 'api', 'schema.d.ts') },
];

const READY_TIMEOUT_MS = 120_000;
const POLL_INTERVAL_MS = 500;
const REQUEST_TIMEOUT_MS = 5_000;
const STOP_GRACE_MS = 10_000;
const GROUP_POLL_MS = 100;
const OUTPUT_TAIL_BYTES = 64 * 1024;
const USAGE = 'usage: node scripts/openapi.mjs <generate|check>';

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

// What an interrupt must clean up before the process exits: the running API and the check's temporary directory.
const interruption = { api: null, tempDir: null, handling: false };

function messageOf(error) {
  return error instanceof Error ? error.message : String(error);
}

function describeExit({ code, signal }) {
  return code === null ? `signal ${signal ?? 'unknown'}` : `exit ${code}`;
}

function spawnError(command, error) {
  if (error?.code === 'ENOENT' && command === 'dotnet') {
    return new Error('dotnet was not found on PATH; install the .NET SDK 10.0.4xx');
  }
  return new Error(`could not run ${path.basename(command)}: ${messageOf(error)}`);
}

/**
 * Runs a command to completion with an argument array and no shell.
 *
 * @param {string} command
 * @param {string[]} args
 * @param {{ cwd?: string, env?: Record<string, string | undefined>, stdio?: 'inherit' | 'ignore' }} [options]
 * @returns {Promise<{ code: number | null, signal: string | null }>}
 */
function run(command, args, options = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, {
      cwd: options.cwd,
      env: options.env,
      stdio: options.stdio ?? 'inherit',
      windowsHide: true,
    });
    child.on('error', (error) => reject(spawnError(command, error)));
    child.once('exit', (code, signal) => resolve({ code, signal }));
  });
}

/** Asks the OS for a free TCP port on 127.0.0.1 and releases it for the API to bind. */
function freePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close((error) => (error ? reject(error) : resolve(port)));
    });
  });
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
      throw new Error(`${pkg} is not installed; run npm ci in web/`);
    }
    throw error;
  }

  const bin = typeof manifest.bin === 'string' ? manifest.bin : manifest.bin?.[binName];
  if (typeof bin !== 'string' || bin === '') {
    throw new Error(`${pkg} declares no ${binName} binary; run npm ci in web/`);
  }
  return path.resolve(packageDir, bin);
}

// The lower-cased configuration key .NET reads from an environment variable name: the legacy connection-string
// prefixes (SQLCONNSTR_ and the rest) become ConnectionStrings:, `__` becomes `:`, and the ASPNETCORE_ and
// DOTNET_ prefixes are dropped, because WebApplication.CreateBuilder reads the prefixed variables as well.
function configurationKey(name) {
  return name
    .toLowerCase()
    .replace(
      /^(?:mysql|sqlazure|sql|postgresql|apihub|docdb|eventhub|notificationhub|rediscache|servicebus|custom)connstr_/,
      'connectionstrings:',
    )
    .replaceAll('__', ':')
    .replace(/^(?:aspnetcore|dotnet)_/, '');
}

/**
 * The API's environment: the caller's, minus every variable that sets a connection string, a listen URL, a port
 * or a Kestrel endpoint under any spelling, plus the one loopback URL and the cleared port variables.
 *
 * @param {number} port
 * @returns {Record<string, string | undefined>}
 */
function apiEnvironment(port) {
  const env = Object.fromEntries(
    Object.entries(process.env).filter(([name]) => {
      const key = configurationKey(name);
      return !(
        key.startsWith('connectionstrings:') ||
        key === 'urls' ||
        /^(?:(?:aspnetcore|dotnet)_)?https?_ports$/.test(key) ||
        key === 'kestrel:endpoints' ||
        key.startsWith('kestrel:endpoints:')
      );
    }),
  );

  // The unprefixed variable overrides the Urls of appsettings.json; ASPNETCORE_URLS would not.
  env.Urls = `http://127.0.0.1:${port}`;
  for (const name of PORT_VARIABLES) {
    env[name] = '';
  }
  return env;
}

/** Keeps the last OUTPUT_TAIL_BYTES of a stream, so a chatty API can neither block on a full pipe nor exhaust memory. */
function outputTail() {
  let buffer = Buffer.alloc(0);
  return {
    push(chunk) {
      buffer = Buffer.concat([buffer, chunk]);
      if (buffer.length > OUTPUT_TAIL_BYTES) {
        buffer = buffer.subarray(buffer.length - OUTPUT_TAIL_BYTES);
      }
    },
    text() {
      return buffer.toString('utf8').trim();
    },
  };
}

function capturedOutput(api) {
  let text = '';
  for (const [name, tail] of [['stderr', api.stderr], ['stdout', api.stdout]]) {
    const output = tail.text();
    if (output !== '') {
      text += `\n--- API ${name} (last ${OUTPUT_TAIL_BYTES / 1024} KiB) ---\n${output}`;
    }
  }
  return text;
}

/**
 * Starts the built API with `dotnet run`. On POSIX the child leads its own process group, so stopping the group
 * also stops the API process that `dotnet run` starts.
 */
function startApi(port) {
  const child = spawn('dotnet', ['run', '--project', apiProjectArg, '--no-build', '--no-launch-profile'], {
    cwd: webDir,
    env: apiEnvironment(port),
    stdio: ['ignore', 'pipe', 'pipe'],
    detached: process.platform !== 'win32',
    windowsHide: true,
  });

  const api = {
    child,
    stdout: outputTail(),
    stderr: outputTail(),
    exitStatus: null,
    error: null,
    stopping: null,
    exited: null,
  };
  child.stdout?.on('data', (chunk) => api.stdout.push(chunk));
  child.stderr?.on('data', (chunk) => api.stderr.push(chunk));

  api.exited = new Promise((resolve) => {
    const settle = (status) => {
      if (api.exitStatus === null) {
        api.exitStatus = status;
        resolve(status);
      }
    };
    child.once('exit', (code, signal) => settle({ code, signal }));
    child.on('error', (error) => {
      api.error = spawnError('dotnet', error);
      // Without a pid the process never started, and no exit event follows.
      if (child.pid === undefined) {
        settle({ code: null, signal: null });
      }
    });
  });
  return api;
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
  } catch (error) {
    if (error?.code !== 'ESRCH') {
      throw error;
    }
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

// Waits for `dotnet run` to exit, then for the rest of its process group (the API itself) to go. Polling stops at
// the first ESRCH: while any member lives, the group id cannot be reused by another process.
async function groupEndsWithin(api, pgid, ms) {
  const deadline = Date.now() + ms;
  if (!(await settlesWithin(api.exited, ms))) {
    return false;
  }
  while (groupAlive(pgid)) {
    if (Date.now() >= deadline) {
      return false;
    }
    await delay(GROUP_POLL_MS);
  }
  return true;
}

async function terminate(api) {
  const { pid } = api.child;
  if (api.exitStatus !== null || pid === undefined) {
    return;
  }

  if (process.platform === 'win32') {
    await run('taskkill', ['/pid', String(pid), '/T', '/F'], { stdio: 'ignore' }).catch(() => undefined);
    if (!(await settlesWithin(api.exited, STOP_GRACE_MS))) {
      throw new Error(`the API process did not stop within ${STOP_GRACE_MS / 1000} s`);
    }
    return;
  }

  signalGroup(pid, 'SIGTERM');
  if (await groupEndsWithin(api, pid, STOP_GRACE_MS)) {
    return;
  }
  signalGroup(pid, 'SIGKILL');
  if (!(await groupEndsWithin(api, pid, STOP_GRACE_MS))) {
    throw new Error(`the API process did not stop within ${(2 * STOP_GRACE_MS) / 1000} s`);
  }
}

/** Stops the API and the process it started; repeated calls share one stop. */
function stopApi(api) {
  api.stopping ??= terminate(api);
  return api.stopping;
}

/** Polls the API until it serves the document, and returns the document text. */
async function waitForDocument(port, api) {
  const url = `http://127.0.0.1:${port}/openapi/v1.json`;
  const deadline = Date.now() + READY_TIMEOUT_MS;
  while (Date.now() < deadline) {
    if (api.error !== null && api.exitStatus !== null) {
      throw api.error;
    }
    if (api.exitStatus !== null) {
      throw new Error(
        `the API exited before serving /openapi/v1.json (${describeExit(api.exitStatus)})${capturedOutput(api)}`,
      );
    }

    try {
      const response = await fetch(url, { signal: AbortSignal.timeout(REQUEST_TIMEOUT_MS) });
      if (response.status === 200) {
        return await response.text();
      }
      await response.arrayBuffer();
    } catch {
      // Not listening yet, or the request timed out: poll again.
    }
    await delay(POLL_INTERVAL_MS);
  }

  throw new Error(`the API did not serve /openapi/v1.json within ${READY_TIMEOUT_MS / 1000} s${capturedOutput(api)}`);
}

function parseDocument(text) {
  let doc;
  try {
    doc = JSON.parse(text);
  } catch {
    throw new Error('unexpected OpenAPI document: the response is not JSON');
  }
  if (
    typeof doc !== 'object' ||
    doc === null ||
    typeof doc.openapi !== 'string' ||
    typeof doc.paths !== 'object' ||
    doc.paths === null ||
    Array.isArray(doc.paths)
  ) {
    throw new Error('unexpected OpenAPI document');
  }
  return doc;
}

/**
 * Builds the API, serves the document from it, writes the document to openapiPath and the generated types to
 * schemaPath. Both modes call it with the same steps and flags, so `check` reproduces `generate` exactly.
 */
async function generateInto(openapiPath, schemaPath) {
  // Resolved first, so a missing `npm ci` fails before the build.
  const generator = await packageBin('openapi-typescript', 'openapi-typescript');

  const build = await run('dotnet', ['build', apiProjectArg, '--nologo'], { cwd: webDir });
  if (build.code !== 0) {
    throw new Error(`dotnet build failed (${describeExit(build)})`);
  }

  const port = await freePort();
  const api = startApi(port);
  interruption.api = api;
  try {
    const doc = parseDocument(await waitForDocument(port, api));
    await mkdir(path.dirname(openapiPath), { recursive: true });
    await writeFile(openapiPath, JSON.stringify(doc, null, 2) + '\n', 'utf8');
  } finally {
    await stopApi(api);
    interruption.api = null;
  }

  await mkdir(path.dirname(schemaPath), { recursive: true });
  const generated = await run(process.execPath, [generator, openapiPath, '-o', schemaPath], { cwd: webDir });
  if (generated.code !== 0) {
    throw new Error(`openapi-typescript failed (${describeExit(generated)})`);
  }
}

async function generate() {
  await generateInto(targets[0].path, targets[1].path);
  for (const target of targets) {
    console.log(`wrote ${target.label}`);
  }
  return 0;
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

async function check() {
  const tempDir = await mkdtemp(path.join(os.tmpdir(), 'epiinfo-openapi-'));
  interruption.tempDir = tempDir;
  try {
    const freshPaths = [path.join(tempDir, 'openapi.json'), path.join(tempDir, 'schema.d.ts')];
    await generateInto(freshPaths[0], freshPaths[1]);

    const staleLines = [];
    for (const [index, target] of targets.entries()) {
      const committed = await readIfPresent(target.path);
      const fresh = await readFile(freshPaths[index]);
      if (committed !== null && committed.equals(fresh)) {
        continue;
      }

      // Still stale: the comparison is byte for byte. The note only saves a search for the cause.
      const onlyLineEndings =
        committed !== null && committed.toString('utf8').replaceAll('\r\n', '\n') === fresh.toString('utf8');
      staleLines.push(`stale: ${target.label}${onlyLineEndings ? ' (line endings differ; check core.autocrlf)' : ''}`);
    }

    if (staleLines.length > 0) {
      for (const line of staleLines) {
        console.error(line);
      }
      console.error('run npm run api:generate');
      return 1;
    }

    console.log(`openapi: ${targets[0].label} and ${targets[1].label} are up to date`);
    return 0;
  } finally {
    await rm(tempDir, { recursive: true, force: true });
    interruption.tempDir = null;
  }
}

// A terminal interrupt reaches this process and its foreground children, but not the API, which runs in its own
// process group; so the handler stops the API and removes the temporary directory before exiting.
async function onInterrupt() {
  if (interruption.handling) {
    return;
  }
  interruption.handling = true;
  try {
    if (interruption.api !== null) {
      await stopApi(interruption.api);
    }
    if (interruption.tempDir !== null) {
      await rm(interruption.tempDir, { recursive: true, force: true });
    }
  } catch (error) {
    console.error(`openapi.mjs: cleanup after interrupt failed: ${messageOf(error)}`);
  } finally {
    process.exit(130);
  }
}

async function main(argv) {
  const [mode] = argv;
  if (argv.length !== 1 || (mode !== 'generate' && mode !== 'check')) {
    console.error(USAGE);
    process.exitCode = 2;
    return;
  }

  process.on('SIGINT', onInterrupt);
  process.on('SIGTERM', onInterrupt);
  try {
    process.exitCode = mode === 'generate' ? await generate() : await check();
  } catch (error) {
    console.error(`openapi.mjs ${mode} failed: ${messageOf(error)}`);
    process.exitCode = 1;
  } finally {
    process.off('SIGINT', onInterrupt);
    process.off('SIGTERM', onInterrupt);
  }
}

await main(process.argv.slice(2));
