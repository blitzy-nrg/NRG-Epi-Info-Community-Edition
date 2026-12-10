// SC-11 latency report (P2): report only, never enforced, always exits 0.
//
// With EpiRehearsal loaded and the connection settings from e2e/support/env.js set, run from web/:
//
//   node scripts/latency-report.mjs
//
// The script takes no arguments. Any argument, including -h or --help, prints usage on stderr and
// "not measured" on stdout without running the benchmark.
//
// It checks the database identity, starts the API on IPv4 loopback and waits for its own bind log and /health 200.
// Health polling, samples and cleanup share one keep-alive connection to that listener and never follow redirects.
// A peer close or API exit stops all requests permanently. Only a connection we aborted can be replaced, after
// a grace period and another liveness check; the wait and reconnect are excluded from the sample duration.
//
// It times 100 sequential GETs across active CaseReport records and then 100 sequential POST saves. A
// sample requires the expected status and a valid active record with the metadata's exact fields and types,
// at the requested GET position or holding the exact POST marker. Cleanup looks up unknown saves for up to
// 30 s without resending them and soft-deletes only IDs confirmed by a valid record or summary with its marker.
//
// A measurement writes exactly two JSON lines to stdout, one per endpoint. Example:
//
//   {"endpoint":"GET /api/forms/{viewId}/records/at/{position}","attempted":100,"succeeded":100,"failed":0,
//    "p95Ms":12.3,"targetMs":300,"met":true}
//
// p95Ms is the nearest-rank 95th percentile of successful samples, rounded to 0.1 ms for display, or null if
// none succeeded. met requires 100 attempts, no failures and an unrounded p95 at or below targetMs, plus
// complete cleanup for POST. Incomplete cleanup reports separate counts on stderr for created records not
// soft-deleted and saves with an unknown outcome.
//
// Unconfirmed process-tree termination prints a fixed stderr warning without changing stdout or the exit status.
// If measurement is unavailable, stdout holds "not measured" and stderr gives a fixed reason. Neither stream
// carries the connection string, an environment value or output from the API or probe.

import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { realpathSync } from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import path from 'node:path';
import { performance } from 'node:perf_hooks';
import process from 'node:process';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { apiEnvironment, probeEnvironment, requireConnectionString } from '../e2e/support/env.js';

// Both dotnet commands run from web/, matching the paths in playwright.config.js and the smoke test.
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
const STOP_GROUP_INSPECTION_MS = 1_000;
const STOP_HELPER_MS = 5_000;
const WINDOWS_STOP_HELPER_MS = 15_000;
const OUTPUT_TAIL_CHARS = 64 * 1024;
const LIST_PAGE_SIZE = 200;
const LISTENER_CLOSE_GRACE_MS = 500;
const RECONCILE_WINDOW_MS = 30_000;
const RECONCILE_INTERVAL_MS = 1_000;
const LISTENER_LOG_LINE_CHARS = 64 * 1024;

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
 * Starts `dotnet` without a shell. On POSIX the child leads a separate process group, so this script can run
 * cleanup on a terminal interrupt before stopping the group.
 *
 * @param {string[]} args
 * @param {Record<string, string | undefined>} env
 * @param {string | null} [listenerAddress] The expected address in the API's JSON startup log, or null for the probe.
 */
function launch(args, env, listenerAddress = null) {
  const child = spawn('dotnet', args, {
    cwd: webDir,
    env,
    // Drain stdout privately: keep the probe's tail, or check the API's bind and then discard its output.
    // Neither child's output is echoed; stderr is ignored.
    stdio: ['ignore', 'pipe', 'ignore'],
    detached: !isWindows,
    windowsHide: true,
  });

  const closed = new AbortController();
  const handle = { child, stdout: '', exit: null, stopping: null, exited: null, listening: false, closed: closed.signal };
  let line = '';
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', (chunk) => {
    if (listenerAddress === null) {
      handle.stdout = (handle.stdout + chunk).slice(-OUTPUT_TAIL_CHARS);
    } else if (!handle.listening) {
      for (let start = 0; start < chunk.length;) {
        const newline = chunk.indexOf('\n', start);
        const end = newline === -1 ? chunk.length : newline;
        // Skip an oversized line in its entirety, even if a later chunk contains its ending.
        line = line !== null && line.length + end - start <= LISTENER_LOG_LINE_CHARS
          ? line + chunk.slice(start, end) : null;
        if (newline === -1) break;
        const log = parseJson(line);
        line = '';
        if (log?.Category === 'Microsoft.Hosting.Lifetime' && log.EventId === 14 &&
            log.State?.address === listenerAddress) {
          handle.listening = true;
          break;
        }
        start = newline + 1;
      }
    }
  });
  handle.exited = new Promise((resolve) => {
    // A child that cannot be spawned emits 'error' and may never emit 'close'.
    child.once('error', () => {
      handle.exit ??= { code: null, started: false };
      closed.abort();
      resolve(handle.exit);
    });
    if (listenerAddress !== null) {
      // Stop HTTP work as soon as the launcher exits, even if a descendant still holds its stdout pipe.
      child.once('exit', (code) => {
        handle.exit ??= { code, started: true };
        closed.abort();
      });
    }
    // Wait for stdout to drain before resolving the process result (the identity probe needs its output).
    child.once('close', (code) => {
      handle.exit ??= { code, started: true };
      closed.abort();
      resolve(handle.exit);
    });
  });
  return handle;
}

