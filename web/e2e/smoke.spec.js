// The one browser smoke test of the Data Entry client, "SC-2 Data Entry workflow".
//
// It drives the built client (web/dist) served by the API that playwright.config.js starts, against the seeded
// EpiRehearsal database, through the workflow of the legacy EnterMainForm: open a form, create, edit and save,
// find, and mark a record as deleted. For navigation, it goes to position 1, then uses Next and Previous.
// The rows it writes are read back through e2e/support/sql-probe.cs. Its first step is also the SC-1 evidence
// that the served client reaches the API, and that the reserved paths never answer with the client.
//
// Every P0 step throws on failure and fails the test. The two P1 steps (SC-10, SC-12 c) then run with their own
// time budget; each records "passed", "failed: <reason>" or "not-delivered" as an annotation, on the console
// and in p1-steps.json when writable. It never fails the test or hides the P0 result.
//
// Form structure (fields, prompts, pages, grid columns and control types) is read from GET /api/forms/{viewId},
// and the check-code scenario values from testdata/scenarios/check_code_scenarios.json, both at run time. Only
// the two form names SC-2 itself names are written here.
//
// Loading this module reads nothing and calls nothing: `npm run lint` lists the tests with no database and no
// connection variables, so every file read, environment check and probe call happens inside the test body.
// No message built here holds the connection string or any of its parts.

import { test, expect } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import console from 'node:console';
import { randomUUID } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import process from 'node:process';
import { fileURLToPath } from 'node:url';
import { probeEnvironment, requireConnectionString, requireValidBaseURL } from './support/env.js';

const specPath = fileURLToPath(import.meta.url);
const webDir = fileURLToPath(new URL('..', import.meta.url));
const scenarioFile = new URL('../../testdata/scenarios/check_code_scenarios.json', import.meta.url);

const CASE_REPORT = 'CaseReport';
const FOOD_HISTORY = 'FoodHistory';
const EXPECTED_DATABASE = 'EpiRehearsal';

/** The mount element of web/index.html, present only in the served client document. */
const CLIENT_ROOT = '<div id="root"';

/** The wait for network-driven UI in the P0 steps. */
const WAIT = { timeout: 15_000 };
/** The limit of every Playwright call inside a P1 step. */
const P1_WAIT = { timeout: 10_000 };
const P1_STEP_LIMIT_MS = 30_000;
// Two step limits and two cleanup windows must fit in the 75 s P1 extension.
const P1_CLEANUP_LIMIT_MS = 7_000;

// The first probe call restores two packages and compiles the file-based app; later calls reuse that build.
const FIRST_PROBE_TIMEOUT_MS = 180_000;
const PROBE_TIMEOUT_MS = 90_000;

// e2e-<guid> is 40 characters and its edited form 47, so the marker field must hold at least that many.
const EDITED_MARKER_LENGTH = 47;

/** The field types the editor renders as a value control, which Find also offers. */
const DATA_FIELD_TYPES = new Set(['text', 'multiline', 'number', 'date', 'checkbox', 'option', 'legalValues']);

/** The one diagnostic Analyze returns for a program in a build without the P1 interpreter. */
const SKELETON_COMMAND = 'CHECKCODE';
const SKELETON_MESSAGE = 'Check code evaluation is not available in this build.';

const PASSED = 'passed';
const NOT_DELIVERED = 'not-delivered';
const TIMED_OUT = 'failed: timed out after 30 s';

/** Only fixed reasons and metadata identifiers belong in this error's message. */
class SmokeFailure extends Error {}

function failureReason(error) {
  if (error instanceof SmokeFailure) {
    return error.message;
  }
  if (error?.name === 'TimeoutError') {
    return 'a browser action timed out';
  }
  const matcher = error?.matcherResult?.name;
  return typeof matcher === 'string' && /^to[A-Z][A-Za-z]+$/.test(matcher)
    ? `assertion ${matcher} failed`
    : 'unexpected error';
}

async function redactFailure(context, body) {
  try {
    return await body();
  } catch (error) {
    const failure = new SmokeFailure(`${context}: ${failureReason(error)}`);
    // Keep only spec locations from stack frames, not arbitrary text from a message or call log.
    const frames = [];
    for (const line of typeof error?.stack === 'string' ? error.stack.split('\n') : []) {
      const file = line.lastIndexOf(`${specPath}:`);
      if (line.startsWith('    at ') && file !== -1) {
        const position = /^(\d+:\d+)\)?$/.exec(line.slice(file + specPath.length + 1));
        if (position !== null) {
          frames.push(`    at ${specPath}:${position[1]}`);
        }
      }
    }
    if (frames.length > 0) {
      failure.stack = [`${failure.name}: ${failure.message}`, ...frames].join('\n');
    }
    throw failure;
  }
}

function p0Step(title, body) {
  return test.step(title, () => redactFailure(title, body));
}

/* --------------------------------------------------------------------------------- Definitions */

/** The client's `<label>` text: the prompt, or the field name when the prompt is null or blank. */
function labelOf(field) {
  return field.prompt !== null && field.prompt.trim() !== '' ? field.prompt : field.name;
}

function allFields(definition) {
  return definition.pages.flatMap((page) => page.fields);
}

/** Requests match field names ignoring case; responses carry the stored casing. */
function sameName(left, right) {
  return typeof left === 'string' && typeof right === 'string' && left.toUpperCase() === right.toUpperCase();
}

