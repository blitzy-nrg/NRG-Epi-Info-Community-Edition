// SC-11 latency report (P2). Report only: it is never enforced, belongs to no package.json script and no
// documented build step, and always exits 0.
//
// Run it from web/ once EpiRehearsal is loaded and the connection variables that e2e/support/env.js reads are set
// (ConnectionStrings__EpiInfo, or MSSQL_SA_PASSWORD with SQL_HOST):
//
//   node scripts/latency-report.mjs
//
// It checks the database identity with e2e/support/sql-probe.cs, starts the API on a free loopback port the way
// the Playwright webServer does, times 100 sequential GET .../records/at/{position} calls spread over the active
// CaseReport records and then 100 sequential POST saves of new records, each holding a perf-<guid> marker, and
// soft-deletes every record it created. Stdout then holds exactly two JSON lines, one per endpoint:
//
//   {"endpoint":"GET /api/forms/{viewId}/records/at/{position}","attempted":100,"succeeded":100,"failed":0,
//    "p95Ms":12.3,"targetMs":300,"met":true}
//
// p95Ms is the nearest-rank 95th percentile of the successful samples, in milliseconds to 0.1, or null without one.
// met holds only for 100 attempted samples, none failed and p95Ms within targetMs. When the report cannot measure
// at all, stdout holds the single line "not measured" and stderr a fixed reason. Neither stream ever carries the
// connection string, an environment value or the output of the API or the probe.

import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import net from 'node:net';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import process from 'node:process';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { apiEnvironment, probeEnvironment, requireConnectionString } from '../e2e/support/env.js';

// Every child runs from web/, so the relative paths match the commands of playwright.config.js and the smoke test.
const webDir = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

const FORM_NAME = 'CaseReport';
const SAMPLE_COUNT = 100;
const AT_ENDPOINT = 'GET /api/forms/{viewId}/records/at/{position}';
const AT_TARGET_MS = 300;
const POST_ENDPOINT = 'POST /api/forms/{viewId}/records';
const POST_TARGET_MS = 500;

// The smoke test's marker-field rule: room for its 47-character edited marker. A perf marker has 41 characters.
const MARKER_PREFIX = 'perf-';
const MARKER_MIN_CAPACITY = 47;

// The first run of the file-based probe restores and compiles it.
const PROBE_TIMEOUT_MS = 300_000;
const EXPECTED_DATABASE = 'EpiRehearsal';

// The Playwright webServer budget. /health answers 503 until SQL Server answers, and polling continues through it.
const HEALTH_DEADLINE_MS = 180_000;
const HEALTH_INTERVAL_MS = 500;
const HEALTH_REQUEST_TIMEOUT_MS = 5_000;

const REQUEST_TIMEOUT_MS = 30_000;
const STOP_GRACE_MS = 10_000;
const STOP_POLL_MS = 100;
const OUTPUT_TAIL_CHARS = 64 * 1024;
const LIST_PAGE_SIZE = 200;

const isWindows = process.platform === 'win32';

// The first interrupt stops measuring and lets the cleanup run; a second one abandons the cleanup too.
const interruption = new AbortController();
const abandonment = new AbortController();
const INTERRUPTED_REASON = 'the measurement was interrupted';

let notMeasuredPrinted = false;

/**
 * Reports that no result can be given: "not measured" once on stdout, and the reason on stderr. Every reason is a
 * fixed sentence chosen here, never an environment value or text received from the API or a child process.
 *
 * @param {string} reason
 */
function notMeasured(reason) {
  if (!notMeasuredPrinted) {
    notMeasuredPrinted = true;
    process.stdout.write('not measured\n');
  }
  process.stderr.write(`latency-report: ${reason}\n`);
}

function onSignal() {
  if (!interruption.signal.aborted) {
    process.stderr.write(
      'latency-report: interrupted; soft-deleting created records before stopping (interrupt again to skip)\n',
    );
    interruption.abort();
  } else if (!abandonment.signal.aborted) {
    process.stderr.write('latency-report: interrupted again; abandoning the cleanup and stopping the API\n');
    abandonment.abort();
  }
}