/**
 * @param {number} pid
 * @param {NodeJS.Signals | 0} signal
 */
function signalGroup(pid, signal) {
  try {
    process.kill(-pid, signal);
    return 'present';
  } catch (error) {
    if (error?.code === 'ESRCH') return 'gone';
    return error?.code === 'EPERM' ? 'present' : 'unknown';
  }
}

/**
 * @param {string} command
 * @param {string[]} args
 * @param {number} ms
 * @param {boolean} [captureStdout]
 */
async function runStopHelper(command, args, ms, captureStdout = false) {
  const child = spawn(command, args, {
    stdio: ['ignore', captureStdout ? 'pipe' : 'ignore', 'ignore'],
    windowsHide: true,
  });
  let stdout = '';
  child.stdout?.setEncoding('utf8').on('data', (chunk) => { stdout += chunk; });
  const result = await waitFor(new Promise((resolve) => {
    // Keep the error listener attached if killing a timed-out helper reports a later error.
    child.on('error', () => resolve(null));
    child.once('close', (code) => resolve({ code, stdout }));
  }), ms);
  if (result === TIMED_OUT) {
    try {
      child.kill('SIGKILL');
    } finally {
      child.stdout?.destroy();
      child.unref();
    }
    return null;
  }
  return result;
}

/** @param {ReturnType<typeof launch>} handle @param {number} pid */
async function waitForGroup(handle, pid) {
  const deadline = performance.now() + STOP_GRACE_MS;
  let nextInspection = 0;
  for (;;) {
    if (signalGroup(pid, 0) === 'gone') return true;
    const now = performance.now();
    if (now >= deadline) return false;

    // Unreaped zombies keep the process group visible to kill -0. Once the launcher has exited, also check
    // that any members still listed are zombies, not live descendants.
    if (handle.exit !== null && now >= nextInspection) {
      const args = process.platform === 'linux' ? ['-s', String(pid)] : ['-A'];
      const result = await runStopHelper('ps', [...args, '-o', 'pgid=', '-o', 'stat='],
        Math.min(STOP_HELPER_MS, deadline - now), true);
      if (result?.code === 0) {
        const members = result.stdout.trim().split('\n').map((line) => line.trim().split(/\s+/))
          .filter(([group]) => Number(group) === pid);
        if (members.length > 0 && members.every(([, state]) => state?.startsWith('Z'))) return true;
      }
      nextInspection = performance.now() + STOP_GROUP_INSPECTION_MS;
    }
    await delay(Math.max(0, Math.min(STOP_POLL_MS, deadline - performance.now())));
  }
}