function fieldByName(definition, name) {
  const field = allFields(definition).find((candidate) => sameName(candidate.name, name));
  if (field === undefined) {
    throw new SmokeFailure(`${definition.name} has no field named ${name}`);
  }
  return field;
}

function pageOf(definition, field) {
  const owner = definition.pages.find((page) => page.pageId === field.pageId);
  if (owner === undefined) {
    throw new SmokeFailure(`${definition.name} has no page ${field.pageId} for field ${field.name}`);
  }
  return owner;
}

/** Exact-label locators need the label to name one control of the page the editor shows. */
function hasUniqueLabel(definition, field) {
  return pageOf(definition, field).fields.filter((other) => labelOf(other) === labelOf(field)).length === 1;
}

function formNamed(forms, name) {
  const summary = forms.find((form) => form.name === name);
  if (summary === undefined) {
    throw new SmokeFailure(`GET /api/forms does not list ${name}`);
  }
  return summary;
}

/**
 * The field that carries the test's marker: the first grid column that is a writable text field with no pattern
 * and room for the edited marker, so the record grid shows it and q, Find and the probe can match it.
 */
function chooseMarkerField(definition) {
  for (const name of definition.gridColumns) {
    const field = fieldByName(definition, name);
    const { readOnly, pattern, maxLength } = field.validation;
    if (field.fieldType === 'text' && readOnly === false && pattern === null &&
        (maxLength === null || maxLength >= EDITED_MARKER_LENGTH)) {
      if (!hasUniqueLabel(definition, field)) {
        throw new SmokeFailure(`The marker field ${field.name} shares its label with another field of its page`);
      }
      return field;
    }
  }
  throw new SmokeFailure(
    `No grid column of ${definition.name} is a writable text field with no pattern and a capacity of at least ` +
      `${EDITED_MARKER_LENGTH} characters`,
  );
}

/** A value column of the given page, labelled on one line and uniquely, to show that the page renders. */
function chooseVisibleField(definition, page) {
  const field = page.fields.find((candidate) =>
    DATA_FIELD_TYPES.has(candidate.fieldType) && !/[\r\n]/.test(labelOf(candidate)) &&
    hasUniqueLabel(definition, candidate));
  if (field === undefined) {
    throw new SmokeFailure(`Page ${page.name} of ${definition.name} has no uniquely labelled data field`);
  }
  return field;
}

/* ------------------------------------------------------------------------------------- Requests */

async function getJson(request, path) {
  const response = await request.get(path);
  expect(response.status(), `GET ${path}`).toBe(200);
  return response.json();
}

function probeFailure(error, timeoutMs) {
  if (error.code === 'ETIMEDOUT') {
    return `timed out after ${timeoutMs / 1000} s`;
  }
  if (error.code === 'ENOENT') {
    return 'dotnet could not be started';
  }
  switch (error.status) {
    case 1: return 'usage/configuration error';
    case 2: return 'SQL Server at SQL_HOST unreachable or login refused';
    case 3: return 'wrong database or rehearsal metadata not loaded';
    case 4: return 'query failure';
    default: return error.signal ?? 'unexpected exit';
  }
}