/** @returns {Promise<number>} A loopback port that was free a moment ago. */
function freePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const address = server.address();
      const port = typeof address === 'object' && address !== null ? address.port : 0;
      server.close(() => (port > 0 ? resolve(port) : reject(new Error('No loopback port was assigned.'))));
    });
  });
}

/**
 * Starts `dotnet` with an argument array and no shell. On POSIX the child leads its own process group, so the
 * terminal's Ctrl+C reaches only this script, which then cleans up before it stops the whole tree.
 *
 * @param {string[]} args
 * @param {Record<string, string | undefined>} env
 * @param {boolean} captureStdout Keeps the last 64 KiB of stdout; otherwise all output is discarded.
 */
function launch(args, env, captureStdout) {
  const child = spawn('dotnet', args, {
    cwd: webDir,
    env,
    // Child output is never echoed, because only fixed sentences may be printed, so the API's output and the
    // probe's stderr go nowhere instead of into buffers nothing reads. Only the probe's stdout is read.
    stdio: ['ignore', captureStdout ? 'pipe' : 'ignore', 'ignore'],
    detached: !isWindows,
    windowsHide: true,
  });

  const handle = { child, stdout: '', exit: null, stopping: null, exited: null };
  if (captureStdout && child.stdout !== null) {
    child.stdout.setEncoding('utf8');
    child.stdout.on('data', (chunk) => {
      handle.stdout = (handle.stdout + chunk).slice(-OUTPUT_TAIL_CHARS);
    });
  }
  handle.exited = new Promise((resolve) => {
    // A child that cannot be spawned emits 'error' and may never emit 'close'.
    child.once('error', () => {
      handle.exit ??= { code: null, started: false };
      resolve(handle.exit);
    });
    // 'close' rather than 'exit': it follows the end of stdout, so the captured tail is complete.
    child.once('close', (code) => {
      handle.exit ??= { code, started: true };
      resolve(handle.exit);
    });
  });
  return handle;
}

/**
 * @param {number} pid
 * @param {NodeJS.Signals | 0} signal
 * @returns {boolean} Whether the process group still received the signal.
 */
function signalGroup(pid, signal) {
  try {
    process.kill(-pid, signal);
    return true;
  } catch (error) {
    // EPERM still means the group exists; ESRCH means every member is gone.
    return error?.code === 'EPERM';
  }
}

/**
 * Stops a launched child and everything it started: SIGTERM to its process group, then SIGKILL after 10 s on
 * POSIX, or `taskkill /T /F` on Windows. Safe to call more than once.
 *
 * @param {ReturnType<typeof launch>} handle
 */
