import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { App } from '../App';
import { configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type {
  CountResponse, FieldEventRequest, FieldEventResponse, FormDefinitionWithPermissions, FormSummary, ListResponse,
  RecordDto, RecordSummary, SaveRequest, SearchRequest, SearchResponse, Values,
} from '../api/contract';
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

type StoredRow = Omit<RecordDto, 'position' | 'count'>;
type CreateFailure = 'transport loss' | '503 with unknown outcome';

/** Synthetic rows in ascending UniqueKey order, isolated by beforeEach. */
let rows: StoredRow[] = [];
/** Whether the next forms list request returns a 503. */
let failNextFormsRequest = false;
/** The path of the next GET to fail at the transport layer, or null. */
let failNextLoad: string | null = null;
/** Every request the client sent, as "<METHOD> <pathname><search>". */
let requests: string[] = [];

const RECORDS_PATH = '/api/forms/1/records';
const AT_PATH = /^\/api\/forms\/1\/records\/at\/([^/]+)$/;
const RECORD_PATH = /^\/api\/forms\/1\/records\/([^/]+)$/;
const FORM_REQUEST = /^[A-Z]+ \/api\/forms\//;

function appendRow(values: Values, recStatus: 0 | 1 = 1): StoredRow {
  const uniqueKey = (rows.at(-1)?.uniqueKey ?? 0) + 10;
  const row: StoredRow = { globalRecordId: `rec-${uniqueKey / 10}`, uniqueKey, recStatus, values };
  rows.push(row);
  return row;
}

function appendSeedRows(count: number, recStatus: 0 | 1 = 1): void {
  for (let index = 0; index < count; index += 1) {
    appendRow({ LastName: `Name ${rows.length + 1}` }, recStatus);
  }
}

function selectedRows(includeDeleted: boolean): StoredRow[] {
  return includeDeleted ? rows : rows.filter((row) => row.recStatus === 1);
}

function projectValues(row: StoredRow, fields: string[]): Values {
  return Object.fromEntries(fields.map((field) => [field, row.values[field] ?? null]));
}

function recordSummary(row: StoredRow, definition: FormDefinitionWithPermissions): RecordSummary {
  const { globalRecordId, uniqueKey, recStatus } = row;
  return { globalRecordId, uniqueKey, recStatus, values: projectValues(row, definition.gridColumns) };
}

function recordDto(row: StoredRow, definition: FormDefinitionWithPermissions): RecordDto {
  // At selects using includeDeleted, but the returned RecordDto uses the row's own status set, just like GET by id.
  const set = selectedRows(row.recStatus === 0);
  const fields = definition.pages.flatMap((page) => page.fields
    .filter(({ fieldType }) => fieldType !== 'label' && fieldType !== 'group' && fieldType !== 'unsupported')
    .map(({ name }) => name));
  return { ...row, values: projectValues(row, fields), position: set.indexOf(row) + 1, count: set.length };
}

function json(status: number, body: unknown, contentType = 'application/json', headers?: Record<string, string>): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': contentType, ...headers } });
}

function problem(status: number, title: string, code: string, detail: string, headers?: Record<string, string>): Response {
  return json(status, { type: 'about:blank', title, status, detail, code }, 'application/problem+json', headers);
}

function notFound(code = 'not_found', detail = 'No resource matches the request path.'): Response {
  return problem(404, 'Not Found', code, detail);
}

async function route(request: Request, url: URL, definition: FormDefinitionWithPermissions): Promise<Response> {
  const { method } = request;
  const { pathname: path, searchParams } = url;
  if (method === 'POST' && path === `${RECORDS_PATH}/search`) {
    const { criteria, includeDeleted = false } = await request.json() as SearchRequest;
    // These synthetic forms use only text criteria. Positions belong to the unfiltered set.
    const matches = selectedRows(includeDeleted)
      .map((row, index) => ({ row, position: index + 1 }))
      .filter(({ row }) => criteria.every(({ field, value }) => {
        const name = Object.keys(row.values).find((key) => key.toLowerCase() === field.toLowerCase());
        const stored = (name === undefined ? null : row.values[name]) ?? null;
        return value === null || value === ''
          ? stored === null
          : typeof stored === 'string' && stored.toLowerCase() === value.toLowerCase();
      }));
    const result: SearchResponse = {
      items: matches.slice(0, 200).map(({ row, position }) => ({ ...recordSummary(row, definition), position })),
      total: matches.length,
      truncated: matches.length > 200,
    };
    return json(200, result);
  }
  if (method === 'POST' && path === RECORDS_PATH) {
    if (!definition.canInsert) {
      return problem(403, 'Forbidden', 'permission_denied', 'The database login does not have permission for this change.');
    }
    const { values } = await request.json() as SaveRequest;
    const row = appendRow(values);
    return json(201, recordDto(row, definition), 'application/json', { Location: `${RECORDS_PATH}/${row.globalRecordId}` });
  }
  const byId = RECORD_PATH.exec(path);
  if (byId && (method === 'PUT' || method === 'DELETE' || (method === 'GET' && path !== `${RECORDS_PATH}/count`))) {
    // Like RecordService, reject denied writes without looking up the record.
    if (method !== 'GET' && !definition.canUpdate) {
      return problem(403, 'Forbidden', 'permission_denied', 'The database login does not have permission for this change.');
    }
    const row = rows.find(({ globalRecordId }) => globalRecordId === decodeURIComponent(byId[1]));
    if (!row) {
      return notFound('record_not_found', 'The record was not found.');
    }
    if (method === 'GET') {
      return json(200, recordDto(row, definition));
    }
    if (method === 'DELETE') {
      if (row.recStatus !== 0) {
        row.recStatus = 0;
      }
      return new Response(null, { status: 204 });
    }
    if (row.recStatus === 0) {
      return problem(409, 'Conflict', 'record_deleted', 'The record has been deleted and cannot be edited.');
    }
    const { values } = await request.json() as SaveRequest;
    row.values = { ...row.values, ...values };
    return json(200, recordDto(row, definition));
  }
  if (method !== 'GET') {
    return notFound();
  }
  if (path === '/api/forms') {
    if (failNextFormsRequest) {
      failNextFormsRequest = false;
      return problem(503, 'Service Unavailable', 'database_unavailable', FORMS_UNAVAILABLE);
    }
    return json(200, forms);
  }
  if (path === '/api/forms/1') {
    return json(200, definition);
  }
  const set = selectedRows(searchParams.get('includeDeleted')?.toLowerCase() === 'true');
  if (path === `${RECORDS_PATH}/count`) {
    const result: CountResponse = { count: set.length };
    return json(200, result);
  }
  if (path === RECORDS_PATH) {
    const page = Number(searchParams.get('page') ?? 1);
    const pageSize = Number(searchParams.get('pageSize') ?? 50);
    const q = (searchParams.get('q') ?? '').toLowerCase();
    const matches = q.trim() === '' ? set : set.filter((row) => definition.gridColumns.some((field) => {
      const value = row.values[field];
      return value !== null && value !== undefined && String(value).toLowerCase().includes(q);
    }));
    const start = (page - 1) * pageSize;
    const result: ListResponse = {
      items: matches.slice(start, start + pageSize).map((row) => recordSummary(row, definition)),
      total: matches.length,
      page,
      pageSize,
    };
    return json(200, result);
  }
  const at = AT_PATH.exec(path);
  if (at !== null) {
    const row = set[Number(at[1]) - 1];
    return row ? json(200, recordDto(row, definition)) : notFound('position_out_of_range', 'There is no record at that position.');
  }
  return notFound();
}

