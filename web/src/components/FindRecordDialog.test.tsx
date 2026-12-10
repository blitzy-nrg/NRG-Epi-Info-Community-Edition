import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { FindRecordDialog } from './FindRecordDialog';
import { configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type { FieldDef, FormDefinition, ListResponse, SearchResponse, SearchResult } from '../api/contract';
import { RecordGrid } from '../screens/RecordGrid';
import { FindMessages } from '../validation/messages';

// Node's Request, which openapi-fetch builds every call on, rejects relative URLs, so the client under test
// uses an absolute base. Nothing leaves the process: every request goes to the stub transport below.
const BASE = 'http://api.test';
const SEARCH_URL = `${BASE}/api/forms/7/records/search`;

// The client's own sentence for a call that received no response (src/api/client.ts).
const NETWORK_DETAIL = 'The server could not be reached. Check the connection and try again.';

type ContentType = 'application/json' | 'application/problem+json';
/** One queued answer: a response to build, a fetch rejection, or an answer held by the test. */
type Reply =
  | { status: number; contentType: ContentType; body: unknown }
  | { failure: Error }
  | { deferred: Promise<Reply> };
type SentCall = { url: string; method: string; body: unknown };

let replies: Reply[] = [];
let calls: SentCall[] = [];

const stub: FetchLike = async (request) => {
  calls.push({ url: request.url, method: request.method, body: JSON.parse(await request.text()) as unknown });
  let reply = replies.shift();
  if (reply === undefined) {
    throw new Error('No answer is queued for this request.');
  }
  while ('deferred' in reply) {
    reply = await reply.deferred;
  }
  if ('failure' in reply) {
    throw reply.failure;
  }
  return new Response(JSON.stringify(reply.body), {
    status: reply.status,
    headers: { 'Content-Type': reply.contentType },
  });
};

function ok(body: SearchResponse): Reply {
  return { status: 200, contentType: 'application/json', body };
}

function problem(
  status: number,
  title: string,
  code: string,
  detail: string,
  errors?: { [key: string]: string[] },
): Reply {
  return {
    status,
    contentType: 'application/problem+json',
    body: { type: 'about:blank', title, status, detail, code, ...(errors === undefined ? {} : { errors }) },
  };
}

function holdReply(): (reply: Reply) => void {
  let release: ((reply: Reply) => void) | undefined;
  const deferred = new Promise<Reply>((resolve) => { release = resolve; });
  if (release === undefined) {
    throw new Error('The held reply has no resolver.');
  }
  replies.push({ deferred });
  return release;
}

const NO_MATCHES: SearchResponse = { items: [], total: 0, truncated: false };
const SMITH_MATCH: SearchResult = {
  globalRecordId: '00000000-0000-4000-8000-000000000001',
  uniqueKey: 12,
  recStatus: 1,
  position: 3,
  values: { Surname: 'Smith', AgeYears: 40 },
};
const STALE_NOTE = 'The criteria have changed; search again to update the results.';

function field(
  pageId: number,
  name: string,
  fieldType: FieldDef['fieldType'],
  prompt: string | null,
  tabIndex: number,
  options: FieldDef['options'] = null,
): FieldDef {
  const unsupported = fieldType === 'unsupported';
  return {
    name,
    fieldType,
    prompt,
    tabIndex,
    pageId,
    unsupported,
    unsupportedType: unsupported ? 'Image' : null,
    validation: { required: false, readOnly: false, maxLength: null, lower: null, upper: null, pattern: null },
    options,
  };
}

// Synthetic, not the seeded forms. The pages arrive in reverse position order and the fields out of tabIndex
// order, so the picker's order proves the dialog sorts both.
const definition: FormDefinition = {
  viewId: 7,
  name: 'Outbreak',
  pages: [
    {
      pageId: 72,
      name: 'Exposure',
      position: 2,
      fields: [
        field(72, 'Remarks', 'multiline', 'Remarks', 3),
        field(72, 'ExposureGroup', 'group', 'Exposure', 4),
        field(72, 'District', 'legalValues', 'District', 1, [
          { value: 'North', label: 'North' },
          { value: 'South', label: 'South' },
        ]),
        field(72, 'Photo', 'unsupported', 'Photo', 5),
        field(72, 'Outcome', 'option', 'Outcome', 2, [
          { value: 0, label: 'Recovered' },
          { value: 1, label: 'Died' },
        ]),
      ],
    },
    {
      pageId: 71,
      name: 'Patient',
      position: 1,
      fields: [
        field(71, 'PatientHeading', 'label', 'Patient details', 1),
        field(71, 'Surname', 'text', 'Surname', 3),
        field(71, 'AgeYears', 'number', 'Age in years', 2),
        field(71, 'OnsetDate', 'date', null, 4),
        field(71, 'Febrile', 'checkbox', 'Febrile', 5),
      ],
    },
  ],
  gridColumns: ['Surname', 'AgeYears'],
  unsupportedCheckCode: [],
};

const collisionDefinition: FormDefinition = {
  viewId: 8,
  name: 'Collision',
  pages: [{
    pageId: 81,
    name: 'Details',
    position: 1,
    fields: [field(81, 'criteria', 'text', 'Search criteria', 1), field(81, 'Other', 'text', 'Other', 2)],
  }],
  gridColumns: ['criteria', 'Other'],
  unsupportedCheckCode: [],
};

function renderDialog(includeDeleted = false) {
  const onOpen = vi.fn<(result: SearchResult) => void>();
  const onClose = vi.fn<() => void>();
  render(<FindRecordDialog definition={definition} includeDeleted={includeDeleted} onOpen={onOpen} onClose={onClose} />);
  return { onOpen };
}

function pickerOptions(): { value: string; text: string }[] {
  const picker = screen.getByLabelText('Field');
  if (!(picker instanceof HTMLSelectElement)) {
    throw new Error('The Field control is not a select.');
  }
  return Array.from(picker.options, (option) => ({ value: option.value, text: option.text }));
}

/** Chooses the field by its stored name in the picker and adds its criterion row. */
function addCriterion(name: string): void {
  fireEvent.change(screen.getByLabelText('Field'), { target: { value: name } });
  fireEvent.click(screen.getByRole('button', { name: 'Add criterion' }));
}

/** Sets the control whose accessible label is exactly `label`. */
function setControl(label: string, value: string): void {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

function clickSearch(): void {
  fireEvent.click(screen.getByRole('button', { name: 'Search' }));
}

beforeEach(() => {
  replies = [];
  calls = [];
  configureApi({ baseUrl: BASE, fetch: stub });
});

afterEach(() => {
  cleanup();
  resetApi();
});

describe('FindRecordDialog', () => {
  it('offers the supported data fields once each, in page then tabIndex order', () => {
    renderDialog();

    expect(pickerOptions()).toEqual([
      { value: 'AgeYears', text: 'Age in years' },
      { value: 'Surname', text: 'Surname' },
      { value: 'OnsetDate', text: 'OnsetDate' },
      { value: 'Febrile', text: 'Febrile' },
      { value: 'District', text: 'District' },
      { value: 'Outcome', text: 'Outcome' },
      { value: 'Remarks', text: 'Remarks' },
    ]);
    expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', true);

    addCriterion('Surname');

    expect(screen.getByLabelText('Surname').closest('[data-criterion="Surname"]')).not.toBeNull();
    expect(pickerOptions().map((option) => option.value)).toEqual([
      'AgeYears',
      'OnsetDate',
      'Febrile',
      'District',
      'Outcome',
      'Remarks',
    ]);
    expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', false);
  });

  it('serialises each operand into its value string, in row order, with the includeDeleted prop', async () => {
    replies.push(ok(NO_MATCHES));
    renderDialog(true);

    addCriterion('Surname');
    addCriterion('AgeYears');
    addCriterion('OnsetDate');
    addCriterion('Febrile');
    addCriterion('Outcome');
    addCriterion('District');
    addCriterion('Remarks');
    // The legacy " or " split is not carried: the text, wildcard included, is sent as typed.
    setControl('Surname', 'Sm*th or Jones');
    setControl('Age in years operator', '>=');
    setControl('Age in years', '5');
    setControl('OnsetDate operator', '<');
    setControl('OnsetDate', '2012-01-15');
    setControl('Febrile', 'false');
    setControl('Outcome operator', '<>');
    setControl('Outcome', '1');
    clickSearch();

    await screen.findByText('No records match.');
    expect(calls).toHaveLength(1);
    expect(calls[0].url).toBe(SEARCH_URL);
    expect(calls[0].method).toBe('POST');
    expect(calls[0].body).toEqual({
      criteria: [
        { field: 'Surname', value: 'Sm*th or Jones' },
        { field: 'AgeYears', value: '>=5' },
        { field: 'OnsetDate', value: '<2012-01-15' },
        { field: 'Febrile', value: 'false' },
        { field: 'Outcome', value: '<>1' },
        { field: 'District', value: null },
        { field: 'Remarks', value: null },
      ],
      includeDeleted: true,
    });
  });

  it('sends no prefix for the = operator and null for an empty date whatever its operator', async () => {
    replies.push(ok(NO_MATCHES));
    renderDialog(false);

    addCriterion('AgeYears');
    addCriterion('OnsetDate');
    setControl('Age in years', '5');
    setControl('OnsetDate operator', '>');
    clickSearch();

    await waitFor(() => expect(calls).toHaveLength(1));
    expect(calls[0].body).toEqual({
      criteria: [
        { field: 'AgeYears', value: '5' },
        { field: 'OnsetDate', value: null },
      ],
      includeDeleted: false,
    });
    await screen.findByText('No records match.');
  });

  it.each([
    { name: 'AgeYears', kind: 'number', prompt: 'Age in years', corrected: '5' },
    { name: 'Outcome', kind: 'option', prompt: 'Outcome', corrected: '1' },
  ])('blocks an empty $kind operand under its row and sends nothing', ({ name, prompt, corrected }) => {
    renderDialog();
    const status = screen.getByRole('status');

    addCriterion(name);
    clickSearch();

    const message = screen.getByText(FindMessages.NUMBER);
    const operand = screen.getByLabelText(prompt);
    expect(message.closest(`[data-criterion="${name}"]`)).not.toBeNull();
    expect(operand.getAttribute('aria-invalid')).toBe('true');
    expect(operand.getAttribute('aria-describedby')).toBe(message.parentElement?.id);
    expect(status.textContent).toBe(`${prompt}: Enter a number.`);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(calls).toHaveLength(0);

    setControl(prompt, corrected);
    expect(operand.hasAttribute('aria-invalid')).toBe(false);
    expect(screen.queryByText(FindMessages.NUMBER)).toBeNull();
    expect(status.textContent).toBe('');
  });

  it('shows a 400 message keyed by a field under that field row', async () => {
    replies.push(
      problem(400, 'Bad Request', 'invalid_criteria', 'The search criteria are not valid.', {
        AgeYears: [FindMessages.NUMBER],
      }),
    );
    renderDialog();

    addCriterion('AgeYears');
    setControl('Age in years', '5');
    clickSearch();

    const message = await screen.findByText(FindMessages.NUMBER);
    const operand = screen.getByLabelText('Age in years');
    expect(message.closest('[data-criterion="AgeYears"]')).not.toBeNull();
    expect(operand.getAttribute('aria-invalid')).toBe('true');
    expect(operand.getAttribute('aria-describedby')).toBe(message.parentElement?.id);
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByRole('status').textContent).toBe('Age in years: Enter a number.');
  });

  it('shows a 400 message keyed criteria above the rows', async () => {
    replies.push(
      problem(400, 'Bad Request', 'invalid_criteria', 'The search criteria are not valid.', {
        criteria: ['Add at least one criterion.'],
      }),
    );
    renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();

    const message = await screen.findByText('Add at least one criterion.');
    expect(message.closest('[data-criterion]')).toBeNull();
    expect(message.closest('[role="alert"]')).not.toBeNull();
  });

  it.each([
    { code: 'invalid_criteria', message: FindMessages.TOO_LONG, fieldError: true },
    { code: 'unknown_field', message: 'Unknown field.', fieldError: true },
    { code: 'unsupported_field', message: 'The field type is not supported here.', fieldError: true },
    { code: 'bad_request', message: 'criteria must be a list.', fieldError: false },
  ])('routes a $code error for a submitted field literally named criteria', async ({ code, message, fieldError }) => {
    replies.push(problem(400, 'Bad Request', code, 'The search criteria are not valid.', { criteria: [message] }));
    render(<FindRecordDialog definition={collisionDefinition} includeDeleted={false} onOpen={vi.fn()} onClose={vi.fn()} />);

    addCriterion('criteria');
    setControl('Search criteria', 'Smith');
    clickSearch();

    const feedback = await screen.findByText(message);
    const operand = screen.getByLabelText('Search criteria');
    if (fieldError) {
      expect(feedback.closest('[data-criterion="criteria"]')).toBe(operand.closest('[data-criterion]'));
      expect(operand.getAttribute('aria-invalid')).toBe('true');
      expect(screen.queryByRole('alert')).toBeNull();
    } else {
      expect(feedback.closest('[role="alert"]')).toBe(screen.getByRole('alert'));
      expect(feedback.closest('[data-criterion]')).toBeNull();
      expect(operand.hasAttribute('aria-invalid')).toBe(false);
      expect(screen.getByRole('status').textContent).toBe('');
    }
  });

  it.each([
    {
      cause: 'a 503',
      reply: problem(503, 'Service Unavailable', 'database_unavailable', 'The database is unavailable.'),
      detail: 'The database is unavailable.',
    },
    { cause: 'a network failure', reply: { failure: new TypeError('fetch failed') }, detail: NETWORK_DETAIL },
  ])('shows the connection banner after $cause, and Retry repeats the same request', async ({ reply, detail }) => {
    replies.push(reply);
    renderDialog();

    addCriterion('AgeYears');
    setControl('Age in years operator', '<=');
    setControl('Age in years', '64');
    clickSearch();

    const banner = (await screen.findByText(detail)).closest('[role="alert"]');
    expect(banner).not.toBeNull();
    // An edit after the failure must not change what Retry sends.
    setControl('Age in years', '65');
    replies.push(ok(NO_MATCHES));
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }));

    await screen.findByText(STALE_NOTE, { selector: 'p:not(.visually-hidden)' });
    expect(screen.getByRole('status').textContent).toBe(STALE_NOTE);
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByText('No records match.')).toBeNull();
    expect(calls).toHaveLength(2);
    expect(calls[0].body).toEqual({ criteria: [{ field: 'AgeYears', value: '<=64' }], includeDeleted: false });
    expect(calls[1]).toEqual(calls[0]);
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  function pendingUntilAborted({ signal }: Request): Promise<Response> {
    return new Promise((_, reject) => {
      signal.throwIfAborted();
      signal.addEventListener('abort', () => reject(signal.reason), { once: true });
    });
  }

  it.each(['rejects', 'returns a late response'] as const)(
    'aborts a superseded search without changing the replacement when the old transport %s',
    async (outcome) => {
      let release = (): void => { throw new Error('The replacement search was not held.'); };
      const hold = new Promise<void>((resolve) => { release = resolve; });
      const lateResponse: FetchLike = ({ signal }) => new Promise((resolve) => {
        signal.addEventListener('abort', () => {
          resolve(new Response(JSON.stringify(NO_MATCHES), { headers: { 'Content-Type': 'application/json' } }));
        }, { once: true });
      });
      const transport = vi.fn<FetchLike>()
        .mockImplementationOnce(outcome === 'rejects' ? pendingUntilAborted : lateResponse)
        .mockImplementationOnce(async (request) => {
          await hold;
          return stub(request);
        });
      configureApi({ baseUrl: BASE, fetch: transport });
      replies.push(ok(NO_MATCHES));
      renderDialog();
      addCriterion('Surname');

      const search = screen.getByRole('button', { name: 'Search' });
      // Both clicks arrive before React commits the disabled state.
      await act(async () => {
        search.click();
        search.click();
      });

      expect(transport.mock.calls.map(([request]) => [request.url, request.method, request.signal.aborted])).toEqual([
        [SEARCH_URL, 'POST', true],
        [SEARCH_URL, 'POST', false],
      ]);
      expect(screen.queryByRole('alert')).toBeNull();
      expect(screen.queryByText('No records match.')).toBeNull();
      expect(search).toHaveProperty('disabled', true);

      release();
      await screen.findByText('No records match.');
      expect(search).toHaveProperty('disabled', false);
    },
  );

  it('aborts an in-flight search when the dialog unmounts', async () => {
    const transport = vi.fn<FetchLike>(pendingUntilAborted);
    configureApi({ baseUrl: BASE, fetch: transport });
    renderDialog();
    addCriterion('Surname');
    clickSearch();

    const request = transport.mock.calls[0]?.[0];
    expect(request?.signal.aborted).toBe(false);

    await act(async () => { cleanup(); });
    expect(request?.signal.aborted).toBe(true);
  });

  it('reports no match without repeating the Notice announcement', async () => {
    replies.push(ok(NO_MATCHES));
    renderDialog();
    const status = screen.getByRole('status');

    addCriterion('Surname');
    setControl('Surname', 'Nobody');
    clickSearch();

    const noMatch = await screen.findByText('No records match.');
    expect(noMatch.closest('[role="status"]')).not.toBeNull();
    expect(status.textContent).toBe('');
    expect(screen.queryByRole('table')).toBeNull();

    addCriterion('Febrile');
    expect(screen.queryByText('No records match.')).toBeNull();
    expect(status.textContent).toBe(STALE_NOTE);
  });

  it('reports a truncated result and lists the 200 items returned', async () => {
    const items = Array.from(
      { length: 200 },
      (_, index): SearchResult => ({
        globalRecordId: `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`,
        uniqueKey: index + 1,
        recStatus: 1,
        position: index + 1,
        values: { Surname: `Surname ${index + 1}`, AgeYears: index },
      }),
    );
    replies.push(ok({ items, total: 250, truncated: true }));
    renderDialog();
    const status = screen.getByRole('status');

    addCriterion('Surname');
    setControl('Surname', 'Surname*');
    clickSearch();

    const truncation = await screen.findByText('Showing the first 200 of 250 matches; refine the search.');
    expect(truncation.getAttribute('role')).toBe('status');
    expect(status.textContent).toBe('');
    expect(screen.getAllByRole('button', { name: 'Open' })).toHaveLength(200);

    fireEvent.click(screen.getByRole('button', { name: 'Remove Surname' }));
    expect(truncation.isConnected).toBe(false);
    expect(screen.queryByRole('button', { name: 'Open' })).toBeNull();
    expect(status.textContent).toBe(STALE_NOTE);
  });

  it('shows each result with its position and grid values, and Open hands the result to the caller', async () => {
    replies.push(ok({ items: [SMITH_MATCH], total: 1, truncated: false }));
    const { onOpen } = renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();

    const open = await screen.findByRole('button', { name: 'Open' });
    const row = open.closest('tr');
    if (row === null) {
      throw new Error('The Open button is not inside a table row.');
    }
    expect(Array.from(row.cells, (cell) => cell.textContent)).toEqual(['3', 'Smith', '40', 'Open']);
    expect(screen.queryByText('No records match.')).toBeNull();
    expect(screen.getByRole('status').textContent).toBe('1 record matches.');

    fireEvent.click(open);

    expect(onOpen).toHaveBeenCalledTimes(1);
    expect(onOpen).toHaveBeenCalledWith(SMITH_MATCH);
  });

  it('announces progress and the match total through the same status region', async () => {
    const release = holdReply();
    renderDialog();
    const status = screen.getByRole('status');
    expect(status.classList.contains('visually-hidden')).toBe(true);
    expect(status.textContent).toBe('');

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(status.textContent).toBe('Searching…');

    const second = { ...SMITH_MATCH, globalRecordId: '00000000-0000-4000-8000-000000000002', position: 4 };
    release(ok({ items: [SMITH_MATCH, second], total: 2, truncated: false }));

    await screen.findByRole('table', { name: 'Matching records' });
    expect(screen.getByRole('status')).toBe(status);
    expect(status.textContent).toBe('2 records match.');
  });

  it.each(['edit', 'remove'] as const)('withholds a held success after the user changes criteria by %s', async (change) => {
    const release = holdReply();
    renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();
    await waitFor(() => expect(calls).toHaveLength(1));

    if (change === 'edit') {
      setControl('Surname', 'Jones');
    } else {
      fireEvent.click(screen.getByRole('button', { name: 'Remove Surname' }));
    }
    release(ok({ items: [SMITH_MATCH], total: 1, truncated: false }));

    await screen.findByText(STALE_NOTE, { selector: 'p:not(.visually-hidden)' });
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Open' })).toBeNull();
    expect(screen.getByRole('status').textContent).toBe(STALE_NOTE);
    expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', change === 'remove');
  });

  it.each(['correct', 'replace'] as const)('withholds a held field error after the user opts to %s the row', async (change) => {
    const release = holdReply();
    renderDialog();

    addCriterion('AgeYears');
    setControl('Age in years', '5');
    clickSearch();
    await waitFor(() => expect(calls).toHaveLength(1));

    if (change === 'correct') {
      setControl('Age in years', '6');
    } else {
      fireEvent.click(screen.getByRole('button', { name: 'Remove Age in years' }));
      addCriterion('AgeYears');
      setControl('Age in years', '5');
    }
    release(problem(400, 'Bad Request', 'invalid_criteria', 'The search criteria are not valid.', {
      AgeYears: [FindMessages.NUMBER],
    }));

    await waitFor(() => expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', false));
    const operand = screen.getByLabelText('Age in years');
    expect(operand.hasAttribute('aria-invalid')).toBe(false);
    expect(operand.hasAttribute('aria-describedby')).toBe(false);
    expect(screen.queryByText(FindMessages.NUMBER)).toBeNull();
    expect(screen.getByRole('status').textContent).toBe('');
  });

  it('withholds a held bad_request detail after the user edits the criteria', async () => {
    const release = holdReply();
    const detail = 'The search could not be completed.';
    renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();
    await waitFor(() => expect(calls).toHaveLength(1));

    setControl('Surname', 'Jones');
    release(problem(400, 'Bad Request', 'bad_request', detail));

    await waitFor(() => expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', false));
    expect(screen.queryByText(detail)).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByRole('status').textContent).toBe('');
  });

  it('shows a held internal_error after the user edits the criteria until the next search', async () => {
    const release = holdReply();
    const detail = 'The search could not be completed.';
    renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Smith');
    clickSearch();
    await waitFor(() => expect(calls).toHaveLength(1));

    setControl('Surname', 'Jones');
    release(problem(500, 'Internal Server Error', 'internal_error', detail));

    const notice = await screen.findByRole('alert');
    expect(notice.textContent).toBe(detail);
    expect(notice.classList.contains('notice--error')).toBe(true);
    expect(screen.getByLabelText('Surname')).toHaveProperty('value', 'Jones');
    expect(screen.queryByRole('table')).toBeNull();
    expect(screen.queryByText(STALE_NOTE)).toBeNull();
    expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', false);

    replies.push(ok(NO_MATCHES));
    clickSearch();
    expect(screen.queryByRole('alert')).toBeNull();
    await screen.findByText('No records match.');
  });
});