function stopTree(handle) {
  handle.stopping ??= (async () => {
    const pid = handle.child.pid;
    if (pid === undefined) return;

    if (isWindows) {
      if (handle.exit === null) {
        const killer = spawn('taskkill', ['/pid', String(pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true });
        await new Promise((resolve) => {
          killer.once('error', resolve);
          killer.once('exit', resolve);
        });
      }
      await waitFor(handle.exited, STOP_GRACE_MS);
      return;
    }

    // The API outlives `dotnet run` for a moment, so the group is watched rather than the direct child alone.
    if (!signalGroup(pid, 'SIGTERM')) return;
    const deadline = performance.now() + STOP_GRACE_MS;
    while (signalGroup(pid, 0) && performance.now() < deadline) {
      await delay(STOP_POLL_MS);
    }
    if (signalGroup(pid, 0)) {
      signalGroup(pid, 'SIGKILL');
    }
    await waitFor(handle.exited, STOP_GRACE_MS);
  })();
  return handle.stopping;
}

const TIMED_OUT = Symbol('timed out');

/**
 * Settles with the promise's value, or with TIMED_OUT after `ms`, or when `signal` aborts.
 *
 * @template T
 * @param {Promise<T>} promise
 * @param {number} ms
 * @param {AbortSignal} [signal]
 * @returns {Promise<T | typeof TIMED_OUT>}
 */
async function waitFor(promise, ms, signal) {
  const timer = new AbortController();
  const stop = signal === undefined ? timer.signal : AbortSignal.any([timer.signal, signal]);
  try {
    return await Promise.race([
      promise,
      delay(ms, TIMED_OUT, { signal: stop }).catch(() => TIMED_OUT),
    ]);
  } finally {
    // Releases the timer, so a settled wait never keeps the process alive.
    timer.abort();
  }
}

/**
 * @param {number} ms
 * @param {AbortSignal} cancel
 */
function requestSignal(ms, cancel) {
  return AbortSignal.any([AbortSignal.timeout(ms), cancel]);
}

/**
 * Times one request from just before it is sent until its whole body is read. A network error, a timeout or an
 * interrupt gives a sample with a null duration, which counts as failed.
 *
 * @param {string} url
 * @param {RequestInit} [init]
 * @returns {Promise<{ ms: number | null, status: number | null, body: string | null }>}
 */
async function timed(url, init = {}) {
  const t0 = performance.now();
  try {
    const response = await fetch(url, { ...init, signal: requestSignal(REQUEST_TIMEOUT_MS, interruption.signal) });
    const body = await response.text();
    return { ms: performance.now() - t0, status: response.status, body };
  } catch {
    return { ms: null, status: null, body: null };
  }
}

/**
 * @param {string} url
 * @param {AbortSignal} cancel
 * @returns {Promise<{ status: number | null, body: unknown }>} A null status when no response arrived; an
 *   undefined body when the response was not JSON.
 */
async function getJson(url, cancel) {
  try {
    const response = await fetch(url, { signal: requestSignal(REQUEST_TIMEOUT_MS, cancel) });
    const text = await response.text();
    return { status: response.status, body: parseJson(text) };
  } catch {
    return { status: null, body: undefined };
  }
}

/** @param {string | null} text */
function parseJson(text) {
  if (text === null) return undefined;
  try {
    return JSON.parse(text);
  } catch {
    return undefined;
  }
}

/** @param {unknown} value */
function isObject(value) {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/**
 * The nearest-rank 95th percentile, rounded to 0.1 ms, or null without samples.
 *
 * @param {number[]} samples
 */
function p95(samples) {
  if (samples.length === 0) return null;
  const sorted = [...samples].sort((a, b) => a - b);
  const rank = Math.ceil(0.95 * sorted.length);
  return Math.round(sorted[rank - 1] * 10) / 10;
}

/**
 * @param {string} endpoint
 * @param {number} targetMs
 * @param {{ attempted: number, failed: number, durations: number[] }} tally
 */
function resultLine(endpoint, targetMs, tally) {
  const p95Ms = p95(tally.durations);
  return {
    endpoint,
    attempted: tally.attempted,
    succeeded: tally.durations.length,
    failed: tally.failed,
    p95Ms,
    targetMs,
    met: tally.attempted === SAMPLE_COUNT && tally.failed === 0 && p95Ms !== null && p95Ms <= targetMs,
  };
}

/** @param {{ code: number | null, started: boolean }} exit */
function describeExit(exit) {
  if (!exit.started) return 'did not start';
  return exit.code === null ? 'stopped by a signal' : `exit ${exit.code}`;
}

/**
 * Sends one untimed request, reads its body and returns the status, or null when no response arrived.
 *
 * @param {string} url
 * @param {RequestInit} init
 * @param {number} ms
 * @param {AbortSignal} cancel
 */
async function statusOf(url, init, ms, cancel) {
  try {
    const response = await fetch(url, { ...init, signal: requestSignal(ms, cancel) });
    await response.arrayBuffer();
    return response.status;
  } catch {
    return null;
  }
}

/**
 * Runs `sql-probe.cs --identity`, which prints DB_NAME() and exits 0 only for a loaded EpiRehearsal. Its output is
 * read, never echoed; `dotnet run` may print build output first, so only the last non-empty line counts.
 *
 * @returns {Promise<string | null>} null when the identity holds, otherwise the reason.
 */
async function checkIdentity() {
  const probe = launch(['run', 'e2e/support/sql-probe.cs', '--', '--identity'], probeEnvironment(), true);
  const exit = await waitFor(probe.exited, PROBE_TIMEOUT_MS, interruption.signal);
  if (exit === TIMED_OUT) {
    await stopTree(probe);
    return interruption.signal.aborted ? INTERRUPTED_REASON : 'database identity check timed out after 300 s';
  }

  const lines = probe.stdout.split(/\r?\n/).map((line) => line.trim()).filter((line) => line !== '');
  if (exit.code === 0 && lines.at(-1) === EXPECTED_DATABASE) return null;
  return `database identity check failed (sql-probe ${describeExit(exit)})`;
}

/**
 * Polls /health until it answers 200 while the started API is still running.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @returns {Promise<string | null>} null once healthy, otherwise the reason.
 */
async function waitHealthy(api, base) {
  const deadline = performance.now() + HEALTH_DEADLINE_MS;
  for (;;) {
    if (interruption.signal.aborted) return INTERRUPTED_REASON;
    if (api.exit !== null) return `the API did not become healthy (dotnet run ${describeExit(api.exit)})`;
    if (performance.now() >= deadline) return 'the API did not become healthy within 180 s';

    const status = await statusOf(`${base}/health`, {}, HEALTH_REQUEST_TIMEOUT_MS, interruption.signal);
    if (status === 200 && api.exit === null) return null;
    await delay(HEALTH_INTERVAL_MS, undefined, { signal: interruption.signal }).catch(() => undefined);
  }
}

/**
 * True once measuring must stop: on an interrupt, or when the started API has exited, in which case whatever
 * answers on its port is not the server this report started.
 *
 * @param {ReturnType<typeof launch>} api
 */
function halted(api) {
  return interruption.signal.aborted || api.exit !== null;
}

/**
 * One setup GET that must answer 200 with JSON. On any other outcome it reports "not measured" and returns
 * undefined.
 *
 * @param {string} base
 * @param {string} route The request path, which names no environment value.
 * @returns {Promise<unknown>}
 */
async function setupGet(base, route) {
  const { status, body } = await getJson(`${base}${route}`, interruption.signal);
  if (interruption.signal.aborted) {
    notMeasured(INTERRUPTED_REASON);
  } else if (status === null) {
    notMeasured(`setup request failed (${route} no response)`);
  } else if (status !== 200) {
    notMeasured(`setup request failed (${route} ${status})`);
  } else if (body === undefined) {
    notMeasured(`setup request failed (${route} invalid JSON)`);
  } else {
    return body;
  }
  return undefined;
}

/**
 * The marker field, by the smoke test's rule: the first grid column that is a writable text field without a
 * pattern and with room for the marker. The name always comes from the definition.
 *
 * @param {Record<string, unknown>} definition
 * @returns {string | null}
 */
function markerFieldOf(definition) {
  const fields = definition.pages
    .flatMap((page) => (isObject(page) && Array.isArray(page.fields) ? page.fields : []))
    .filter(isObject);
  for (const name of definition.gridColumns) {
    if (typeof name !== 'string') continue;
    const field = fields.find((candidate) => candidate.name === name);
    const validation = field?.validation;
    if (field?.fieldType === 'text' && isObject(validation) && validation.readOnly === false &&
        validation.pattern === null &&
        (validation.maxLength === null ||
          (typeof validation.maxLength === 'number' && validation.maxLength >= MARKER_MIN_CAPACITY))) {
      return name;
    }
  }
  return null;
}

/** @param {string | null} body The body of a 201 save. */
function createdIdOf(body) {
  const record = parseJson(body);
  return isObject(record) && typeof record.globalRecordId === 'string' && record.globalRecordId !== ''
    ? record.globalRecordId : null;
}

function newTally() {
  return { attempted: 0, failed: 0, durations: [] };
}

/**
 * Times GET .../records/at/{position} at 100 positions spread evenly over the active set, first to last.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @param {number} viewId
 * @param {number} count The active count, read before any save.
 */
async function sampleAt(api, base, viewId, count) {
  const tally = newTally();
  if (count < 1) {
    process.stderr.write(`latency-report: ${FORM_NAME} has no active records; ${AT_ENDPOINT} was not sampled\n`);
    return tally;
  }

  const positions = Array.from(
    { length: SAMPLE_COUNT },
    (_, i) => 1 + Math.floor((i * (count - 1)) / (SAMPLE_COUNT - 1)),
  );
  for (const position of positions) {
    if (halted(api)) break;
    tally.attempted += 1;
    const sample = await timed(`${base}/api/forms/${viewId}/records/at/${position}`);
    if (sample.status === 200 && sample.ms !== null) tally.durations.push(sample.ms);
    else tally.failed += 1;
  }
  return tally;
}

/**
 * Times 100 sequential saves of new records, each holding only a fresh perf-<guid> marker. Every created id goes
 * into `created`. A save whose outcome is unknown (no response, a server error, or a 201 without an id) leaves
 * its marker in `uncertain`, so the cleanup can still find a record that committed.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @param {number} viewId
 * @param {string | null} markerField
 * @param {string[]} created
 * @param {string[]} uncertain
 */
async function samplePost(api, base, viewId, markerField, created, uncertain) {
  const tally = newTally();
  if (markerField === null) {
    process.stderr.write(
      `latency-report: no ${FORM_NAME} grid field can hold the perf marker; ${POST_ENDPOINT} was not sampled\n`,
    );
    return tally;
  }

  for (let i = 0; i < SAMPLE_COUNT; i += 1) {
    if (halted(api)) break;
    const marker = MARKER_PREFIX + randomUUID();
    tally.attempted += 1;
    const sample = await timed(`${base}/api/forms/${viewId}/records`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ values: { [markerField]: marker } }),
    });

    const id = sample.status === 201 ? createdIdOf(sample.body) : null;
    if (id !== null && sample.ms !== null) {
      created.push(id);
      tally.durations.push(sample.ms);
    } else {
      tally.failed += 1;
      // A 4xx is rejected before any write.
      if (sample.status === null || sample.status === 201 || sample.status >= 500) uncertain.push(marker);
    }
  }
  return tally;
}

