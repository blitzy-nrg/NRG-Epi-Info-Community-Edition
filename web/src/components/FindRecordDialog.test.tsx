import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { FindRecordDialog } from './FindRecordDialog';
import { configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type { FieldDef, FormDefinition, SearchResponse, SearchResult } from '../api/contract';
import { FindMessages } from '../validation/messages';

// Node's Request, which openapi-fetch builds every call on, rejects relative URLs, so the client under test
// uses an absolute base. Nothing leaves the process: every request goes to the stub transport below.
const BASE = 'http://api.test';
const SEARCH_URL = `${BASE}/api/forms/7/records/search`;

// The client's own sentence for a call that received no response (src/api/client.ts).
const NETWORK_DETAIL = 'The server could not be reached. Check the connection and try again.';

type ContentType = 'application/json' | 'application/problem+json';
/** One queued answer: a response to build, or the rejection fetch raises when no response arrives. */
type Reply = { status: number; contentType: ContentType; body: unknown } | { failure: Error };
type SentCall = { url: string; method: string; body: unknown };

let replies: Reply[] = [];
let calls: SentCall[] = [];

const stub: FetchLike = async (request) => {
  calls.push({ url: request.url, method: request.method, body: JSON.parse(await request.text()) as unknown });
  const reply = replies.shift();
  if (reply === undefined) {
    throw new Error('No answer is queued for this request.');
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

const NO_MATCHES: SearchResponse = { items: [], total: 0, truncated: false };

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
    { name: 'AgeYears', kind: 'number' },
    { name: 'Outcome', kind: 'option' },
  ])('blocks an empty $kind operand under its row and sends nothing', ({ name }) => {
    renderDialog();

    addCriterion(name);
    clickSearch();

    expect(screen.getByText(FindMessages.NUMBER).closest(`[data-criterion="${name}"]`)).not.toBeNull();
    expect(calls).toHaveLength(0);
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
    expect(message.closest('[data-criterion="AgeYears"]')).not.toBeNull();
    expect(screen.getByLabelText('Age in years').getAttribute('aria-invalid')).toBe('true');
    expect(screen.queryByRole('alert')).toBeNull();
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

    await screen.findByText('No records match.');
    expect(calls).toHaveLength(2);
    expect(calls[0].body).toEqual({ criteria: [{ field: 'AgeYears', value: '<=64' }], includeDeleted: false });
    expect(calls[1]).toEqual(calls[0]);
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
  });

  it('reports no match', async () => {
    replies.push(ok(NO_MATCHES));
    renderDialog();

    addCriterion('Surname');
    setControl('Surname', 'Nobody');
    clickSearch();

    await screen.findByText('No records match.');
    expect(screen.queryByRole('table')).toBeNull();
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

    addCriterion('Surname');
    setControl('Surname', 'Surname*');
    clickSearch();

    await screen.findByText('Showing the first 200 of 250 matches; refine the search.');
    expect(screen.getAllByRole('button', { name: 'Open' })).toHaveLength(200);
  });

  it('shows each result with its position and grid values, and Open hands the result to the caller', async () => {
    const result: SearchResult = {
      globalRecordId: '00000000-0000-4000-8000-000000000001',
      uniqueKey: 12,
      recStatus: 1,
      position: 3,
      values: { Surname: 'Smith', AgeYears: 40 },
    };
    replies.push(ok({ items: [result], total: 1, truncated: false }));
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

    fireEvent.click(open);

    expect(onOpen).toHaveBeenCalledTimes(1);
    expect(onOpen).toHaveBeenCalledWith(result);
  });
});