describe('FindRecordDialog keyboard focus', () => {
  function renderWithCriterion(): void {
    renderDialog();
    addCriterion('Surname');
    setControl('Surname', '*');
  }

  async function searchWithResults(count: number): Promise<HTMLElement[]> {
    const items = Array.from({ length: count }, (_, index): SearchResult => ({
      globalRecordId: `00000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`,
      uniqueKey: index + 1,
      recStatus: 1,
      position: index + 1,
      values: { Surname: `Surname ${index + 1}`, AgeYears: index },
    }));
    const truncated = count === 200;
    replies.push(ok({ items, total: truncated ? 250 : count, truncated }));
    clickSearch();

    if (truncated) {
      await screen.findByText('Showing the first 200 of 250 matches; refine the search.');
    }
    const buttons = await screen.findAllByRole('button', { name: 'Open' });
    expect(buttons).toHaveLength(count);
    return buttons;
  }

  function middleTabStyleReads(buttons: HTMLElement[]): number {
    const middle = buttons[Math.floor(buttons.length / 2)];
    middle.focus();
    expect(document.activeElement).toBe(middle);
    const styles = vi.spyOn(window, 'getComputedStyle');
    try {
      expect(fireEvent.keyDown(middle, { key: 'Tab' })).toBe(true);
      // jsdom does not move focus for a native Tab.
      expect(document.activeElement).toBe(middle);
      return styles.mock.calls.length;
    } finally {
      styles.mockRestore();
    }
  }

  it('leaves an interior Tab native with bounded style reads for 200 results', async () => {
    renderWithCriterion();
    const few = middleTabStyleReads(await searchWithResults(3));
    const many = middleTabStyleReads(await searchWithResults(200));

    expect(many).toBeGreaterThan(0);
    expect(many).toBeLessThan(40);
    expect(many).toBe(few);
  });

  it.each([
    { keyName: 'Tab', shiftKey: false },
    { keyName: 'Shift+Tab', shiftKey: true },
  ])('wraps $keyName between the field picker and the last Open button with bounded style reads', async ({ shiftKey }) => {
    renderWithCriterion();
    const buttons = await searchWithResults(200);
    const last = buttons[buttons.length - 1];
    const first = screen.getByLabelText('Field');
    const source = shiftKey ? first : last;
    const destination = shiftKey ? last : first;

    source.focus();
    expect(document.activeElement).toBe(source);
    const styles = vi.spyOn(window, 'getComputedStyle');
    try {
      expect(fireEvent.keyDown(source, { key: 'Tab', shiftKey })).toBe(false);
      expect(document.activeElement).toBe(destination);
      expect(styles.mock.calls.length).toBeLessThan(80);
    } finally {
      styles.mockRestore();
    }
  });

  it('recovers to the field picker when Tab starts on the dialog itself', () => {
    renderDialog();
    const dialog = screen.getByRole('dialog', { name: 'Find record' });

    dialog.focus();
    expect(document.activeElement).toBe(dialog);
    expect(fireEvent.keyDown(dialog, { key: 'Tab' })).toBe(false);
    expect(document.activeElement).toBe(screen.getByLabelText('Field'));
  });
});

