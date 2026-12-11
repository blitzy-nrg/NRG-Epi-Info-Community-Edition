import createClient from 'openapi-fetch';
import type { paths } from './schema';
import type {
  CountResponse,
  Diagnostic,
  FieldDef,
  FieldEventRequest,
  FieldEventResponse,
  FormDefinitionWithPermissions,
  FormSummary,
  ListResponse,
  PageDef,
  RecordDto,
  RecordSummary,
  SaveRequest,
  Scalar,
  SearchRequest,
  SearchResponse,
  SearchResult,
  Values,
} from './contract';

/** The transport every request goes through; one parameter, as openapi-fetch calls it. */
export type FetchLike = (request: Request) => Promise<Response>;

/** Where and how a client built by {@link createApi} sends its requests. */
export type ApiOptions = {
  /**
   * Prefix of every request URL; `''` gives relative URLs. In a browser, an absolute base must match the page's origin.
   * Requests use `mode: 'same-origin'` and `redirect: 'error'`; a rejected redirect is a transport failure.
   */
  baseUrl: string;
  /** Replaces `globalThis.fetch`, which is otherwise looked up on every call. */
  fetch?: FetchLike;
};

/** Allows a caller to abandon a read without interrupting a write. */
export type RequestOptions = { signal?: AbortSignal };

/** The optional query of `GET /api/forms/{viewId}/records`; an undefined member is not sent. */
export type ListRecordsQuery = { q?: string; includeDeleted?: boolean; page?: number; pageSize?: number };

/** The plain JSON body of `GET /health`: `{"status":"healthy"}` or `{"status":"unhealthy"}`. */
export type HealthStatus = { status: string };

/**
 * One function per API endpoint. Each resolves with the success body and rejects only with an
 * {@link ApiError}, except for a programming error raised before any request is sent.
 */
export type Api = {
  /** `GET /api/forms`. */
  listForms: (options?: RequestOptions) => Promise<FormSummary[]>;
  /** `GET /api/forms/{viewId}`, with the form's insert and update permissions. */
  getForm: (viewId: number, options?: RequestOptions) => Promise<FormDefinitionWithPermissions>;
  /** `GET /api/forms/{viewId}/records`, sending only the query members that are defined. */
  listRecords: (viewId: number, query?: ListRecordsQuery, options?: RequestOptions) => Promise<ListResponse>;
  /** `GET /api/forms/{viewId}/records/count`; `includeDeleted` is always sent. */
  countRecords: (viewId: number, includeDeleted: boolean, options?: RequestOptions) => Promise<CountResponse>;
  /** `GET /api/forms/{viewId}/records/at/{position}`; `position` is 1-based. */
  getRecordAt: (viewId: number, position: number, includeDeleted: boolean, options?: RequestOptions) => Promise<RecordDto>;
  /** `GET /api/forms/{viewId}/records/{globalRecordId}`, a deleted record included. */
  getRecord: (viewId: number, globalRecordId: string, options?: RequestOptions) => Promise<RecordDto>;
  /** `POST /api/forms/{viewId}/records`; resolves with the 201 body. */
  createRecord: (viewId: number, body: SaveRequest) => Promise<RecordDto>;
  /** `PUT /api/forms/{viewId}/records/{globalRecordId}`. */
  updateRecord: (viewId: number, globalRecordId: string, body: SaveRequest) => Promise<RecordDto>;
  /** `DELETE /api/forms/{viewId}/records/{globalRecordId}`; any 2xx resolves `undefined`. */
  deleteRecord: (viewId: number, globalRecordId: string) => Promise<void>;
  /** `POST /api/forms/{viewId}/records/search`. */
  searchRecords: (viewId: number, body: SearchRequest, options?: RequestOptions) => Promise<SearchResponse>;
  /** `POST /api/forms/{viewId}/checkcode/field-event`. */
  runFieldEvent: (viewId: number, body: FieldEventRequest, options?: RequestOptions) => Promise<FieldEventResponse>;
  /** `GET /health`; resolves for the 200 and for the 503 `{status}` body alike. */
  health: (options?: RequestOptions) => Promise<HealthStatus>;
};

const NETWORK_ERROR = 'network_error';
const UNEXPECTED_RESPONSE = 'unexpected_response';
const NETWORK_DETAIL = 'The server could not be reached. Check the connection and try again.';
const UNEXPECTED_DETAIL = 'The server returned an unexpected response.';

