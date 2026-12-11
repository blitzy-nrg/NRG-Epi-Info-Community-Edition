import { afterEach, beforeAll, beforeEach, describe, expect, expectTypeOf, it, vi } from 'vitest';
import type { Mock } from 'vitest';
import { ApiError, api, configureApi, createApi, isUncertainSave, resetApi } from './client';
import type { Api, FetchLike, RequestOptions } from './client';
import type {
  CountResponse,
  FieldEventRequest,
  FieldEventResponse,
  FormDefinitionWithPermissions,
  FormSummary,
  ListResponse,
  RecordDto,
  SaveRequest,
  SearchRequest,
  SearchResponse,
} from './contract';

// Node's Request, which openapi-fetch builds every call on, rejects relative URLs, so the clients under test
// use an absolute base. Nothing leaves the process: every request goes to a stub transport.
const BASE = 'http://api.test';

// The client's own sentences for the two failures that carry no problem body.
const NETWORK_DETAIL = 'The server could not be reached. Check the connection and try again.';
const UNEXPECTED_DETAIL = 'The server returned an unexpected response.';

// The API's fixed problem sentences (src/EpiInfo.Api/Errors/ApiProblem.cs); the client passes them through.
const DETAIL = {
  badRequest: 'The request is not valid.',
  unknownField: 'The request names a field that is not on this form.',
  unsupportedField: 'The request names a field whose type is not supported here.',
  validationFailed: 'One or more fields failed validation.',
  emptyRecord: 'An empty record cannot be saved.',
  invalidCriteria: 'The search criteria are not valid.',
  permissionDenied: 'The database login does not have permission for this change.',
  formNotFound: 'The form was not found.',
  recordNotFound: 'The record was not found.',
  positionOutOfRange: 'There is no record at that position.',
  recordDeleted: 'The record has been deleted and cannot be edited.',
  payloadTooLarge: 'The request body is larger than 1 MB.',
  unsupportedMediaType: 'The request content type must be application/json.',
  internalError: 'An unexpected error occurred.',
  databaseUnavailable: 'The database is unavailable; try again later.',
  outcomeUnknown: 'The database did not confirm the save; reload the record before saving again.',
};

type ErrorMap = { [key: string]: string[] };
type HeaderMap = { [name: string]: string };

const TITLES: { [status: number]: string } = {
  400: 'Bad Request',
  403: 'Forbidden',
  404: 'Not Found',
  409: 'Conflict',
  413: 'Payload Too Large',
  415: 'Unsupported Media Type',
  500: 'Internal Server Error',
  503: 'Service Unavailable',
};

function json(status: number, body: unknown, headers: HeaderMap = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json', ...headers },
  });
}

function text(status: number, body: string, contentType: string, headers: HeaderMap = {}): Response {
  return new Response(body, { status, headers: { 'Content-Type': contentType, ...headers } });
}

function problemBody(status: number, code: string, detail: string, errors?: ErrorMap) {
  return {
    type: 'about:blank',
    title: TITLES[status] ?? 'Error',
    status,
    detail,
    code,
    ...(errors ? { errors } : {}),
  };
}

/** A problem+json response whose body is given whole, for bodies that depart from {@link problemBody}. */
function problemResponse(status: number, body: unknown, headers: HeaderMap = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/problem+json', ...headers },
  });
}

function problem(status: number, code: string, detail: string, errors?: ErrorMap, headers?: HeaderMap): Response {
  return problemResponse(status, problemBody(status, code, detail, errors), headers);
}

function noContent(): Response {
  return new Response(null, { status: 204 });
}

const RECORD_ID = '3f2b1c9e-0d4a-4e8b-9a1f-2c3d4e5f6a7b';

const record: RecordDto = {
  globalRecordId: RECORD_ID,
  uniqueKey: 12,
  recStatus: 1,
  position: 12,
  count: 359,
  values: { LastName: 'Smith', Age: 42, Fever: true, DateofInterview: '2012-03-04', Notes: null },
};

const deletedRecord: RecordDto = { ...record, recStatus: 0, position: 3, count: 376 };

const forms: FormSummary[] = [
  { viewId: 1, name: 'CaseReport', pageCount: 1 },
  { viewId: 2, name: 'FoodHistory', pageCount: 2 },
];

const form: FormDefinitionWithPermissions = {
  viewId: 2,
  name: 'FoodHistory',
  pages: [
    {
      pageId: 2,
      name: 'Interview',
      position: 0,
      fields: [
        {
          name: 'DateofInterview',
          fieldType: 'date',
          prompt: 'Date of interview',
          tabIndex: 1,
          pageId: 2,
          unsupported: false,
          unsupportedType: null,
          validation: {
            required: false,
            readOnly: false,
            maxLength: null,
            lower: '2011-01-15',
            upper: '2012-12-31',
            pattern: 'MM-DD-YYYY',
          },
          options: null,
        },
      ],
    },
  ],
  gridColumns: ['DateofInterview'],
  unsupportedCheckCode: [
    { severity: 'info', form: 'FoodHistory', line: 101, command: 'GEOCODE', message: 'GEOCODE was skipped.' },
  ],
  canInsert: true,
  canUpdate: false,
};

const list: ListResponse = {
  items: [{ globalRecordId: RECORD_ID, uniqueKey: 12, recStatus: 1, values: { LastName: 'Smith', Age: 42 } }],
  total: 51,
  page: 2,
  pageSize: 50,
};

const count: CountResponse = { count: 359 };

const saveBody: SaveRequest = { values: { LastName: 'Smith', Age: 42, Fever: true, Notes: null } };

const searchBody: SearchRequest = {
  criteria: [
    { field: 'Age', value: '>=5' },
    { field: 'LastName', value: null },
  ],
  includeDeleted: false,
};

const searchResponse: SearchResponse = {
  items: [
    { globalRecordId: RECORD_ID, uniqueKey: 12, recStatus: 1, position: 12, values: { LastName: 'Smith', Age: 42 } },
  ],
  total: 1,
  truncated: false,
};

const fieldEventBody: FieldEventRequest = {
  event: 'FieldAfter',
  fieldName: 'Sex',
  values: { Sex: '1', Pregnant: null },
};