// A specific read or first create can fail without changing the ordinary route or losing the request log.
function stubFetch(
  overrideGet?: (url: URL) => Response | Promise<Response> | undefined,
  { definition = caseReport, firstCreateFailure }: {
    definition?: FormDefinitionWithPermissions;
    firstCreateFailure?: CreateFailure;
  } = {},
): FetchLike {
  let failCreate = firstCreateFailure;
  return async (request) => {
    const url = new URL(request.url);
    requests.push(`${request.method} ${url.pathname}${url.search}`);
    if (request.method === 'GET' && url.pathname === failNextLoad) {
      failNextLoad = null;
      throw new TypeError('Network unavailable');
    }
    if (request.method === 'POST' && url.pathname === RECORDS_PATH && failCreate !== undefined) {
      const failure = failCreate;
      failCreate = undefined;
      if (failure === 'transport loss') {
        throw new TypeError('Create response lost');
      }
      return problem(503, 'Service Unavailable', 'database_unavailable',
        'The database did not confirm the save; reload the record before saving again.', { 'Save-Outcome': 'unknown' });
    }
    const response = request.method === 'GET' ? overrideGet?.(url) : undefined;
    return response ?? route(request, url, definition);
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
  rows = [];
  appendSeedRows(RECORD_COUNT);
  failNextLoad = null;
  requests = [];
  failNextFormsRequest = false;
  configureApi({ baseUrl: BASE, fetch: stubFetch() });
});

afterEach(() => {
  cleanup();
  resetApi();
});

describe('Workspace record transport', () => {
  it('keeps list, Find, count and record reads consistent after soft deletion', async () => {
    const [page] = caseReport.pages;
    const definition = {
      ...caseReport,
      pages: [{ ...page, fields: [...page.fields, { ...page.fields[0], name: 'Note', tabIndex: 2 }] }],
    };
    rows[2].values.Note = 'Not a grid column';
    const fetch = stubFetch(undefined, { definition });
    const send = (suffix: string, init?: RequestInit) => fetch(new Request(`${BASE}${RECORDS_PATH}${suffix}`, init));
    const read = async (suffix: string, init?: RequestInit): Promise<unknown> => {
      const response = await send(suffix, init);
      expect(response.status).toBe(200);
      return response.json() as Promise<unknown>;
    };
    const second: RecordSummary = { globalRecordId: 'rec-2', uniqueKey: 20, recStatus: 0, values: { LastName: 'Name 2' } };
    const third: RecordSummary = { globalRecordId: 'rec-3', uniqueKey: 30, recStatus: 1, values: { LastName: 'Name 3' } };
    const thirdDto: RecordDto = { ...third, values: { LastName: 'Name 3', Note: 'Not a grid column' }, position: 2, count: 4 };

    expect((await send('/rec-2', { method: 'DELETE' })).status).toBe(204);
    expect(await read('/count')).toEqual({ count: 4 });
    expect(await read('/count?includeDeleted=true')).toEqual({ count: 5 });
    expect(await read('/rec-2')).toEqual({ ...second, values: { LastName: 'Name 2', Note: null }, position: 2, count: 5 });
    expect(await read('/at/2')).toEqual(thirdDto);
    expect(await read('/at/3?includeDeleted=true')).toEqual(thirdDto);

    expect(await read('?q=name&page=2&pageSize=1')).toEqual({ items: [third], total: 4, page: 2, pageSize: 1 });
    expect(await read('?q=name&page=2&pageSize=1&includeDeleted=true')).toEqual({ items: [second], total: 5, page: 2, pageSize: 1 });
    expect(await read('?q=grid')).toEqual({ items: [], total: 0, page: 1, pageSize: 50 });
    expect(await read('?q=Name+3&page=2&pageSize=1')).toEqual({ items: [], total: 1, page: 2, pageSize: 1 });

    for (const includeDeleted of [false, true]) {
      const body: SearchRequest = { criteria: [{ field: 'Note', value: 'Not a grid column' }], includeDeleted };
      expect(await read('/search', { method: 'POST', body: JSON.stringify(body), headers: { 'Content-Type': 'application/json' } }))
        .toEqual({ items: [{ ...third, position: includeDeleted ? 3 : 2 }], total: 1, truncated: false });
    }
  });

  it.each([
    { path: '/at/6', code: 'position_out_of_range' },
    { path: '/rec-6', code: 'record_not_found' },
  ])('returns $code for a miss at $path', async ({ path, code }) => {
    const response = await stubFetch()(new Request(`${BASE}${RECORDS_PATH}${path}`));
    expect(response.status).toBe(404);
    expect(response.headers.get('Content-Type')).toBe('application/problem+json');
    expect(await response.json()).toMatchObject({ type: 'about:blank', title: 'Not Found', status: 404, code });
  });
});

