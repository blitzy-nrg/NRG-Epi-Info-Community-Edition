// Checks that the two runners discover disjoint, expected tests:
//
//   Vitest: vite.config.js includes `src/**/*.test.{ts,tsx}` and excludes `e2e/**`. Removing either filter
//   alone still keeps e2e/smoke.spec.js out; removing both makes Vitest list it.
//   Playwright: playwright.config.js uses `testDir: 'e2e'` and `testMatch: '*.spec.js'`. Removing either
//   setting alone still lists only the smoke test; removing both makes Playwright try to load the Vitest
//   files under src/, which fails discovery.
//
// Listing starts neither Playwright's webServer nor a browser, so it needs no API or database. Both runners
// receive an environment without SQL_HOST, the SQL credential variable or .NET connection-string aliases.
// Diagnostics use fixed reasons and name an offending file only if the file system confirms it is a regular
// file inside web/. Runner output is never printed.
//
// Usage: node scripts/test-lists.mjs (no arguments), the last step of `npm run lint`. Paths resolve from this
// file, so any working directory works. Needs `npm ci` in web/.
//
// Exit codes: 0 both lists are as expected; 1 a list is wrong or a runner failed; 2 usage error;
//             130 interrupted by SIGINT; 143 interrupted by SIGTERM.

import { spawn } from 'node:child_process';
import { readFile, realpath, stat } from 'node:fs/promises';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const webDir = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

const LIST_TIMEOUT_MS = 120_000;
const CLOSE_GRACE_MS = 5_000;
const MAX_STDOUT_BYTES = 4 * 1024 * 1024;

const VITEST_FILE = /^src\/(?:[^/]+\/)*[^/]+\.test\.tsx?$/;
const PLAYWRIGHT_FILE = 'e2e/smoke.spec.js';
const NO_PLAYWRIGHT_TEST = 'playwright lists no test';
const RUNNER_HINTS = {
  vitest: 'npx vitest list --filesOnly',
  playwright: 'npx playwright test --list',
};
const PACKAGE_BIN_ERROR = Symbol('packageBin');
const REMOVED_VARIABLES = new Set(['SQL_HOST', 'MSSQL_SA_PASSWORD', 'FORCE_COLOR', 'NO_COLOR']);

/** Mirrors e2e/support/env.js: .NET rewrites aliases and separators before stripping a host prefix. */
function apiConfigurationKey(name) {
  const connectionPrefix = /^(?:mysql|sqlazure|sql|postgresql|apihub|docdb|eventhub|notificationhub|rediscache|servicebus|custom)connstr_/;
  return name.toLowerCase()
    .replace(connectionPrefix, 'connectionstrings:')
    .replaceAll('__', ':')
    .replace(/^(?:aspnetcore|dotnet)_/, '');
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
      throw new Error(`${pkg} is not installed; run npm ci in web/`, { cause: PACKAGE_BIN_ERROR });
    }
    throw error;
  }

  const bin = typeof manifest?.bin === 'string' ? manifest.bin : manifest?.bin?.[binName];
  if (typeof bin !== 'string' || bin.trim() === '') {
    throw new Error(`${pkg} declares no ${binName} binary; run npm ci in web/`, { cause: PACKAGE_BIN_ERROR });
  }
  return path.resolve(packageDir, bin);
}

/**
 * The caller's environment without the connection settings, the Playwright JSON output redirections and forced
 * colour, with colour turned off so that both runners print plain, parseable text. Values are copied, never shown.
 *
 * @returns {Record<string, string>}
 */
function childEnv() {
  const env = Object.create(null);
  for (const [name, value] of Object.entries(process.env)) {
    const upper = name.toUpperCase();
    if (value === undefined || REMOVED_VARIABLES.has(upper) || upper.startsWith('PLAYWRIGHT_JSON_OUTPUT_') ||
      apiConfigurationKey(name).startsWith('connectionstrings:')) {
      continue;
    }
    env[name] = value;
  }
  env.NO_COLOR = '1';
  return env;
}

