// Proves that the two test runners collect disjoint, expected lists of files:
//
//   vitest      only src/**/*.test.ts and src/**/*.test.tsx (the `test.include` of vite.config.js);
//   playwright  only e2e/smoke.spec.js (the `testDir: 'e2e'` of playwright.config.js).
//
// Without that include, Vitest's default glob also imports e2e/smoke.spec.js; without that testDir, Playwright
// scans all of web/ and loads the Vitest files. Each runner is asked for its list only, which starts neither
// Playwright's webServer nor a browser, so no API and no database is needed. Both listings run with every
// connection setting removed from their environment, which proves that `npm run lint` needs no database
// configuration and that playwright.config.js, with e2e/support/env.js, loads without it.
//
// Usage: node scripts/test-lists.mjs, the last step of `npm run lint`. Paths resolve from this file, so any working
// directory works. Needs `npm ci` in web/.
//
// Exit codes: 0 both lists are as expected; 1 a list holds an unexpected entry, or a runner failed.

import { spawn } from 'node:child_process';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const webDir = path.resolve(fileURLToPath(new URL('..', import.meta.url)));

const LIST_TIMEOUT_MS = 120_000;
const STDERR_TAIL_CHARS = 4096;

const VITEST_FILE = /^src\/(?:[^/]+\/)*[^/]+\.test\.tsx?$/;
const PLAYWRIGHT_FILE = 'e2e/smoke.spec.js';
const NO_PLAYWRIGHT_TEST = 'playwright lists no test';

// Removed from both listings' environment, compared upper-cased. The connection variables prove that listing
// needs no database; the JSON output variables would send Playwright's report to a file instead of stdout.
const CONNECTION_VARIABLE = /^connectionstrings__/i;
const REMOVED_VARIABLES = new Set([
  'MSSQL_SA_PASSWORD',
  'PLAYWRIGHT_JSON_OUTPUT_NAME',
  'PLAYWRIGHT_JSON_OUTPUT_FILE',
  'PLAYWRIGHT_JSON_OUTPUT_DIR',
  'FORCE_COLOR',
]);

function messageOf(error) {
  return error instanceof Error ? error.message : String(error);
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

/**
 * The caller's environment without the connection settings, the Playwright JSON output redirections and forced
 * colour, with colour turned off so that both runners print plain, parseable text. Values are copied, never shown.
 *
 * @returns {Record<string, string>}
 */
function childEnv() {
  const env = {};
  for (const [name, value] of Object.entries(process.env)) {
    if (value === undefined || CONNECTION_VARIABLE.test(name) || REMOVED_VARIABLES.has(name.toUpperCase())) {
      continue;
    }
    env[name] = value;
  }
  env.NO_COLOR = '1';
  return env;
}

/**
 * Runs this Node with `args` in web/, without a shell, and collects both output streams in full. A run that
 * outlasts LIST_TIMEOUT_MS is killed and reported with `timedOut`.
 *
 * @param {string[]} args
 * @returns {Promise<{ code: number | null, signal: string | null, stdout: string, stderr: string, timedOut: boolean }>}
 */
function capture(args) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, args, {
      cwd: webDir,
      env: childEnv(),
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
    });

    let stdout = '';
    let stderr = '';
    let timedOut = false;
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', (chunk) => {
      stdout += chunk;
    });
    child.stderr.on('data', (chunk) => {
      stderr += chunk;
    });

    const timer = setTimeout(() => {
      timedOut = true;
      child.kill('SIGKILL');
    }, LIST_TIMEOUT_MS);

    // A worker the killed runner left behind may still hold the pipes open, so a timed-out run stops waiting
    // for them once the runner itself has exited.
    child.once('exit', () => {
      if (timedOut) {
        child.stdout.destroy();
        child.stderr.destroy();
      }
    });
    child.once('error', (error) => {
      clearTimeout(timer);
      reject(error);
    });
    child.once('close', (code, signal) => {
      clearTimeout(timer);
      resolve({ code, signal, stdout, stderr, timedOut });
    });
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

function describeExit({ code, signal }) {
  return code === null ? `signal ${signal ?? 'unknown'}` : `exit ${code}`;
}

/** A runner-failure line followed by the end of the runner's stderr, indented under it. */
function runnerFailure(headline, result) {
  const tail = result.stderr.trim().slice(-STDERR_TAIL_CHARS);
  return tail === '' ? headline : `${headline}\n${tail.replace(/^/gm, '  ')}`;
}

/**
 * The files of `vitest list --filesOnly`: the JSON array it prints, then the same array after any leading noise,
 * then the plain one-path-per-line form.
 *
 * @param {string} stdout
 * @returns {{ files: string[], unreadable: string[] }} web/-relative files, and JSON entries that name no file.
 */
function parseVitestList(stdout) {
  const fromJson = (text) => {
    const parsed = JSON.parse(text);
    if (!Array.isArray(parsed)) {
      throw new TypeError('not a JSON array');
    }
    const files = [];
    const unreadable = [];
    for (const entry of parsed) {
      if (typeof entry?.file === 'string' && entry.file !== '') {
        files.push(toWebRelative(entry.file, webDir));
      } else {
        unreadable.push(JSON.stringify(entry));
      }
    }
    return { files, unreadable };
  };

  try {
    return fromJson(stdout.trim());
  } catch {
    // Not JSON from the first character; retried below.
  }

  const lines = stdout.split(/\r?\n/);
  const start = lines.findIndex((line) => line.startsWith('['));
  if (start !== -1) {
    try {
      return fromJson(lines.slice(start).join('\n').trim());
    } catch {
      // Not a JSON array after the noise either; read the plain form.
    }
  }

  const files = lines
    .map((line) => line.trim().replace(/^\[[^\]]*\]\s+/, ''))
    .filter((line) => line !== '')
    .map((line) => toWebRelative(line, webDir));
  return { files, unreadable: [] };
}

