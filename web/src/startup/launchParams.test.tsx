import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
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

const count: CountResponse = { count: RECORD_COUNT };

function recordAt(position: number): RecordDto {
  return {
    globalRecordId: `rec-${position}`,
    uniqueKey: position * 10,
    recStatus: 1,
    position,
    count: RECORD_COUNT,
    values: { LastName: `Name ${position}` },
  };
}

/* ------------------------------------------------------------------------------------------ Stub transport */

/** Every request the client sent, as "<METHOD> <pathname><search>". */
let requests: string[] = [];

const AT_PATH = /^\/api\/forms\/1\/records\/at\/([0-9]+)$/;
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
  if (method !== 'GET') {
    return notFound();
  }
  if (path === '/api/forms') {
    return json(200, forms);
  }
  if (path === '/api/forms/1') {
    return json(200, caseReport);
  }
  if (path === '/api/forms/1/records/count') {
    return json(200, count);
  }
  const at = AT_PATH.exec(path);
  if (at !== null) {
    const position = Number(at[1]);
    if (position >= 1 && position <= RECORD_COUNT) {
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
  requests = [];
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
      name: 'App launch lookup',
      element: <App search="?view=CaseReport&record=2" />,
      path: '/api/forms',
      readsPerMount: 2, // The forms list and the launch lookup each read the list.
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

  it('aborts the App launch lookup when a form is opened from the list', async () => {
    const transport = vi.fn<FetchLike>(stubFetch())
      .mockResolvedValueOnce(json(200, forms))
      .mockImplementationOnce(pendingUntilAborted);
    configureApi({ baseUrl: BASE, fetch: transport });
    render(<App search="?view=FoodHistory&record=2" />);

    const open = await screen.findByRole('button', { name: 'CaseReport' });
    const lookup = transport.mock.calls[1]?.[0];
    expect(lookup?.url).toBe(`${BASE}/api/forms`);
    expect(lookup?.signal.aborted).toBe(false);
    fireEvent.click(open);

    await expectWorkspace();
    expect(lookup?.signal.aborted).toBe(true);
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