/** Stops an owned runner tree; a closed pipe and exited leader can no longer identify its POSIX group. */
function stopTree(child) {
  const { pid, stdout } = child;
  if (pid === undefined) return;
  const leaderRunning = () => child.exitCode === null && child.signalCode === null;
  const killLeader = () => {
    if (leaderRunning()) child.kill('SIGKILL');
  };

  if (process.platform !== 'win32') {
    if (!leaderRunning() && (stdout.destroyed || stdout.readableEnded)) return;
    try {
      process.kill(-pid, 'SIGKILL');
    } catch (error) {
      if (error?.code !== 'ESRCH') killLeader();
    }
    return;
  }

  // Node exposes no Windows job-object or tree API, and libuv lets grandchildren break away.
  // taskkill /T needs a live root; an exited leader's PID may be reused. When the leader exits
  // with its output pipe still open, capture bounds the wait, closes the pipe and reports a fixed failure.
  if (!leaderRunning()) return;
  const configuredRoot = process.env.SystemRoot ?? process.env.SYSTEMROOT ?? '';
  const systemRoot = path.win32.isAbsolute(configuredRoot) ? configuredRoot : 'C:\\Windows';
  let helper;
  try {
    helper = spawn(path.win32.join(systemRoot, 'System32', 'taskkill.exe'), ['/pid', String(pid), '/T', '/F'], {
      env: { SystemRoot: systemRoot },
      stdio: 'ignore',
      windowsHide: true,
    });
  } catch {
    killLeader();
    return;
  }
  const deadline = setTimeout(() => {
    if (helper.exitCode === null && helper.signalCode === null) helper.kill('SIGKILL');
    helper.unref();
    killLeader();
  }, CLOSE_GRACE_MS);
  helper.on('error', () => {
    clearTimeout(deadline);
    helper.unref();
    killLeader();
  });
  helper.once('exit', (code) => {
    clearTimeout(deadline);
    if (code !== 0) killLeader();
  });
}

/**
 * Runs this Node with `args` in web/, without a shell. Only bounded stdout is collected; neither the
 * runner's deadline nor interruption depends on an inherited pipe closing.
 *
 * @param {string[]} args
 * @param {AbortSignal} interrupt
 * @returns {Promise<{ code: number | null, signal: string | null, stdout: string, failure: string | null }>}
 */
function capture(args, interrupt) {
  interrupt.throwIfAborted();
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, args, {
      cwd: webDir,
      env: childEnv(),
      detached: process.platform !== 'win32',
      stdio: ['ignore', 'pipe', 'ignore'],
      windowsHide: true,
    });
    const chunks = [];
    let size = 0;
    let failure = null;
    let settled = false;
    let grace;

    const finish = (code, signal, error) => {
      if (settled) return;
      settled = true;
      clearTimeout(deadline);
      clearTimeout(grace);
      interrupt.removeEventListener('abort', onInterrupt);
      if (error !== undefined) {
        reject(error);
      } else {
        const stdout = failure === null ? Buffer.concat(chunks, size).toString('utf8') : '';
        resolve({ code, signal, stdout, failure });
      }
    };

    const abandon = (reason) => {
      if (settled || failure !== null) return;
      failure = reason;
      chunks.length = 0;
      clearTimeout(deadline);
      clearTimeout(grace);
      stopTree(child);
      grace = setTimeout(() => {
        child.stdout.destroy();
        child.unref();
        finish(child.exitCode, child.signalCode);
      }, CLOSE_GRACE_MS);
    };

    const onInterrupt = () => abandon('was interrupted');
    const deadline = setTimeout(() => abandon(`timed out after ${LIST_TIMEOUT_MS / 1000} s`), LIST_TIMEOUT_MS);
    interrupt.addEventListener('abort', onInterrupt, { once: true });
    child.stdout.on('data', (chunk) => {
      if (failure !== null) return;
      size += chunk.length;
      if (size > MAX_STDOUT_BYTES) {
        abandon(`printed more than ${MAX_STDOUT_BYTES / (1024 * 1024)} MiB; its output was not read`);
      } else {
        chunks.push(chunk);
      }
    });
    child.stdout.on('error', () => abandon('could not read its output'));
    child.once('exit', () => {
      if (failure !== null) return;
      // A descendant can keep stdout open after the runner exits. Give buffered output time to drain.
      grace = setTimeout(() => abandon('runner left a process holding its output; listing was stopped'), CLOSE_GRACE_MS);
    });
    child.on('error', (error) => {
      if (failure !== null) return;
      if (child.pid === undefined) finish(null, null, error);
      else abandon('could not manage the runner process');
    });
    child.once('close', (code, signal) => finish(code, signal));
  });
}