/** @param {ReturnType<typeof launch>} handle @param {number} pid */
async function stopWindowsTree(handle, pid) {
  const launcherExited = handle.exit !== null || handle.child.exitCode !== null || handle.child.signalCode !== null;
  // Closing the launcher's stdio does not prove that every descendant exited.
  // The inner deadline leaves time to stop taskkill and verify the tree before Node times out PowerShell.
  const script = `
$ErrorActionPreference = 'Stop'
$rootId = ${pid}
$runStart = [DateTimeOffset]::FromUnixTimeMilliseconds(${Math.ceil(performance.timeOrigin)}).UtcDateTime
$deadline = ${Date.now() + WINDOWS_STOP_HELPER_MS - STOP_HELPER_MS}
function Get-KillBudget {
  [Math]::Min(${STOP_HELPER_MS}, $deadline - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())
}
function Open-OwnedProcess($row) {
  $instance = $null
  try {
    # Keep the process handle open across taskkill so its PID cannot be recycled after validation.
    $instance = [Diagnostics.Process]::GetProcessById($row.ProcessId)
    $pin = $instance.SafeHandle
    $created = $row.CreationDate.ToUniversalTime()
    # CIM keeps microseconds; the process start time can include fractions of a microsecond.
    if ($pin.IsInvalid -or $instance.HasExited -or
        [Math]::Abs($instance.StartTime.ToUniversalTime().Ticks - $created.Ticks) -ge 10) {
      throw 'The process identity could not be confirmed.'
    }
    return $instance
  } catch {
    if ($null -ne $instance) { $instance.Dispose() }
    return $null
  }
}
function Add-OwnedChildren($parentId, $notBefore) {
  foreach ($row in $rows) {
    if ($row.ParentProcessId -ne $parentId -or $seen.ContainsKey($row.ProcessId)) { continue }
    if ($null -eq $row.CreationDate) { throw 'A child process creation time is unavailable.' }
    $created = $row.CreationDate.ToUniversalTime()
    if ($created -lt $runStart -or $created -lt $notBefore) { continue }
    $seen[$row.ProcessId] = $true
    $targets.Add($row)
  }
}
$properties = @('ProcessId', 'ParentProcessId', 'Name', 'CreationDate')
$rows = @(Get-CimInstance -ClassName Win32_Process -Property $properties)
$root = $rows | Where-Object ProcessId -eq $rootId
$launcher = $null
$targets = [Collections.Generic.List[object]]::new()
$seen = @{}
try {
  if ($null -ne $root) {
    if (${launcherExited ? '$true' : '$false'} -or $root.ParentProcessId -ne ${process.pid} -or $root.Name -ine 'dotnet.exe' -or
        $null -eq $root.CreationDate -or $root.CreationDate.ToUniversalTime() -lt $runStart) { exit 1 }
    $launcher = Open-OwnedProcess $root
    if ($null -eq $launcher) {
      # The launcher can exit between the snapshot and opening its handle. Refresh before looking for orphans.
      $rows = @(Get-CimInstance -ClassName Win32_Process -Property $properties)
      $root = $rows | Where-Object ProcessId -eq $rootId
      if ($null -ne $root) { exit 1 }
    } else {
      $seen[$root.ProcessId] = $true
      $targets.Add($root)
    }
  }
  if ($null -eq $root) {
    # Only a vacant launcher PID can identify orphan roots.
    Add-OwnedChildren $rootId $runStart
  }
  for ($index = 0; $index -lt $targets.Count; $index++) {
    $parent = $targets[$index]
    Add-OwnedChildren $parent.ProcessId ($parent.CreationDate.ToUniversalTime())
  }
  foreach ($target in $targets) {
    if ((Get-KillBudget) -le 0) { break }
    $isLauncher = $target.ProcessId -eq $rootId
    $instance = if ($isLauncher) { $launcher } else { Open-OwnedProcess $target }
    if ($null -eq $instance) { continue }
    try {
      if ($null -eq $root -and (Get-Process -Id $rootId -ErrorAction SilentlyContinue)) { exit 1 }
      if ((Get-KillBudget) -le 0) { break }
      $info = New-Object Diagnostics.ProcessStartInfo
      $info.FileName = Join-Path $env:SystemRoot 'System32\\taskkill.exe'
      $info.Arguments = '/pid ' + $target.ProcessId + ' /T /F'
      $info.UseShellExecute = $false
      $info.CreateNoWindow = $true
      $killer = [Diagnostics.Process]::Start($info)
      try {
        $remaining = Get-KillBudget
        if ($remaining -le 0 -or -not $killer.WaitForExit([int]$remaining)) {
          $killer.Kill()
        } elseif ($killer.ExitCode -eq 0) {
          $remaining = [Math]::Max(0, (Get-KillBudget))
          $null = $instance.WaitForExit([int]$remaining)
        }
      } finally {
        $killer.Dispose()
      }
    } catch {
      # A preceding tree kill or natural exit can race this attempt; the fresh CIM queries decide.
      continue
    } finally {
      if (-not $isLauncher) { $instance.Dispose() }
    }
  }
  $confirmed = $true
  foreach ($target in $targets) {
    $current = Get-CimInstance -ClassName Win32_Process -Property CreationDate -Filter ('ProcessId = ' + $target.ProcessId)
    if ($null -ne $current -and ($null -eq $current.CreationDate -or
        $current.CreationDate.ToUniversalTime() -eq $target.CreationDate.ToUniversalTime())) {
      $confirmed = $false
    }
  }
  if (-not $confirmed) { exit 1 }
  exit 0
} finally {
  if ($null -ne $launcher) { $launcher.Dispose() }
}
`;
  const result = await runStopHelper('powershell.exe', ['-NoProfile', '-NonInteractive', '-EncodedCommand',
    Buffer.from(script, 'utf16le').toString('base64')], WINDOWS_STOP_HELPER_MS);
  return result?.code === 0 && await waitFor(handle.exited, STOP_GRACE_MS) !== TIMED_OUT;
}

/** @param {ReturnType<typeof launch>} handle @param {number} pid */
async function stopPosixTree(handle, pid) {
  // The group can outlive its launcher, so signal it even when the direct child already exited.
  if (signalGroup(pid, 'SIGTERM') !== 'gone' && !(await waitForGroup(handle, pid))) {
    if (signalGroup(pid, 'SIGKILL') !== 'gone' && !(await waitForGroup(handle, pid))) return false;
  }
  return await waitFor(handle.exited, STOP_GRACE_MS) !== TIMED_OUT;
}

