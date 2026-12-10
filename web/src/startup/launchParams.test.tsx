import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { StrictMode } from 'react';
import { App } from '../App';
import { configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type { CountResponse, FormDefinitionWithPermissions, FormSummary, RecordDto } from '../api/contract';
import { FormsList } from '../screens/FormsList';
import { FormWorkspace } from '../screens/FormWorkspace';
import { findLaunchForm, readLaunchParams } from './launchParams';
import type { LaunchParams } from './launchParams';

// The legacy Enter command line (Epi.Windows.Enter/EntryPoint.cs) as URL query parameters: `view` names the form,
// `record` is its 1-based position, and `project` and `title` are ignored. The App tests drive the real screens over
// the shared API client; nothing leaves the process, because every request goes to the stub transport below.

// Node's Request, which openapi-fetch builds every call on, rejects relative URLs, so the client uses an absolute base.
const BASE = 'http://api.test';
const RECORD_COUNT = 5;
const FORMS_UNAVAILABLE = 'The database is unavailable.';

/* ---------------------------------------------------------------------------------------------- Fixtures */

const caseReportSummary: FormSummary = { viewId: 1, name: 'CaseReport', pageCount: 1 };
const foodHistorySummary: FormSummary = { viewId: 2, name: 'FoodHistory', pageCount: 2 };
const forms: FormSummary[] = [caseReportSummary, foodHistorySummary];

// GET /api/forms/{viewId} answers with the permission-aware definition; both writes are allowed here.
const caseReport: FormDefinitionWithPermissions = {
  viewId: 1,
  name: 'CaseReport',
  pages: [
    {
      pageId: 1,
      name: 'Case Report',
      position: 1,
      fields: [
        {
          name: 'LastName',
          fieldType: 'text',
          prompt: 'Last Name',
          tabIndex: 1,
          pageId: 1,
          unsupported: false,
          unsupportedType: null,
          validation: { required: false, readOnly: false, maxLength: null, lower: null, upper: null, pattern: null },
          options: null,
        },
      ],
    },
  ],
  gridColumns: ['LastName'],
  unsupportedCheckCode: [],
  canInsert: true,
  canUpdate: true,
};

function recordAt(position: number): RecordDto {
  return {
    globalRecordId: `rec-${position}`,
    uniqueKey: position * 10,
    recStatus: position === deletedPosition ? 0 : 1,
    position,
    count: recordCount,
    values: { LastName: `Name ${position}` },
  };
}

/* ------------------------------------------------------------------------------------------ Stub transport */

/** The current record count reported by the stub. */
let recordCount = RECORD_COUNT;
/** The position marked as deleted, or null when none is deleted. */
let deletedPosition: number | null = null;
/** Whether the next forms list request returns a 503. */
let failNextFormsRequest = false;
/** The path of the next GET to fail at the transport layer, or null. */
let failNextLoad: string | null = null;
/** Whether the records list returns rows instead of a 404. */
let serveRecordList = false;
/** Every request the client sent, as "<METHOD> <pathname><search>". */
let requests: string[] = [];

const AT_PATH = /^\/api\/forms\/1\/records\/at\/([0-9]+)$/;
const RECORD_PATH = /^\/api\/forms\/1\/records\/rec-([0-9]+)$/;
const FORM_REQUEST = /^[A-Z]+ \/api\/forms\//;

function json(status: number, body: unknown, contentType = 'application/json'): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': contentType } });
}

function notFound(): Response {
  return json(
    404,
    {
      type: 'about:blank',
      title: 'Not Found',
      status: 404,
      detail: 'No resource matches the request path.',
      code: 'not_found',
    },
    'application/problem+json',
  );
}

function route(method: string, path: string): Response {
  if (method === 'POST' && path === '/api/forms/1/records/search') {
    return json(200, { items: [recordAt(2)], total: 1, truncated: false });
  }
  const byId = RECORD_PATH.exec(path);
  if (method === 'DELETE' && byId !== null) {
    deletedPosition = Number(byId[1]);
    return new Response(null, { status: 204 });
  }
  if (method !== 'GET') {
    return notFound();
  }
  if (path === '/api/forms') {
    if (failNextFormsRequest) {
      failNextFormsRequest = false;
      return json(
        503,
        {
          type: 'about:blank',
          title: 'Service Unavailable',
          status: 503,
          detail: FORMS_UNAVAILABLE,
          code: 'database_unavailable',
        },
        'application/problem+json',
      );
    }
    return json(200, forms);
  }
  if (path === '/api/forms/1') {
    return json(200, caseReport);
  }
  if (path === '/api/forms/1/records/count') {
    const count: CountResponse = { count: recordCount };
    return json(200, count);
  }
  if (path === '/api/forms/1/records' && serveRecordList) {
    const items = Array.from({ length: recordCount }, (_, index) => recordAt(index + 1));
    return json(200, { items, total: items.length, page: 1, pageSize: 50 });
  }
  const record = AT_PATH.exec(path) ?? byId;
  if (record !== null) {
    const position = Number(record[1]);
    if (position >= 1 && position <= recordCount) {
      return json(200, recordAt(position));
    }
  }
  return notFound();
}