describe('Workspace route fake: write permission contract', () => {
  const problems = {
    403: { title: 'Forbidden', code: 'permission_denied', detail: 'The database login does not have permission for this change.' },
    404: { title: 'Not Found', code: 'record_not_found', detail: 'The record was not found.' },
    409: { title: 'Conflict', code: 'record_deleted', detail: 'The record has been deleted and cannot be edited.' },
  };

  // The workspace disables denied actions, so exercise these outcomes directly at the stub transport.
  it.each<[
    method: 'POST' | 'PUT' | 'DELETE', target: 'new' | 'active' | 'deleted' | 'missing',
    granted: boolean, status: 204 | 403 | 404 | 409,
  ]>([
    ['POST', 'new', false, 403],
    ['PUT', 'active', false, 403],
    ['PUT', 'deleted', false, 403],
    ['PUT', 'missing', false, 403],
    ['DELETE', 'active', false, 403],
    ['DELETE', 'deleted', false, 403],
    ['DELETE', 'missing', false, 403],
    ['PUT', 'deleted', true, 409],
    ['PUT', 'missing', true, 404],
    ['DELETE', 'deleted', true, 204],
    ['DELETE', 'missing', true, 404],
  ])('%s (target: %s, permission granted: %s) returns %i without changing rows', async (method, target, granted, status) => {
    const deleted = appendRow({ LastName: 'Deleted name' }, 0);
    const suffix = { new: '', active: `/${rows[0].globalRecordId}`, deleted: `/${deleted.globalRecordId}`, missing: '/missing' }[target];
    const before = structuredClone(rows);
    const definition = { ...caseReport, canInsert: method !== 'POST' || granted, canUpdate: method === 'POST' || granted };
    const request = new Request(`${BASE}${RECORDS_PATH}${suffix}`, method === 'DELETE' ? { method } : {
      method, body: JSON.stringify({ values: { LastName: 'Attempted write' } } satisfies SaveRequest),
      headers: { 'Content-Type': 'application/json' },
    });
    const response = await stubFetch(undefined, { definition })(request);

    expect(response.status).toBe(status);
    if (status === 204) {
      expect(await response.text()).toBe('');
    } else {
      expect(response.headers.get('Content-Type')).toBe('application/problem+json');
      expect(await response.json()).toEqual({ type: 'about:blank', status, ...problems[status] });
    }
    expect(rows).toEqual(before);
  });
});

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
    let releaseDefinition!: (response: Response) => void;
    const definitionPending = new Promise<Response>((resolve) => { releaseDefinition = resolve; });
    configureApi({ baseUrl: BASE, fetch: stubFetch((url) => url.pathname === '/api/forms/1' ? definitionPending : undefined) });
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
    const pendingShell = screen.getByRole('main');
    const otherControl = screen.getByRole('button', { name: 'Outside workspace' });
    if (focusElsewhere) {
      otherControl.focus();
    }

    await waitFor(() => expect(formRequests()).toContain('GET /api/forms/1'));
    const loadingShell = screen.getByRole('main');
    const loadingHeading = within(loadingShell).getByRole('heading', { name: 'CaseReport' });
    expect(loadingShell).not.toBe(pendingShell);
    expect(loadingShell.outerHTML).toBe(pendingShell.outerHTML);
    expect(document.activeElement).toBe(focusElsewhere ? otherControl : loadingHeading);

    await act(async () => { releaseDefinition(json(200, caseReport)); });
    await expectCaseReportAt('[1] of 5');
    const heading = screen.getByRole('heading', { name: 'CaseReport' });
    expect(heading).not.toBe(loadingHeading);
    expect(document.activeElement).toBe(focusElsewhere ? otherControl : heading);
  });

  it.each([
    { trigger: 'list selection', search: '', focusElsewhere: false },
    { trigger: 'launch parameters', search: '?view=CaseReport&record=2', focusElsewhere: true },
  ])('allows a new open after a chunk failure from $trigger', async ({ search, focusElsewhere }) => {
    let rejectChunk!: (error: Error) => void;
    const chunkPending = new Promise<never>((_, reject) => { rejectChunk = reject; });
    const loadChunk = vi.fn(() => chunkPending);
    vi.doMock('../screens/FormWorkspace', loadChunk);

    try {
      render(
        <>
          <button type="button">Outside workspace</button>
          <App search={search} />
        </>,
      );
      if (search === '') {
        const open = await screen.findByRole('button', { name: 'CaseReport' });
        open.focus();
        fireEvent.click(open);
      }
      await waitFor(() => expect(loadChunk).toHaveBeenCalledTimes(1));
      expect(formRequests()).toEqual([]);
      const otherControl = screen.getByRole('button', { name: 'Outside workspace' });
      if (focusElsewhere) {
        otherControl.focus();
      }

      await act(async () => { rejectChunk(new TypeError('Workspace chunk unavailable')); });
      const alert = await screen.findByRole('alert');
      const heading = screen.getByRole('heading', { level: 1, name: 'CaseReport' });
      expect(document.activeElement).toBe(focusElsewhere ? otherControl : heading);
      expect(alert.textContent).toContain('The form could not be loaded.');
      expect(alert.textContent).not.toContain('Workspace chunk unavailable');
      expect(screen.getByRole('button', { name: 'Reload app' })).toBeTruthy();
      fireEvent.click(within(alert).getByRole('button', { name: 'Back to forms' }));
      await expectFormsList();
      expect(formRequests()).toEqual([]);
    } finally {
      vi.doUnmock('../screens/FormWorkspace');
    }

    fireEvent.click(screen.getByRole('button', { name: 'CaseReport' }));
    await expectCaseReportAt('[1] of 5');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('shows the pending workspace and lets a list selection win over the launch position', async () => {
    let releaseChunk!: (module: { FormWorkspace: typeof FormWorkspace }) => void;
    const chunkPending = new Promise<{ FormWorkspace: typeof FormWorkspace }>((resolve) => { releaseChunk = resolve; });
    vi.doMock('../screens/FormWorkspace', () => chunkPending);

    try {
      render(<App search="?view=CaseReport&record=2" />);
      fireEvent.click(await screen.findByRole('button', { name: 'Forms' }));
      await expectFormsList();

      const open = screen.getByRole('button', { name: 'CaseReport' });
      open.focus();
      fireEvent.click(open);
      const workspace = screen.getByRole('main');
      const pending = within(workspace);
      const heading = pending.getByRole('heading', { level: 1, name: 'CaseReport' });
      expect(workspace.classList.contains('workspace')).toBe(true);
      expect(heading.tabIndex).toBe(-1);
      expect(document.activeElement).toBe(heading);
      expect(pending.getByRole('status').textContent).toBe('Loading form…');
      fireEvent.click(pending.getByRole('button', { name: 'Forms' }));
      await expectFormsList();
      expect(formRequests()).toEqual([]);

      fireEvent.click(screen.getByRole('button', { name: 'CaseReport' }));
      await act(async () => { releaseChunk({ FormWorkspace }); });

      await expectCaseReportAt('[1] of 5');
      expect(requestedPaths()).not.toContain('GET /api/forms/1/records/at/2');
    } finally {
      vi.doUnmock('../screens/FormWorkspace');
    }
  });

  it('matches the view name ignoring case', async () => {
    render(<App search="?view=casereport&record=2" />);

    await expectCaseReportAt('[2] of 5');
    expect(requestedPaths()).toContain('GET /api/forms/1/records/at/2');
  });

  it('opens the first record when record is absent or not a positive integer', async () => {
    for (const search of ['?view=CaseReport', '?view=CaseReport&record=abc', '?view=CaseReport&record=*']) {
      render(<App search={search} />);
      await expectCaseReportAt('[1] of 5');
      await waitFor(() => {
        expect(shownLastName(), search).toBe('Name 1');
      });
      cleanup();
    }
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
  it.each([
    { access: 'insert-only', canInsert: true, canUpdate: false },
    { access: 'update-only', canInsert: false, canUpdate: true },
  ])('gates writes for $access permissions in the existing and new editors', async ({ canInsert, canUpdate }) => {
    const definition = { ...caseReport, canInsert, canUpdate };
    configureApi({ baseUrl: BASE, fetch: stubFetch(undefined, { definition }) });
    render(<App search="?view=CaseReport" />);

    async function checkActions(disabled: Record<'New' | 'Save' | 'Delete', boolean>): Promise<void> {
      await act(async () => {
        for (const [name, denied] of Object.entries(disabled)) {
          const button = screen.getByRole<HTMLButtonElement>('button', { name });
          expect(button.disabled, `${name} disabled`).toBe(denied);
          if (denied) fireEvent.click(button);
        }
      });
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(requestedPaths().filter((path) => /^(POST|PUT|DELETE) /.test(path))).toEqual([]);
    }

    await expectCaseReportAt('[1] of 5');
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Existing draft' } });
    await checkActions({ New: !canInsert, Save: !canUpdate, Delete: !canUpdate });
    await expectCaseReportAt('[1] of 5');
    expect(shownLastName()).toBe('Existing draft');

    if (canInsert) {
      fireEvent.click(screen.getByRole('button', { name: 'New' }));
      fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    } else {
      // An update-only login cannot choose New, but an empty form still opens a new editor.
      cleanup();
      rows = [];
      render(<App search="?view=CaseReport" />);
    }
    const position = canInsert ? 'New of 5' : 'New of 0';
    await expectCaseReportAt(position);
    expect(shownLastName()).toBe('');
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'New draft' } });
    await checkActions({ New: !canInsert, Save: !canInsert, Delete: true });
    await expectCaseReportAt(position);
    expect(shownLastName()).toBe('New draft');
  });

  it.each<[string, number]>([
    ['10', 10],
    ['20', 12],
    [' +10 ', 10],
    ['1000000000000000000000', 12],
    ['-1000000000000000000000', 1],
  ])('loads Go to entry %s at position %i using the fresh count', async (entry, position) => {
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    appendSeedRows(7);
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
    appendSeedRows(7);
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

  it.each<CreateFailure>(['transport loss', '503 with unknown outcome'])(
    'checks without reposting and requires an explicit second create after %s',
    async (firstCreateFailure) => {
      const transport = stubFetch(undefined, { firstCreateFailure });
      const fetch = vi.fn<FetchLike>((request) => transport(request.clone()));
      const createRequests = () => fetch.mock.calls.map(([request]) => request).filter((request) =>
        request.method === 'POST' && new URL(request.url).pathname === RECORDS_PATH);
      configureApi({ baseUrl: BASE, fetch });
      render(<App search="?view=CaseReport" />);

      await expectCaseReportAt('[1] of 5');
      fireEvent.click(screen.getByRole('button', { name: 'New' }));
      const draft = 'Uncertain draft';
      fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: draft } });
      const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
      fireEvent.click(save);

      const panel = await screen.findByRole('alert', { name: 'Save outcome' });
      const banner = screen.getByRole('alert', { name: '' });
      expect(shownLastName()).toBe(draft);
      expect(createRequests()).toHaveLength(1);
      expect(save.disabled).toBe(true);
      fireEvent.click(save);
      expect(createRequests()).toHaveLength(1);

      const retryStart = requests.length;
      await act(async () => { fireEvent.click(within(banner).getByRole('button', { name: 'Retry' })); });
      expect(createRequests()).toHaveLength(1);
      expect(requests.slice(retryStart)).toEqual([`GET ${RECORDS_PATH}/count?includeDeleted=true`]);
      expect(within(panel).getByText('No new record has been found yet.')).toBeTruthy();
      expect(save.disabled).toBe(true);

      const checkStart = requests.length;
      await act(async () => { fireEvent.click(within(panel).getByRole('button', { name: 'Check again' })); });
      expect(createRequests()).toHaveLength(1);
      expect(requests.slice(checkStart)).toEqual([`GET ${RECORDS_PATH}/count?includeDeleted=true`]);
      expect(save.disabled).toBe(true);
      expect(shownLastName()).toBe(draft);

      await act(async () => { fireEvent.click(within(panel).getByRole('button', { name: 'Save as a new record' })); });
      const sent = createRequests();
      expect(sent).toHaveLength(2);
      expect(await sent[1].json()).toEqual({ values: { LastName: draft } });
      await expectCaseReportAt('[6] of 6');
      expect(shownLastName()).toBe(draft);
      expect(screen.queryByRole('alert', { name: 'Save outcome' })).toBeNull();
    },
  );

  it('announces invalid fields without reposting when Save as a new record is blocked', async () => {
    const [page] = caseReport.pages;
    const age = { ...page.fields[0], name: 'Age', prompt: 'Age', fieldType: 'number' as const, tabIndex: 2 };
    const definition = { ...caseReport, pages: [{ ...page, fields: [...page.fields, age] }] };
    const fetch = stubFetch(undefined, { definition, firstCreateFailure: 'transport loss' });
    configureApi({ baseUrl: BASE, fetch });
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Uncertain draft' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    const outcome = await screen.findByRole('alert', { name: 'Save outcome' });
    const saveAsNew = within(outcome).getByRole<HTMLButtonElement>('button', { name: 'Save as a new record' });
    await waitFor(() => expect(saveAsNew.disabled).toBe(false));
    const createRequests = () => requestedPaths().filter((request) => request === `POST ${RECORDS_PATH}`);
    expect(createRequests()).toHaveLength(1);

    const input = screen.getByRole<HTMLInputElement>('textbox', { name: 'Age' });
    fireEvent.change(input, { target: { value: 'abc' } });
    fireEvent.blur(input);
    const message = 'Please enter a valid number.';
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(document.getElementById(input.getAttribute('aria-describedby') ?? '')?.textContent).toBe(message);
    expect(screen.queryByText(/^Fix 1 field:/)).toBeNull();

    await act(async () => { fireEvent.click(saveAsNew); });

    const feedback = screen.getByRole('region', { name: 'Record feedback' });
    expect(within(feedback).getByRole('alert').textContent).toBe(`Fix 1 field: Age (${message})`);
    expect(createRequests()).toHaveLength(1);
    expect(screen.getByRole('alert', { name: 'Save outcome' })).toBe(outcome);
    expect(input.value).toBe('abc');
  });

  it('warns before leaving an uncertain create and never posts again on discard', async () => {
    configureApi({ baseUrl: BASE, fetch: stubFetch(undefined, { firstCreateFailure: 'transport loss' }) });
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Uncertain draft' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    const saveOutcome = await screen.findByRole('alert', { name: 'Save outcome' });
    fireEvent.click(within(saveOutcome).getByRole('button', { name: 'Check again' }));
    await within(saveOutcome).findByText('No new record has been found yet.');
    expect(shownLastName()).toBe('Uncertain draft');
    appendSeedRows(1);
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
    render(<App search="?view=CaseReport" />);

    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    fireEvent.click(screen.getByRole('checkbox', { name: 'Show deleted records' }));
    const row = await screen.findByRole('row', { name: 'Name 1 Open' });
    fireEvent.click(within(row).getByRole('button', { name: 'Open' }));
    const remove = await screen.findByRole('button', { name: 'Delete' });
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
  afterEach(() => {
    document.documentElement.scrollTop = 0;
  });

  it.each([
    { action: 'Records', scrollTop: 400, expectedScrollTop: 0 },
    { action: 'Open', scrollTop: 157, expectedScrollTop: 0 },
    { action: 'Next record', scrollTop: 400, expectedScrollTop: 400 },
  ])('leaves document scroll at $expectedScrollTop after clicking $action', async ({ action, scrollTop, expectedScrollTop }) => {
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');

    let trigger: HTMLElement;
    if (action === 'Open') {
      fireEvent.click(screen.getByRole('button', { name: 'Records' }));
      const row = await screen.findByRole('row', { name: 'Name 2 Open' });
      trigger = within(row).getByRole('button', { name: 'Open' });
    } else {
      trigger = screen.getByRole('button', { name: action });
    }

    document.documentElement.scrollTop = scrollTop;
    fireEvent.click(trigger);

    if (action === 'Records') {
      await screen.findByRole('searchbox', { name: 'Search records' });
      expect(screen.getByRole('checkbox', { name: 'Show deleted records' })).toBeTruthy();
    } else {
      await expectCaseReportAt('[2] of 5');
      expect(shownLastName()).toBe('Name 2');
    }
    expect(document.documentElement.scrollTop).toBe(expectedScrollTop);
  });

  it.each([
    { outcome: 'succeeds', reply: () => json(200, recordDto(rows[2], caseReport)), name: 'Name 3', position: 3 },
    {
      outcome: 'fails',
      reply: () => json(503, { code: 'database_unavailable', detail: FORMS_UNAVAILABLE }, 'application/problem+json'),
      name: 'Name 2',
      position: 2,
    },
  ])('keeps the grid visible until opening a row $outcome', async ({ outcome, reply, name, position }) => {
    const path = '/api/forms/1/records/rec-3';
    let complete!: (response: Response) => void;
    const heldOpen = new Promise<Response>((resolve) => { complete = resolve; });
    configureApi({ baseUrl: BASE, fetch: stubFetch((url) => url.pathname === path ? heldOpen : undefined) });
    render(<App search="?view=CaseReport&record=2" />);

    await expectCaseReportAt('[2] of 5');
    expect(shownLastName()).toBe('Name 2');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    const row = await screen.findByRole('row', { name: 'Name 3 Open' });
    fireEvent.click(within(row).getByRole('button', { name: 'Open' }));

    await waitFor(() => expect(requestedPaths()).toContain(`GET ${path}`));
    expect(row.isConnected).toBe(true);
    expect(screen.queryByLabelText('Last Name')).toBeNull();
    expect(within(screen.getByRole('region', { name: 'Records' })).getByRole('status').textContent)
      .toBe('Loading record…');

    await act(async () => { complete(reply()); });

    await expectCaseReportAt(`[${position}] of 5`);
    expect(row.isConnected).toBe(false);
    expect(shownLastName()).toBe(name);
    if (outcome === 'fails') {
      expect(screen.getByRole('alert').textContent).toContain(FORMS_UNAVAILABLE);
      expect(screen.getByRole('button', { name: 'Retry' })).toBeTruthy();
    }
  });

  it('returns from a failed grid to the same record and its unsaved draft', async () => {
    configureApi({ baseUrl: BASE, fetch: stubFetch((url) => url.pathname === RECORDS_PATH ? notFound() : undefined) });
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

describe('FormWorkspace navigation', () => {
  it('offers Dismiss and Retry inside the navigation error notice', async () => {
    const path = '/api/forms/1/records/at/2';
    const detail = 'An unexpected error occurred.';
    let failuresLeft = 2;
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => {
        if (url.pathname !== path || failuresLeft === 0) {
          return undefined;
        }
        failuresLeft -= 1;
        return json(500, {
          type: 'about:blank', title: 'Internal Server Error', status: 500, detail, code: 'internal_error',
        }, 'application/problem+json');
      }),
    });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');

    const next = screen.getByRole('button', { name: 'Next record' });
    const requestCount = requestedPaths().length;
    fireEvent.click(next);
    const alert = await screen.findByRole('alert');
    const feedback = screen.getByRole('region', { name: 'Record feedback' });
    expect(alert.closest('.action-bar')).toBe(screen.getByRole('button', { name: 'Save' }).closest('.action-bar'));
    expect(feedback.contains(alert)).toBe(true);
    expect(within(alert).getByText(detail)).toBeTruthy();
    expect(within(alert).getByRole('button', { name: 'Retry' })).toBeTruthy();
    expect(shownLastName()).toBe('Name 1');
    fireEvent.click(within(alert).getByRole('button', { name: 'Dismiss' }));
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(requestedPaths().slice(requestCount).filter((request) => request === `GET ${path}`)).toHaveLength(1);

    fireEvent.click(next);
    const repeatedAlert = await screen.findByRole('alert');
    fireEvent.click(within(repeatedAlert).getByRole('button', { name: 'Retry' }));
    await expectCaseReportAt('[2] of 5');
    expect(shownLastName()).toBe('Name 2');
    expect(screen.queryByRole('alert')).toBeNull();
    expect(requestedPaths().slice(requestCount).filter((request) => request === `GET ${path}`)).toHaveLength(3);
  });

  it('uses the fresh selected-set count for Go to while the deleted-toggle count is pending', async () => {
    appendSeedRows(1, 0);
    const position = RECORD_COUNT + 1;
    const inclusiveCountRequest = `GET ${RECORDS_PATH}/count?includeDeleted=true`;
    let releaseCount!: () => void;
    const countPending = new Promise<void>((resolve) => {
      releaseCount = resolve;
    });
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => {
        const includeDeleted = url.searchParams.get('includeDeleted') === 'true';
        if (includeDeleted && url.pathname === `${RECORDS_PATH}/count`) {
          return countPending.then(() => json(200, { count: rows.length } satisfies CountResponse));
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
        `GET ${RECORDS_PATH}/at/${position}?includeDeleted=true`,
      ]);
    });
    await expectCaseReportAt('[6] of 6');
    expect(shownLastName()).toBe('Name 6');
  });
});