/** The members of an {@link ApiError}; the optional ones default to `null`, `false` and no cause. */
type ApiErrorInit = {
  status: number;
  code: string;
  detail: string;
  errors?: { [key: string]: string[] } | null;
  saveOutcomeUnknown?: boolean;
  network?: boolean;
  cause?: unknown;
};

/**
 * A failed API call, reduced to the facts the screens decide on. It never decides what the user sees or
 * whether a request is repeated.
 */
export class ApiError extends Error {
  /** The HTTP status, or 0 when no response arrived. */
  readonly status: number;
  /**
   * The problem body's `code`; `network_error` when no response arrived; `unexpected_response` when a
   * response arrived without a usable problem body, or a 2xx body was unusable.
   */
  readonly code: string;
  /** The problem body's fixed `detail` sentence, or this client's own sentence for the two codes above. */
  readonly detail: string;
  /** The 400 problem's field or member messages, keyed as the API sends them; `null` when there are none. */
  readonly errors: { [key: string]: string[] } | null;
  /** The response carried `Save-Outcome: unknown`: the database did not confirm the write. */
  readonly saveOutcomeUnknown: boolean;
  /** `fetch` rejected, an aborted request included, so no response arrived. */
  readonly network: boolean;

  constructor(init: ApiErrorInit) {
    // Without a cause no options are passed, so the error carries no own `cause` member at all.
    super(init.detail, init.cause === undefined ? undefined : { cause: init.cause });
    this.name = 'ApiError';
    this.status = init.status;
    this.code = init.code;
    this.detail = init.detail;
    this.errors = init.errors ?? null;
    this.saveOutcomeUnknown = init.saveOutcomeUnknown ?? false;
    this.network = init.network ?? false;
  }
}

/**
 * Whether a failed save may nevertheless have been written: no response arrived, the database did not
 * confirm the commit, or the server answered with a 2xx status and an unusable body.
 */
export function isUncertainSave(error: unknown): boolean {
  // A 2xx with an unusable body, no response, or a 503 with `Save-Outcome: unknown` leaves the write uncertain.
  // Retry must not replay the create POST: the record may already exist.
  // A 400, 403, 404, 409, 413 or 415 rejects the create before any write, so there is no Retry.
  // A 500 or a 503 without `Save-Outcome: unknown` follows a rollback, so Retry resends the same POST.
  return error instanceof ApiError && (error.network || error.saveOutcomeUnknown || isSuccessStatus(error.status));
}

function isSuccessStatus(status: number): boolean {
  return status >= 200 && status <= 299;
}

type JsonObject = { readonly [key: string]: unknown };
type ProblemBody = JsonObject & { readonly code: string; readonly detail: string };