// The client hands its transport one Request (FetchLike), so method and URL are read from it.
function stubFetch(overrideGet?: (url: URL) => Response | Promise<Response> | undefined): FetchLike {
  return (request) => {
    const url = new URL(request.url);
    requests.push(`${request.method} ${url.pathname}${url.search}`);
    if (request.method === 'GET' && url.pathname === failNextLoad) {
      failNextLoad = null;
      return Promise.reject(new TypeError('Network unavailable'));
    }
    if (request.method === 'POST' && url.pathname === '/api/forms/1/records') {
      return Promise.reject(new TypeError('Create response lost'));
    }
    const response = request.method === 'GET' ? overrideGet?.(url) : undefined;
    return Promise.resolve(response ?? route(request.method, url.pathname));
  };
}

/** The logged requests without their query strings, as "<METHOD> <pathname>". */
function requestedPaths(): string[] {
  return requests.map((line) => line.replace(/\?.*$/, ''));
}

/** The logged requests below /api/forms/: a form definition, a count or a record. */
function formRequests(): string[] {
  return requests.filter((line) => FORM_REQUEST.test(line));
}

/* ----------------------------------------------------------------------------------------- Screen reads */

/** Waits for the open CaseReport workspace to show `expected` in its record-position display. */
async function expectCaseReportAt(expected: string): Promise<void> {
  await screen.findByRole('heading', { level: 1, name: 'CaseReport' });
  const output = await screen.findByLabelText('Record position');
  await waitFor(() => {
    expect(output.textContent?.trim()).toBe(expected);
  });
}

/** The current text of the shown record's LastName input. */
function shownLastName(): string {
  const input = screen.getByLabelText('Last Name');
  if (!(input instanceof HTMLInputElement)) {
    throw new Error('The Last Name field is not an input element.');
  }
  return input.value;
}

/** Waits for the forms list, both forms included, with no workspace open. */
async function expectFormsList(): Promise<void> {
  await screen.findByRole('heading', { level: 1, name: 'Forms' });
  await screen.findByRole('button', { name: 'CaseReport' });
  await screen.findByRole('button', { name: 'FoodHistory' });
  expect(screen.queryByLabelText('Record position')).toBeNull();
}

beforeEach(() => {
  recordCount = RECORD_COUNT;
  deletedPosition = null;
  failNextLoad = null;
  serveRecordList = false;
  requests = [];
  failNextFormsRequest = false;
  configureApi({ baseUrl: BASE, fetch: stubFetch() });
});

afterEach(() => {
  cleanup();
  resetApi();
});

/* ---------------------------------------------------------------------------------------------- App start */