describe('FormWorkspace Notice dismissal', () => {
  it.each([
    { status: 500, title: 'Internal Server Error', code: 'internal_error', detail: 'The record could not be loaded.', message: 'The record could not be loaded.' },
    { status: 404, title: 'Not Found', code: 'record_not_found', detail: 'Record not found.', message: 'This record no longer exists' },
  ])('returns focus to the heading when dismissing the $code notice', async ({ status, title, code, detail, message }) => {
    configureApi({
      baseUrl: BASE,
      fetch: stubFetch((url) => url.pathname === `${RECORDS_PATH}/rec-2`
        ? problem(status, title, code, detail)
        : undefined),
    });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Records' }));
    const row = await screen.findByRole('row', { name: 'Name 2 Open' });
    fireEvent.click(within(row).getByRole('button', { name: 'Open' }));

    // A 404 can show its notice in the grid while position recovery is still running.
    await screen.findByTestId('record-editor');
    const feedback = within(screen.getByRole('region', { name: 'Record feedback' }));
    expect(feedback.getByText(message)).toBeTruthy();
    const dismiss = feedback.getByRole('button', { name: 'Dismiss' });
    const heading = screen.getByRole('heading', { level: 1, name: 'CaseReport' });
    dismiss.focus();
    fireEvent.click(dismiss);
    expect(document.activeElement).toBe(heading);
    expect(screen.queryByText(message)).toBeNull();
  });
});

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
    await act(async () => { render(element, { reactStrictMode: true }); });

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