describe('RecordGrid', () => {
  function respond(status: number, body: unknown): Response {
    return new Response(JSON.stringify(body), {
      status,
      headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json' },
    });
  }

  function page(surname: string, recStatus: 0 | 1): Response {
    const body: ListResponse = {
      items: [{ globalRecordId: surname, uniqueKey: 1, recStatus, values: { Surname: surname } }],
      total: 51,
      page: 1,
      pageSize: 50,
    };
    return respond(200, body);
  }

  function heldResponse() {
    let finish: (response: Response) => void = () => { throw new Error('Request not held.'); };
    const promise = new Promise<Response>((resolve) => { finish = resolve; });
    return { promise, finish };
  }

  function renderGrid(includeDeleted = false) {
    const props = { definition, onIncludeDeletedChange: vi.fn(), onOpen: vi.fn() };
    const result = render(<RecordGrid {...props} includeDeleted={includeDeleted} />);
    return {
      ...result,
      ...props,
      selectDeleted(value: boolean) {
        result.rerender(<RecordGrid {...props} includeDeleted={value} />);
      },
    };
  }

  it.each([
    { outcome: 'succeeds', reply: () => page('Active', 1) },
    {
      outcome: 'fails',
      reply: () => respond(503, { code: 'database_unavailable', detail: 'The database is unavailable.' }),
    },
  ])('hides all-record rows and disables paging while unchecking reloads and when it $outcome', async ({ outcome, reply }) => {
    const refresh = heldResponse();
    const transport = vi.fn<FetchLike>()
      .mockResolvedValueOnce(page('Deleted surname', 0))
      .mockReturnValueOnce(refresh.promise);
    configureApi({ baseUrl: BASE, fetch: transport });
    const grid = renderGrid(true);

    await screen.findByText('Deleted surname');
    expect(screen.getByRole('button', { name: 'Open' })).not.toBeNull();
    expect(screen.getByRole('button', { name: 'Next page' })).toHaveProperty('disabled', false);

    fireEvent.click(screen.getByRole('checkbox', { name: 'Show deleted records' }));
    expect(grid.onIncludeDeletedChange).toHaveBeenCalledWith(false);
    grid.selectDeleted(false);

    expect(screen.getByRole('status').textContent).toBe('Loading records…');
    expect(screen.queryByText('Deleted surname')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Open' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Next page' })).toHaveProperty('disabled', true);
    const request = transport.mock.calls[1]?.[0];
    expect(request && new URL(request.url).searchParams.get('includeDeleted')).toBe('false');

    refresh.finish(reply());

    if (outcome === 'fails') {
      await screen.findByText('The database is unavailable.');
      expect(screen.queryByRole('button', { name: 'Open' })).toBeNull();
      expect(screen.getByRole('button', { name: 'Next page' })).toHaveProperty('disabled', true);
    } else {
      await screen.findByText('Active');
      fireEvent.click(screen.getByRole('button', { name: 'Open' }));
      expect(grid.onOpen).toHaveBeenCalledWith('Active', 1);
    }
    expect(screen.queryByText('Deleted surname')).toBeNull();
  });

  it('aborts superseded and unmounted list fetches without showing a connection error', async () => {
    const transport = vi.fn<FetchLike>(({ signal }) => new Promise((_, reject) => {
      signal.addEventListener('abort', () => reject(signal.reason), { once: true });
    }));
    configureApi({ baseUrl: BASE, fetch: transport });
    const grid = renderGrid();
    const search = screen.getByRole('searchbox', { name: 'Search records' });
    const form = screen.getByRole('search');
    const first = transport.mock.calls[0]?.[0];
    expect(first?.signal.aborted).toBe(false);

    fireEvent.change(search, { target: { value: 'Different' } });
    await act(async () => { fireEvent.submit(form); });

    expect(first?.signal.aborted).toBe(true);
    expect(screen.queryByText(NETWORK_DETAIL)).toBeNull();
    const second = transport.mock.calls[1]?.[0];
    expect(second && new URL(second.url).searchParams.get('q')).toBe('Different');
    expect(second?.signal.aborted).toBe(false);

    grid.unmount();

    expect(second?.signal.aborted).toBe(true);
  });

  it('announces the q error without moving focus and clears it as a different query starts', async () => {
    const refresh = heldResponse();
    const message = 'The search text is too long.';
    configureApi({
      baseUrl: BASE,
      fetch: vi.fn<FetchLike>()
        .mockResolvedValueOnce(page('Initial', 1))
        .mockResolvedValueOnce(respond(400, { code: 'bad_request', detail: message, errors: { q: [message] } }))
        .mockReturnValueOnce(refresh.promise),
    });
    const { onOpen } = renderGrid();
    await screen.findByText('Initial');
    const form = screen.getByRole('search');
    const search = screen.getByRole('searchbox', { name: 'Search records' });
    const region = form.querySelector('[aria-live="polite"]');
    expect(region?.textContent).toBe('');
    search.focus();
    fireEvent.change(search, { target: { value: 'x'.repeat(4001) } });
    fireEvent.submit(form);

    const error = await screen.findByText(message);
    expect(error.closest('[aria-live="polite"]')).toBe(region);
    expect(search.getAttribute('aria-describedby')).toBe(error.id);
    expect(search.getAttribute('aria-invalid')).toBe('true');
    expect(document.activeElement).toBe(search);

    fireEvent.change(search, { target: { value: 'Filtered' } });
    fireEvent.submit(form);

    expect(region?.textContent).toBe('');
    expect(form.querySelector('[aria-live="polite"]')).toBe(region);
    expect(search.hasAttribute('aria-describedby')).toBe(false);
    expect(search.hasAttribute('aria-invalid')).toBe(false);

    refresh.finish(page('Filtered', 1));
    await screen.findByText('Filtered');
    fireEvent.click(screen.getByRole('button', { name: 'Open' }));
    expect(onOpen).toHaveBeenCalledWith('Filtered', null);
  });
});