/**
 * Lists Vitest's files and returns every violation, with the number of distinct files.
 *
 * @returns {Promise<{ violations: string[], fileCount: number }>}
 */
async function checkVitest() {
  const result = await capture([await packageBin('vitest', 'vitest'), 'list', '--filesOnly', '--json']);
  if (result.timedOut) {
    return { violations: [runnerFailure(`vitest list timed out after ${LIST_TIMEOUT_MS / 1000} s`, result)], fileCount: 0 };
  }
  if (result.code !== 0) {
    return { violations: [runnerFailure(`vitest list failed (${describeExit(result)})`, result)], fileCount: 0 };
  }

  const { files, unreadable } = parseVitestList(result.stdout);
  const distinct = [...new Set(files)];
  const violations = unreadable.map((entry) => `vitest list printed an entry without a file: ${entry}`);
  for (const file of distinct) {
    if (file.startsWith('e2e/')) {
      violations.push(`vitest lists an e2e file: ${file}`);
    } else if (!VITEST_FILE.test(file)) {
      violations.push(`vitest lists a file outside src/**/*.test.ts(x): ${file}`);
    }
  }
  return { violations, fileCount: distinct.length };
}

/**
 * Collects the files, specs and tests of a Playwright JSON report's suites, nested through `suites`.
 *
 * @param {unknown} suites
 * @param {string} rootDir The directory the report's `file` members are relative to.
 * @param {{ files: Set<string>, specs: number, tests: number }} found
 */
function walkSuites(suites, rootDir, found) {
  if (!Array.isArray(suites)) {
    return;
  }
  for (const suite of suites) {
    if (typeof suite?.file === 'string' && suite.file !== '') {
      found.files.add(toWebRelative(suite.file, rootDir));
    }
    for (const spec of Array.isArray(suite?.specs) ? suite.specs : []) {
      found.specs += 1;
      found.tests += Array.isArray(spec?.tests) ? spec.tests.length : 0;
      if (typeof spec?.file === 'string' && spec.file !== '') {
        found.files.add(toWebRelative(spec.file, rootDir));
      }
    }
    walkSuites(suite?.suites, rootDir, found);
  }
}

/**
 * Lists Playwright's tests and returns every violation, with the number of tests listed.
 *
 * @returns {Promise<{ violations: string[], testCount: number }>}
 */
async function checkPlaywright() {
  const result = await capture([await packageBin('@playwright/test', 'playwright'), 'test', '--list', '--reporter=json']);
  if (result.timedOut) {
    return { violations: [runnerFailure(`playwright list timed out after ${LIST_TIMEOUT_MS / 1000} s`, result)], testCount: 0 };
  }

  // Parsed whatever the exit code: "No tests found" arrives as exit 1 with a report.
  let report;
  try {
    report = JSON.parse(result.stdout.trim());
  } catch {
    report = null;
  }
  if (report === null || typeof report !== 'object' || Array.isArray(report)) {
    return { violations: [runnerFailure(`playwright list failed (${describeExit(result)})`, result)], testCount: 0 };
  }

  const violations = new Set();
  const errors = Array.isArray(report.errors) ? report.errors : [];
  for (const error of errors) {
    const message = typeof error?.message === 'string' ? error.message.trim() : '';
    if (/no tests found/i.test(message)) {
      violations.add(NO_PLAYWRIGHT_TEST);
    } else {
      // Continuation lines are indented, so each violation starts on a line of its own.
      const text = message === '' ? JSON.stringify(error) : message.replace(/\r?\n/g, '\n  ');
      violations.add(`playwright list error: ${text}`);
    }
  }

  const rootDir = typeof report.config?.rootDir === 'string' && report.config.rootDir !== ''
    ? report.config.rootDir
    : path.join(webDir, 'e2e');
  const found = { files: new Set(), specs: 0, tests: 0 };
  walkSuites(report.suites, rootDir, found);

  if (found.specs === 0) {
    violations.add(NO_PLAYWRIGHT_TEST);
  }
  for (const file of found.files) {
    if (file !== PLAYWRIGHT_FILE) {
      violations.add(`playwright lists an unexpected file: ${file}`);
    }
  }
  if (result.code !== 0 && errors.length === 0) {
    violations.add(runnerFailure(`playwright list failed (${describeExit(result)})`, result));
  }
  return { violations: [...violations], testCount: found.tests };
}

/**
 * Runs one runner's check, turning a runner that cannot be started into a violation, so the other runner is
 * still checked.
 */
async function guarded(runner, check) {
  try {
    return await check();
  } catch (error) {
    return { violations: [`could not list ${runner} files: ${messageOf(error)}`], fileCount: 0, testCount: 0 };
  }
}

async function main() {
  // One after the other: each runner starts its own workers.
  const vitest = await guarded('vitest', checkVitest);
  const playwright = await guarded('playwright', checkPlaywright);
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
}

await main();