describe('App launch parameters', () => {
  it('loading /?view=CaseReport&record=2 shows record 2 of CaseReport', async () => {
    render(<App search="?view=CaseReport&record=2" />);

    await expectCaseReportAt('[2] of 5');
    await waitFor(() => {
      expect(shownLastName()).toBe('Name 2');
    });
    // The record is loaded directly, not reached by navigating from the first one.
    expect(requestedPaths()).toContain('GET /api/forms/1/records/at/2');
    expect(requestedPaths()).not.toContain('GET /api/forms/1/records/at/1');
  });

  it.each([
    { startup: 'healthy startup', failFirst: false, attempts: 1 },
    { startup: 'startup with a 503 then Retry', failFirst: true, attempts: 2 },
  ])('opens the requested record with one forms GET per attempt: $startup', async ({ failFirst, attempts }) => {
    failNextFormsRequest = failFirst;
    render(<App search="?view=CaseReport&record=2" />);

    if (failFirst) {
      const banner = await screen.findByRole('alert');
      expect(banner.textContent).toContain(FORMS_UNAVAILABLE);
      expect(requestedPaths()).toEqual(['GET /api/forms']);
      const retry = screen.getByRole('button', { name: 'Retry' });
      retry.focus();
      fireEvent.click(retry);
    }

    await expectCaseReportAt('[2] of 5');
    expect(shownLastName()).toBe('Name 2');
    expect(document.activeElement).toBe(screen.getByRole('heading', { name: 'CaseReport' }));
    const paths = requestedPaths();
    expect(paths.filter((path) => path === 'GET /api/forms')).toHaveLength(attempts);
    expect(paths).toContain('GET /api/forms/1/records/at/2');
    expect(paths).not.toContain('GET /api/forms/1/records/at/1');
  });

  it.each([false, true])('places focus when opening from the forms list (focus moved elsewhere: %s)', async (focusElsewhere) => {
    render(
      <>
        <button type="button">Outside workspace</button>
        <App search="" />
      </>,
    );

    const open = await screen.findByRole('button', { name: 'CaseReport' });
    expect(screen.getByRole('status').textContent).toBe('');
    open.focus();
    fireEvent.click(open);
    const loadingHeading = screen.getByRole('heading', { name: 'CaseReport' });
    expect(document.activeElement).toBe(loadingHeading);

    const otherControl = screen.getByRole('button', { name: 'Outside workspace' });
    if (focusElsewhere) {
      otherControl.focus();
    }

    await expectCaseReportAt('[1] of 5');
    const heading = screen.getByRole('heading', { name: 'CaseReport' });
    expect(heading).not.toBe(loadingHeading);
    expect(document.activeElement).toBe(focusElsewhere ? otherControl : heading);
  });

  it('matches the view name ignoring case', async () => {
    render(<App search="?view=casereport&record=2" />);

    await expectCaseReportAt('[2] of 5');
    expect(requestedPaths()).toContain('GET /api/forms/1/records/at/2');
  });

  it('opens the first record when record is absent or not a positive integer', async () => {
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    cleanup();

    render(<App search="?view=CaseReport&record=abc" />);
    await expectCaseReportAt('[1] of 5');
    await waitFor(() => {
      expect(shownLastName()).toBe('Name 1');
    });
  });

  it('an unknown view shows the forms list', async () => {
    render(<App search="?view=NoSuchForm&record=2" />);

    await expectFormsList();
    // No form definition, count or record was requested.
    expect(formRequests()).toEqual([]);
  });

  it('project and title alone change nothing', async () => {
    const title = document.title;
    render(<App search="?project=C%3A%5CEpi%5CSample.prj&title=Field%20Office" />);

    await expectFormsList();
    expect(formRequests()).toEqual([]);
    // Legacy set the window caption from `title`; the web client drops it.
    expect(document.title).toBe(title);
  });

  it('project and title are ignored beside view and record', async () => {
    render(<App search="?project=Sample.prj&view=CaseReport&title=Office&record=2" />);

    await expectCaseReportAt('[2] of 5');
    expect(requestedPaths()).toContain('GET /api/forms/1/records/at/2');
  });

  it('lets a form opened from the list win over the launch parameters', async () => {
    render(<App search="?view=CaseReport&record=2" />);
    await expectCaseReportAt('[2] of 5');

    fireEvent.click(screen.getByRole('button', { name: 'Forms' }));
    await expectFormsList();
    // The list read again on return does not reopen the launch form.
    expect(requestedPaths().filter((path) => path === 'GET /api/forms')).toHaveLength(2);
    expect(screen.queryByLabelText('Record position')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'CaseReport' }));
    await expectCaseReportAt('[1] of 5');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

describe('App workspace', () => {
  it.each<[string, number]>([
    ['10', 10],
    ['20', 12],
  ])('loads Go to entry %s at position %i using the fresh count', async (entry, position) => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    recordCount = 12;
    const before = requestedPaths().length;
    fireEvent.change(screen.getByLabelText('Go to record'), { target: { value: entry } });
    fireEvent.click(screen.getByRole('button', { name: 'Go' }));

    await expectCaseReportAt(`[${position}] of 12`);
    expect(shownLastName()).toBe(`Name ${position}`);
    expect(requestedPaths().slice(before)).toEqual([
      'GET /api/forms/1/records/count',
      `GET /api/forms/1/records/at/${position}`,
    ]);
  });

  it('retries a failed Go to count without losing the entered position', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    recordCount = 12;
    failNextLoad = '/api/forms/1/records/count';
    const before = requestedPaths().length;
    const goTo = screen.getByLabelText('Go to record');
    fireEvent.change(goTo, { target: { value: '10' } });
    fireEvent.keyDown(goTo, { key: 'Enter' });

    const banner = await screen.findByRole('alert');
    expect(banner.textContent).toContain('The server could not be reached.');
    expect(shownLastName()).toBe('Name 1');
    expect(requestedPaths().slice(before)).toEqual(['GET /api/forms/1/records/count']);
    fireEvent.click(within(banner).getByRole('button', { name: 'Retry' }));

    await waitFor(() => {
      expect(requestedPaths().slice(before)).toEqual([
        'GET /api/forms/1/records/count',
        'GET /api/forms/1/records/count',
        'GET /api/forms/1/records/at/10',
      ]);
    });
    await expectCaseReportAt('[10] of 12');
    expect(shownLastName()).toBe('Name 10');
  });

  it('shows the current range and sends nothing for a non-integer Go to entry', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    const before = requests.length;
    fireEvent.change(screen.getByLabelText('Go to record'), { target: { value: '2.5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Go' }));

    expect(screen.getByRole('alert').textContent).toBe('Enter a position from 1 to 5.');
    expect(requests).toHaveLength(before);
  });

  it.each(['Next record', 'Forms', 'New'])('keeps the draft until discarding from %s', async (action) => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Draft name' } });
    const trigger = screen.getByRole('button', { name: action });
    const before = requests.length;

    trigger.focus();
    fireEvent.click(trigger);
    const dialog = screen.getByRole('dialog', { name: 'Discard unsaved changes?' });
    const cancel = within(dialog).getByRole('button', { name: 'Keep editing' });
    expect(document.activeElement).toBe(cancel);
    expect(requests).toHaveLength(before);
    fireEvent.click(cancel);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(shownLastName()).toBe('Draft name');
    await expectCaseReportAt('[1] of 5');
    expect(requests).toHaveLength(before);

    fireEvent.click(trigger);
    expect(requests).toHaveLength(before);
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    switch (action) {
      case 'Next record':
        await expectCaseReportAt('[2] of 5');
        expect(shownLastName()).toBe('Name 2');
        break;
      case 'Forms':
        await expectFormsList();
        break;
      case 'New':
        await expectCaseReportAt('New of 5');
        expect(shownLastName()).toBe('');
        break;
    }
    expect(requests.slice(before).every((request) => request.startsWith('GET '))).toBe(true);
  });

  it('keeps Find results available when discarding is canceled', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Draft name' } });
    fireEvent.click(screen.getByRole('button', { name: 'Find' }));
    const find = screen.getByRole('dialog', { name: 'Find record' });
    fireEvent.click(within(find).getByRole('button', { name: 'Add criterion' }));
    fireEvent.change(within(find).getByRole('textbox', { name: 'Last Name' }), { target: { value: 'Name 2' } });
    fireEvent.click(within(find).getByRole('button', { name: 'Search' }));
    const open = await within(find).findByRole('button', { name: 'Open' });
    const before = requestedPaths().length;

    open.focus();
    fireEvent.click(open);
    const discard = screen.getByRole('dialog', { name: 'Discard unsaved changes?' });
    expect(find.isConnected).toBe(true);
    fireEvent.click(within(discard).getByRole('button', { name: 'Keep editing' }));
    expect(within(find).getByRole('button', { name: 'Open' })).toBe(open);
    expect(requests).toHaveLength(before);

    fireEvent.click(open);
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    await expectCaseReportAt('[2] of 5');
    expect(shownLastName()).toBe('Name 2');
    expect(find.isConnected).toBe(false);
    expect(requestedPaths().slice(before)).toEqual(['GET /api/forms/1/records/rec-2']);
  });

  it('does not retry a position load over edits without confirmation', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    failNextLoad = '/api/forms/1/records/at/2';
    fireEvent.click(screen.getByRole('button', { name: 'Next record' }));
    const retry = await screen.findByRole('button', { name: 'Retry' });
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Draft after failure' } });
    const before = requestedPaths().length;

    retry.focus();
    fireEvent.click(retry);
    fireEvent.click(screen.getByRole('button', { name: 'Keep editing' }));
    expect(shownLastName()).toBe('Draft after failure');
    expect(requests).toHaveLength(before);

    fireEvent.click(retry);
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    await expectCaseReportAt('[2] of 5');
    expect(shownLastName()).toBe('Name 2');
    expect(requestedPaths().slice(before)).toEqual(['GET /api/forms/1/records/count', 'GET /api/forms/1/records/at/2']);
    expect(retry.isConnected).toBe(false);
    expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
  });

  it('warns before leaving an uncertain create and never posts again on discard', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Uncertain draft' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    const saveOutcome = await screen.findByRole('alert', { name: 'Save outcome' });
    fireEvent.click(within(saveOutcome).getByRole('button', { name: 'Check again' }));
    await within(saveOutcome).findByText('No new record has been found yet.');
    expect(shownLastName()).toBe('Uncertain draft');
    recordCount = 6;
    fireEvent.click(within(saveOutcome).getByRole('button', { name: 'Check again' }));
    const open = await within(saveOutcome).findByRole('button', { name: 'Open record 6' });
    const before = requests.length;

    open.focus();
    fireEvent.click(open);
    const discard = screen.getByRole('dialog', { name: 'Discard unsaved changes?' });
    expect(discard.textContent).toContain('The save may have completed. The values on screen will be lost');
    fireEvent.click(within(discard).getByRole('button', { name: 'Keep editing' }));
    expect(shownLastName()).toBe('Uncertain draft');
    expect(requests).toHaveLength(before);

    fireEvent.click(open);
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    await expectCaseReportAt('[6] of 6');
    expect(shownLastName()).toBe('Name 6');
    expect(requestedPaths().filter((request) => request.startsWith('POST '))).toEqual(['POST /api/forms/1/records']);
    expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
  });

  it.each([false, true])('focuses the heading after opening a grid row (dirty draft: %s)', async (dirty) => {
    serveRecordList = true;
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    if (dirty) {
      fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Draft name' } });
    }
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    const row = await screen.findByRole('row', { name: 'Name 2 Open' });
    const open = within(row).getByRole('button', { name: 'Open' });
    open.focus();
    fireEvent.click(open);
    if (dirty) {
      fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    }

    await expectCaseReportAt('[2] of 5');
    expect(open.isConnected).toBe(false);
    expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
  });

  it('focuses the heading after the definition Retry button disappears', async () => {
    failNextLoad = '/api/forms/1';
    render(<App search="?view=CaseReport" />);

    const retry = await screen.findByRole('button', { name: 'Retry' });
    retry.focus();
    fireEvent.click(retry);
    await expectCaseReportAt('[1] of 5');
    expect(retry.isConnected).toBe(false);
    expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
  });

  it('focuses the heading after Delete when the opener stays disabled', async () => {
    serveRecordList = true;
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show deleted records' }));
    const row = await screen.findByRole('row', { name: 'Name 1 Open' });
    fireEvent.click(within(row).getByRole('button', { name: 'Open' }));
    const remove = screen.getByRole('button', { name: 'Delete' });
    await waitFor(() => expect(remove.hasAttribute('disabled')).toBe(false));
    remove.focus();
    fireEvent.click(remove);
    const dialog = screen.getByRole('dialog', { name: 'Delete record' });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));

    await screen.findByText('Deleted', { exact: true });
    expect(remove.hasAttribute('disabled')).toBe(true);
    expect(requestedPaths()).toContain('DELETE /api/forms/1/records/rec-1');
    expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
  });

  it('leaves focus on another control if the user moves it during navigation', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    const next = screen.getByRole('button', { name: 'Next record' });
    next.focus();
    fireEvent.click(next);
    const find = screen.getByRole('button', { name: 'Find' });
    find.focus();

    await expectCaseReportAt('[2] of 5');
    expect(document.activeElement).toBe(find);
  });
});