const fieldEventResponse: FieldEventResponse = {
  enabled: ['Pregnant'],
  disabled: [],
  cleared: [],
  assigned: { Age: 30 },
  dialogs: [{ message: 'Ask about pregnancy.', title: null }],
  diagnostics: [],
};

type SentRequest = {
  method: string;
  mode: RequestMode;
  redirect: RequestRedirect;
  path: string;
  query: URLSearchParams;
  contentType: string | null;
  text: string;
  body: unknown;
};

const stub = vi.fn<FetchLike>();
let client: Api = createApi({ baseUrl: BASE, fetch: stub });

beforeEach(() => {
  stub.mockReset();
  client = createApi({ baseUrl: BASE, fetch: stub });
});

afterEach(() => {
  resetApi();
  vi.restoreAllMocks();
});

/** The last request a stub transport received, with its body read from a clone. */
async function lastRequest(transport: Mock<FetchLike> = stub): Promise<SentRequest> {
  const call = transport.mock.lastCall;
  if (call === undefined) {
    throw new Error('the transport was not called');
  }
  const [request] = call;
  const url = new URL(request.url);
  const sentText = await request.clone().text();
  const body: unknown = sentText === '' ? undefined : JSON.parse(sentText);
  return {
    method: request.method,
    mode: request.mode,
    redirect: request.redirect,
    path: url.pathname,
    query: url.searchParams,
    contentType: request.headers.get('Content-Type'),
    text: sentText,
    body,
  };
}

/** The ApiError a call rejects with; anything else, a resolution included, fails the test. */
async function failureOf(call: Promise<unknown>): Promise<ApiError> {
  let caught: unknown;
  try {
    await call;
  } catch (error) {
    caught = error;
  }
  if (!(caught instanceof ApiError)) {
    throw new Error(`expected the call to reject with an ApiError, got ${String(caught)}`);
  }
  return caught;
}

type ExpectedError = {
  status: number;
  code: string;
  detail: string;
  errors: ErrorMap | null;
  network: boolean;
  saveOutcomeUnknown: boolean;
};

function expectApiError(error: ApiError, expected: ExpectedError): void {
  expect(error).toBeInstanceOf(ApiError);
  expect(error).toBeInstanceOf(Error);
  expect(error.name).toBe('ApiError');
  expect(error.message).toBe(error.detail);
  expect({
    status: error.status,
    code: error.code,
    detail: error.detail,
    errors: error.errors,
    network: error.network,
    saveOutcomeUnknown: error.saveOutcomeUnknown,
  }).toStrictEqual(expected);
}

/** One endpoint call, the request it must send and the value its success response must resolve. */
type Route = {
  name: string;
  call: (target: Api) => Promise<unknown>;
  method: 'GET' | 'POST' | 'PUT' | 'DELETE';
  path: string;
  /** Every query parameter in the order sent; empty means no query string. */
  query: [string, string][];
  /** The JSON body, or undefined when the request has none. */
  body: unknown;
  /** A factory, because a Response body can be read only once. */
  respond: () => Response;
  result: unknown;
};

const routes: Route[] = [
  {
    name: 'listForms()',
    call: (target) => target.listForms(),
    method: 'GET',
    path: '/api/forms',
    query: [],
    body: undefined,
    respond: () => json(200, forms),
    result: forms,
  },
  {
    name: 'getForm(2)',
    call: (target) => target.getForm(2),
    method: 'GET',
    path: '/api/forms/2',
    query: [],
    body: undefined,
    respond: () => json(200, form),
    result: form,
  },
  {
    name: 'listRecords with every query member',
    call: (target) => target.listRecords(1, { q: 'a b%', includeDeleted: true, page: 2, pageSize: 50 }),
    method: 'GET',
    path: '/api/forms/1/records',
    query: [
      ['q', 'a b%'],
      ['includeDeleted', 'true'],
      ['page', '2'],
      ['pageSize', '50'],
    ],
    body: undefined,
    respond: () => json(200, list),
    result: list,
  },
  {
    name: 'listRecords without a query',
    call: (target) => target.listRecords(1),
    method: 'GET',
    path: '/api/forms/1/records',
    query: [],
    body: undefined,
    respond: () => json(200, list),
    result: list,
  },
  {
    name: 'listRecords with includeDeleted false only',
    call: (target) => target.listRecords(1, { includeDeleted: false }),
    method: 'GET',
    path: '/api/forms/1/records',
    query: [['includeDeleted', 'false']],
    body: undefined,
    respond: () => json(200, list),
    result: list,
  },
  {
    name: 'countRecords(1, false)',
    call: (target) => target.countRecords(1, false),
    method: 'GET',
    path: '/api/forms/1/records/count',
    query: [['includeDeleted', 'false']],
    body: undefined,
    respond: () => json(200, count),
    result: count,
  },
  {
    name: 'getRecordAt(1, 3, true)',
    call: (target) => target.getRecordAt(1, 3, true),
    method: 'GET',
    path: '/api/forms/1/records/at/3',
    query: [['includeDeleted', 'true']],
    body: undefined,
    respond: () => json(200, record),
    result: record,
  },
  {
    name: 'getRecord of a deleted record',
    call: (target) => target.getRecord(1, RECORD_ID),
    method: 'GET',
    path: `/api/forms/1/records/${RECORD_ID}`,
    query: [],
    body: undefined,
    respond: () => json(200, deletedRecord),
    result: deletedRecord,
  },
  {
    name: 'getRecord with an id holding reserved URL characters',
    call: (target) => target.getRecord(1, 'a/b c?d'),
    method: 'GET',
    path: '/api/forms/1/records/a%2Fb%20c%3Fd',
    query: [],
    body: undefined,
    respond: () => json(200, record),
    result: record,
  },
  {
    name: 'createRecord',
    call: (target) => target.createRecord(1, saveBody),
    method: 'POST',
    path: '/api/forms/1/records',
    query: [],
    body: saveBody,
    respond: () => json(201, record, { Location: `/api/forms/1/records/${RECORD_ID}` }),
    result: record,
  },
  {
    name: 'updateRecord',
    call: (target) => target.updateRecord(1, RECORD_ID, saveBody),
    method: 'PUT',
    path: `/api/forms/1/records/${RECORD_ID}`,
    query: [],
    body: saveBody,
    respond: () => json(200, record),
    result: record,
  },
  {
    name: 'deleteRecord answered 204',
    call: (target) => target.deleteRecord(1, RECORD_ID),
    method: 'DELETE',
    path: `/api/forms/1/records/${RECORD_ID}`,
    query: [],
    body: undefined,
    respond: noContent,
    result: undefined,
  },
  {
    name: 'deleteRecord answered 200 with a stray body',
    call: (target) => target.deleteRecord(1, RECORD_ID),
    method: 'DELETE',
    path: `/api/forms/1/records/${RECORD_ID}`,
    query: [],
    body: undefined,
    respond: () => text(200, 'deleted', 'text/plain'),
    result: undefined,
  },
  {
    name: 'searchRecords',
    call: (target) => target.searchRecords(1, searchBody),
    method: 'POST',
    path: '/api/forms/1/records/search',
    query: [],
    body: searchBody,
    respond: () => json(200, searchResponse),
    result: searchResponse,
  },
  {
    name: 'runFieldEvent',
    call: (target) => target.runFieldEvent(1, fieldEventBody),
    method: 'POST',
    path: '/api/forms/1/checkcode/field-event',
    query: [],
    body: fieldEventBody,
    respond: () => json(200, fieldEventResponse),
    result: fieldEventResponse,
  },
  {
    name: 'health when healthy',
    call: (target) => target.health(),
    method: 'GET',
    path: '/health',
    query: [],
    body: undefined,
    respond: () => json(200, { status: 'healthy' }),
    result: { status: 'healthy' },
  },
  {
    name: 'health when unhealthy (503 plain JSON)',
    call: (target) => target.health(),
    method: 'GET',
    path: '/health',
    query: [],
    body: undefined,
    respond: () => json(503, { status: 'unhealthy' }),
    result: { status: 'unhealthy' },
  },
];