describe('App workspace: field events and save', () => {
  const recordsPath = '/api/forms/1/records';
  const eventPath = '/api/forms/1/checkcode/field-event';
  const [casePage] = caseReport.pages;
  const [lastNameField] = casePage.fields;
  const definition = {
    ...caseReport,
    pages: [{ ...casePage, fields: [
      lastNameField,
      { ...lastNameField, name: 'Note', prompt: 'Note', tabIndex: 2,
        validation: { ...lastNameField.validation, maxLength: 32 } },
      { ...lastNameField, name: 'City', prompt: 'City', tabIndex: 3 },
    ] }],
  };

  function holdLastNameAfter() {
    type Reply = Partial<FieldEventResponse> | Response;
    let release!: (reply: Reply) => void;
    const response = new Promise<Reply>((resolve) => { release = resolve; });
    const sent = vi.fn<(request: Request) => void>();
    const fetch: FetchLike = async (request) => {
      const { event, fieldName } = await request.json() as FieldEventRequest;
      let effects: Partial<FieldEventResponse> = {};
      if (event === 'FieldAfter' && fieldName === 'LastName') {
        sent(request);
        const reply = await response;
        if (reply instanceof Response) {
          return reply;
        }
        effects = reply;
      }
      const body: FieldEventResponse = {
        enabled: [], disabled: [], cleared: [], assigned: {}, dialogs: [], diagnostics: [], ...effects,
      };
      return json(200, body);
    };
    return { sent, fetch, release };
  }

  function saveTransport(options: {
    fieldEvent: FetchLike;
    firstCreateFailure?: CreateFailure;
    overrideGet?: Parameters<typeof stubFetch>[0];
  }) {
    const transport = stubFetch(options.overrideGet, { definition, firstCreateFailure: options.firstCreateFailure });
    const write = vi.fn<FetchLike>((request) => transport(request.clone()));
    configureApi({ baseUrl: BASE, fetch: (request) => {
      const path = new URL(request.url).pathname;
      if (request.method === 'POST' && path === eventPath) {
        return options.fieldEvent(request);
      }
      if ((request.method === 'POST' && path === recordsPath)
        || (request.method === 'PUT' && path === `${recordsPath}/rec-1`)) {
        return write(request);
      }
      return transport(request);
    } });
    return write;
  }

  it.each([
    { mode: 'existing', method: 'PUT', path: `${recordsPath}/rec-1`, position: '[1] of 5' },
    { mode: 'new', method: 'POST', path: recordsPath, position: '[6] of 6' },
  ])('sends one $method for the $mode draft after switching to Records during the drain', async ({ mode, method, path, position }) => {
    const after = holdLastNameAfter();
    let releaseToggleCount!: (reply: Response) => void;
    const toggleCount = new Promise<Response>((resolve) => { releaseToggleCount = resolve; });
    const backgroundCount = vi.fn(() => toggleCount);
    const overrideGet = (url: URL) =>
      url.pathname === `${recordsPath}/count` && url.searchParams.get('includeDeleted') === 'true'
        && backgroundCount.mock.calls.length === 0 ? backgroundCount() : undefined;
    const write = saveTransport({ fieldEvent: after.fetch, overrideGet });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    if (mode === 'new') {
      fireEvent.click(screen.getByRole('button', { name: 'New' }));
    }
    const lastName = screen.getByRole('textbox', { name: 'Last Name' });
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    act(() => lastName.focus());
    fireEvent.change(lastName, { target: { value: 'Edited name' } });
    act(() => save.focus());
    fireEvent.click(save);
    await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
    expect(save.disabled).toBe(true);

    const records = screen.getByRole('button', { name: 'Records' });
    act(() => records.focus());
    fireEvent.click(records);
    await screen.findByRole('table');
    expect(screen.queryByTestId('record-editor')).toBeNull();
    expect(write).not.toHaveBeenCalled();
    expect(after.sent.mock.calls[0][0].signal.aborted).toBe(false);

    // This selected-set count is a background read; it must not reserve the session ahead of Save.
    const toggle = screen.getByRole<HTMLInputElement>('checkbox', { name: 'Show deleted records' });
    fireEvent.click(toggle);
    expect(toggle.checked).toBe(true);
    await waitFor(() => expect(backgroundCount).toHaveBeenCalledTimes(1));

    await act(async () => { after.release({ assigned: { Note: 'Applied before save' } }); });
    await expectCaseReportAt(position);
    await act(async () => { releaseToggleCount(json(200, { count: RECORD_COUNT })); });
    await expectCaseReportAt(position);
    expect(write).toHaveBeenCalledTimes(1);
    const [request] = write.mock.calls[0];
    expect(`${request.method} ${new URL(request.url).pathname}`).toBe(`${method} ${path}`);
    expect(await request.clone().json()).toEqual({ values: { LastName: 'Edited name', Note: 'Applied before save' } });
  });

  it('applies the blur caused by Records and presents its dialog once while the grid is shown', async () => {
    const after = holdLastNameAfter();
    const write = saveTransport({ fieldEvent: after.fetch });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    const lastName = screen.getByRole('textbox', { name: 'Last Name' });
    fireEvent.change(screen.getByRole('textbox', { name: 'Note' }), { target: { value: 'Clear this' } });
    act(() => lastName.focus());

    const records = screen.getByRole('button', { name: 'Records' });
    act(() => records.focus());
    fireEvent.click(records);
    await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
    expect(after.sent.mock.calls[0][0].signal.aborted).toBe(false);
    expect(screen.queryByTestId('record-editor')).toBeNull();

    await act(async () => { after.release({
      disabled: ['Note'], cleared: ['Note'], dialogs: [{ title: 'Check code', message: 'Note cleared.' }],
    }); });
    const dialog = screen.getByRole('dialog', { name: 'Check code' });
    expect(dialog.textContent).toContain('Note cleared.');
    expect(screen.getAllByRole('dialog')).toHaveLength(1);
    fireEvent.click(within(dialog).getByRole('button', { name: 'OK' }));
    fireEvent.click(records);
    const note = screen.getByRole<HTMLInputElement>('textbox', { name: 'Note' });
    expect(note.value).toBe('');
    expect(note.disabled).toBe(true);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(write).not.toHaveBeenCalled();
  });

  it('shows the Records-click blur failure in the grid and dismisses it once', async () => {
    const after = holdLastNameAfter();
    const write = saveTransport({ fieldEvent: after.fetch });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    act(() => screen.getByRole('textbox', { name: 'Last Name' }).focus());
    const records = screen.getByRole('button', { name: 'Records' });
    act(() => records.focus()); // A real click first moves focus out of Last Name.
    fireEvent.click(records);
    await screen.findByRole('table');
    await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
    expect(screen.queryByTestId('record-editor')).toBeNull();

    await act(async () => {
      after.release(problem(500, 'Internal Server Error', 'internal_error', 'Field event failed.'));
    });
    const feedback = screen.getByRole('region', { name: 'Record feedback' });
    const alert = within(feedback).getByRole('alert');
    const dismiss = within(alert).getByRole('button', { name: 'Dismiss' });
    expect(alert.textContent).toContain('Check code could not run: Field event failed.');
    expect(alert.closest('.action-bar--notices')).not.toBeNull();
    expect(fireEvent.mouseDown(dismiss, { button: 0 })).toBe(false);
    fireEvent.click(dismiss);
    expect(screen.queryByRole('region', { name: 'Record feedback' })).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(document.activeElement).toBe(records);
    expect(write).not.toHaveBeenCalled();
  });

  it('blocks a navigation notice Retry while an ordinary Save drains', async () => {
    const after = holdLastNameAfter();
    const write = saveTransport({
      fieldEvent: after.fetch,
      overrideGet: (url) => url.pathname === `${recordsPath}/at/2`
        ? problem(500, 'Internal Server Error', 'internal_error', 'Navigation failed.') : undefined,
    });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'Next record' }));
    const alert = await screen.findByRole('alert');
    const retry = within(alert).getByRole<HTMLButtonElement>('button', { name: 'Retry' });
    expect(retry.disabled).toBe(false);

    const lastName = screen.getByRole('textbox', { name: 'Last Name' });
    const save = screen.getByRole('button', { name: 'Save' });
    act(() => lastName.focus());
    fireEvent.change(lastName, { target: { value: 'Keep this edit' } });
    act(() => save.focus());
    fireEvent.click(save);
    await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
    expect(retry.disabled).toBe(true);
    const beforeRetry = requestedPaths();
    retry.click();
    expect(requestedPaths()).toEqual(beforeRetry);

    await act(async () => { after.release({ assigned: { City: 'From FieldAfter' } }); });
    expect(write).toHaveBeenCalledTimes(1);
    const [request] = write.mock.calls[0];
    expect(request.method).toBe('PUT');
    expect(await request.clone().json()).toEqual({ values: { LastName: 'Keep this edit', City: 'From FieldAfter' } });
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it.each<CreateFailure>(['transport loss', '503 with unknown outcome'])(
    'blocks Retry while draining the only explicit repeat of an uncertain create after %s',
    async (firstCreateFailure) => {
      const after = holdLastNameAfter();
      const write = saveTransport({ fieldEvent: after.fetch, firstCreateFailure });
      render(<App search="?view=CaseReport" />);
      await expectCaseReportAt('[1] of 5');
      fireEvent.click(screen.getByRole('button', { name: 'New' }));
      const lastName = screen.getByRole('textbox', { name: 'Last Name' });
      fireEvent.change(lastName, { target: { value: 'Draft name' } });
      fireEvent.change(screen.getByRole('textbox', { name: 'Note' }), { target: { value: 'Clear this' } });
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      const outcome = await screen.findByRole('alert', { name: 'Save outcome' });
      const checkAgain = within(outcome).getByRole<HTMLButtonElement>('button', { name: 'Check again' });
      const saveAsNew = within(outcome).getByRole<HTMLButtonElement>('button', { name: 'Save as a new record' });
      const retry = screen.getByRole<HTMLButtonElement>('button', { name: 'Retry' });
      expect(retry.closest('.connection-banner')).not.toBeNull();
      expect(retry.disabled).toBe(false);
      expect(write).toHaveBeenCalledTimes(1);

      act(() => lastName.focus());
      fireEvent.change(lastName, { target: { value: 'Revise uncertain draft' } });
      act(() => {
        saveAsNew.focus();
        saveAsNew.click();
        saveAsNew.blur(); // Model Chrome dropping focus when the button becomes disabled.
      });
      await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
      expect(checkAgain.disabled).toBe(true);
      expect(saveAsNew.disabled).toBe(true);
      expect(retry.disabled).toBe(true);
      expect(retry.closest('.connection-banner')?.textContent).not.toContain('Retrying…');
      const beforeRetry = requestedPaths();
      retry.click();
      expect(requestedPaths()).toEqual(beforeRetry);
      expect(write).toHaveBeenCalledTimes(1);

      await act(async () => { after.release({ cleared: ['Note'], assigned: { City: 'Assigned city' } }); });
      await expectCaseReportAt('[6] of 6');
      expect(saveAsNew.isConnected).toBe(false);
      expect(retry.isConnected).toBe(false);
      expect(document.activeElement).toBe(screen.getByRole('heading', { level: 1, name: 'CaseReport' }));
      const writes = write.mock.calls.map(([request]) => request);
      expect(writes.map((request) => `${request.method} ${new URL(request.url).pathname}`)).toEqual([
        `POST ${recordsPath}`, `POST ${recordsPath}`,
      ]);
      expect(await Promise.all(writes.map((request) => request.clone().json()))).toEqual([
        { values: { LastName: 'Draft name', Note: 'Clear this' } },
        { values: { LastName: 'Revise uncertain draft', Note: null, City: 'Assigned city' } },
      ]);
    },
  );

  it.each([
    { result: 'PUT', create: false, invalid: false, movesFocus: false },
    { result: 'POST', create: true, invalid: false, movesFocus: false },
    { result: 'local validation failure', create: false, invalid: true, movesFocus: false },
    { result: 'PUT with user-moved focus', create: false, invalid: false, movesFocus: true },
  ])('puts focus in the right place after $result', async ({ create, invalid, movesFocus }) => {
    const after = holdLastNameAfter();
    const write = saveTransport({ fieldEvent: after.fetch });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    if (create) {
      fireEvent.click(screen.getByRole('button', { name: 'New' }));
    }
    const note = screen.getByRole('textbox', { name: 'Note' });
    if (invalid) {
      fireEvent.change(note, { target: { value: 'x'.repeat(33) } });
    }
    const lastName = screen.getByRole('textbox', { name: 'Last Name' });
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    const find = screen.getByRole('button', { name: 'Find' });
    act(() => lastName.focus());
    fireEvent.change(lastName, { target: { value: 'Focus test draft' } });
    act(() => {
      save.focus();
      save.click();
      save.click(); // Two native button activations before React commits the disabled flag.
      if (movesFocus) {
        find.focus();
      } else {
        save.blur(); // JSDOM does not blur on disable; Chrome does.
      }
    });
    await waitFor(() => expect(after.sent).toHaveBeenCalledTimes(1));
    expect(save.disabled).toBe(true);
    expect(document.activeElement).toBe(movesFocus ? find : document.body);
    expect(write).not.toHaveBeenCalled();

    await act(async () => { after.release({}); });
    await expectCaseReportAt(create ? '[6] of 6' : '[1] of 5');
    expect(note.getAttribute('aria-invalid')).toBe(invalid ? 'true' : null);
    const methods = write.mock.calls.map(([request]) => request.method);
    expect(methods).toEqual(invalid ? [] : [create ? 'POST' : 'PUT']);
    expect(save.disabled).toBe(false);
    expect(document.activeElement).toBe(movesFocus ? find : save);
  });

  it.each([
    { action: 'Save', position: '[1] of 5' },
    { action: 'Next record', position: '[2] of 5' },
  ])('returns focus to $action without scrolling after success', async ({ action, position }) => {
    const write = saveTransport({ fieldEvent: holdLastNameAfter().fetch });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    if (action === 'Save') {
      fireEvent.change(screen.getByRole('textbox', { name: 'Last Name' }), { target: { value: 'Edited name' } });
    }

    const control = screen.getByRole('button', { name: action });
    act(() => control.focus());
    const focus = vi.spyOn(HTMLElement.prototype, 'focus');
    try {
      act(() => {
        control.click();
        control.blur(); // Model Chrome dropping focus when the button becomes disabled.
      });
      await expectCaseReportAt(position);
      await waitFor(() => expect(document.activeElement).toBe(control));
      expect(write).toHaveBeenCalledTimes(action === 'Save' ? 1 : 0);
      expect(focus.mock.calls.filter((_, index) => focus.mock.contexts[index] === control))
        .toEqual([[{ preventScroll: true }]]);
    } finally {
      focus.mockRestore();
    }
  });
});