function isJsonObject(value: unknown): value is JsonObject {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

/** A problem body `{type, title, status, detail, code, errors?}`; only `code` and `detail` are relied on. */
function isProblemBody(value: unknown): value is ProblemBody {
  if (!isJsonObject(value)) {
    return false;
  }
  const { code, detail } = value;
  return typeof code === 'string' && code !== '' && typeof detail === 'string';
}

function isMessageList(entry: [string, unknown]): entry is [string, string[]] {
  const messages = entry[1];
  return Array.isArray(messages) && messages.every((message) => typeof message === 'string');
}

function readErrors(value: unknown): { [key: string]: string[] } | null {
  if (!isJsonObject(value)) {
    return null;
  }
  // Object.fromEntries defines each key as an own member, so a key such as `__proto__` stays a field name
  // instead of replacing the map's prototype.
  return Object.fromEntries(
    Object.entries(value)
      .filter(isMessageList)
      .map(([key, messages]) => [key, [...messages]]),
  );
}

// No `u` flag: the `i` flag then folds ASCII letters only, which is the comparison the header needs.
const UNKNOWN_SAVE_OUTCOME = /^unknown$/i;

function hasUnknownSaveOutcome(response: Response): boolean {
  const value = response.headers.get('Save-Outcome');
  return value !== null && UNKNOWN_SAVE_OUTCOME.test(value.trim());
}

function unexpectedResponse(response: Response, cause?: unknown): ApiError {
  return new ApiError({
    status: response.status,
    code: UNEXPECTED_RESPONSE,
    detail: UNEXPECTED_DETAIL,
    saveOutcomeUnknown: hasUnknownSaveOutcome(response),
    cause,
  });
}

/** Maps a non-2xx response; `body` is whatever openapi-fetch read: parsed JSON, raw text or `undefined`. */
function failure(response: Response, body: unknown): ApiError {
  if (!isProblemBody(body)) {
    return unexpectedResponse(response);
  }
  return new ApiError({
    status: response.status,
    code: body.code,
    detail: body.detail,
    errors: readErrors(body.errors),
    saveOutcomeUnknown: hasUnknownSaveOutcome(response),
  });
}

/** The shape every openapi-fetch result has, whichever branch of its union it is. */
type Outcome = { data?: unknown; error?: unknown; response: Response };

/**
 * Runs one openapi-fetch call through a transport that tells "no response" apart from "a response that
 * could not be used".
 */
async function send<R extends Outcome>(base: FetchLike, invoke: (fetch: FetchLike) => Promise<R>): Promise<R> {
  // A holder rather than a captured `let`, so the check after the call sees the closure's assignment.
  const seen: { response?: Response } = {};
  const transport: FetchLike = async (request) => {
    let response: Response;
    try {
      response = await base(request);
    } catch (cause) {
      throw new ApiError({ status: 0, code: NETWORK_ERROR, detail: NETWORK_DETAIL, network: true, cause });
    }
    seen.response = response;
    return response;
  };

  try {
    return await invoke(transport);
  } catch (caught) {
    // Before any response, the failure is the caller's (for example a relative URL that Request rejects
    // outside a browser), so it propagates unchanged rather than posing as a network failure.
    if (caught instanceof ApiError || seen.response === undefined) {
      throw caught;
    }
    throw unexpectedResponse(seen.response, caught);
  }
}

type Guard<T> = (value: unknown) => value is T;

function isArrayOf<T>(value: unknown, accepts: Guard<T>): value is T[] {
  return Array.isArray(value) && value.every(accepts);
}

function isNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

function isInt32(value: unknown): value is number {
  return typeof value === 'number' && Number.isInteger(value) && value >= -2_147_483_648 && value <= 2_147_483_647;
}

function isString(value: unknown): value is string {
  return typeof value === 'string';
}

function isStringOrNumber(value: unknown): value is string | number {
  return isString(value) || isNumber(value);
}

function isScalar(value: unknown): value is Scalar {
  return value === null || typeof value === 'boolean' || isStringOrNumber(value);
}

function isValues(value: unknown): value is Values {
  return isJsonObject(value) && Object.values(value).every(isScalar);
}

function isRecordSummary(value: unknown): value is RecordSummary {
  return isJsonObject(value) && isString(value.globalRecordId) && isInt32(value.uniqueKey)
    && (value.recStatus === 0 || value.recStatus === 1) && isValues(value.values);
}

function isSearchResult(value: unknown): value is SearchResult {
  return isJsonObject(value) && isInt32(value.position) && isRecordSummary(value);
}

function isRecord(value: unknown): value is RecordDto {
  return isJsonObject(value) && isInt32(value.count) && isSearchResult(value) && value.globalRecordId.trim() !== '';
}

function isListResponse(value: unknown): value is ListResponse {
  return isJsonObject(value) && isArrayOf(value.items, isRecordSummary)
    && isInt32(value.total) && isInt32(value.page) && isInt32(value.pageSize);
}

function isCountResponse(value: unknown): value is CountResponse {
  return isJsonObject(value) && isInt32(value.count);
}

function isSearchResponse(value: unknown): value is SearchResponse {
  return isJsonObject(value) && isArrayOf(value.items, isSearchResult)
    && isInt32(value.total) && typeof value.truncated === 'boolean';
}

function isDiagnostic(value: unknown): value is Diagnostic {
  if (!isJsonObject(value)) {
    return false;
  }
  const { severity, form, line, command, message } = value;
  return (severity === 'info' || severity === 'warning' || severity === 'error') && isString(form)
    && (line === null || isInt32(line)) && isString(command) && isString(message);
}

function isDialog(value: unknown): value is FieldEventResponse['dialogs'][number] {
  return isJsonObject(value) && isString(value.message) && (value.title === null || isString(value.title));
}

function isFieldEventResponse(value: unknown): value is FieldEventResponse {
  return isJsonObject(value) && isArrayOf(value.enabled, isString) && isArrayOf(value.disabled, isString)
    && isArrayOf(value.cleared, isString) && isValues(value.assigned)
    && isArrayOf(value.dialogs, isDialog) && isArrayOf(value.diagnostics, isDiagnostic);
}

function isFormSummary(value: unknown): value is FormSummary {
  return isJsonObject(value) && isInt32(value.viewId) && isString(value.name) && isInt32(value.pageCount);
}

function isFormList(value: unknown): value is FormSummary[] {
  return isArrayOf(value, isFormSummary);
}

function isFieldType(value: unknown): value is FieldDef['fieldType'] {
  return value === 'label' || value === 'group' || value === 'text' || value === 'multiline' || value === 'number'
    || value === 'date' || value === 'checkbox' || value === 'option' || value === 'legalValues' || value === 'unsupported';
}

function isValidation(value: unknown): value is FieldDef['validation'] {
  if (!isJsonObject(value)) {
    return false;
  }
  const { required, readOnly, maxLength, lower, upper, pattern } = value;
  return typeof required === 'boolean' && typeof readOnly === 'boolean' && (maxLength === null || isInt32(maxLength))
    && (lower === null || isStringOrNumber(lower)) && (upper === null || isStringOrNumber(upper))
    && (pattern === null || isString(pattern));
}

function isFieldOption(value: unknown): value is NonNullable<FieldDef['options']>[number] {
  return isJsonObject(value) && isStringOrNumber(value.value) && isString(value.label);
}

function isField(value: unknown): value is FieldDef {
  if (!isJsonObject(value)) {
    return false;
  }
  const { name, fieldType, prompt, tabIndex, pageId, unsupported, unsupportedType, validation, options } = value;
  return isString(name) && isFieldType(fieldType) && (prompt === null || isString(prompt))
    && isInt32(tabIndex) && isInt32(pageId) && typeof unsupported === 'boolean'
    && (unsupportedType === null || isString(unsupportedType)) && isValidation(validation)
    && (options === null || isArrayOf(options, isFieldOption));
}

function isPage(value: unknown): value is PageDef {
  return isJsonObject(value) && isInt32(value.pageId) && isString(value.name)
    && isInt32(value.position) && isArrayOf(value.fields, isField);
}

function isForm(value: unknown): value is FormDefinitionWithPermissions {
  return isJsonObject(value) && isInt32(value.viewId) && isString(value.name) && isArrayOf(value.pages, isPage)
    && isArrayOf(value.gridColumns, isString) && isArrayOf(value.unsupportedCheckCode, isDiagnostic)
    && typeof value.canInsert === 'boolean' && typeof value.canUpdate === 'boolean';
}

function isHealthStatus(value: unknown, status: 'healthy' | 'unhealthy'): value is HealthStatus {
  return isJsonObject(value) && value.status === status;
}

function bodyOf<T>(outcome: Outcome, accepts: Guard<T>): T {
  if (!outcome.response.ok) {
    throw failure(outcome.response, outcome.error);
  }
  // Generated types cannot check the server's JSON. Preserve the status if a body cannot be used.
  if (!accepts(outcome.data)) {
    throw unexpectedResponse(outcome.response);
  }
  return outcome.data;
}

/** Builds a client over {@link ApiOptions}; the shared {@link api} delegates to one of these. */
export function createApi(options: ApiOptions): Api {
  // Reject redirects before they can forward save or field-event bodies to another origin.
  // A rejected redirect is a transport failure, so a failed create POST stays uncertain.
  const client = createClient<paths>({ baseUrl: options.baseUrl, mode: 'same-origin', redirect: 'error' });
  const base: FetchLike = options.fetch ?? ((request) => globalThis.fetch(request));

  return {
    async listForms(options) {
      return bodyOf(await send(base, (fetch) => client.GET('/api/forms', { fetch, signal: options?.signal })), isFormList);
    },

    async getForm(viewId, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.GET('/api/forms/{viewId}', { params: { path: { viewId } }, fetch, signal: options?.signal }),
        ),
        isForm,
      );
    },

    async listRecords(viewId, query = {}, options) {
      const { q, includeDeleted, page, pageSize } = query;
      return bodyOf(
        await send(base, (fetch) =>
          client.GET('/api/forms/{viewId}/records', {
            params: { path: { viewId }, query: { q, includeDeleted, page, pageSize } },
            fetch,
            signal: options?.signal,
          }),
        ),
        isListResponse,
      );
    },

    async countRecords(viewId, includeDeleted, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.GET('/api/forms/{viewId}/records/count', {
            params: { path: { viewId }, query: { includeDeleted } },
            fetch,
            signal: options?.signal,
          }),
        ),
        isCountResponse,
      );
    },

    async getRecordAt(viewId, position, includeDeleted, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.GET('/api/forms/{viewId}/records/at/{position}', {
            params: { path: { viewId, position }, query: { includeDeleted } },
            fetch,
            signal: options?.signal,
          }),
        ),
        isRecord,
      );
    },

    async getRecord(viewId, globalRecordId, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.GET('/api/forms/{viewId}/records/{globalRecordId}', {
            params: { path: { viewId, globalRecordId } },
            fetch,
            signal: options?.signal,
          }),
        ),
        isRecord,
      );
    },

    async createRecord(viewId, body) {
      return bodyOf(
        await send(base, (fetch) =>
          client.POST('/api/forms/{viewId}/records', { params: { path: { viewId } }, body, fetch }),
        ),
        isRecord,
      );
    },

    async updateRecord(viewId, globalRecordId, body) {
      return bodyOf(
        await send(base, (fetch) =>
          client.PUT('/api/forms/{viewId}/records/{globalRecordId}', {
            params: { path: { viewId, globalRecordId } },
            body,
            fetch,
          }),
        ),
        isRecord,
      );
    },

    async deleteRecord(viewId, globalRecordId) {
      const outcome = await send(base, (fetch) =>
        client.DELETE('/api/forms/{viewId}/records/{globalRecordId}', {
          params: { path: { viewId, globalRecordId } },
          // Any 2xx is the success: a body, if one ever arrives, is read as text and never interpreted.
          parseAs: 'text',
          fetch,
        }),
      );
      if (!outcome.response.ok) {
        throw failure(outcome.response, outcome.error);
      }
    },

    async searchRecords(viewId, body, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.POST('/api/forms/{viewId}/records/search', {
            params: { path: { viewId } }, body, fetch, signal: options?.signal,
          }),
        ),
        isSearchResponse,
      );
    },

    async runFieldEvent(viewId, body, options) {
      return bodyOf(
        await send(base, (fetch) =>
          client.POST('/api/forms/{viewId}/checkcode/field-event', {
            params: { path: { viewId } }, body, fetch, signal: options?.signal,
          }),
        ),
        isFieldEventResponse,
      );
    },

    async health(options) {
      const outcome = await send(base, (fetch) => client.GET('/health', { fetch, signal: options?.signal }));
      // The one non-2xx that is not a problem: an unhealthy server answers 503 with its plain status body.
      if (outcome.response.status === 503 && isHealthStatus(outcome.error, 'unhealthy')) {
        return { status: outcome.error.status };
      }
      return bodyOf(outcome, (value): value is HealthStatus => isHealthStatus(value, 'healthy'));
    },
  };
}