/** Signals only the probe's POSIX process group; ESRCH means no members remain. */
function signalProbeGroup(pid, signal) {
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
function stopProbeTree(pid) {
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

/**
 * Runs the SQL probe from web/ with the connection the API was started with and returns its last non-blank
 * stdout line, because `dotnet run` may print build output first.
 */
function probe(args, { testInfo, startedAt, timeoutMs = PROBE_TIMEOUT_MS }) {
  const mode = args[0];
  // A synchronous child blocks Playwright's timer. Reserve time for tree cleanup, reporting and teardown.
  const timeout = Math.min(timeoutMs, testInfo.timeout - (Date.now() - startedAt) - 15_000);
  if (timeout <= 0) {
    throw new SmokeFailure(`sql-probe ${mode}: no test time remains for the probe`);
  }

  let stdout;
  try {
    stdout = execFileSync('dotnet', ['run', 'e2e/support/sql-probe.cs', '--', ...args], {
      cwd: webDir,
      env: probeEnvironment(),
      encoding: 'utf8',
      timeout,
      // Kill the launcher at the deadline, then clean up its detached group on POSIX. On Windows,
      // TerminateProcess ends dotnet and its kill-on-close job ends the app.
      killSignal: 'SIGKILL',
      detached: process.platform !== 'win32',
      stdio: ['ignore', 'pipe', 'pipe'],
    });
  } catch (error) {
    let reason = probeFailure(error, timeout);
    if (process.platform !== 'win32' && Number.isInteger(error.pid) && error.pid > 0) {
      const cleanupFailure = 'the probe process tree could not be stopped';
      try {
        if (!stopProbeTree(error.pid)) {
          reason = cleanupFailure;
        }
      } catch {
        reason = cleanupFailure;
      }
    }
    throw new SmokeFailure(`sql-probe ${mode}: ${reason}`);
  }
  return stdout.split(/\r?\n/).filter((line) => line.trim() !== '').at(-1);
}

/** The row of `table` keyed by `globalRecordId`, as an object keyed by catalog column name, or null. */
function probeRow(table, globalRecordId, budget) {
  const line = probe([table, globalRecordId], budget);
  let row;
  try {
    row = JSON.parse(line);
  } catch {
    throw new SmokeFailure(`sql-probe ${table}: printed no JSON row`);
  }
  if (row !== null && (typeof row !== 'object' || Object.getPrototypeOf(row) !== Object.prototype)) {
    throw new SmokeFailure(`sql-probe ${table}: printed no JSON row`);
  }
  return row;
}

/** A probed column, found ignoring case, as the catalog spelling may differ from the metadata name. */
function columnOf(row, column) {
  if (row === null) {
    throw new SmokeFailure(`The probed row holding ${column} is missing`);
  }
  const key = Object.keys(row).find((candidate) => sameName(candidate, column));
  if (key === undefined) {
    throw new SmokeFailure(`The probed row has no column ${column}`);
  }
  return row[key];
}

/** Starts waiting before the action; consume the result afterward without leaving a rejection unhandled. */
function waitForApi(page, method, pathname, extra, options) {
  const pending = page.waitForResponse(
    (response) =>
      response.request().method() === method &&
      new URL(response.url()).pathname === pathname &&
      (extra === undefined || extra(response)),
    options,
  ).then((response) => ({ response }), (error) => ({ error }));
  return async () => {
    const result = await pending;
    if ('error' in result) {
      throw result.error;
    }
    return result.response;
  };
}

function queryOf(response) {
  return new URL(response.url()).searchParams;
}

/* ------------------------------------------------------------------------------------- Locators */

function button(scope, name) {
  return scope.getByRole('button', { name, exact: true });
}

function formButton(page, name) {
  return button(page, name);
}

function workspaceHeading(page, name) {
  return page.getByRole('heading', { level: 1, name, exact: true });
}

function recordPosition(page) {
  return page.getByLabel('Record position', { exact: true });
}

function goToInput(page) {
  return page.getByLabel('Go to record', { exact: true });
}

function pageTabs(page) {
  return page.getByRole('tablist').getByRole('tab');
}

function pageTab(page, name) {
  return page.getByRole('tablist').getByRole('tab', { name, exact: true });
}

function recordEditor(page) {
  return page.getByTestId('record-editor');
}

/** An option field is labelled by the legend of its radio group, every other value control by its `<label>`. */
function controlOf(scope, field) {
  return field.fieldType === 'option'
    ? scope.getByRole('group', { name: labelOf(field), exact: true })
    : scope.getByLabel(labelOf(field), { exact: true });
}

function searchRecords(page) {
  return page.getByLabel('Search records', { exact: true });
}

function showDeletedRecords(page) {
  return page.getByLabel('Show deleted records', { exact: true });
}

function gridRows(page) {
  return page
    .getByRole('table')
    .getByRole('row')
    .filter({ has: page.getByRole('button', { name: 'Open', exact: true }) });
}

async function expectInputValue(input, value, message, options = WAIT) {
  await expect.poll(async () => (await input.inputValue(options)) === value, { ...options, message }).toBe(true);
}

async function expectRowMarker(row, value) {
  await expect.poll(async () => (await row.textContent(WAIT))?.includes(value) === true, {
    ...WAIT,
    message: 'the grid row contains the saved marker',
  }).toBe(true);
}

/**
 * Waits until the record session is idle. The workspace disables the go-to box while any request of the session
 * runs, so an enabled box means the last load or save has been applied; a command sent earlier would be dropped.
 */
async function waitForSessionIdle(page, options = WAIT) {
  await expect(goToInput(page)).toBeEnabled(options);
}

/** Shows the editor page that holds `field`; selecting the page already shown changes nothing. */
async function showPageOf(page, definition, field, options) {
  await pageTab(page, pageOf(definition, field).name).click(options);
}

/* ------------------------------------------------------------------------------------- P1 steps */

function describeFailure(error) {
  return `failed: ${failureReason(error)}`;
}

/** Bounds APIs without a timeout option. Both contestants are observed even after the race settles. */
async function withDeadline(promise, ms, operation) {
  let timer;
  try {
    const deadline = new Promise((_, reject) => {
      timer = setTimeout(() => reject(new SmokeFailure(`${operation} timed out after ${ms / 1000} s`)), ms);
    });
    return await Promise.race([promise, deadline]);
  } finally {
    clearTimeout(timer);
  }
}

async function closeP1Page(page) {
  await withDeadline(page.close(), P1_WAIT.timeout, 'closing the P1 page');
}

/** Each P1 body races a 30 s limit and opens its own page if needed. Its outcome never fails or hides P0. */
async function runP1Step(page, testInfo, results, step, body) {
  await test.step(`P1 ${step}`, async () => {
    let stepPage;
    let acceptingPage = true;
    const openPage = async () => {
      if (!acceptingPage) {
        throw new SmokeFailure('the P1 step is no longer accepting a page');
      }
      try {
        const opening = page.context().newPage().then(async (candidate) => {
          if (acceptingPage) {
            stepPage = candidate;
            return candidate;
          }
          // A page returned after a deadline still belongs to this step, not the next one.
          await closeP1Page(candidate);
          throw new SmokeFailure('the P1 page arrived after its deadline');
        });
        return await withDeadline(opening, P1_WAIT.timeout, 'opening the P1 page');
      } catch (error) {
        acceptingPage = false;
        throw error;
      }
    };

    let timer;
    const limit = new Promise((resolve) => {
      timer = setTimeout(() => resolve(TIMED_OUT), P1_STEP_LIMIT_MS);
    });
    const work = (async () => {
      try {
        const result = await body(openPage);
        return result === NOT_DELIVERED ? NOT_DELIVERED : PASSED;
      } catch (error) {
        return describeFailure(error);
      }
    })();

    let outcome;
    try {
      outcome = await Promise.race([work, limit]);
    } finally {
      acceptingPage = false;
      clearTimeout(timer);
    }

    if (stepPage !== undefined) {
      // Closing interrupts pending browser work. Wait for both close and work, within the cleanup budget.
      const closing = closeP1Page(stepPage).then(() => null, (error) => describeFailure(error));
      try {
        const [closeFailure] = await withDeadline(Promise.all([closing, work]), P1_CLEANUP_LIMIT_MS, 'P1 cleanup');
        if (closeFailure !== null && outcome !== TIMED_OUT) {
          outcome = closeFailure;
        }
      } catch (error) {
        if (outcome !== TIMED_OUT) {
          outcome = describeFailure(error);
        }
      }
    }

    const result = { step, outcome };
    results.push(result);
    try {
      writeFileSync(testInfo.outputPath('p1-steps.json'), `${JSON.stringify(results, null, 2)}\n`);
    } catch {
      const writeFailure = 'p1-steps.json could not be written';
      result.outcome = outcome.startsWith('failed: ')
        ? `${outcome}; ${writeFailure}`
        : `failed: ${writeFailure} (step ${outcome})`;
    }
    testInfo.annotations.push({ type: 'P1', description: `${step}: ${result.outcome}` });
    console.log(`P1 ${step}: ${result.outcome}`);
  });
}

function scenarioById(scenarios, id) {
  const scenario = scenarios.find((candidate) => candidate.id === id);
  if (scenario === undefined) {
    throw new SmokeFailure(`The scenario catalog has no ${id}`);
  }
  return scenario;
}

/** The field of a scenario event such as "Sex.After". */
function eventFieldOf(scenario) {
  const dot = scenario.event.indexOf('.');
  if (dot <= 0) {
    throw new SmokeFailure(`Scenario ${scenario.id} has no field event`);
  }
  return scenario.event.slice(0, dot);
}

function givenValue(scenario, name) {
  const key = Object.keys(scenario.given).find((candidate) => sameName(candidate, name));
  const value = key === undefined ? undefined : scenario.given[key];
  if (typeof value !== 'string') {
    throw new SmokeFailure(`Scenario ${scenario.id} gives no text value for ${name}`);
  }
  return value;
}

/**
 * SC-10: LY-01 and LY-02 in the browser, on a New CaseReport record that is never saved. The Before block of
 * LY-03's field disables the target while the trigger is empty, so both transitions start from a known state.
 */
async function fieldEventEffect(openPage, definition) {
  if (definition.unsupportedCheckCode.some((d) => d.command === SKELETON_COMMAND && d.message === SKELETON_MESSAGE)) {
    return NOT_DELIVERED;
  }

  const page = await openPage();
  await page.goto('/', P1_WAIT);

  const { scenarios } = JSON.parse(readFileSync(scenarioFile, 'utf8'));
  const enables = scenarioById(scenarios, 'LY-01');
  const disables = scenarioById(scenarios, 'LY-02');
  const before = scenarioById(scenarios, 'LY-03');

  const expected = Object.keys(enables.expect);
  if (expected.length !== 1) {
    throw new SmokeFailure(`Scenario ${enables.id} expects ${expected.length} fields, not one`);
  }
  const triggerField = fieldByName(definition, eventFieldOf(enables));
  const targetField = fieldByName(definition, expected[0]);
  const beforeField = fieldByName(definition, eventFieldOf(before));
  const firstTriggerValue = givenValue(enables, triggerField.name);
  const targetValue = givenValue(disables, targetField.name);
  const secondTriggerValue = givenValue(disables, triggerField.name);

  // Comment Legal fields take the column rule, so both are text inputs that take the scenario values as typed.
  for (const field of [triggerField, targetField]) {
    if (field.fieldType !== 'text') {
      throw new SmokeFailure(`${field.name} is ${field.fieldType}, not the text input the scenarios type into`);
    }
  }
  for (const field of [triggerField, targetField, beforeField]) {
    if (!hasUniqueLabel(definition, field)) {
      throw new SmokeFailure(`${field.name} shares its label with another field of its page`);
    }
  }

  await formButton(page, definition.name).click(P1_WAIT);
  await expect(recordPosition(page)).toHaveText(/^\[\d+\] of \d+$/, P1_WAIT);
  await waitForSessionIdle(page, P1_WAIT);
  await button(page, 'New').click(P1_WAIT);
  await expect(recordPosition(page)).toHaveText(/^New of \d+$/, P1_WAIT);

  const editor = recordEditor(page);
  const eventPath = `/api/forms/${definition.viewId}/checkcode/field-event`;
  const fieldEvent = (event, field) =>
    waitForApi(
      page,
      'POST',
      eventPath,
      (response) => {
        const body = response.request().postDataJSON();
        return body !== null && body.event === event && sameName(body.fieldName, field.name);
      },
      P1_WAIT,
    );
  const control = async (field) => {
    await showPageOf(page, definition, field, P1_WAIT);
    return controlOf(editor, field);
  };
  // Clicking the heading moves focus to no other field, so no further FieldBefore can be taken for the effect.
  const leave = () => workspaceHeading(page, definition.name).click(P1_WAIT);
  const settled = () => expect(editor).toHaveAttribute('data-field-events', 'idle', P1_WAIT);

  const beforeResponse = fieldEvent('FieldBefore', beforeField);
  await (await control(beforeField)).click(P1_WAIT);
  await leave();
  expect((await beforeResponse()).status(), `FieldBefore ${beforeField.name}`).toBe(200);
  await settled();
  await expect(await control(targetField)).toBeDisabled(P1_WAIT);

  const firstAfterResponse = fieldEvent('FieldAfter', triggerField);
  await (await control(triggerField)).fill(firstTriggerValue, P1_WAIT);
  await leave();
  expect((await firstAfterResponse()).status(), `FieldAfter ${triggerField.name}`).toBe(200);
  await settled();
  await expect(await control(targetField)).toBeEnabled(P1_WAIT);

  await (await control(targetField)).fill(targetValue, P1_WAIT);
  await leave();
  await settled();
  await expectInputValue(await control(targetField), targetValue, 'the target holds the scenario value', P1_WAIT);

  const secondAfterResponse = fieldEvent('FieldAfter', triggerField);
  await (await control(triggerField)).fill(secondTriggerValue, P1_WAIT);
  await leave();
  expect((await secondAfterResponse()).status(), `FieldAfter ${triggerField.name}`).toBe(200);
  await settled();
  const target = await control(targetField);
  await expect(target).toBeDisabled(P1_WAIT);
  await expectInputValue(target, '', 'the target is cleared', P1_WAIT);
  return PASSED;
}

/** SC-12 c: a loaded record at a 360 px viewport scrolls no wider than the viewport. */
async function narrowLayout(openPage, definition) {
  const page = await openPage();
  await page.goto('/', P1_WAIT);
  await withDeadline(page.setViewportSize({ width: 360, height: 800 }), P1_WAIT.timeout, 'setting the layout viewport');
  await expect(formButton(page, definition.name)).toBeVisible(P1_WAIT);

  // The placeholder tokens.css of a P0-only build declares no token, whatever the overflow result.
  const background = await withDeadline(
    page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--color-bg').trim()),
    P1_WAIT.timeout,
    'reading the layout token',
  );
  if (background === '') {
    return NOT_DELIVERED;
  }

  await formButton(page, definition.name).click(P1_WAIT);
  await expect(recordPosition(page)).toHaveText(/^\[1\] of \d+$/, P1_WAIT);
  await waitForSessionIdle(page, P1_WAIT);
  const { scrollWidth, clientWidth } = await withDeadline(
    page.evaluate(() => ({
      scrollWidth: document.documentElement.scrollWidth,
      clientWidth: document.documentElement.clientWidth,
    })),
    P1_WAIT.timeout,
    'measuring the layout width',
  );
  if (scrollWidth > clientWidth) {
    throw new SmokeFailure(`horizontal scroll: scrollWidth ${scrollWidth} > clientWidth ${clientWidth}`);
  }
  return PASSED;
}

/* ----------------------------------------------------------------------------------------- Test */

test('SC-2 Data Entry workflow', async ({ page, request }, testInfo) => {
  const startedAt = Date.now();
  // The P0 budget, which includes the first restore and compile of the probe.
  test.setTimeout(Math.max(testInfo.timeout, 300_000));
  const budget = { testInfo, startedAt };

  const { caseSummary, foodSummary, caseDef, foodDef, markerField } = await redactFailure('P0: setup', async () => {
    try {
      requireValidBaseURL();
      requireConnectionString();
    } catch {
      throw new SmokeFailure('invalid browser URL or missing SQL connection settings');
    }
    if (probe(['--identity'], { ...budget, timeoutMs: FIRST_PROBE_TIMEOUT_MS }) !== EXPECTED_DATABASE) {
      throw new SmokeFailure('sql-probe --identity: did not print the expected database name');
    }

    const forms = await getJson(request, '/api/forms');
    const caseSummary = formNamed(forms, CASE_REPORT);
    const foodSummary = formNamed(forms, FOOD_HISTORY);
    const caseDef = await getJson(request, `/api/forms/${caseSummary.viewId}`);
    const foodDef = await getJson(request, `/api/forms/${foodSummary.viewId}`);
    return { caseSummary, foodSummary, caseDef, foodDef, markerField: chooseMarkerField(caseDef) };
  });

  const caseId = caseSummary.viewId;
  const recordsPath = `/api/forms/${caseId}/records`;
  const markerLabel = labelOf(markerField);
  // The page table is the form name followed by the page id (CaseReport1 on the seeded database).
  const markerTable = `${caseSummary.name}${markerField.pageId}`;
  const marker = `e2e-${randomUUID()}`;
  const edited = `${marker}-edited`;
  let createdId = '';

  const editor = recordEditor(page);
  const position = recordPosition(page);
  const markerInput = controlOf(editor, markerField);

  /** Shows the record whose list or Find row is opened, once the session has read it. */
  async function openRow(openButton, globalRecordId) {
    const opened = waitForApi(page, 'GET', `${recordsPath}/${globalRecordId}`, undefined, WAIT);
    await openButton.click();
    expect((await opened()).status(), 'GET record').toBe(200);
    await waitForSessionIdle(page);
  }

  /** Applies a records-list search at once with Enter and returns the list response it produced. */
  async function searchGrid(text, matches) {
    const listed = waitForApi(page, 'GET', recordsPath, matches, WAIT);
    await searchRecords(page).fill(text);
    await searchRecords(page).press('Enter');
    const response = await listed();
    expect(response.status(), 'GET records').toBe(200);
    return response;
  }

  await p0Step('P0: served client and reserved paths (SC-1)', async () => {
    const listed = waitForApi(page, 'GET', '/api/forms', undefined, WAIT);
    await page.goto('/');
    const response = await listed();
    expect(response.status(), "the page's GET /api/forms").toBe(200);
    const names = (await response.json()).map((form) => form.name);
    expect(names).toEqual(expect.arrayContaining([CASE_REPORT, FOOD_HISTORY]));
    await expect(formButton(page, CASE_REPORT)).toBeVisible(WAIT);
    await expect(formButton(page, FOOD_HISTORY)).toBeVisible(WAIT);

    const client = await request.get('/');
    expect(client.status(), 'GET /').toBe(200);
    expect(await client.text(), 'GET / serves the built client').toContain(CLIENT_ROOT);

    const unmatched = await request.get('/api/nope');
    expect(unmatched.status(), 'GET /api/nope').toBe(404);
    expect(unmatched.headers()['content-type'] ?? '').toMatch(/^application\/problem\+json/);
    const unmatchedBody = await unmatched.text();
    expect(JSON.parse(unmatchedBody).code, 'GET /api/nope code').toBe('not_found');

    const openApi = await request.get('/openapi/v1.json');
    expect(openApi.status(), 'GET /openapi/v1.json').toBe(200);
    expect(openApi.headers()['content-type'] ?? '').toMatch(/^application\/json/);
    const openApiBody = await openApi.text();
    const document = JSON.parse(openApiBody);
    expect(typeof document.openapi, 'OpenAPI version member').toBe('string');
    expect(Object.hasOwn(document.paths ?? {}, '/api/forms'), 'OpenAPI paths hold /api/forms').toBe(true);

    const health = await request.get('/health');
    expect(health.status(), 'GET /health').toBe(200);
    expect(health.headers()['content-type'] ?? '').toMatch(/^application\/json/);
    const healthBody = await health.text();
    expect(JSON.parse(healthBody)).toEqual({ status: 'healthy' });

    for (const [path, body] of [['/api/nope', unmatchedBody], ['/openapi/v1.json', openApiBody], ['/health', healthBody]]) {
      expect(body, `${path} is not the client document`).not.toContain(CLIENT_ROOT);
    }
  });

  await p0Step('P0: open CaseReport', async () => {
    const { count } = await getJson(request, `${recordsPath}/count`);
    expect(count, 'active CaseReport records').toBeGreaterThan(1);
    const firstPath = `${recordsPath}/at/1`;
    const nextPath = `${recordsPath}/at/2`;
    const apiRequests = [];
    const recordApiRequest = (sent) => {
      const { pathname } = new URL(sent.url());
      if (pathname.startsWith('/api/')) {
        apiRequests.push({ method: sent.method(), pathname });
      }
    };
    const waitForFieldEventsIdle = () => expect(editor).toHaveAttribute('data-field-events', 'idle', WAIT);
    page.on('request', recordApiRequest);
    try {
      await formButton(page, CASE_REPORT).click();
      await expect(workspaceHeading(page, CASE_REPORT)).toBeVisible(WAIT);
      await expect(pageTabs(page)).toHaveText(caseDef.pages.map((p) => p.name), WAIT);
      await showPageOf(page, caseDef, markerField);
      await expect(markerInput).toBeVisible(WAIT);
      await expect(position).toHaveText(`[1] of ${count}`, WAIT);
      await waitForSessionIdle(page);
      await waitForFieldEventsIdle();

      const nextRecord = waitForApi(page, 'GET', nextPath, undefined, WAIT);
      await button(page, 'Next record').click();
      const response = await nextRecord();
      expect(response.status(), 'GET second CaseReport record').toBe(200);
      const { globalRecordId } = await response.json();
      await expect(position).toHaveText(`[2] of ${count}`, WAIT);
      await waitForSessionIdle(page);
      await waitForFieldEventsIdle();
      // The shown page's first single-line text field with a stored value, so the comparison is never '' to ''.
      const stored = probeRow(markerTable, globalRecordId, budget);
      const shownPage = pageOf(caseDef, markerField);
      const sample = shownPage.fields.find((field) =>
        field.fieldType === 'text' && !/[\r\n]/.test(labelOf(field)) && hasUniqueLabel(caseDef, field) &&
        typeof columnOf(stored, field.name) === 'string' && columnOf(stored, field.name) !== '');
      if (sample === undefined) {
        throw new SmokeFailure(`Record 2 of ${CASE_REPORT} stores no text value on page ${shownPage.name}`);
      }
      await expectInputValue(
        controlOf(editor, sample),
        columnOf(stored, sample.name),
        `record load displays the stored value of ${sample.name}`,
      );
      // Let browser request events reach the recorder after the synchronous probe.
      await waitForFieldEventsIdle();

      expect(apiRequests.every(({ method }) => method === 'GET'), 'loading records sends only GETs').toBe(true);
      const paths = apiRequests.map(({ pathname }) => pathname);
      expect(paths.some((path) => path.includes('/checkcode/')), 'loading records sends no check code').toBe(false);
      expect(paths, 'the browser requested both record loads').toEqual(expect.arrayContaining([firstPath, nextPath]));
    } finally {
      page.off('request', recordApiRequest);
    }
  });

  await p0Step('P0: open FoodHistory', async () => {
    if (foodDef.pages.length !== 2) {
      throw new SmokeFailure(`${FOOD_HISTORY} must have exactly two pages`);
    }
    const foodRecordsPath = `/api/forms/${foodSummary.viewId}/records`;
    const { count } = await getJson(request, `${foodRecordsPath}/count`);
    await button(page, 'Forms').click();
    const firstRecord = waitForApi(page, 'GET', `${foodRecordsPath}/at/1`, undefined, WAIT);
    await formButton(page, FOOD_HISTORY).click();
    expect((await firstRecord()).status(), 'GET first FoodHistory record').toBe(200);
    await expect(workspaceHeading(page, FOOD_HISTORY)).toBeVisible(WAIT);
    await expect(pageTabs(page)).toHaveCount(2, WAIT);
    await expect(pageTabs(page)).toHaveText(foodDef.pages.map((p) => p.name), WAIT);
    await expect(position).toHaveText(`[1] of ${count}`, WAIT);
    await waitForSessionIdle(page);

    const firstPage = foodDef.pages[0];
    await expect(pageTab(page, firstPage.name), 'the first FoodHistory tab is selected')
      .toHaveAttribute('aria-selected', 'true', WAIT);
    const firstField = chooseVisibleField(foodDef, firstPage);
    await expect(controlOf(editor, firstField), 'the first FoodHistory page shows a data control').toBeVisible(WAIT);

    const secondPage = foodDef.pages[1];
    const shownField = chooseVisibleField(foodDef, secondPage);
    const tab = pageTab(page, secondPage.name);
    await tab.click();
    await expect(tab).toHaveAttribute('aria-selected', 'true', WAIT);
    await expect(controlOf(editor, shownField)).toBeVisible(WAIT);
  });

  await p0Step('P0: create a CaseReport record', async () => {
    await button(page, 'Forms').click();
    await formButton(page, CASE_REPORT).click();
    await expect(position).toHaveText(/^\[\d+\] of \d+$/, WAIT);
    await waitForSessionIdle(page);
    await button(page, 'New').click();
    await expect(position).toHaveText(/^New of \d+$/, WAIT);

    await showPageOf(page, caseDef, markerField);
    await markerInput.fill(marker);
    const created = waitForApi(page, 'POST', recordsPath, undefined, WAIT);
    await button(page, 'Save').click();
    const response = await created();
    expect(response.status(), 'POST record').toBe(201);
    createdId = (await response.json()).globalRecordId;
    expect(
      typeof createdId === 'string' && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(createdId),
      'the saved ID is a GUID',
    ).toBe(true);
    await waitForSessionIdle(page);

    const base = probeRow(caseSummary.name, createdId, budget);
    expect(columnOf(base, 'RecStatus') === 1, 'RecStatus of the new base row is 1').toBe(true);
    expect(columnOf(base, 'FKEY') === null, 'FKEY of the new base row is null').toBe(true);
    const storedMarker = columnOf(probeRow(markerTable, createdId, budget), markerField.name);
    expect(storedMarker === marker, 'the page row holds the saved marker').toBe(true);
  });

  await p0Step('P0: find it in the record grid', async () => {
    await button(page, 'Records').click();
    await searchGrid(marker, (response) => queryOf(response).get('q') === marker);
    const rows = gridRows(page);
    await expect(rows).toHaveCount(1, WAIT);
    await expectRowMarker(rows.first(), marker);
    await openRow(button(rows.first(), 'Open'), createdId);
    await showPageOf(page, caseDef, markerField);
    await expectInputValue(markerInput, marker, 'the opened record displays the saved marker');
  });

  await p0Step('P0: edit and save', async () => {
    await markerInput.fill(edited);
    const updated = waitForApi(page, 'PUT', `${recordsPath}/${createdId}`, undefined, WAIT);
    await button(page, 'Save').click();
    expect((await updated()).status(), 'PUT record').toBe(200);
    await waitForSessionIdle(page);
    const storedMarker = columnOf(probeRow(markerTable, createdId, budget), markerField.name);
    expect(storedMarker === edited, 'the page row holds the edited marker').toBe(true);
  });

  await p0Step('P0: Find record', async () => {
    await button(page, 'Find').click();
    const dialog = page.getByRole('dialog', { name: 'Find record' });
    await expect(dialog).toBeVisible(WAIT);

    const picker = dialog.getByLabel('Field', { exact: true });
    const choices = await picker.evaluate((select) =>
      Array.from(select.options, (option) => ({ value: option.value, text: option.text })));
    const choice = choices.find((option) => option.value === markerField.name || option.text.trim() === markerLabel);
    if (choice === undefined) {
      throw new SmokeFailure(`Find does not offer ${markerField.name}`);
    }
    await picker.selectOption(choice.value);
    await button(dialog, 'Add criterion').click();
    await dialog.getByLabel(markerLabel, { exact: true }).fill(edited);

    const searched = waitForApi(page, 'POST', `${recordsPath}/search`, undefined, WAIT);
    await button(dialog, 'Search').click();
    expect((await searched()).status(), 'POST search').toBe(200);
    const results = button(dialog, 'Open');
    await expect(results).toHaveCount(1, WAIT);
    await openRow(results, createdId);
    await expect(dialog).toBeHidden(WAIT);
    await showPageOf(page, caseDef, markerField);
    await expectInputValue(markerInput, edited, 'the Find result displays the edited marker');
  });

  await p0Step('P0: delete after confirmation', async () => {
    const deletePath = `${recordsPath}/${createdId}`;
    const deleteButton = button(editor, 'Delete');
    const confirmation = page.getByRole('dialog', { name: 'Delete record' });
    const deleteRequests = [];
    const recordDelete = (sent) => {
      if (sent.method() === 'DELETE') {
        deleteRequests.push(new URL(sent.url()).pathname);
      }
    };
    page.on('request', recordDelete);
    try {
      await deleteButton.click();
      await expect(confirmation).toBeVisible(WAIT);
      await button(confirmation, 'Cancel').click();
      await expect(confirmation).toBeHidden(WAIT);
      await waitForSessionIdle(page);
      const active = probeRow(caseSummary.name, createdId, budget);
      expect(columnOf(active, 'RecStatus') === 1, 'RecStatus after Cancel is 1').toBe(true);
      // Let browser request events reach the recorder after the synchronous probe.
      await expect(deleteButton).toBeEnabled(WAIT);
      expect(deleteRequests, 'opening and cancelling the dialog send no DELETE').toHaveLength(0);

      await deleteButton.click();
      await expect(confirmation).toBeVisible(WAIT);
      expect(deleteRequests, 'reopening the dialog sends no DELETE before confirmation').toHaveLength(0);
      const deleted = waitForApi(page, 'DELETE', deletePath, undefined, WAIT);
      await button(confirmation, 'Delete').click();
      expect((await deleted()).status(), 'DELETE record').toBe(204);
      await expect(confirmation).toBeHidden(WAIT);
      await waitForSessionIdle(page);
      const base = probeRow(caseSummary.name, createdId, budget);
      expect(columnOf(base, 'RecStatus') === 0, 'RecStatus after DELETE is 0').toBe(true);
      expect(deleteRequests, 'confirmation sends one DELETE for the created record').toEqual([deletePath]);

      await button(page, 'Records').click();
      const hidden = await searchGrid(marker, (response) => queryOf(response).get('q') === marker);
      expect((await hidden.json()).total, 'active records holding the marker').toBe(0);
      const rows = gridRows(page);
      await expect(rows).toHaveCount(0, WAIT);

      const shown = waitForApi(
        page,
        'GET',
        recordsPath,
        (response) => queryOf(response).get('q') === marker && queryOf(response).get('includeDeleted') === 'true',
        WAIT,
      );
      await showDeletedRecords(page).check();
      const shownResponse = await shown();
      expect(shownResponse.status(), 'GET records with deleted records').toBe(200);
      expect((await shownResponse.json()).total, 'records holding the marker, deleted included').toBe(1);
      await expect(rows).toHaveCount(1, WAIT);
      await expectRowMarker(rows.first(), edited);
      await expect(rows.first().getByText('Deleted', { exact: true })).toBeVisible(WAIT);

      await openRow(button(rows.first(), 'Open'), createdId);
      await expect(editor.getByText('Deleted', { exact: true })).toBeVisible(WAIT);
      await expect(button(editor, 'Save')).toBeDisabled(WAIT);
      await expect(deleteButton).toBeDisabled(WAIT);
      expect(deleteRequests, 'no extra DELETE is sent while viewing the deleted record').toEqual([deletePath]);
    } finally {
      page.off('request', recordDelete);
    }
  });

  await p0Step('P0: step next and previous', async () => {
    const { count } = await getJson(request, `${recordsPath}/count`);
    expect(count, 'active CaseReport records').toBeGreaterThan(1);

    await button(page, 'Records').click();
    await showDeletedRecords(page).setChecked(false);
    await searchGrid('', (response) =>
      queryOf(response).get('includeDeleted') !== 'true' && (queryOf(response).get('q') ?? '') === '');
    await button(gridRows(page).first(), 'Open').click();
    // The first active record by UniqueKey; the deleted record shown before it had no active ordinal.
    await expect(position).toHaveText(`[1] of ${count}`, WAIT);
    await waitForSessionIdle(page);

    await goToInput(page).fill('1');
    await button(page, 'Go').click();
    await expect(position).toHaveText(`[1] of ${count}`, WAIT);
    await waitForSessionIdle(page);
    await button(page, 'Next record').click();
    await expect(position).toHaveText(`[2] of ${count}`, WAIT);
    await waitForSessionIdle(page);
    await button(page, 'Previous record').click();
    await expect(position).toHaveText(`[1] of ${count}`, WAIT);
  });

  testInfo.annotations.push({ type: 'P0', description: 'SC-2 P0 steps: passed' });
  console.log('P0 SC-2: passed');

  // The P1 steps get their own budget and never use the P0 steps' time.
  test.setTimeout(testInfo.timeout + 75_000);
  const results = [];
  await runP1Step(page, testInfo, results, 'SC-10: field event effect', (openPage) => fieldEventEffect(openPage, caseDef));
  await runP1Step(page, testInfo, results, 'SC-12c: 360 px layout', (openPage) => narrowLayout(openPage, caseDef));
});