/**
 * Stops the owned tree and confirms termination within bounded waits. Concurrent callers share the outcome.
 *
 * @param {ReturnType<typeof launch>} handle
 * @returns {Promise<boolean>}
 */
function stopTree(handle) {
  handle.stopping ??= (async () => {
    const pid = handle.child.pid;
    if (pid === undefined) return true;
    let confirmed = false;
    try {
      confirmed = await (isWindows ? stopWindowsTree(handle, pid) : stopPosixTree(handle, pid));
      return confirmed;
    } finally {
      // An unconfirmed child or inherited pipe must not keep the report running past the deadline.
      if (!confirmed) {
        handle.child.stdout?.destroy();
        handle.child.unref();
      }
    }
  })().catch(() => false);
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

/** @typedef {{ method?: string, headers?: Record<string, string>, body?: string }} RequestOptions */

/**
 * A sequential client pinned to the listener that the child reported. The Agent can reuse an owned socket,
 * but cannot dial or reopen one; only the connection gate below can do that.
 * @param {ReturnType<typeof launch>} api
 * @param {string} origin
 */
function openOwnedTransport(api, origin) {
  const { hostname, port } = new URL(origin);
  const loss = new AbortController();
  const signal = AbortSignal.any([api.closed, loss.signal]);
  const agent = new http.Agent({ keepAlive: true, maxSockets: 1, maxFreeSockets: 1 });
  let socket = null;
  let handedToAgent = false;
  let socketClosed = Promise.resolve();
  let reconnectAt = -Infinity;
  const localAborts = new WeakSet();

  /** @param {AbortSignal} cancel */
  const permitted = (cancel) => api.listening && api.exit === null && !signal.aborted && !cancel.aborted;
  const lose = () => loss.abort();

  /** @param {import('node:net').Socket} target */
  function abortSocket(target) {
    if (!target.destroyed) {
      localAborts.add(target);
      target.destroy();
    }
  }

  agent.createConnection = (_options, callback) => {
    if (socket !== null && !handedToAgent && !socket.destroyed) {
      handedToAgent = true;
      return socket;
    }
    // An eviction or a broken socket noticed by the Agent must not trigger a hidden reconnect.
    lose();
    callback(new Error('The owned connection is no longer available.'));
    return undefined;
  };

  /** @param {AbortSignal} cancel */
  async function connect(cancel) {
    if (!permitted(cancel)) return false;
    if (socket !== null && !socket.destroyed) return true;
    await socketClosed;
    for (let remaining; (remaining = reconnectAt - performance.now()) > 0;) {
      await delay(Math.ceil(remaining), undefined, { signal: cancel });
    }
    // A launcher exit can arrive after our abort closed the socket. Check again after the full grace period.
    if (!permitted(cancel)) return false;
    const connected = net.createConnection({ host: hostname, port: Number(port) });
    socket = connected;
    handedToAgent = false;
    socketClosed = new Promise((resolve) => {
      connected.once('close', () => {
        socket = null;
        reconnectAt = performance.now() + LISTENER_CLOSE_GRACE_MS;
        if (!localAborts.has(connected)) lose();
        resolve();
      });
    });
    // Keep watching while the connection is idle as well as while a response is in flight.
    connected.once('end', lose);
    connected.on('error', lose);
    try {
      await once(connected, 'connect', { signal: cancel });
    } catch {
      abortSocket(connected);
      return false;
    }
    return permitted(cancel);
  }

  /**
   * @param {string} url
   * @param {RequestOptions} init
   * @param {number} ms
   * @param {AbortSignal} cancel
   * @returns {Promise<{ ms: number, status: number, body: string } | null>}
   */
  async function send(url, init, ms, cancel) {
    const stop = requestSignal(ms, AbortSignal.any([signal, cancel]));
    try {
      const target = new URL(url);
      if (target.origin !== origin || !(await connect(stop)) || !permitted(stop)) return null;
      return await new Promise((resolve) => {
        const request = http.request({
          agent, hostname, port, path: target.pathname + target.search, method: init.method,
          headers: init.body === undefined ? init.headers : { ...init.headers, 'content-length': Buffer.byteLength(init.body) },
        }, (response) => {
          response.once('error', failed);
          if (response.headers.connection?.split(',').some((token) => token.trim().toLowerCase() === 'close')) {
            lose();
            return;
          }
          // node:http never follows a Location header; 3xx is returned as an ordinary non-success status.
          let body = '';
          response.setEncoding('utf8');
          response.on('data', (chunk) => { body += chunk; });
          response.once('end', () => {
            if (response.complete && response.statusCode !== undefined) {
              finish({ ms: performance.now() - start, status: response.statusCode, body });
            } else {
              failed();
            }
          });
        });
        let start;
        let finished = false;
        function finish(result) {
          if (finished) return;
          finished = true;
          stop.removeEventListener('abort', abort);
          resolve(result);
        }
        function failed() {
          if (!finished && !stop.aborted) lose();
          finish(null);
        }
        function abort() {
          if (socket !== null) abortSocket(socket);
          request.destroy();
          finish(null);
        }
        request.once('error', failed);
        request.once('close', failed);
        request.once('socket', (assigned) => {
          if (!permitted(stop)) {
            abort();
            return;
          }
          if (assigned !== socket || assigned.destroyed) {
            lose();
            return;
          }
          // The wire is ready. Neither the connection gate nor TCP setup belongs in this sample.
          start = performance.now();
          request.end(init.body);
        });
        if (stop.aborted) abort();
        else stop.addEventListener('abort', abort, { once: true });
      });
    } catch {
      return null;
    }
  }

  function dispose() {
    if (socket !== null) abortSocket(socket);
    agent.destroy();
  }

  return { send, signal, dispose };
}

/** @type {ReturnType<typeof openOwnedTransport> | null} */
let ownedTransport = null;

/** @param {ReturnType<typeof launch>} api */
function listenerSignal(api) {
  return ownedTransport?.signal ?? api.closed;
}

/**
 * Times one request from just before it is sent until its whole body is read. No response, a timeout or
 * cancellation gives a sample with a null duration, which counts as failed.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} url
 * @param {RequestOptions} [init]
 * @returns {Promise<{ ms: number | null, status: number | null, body: string | null }>}
 */
async function timed(api, url, init = {}) {
  const response = halted(api) ? null : await ownedTransport?.send(url, init, REQUEST_TIMEOUT_MS, interruption.signal);
  return response ?? { ms: null, status: null, body: null };
}

/**
 * @param {string} url
 * @param {AbortSignal} cancel
 * @returns {Promise<{ status: number | null, body: unknown }>} A null status when no response could be read;
 *   a status with an undefined body when the response was not JSON.
 */
async function getJson(url, cancel) {
  const response = await ownedTransport?.send(url, {}, REQUEST_TIMEOUT_MS, cancel);
  return { status: response?.status ?? null, body: parseJson(response?.body ?? null) };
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
 * The unrounded nearest-rank 95th percentile, or null without samples.
 *
 * @param {number[]} samples
 */
function p95(samples) {
  if (samples.length === 0) return null;
  const sorted = [...samples].sort((a, b) => a - b);
  const rank = Math.ceil(0.95 * sorted.length);
  return sorted[rank - 1];
}

/**
 * @param {string} endpoint
 * @param {number} targetMs
 * @param {{ attempted: number, failed: number, durations: number[] }} tally
 */
function resultLine(endpoint, targetMs, tally) {
  const rawP95Ms = p95(tally.durations);
  return {
    endpoint,
    attempted: tally.attempted,
    succeeded: tally.durations.length,
    failed: tally.failed,
    p95Ms: rawP95Ms === null ? null : Math.round(rawP95Ms * 10) / 10,
    targetMs,
    met: tally.attempted === SAMPLE_COUNT && tally.failed === 0 && rawP95Ms !== null && rawP95Ms <= targetMs,
  };
}

/**
 * Sends one untimed request, reads its body and returns the status, or null when no response could be read.
 *
 * @param {string} url
 * @param {RequestOptions} init
 * @param {number} ms
 * @param {AbortSignal} cancel
 */
async function statusOf(url, init, ms, cancel) {
  const response = await ownedTransport?.send(url, init, ms, cancel);
  return response?.status ?? null;
}

/** @param {{ code: number | null, started: boolean }} exit */
function describeExit(exit) {
  if (!exit.started) return 'did not start';
  return exit.code === null ? 'stopped by a signal' : `exit ${exit.code}`;
}

/**
 * Runs `sql-probe.cs --identity`, which prints DB_NAME() and exits 0 only for a loaded EpiRehearsal. Its output is
 * read, never echoed; `dotnet run` may print build output first, so only the last non-empty line counts.
 *
 * @returns {Promise<string | null>} null when the identity holds, otherwise the reason.
 */
async function checkIdentity() {
  const probe = launch(['run', 'e2e/support/sql-probe.cs', '--', '--identity'], probeEnvironment());
  const exit = await waitFor(probe.exited, PROBE_TIMEOUT_MS, interruption.signal);
  if (exit === TIMED_OUT) {
    if (!(await stopTree(probe))) {
      process.stderr.write('latency-report: the SQL probe process tree could not be confirmed stopped\n');
    }
    return interruption.signal.aborted ? INTERRUPTED_REASON : 'database identity check timed out after 300 s';
  }

  const lines = probe.stdout.split(/\r?\n/).map((line) => line.trim()).filter((line) => line !== '');
  if (exit.code === 0 && lines.at(-1) === EXPECTED_DATABASE) return null;
  return `database identity check failed (sql-probe ${describeExit(exit)})`;
}

/**
 * Polls /health only after the API's startup log confirms the expected loopback address.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @returns {Promise<string | null>} null once healthy, otherwise the reason.
 */
async function waitHealthy(api, base) {
  const deadline = performance.now() + HEALTH_DEADLINE_MS;
  const cancel = requestSignal(HEALTH_DEADLINE_MS, AbortSignal.any([interruption.signal, listenerSignal(api)]));
  while (!cancel.aborted && performance.now() < deadline) {
    if (api.listening) {
      const status = await statusOf(`${base}/health`, {}, HEALTH_REQUEST_TIMEOUT_MS, cancel);
      if (status === 200 && !cancel.aborted && performance.now() < deadline) return null;
    }
    await delay(HEALTH_INTERVAL_MS, undefined, { signal: cancel }).catch(() => undefined);
  }
  if (interruption.signal.aborted) return INTERRUPTED_REASON;
  if (api.exit !== null) return `the API stopped before it became healthy (dotnet run ${describeExit(api.exit)})`;
  if (listenerSignal(api).aborted) return 'the API listener could no longer be verified during health checks';
  if (!api.listening) return 'the API did not report its own listener within 180 s';
  return 'the API did not become healthy within 180 s';
}

/**
 * True after an interrupt, an API exit or loss of the owned listener.
 *
 * @param {ReturnType<typeof launch>} api
 */
function halted(api) {
  return interruption.signal.aborted || api.exit !== null || listenerSignal(api).aborted;
}

/**
 * One setup GET that must answer 200 with JSON. On any other outcome it reports "not measured" and returns
 * undefined.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @param {string} route
 * @returns {Promise<unknown>}
 */
async function setupGet(api, base, route) {
  const cancel = AbortSignal.any([interruption.signal, listenerSignal(api)]);
  const response = cancel.aborted ? null : await getJson(`${base}${route}`, cancel);
  if (interruption.signal.aborted) {
    notMeasured(INTERRUPTED_REASON);
  } else if (api.exit !== null) {
    notMeasured('the API stopped during setup');
  } else if (listenerSignal(api).aborted) {
    notMeasured('the API listener could no longer be verified during setup');
  } else if (response === null || response.status === null) {
    notMeasured(`setup request failed (${route} no response)`);
  } else if (response.status !== 200) {
    notMeasured(`setup request failed (${route} ${response.status})`);
  } else if (response.body === undefined) {
    notMeasured(`setup request failed (${route} invalid JSON)`);
  } else {
    return response.body;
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

/** @param {unknown} value */
function isDateValue(value) {
  if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(value) || value.startsWith('0000-')) return false;
  const date = new Date(`${value}T00:00:00.000Z`);
  // The parser can roll an impossible day into the following month.
  return Number.isFinite(date.getTime()) && date.toISOString().slice(0, 10) === value;
}

/** @param {unknown} value */
const isTextValue = (value) => typeof value === 'string';
const scalarChecks = new Map([
  ['text', isTextValue],
  ['multiline', isTextValue],
  ['legalValues', isTextValue],
  ['number', Number.isFinite],
  ['option', Number.isSafeInteger],
  ['checkbox', (value) => typeof value === 'boolean'],
  ['date', isDateValue],
]);

/** @typedef {{ dataFields: Map<string, string>, gridFields: Map<string, string> }} RecordShape */

/**
 * Reads the stored-case keys and scalar families once for full records and list items.
 * @param {Record<string, unknown>} definition
 * @returns {RecordShape | null}
 */
function recordShapeOf(definition) {
  const dataFields = new Map();
  for (const page of definition.pages) {
    if (!isObject(page) || !Array.isArray(page.fields)) return null;
    for (const field of page.fields) {
      if (!isObject(field)) return null;
      const { name, fieldType } = field;
      if (fieldType === 'label' || fieldType === 'group' || fieldType === 'unsupported') continue;
      if (typeof name !== 'string' || name === '' || dataFields.has(name) || !scalarChecks.has(fieldType)) return null;
      dataFields.set(name, fieldType);
    }
  }
  if (dataFields.size === 0) return null;

  const gridFields = new Map();
  for (const name of definition.gridColumns) {
    if (!dataFields.has(name) || gridFields.has(name)) return null;
    gridFields.set(name, dataFields.get(name));
  }
  return { dataFields, gridFields };
}

/** @param {unknown} values @param {Map<string, string>} fields */
function hasFieldValues(values, fields) {
  if (!isObject(values)) return false;
  const entries = Object.entries(values);
  return entries.length === fields.size && entries.every(([name, value]) => {
    const check = scalarChecks.get(fields.get(name));
    return check !== undefined && (value === null || check(value));
  });
}

/** @param {unknown} record */
function hasActiveRecordIdentity(record) {
  return isObject(record) && typeof record.globalRecordId === 'string' &&
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(record.globalRecordId) &&
    Number.isSafeInteger(record.uniqueKey) && record.uniqueKey >= 1 && record.recStatus === 1;
}

/** @param {unknown} record @param {RecordShape} shape */
function isActiveRecordSummary(record, shape) {
  return hasActiveRecordIdentity(record) && Object.keys(record).length === 4 &&
    hasFieldValues(record.values, shape.gridFields);
}

/** @param {unknown} record @param {RecordShape} shape */
function isActiveRecord(record, shape) {
  return hasActiveRecordIdentity(record) && Object.keys(record).length === 6 &&
    Number.isSafeInteger(record.position) && Number.isSafeInteger(record.count) &&
    record.position >= 1 && record.position <= record.count && hasFieldValues(record.values, shape.dataFields);
}

/**
 * @param {string | null} body The body of a 201 save.
 * @param {string} markerField
 * @param {string} marker
 * @param {RecordShape} shape
 */
function createdIdOf(body, markerField, marker, shape) {
  const record = parseJson(body);
  return isActiveRecord(record, shape) && record.values[markerField] === marker ? record.globalRecordId : null;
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
 * @param {RecordShape} shape
 */
async function sampleAt(api, base, viewId, count, shape) {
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
    const sample = await timed(api, `${base}/api/forms/${viewId}/records/at/${position}`);
    const record = sample.status === 200 ? parseJson(sample.body) : undefined;
    if (isActiveRecord(record, shape) && record.position === position && sample.ms !== null) {
      tally.durations.push(sample.ms);
    } else tally.failed += 1;
  }
  return tally;
}

/**
 * Times 100 sequential saves of new records, each holding only a fresh perf-<guid> marker. A valid save response
 * ties the created id to its marker. An ambiguous response leaves only the marker for cleanup to look up.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @param {number} viewId
 * @param {string | null} markerField
 * @param {{id: string, marker: string}[]} created
 * @param {string[]} uncertain
 * @param {RecordShape} shape
 */
async function samplePost(api, base, viewId, markerField, created, uncertain, shape) {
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
    const sample = await timed(api, `${base}/api/forms/${viewId}/records`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ values: { [markerField]: marker } }),
    });

    const id = sample.status === 201 ? createdIdOf(sample.body, markerField, marker, shape) : null;
    if (id !== null && sample.ms !== null) {
      created.push({ id, marker });
      tally.durations.push(sample.ms);
    } else {
      tally.failed += 1;
      // A 4xx is rejected before any write; other failures do not establish that no record was saved.
      if (sample.status === null || sample.status < 400 || sample.status >= 500) uncertain.push(marker);
    }
  }
  return tally;
}