/**
 * Soft-deletes every record this report created, sequentially and untimed. Markers of saves with an unknown
 * outcome are first looked up through the list's q filter. Only a second interrupt cuts this short.
 *
 * @param {string} base
 * @param {number} viewId
 * @param {string | null} markerField
 * @param {string[]} created
 * @param {string[]} uncertain
 */
async function softDeleteCreated(base, viewId, markerField, created, uncertain) {
  const cancel = abandonment.signal;
  let remaining = 0;

  for (const marker of uncertain) {
    const listed = cancel.aborted ? { status: null, body: undefined } : await getJson(
      `${base}/api/forms/${viewId}/records?q=${encodeURIComponent(marker)}&pageSize=${LIST_PAGE_SIZE}`, cancel);
    if (listed.status !== 200 || !isObject(listed.body) || !Array.isArray(listed.body.items)) {
      remaining += 1;
      continue;
    }
    for (const item of listed.body.items) {
      if (isObject(item) && isObject(item.values) && markerField !== null && item.values[markerField] === marker &&
          typeof item.globalRecordId === 'string' && !created.includes(item.globalRecordId)) {
        created.push(item.globalRecordId);
      }
    }
  }

  for (const id of created) {
    const status = cancel.aborted ? null : await statusOf(
      `${base}/api/forms/${viewId}/records/${encodeURIComponent(id)}`, { method: 'DELETE' }, REQUEST_TIMEOUT_MS,
      cancel);
    if (status !== 204) remaining += 1;
  }

  if (remaining > 0) {
    process.stderr.write(`latency-report: ${remaining} perf records could not be soft-deleted\n`);
  }
}