describe('App workspace: Records toggle', () => {
  it('returns from a failed grid to the same record and its unsaved draft', async () => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Edited Last Name' } });
    const records = screen.getByRole('button', { name: 'Records' });
    expect(records.getAttribute('aria-pressed')).toBe('false');
    const requestCount = requests.length;

    fireEvent.click(records);
    expect(records.getAttribute('aria-pressed')).toBe('true');
    expect((await screen.findByRole('alert')).textContent).toBe('No resource matches the request path.');
    expect(screen.queryByLabelText('Last Name')).toBeNull();

    fireEvent.click(records);
    expect(records.getAttribute('aria-pressed')).toBe('false');
    expect(shownLastName()).toBe('Edited Last Name');
    await expectCaseReportAt('[1] of 5');
    expect(screen.getByRole('button', { name: 'New' }).hasAttribute('disabled')).toBe(false);
    expect(requestedPaths().slice(requestCount)).toEqual(['GET /api/forms/1/records']);
  });
});

/* ----------------------------------------------------------------------------------- Workspace navigation */

describe('FormWorkspace navigation', () => {
  it('uses the fresh selected-set count for Go to while the deleted-toggle count is pending', async () => {
    const position = RECORD_COUNT + 1;
    const recordsPath = '/api/forms/1/records';
    const inclusiveCountRequest = `GET ${recordsPath}/count?includeDeleted=true`;
    const active = Array.from({ length: RECORD_COUNT }, (_, index) => recordAt(index + 1));
    const deleted: RecordDto = { ...recordAt(position), recStatus: 0, count: position };
    let releaseCount!: () => void;
    const countPending = new Promise<void>((resolve) => {
      releaseCount = resolve;
    });
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => {
        const includeDeleted = url.searchParams.get('includeDeleted') === 'true';
        if (url.pathname === recordsPath) {
          const rows = includeDeleted ? [...active, deleted] : active;
          const items = rows.map(({ globalRecordId, uniqueKey, recStatus, values }) => ({
            globalRecordId, uniqueKey, recStatus, values,
          }));
          return json(200, { items, total: items.length, page: 1, pageSize: 50 });
        }
        if (includeDeleted && url.pathname === `${recordsPath}/count`) {
          return countPending.then(() => json(200, { count: position }));
        }
        if (includeDeleted && url.pathname === `${recordsPath}/at/${position}`) {
          return json(200, deleted);
        }
        return undefined;
      }),
    });

    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show deleted records' }));
    await screen.findByText('Page 1 of 1, 6 records');
    expect(requests).toContain(inclusiveCountRequest);
    expect(screen.getByLabelText('Record position').textContent).toMatch(/ of 5$/);

    fireEvent.change(screen.getByLabelText('Go to record'), { target: { value: String(position) } });
    const goToStart = requests.length;
    fireEvent.click(screen.getByRole('button', { name: 'Go' }));
    await waitFor(() => {
      expect(requests.slice(goToStart)).toEqual([inclusiveCountRequest]);
    });
    releaseCount();

    await waitFor(() => {
      expect(requests.slice(goToStart)).toEqual([
        inclusiveCountRequest,
        `GET ${recordsPath}/at/${position}?includeDeleted=true`,
      ]);
    });
    await expectCaseReportAt('[6] of 6');
    expect(shownLastName()).toBe('Name 6');
  });
});