describe('FormWorkspace browser unload', () => {
  function isUnloadPrevented(): boolean {
    const event = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(event);
    return event.defaultPrevented;
  }

  it.each(['New', 'Forms'])('guards only the dirty draft when discarding via %s', async (action) => {
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    expect(isUnloadPrevented()).toBe(false);

    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Draft name' } });
    expect(isUnloadPrevented()).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: action }));
    const discard = screen.getByRole('dialog', { name: 'Discard unsaved changes?' });
    fireEvent.click(within(discard).getByRole('button', { name: 'Discard changes' }));
    if (action === 'New') {
      await expectCaseReportAt('New of 5');
    } else {
      await expectFormsList();
    }
    expect(isUnloadPrevented()).toBe(false);
  });

  it('keeps guarding the draft after a create receives no response', async () => {
    configureApi({ baseUrl: BASE, fetch: stubFetch(undefined, { firstCreateFailure: 'transport loss' }) });
    render(<App search="?view=CaseReport" />);
    await expectCaseReportAt('[1] of 5');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    fireEvent.change(screen.getByLabelText('Last Name'), { target: { value: 'Uncertain draft' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await screen.findByRole('alert', { name: 'Save outcome' });
    expect(shownLastName()).toBe('Uncertain draft');
    expect(isUnloadPrevented()).toBe(true);
    expect(requestedPaths().filter((request) => request.startsWith('POST '))).toEqual(['POST /api/forms/1/records']);
  });
});