let resultsPrinted = false;

/**
 * Reads the CaseReport definition and active count, samples both endpoints, soft-deletes what it created and
 * prints the two result lines, or reports "not measured".
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 */
async function measure(api, base) {
  const forms = await setupGet(base, '/api/forms');
  if (forms === undefined) return;
  const candidates = Array.isArray(forms) ? forms.filter(isObject) : [];
  const form = candidates.find((candidate) => candidate.name === FORM_NAME) ??
    candidates.find((candidate) =>
      typeof candidate.name === 'string' && candidate.name.toLowerCase() === FORM_NAME.toLowerCase());
  if (form === undefined || !Number.isInteger(form.viewId)) {
    notMeasured(`${FORM_NAME} form not found`);
    return;
  }
  const viewId = form.viewId;

  const definition = await setupGet(base, `/api/forms/${viewId}`);
  if (definition === undefined) return;
  if (!isObject(definition) || !Array.isArray(definition.pages) || !Array.isArray(definition.gridColumns)) {
    notMeasured(`setup request failed (/api/forms/${viewId} unexpected body)`);
    return;
  }

  const counted = await setupGet(base, `/api/forms/${viewId}/records/count`);
  if (counted === undefined) return;
  if (!isObject(counted) || !Number.isInteger(counted.count) || counted.count < 0) {
    notMeasured(`setup request failed (/api/forms/${viewId}/records/count unexpected body)`);
    return;
  }

  const markerField = markerFieldOf(definition);
  const created = [];
  const uncertain = [];
  let at = newTally();
  let post = newTally();
  try {
    at = await sampleAt(api, base, viewId, counted.count);
    post = await samplePost(api, base, viewId, markerField, created, uncertain);
  } finally {
    await softDeleteCreated(base, viewId, markerField, created, uncertain);
  }

  if (interruption.signal.aborted) {
    notMeasured(INTERRUPTED_REASON);
  } else if (api.exit !== null) {
    notMeasured('the API stopped during the measurement');
  } else {
    resultsPrinted = true;
    process.stdout.write(`${JSON.stringify(resultLine(AT_ENDPOINT, AT_TARGET_MS, at))}\n`);
    process.stdout.write(`${JSON.stringify(resultLine(POST_ENDPOINT, POST_TARGET_MS, post))}\n`);
  }
}