describe('FormWorkspace Notice dismissal', () => {
  it.each([
    { status: 500, code: 'internal_error', detail: 'The record could not be loaded.', message: 'The record could not be loaded.' },
    { status: 404, code: 'record_not_found', detail: 'Record not found.', message: 'This record no longer exists' },
  ])('returns focus to the heading when dismissing the $code notice', async ({ status, code, detail, message }) => {
    serveRecordList = true;
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => url.pathname === '/api/forms/1/records/rec-2'
        ? json(status, { code, detail }, 'application/problem+json')
        : undefined),
    });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    const row = await screen.findByRole('row', { name: 'Name 2 Open' });
    fireEvent.click(within(row).getByRole('button', { name: 'Open' }));

    await screen.findByText(message);
    const dismiss = screen.getByRole('button', { name: 'Dismiss' });
    const heading = screen.getByRole('heading', { level: 1, name: 'CaseReport' });
    dismiss.focus();
    fireEvent.click(dismiss);
    expect(document.activeElement).toBe(heading);
    expect(screen.queryByText(message)).toBeNull();
  });
});

/* --------------------------------------------------------------------------------- Forms list retry */

describe('FormsList Retry', () => {
  it.each([
    { outcome: 'recovery', status: 200, focus: 'body' },
    { outcome: 'recovery while focus is elsewhere', status: 200, focus: 'outside' },
    { outcome: 'another connection failure', status: 503, focus: 'body' },
  ])('manages focus and announcements after $outcome', async ({ status, focus }) => {
    let releaseRetry!: () => void;
    const retryPending = new Promise<void>((resolve) => { releaseRetry = resolve; });
    const retryDetail = 'The database is still unavailable.';
    failNextFormsRequest = true;
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => {
        if (url.pathname !== '/api/forms' || requests.length === 1) {
          return undefined;
        }
        return retryPending.then(() => status === 200 ? json(200, forms) : json(503, {
          code: 'database_unavailable', detail: retryDetail,
        }, 'application/problem+json'));
      }),
    });
    render(
      <>
        <button type="button">Outside forms list</button>
        <FormsList onOpen={vi.fn()} />
      </>,
    );

    await screen.findByText(FORMS_UNAVAILABLE);
    const liveStatus = screen.getByRole('status');
    expect(liveStatus.textContent).toBe('');
    const retry = screen.getByRole<HTMLButtonElement>('button', { name: 'Retry' });
    retry.focus();
    fireEvent.click(retry);
    expect(retry.disabled).toBe(true);
    expect(liveStatus.textContent).toBe('');
    const other = screen.getByRole('button', { name: 'Outside forms list' });
    other.focus();
    if (focus === 'body') {
      // Unlike Chrome, jsdom keeps focus on a newly disabled button.
      other.blur();
      expect(document.activeElement).toBe(document.body);
    }
    await act(async () => { releaseRetry(); });

    if (status === 200) {
      await expectFormsList();
      expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
      const heading = screen.getByRole('heading', { level: 1, name: 'Forms' });
      expect(document.activeElement).toBe(focus === 'outside' ? other : heading);
      expect(liveStatus.textContent).toBe('Connection restored. Forms loaded.');
    } else {
      expect(screen.getByRole('alert').textContent).toContain(retryDetail);
      expect(retry.disabled).toBe(false);
      expect(document.activeElement).toBe(retry);
      expect(liveStatus.textContent).toBe('');
    }
    expect(screen.getByRole('status')).toBe(liveStatus);
    expect(requests).toEqual(['GET /api/forms', 'GET /api/forms']);
  });
});