/**
 * Rechecks unknown saves by marker, then soft-deletes only records confirmed to belong to this run.
 * Listener ownership loss or a second interrupt stops all further cleanup requests.
 *
 * @param {ReturnType<typeof launch>} api
 * @param {string} base
 * @param {number} viewId
 * @param {string | null} markerField
 * @param {{id: string, marker: string}[]} created
 * @param {string[]} uncertain
 * @param {RecordShape} shape
 */
async function softDeleteCreated(api, base, viewId, markerField, created, uncertain, shape) {
  const cancel = AbortSignal.any([abandonment.signal, listenerSignal(api)]);
  const unknown = new Set(uncertain);
  const createdById = new Map(created.map(({ id, marker }) => [id, marker]));
  const recordsUrl = `${base}/api/forms/${viewId}/records`;

  if (markerField !== null && unknown.size > 0 && !cancel.aborted) {
    // A save can still commit after an empty lookup. Retry lookups, never saves, within one shared deadline.
    const lookupCancel = requestSignal(RECONCILE_WINDOW_MS, cancel);
    while (unknown.size > 0 && !lookupCancel.aborted) {
      for (const marker of unknown) {
        if (api.exit !== null || lookupCancel.aborted) break;
        const listed = await getJson(
          `${recordsUrl}?q=${encodeURIComponent(marker)}&pageSize=${LIST_PAGE_SIZE}`, lookupCancel);
        if (listed.status !== 200 || !isObject(listed.body) || !Array.isArray(listed.body.items)) continue;
        for (const item of listed.body.items) {
          if (isActiveRecordSummary(item, shape) && item.values[markerField] === marker) {
            createdById.set(item.globalRecordId, marker);
            unknown.delete(marker);
          }
        }
      }
      if (unknown.size > 0 && !lookupCancel.aborted) {
        await delay(RECONCILE_INTERVAL_MS, undefined, { signal: lookupCancel }).catch(() => undefined);
      }
    }
  }

  let undeleted = createdById.size;
  for (const id of createdById.keys()) {
    if (api.exit !== null || cancel.aborted) break;
    const status = await statusOf(
      `${recordsUrl}/${encodeURIComponent(id)}`, { method: 'DELETE' }, REQUEST_TIMEOUT_MS, cancel);
    if (status === 204) undeleted -= 1;
  }

  return { undeleted, unknownSaves: unknown.size };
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
  const forms = await setupGet(api, base, '/api/forms');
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

  const definition = await setupGet(api, base, `/api/forms/${viewId}`);
  if (definition === undefined) return;
  if (!isObject(definition) || !Array.isArray(definition.pages) || !Array.isArray(definition.gridColumns)) {
    notMeasured(`setup request failed (/api/forms/${viewId} unexpected body)`);
    return;
  }

  const counted = await setupGet(api, base, `/api/forms/${viewId}/records/count`);
  if (counted === undefined) return;
  if (!isObject(counted) || !Number.isInteger(counted.count) || counted.count < 0) {
    notMeasured(`setup request failed (/api/forms/${viewId}/records/count unexpected body)`);
    return;
  }

  const markerField = markerFieldOf(definition);
  const shape = recordShapeOf(definition);
  if (shape === null) {
    notMeasured(`setup request failed (/api/forms/${viewId} unexpected body)`);
    return;
  }
  const created = [];
  const uncertain = [];
  let at = newTally();
  let post = newTally();
  let cleanupIncomplete = false;
  try {
    at = await sampleAt(api, base, viewId, counted.count, shape);
    post = await samplePost(api, base, viewId, markerField, created, uncertain, shape);
  } finally {
    const { undeleted, unknownSaves } = await softDeleteCreated(api, base, viewId, markerField, created, uncertain, shape);
    cleanupIncomplete = undeleted > 0 || unknownSaves > 0;
    if (cleanupIncomplete) {
      process.stderr.write(
        `latency-report: cleanup incomplete: created perf records not soft-deleted: ${undeleted}; ` +
        `saves with an unknown outcome: ${unknownSaves}\n`,
      );
    }
  }

  if (interruption.signal.aborted) {
    notMeasured(INTERRUPTED_REASON);
  } else if (api.exit !== null) {
    notMeasured('the API stopped during the measurement');
  } else if (listenerSignal(api).aborted) {
    notMeasured('the API listener could no longer be verified during the measurement');
  } else {
    const postResult = resultLine(POST_ENDPOINT, POST_TARGET_MS, post);
    if (cleanupIncomplete) postResult.met = false;
    resultsPrinted = true;
    process.stdout.write(`${JSON.stringify(resultLine(AT_ENDPOINT, AT_TARGET_MS, at))}\n`);
    process.stdout.write(`${JSON.stringify(postResult)}\n`);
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
  const base = `http://127.0.0.1:${port}`;
  const api = launch(
    ['run', '--project', '../src/EpiInfo.Api/EpiInfo.Api.csproj', '--no-launch-profile'],
    {
      ...process.env,
      ...apiEnvironment(port),
      'Logging__LogLevel__Microsoft.Hosting.Lifetime': 'Information',
      'Logging__Console__LogLevel__Microsoft.Hosting.Lifetime': 'Information',
      Logging__Console__FormatterName: 'json',
    },
    base,
  );
  try {
    ownedTransport = openOwnedTransport(api, base);
    const unhealthy = await waitHealthy(api, base);
    if (unhealthy !== null) {
      notMeasured(unhealthy);
      return;
    }
    await measure(api, base);
  } finally {
    ownedTransport?.dispose();
    ownedTransport = null;
    if (!(await stopTree(api))) {
      process.stderr.write('latency-report: the API process tree could not be confirmed stopped\n');
    }
  }
}

function isMainModule() {
  const entry = process.argv[1];
  if (entry === undefined) return false;

  try {
    const entryPath = realpathSync(entry);
    const modulePath = realpathSync(fileURLToPath(import.meta.url));
    return isWindows ? entryPath.toLowerCase() === modulePath.toLowerCase() : entryPath === modulePath;
  } catch {
    // An importer may not have a file path in argv[1].
    return false;
  }
}

if (isMainModule()) {
  const args = process.argv.slice(2);
  if (args.length > 0) {
    const usage = 'Usage: node scripts/latency-report.mjs (from web/; no arguments)\n' +
      'Database settings: ConnectionStrings__EpiInfo, or MSSQL_SA_PASSWORD with optional SQL_HOST.';
    const helpOnly = args.length === 1 && (args[0] === '-h' || args[0] === '--help');
    notMeasured(helpOnly ? usage : `unexpected arguments\n${usage}`);
    process.exitCode = 0;
  } else {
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
  }
}