async function main() {
  try {
    requireConnectionString();
  } catch {
    notMeasured(
      'no valid database connection is configured (set ConnectionStrings__EpiInfo to a valid connection string, ' +
        'or leave it unset and set MSSQL_SA_PASSWORD with SQL_HOST)',
    );
    return;
  }

  const identityFailure = await checkIdentity();
  if (identityFailure !== null) {
    notMeasured(identityFailure);
    return;
  }

  const port = await freePort();
  // apiEnvironment returns only the overrides, which the webServer also merges over the inherited environment.
  const api = launch(
    ['run', '--project', '../src/EpiInfo.Api/EpiInfo.Api.csproj', '--no-launch-profile'],
    { ...process.env, ...apiEnvironment(port) },
    false,
  );
  try {
    const base = `http://127.0.0.1:${port}`;
    const unhealthy = await waitHealthy(api, base);
    if (unhealthy !== null) {
      notMeasured(unhealthy);
      return;
    }
    await measure(api, base);
  } finally {
    await stopTree(api);
  }
}

process.on('SIGINT', onSignal);
process.on('SIGTERM', onSignal);

main()
  .catch(() => {
    // Two result lines already printed stay the whole of stdout.
    if (resultsPrinted) process.stderr.write('latency-report: stopping the API failed unexpectedly\n');
    else notMeasured('measurement failed unexpectedly');
  })
  .finally(() => {
    process.off('SIGINT', onSignal);
    process.off('SIGTERM', onSignal);
    process.exitCode = 0;
  });