/**
 * A runner's path as a web/-relative path with forward slashes. A path outside web/ stays `..`-prefixed (or
 * absolute, across Windows drives), so it never matches an expected entry.
 *
 * @param {string} file An absolute path, or one relative to `baseDir`.
 * @param {string} baseDir
 * @returns {string}
 */
function toWebRelative(file, baseDir) {
  return path.relative(webDir, path.resolve(baseDir, file)).split(path.sep).join('/');
}

/** Shows only short, unambiguous paths to regular files confirmed to be inside web/. */
async function safeFile(file, baseDir) {
  const outside = 'a path outside web/';
  const withheld = 'a path withheld from the log';
  const isOutside = (relative) => path.isAbsolute(relative) || relative === '..' || relative.startsWith(`..${path.sep}`);
  const absolute = path.resolve(baseDir, file);
  if (isOutside(path.relative(webDir, absolute))) return outside;

  try {
    const realFile = await realpath(absolute);
    const relative = path.relative(await realpath(webDir), realFile);
    if (isOutside(relative)) return outside;
    if (!(await stat(realFile)).isFile()) return withheld;

    const displayPath = relative.split(path.sep).join('/');
    if (displayPath.length > 200 || !/^[A-Za-z0-9_@+.-]+(?:\/[A-Za-z0-9_@+.-]+)*$/.test(displayPath) || /\s/.test(displayPath)) {
      return withheld;
    }
    return displayPath;
  } catch {
    return withheld;
  }
}

/** Formats the child-process exit status (reported by Node, not read from runner output). */
function describeExit({ code, signal }) {
  return code === null ? `signal ${signal ?? 'unknown'}` : `exit ${code}`;
}

/** Gives a fixed way to inspect a list independently, without forwarding the runner's output. */
function runnerFailure(runner, reason) {
  return `${runner} list ${reason}; run \`${RUNNER_HINTS[runner]}\` in web/ to see its output`;
}