const sameOrigin = (): Api => createApi({ baseUrl: '' });

let current: Api = sameOrigin();

const delegate: Api = {
  listForms: (options) => current.listForms(options),
  getForm: (viewId, options) => current.getForm(viewId, options),
  listRecords: (viewId, query, options) => current.listRecords(viewId, query, options),
  countRecords: (viewId, includeDeleted, options) => current.countRecords(viewId, includeDeleted, options),
  getRecordAt: (viewId, position, includeDeleted, options) => current.getRecordAt(viewId, position, includeDeleted, options),
  getRecord: (viewId, globalRecordId, options) => current.getRecord(viewId, globalRecordId, options),
  createRecord: (viewId, body) => current.createRecord(viewId, body),
  updateRecord: (viewId, globalRecordId, body) => current.updateRecord(viewId, globalRecordId, body),
  deleteRecord: (viewId, globalRecordId) => current.deleteRecord(viewId, globalRecordId),
  searchRecords: (viewId, body, options) => current.searchRecords(viewId, body, options),
  runFieldEvent: (viewId, body, options) => current.runFieldEvent(viewId, body, options),
  health: (options) => current.health(options),
};

/**
 * The shared client every component, hook and reducer calls. Its reference never changes; each member
 * forwards to the client that {@link configureApi} last installed.
 */
export const api: Api = Object.freeze(delegate);

/** Replaces the client behind {@link api}; tests point it at an absolute base URL and a stub fetch. */
export function configureApi(options: ApiOptions): void {
  current = createApi(options);
}

/** Restores the same-origin client behind {@link api}. */
export function resetApi(): void {
  current = sameOrigin();
}