/* --------------------------------------------------------------------------------- Read cancellation */

const formsList = <FormsList onOpen={vi.fn()} />;
const caseReportWorkspace = <FormWorkspace form={caseReportSummary} onClose={vi.fn()} />;
const expectWorkspace = () => expectCaseReportAt('[1] of 5');

const retryableScreens = [
  { name: 'FormsList', element: formsList, path: '/api/forms', ready: expectFormsList },
  { name: 'FormWorkspace', element: caseReportWorkspace, path: '/api/forms/1', ready: expectWorkspace },
];

function pendingUntilAborted({ signal }: Request): Promise<Response> {
  return new Promise((_, reject) => {
    signal.throwIfAborted();
    signal.addEventListener('abort', () => reject(signal.reason), { once: true });
  });
}

describe('screen read cancellation', () => {
  it.each([
    ...retryableScreens.map((entry) => ({ ...entry, readsPerMount: 1 })),
    {
      name: 'App launch',
      element: <App search="?view=CaseReport&record=2" />,
      path: '/api/forms',
      readsPerMount: 1, // The launch uses the forms list's own read.
      ready: () => expectCaseReportAt('[2] of 5'),
    },
  ])('$name aborts reads on StrictMode replay and unmount without reporting a failure', async ({ element, path, readsPerMount, ready }) => {
    const transport = vi.fn<FetchLike>(pendingUntilAborted);
    configureApi({ baseUrl: BASE, fetch: transport });
    await act(async () => { render(<StrictMode>{element}</StrictMode>); });

    const sent = transport.mock.calls.map(([request]) => request);
    expect(sent.map((request) => new URL(request.url).pathname)).toEqual(Array.from({ length: 2 * readsPerMount }, () => path));
    expect(sent.slice(0, readsPerMount).every((request) => request.signal.aborted)).toBe(true);
    expect(sent.slice(readsPerMount).every((request) => !request.signal.aborted)).toBe(true);
    expect(screen.queryByRole('alert')).toBeNull();

    await act(async () => { cleanup(); });
    expect(sent.every((request) => request.signal.aborted)).toBe(true);

    configureApi({ baseUrl: BASE, fetch: stubFetch() });
    render(element);
    await ready();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it.each(retryableScreens)('$name retries a genuine connection failure with a fresh signal', async ({ element, path, ready }) => {
    const detail = 'The database is unavailable.';
    const transport = vi.fn<FetchLike>(stubFetch())
      .mockResolvedValueOnce(json(503, { code: 'database_unavailable', detail }, 'application/problem+json'));
    configureApi({ baseUrl: BASE, fetch: transport });
    render(element);

    await screen.findByText(detail);
    const first = transport.mock.calls[0]?.[0];
    expect(first?.signal.aborted).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));

    await ready();
    const second = transport.mock.calls[1]?.[0];
    expect(second?.url).toBe(`${BASE}${path}`);
    expect(first?.signal.aborted).toBe(true);
    expect(second?.signal.aborted).toBe(false);
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('aborts the previous definition read when the workspace changes forms', async () => {
    const transport = vi.fn<FetchLike>(stubFetch()).mockImplementationOnce(pendingUntilAborted);
    configureApi({ baseUrl: BASE, fetch: transport });
    const workspace = render(<FormWorkspace form={foodHistorySummary} onClose={vi.fn()} />);
    const first = transport.mock.calls[0]?.[0];
    expect(first?.url).toBe(`${BASE}/api/forms/2`);
    expect(first?.signal.aborted).toBe(false);

    workspace.rerender(caseReportWorkspace);

    await expectWorkspace();
    expect(first?.signal.aborted).toBe(true);
    expect(screen.queryByRole('alert')).toBeNull();
  });
});

/* ------------------------------------------------------------------------------------------- Parsing */

describe('readLaunchParams', () => {
  it.each(['', '?'])('reads nothing from %j', (search) => {
    expect(readLaunchParams(search)).toEqual({ view: null, record: null });
  });

  it.each<[string, LaunchParams]>([
    ['?view=CaseReport&record=2', { view: 'CaseReport', record: 2 }],
    ['view=CaseReport', { view: 'CaseReport', record: null }],
  ])('reads view and record from %j, with or without the leading ?', (search, expected) => {
    expect(readLaunchParams(search)).toEqual(expected);
  });

  it.each(['?view=', '?view=%20%20'])('treats the blank view in %j as absent', (search) => {
    expect(readLaunchParams(search).view).toBeNull();
  });

  it('trims both values', () => {
    expect(readLaunchParams('?view=%20CaseReport%20&record=%202%20')).toEqual({ view: 'CaseReport', record: 2 });
  });

  it.each(['0', 'abc', '-1', '2.5', '1e2', ''])('reads record=%j as no position', (record) => {
    expect(readLaunchParams(`?view=CaseReport&record=${record}`).record).toBeNull();
  });

  it('reads a record with leading zeros as its integer', () => {
    expect(readLaunchParams('?record=02').record).toBe(2);
  });

  it('matches parameter names ignoring case and keeps the view as given', () => {
    // Legacy CommandLine lower-cases each switch name, never its value.
    expect(readLaunchParams('?VIEW=CaseReport&Record=2')).toEqual({ view: 'CaseReport', record: 2 });
    expect(readLaunchParams('?view=caseREPORT').view).toBe('caseREPORT');
  });

  it('reads a parameter given more than once, counting case variants, as absent', () => {
    // Legacy GetArgument refuses a repeated switch, so neither value is used.
    expect(readLaunchParams('?view=A&View=B').view).toBeNull();
    expect(readLaunchParams('?record=1&record=2').record).toBeNull();
  });

  it('ignores project and title', () => {
    const result = readLaunchParams('?project=x.prj&title=T');

    expect(result).toEqual({ view: null, record: null });
    expect(Object.keys(result).sort()).toEqual(['record', 'view']);
  });
});

/* ------------------------------------------------------------------------------------------- Form lookup */

describe('findLaunchForm', () => {
  it('returns the listed form whose name matches', () => {
    expect(findLaunchForm(forms, 'CaseReport')).toBe(caseReportSummary);
  });

  it.each(['casereport', 'CASEREPORT'])('matches %j ignoring case', (view) => {
    expect(findLaunchForm(forms, view)).toBe(caseReportSummary);
  });

  it('trims the view before matching', () => {
    expect(findLaunchForm(forms, ' foodhistory ')).toBe(foodHistorySummary);
  });

  it('returns the first match in list order when names differ only in case', () => {
    const upper: FormSummary = { viewId: 3, name: 'SURVEY', pageCount: 1 };
    const lower: FormSummary = { viewId: 4, name: 'survey', pageCount: 1 };

    expect(findLaunchForm([upper, lower], 'Survey')).toBe(upper);
  });

  it.each(['Unknown', ''])('returns null for %j', (view) => {
    expect(findLaunchForm(forms, view)).toBeNull();
  });

  it('returns null when no form is listed', () => {
    expect(findLaunchForm([], 'CaseReport')).toBeNull();
  });
});