function expectSent(sent: SentRequest, route: Route): void {
  expect(sent.method).toBe(route.method);
  expect(sent.mode).toBe('same-origin');
  expect(sent.redirect).toBe('error');
  expect(sent.path).toBe(route.path);
  expect([...sent.query.entries()]).toStrictEqual(route.query);
  // A body-less request carries no Content-Type; every body is JSON.
  expect(sent.contentType).toBe(route.body === undefined ? null : 'application/json');
  expect(sent.body).toStrictEqual(route.body);
}

describe('requests and success bodies', () => {
  it.each(routes)('$name', async (route) => {
    stub.mockResolvedValueOnce(route.respond());

    await expect(route.call(client)).resolves.toStrictEqual(route.result);

    expect(stub).toHaveBeenCalledTimes(1);
    expectSent(await lastRequest(), route);
  });

  it('sends an empty search value as JSON null, never dropping the member', async () => {
    stub.mockResolvedValueOnce(json(200, searchResponse));

    await client.searchRecords(1, { criteria: [{ field: 'LastName', value: null }] });

    const sent = await lastRequest();
    expect(sent.text).toBe('{"criteria":[{"field":"LastName","value":null}]}');
  });
});

type ProblemCase = {
  call: (target: Api) => Promise<unknown>;
  method: string;
  status: number;
  code: string;
  detail: string;
  errors?: ErrorMap;
};

const problemCases: ProblemCase[] = [
  {
    method: 'createRecord',
    call: (target) => target.createRecord(1, saveBody),
    status: 400,
    code: 'validation_failed',
    detail: DETAIL.validationFailed,
    errors: {
      Zip: ['Zip must be at most 5 characters.'],
      Age: ['Value is not in the given range. Minimum Range: 0  Maximum Range: 120'],
    },
  },
  {
    method: 'searchRecords',
    call: (target) => target.searchRecords(1, { criteria: [] }),
    status: 400,
    code: 'invalid_criteria',
    detail: DETAIL.invalidCriteria,
    errors: { criteria: ['Enter at least one search criterion.'] },
  },
  {
    method: 'createRecord',
    call: (target) => target.createRecord(1, { values: {} }),
    status: 400,
    code: 'empty_record',
    detail: DETAIL.emptyRecord,
  },
  {
    method: 'listRecords',
    call: (target) => target.listRecords(1, { pageSize: 500 }),
    status: 400,
    code: 'bad_request',
    detail: DETAIL.badRequest,
    errors: { pageSize: ['pageSize must be an integer from 1 to 200.'] },
  },
  {
    method: 'runFieldEvent',
    call: (target) => target.runFieldEvent(1, fieldEventBody),
    status: 400,
    code: 'unknown_field',
    detail: DETAIL.unknownField,
    errors: { Sexx: ['Unknown field.'] },
  },
  {
    method: 'searchRecords',
    call: (target) => target.searchRecords(2, { criteria: [{ field: 'GetCoordinates', value: 'x' }] }),
    status: 400,
    code: 'unsupported_field',
    detail: DETAIL.unsupportedField,
    errors: { GetCoordinates: ['The field type is not supported here.'] },
  },
  {
    method: 'createRecord',
    call: (target) => target.createRecord(1, saveBody),
    status: 403,
    code: 'permission_denied',
    detail: DETAIL.permissionDenied,
  },
  {
    method: 'getForm',
    call: (target) => target.getForm(99),
    status: 404,
    code: 'form_not_found',
    detail: DETAIL.formNotFound,
  },
  {
    method: 'getRecord',
    call: (target) => target.getRecord(1, RECORD_ID),
    status: 404,
    code: 'record_not_found',
    detail: DETAIL.recordNotFound,
  },
  {
    method: 'updateRecord',
    call: (target) => target.updateRecord(1, RECORD_ID, saveBody),
    status: 404,
    code: 'record_not_found',
    detail: DETAIL.recordNotFound,
  },
  {
    method: 'deleteRecord',
    call: (target) => target.deleteRecord(1, RECORD_ID),
    status: 404,
    code: 'record_not_found',
    detail: DETAIL.recordNotFound,
  },
  {
    method: 'getRecordAt',
    call: (target) => target.getRecordAt(1, 360, false),
    status: 404,
    code: 'position_out_of_range',
    detail: DETAIL.positionOutOfRange,
  },
  {
    method: 'updateRecord',
    call: (target) => target.updateRecord(1, RECORD_ID, saveBody),
    status: 409,
    code: 'record_deleted',
    detail: DETAIL.recordDeleted,
  },
  {
    method: 'createRecord',
    call: (target) => target.createRecord(1, saveBody),
    status: 413,
    code: 'payload_too_large',
    detail: DETAIL.payloadTooLarge,
  },
  {
    method: 'runFieldEvent',
    call: (target) => target.runFieldEvent(1, fieldEventBody),
    status: 415,
    code: 'unsupported_media_type',
    detail: DETAIL.unsupportedMediaType,
  },
  {
    method: 'countRecords',
    call: (target) => target.countRecords(1, true),
    status: 500,
    code: 'internal_error',
    detail: DETAIL.internalError,
  },
  {
    method: 'listForms',
    call: (target) => target.listForms(),
    status: 503,
    code: 'database_unavailable',
    detail: DETAIL.databaseUnavailable,
  },
];