/** Identifies a JSON record rather than an array, scalar, or null. */
function isRecord(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

/** Validates a report path without trimming away potentially significant characters. */
function hasPath(value) {
  return typeof value === 'string' && value.trim() !== '';
}

/**
 * Reads the JSON array of `vitest list --filesOnly --json`, tolerating only noise before the array.
 *
 * @param {string} stdout
 * @returns {unknown[] | null} The entries, or null when the list is not a JSON array.
 */
function parseVitestList(stdout) {
  let parsed;
  try {
    parsed = JSON.parse(stdout.trim());
  } catch {
    const start = stdout.search(/^\[/m);
    if (start === -1) return null;
    try {
      parsed = JSON.parse(stdout.slice(start));
    } catch {
      return null;
    }
  }
  return Array.isArray(parsed) ? parsed : null;
}

/**
 * Lists Vitest's files and returns every violation, with the number of distinct files.
 *
 * @param {AbortSignal} interrupt
 * @returns {Promise<{ violations: string[], fileCount: number }>}
 */
async function checkVitest(interrupt) {
  const result = await capture([await packageBin('vitest', 'vitest'), 'list', '--filesOnly', '--json'], interrupt);
  if (result.failure !== null || result.code !== 0) {
    const reason = result.failure ?? `failed (${describeExit(result)})`;
    return { violations: [runnerFailure('vitest', reason)], fileCount: 0 };
  }

  const entries = parseVitestList(result.stdout);
  if (entries === null) {
    return { violations: [runnerFailure('vitest', 'printed a malformed JSON list')], fileCount: 0 };
  }

  const files = new Map();
  let unreadable = 0;
  for (const entry of entries) {
    if (isRecord(entry) && hasPath(entry.file)) files.set(toWebRelative(entry.file, webDir), entry.file);
    else unreadable += 1;
  }
  const violations = [];
  if (unreadable > 0) violations.push(`vitest list printed ${unreadable} malformed file entr${unreadable === 1 ? 'y' : 'ies'}`);
  if (files.size === 0) violations.push('vitest lists no test file');
  for (const [relative, file] of files) {
    interrupt.throwIfAborted();
    if (relative.startsWith('e2e/')) {
      violations.push(`vitest lists an e2e file: ${await safeFile(file, webDir)}`);
    } else if (!VITEST_FILE.test(relative)) {
      violations.push(`vitest lists a file outside src/**/*.test.ts(x): ${await safeFile(file, webDir)}`);
    }
  }
  return { violations, fileCount: files.size };
}

/** Checks the reporter fields required for a Playwright test to count. */
function isPlaywrightTest(test) {
  return isRecord(test) &&
    typeof test.projectName === 'string' && test.projectName !== '' &&
    typeof test.projectId === 'string' && test.projectId !== '' &&
    typeof test.expectedStatus === 'string' && typeof test.status === 'string';
}

/**
 * Collects Playwright files, specs, tests and invalid entry counts without recursing into report-controlled depth.
 *
 * @param {unknown[]} suites
 * @param {string} rootDir The directory the report's `file` members are relative to.
 * @returns {{ files: Map<string, string>, specs: number, tests: number,
 *   invalidSuites: number, invalidSpecs: number, invalidTests: number }}
 */
function walkSuites(suites, rootDir) {
  const found = { files: new Map(), specs: 0, tests: 0, invalidSuites: 0, invalidSpecs: 0, invalidTests: 0 };
  const pending = [suites];
  while (pending.length > 0) {
    for (const suite of pending.pop()) {
      if (!isRecord(suite)) {
        found.invalidSuites += 1;
        continue;
      }
      const hasFile = hasPath(suite.file);
      const hasSpecs = Array.isArray(suite.specs);
      const hasSuites = Array.isArray(suite.suites);
      if (hasFile) found.files.set(toWebRelative(suite.file, rootDir), suite.file);
      if (!hasFile || !hasSpecs || (Object.hasOwn(suite, 'suites') && !hasSuites) || Object.hasOwn(suite, 'tests')) {
        found.invalidSuites += 1;
      }
      if (hasSuites) pending.push(suite.suites);
      if (!hasSpecs) continue;
      for (const spec of suite.specs) {
        found.specs += 1;
        if (!isRecord(spec)) {
          found.invalidSpecs += 1;
          continue;
        }
        const hasFile = hasPath(spec.file);
        const hasTests = Array.isArray(spec.tests);
        if (hasFile) found.files.set(toWebRelative(spec.file, rootDir), spec.file);
        if (!hasFile || !hasTests || Object.hasOwn(spec, 'specs') || Object.hasOwn(spec, 'suites')) {
          found.invalidSpecs += 1;
        }
        if (!hasTests) continue;
        for (const test of spec.tests) {
          if (isPlaywrightTest(test)) found.tests += 1;
          else found.invalidTests += 1;
        }
      }
    }
  }
  return found;
}

/**
 * Lists Playwright's tests and returns every violation, with the number of tests listed.
 *
 * @param {AbortSignal} interrupt
 * @returns {Promise<{ violations: string[], testCount: number }>}
 */
async function checkPlaywright(interrupt) {
  const result = await capture([
    await packageBin('@playwright/test', 'playwright'), 'test', '--list', '--reporter=json',
  ], interrupt);
  if (result.failure !== null) {
    return { violations: [runnerFailure('playwright', result.failure)], testCount: 0 };
  }

  // Parsed whatever the exit code: "No tests found" arrives as exit 1 with a report.
  let report;
  try {
    report = JSON.parse(result.stdout.trim());
  } catch {
    report = null;
  }
  const violations = new Set();
  if (result.code !== 0) violations.add(runnerFailure('playwright', `failed (${describeExit(result)})`));
  if (!isRecord(report)) {
    violations.add(runnerFailure('playwright', 'printed a malformed JSON report'));
    return { violations: [...violations], testCount: 0 };
  }

  if (!Array.isArray(report.errors)) violations.add('playwright list report lacks a valid errors array');
  let otherErrors = 0;
  for (const error of Array.isArray(report.errors) ? report.errors : []) {
    if (typeof error?.message === 'string' && /no tests found/i.test(error.message)) {
      violations.add(NO_PLAYWRIGHT_TEST);
    } else {
      otherErrors += 1;
    }
  }
  if (otherErrors > 0) {
    violations.add(runnerFailure('playwright', `reported ${otherErrors} error(s)`));
  }

  const validRoot = isRecord(report.config) && hasPath(report.config.rootDir);
  const validSuites = Array.isArray(report.suites);
  if (!validRoot) violations.add('playwright list report lacks a valid config.rootDir');
  if (!validSuites) violations.add('playwright list report lacks a valid suites array');
  if (!validRoot || !validSuites) return { violations: [...violations], testCount: 0 };

  const rootDir = path.resolve(webDir, report.config.rootDir);
  const found = walkSuites(report.suites, rootDir);
  if (found.invalidSuites > 0) violations.add(`playwright list printed ${found.invalidSuites} malformed suite(s)`);
  if (found.invalidSpecs > 0) violations.add(`playwright list printed ${found.invalidSpecs} malformed spec(s)`);
  if (found.invalidTests > 0) violations.add(`playwright list printed ${found.invalidTests} malformed test(s)`);
  if (found.specs === 0 || found.tests === 0) violations.add(NO_PLAYWRIGHT_TEST);
  if (found.specs > 1) violations.add(`playwright list expected one spec, found ${found.specs}`);
  if (found.tests > 1) violations.add(`playwright list expected one test, found ${found.tests}`);
  for (const [relative, file] of found.files) {
    interrupt.throwIfAborted();
    if (relative !== PLAYWRIGHT_FILE) {
      violations.add(`playwright lists an unexpected file: ${await safeFile(file, rootDir)}`);
    }
  }
  return { violations: [...violations], testCount: found.tests };
}

/**
 * Runs one runner's check, turning a runner that cannot be started into a violation, so the other runner is
 * still checked.
 */
async function guarded(runner, check, interrupt) {
  try {
    return await check(interrupt);
  } catch (error) {
    const code = typeof error?.code === 'string' && /^[A-Z][A-Z0-9_]{1,31}$/.test(error.code) ? ` (${error.code})` : '';
    const message = error?.cause === PACKAGE_BIN_ERROR ? error.message : runnerFailure(runner, `could not be read${code}`);
    return { violations: [message], fileCount: 0, testCount: 0 };
  }
}

/** Checks the no-argument invocation, then runs the checks serially and forwards interruption. */
async function main(argv) {
  if (argv.length !== 0) {
    console.error('usage: node scripts/test-lists.mjs (it takes no arguments)');
    process.exitCode = 2;
    return;
  }

  const controller = new AbortController();
  const { signal } = controller;
  const onInterrupt = (name) => {
    if (signal.aborted) return;
    process.exitCode = name === 'SIGINT' ? 130 : 143;
    console.error('test lists: interrupted');
    controller.abort();
  };
  process.on('SIGINT', onInterrupt);
  process.on('SIGTERM', onInterrupt);
  try {
    // One after the other: each runner starts its own workers.
    const vitest = await guarded('vitest', checkVitest, signal);
    if (signal.aborted) return;
    const playwright = await guarded('playwright', checkPlaywright, signal);
    if (signal.aborted) return;
    const violations = [...vitest.violations, ...playwright.violations];

    if (violations.length > 0) {
      for (const violation of violations) {
        console.error(violation);
      }
      console.error(
        'test lists: FAILED (vitest must list only src/**/*.test.ts(x); playwright only e2e/smoke.spec.js)',
      );
      process.exitCode = 1;
      return;
    }

    console.log(
      `test lists: ok (vitest ${vitest.fileCount} files under src/, ` +
        `playwright ${PLAYWRIGHT_FILE} with ${playwright.testCount} test(s))`,
    );
  } finally {
    process.off('SIGINT', onInterrupt);
    process.off('SIGTERM', onInterrupt);
  }
}

await main(process.argv.slice(2));