describe('problem responses', () => {
  it.each(problemCases)('$method maps $status $code', async ({ call, status, code, detail, errors }) => {
    stub.mockResolvedValueOnce(problem(status, code, detail, errors));

    const error = await failureOf(call(client));

    expectApiError(error, {
      status,
      code,
      detail,
      errors: errors ?? null,
      network: false,
      saveOutcomeUnknown: false,
    });
    expect(error.cause).toBeUndefined();
    expect(isUncertainSave(error)).toBe(false);
    // The client never retries: one failure, one request.
    expect(stub).toHaveBeenCalledTimes(1);
  });

  it('takes the status from the HTTP response, not from the body', async () => {
    stub.mockResolvedValueOnce(problemResponse(409, problemBody(400, 'record_deleted', DETAIL.recordDeleted)));

    const error = await failureOf(client.updateRecord(1, RECORD_ID, saveBody));

    expect(error.status).toBe(409);
    expect(error.code).toBe('record_deleted');
  });

  const malformedErrors: { name: string; errors: unknown; expected: ErrorMap | null }[] = [
    { name: 'a string', errors: 'Zip is wrong.', expected: null },
    { name: 'an array', errors: ['Zip is wrong.'], expected: null },
    { name: 'null', errors: null, expected: null },
    {
      name: 'a map with malformed entries',
      errors: {
        Zip: ['Zip must be at most 5 characters.'],
        Age: 'Please enter a valid number.',
        Sex: [1, 'Please enter a valid number.'],
        Notes: null,
        Fever: [],
      },
      expected: { Zip: ['Zip must be at most 5 characters.'], Fever: [] },
    },
  ];

  it.each(malformedErrors)('normalises errors given as $name', async ({ errors, expected }) => {
    stub.mockResolvedValueOnce(
      problemResponse(400, { ...problemBody(400, 'validation_failed', DETAIL.validationFailed), errors }),
    );

    const error = await failureOf(client.createRecord(1, saveBody));

    expect(error.code).toBe('validation_failed');
    expect(error.errors).toStrictEqual(expected);
  });

  it('keeps an errors key named __proto__ as a field name', async () => {
    const body =
      '{"type":"about:blank","title":"Bad Request","status":400,"detail":"One or more fields failed validation.",' +
      '"code":"validation_failed","errors":{"__proto__":["First."],"constructor":["Second."]}}';
    stub.mockResolvedValueOnce(text(400, body, 'application/problem+json'));

    const error = await failureOf(client.createRecord(1, saveBody));

    const errors = error.errors;
    expect(errors === null ? null : Object.getPrototypeOf(errors)).toBe(Object.prototype);
    expect(Object.entries(errors ?? {})).toStrictEqual([
      ['__proto__', ['First.']],
      ['constructor', ['Second.']],
    ]);
  });
});

describe('uncertain save outcome', () => {
  const headerValues: { header: string; expected: boolean }[] = [
    { header: 'unknown', expected: true },
    { header: ' Unknown ', expected: true },
    { header: 'UNKNOWN', expected: true },
    { header: 'known', expected: false },
    { header: 'unknown later', expected: false },
  ];

  it.each(headerValues)('reads Save-Outcome "$header" on a POST 503 as $expected', async ({ header, expected }) => {
    stub.mockResolvedValueOnce(
      problem(503, 'database_unavailable', DETAIL.outcomeUnknown, undefined, { 'Save-Outcome': header }),
    );

    const error = await failureOf(client.createRecord(1, saveBody));

    expectApiError(error, {
      status: 503,
      code: 'database_unavailable',
      detail: DETAIL.outcomeUnknown,
      errors: null,
      network: false,
      saveOutcomeUnknown: expected,
    });
    expect(isUncertainSave(error)).toBe(expected);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  const writtenNothing: { name: string; respond: () => Response; status: number; code: string; detail: string }[] = [
    {
      name: '503 without Save-Outcome',
      respond: () => problem(503, 'database_unavailable', DETAIL.databaseUnavailable),
      status: 503,
      code: 'database_unavailable',
      detail: DETAIL.databaseUnavailable,
    },
    {
      name: '500',
      respond: () => problem(500, 'internal_error', DETAIL.internalError),
      status: 500,
      code: 'internal_error',
      detail: DETAIL.internalError,
    },
  ];

  it.each(writtenNothing)('treats a POST answered $name as not written', async ({ respond, status, code, detail }) => {
    stub.mockResolvedValueOnce(respond());

    const error = await failureOf(client.createRecord(1, saveBody));

    expectApiError(error, { status, code, detail, errors: null, network: false, saveOutcomeUnknown: false });
    expect(isUncertainSave(error)).toBe(false);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  const otherWrites: { name: string; call: (target: Api) => Promise<unknown> }[] = [
    { name: 'updateRecord', call: (target) => target.updateRecord(1, RECORD_ID, saveBody) },
    { name: 'deleteRecord', call: (target) => target.deleteRecord(1, RECORD_ID) },
  ];

  it.each(otherWrites)('reports Save-Outcome: unknown on $name as well', async ({ call }) => {
    stub.mockResolvedValueOnce(
      problem(503, 'database_unavailable', DETAIL.outcomeUnknown, undefined, { 'Save-Outcome': 'unknown' }),
    );

    const error = await failureOf(call(client));

    expect(error.saveOutcomeUnknown).toBe(true);
    expect(isUncertainSave(error)).toBe(true);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  // With redirect: 'error', fetch rejects with the same TypeError as a refused connection, so a redirected create POST stays uncertain.
  const transportFailures: { name: string; rejection: Error }[] = [
    { name: 'a refused connection or a rejected redirect', rejection: new TypeError('Failed to fetch') },
    { name: 'an aborted request', rejection: new DOMException('The operation was aborted.', 'AbortError') },
  ];

  it.each(transportFailures)('maps $name to a network failure', async ({ rejection }) => {
    stub.mockRejectedValueOnce(rejection);

    const error = await failureOf(client.createRecord(1, saveBody));

    expectApiError(error, {
      status: 0,
      code: 'network_error',
      detail: NETWORK_DETAIL,
      errors: null,
      network: true,
      saveOutcomeUnknown: false,
    });
    expect(error.cause).toBe(rejection);
    expect(isUncertainSave(error)).toBe(true);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  const redirectFailures: { name: string; call: (target: Api) => Promise<unknown> }[] = [
    { name: 'updateRecord', call: (target) => target.updateRecord(1, RECORD_ID, saveBody) },
    { name: 'deleteRecord', call: (target) => target.deleteRecord(1, RECORD_ID) },
    { name: 'runFieldEvent', call: (target) => target.runFieldEvent(1, fieldEventBody) },
  ];

  it.each(redirectFailures)('maps a rejected redirect on $name to a network failure without resending', async ({ call }) => {
    const rejection = new TypeError('Failed to fetch');
    stub.mockRejectedValueOnce(rejection);

    const error = await failureOf(call(client));

    expect(stub).toHaveBeenCalledTimes(1);
    const sent = stub.mock.lastCall?.[0];
    expect(sent?.mode).toBe('same-origin');
    expect(sent?.redirect).toBe('error');
    expectApiError(error, {
      status: 0,
      code: 'network_error',
      detail: NETWORK_DETAIL,
      errors: null,
      network: true,
      saveOutcomeUnknown: false,
    });
    expect(error.cause).toBe(rejection);
  });

  const notApiErrors: { name: string; value: unknown }[] = [
    { name: 'a plain Error', value: new Error('x') },
    { name: 'null', value: null },
    { name: 'undefined', value: undefined },
    { name: 'a look-alike object', value: { network: true, saveOutcomeUnknown: true, status: 0 } },
  ];

  it.each(notApiErrors)('isUncertainSave is false for $name', ({ value }) => {
    expect(isUncertainSave(value)).toBe(false);
  });

  const constructed: { name: string; error: ApiError; expected: boolean }[] = [
    {
      name: 'no response',
      error: new ApiError({ status: 0, code: 'network_error', detail: NETWORK_DETAIL, network: true }),
      expected: true,
    },
    {
      name: 'an unconfirmed commit',
      error: new ApiError({
        status: 503,
        code: 'database_unavailable',
        detail: DETAIL.outcomeUnknown,
        saveOutcomeUnknown: true,
      }),
      expected: true,
    },
    {
      name: 'an unreadable 201',
      error: new ApiError({ status: 201, code: 'unexpected_response', detail: UNEXPECTED_DETAIL }),
      expected: true,
    },
    {
      name: 'a rejected 409',
      error: new ApiError({ status: 409, code: 'record_deleted', detail: DETAIL.recordDeleted }),
      expected: false,
    },
  ];

  it.each(constructed)('isUncertainSave of an ApiError for $name is $expected', ({ error, expected }) => {
    expect(isUncertainSave(error)).toBe(expected);
  });

  it('defaults an ApiError to no errors, a known outcome, a response and no cause', () => {
    const error = new ApiError({ status: 500, code: 'internal_error', detail: DETAIL.internalError });

    expectApiError(error, {
      status: 500,
      code: 'internal_error',
      detail: DETAIL.internalError,
      errors: null,
      network: false,
      saveOutcomeUnknown: false,
    });
    expect(Object.hasOwn(error, 'cause')).toBe(false);
  });
});

describe('unexpected responses', () => {
  const nonProblemBodies: { name: string; respond: () => Response; status: number }[] = [
    { name: 'an HTML gateway page', respond: () => text(502, '<html>Bad gateway</html>', 'text/html'), status: 502 },
    { name: 'JSON without code', respond: () => json(500, { message: 'x' }), status: 500 },
    {
      name: 'a problem with an empty code',
      respond: () => problemResponse(500, problemBody(500, '', DETAIL.internalError)),
      status: 500,
    },
    {
      name: 'a problem without detail',
      respond: () => problemResponse(400, { type: 'about:blank', title: 'Bad Request', status: 400, code: 'bad_request' }),
      status: 400,
    },
    { name: 'a JSON array', respond: () => json(503, []), status: 503 },
    { name: 'an empty body', respond: () => new Response('', { status: 404 }), status: 404 },
  ];

  it.each(nonProblemBodies)('maps $name to unexpected_response', async ({ respond, status }) => {
    stub.mockResolvedValueOnce(respond());

    const error = await failureOf(client.getRecord(1, RECORD_ID));

    expectApiError(error, {
      status,
      code: 'unexpected_response',
      detail: UNEXPECTED_DETAIL,
      errors: null,
      network: false,
      saveOutcomeUnknown: false,
    });
    expect(isUncertainSave(error)).toBe(false);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  it('keeps Save-Outcome: unknown on a 503 that is not a problem body', async () => {
    stub.mockResolvedValueOnce(text(503, 'Service Unavailable', 'text/plain', { 'Save-Outcome': 'unknown' }));

    const error = await failureOf(client.createRecord(1, saveBody));

    expectApiError(error, {
      status: 503,
      code: 'unexpected_response',
      detail: UNEXPECTED_DETAIL,
      errors: null,
      network: false,
      saveOutcomeUnknown: true,
    });
    expect(isUncertainSave(error)).toBe(true);
  });

  const unreadableSuccesses: { name: string; call: (target: Api) => Promise<unknown>; respond: () => Response; status: number }[] = [
    {
      name: 'a 200 whose JSON body does not parse',
      call: (target) => target.listForms(),
      respond: () => text(200, 'not json', 'application/json'),
      status: 200,
    },
    {
      name: 'a 201 whose JSON body does not parse',
      call: (target) => target.createRecord(1, saveBody),
      respond: () => text(201, 'not json', 'application/json'),
      status: 201,
    },
    {
      name: 'a 201 with a JSON null body',
      call: (target) => target.createRecord(1, saveBody),
      respond: () => json(201, null),
      status: 201,
    },
    {
      name: 'a 201 with an empty body',
      call: (target) => target.createRecord(1, saveBody),
      respond: () => text(201, '', 'application/json'),
      status: 201,
    },
    {
      name: 'a 204 where a record was due',
      call: (target) => target.createRecord(1, saveBody),
      respond: noContent,
      status: 204,
    },
  ];

  // The client cannot rule out a write after an unreadable success, so it reports the save outcome as uncertain.
  it.each(unreadableSuccesses)('maps $name to unexpected_response', async ({ call, respond, status }) => {
    stub.mockResolvedValueOnce(respond());

    const error = await failureOf(call(client));

    expectApiError(error, {
      status,
      code: 'unexpected_response',
      detail: UNEXPECTED_DETAIL,
      errors: null,
      network: false,
      saveOutcomeUnknown: false,
    });
    expect(isUncertainSave(error)).toBe(true);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  const wrongShapes: { name: string; call: (target: Api) => Promise<unknown>; body: unknown; status?: number }[] = [
    { name: 'listForms with an invalid summary', call: (target) => target.listForms(), body: [{ ...forms[0], pageCount: '1' }] },
    { name: 'getForm without a permission', call: (target) => target.getForm(2), body: { ...form, canInsert: undefined } },
    {
      name: 'getForm with an invalid nested field', call: (target) => target.getForm(2),
      body: { ...form, pages: [{ ...form.pages[0], fields: [{ ...form.pages[0].fields[0], validation: null }] }] },
    },
    {
      name: 'listRecords with an invalid row', call: (target) => target.listRecords(1),
      body: { ...list, items: [{ ...list.items[0], values: [] }] },
    },
    { name: 'countRecords with a string count', call: (target) => target.countRecords(1, true), body: { count: '359' } },
    {
      name: 'countRecords with a count below int32', call: (target) => target.countRecords(1, true),
      body: { count: -2_147_483_649 },
    },
    {
      name: 'getRecordAt without a position', call: (target) => target.getRecordAt(1, 1, true),
      body: { ...record, position: undefined },
    },
    {
      name: 'getRecord with a non-scalar own value', call: (target) => target.getRecord(1, RECORD_ID),
      body: { ...record, values: { Name: {} } },
    },
    { name: 'createRecord with {}', call: (target) => target.createRecord(1, saveBody), body: {}, status: 201 },
    {
      name: 'createRecord without values', call: (target) => target.createRecord(1, saveBody),
      body: { ...record, values: undefined }, status: 201,
    },
    {
      name: 'createRecord with a wrong recStatus', call: (target) => target.createRecord(1, saveBody),
      body: { ...record, recStatus: 2 }, status: 201,
    },
    {
      name: 'updateRecord with an invalid id', call: (target) => target.updateRecord(1, RECORD_ID, saveBody),
      body: { ...record, globalRecordId: 12 },
    },
    {
      name: 'searchRecords with an invalid result', call: (target) => target.searchRecords(1, searchBody),
      body: { ...searchResponse, items: list.items },
    },
    {
      name: 'runFieldEvent with an invalid enabled list', call: (target) => target.runFieldEvent(1, fieldEventBody),
      body: { ...fieldEventResponse, enabled: [1] },
    },
    {
      name: 'runFieldEvent with a non-scalar assignment', call: (target) => target.runFieldEvent(1, fieldEventBody),
      body: { ...fieldEventResponse, assigned: { Age: [] } },
    },
    {
      name: 'runFieldEvent with an invalid dialog', call: (target) => target.runFieldEvent(1, fieldEventBody),
      body: { ...fieldEventResponse, dialogs: [{ message: 'Look.', title: false }] },
    },
    {
      name: 'runFieldEvent with invalid diagnostic severity', call: (target) => target.runFieldEvent(1, fieldEventBody),
      body: { ...fieldEventResponse, diagnostics: [{ ...form.unsupportedCheckCode[0], severity: 'fatal' }] },
    },
    { name: 'health with an invalid status', call: (target) => target.health(), body: { status: 'unknown' } },
  ];

  it.each(wrongShapes)('maps valid JSON of the wrong shape from $name to unexpected_response', async ({ call, body, status = 200 }) => {
    stub.mockResolvedValueOnce(json(status, body));

    const error = await failureOf(call(client));

    expect(error).toMatchObject({ status, code: 'unexpected_response', network: false });
    if (status === 201) {
      expect(isUncertainSave(error)).toBe(true);
    }
  });

  it.each([
    { name: 'a blank id', fields: { globalRecordId: '' } },
    { name: 'a whitespace-only id', fields: { globalRecordId: ' \t\n' } },
    { name: 'a fractional unique key', fields: { uniqueKey: 12.5 } },
    { name: 'a fractional position', fields: { position: 12.5 } },
    { name: 'a count above int32', fields: { count: 2_147_483_648 } },
  ])('treats a 201 create with $name as uncertain', async ({ fields }) => {
    stub.mockResolvedValueOnce(json(201, { ...record, ...fields }));

    const error = await failureOf(client.createRecord(1, saveBody));

    expect(error).toMatchObject({ status: 201, code: 'unexpected_response', network: false });
    expect(isUncertainSave(error)).toBe(true);
    expect(stub).toHaveBeenCalledTimes(1);
  });

  it('keeps the parse failure as the cause of an unreadable success', async () => {
    stub.mockResolvedValueOnce(text(200, 'not json', 'application/json'));

    const error = await failureOf(client.listForms());

    expect(error.cause).toBeInstanceOf(SyntaxError);
  });

  const unusableHealth: { name: string; respond: () => Response; status: number; code: string; detail: string }[] = [
    {
      name: 'a text/plain 503',
      respond: () => text(503, 'Service Unavailable', 'text/plain'),
      status: 503,
      code: 'unexpected_response',
      detail: UNEXPECTED_DETAIL,
    },
    {
      name: 'a 503 whose status member is not a string',
      respond: () => json(503, { status: 503 }),
      status: 503,
      code: 'unexpected_response',
      detail: UNEXPECTED_DETAIL,
    },
    {
      name: 'a 500 problem',
      respond: () => problem(500, 'internal_error', DETAIL.internalError),
      status: 500,
      code: 'internal_error',
      detail: DETAIL.internalError,
    },
  ];

  it.each(unusableHealth)('rejects health() answered with $name', async ({ respond, status, code, detail }) => {
    stub.mockResolvedValueOnce(respond());

    const error = await failureOf(client.health());

    expectApiError(error, { status, code, detail, errors: null, network: false, saveOutcomeUnknown: false });
  });
});

describe('read cancellation', () => {
  const reads: { name: keyof Api; call: (options: RequestOptions) => Promise<unknown> }[] = [
    { name: 'listForms', call: (options) => api.listForms(options) },
    { name: 'getForm', call: (options) => api.getForm(1, options) },
    { name: 'listRecords', call: (options) => api.listRecords(1, undefined, options) },
    { name: 'countRecords', call: (options) => api.countRecords(1, true, options) },
    { name: 'getRecordAt', call: (options) => api.getRecordAt(1, 1, true, options) },
    { name: 'getRecord', call: (options) => api.getRecord(1, RECORD_ID, options) },
    { name: 'searchRecords', call: (options) => api.searchRecords(1, searchBody, options) },
    { name: 'runFieldEvent', call: (options) => api.runFieldEvent(1, fieldEventBody, options) },
    { name: 'health', call: (options) => api.health(options) },
  ];

  it.each(reads)('$name forwards cancellation through the shared API to a pending fetch', async ({ call }) => {
    configureApi({ baseUrl: BASE, fetch: stub });
    stub.mockImplementationOnce(({ signal }) => new Promise((_, reject) => {
      signal.addEventListener('abort', () => reject(signal.reason), { once: true });
    }));
    const controller = new AbortController();
    const rejected = failureOf(call({ signal: controller.signal }));
    const sent = stub.mock.lastCall?.[0];
    expect(sent?.signal.aborted).toBe(false);

    controller.abort();

    expect(sent?.signal.aborted).toBe(true);
    expect(await rejected).toMatchObject({ status: 0, code: 'network_error', network: true });
  });

  it('does not offer cancellation options on writes', () => {
    expectTypeOf<Parameters<Api['createRecord']>>().toEqualTypeOf<[number, SaveRequest]>();
    expectTypeOf<Parameters<Api['updateRecord']>>().toEqualTypeOf<[number, string, SaveRequest]>();
    expectTypeOf<Parameters<Api['deleteRecord']>>().toEqualTypeOf<[number, string]>();
  });
});

describe('the shared api', () => {
  it.each(routes)('forwards $name to the configured client', async (route) => {
    const other = vi.fn<FetchLike>().mockResolvedValueOnce(route.respond());
    configureApi({ baseUrl: BASE, fetch: other });

    await expect(route.call(api)).resolves.toStrictEqual(route.result);

    expect(other).toHaveBeenCalledTimes(1);
    expect(stub).not.toHaveBeenCalled();
    expectSent(await lastRequest(other), route);
  });

  it('sends to the configured base URL and transport', async () => {
    const other = vi.fn<FetchLike>().mockResolvedValueOnce(json(200, forms));
    configureApi({ baseUrl: BASE, fetch: other });

    await expect(api.listForms()).resolves.toStrictEqual(forms);

    expect(other).toHaveBeenCalledTimes(1);
    expect(other.mock.lastCall?.[0].url).toBe('http://api.test/api/forms');
  });

  it('returns to the same-origin client after resetApi', async () => {
    const other = vi.fn<FetchLike>().mockImplementation(() => Promise.resolve(json(200, forms)));
    const network = vi.spyOn(globalThis, 'fetch').mockRejectedValue(new TypeError('no network in tests'));
    configureApi({ baseUrl: BASE, fetch: other });
    await api.listForms();

    resetApi();

    // Outside a browser the relative same-origin URL is rejected while the request is built, before any
    // transport runs, and that programming error propagates unchanged rather than as a network failure.
    const outcome = api.listForms();
    await expect(outcome).rejects.toThrow();
    await expect(outcome).rejects.not.toBeInstanceOf(ApiError);
    expect(other).toHaveBeenCalledTimes(1);
    expect(network).not.toHaveBeenCalled();
  });

  it('keeps one frozen object reference across configureApi and resetApi', () => {
    const shared = api;

    configureApi({ baseUrl: BASE, fetch: stub });
    expect(api).toBe(shared);
    resetApi();
    expect(api).toBe(shared);
    expect(Object.isFrozen(api)).toBe(true);
  });
});

describe('Vite loopback proxy', () => {
  type Host = string | boolean | undefined;
  type Options = {
    host?: Host;
    port?: number;
    middlewareMode?: boolean;
    ws?: boolean;
    hmr?: false | { port?: number; host?: string; server?: object };
  };
  type ProxyRequest = { socket: { remoteAddress?: string }; headers: { host?: string } };
  type ProxyResponse = {
    statusCode: number;
    setHeader: (name: string, value: string) => void;
    end: (body: string) => void;
  };
  type Middleware = (req: ProxyRequest, res: ProxyResponse, next: () => void) => void;
  type Server = {
    config: { server: Options; preview: Options };
    middlewares: { use: (middleware: Middleware) => void };
  };
  type Hook = (server: Server) => void;
  type Plugin = { name: string; configureServer?: Hook; configurePreviewServer?: Hook };
  type ConfigModule = {
    default: {
      plugins: Plugin[];
      server: Options & { proxy: Record<string, { target: string }> };
      preview?: Options;
    };
  };
  type Mode = 'server' | 'preview';

  const loopbackHosts = ['127.0.0.1', '::1'];
  const rejectedHosts = [undefined, false, true, 'localhost', '', '0.0.0.0', '::', '192.168.1.10', 'example.test'];
  const listenerError = (option: string) =>
    `Invalid ${option}: Vite listens on 127.0.0.1 or ::1 only because it forwards /api and /health to the loopback-only API.`;

  let config: ConfigModule['default'];
  beforeAll(async () => {
    // In jsdom, Node's TextEncoder returns bytes from a different realm than
    // Uint8Array. esbuild checks that the realms match when Vite is imported.
    const originalTextEncoder = globalThis.TextEncoder;
    globalThis.TextEncoder = class extends originalTextEncoder {
      override encode(input?: string) {
        return new Uint8Array(super.encode(input));
      }
    };
    try {
      ({ default: config } = await vi.importActual<ConfigModule>('../../vite.config.js'));
    } finally {
      globalThis.TextEncoder = originalTextEncoder;
    }
  });

  function fakeServer(mode: Mode, options: Options = {}) {
    const use = vi.fn<Server['middlewares']['use']>();
    const resolvedOptions = { host: '127.0.0.1', ...options };
    return { config: { server: {}, preview: {}, [mode]: resolvedOptions }, middlewares: { use } };
  }

  function configure(mode: Mode, server: Server) {
    const [plugin] = config.plugins;
    const hook = mode === 'server' ? plugin?.configureServer : plugin?.configurePreviewServer;
    if (plugin?.name !== 'loopback-only-dev-server' || !hook) {
      throw new Error('Expected the loopback guard as the first Vite plugin');
    }
    hook(server);
  }

  function request(mode: Mode, remoteAddress: string | undefined, host: string | undefined) {
    const server = fakeServer(mode);
    configure(mode, server);
    const [[guard]] = server.middlewares.use.mock.calls;
    const res = { statusCode: 200, setHeader: vi.fn(), end: vi.fn() };
    const next = vi.fn();
    guard({ socket: { remoteAddress }, headers: host === undefined ? {} : { host } }, res, next);
    return { res, next };
  }

  it('defaults to IPv4 loopback and lets preview inherit the host', () => {
    expect(config.server.host).toBe('127.0.0.1');
    expect(config.preview?.host).toBeUndefined();
  });

  describe.each(['server', 'preview'] as const)('%s loopback guard', (mode) => {
    it.each(rejectedHosts)('refuses bind host %j before registering middleware', (host) => {
      const server = fakeServer(mode, { host });
      expect(() => configure(mode, server)).toThrow(new Error(listenerError(`${mode}.host`)));
      expect(server.middlewares.use).not.toHaveBeenCalled();
    });

    it.each(loopbackHosts)('installs the guard for bind host %j', (host) => {
      const server = fakeServer(mode, { host });
      configure(mode, server);
      expect(server.middlewares.use).toHaveBeenCalledTimes(1);
      expect(server.middlewares.use.mock.lastCall?.[0]).toBeTypeOf('function');
    });

    it.each([
      ['192.168.1.20', 'localhost:5173'],
      [undefined, 'localhost:5173'],
      ['::ffff:192.168.1.20', 'localhost:5173'],
      ['127.0.0.1', '192.168.1.10:5173'],
      ['127.0.0.1', '0.0.0.0:5173'],
      ['127.0.0.1', 'example.test'],
      ['127.0.0.1', undefined],
      ['127.0.0.1', 'localhost:'],
      ['127.0.0.1', 'localhost:5173, example.test'],
      ['127.0.0.1', 'localhost.'],
      ['127.0.0.1', '127.0.0.2:5173'],
      ['::1', '::1'],
      ['::1', '[::]:5173'],
    ])('denies peer %j with authority %j', (remoteAddress, host) => {
      const { res, next } = request(mode, remoteAddress, host);
      expect(res.statusCode).toBe(403);
      expect(res.setHeader.mock.calls).toEqual([['Content-Type', 'text/plain; charset=utf-8']]);
      expect(res.end.mock.calls).toEqual([['Forbidden: this server only accepts loopback requests.']]);
      expect(next).not.toHaveBeenCalled();
    });

    it.each([
      ['127.0.0.1', 'localhost:5173'],
      ['127.0.0.1', '127.0.0.1:5173'],
      ['::1', '[::1]:5173'],
      ['::ffff:127.0.0.1', 'LOCALHOST:5173'],
      ['127.7.8.9', 'localhost'],
      ['::ffff:127.7.8.9', '127.0.0.1'],
      ['::1', '[::1]'],
    ])('passes peer %j with authority %j without writing a response', (remoteAddress, host) => {
      const { res, next } = request(mode, remoteAddress, host);
      expect(next.mock.calls).toEqual([[]]);
      expect(res.statusCode).toBe(200);
      expect(res.setHeader).not.toHaveBeenCalled();
      expect(res.end).not.toHaveBeenCalled();
    });
  });

  describe('dev HMR listener', () => {
    it.each([
      { port: 5173, hmr: { port: 5174 } },
      { port: 5173, hmr: { port: 5174, host: '0.0.0.0' } },
      { port: 5173, hmr: { port: 5174, host: 'localhost' } },
      { middlewareMode: true },
      { middlewareMode: true, port: 5173, hmr: { port: 5173 } },
      { middlewareMode: true, hmr: { host: 'localhost' } },
    ] satisfies Options[])('refuses standalone HMR without a numeric loopback host (%j)', (options) => {
      const server = fakeServer('server', options);
      expect(() => configure('server', server)).toThrow(new Error(listenerError('server.hmr.host')));
      expect(server.middlewares.use).not.toHaveBeenCalled();
    });

    it.each([
      ...loopbackHosts.map((host) => ({ port: 5173, hmr: { port: 5174, host } })),
      ...loopbackHosts.map((host) => ({ middlewareMode: true, hmr: { host } })),
      { port: 5173, hmr: { port: 5173 } },
      { port: 5173, hmr: { port: 0 } },
      { port: 5173, hmr: { port: 5174, server: {} } },
      { middlewareMode: true, ws: false, hmr: false },
    ] satisfies Options[])('allows local, shared, supplied or disabled HMR (%j)', (options) => {
      const server = fakeServer('server', options);
      configure('server', server);
      expect(server.middlewares.use).toHaveBeenCalledTimes(1);
    });
  });

  it('keeps the API and health proxies pointed at IPv4 loopback', () => {
    const { proxy } = config.server;
    expect(proxy['/api'].target).toBe('http://127.0.0.1:5000');
    expect(proxy['^\\/health(?:[?#]|$)'].target).toBe('http://127.0.0.1:5000');
  });
});
