import { ApiError, isUncertainSave } from '../api/client';
import type { Api } from '../api/client';
import type { FieldDef, FormDefinition, RecordDto, Scalar, Values } from '../api/contract';
import { isEmptyDraft, validateField } from '../validation/validateField';
import type { FieldDraft } from '../validation/validateField';

// The editor's record navigation and save session: a pure reducer, pure display and permission helpers, DOM-free
// async helpers and a controller that sequences API calls through injected deps. The server computes every ordinal
// (position = the number of rows of the selected set whose UniqueKey is at most the record's, UniqueKey ascending);
// the only ordinal search here is locateRecord's binary search over getRecordAt, which compares uniqueKey values.

/** The displayed ordinal in the selected set, `'new'` on a new record, or null when the ordinal is unknown. */
export type Position = number | 'new' | null;

/** A check-code override of a field's enabled state. */
export type FieldState = 'enabled' | 'disabled';

/** A toolbar move. */
export type Move = 'first' | 'previous' | 'next' | 'last';

/** The request in flight; every command except edit, patchFields, dismissNotice and setIncludeDeleted waits for it. */
export type Busy = 'loading' | 'saving' | 'deleting' | 'checking';

/**
 * What a save validated: the dirty field names it judged and the drafts it judged them by. A field edited while the
 * save was in flight differs from its snapshot draft, so the saved response does not overwrite it.
 */
export type SaveSnapshot = {
  readonly names: readonly string[];
  readonly drafts: Readonly<Record<string, FieldDraft>>;
};

/** The request that Retry reissues. */
export type RetryRequest =
  | { kind: 'mount'; position: number }
  | { kind: 'loadAt'; position: number }
  | { kind: 'open'; id: string; candidate?: number | 'last'; keepDrafts?: boolean }
  /** Refreshes the count shown on a new record. */
  | { kind: 'count' }
  | { kind: 'create'; values: Values; snapshot?: SaveSnapshot }
  | { kind: 'update'; id: string; values: Values; snapshot?: SaveSnapshot }
  | { kind: 'delete'; id: string }
  /** Looks for a create whose outcome is unknown; it never sends a POST. */
  | { kind: 'checkSave' };

/** A failed request the screen shows: 503 or a network failure as the connection banner, any other status as a notice. */
export type PendingError = { error: ApiError; retry: RetryRequest | null };

/** A record that may be the uncertain create, with its ordinal over every record, deleted ones included. */
export type UncertainCandidate = { record: RecordDto; ordinal: number };

/** A create whose outcome is unknown, with the last record before it; `candidates` is null until the first check. */
export type UncertainSave = {
  values: Values;
  baselineCount: number;
  baselineKey: number;
  candidates: readonly UncertainCandidate[] | null;
};

/** Whether the form allows new records and changes to existing ones. */
export type PermissionFlags = { canInsert: boolean; canUpdate: boolean };

export type RecordSessionState = {
  readonly definition: FormDefinition;
  readonly viewId: number;
  /** The record grid's deleted-records toggle; it selects the set that positions and counts are over. */
  readonly includeDeleted: boolean;
  readonly position: Position;
  /** The size of the selected set. */
  readonly count: number;
  /** Null on a new record and before the first load. */
  readonly record: RecordDto | null;
  /** One draft per data field, keyed by stored name. */
  readonly drafts: Readonly<Record<string, FieldDraft>>;
  readonly dirty: ReadonlySet<string>;
  /** Check-code overrides, keyed by stored name. */
  readonly fieldStates: Readonly<Record<string, FieldState>>;
  readonly fieldErrors: Readonly<Record<string, readonly string[]>>;
  /** The action-bar message of a bad_request, empty_record, 413 or 415 rejection. */
  readonly formError: string | null;
  readonly goToError: string | null;
  readonly notice: string | null;
  /** A save was rejected with 409 record_deleted: the record is read-only until another one is loaded. */
  readonly deletedConflict: boolean;
  readonly pendingError: PendingError | null;
  readonly uncertainSave: UncertainSave | null;
  readonly busy: Busy | null;
  /** Incremented on every record load, New and form change; the field-event queue uses it as its session id. */
  readonly loadSeq: number;
  /** The sequence of the latest request; a completion carrying an older sequence is stale and ignored. */
  readonly requestSeq: number;
};

/** The field-event seam: check-code overrides and values, marked dirty so that the next save sends them. */
export type FieldPatch = {
  fieldStates?: Readonly<Record<string, FieldState>>;
  values?: Values;
  markDirty: boolean;
};

// An optional `seq` marks a completion; when it is older than the latest request the action is ignored.
export type RecordSessionAction =
  | { type: 'started'; busy: Busy; seq: number }
  | {
      type: 'recordLoaded';
      seq: number;
      record: RecordDto;
      position: number | null;
      count: number;
      notice: string | null;
      /** Keeps the dirty drafts, the overrides and the session when the same record is relocated. */
      keepDrafts?: boolean;
    }
  | {
      /** A save's response: the record stays in the same field-event session, so the overrides and loadSeq stay. */
      type: 'recordSaved';
      seq: number;
      record: RecordDto;
      position: number | null;
      count: number;
      notice: string | null;
      snapshot: SaveSnapshot;
    }
  | { type: 'enteredNew'; seq: number; count: number; notice?: string | null }
  | { type: 'countLoaded'; count: number; seq?: number }
  | { type: 'goToRejected'; message: string }
  | { type: 'edited'; field: string; draft: FieldDraft }
  | { type: 'localValidationFailed'; errors: Readonly<Record<string, readonly string[]>> }
  /** A rejection with no Retry: 400, 403, 413, 415 and the 404 and 409 codes no recovery handles. */
  | { type: 'requestRejected'; error: ApiError; seq?: number }
  | { type: 'requestFailed'; error: ApiError; retry: RetryRequest | null; seq?: number }
  | { type: 'deletedConflict'; seq?: number }
  | {
      type: 'uncertainSaveDetected';
      error: ApiError;
      values: Values;
      baselineCount: number;
      baselineKey: number;
      seq?: number;
    }
  | { type: 'uncertainChecked'; candidates: readonly UncertainCandidate[]; seq?: number }
  | { type: 'uncertainSaveCleared' }
  | { type: 'includeDeletedChanged'; includeDeleted: boolean }
  | ({ type: 'patchFields' } & FieldPatch)
  | { type: 'noticeShown'; message: string; seq?: number }
  | { type: 'noticeDismissed' }
  | { type: 'unexpectedFailure'; message: string; seq?: number };

export type SessionDeps = Pick<
  Api,
  'countRecords' | 'getRecordAt' | 'getRecord' | 'createRecord' | 'updateRecord' | 'deleteRecord'
>;
export type LocateDeps = Pick<Api, 'getRecord' | 'countRecords' | 'getRecordAt'>;
export type BaselineDeps = Pick<Api, 'countRecords' | 'getRecordAt'>;

export type SessionStore = {
  getState(): RecordSessionState;
  dispatch(action: RecordSessionAction): void;
};

export const DELETED_NOTICE = 'This record has been deleted.';
export const POSITION_CHANGED_NOTICE = "This record's position changed; open it from Records to see its place.";
export const RECORD_GONE_NOTICE = 'This record no longer exists';
export const UNCERTAIN_SAVE_MESSAGE = 'The save may have completed.';
export const UNEXPECTED_ERROR_MESSAGE = 'An unexpected error occurred.';
export const MAX_UNCERTAIN_CANDIDATES = 20;
/** How many times a load whose position vanished is retried at the clamped position before it fails. */
export const MAX_RECOVERY_ATTEMPTS = 3;

export const goToMessage = (count: number): string => `Enter a position from 1 to ${count}.`;

const POSITION_OUT_OF_RANGE = 'position_out_of_range';
const RECORD_NOT_FOUND = 'record_not_found';
const RECORD_DELETED = 'record_deleted';
const VALIDATION_FAILED = 'validation_failed';
const INVALID_CRITERIA = 'invalid_criteria';

// After trimming, only optionally signed decimal digits form a position.
const INTEGER_ENTRY = /^[+-]?\d+$/;

/* ------------------------------------------------------------------ Pure helpers */

/** A data field with the name of its page, which the required message names. */
export type DataField = { field: FieldDef; pageName: string };

/** The outcome of a go-to entry: the clamped position, or the message that rejects the entry. */
export type GoToResult = { position: number } | { message: string };

function isDataField(field: FieldDef): boolean {
  return field.fieldType !== 'label' && field.fieldType !== 'group' && field.fieldType !== 'unsupported';
}

/** Every data field, in page position, then tabIndex, order: the order the definition already holds. */
export function dataFieldsOf(definition: FormDefinition): DataField[] {
  return definition.pages.flatMap((page) =>
    page.fields.filter(isDataField).map((field) => ({ field, pageName: page.name })),
  );
}

/**
 * The control draft of a stored or assigned JSON value. Values arrive typed by the field's column family, so each one
 * is its own draft; a text-family value is kept a string. Null is the empty draft of every field type.
 */
export function draftFromScalar(field: FieldDef, value: Scalar): FieldDraft {
  if (value === null) {
    return null;
  }

  switch (field.fieldType) {
    case 'text':
    case 'multiline':
    case 'legalValues':
      return typeof value === 'string' ? value : String(value);
    default:
      return value;
  }
}

function draftsFrom(definition: FormDefinition, values: Values | null): Readonly<Record<string, FieldDraft>> {
  return Object.fromEntries(
    dataFieldsOf(definition).map(({ field }) => [
      field.name,
      values !== null && Object.hasOwn(values, field.name) ? draftFromScalar(field, values[field.name]) : null,
    ]),
  );
}

function draftOf(drafts: Readonly<Record<string, FieldDraft>>, name: string): FieldDraft {
  return Object.hasOwn(drafts, name) ? drafts[name] : null;
}

/** The state before the first load: unknown position, blank drafts, and busy until mount finishes. */
export function initialSessionState(definition: FormDefinition, includeDeleted = false): RecordSessionState {
  return {
    definition,
    viewId: definition.viewId,
    includeDeleted,
    position: null,
    count: 0,
    record: null,
    drafts: draftsFrom(definition, null),
    dirty: new Set<string>(),
    fieldStates: {},
    fieldErrors: {},
    formError: null,
    goToError: null,
    notice: null,
    deletedConflict: false,
    pendingError: null,
    uncertainSave: null,
    busy: 'loading',
    loadSeq: 0,
    requestSeq: 0,
  };
}

/** Clamps a position to 1..count; callers never pass a count of 0. */
export function clampPosition(p: number, count: number): number {
  return Math.min(Math.max(p, 1), count);
}

function readInteger(text: string): number | null {
  const entry = text.trim();
  return INTEGER_ENTRY.test(entry) ? Number(entry) : null;
}

/**
 * Reads a go-to entry. Only a signed integer is a position, and it is clamped to 1..count; anything else, and every
 * entry while the set is empty, is rejected with the range message. Legacy int.Parse threw on such text and read "*"
 * as the last record; neither is carried.
 */
export function parseGoTo(text: string, count: number): GoToResult {
  const entry = readInteger(text);
  if (entry === null || count < 1) {
    return { message: goToMessage(count) };
  }

  return { position: clampPosition(entry, count) };
}

/** The top bar's position display: "[p] of N", "New of N", or "– of N" (an en dash) for an unknown ordinal. */
export function positionText(state: Pick<RecordSessionState, 'position' | 'count'>): string {
  if (state.position === 'new') {
    return `New of ${state.count}`;
  }

  if (state.position === null) {
    return `\u2013 of ${state.count}`;
  }

  return `[${state.position}] of ${state.count}`;
}

/**
 * Whether a toolbar move is available, after legacy EnableDisableNavigationButtons: nothing moves in an empty set,
 * first and previous stop at 1, next and last stop at N and on a new record, and an unknown ordinal allows only first
 * and last. At 1 of 1 every move is off, where legacy left next and last on.
 */
export function canMove(state: Pick<RecordSessionState, 'position' | 'count'>, move: Move): boolean {
  const { position, count } = state;
  if (count === 0) {
    return false;
  }

  switch (move) {
    case 'first':
      return position !== 1;
    case 'previous':
      return position === 'new' || (typeof position === 'number' && position > 1);
    case 'next':
      return typeof position === 'number' && position < count;
    case 'last':
      return position !== 'new' && position !== count;
  }
}

export function canGoTo(state: Pick<RecordSessionState, 'count'>): boolean {
  return state.count > 0;
}

/**
 * The form's insert and update permissions. They are read structurally, because a definition carries them only
 * where the form response includes them; each defaults to true.
 */
export function permissionsOf(definition: FormDefinition): PermissionFlags {
  const canInsert =
    'canInsert' in definition && typeof definition.canInsert === 'boolean' ? definition.canInsert : true;
  const canUpdate =
    'canUpdate' in definition && typeof definition.canUpdate === 'boolean' ? definition.canUpdate : true;
  return { canInsert, canUpdate };
}

/** A deleted record, or one a save found deleted, is shown read-only. */
export function isRecordReadOnly(state: Pick<RecordSessionState, 'record' | 'deletedConflict'>): boolean {
  return state.record?.recStatus === 0 || state.deletedConflict;
}

/** Read-only fields and read-only records stay disabled whatever check code says. */
export function isFieldEnabled(state: RecordSessionState, field: FieldDef): boolean {
  if (field.validation.readOnly || isRecordReadOnly(state)) {
    return false;
  }

  return !(Object.hasOwn(state.fieldStates, field.name) && state.fieldStates[field.name] === 'disabled');
}

export function canCreate(state: RecordSessionState): boolean {
  return permissionsOf(state.definition).canInsert && state.busy === null;
}

export function canSave(state: RecordSessionState): boolean {
  if (state.busy !== null || state.uncertainSave !== null || isRecordReadOnly(state)) {
    return false;
  }

  const permissions = permissionsOf(state.definition);
  if (state.position === 'new') {
    return permissions.canInsert;
  }

  return state.record !== null && permissions.canUpdate;
}

export function canDelete(state: RecordSessionState): boolean {
  return (
    state.record !== null &&
    state.position !== 'new' &&
    !isRecordReadOnly(state) &&
    permissionsOf(state.definition).canUpdate &&
    state.busy === null
  );
}

export function hasUnsavedChanges(state: Pick<RecordSessionState, 'dirty'>): boolean {
  return state.dirty.size > 0;
}


/* ----------------------------------------------------------------------- Reducer */

function isStale(state: RecordSessionState, seq: number | undefined): boolean {
  return seq !== undefined && seq < state.requestSeq;
}

function withAdded(set: ReadonlySet<string>, names: Iterable<string>): ReadonlySet<string> {
  const next = new Set(set);
  for (const name of names) {
    next.add(name);
  }

  return next;
}

function withoutKeys<T>(record: Readonly<Record<string, T>>, names: ReadonlySet<string>): Readonly<Record<string, T>> {
  return Object.fromEntries(Object.entries(record).filter(([name]) => !names.has(name)));
}

function copyErrors(errors: Readonly<Record<string, readonly string[]>>): Readonly<Record<string, readonly string[]>> {
  return Object.fromEntries(Object.entries(errors).map(([name, messages]) => [name, [...messages]]));
}

// Where a rejection shows: per-field messages under their fields, the form-level detail in the action bar, and every
// other detail as a notice. A validation key that names no data field cannot show under a field, so the form-level
// detail is shown as well.
function rejected(state: RecordSessionState, error: ApiError): RecordSessionState {
  const settled: RecordSessionState = { ...state, busy: null, pendingError: null };
  if (error.status === 400 && (error.code === VALIDATION_FAILED || error.code === INVALID_CRITERIA) && error.errors !== null) {
    const unshown = Object.keys(error.errors).some((name) => !Object.hasOwn(state.drafts, name));
    return { ...settled, fieldErrors: copyErrors(error.errors), formError: unshown ? error.detail : null };
  }

  if (error.status === 400 || error.status === 413 || error.status === 415) {
    return { ...settled, formError: error.detail };
  }

  return { ...settled, notice: error.detail };
}

function loaded(state: RecordSessionState, action: Extract<RecordSessionAction, { type: 'recordLoaded' }>): RecordSessionState {
  const fresh = draftsFrom(state.definition, action.record.values);
  const settled: RecordSessionState = {
    ...state,
    requestSeq: action.seq,
    record: action.record,
    position: action.position,
    count: action.count,
    notice: action.notice,
    formError: null,
    pendingError: null,
    uncertainSave: null,
    deletedConflict: false,
    busy: null,
  };

  const sameRecord = state.record !== null && state.record.globalRecordId === action.record.globalRecordId;
  if (action.keepDrafts === true && sameRecord) {
    // The same record in the same session: unsaved edits, overrides and messages stay, and stored values refresh.
    const drafts = Object.fromEntries(
      Object.entries(fresh).map(([name, draft]) => [name, state.dirty.has(name) ? draftOf(state.drafts, name) : draft]),
    );
    return { ...settled, drafts };
  }

  return {
    ...settled,
    drafts: fresh,
    dirty: new Set<string>(),
    fieldStates: {},
    fieldErrors: {},
    loadSeq: state.loadSeq + 1,
  };
}

function saved(state: RecordSessionState, action: Extract<RecordSessionAction, { type: 'recordSaved' }>): RecordSessionState {
  const fresh = draftsFrom(state.definition, action.record.values);
  const judged = new Set(action.snapshot.names);
  // A field the save did not judge, or edited since the save judged it, keeps its draft and stays dirty.
  const kept = new Set(
    [...state.dirty].filter(
      (name) => !judged.has(name) || draftOf(action.snapshot.drafts, name) !== draftOf(state.drafts, name),
    ),
  );
  const drafts = Object.fromEntries(
    Object.entries(fresh).map(([name, draft]) => [name, kept.has(name) ? draftOf(state.drafts, name) : draft]),
  );

  return {
    ...state,
    requestSeq: action.seq,
    record: action.record,
    position: action.position,
    count: action.count,
    notice: action.notice,
    drafts,
    dirty: kept,
    fieldErrors: {},
    formError: null,
    pendingError: null,
    uncertainSave: null,
    deletedConflict: false,
    busy: null,
  };
}

function patched(state: RecordSessionState, action: FieldPatch): RecordSessionState {
  const fieldStates =
    action.fieldStates === undefined ? state.fieldStates : { ...state.fieldStates, ...action.fieldStates };
  // A read-only record's drafts never change, as an edit of it is ignored.
  if (action.values === undefined || isRecordReadOnly(state)) {
    return { ...state, fieldStates };
  }

  const fields = new Map(dataFieldsOf(state.definition).map(({ field }) => [field.name, field]));
  const entries: [string, FieldDraft][] = [];
  for (const [name, value] of Object.entries(action.values)) {
    const field = fields.get(name);
    if (field !== undefined) {
      entries.push([name, draftFromScalar(field, value)]);
    }
  }

  const names = new Set(entries.map(([name]) => name));
  return {
    ...state,
    fieldStates,
    drafts: { ...state.drafts, ...Object.fromEntries(entries) },
    dirty: action.markDirty ? withAdded(state.dirty, names) : state.dirty,
    fieldErrors: withoutKeys(state.fieldErrors, names),
  };
}

/** The session reducer: pure, and it never mutates the state it is given. */
export function recordSessionReducer(state: RecordSessionState, action: RecordSessionAction): RecordSessionState {
  switch (action.type) {
    case 'started':
      return { ...state, busy: action.busy, goToError: null, requestSeq: action.seq };
    case 'recordLoaded':
      return action.seq < state.requestSeq ? state : loaded(state, action);
    case 'recordSaved':
      return action.seq < state.requestSeq ? state : saved(state, action);
    case 'enteredNew':
      if (action.seq < state.requestSeq) {
        return state;
      }

      return {
        ...state,
        requestSeq: action.seq,
        position: 'new',
        record: null,
        count: action.count,
        drafts: draftsFrom(state.definition, null),
        dirty: new Set<string>(),
        fieldStates: {},
        fieldErrors: {},
        formError: null,
        notice: action.notice ?? null,
        deletedConflict: false,
        pendingError: null,
        uncertainSave: null,
        busy: null,
        loadSeq: state.loadSeq + 1,
      };
    case 'countLoaded':
      if (isStale(state, action.seq)) {
        return state;
      }

      return { ...state, count: action.count, busy: action.seq === undefined ? state.busy : null };
    case 'goToRejected':
      return { ...state, goToError: action.message };
    case 'edited': {
      if (isRecordReadOnly(state) || !Object.hasOwn(state.drafts, action.field)) {
        return state;
      }

      const names = new Set([action.field]);
      return {
        ...state,
        drafts: { ...state.drafts, [action.field]: action.draft },
        dirty: withAdded(state.dirty, names),
        fieldErrors: withoutKeys(state.fieldErrors, names),
        formError: null,
      };
    }
    case 'localValidationFailed':
      return { ...state, fieldErrors: copyErrors(action.errors), formError: null, busy: null };
    case 'requestRejected':
      return isStale(state, action.seq) ? state : rejected(state, action.error);
    case 'requestFailed':
      if (isStale(state, action.seq)) {
        return state;
      }

      return { ...state, pendingError: { error: action.error, retry: action.retry }, busy: null };
    case 'deletedConflict':
      if (isStale(state, action.seq)) {
        return state;
      }

      return {
        ...state,
        deletedConflict: true,
        position: state.includeDeleted ? state.position : null,
        pendingError: null,
        busy: null,
      };
    case 'uncertainSaveDetected':
      if (isStale(state, action.seq)) {
        return state;
      }

      return {
        ...state,
        uncertainSave: {
          values: action.values,
          baselineCount: action.baselineCount,
          baselineKey: action.baselineKey,
          candidates: null,
        },
        pendingError: { error: action.error, retry: { kind: 'checkSave' } },
        busy: null,
      };
    case 'uncertainChecked':
      if (isStale(state, action.seq)) {
        return state;
      }

      return {
        ...state,
        uncertainSave: state.uncertainSave === null ? null : { ...state.uncertainSave, candidates: action.candidates },
        pendingError: null,
        busy: null,
      };
    case 'uncertainSaveCleared':
      return { ...state, uncertainSave: null, pendingError: null };
    case 'includeDeletedChanged':
      return { ...state, includeDeleted: action.includeDeleted };
    case 'patchFields':
      return patched(state, action);
    case 'noticeShown':
      return isStale(state, action.seq) ? state : { ...state, notice: action.message };
    case 'noticeDismissed':
      return { ...state, notice: null };
    case 'unexpectedFailure':
      return isStale(state, action.seq) ? state : { ...state, notice: action.message, busy: null };
  }
}


/* ----------------------------------------------------------------- Async helpers */

/** Where an opened record stands in the selected set, or why its ordinal is unknown. */
export type LocateResult =
  | { kind: 'located'; record: RecordDto; position: number; count: number }
  | { kind: 'unplaced'; record: RecordDto; count: number; notice: string };

/** The newest record before a create: the count of every record, deleted ones included, and the last uniqueKey. */
export type SaveBaseline = { count: number; uniqueKey: number };

function isProblem(error: unknown, status: number, code: string): error is ApiError {
  return error instanceof ApiError && error.status === status && error.code === code;
}

function checkCurrent(isCurrent?: () => boolean): void {
  if (isCurrent?.() === false) {
    throw new DOMException('The read was superseded.', 'AbortError');
  }
}

function isNotFound(error: unknown): boolean {
  return error instanceof ApiError && error.status === 404;
}

/**
 * Finds the displayed ordinal of a record opened by id.
 *
 * Without deleted records, the record's own position and count are over the active set and were read with its values;
 * a deleted record has no place in that set and is shown with the active count. With deleted records, the record's
 * own position is over the set of its status, not over every record, so a candidate ordinal is verified with
 * getRecordAt, and otherwise the ordinal is found once by binary search over uniqueKey with a fresh count.
 * If isCurrent reports a superseded read, the next probe is skipped and the call rejects with AbortError.
 */
export async function locateRecord(
  deps: LocateDeps,
  viewId: number,
  id: string,
  includeDeleted: boolean,
  candidate?: number | 'last',
  isCurrent?: () => boolean,
): Promise<LocateResult> {
  checkCurrent(isCurrent);
  if (!includeDeleted) {
    const record = await deps.getRecord(viewId, id);
    if (record.recStatus === 1) {
      return { kind: 'located', record, position: record.position, count: record.count };
    }

    // The deleted record's own count is over every record, which is not the N of the active set.
    checkCurrent(isCurrent);
    const { count } = await deps.countRecords(viewId, false);
    return { kind: 'unplaced', record, count, notice: DELETED_NOTICE };
  }

  const { count } = await deps.countRecords(viewId, true);
  const ordinal = candidate === 'last' ? count : candidate;
  if (ordinal !== undefined && Number.isInteger(ordinal) && ordinal >= 1 && ordinal <= count) {
    checkCurrent(isCurrent);
    try {
      const probe = await deps.getRecordAt(viewId, ordinal, true);
      if (probe.globalRecordId === id) {
        return { kind: 'located', record: probe, position: ordinal, count };
      }
    } catch (error) {
      // A vanished candidate is a mismatch: the search below finds the ordinal again.
      if (!isNotFound(error)) {
        throw error;
      }
    }
  }

  checkCurrent(isCurrent);
  const target = await deps.getRecord(viewId, id);
  checkCurrent(isCurrent);
  const { count: fresh } = await deps.countRecords(viewId, true);
  let low = 1;
  let high = fresh;
  while (low <= high) {
    checkCurrent(isCurrent);
    const middle = Math.floor((low + high) / 2);
    let probe: RecordDto;
    try {
      probe = await deps.getRecordAt(viewId, middle, true);
    } catch (error) {
      if (isNotFound(error)) {
        break;
      }

      throw error;
    }

    if (probe.uniqueKey === target.uniqueKey) {
      if (probe.globalRecordId === id) {
        return { kind: 'located', record: probe, position: middle, count: fresh };
      }

      break;
    }

    if (probe.uniqueKey < target.uniqueKey) {
      low = middle + 1;
    } else {
      high = middle - 1;
    }
  }

  return { kind: 'unplaced', record: target, count: fresh, notice: POSITION_CHANGED_NOTICE };
}

/** Reads the newest record before a create, so that a create of unknown outcome can be looked for afterwards. */
export async function readSaveBaseline(deps: BaselineDeps, viewId: number): Promise<SaveBaseline> {
  const { count } = await deps.countRecords(viewId, true);
  if (count === 0) {
    return { count: 0, uniqueKey: 0 };
  }

  const last = await deps.getRecordAt(viewId, count, true);
  return { count, uniqueKey: last.uniqueKey };
}

/**
 * Lists the records written after a baseline: the ordinals past the baseline count, at most MAX_UNCERTAIN_CANDIDATES
 * of them, read one at a time, keeping each record whose uniqueKey exceeds the baseline key. A set that shrinks while
 * it is read ends the scan. If isCurrent reports a superseded read, the next probe is skipped and the call
 * rejects with AbortError.
 */
export async function findLateCommits(
  deps: BaselineDeps,
  viewId: number,
  baseline: SaveBaseline,
  isCurrent?: () => boolean,
): Promise<UncertainCandidate[]> {
  checkCurrent(isCurrent);
  const { count } = await deps.countRecords(viewId, true);
  const lastOrdinal = Math.min(count, baseline.count + MAX_UNCERTAIN_CANDIDATES);
  const candidates: UncertainCandidate[] = [];
  for (let ordinal = baseline.count + 1; ordinal <= lastOrdinal; ordinal++) {
    checkCurrent(isCurrent);
    let record: RecordDto;
    try {
      record = await deps.getRecordAt(viewId, ordinal, true);
    } catch (error) {
      if (isProblem(error, 404, POSITION_OUT_OF_RANGE)) {
        break;
      }

      throw error;
    }

    if (record.uniqueKey > baseline.uniqueKey) {
      candidates.push({ record, ordinal });
    }
  }

  return candidates;
}


/* -------------------------------------------------------------------- Controller */

export type SessionOptions = { initialPosition?: number };

/**
 * The editor's commands. They never reject: an API failure becomes state, and any other error the notice
 * UNEXPECTED_ERROR_MESSAGE. While a request is in flight every command except edit, patchFields, dismissNotice and
 * setIncludeDeleted does nothing, so a second click never sends a second request; mount is the initial load and
 * always runs, the later of two mounts winning.
 */
export type SessionController = {
  mount(): Promise<void>;
  /** Cancels outstanding reads and ignores stale completions; mount can start a fresh load. */
  dispose(): void;
  first(): Promise<void>;
  previous(): Promise<void>;
  next(): Promise<void>;
  last(): Promise<void>;
  goTo(text: string): Promise<void>;
  newRecord(): void;
  edit(field: string, draft: FieldDraft): void;
  /** Saves the current draft only if it still belongs to the expected editor session, when given. */
  save(expectedLoadSeq?: number): Promise<void>;
  /** Soft-deletes the shown record; the screen asks for confirmation before calling it. */
  remove(): Promise<void>;
  open(id: string, candidate?: number | 'last'): Promise<void>;
  setIncludeDeleted(includeDeleted: boolean): Promise<void>;
  retry(): Promise<void>;
  checkAgain(): Promise<void>;
  /** The only command that sends another POST once a create's outcome is unknown. */
  saveAsNew(): Promise<void>;
  patchFields(patch: FieldPatch): void;
  dismissNotice(): void;
};

type PreparedSave =
  | { ok: true; values: Values; snapshot: SaveSnapshot }
  | { ok: false; errors: Readonly<Record<string, readonly string[]>> };

// A failure that may succeed when the same request is repeated: no response, a server-side failure, or a success
// status whose body could not be read (a repeated PUT or DELETE writes the same state again).
function isRetryable(error: ApiError): boolean {
  return error.network || error.status >= 500 || (error.status >= 200 && error.status <= 299);
}

// The API answers a create that wrote nothing with 500, or with 503 without Save-Outcome: unknown. Any other server
// status, such as a proxy's 502 or 504, proves nothing about the write, so it counts as a lost response and never
// leads to a repeated POST.
function isUncertainCreate(error: ApiError): boolean {
  return isUncertainSave(error) || error.network || (error.status > 500 && error.status !== 503);
}

function numericPosition(position: Position): number | null {
  return typeof position === 'number' ? position : null;
}

function startingPosition(position: number | undefined): number {
  return position !== undefined && Number.isFinite(position) ? Math.trunc(position) : 1;
}

function moveTarget(move: Move, position: Position, count: number): number {
  switch (move) {
    case 'first':
      return 1;
    case 'last':
      return count;
    case 'previous':
      return typeof position === 'number' ? position - 1 : count;
    case 'next':
      return typeof position === 'number' ? position + 1 : count;
  }
}

/**
 * Validates the drafts a save sends, as the server judges them: every dirty field in full, and every other field
 * against the required gate, by the value the server sees for it (null for a key a POST omits, the stored value for a
 * key a PUT omits). Read-only fields are judged by the server alone and never sent.
 */
function prepareSave(state: RecordSessionState): PreparedSave {
  const creating = state.position === 'new';
  const errors: [string, string[]][] = [];
  const values: [string, Scalar][] = [];
  const names: string[] = [];
  for (const { field, pageName } of dataFieldsOf(state.definition)) {
    const draft = draftOf(state.drafts, field.name);
    if (state.dirty.has(field.name)) {
      names.push(field.name);
      const check = validateField(field, pageName, draft);
      if (!check.ok) {
        errors.push([field.name, check.messages]);
      } else if (!field.validation.readOnly) {
        values.push([field.name, check.value]);
      }
    } else if (isEmptyDraft(field, creating ? null : draft)) {
      const check = validateField(field, pageName, null);
      if (!check.ok) {
        errors.push([field.name, check.messages]);
      }
    }
  }

  if (errors.length > 0) {
    return { ok: false, errors: Object.fromEntries(errors) };
  }

  return { ok: true, values: Object.fromEntries(values), snapshot: { names, drafts: state.drafts } };
}

/** Builds the editor's commands over injected deps and a store whose getState is always current. */
export function createSessionController(
  deps: SessionDeps,
  store: SessionStore,
  options: SessionOptions = {},
): SessionController {
  let sequence = 0;
  let readController = new AbortController();
  const initialPosition = startingPosition(options.initialPosition);

  function nextSeq(): number {
    const previous = readController;
    const seq = Math.max(sequence, store.getState().requestSeq) + 1;
    sequence = seq;
    readController = new AbortController();
    previous.abort();
    return seq;
  }

  function begin(busy: Busy): number {
    const seq = nextSeq();
    store.dispatch({ type: 'started', busy, seq });
    return seq;
  }

  const isCurrent = (seq: number): boolean => seq === sequence && !isStale(store.getState(), seq);

  // All probes in a sequence share its signal; even a transport that resolves after abort cannot start another.
  function readsFor(seq: number): LocateDeps {
    const options = { signal: readController.signal };
    const assertCurrent = () => checkCurrent(() => isCurrent(seq));
    return {
      countRecords(viewId, includeDeleted) {
        assertCurrent();
        return deps.countRecords(viewId, includeDeleted, options);
      },
      getRecordAt(viewId, position, includeDeleted) {
        assertCurrent();
        return deps.getRecordAt(viewId, position, includeDeleted, options);
      },
      getRecord(viewId, id) {
        assertCurrent();
        return deps.getRecord(viewId, id, options);
      },
    };
  }

  function fail(seq: number, error: unknown, retry: RetryRequest | null): void {
    if (!isCurrent(seq)) {
      return;
    }

    if (!(error instanceof ApiError)) {
      store.dispatch({ type: 'unexpectedFailure', message: UNEXPECTED_ERROR_MESSAGE, seq });
    } else if (isRetryable(error)) {
      store.dispatch({ type: 'requestFailed', error, retry, seq });
    } else {
      store.dispatch({ type: 'requestRejected', error, seq });
    }
  }

  // The last line of defence: every expected failure is classified where it occurs, so only an error of this
  // module's own reaches here, and it must not reach a click handler as a rejection.
  async function settle(seq: number, task: () => Promise<void>): Promise<void> {
    try {
      await task();
    } catch (error) {
      fail(seq, error, null);
    }
  }

  /**
   * Shows the record at the ordinal `pick` chooses from a fresh count of the selected set, or New when the set is
   * empty. A position that vanished between the count and the load is loaded again at the position clamped to a fresh
   * count, at most MAX_RECOVERY_ATTEMPTS times; a recovery's first load is already one of those attempts.
   */
  async function loadNear(
    seq: number,
    pick: (count: number) => number,
    notice: string | null,
    retryFor: (position: number) => RetryRequest,
    provisional: number,
    recovering: boolean,
  ): Promise<void> {
    const reads = readsFor(seq);
    let target: number | null = null;
    let attempts = recovering ? 1 : 0;
    while (isCurrent(seq)) {
      const { viewId, includeDeleted } = store.getState();
      try {
        const { count } = await reads.countRecords(viewId, includeDeleted);
        if (!isCurrent(seq)) {
          return;
        }
        if (count === 0) {
          store.dispatch({ type: 'enteredNew', seq, count, notice });
          return;
        }

        target = clampPosition(target ?? pick(count), count);
        const record = await reads.getRecordAt(viewId, target, includeDeleted);
        if (!isCurrent(seq)) {
          return;
        }

        // Without deleted records the record's own position and count are over the active set, read with it.
        store.dispatch({
          type: 'recordLoaded',
          seq,
          record,
          position: includeDeleted ? target : record.position,
          count: includeDeleted ? count : record.count,
          notice,
        });
        return;
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }
        if (!isProblem(error, 404, POSITION_OUT_OF_RANGE)) {
          fail(seq, error, retryFor(target ?? provisional));
          return;
        }

        if (attempts >= MAX_RECOVERY_ATTEMPTS) {
          store.dispatch({ type: 'requestFailed', error, retry: { kind: 'loadAt', position: target ?? provisional }, seq });
          return;
        }

        attempts++;
      }
    }
  }

  const loadAtRetry = (position: number): RetryRequest => ({ kind: 'loadAt', position });

  /** The vanished-record recovery: the notice first, then the record nearest the preferred position. */
  async function recover(seq: number, preferred: number, notice: string | null): Promise<void> {
    if (notice !== null) {
      store.dispatch({ type: 'noticeShown', message: notice, seq });
    }

    await loadNear(seq, () => preferred, notice, loadAtRetry, preferred, true);
  }

  function preferredPosition(): number {
    return numericPosition(store.getState().position) ?? 1;
  }

  async function runMount(position: number): Promise<void> {
    const seq = begin('loading');
    await settle(seq, () =>
      loadNear(seq, () => position, null, (target) => ({ kind: 'mount', position: target }), position, false),
    );
  }

  async function runLoadAt(position: number): Promise<void> {
    const seq = begin('loading');
    await settle(seq, () => loadNear(seq, () => position, null, loadAtRetry, position, false));
  }

  async function runMove(move: Move): Promise<void> {
    const state = store.getState();
    if (state.busy !== null || !canMove(state, move)) {
      return;
    }

    const seq = begin('loading');
    const provisional = clampPosition(moveTarget(move, state.position, state.count), state.count);
    await settle(seq, () =>
      loadNear(seq, (count) => moveTarget(move, state.position, count), null, loadAtRetry, provisional, false),
    );
  }


  /** Opens a record by id at the ordinal locateRecord finds; a record that no longer exists runs the recovery. */
  async function showLocated(
    seq: number,
    id: string,
    candidate: number | 'last' | undefined,
    keepDrafts: boolean,
  ): Promise<void> {
    const { viewId, includeDeleted } = store.getState();
    const preferred = preferredPosition();
    try {
      const result = await locateRecord(readsFor(seq), viewId, id, includeDeleted, candidate, () => isCurrent(seq));
      if (!isCurrent(seq)) {
        return;
      }
      store.dispatch({
        type: 'recordLoaded',
        seq,
        record: result.record,
        position: result.kind === 'located' ? result.position : null,
        count: result.count,
        notice: result.kind === 'located' ? null : result.notice,
        keepDrafts,
      });
    } catch (error) {
      if (!isCurrent(seq)) {
        return;
      }
      if (isProblem(error, 404, RECORD_NOT_FOUND)) {
        await recover(seq, preferred, RECORD_GONE_NOTICE);
        return;
      }

      fail(seq, error, { kind: 'open', id, candidate, keepDrafts });
    }
  }

  async function runOpen(id: string, candidate: number | 'last' | undefined, keepDrafts: boolean): Promise<void> {
    const seq = begin('loading');
    await settle(seq, () => showLocated(seq, id, candidate, keepDrafts));
  }

  /**
   * Shows a saved record with deleted records included. The response's own position is over the set of its status,
   * so the ordinal is located; when that read fails the record is still shown, at an unknown ordinal, so that the
   * editor is no longer on New and Save cannot send the create again.
   */
  async function showSavedLocated(
    seq: number,
    record: RecordDto,
    snapshot: SaveSnapshot,
    candidate: number | 'last' | undefined,
    fallbackCount: number,
  ): Promise<void> {
    const { viewId } = store.getState();
    const id = record.globalRecordId;
    try {
      const result = await locateRecord(readsFor(seq), viewId, id, true, candidate, () => isCurrent(seq));
      if (!isCurrent(seq)) {
        return;
      }
      store.dispatch({
        type: 'recordSaved',
        seq,
        record: result.record,
        position: result.kind === 'located' ? result.position : null,
        count: result.count,
        notice: result.kind === 'located' ? null : result.notice,
        snapshot,
      });
    } catch (error) {
      if (!isCurrent(seq)) {
        return;
      }
      if (isProblem(error, 404, RECORD_NOT_FOUND)) {
        await recover(seq, preferredPosition(), RECORD_GONE_NOTICE);
        return;
      }

      store.dispatch({ type: 'recordSaved', seq, record, position: null, count: fallbackCount, notice: null, snapshot });
      fail(seq, error, { kind: 'open', id, candidate });
    }
  }

  /** The create path: the baseline first, then one POST; Retry after an unknown outcome never reaches it. */
  async function runCreate(values: Values, snapshot: SaveSnapshot): Promise<void> {
    const seq = begin('saving');
    const retry: RetryRequest = { kind: 'create', values, snapshot };
    await settle(seq, async () => {
      const { viewId } = store.getState();
      let baseline: SaveBaseline;
      try {
        baseline = await readSaveBaseline(readsFor(seq), viewId);
      } catch (error) {
        // Nothing was posted, so the whole create may be repeated.
        fail(seq, error, retry);
        return;
      }

      if (!isCurrent(seq)) {
        return;
      }
      let created: RecordDto;
      try {
        created = await deps.createRecord(viewId, { values });
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }
        if (error instanceof ApiError && isUncertainCreate(error)) {
          store.dispatch({
            type: 'uncertainSaveDetected',
            error,
            values,
            baselineCount: baseline.count,
            baselineKey: baseline.uniqueKey,
            seq,
          });
          return;
        }

        fail(seq, error, retry);
        return;
      }

      if (!isCurrent(seq)) {
        return;
      }
      // The flag is read once the response arrives, so a toggle during the request is honoured.
      if (!store.getState().includeDeleted) {
        store.dispatch({
          type: 'recordSaved',
          seq,
          record: created,
          position: created.position,
          count: created.count,
          notice: null,
          snapshot,
        });
        return;
      }

      await showSavedLocated(seq, created, snapshot, 'last', baseline.count + 1);
    });
  }

  async function runUpdate(id: string, values: Values, snapshot: SaveSnapshot): Promise<void> {
    const seq = begin('saving');
    const before = store.getState();
    const preferred = numericPosition(before.position) ?? 1;
    await settle(seq, async () => {
      let updated: RecordDto;
      try {
        updated = await deps.updateRecord(before.viewId, id, { values });
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }
        if (isProblem(error, 409, RECORD_DELETED)) {
          store.dispatch({ type: 'deletedConflict', seq });
          return;
        }

        if (isProblem(error, 404, RECORD_NOT_FOUND)) {
          await recover(seq, preferred, RECORD_GONE_NOTICE);
          return;
        }

        fail(seq, error, { kind: 'update', id, values, snapshot });
        return;
      }

      if (!isCurrent(seq)) {
        return;
      }
      const after = store.getState();
      if (!after.includeDeleted) {
        store.dispatch({
          type: 'recordSaved',
          seq,
          record: updated,
          position: updated.position,
          count: updated.count,
          notice: null,
          snapshot,
        });
        return;
      }

      if (before.includeDeleted) {
        // An update moves no record, so its ordinal over every record stays.
        store.dispatch({
          type: 'recordSaved',
          seq,
          record: updated,
          position: numericPosition(after.position),
          count: after.count,
          notice: null,
          snapshot,
        });
        return;
      }

      // Deleted records were included during the request, so the shown ordinal is over the other set.
      await showSavedLocated(seq, updated, snapshot, undefined, after.count);
    });
  }

  async function runDelete(id: string): Promise<void> {
    const seq = begin('deleting');
    const before = store.getState();
    const preferred = numericPosition(before.position) ?? 1;
    await settle(seq, async () => {
      try {
        await deps.deleteRecord(before.viewId, id);
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }
        if (isProblem(error, 404, RECORD_NOT_FOUND)) {
          await recover(seq, preferred, RECORD_GONE_NOTICE);
          return;
        }

        fail(seq, error, { kind: 'delete', id });
        return;
      }

      if (!isCurrent(seq)) {
        return;
      }
      if (!store.getState().includeDeleted) {
        // The record left the active set, so the next one now holds its position.
        await loadNear(seq, () => preferred, null, loadAtRetry, preferred, false);
        return;
      }

      // With deleted records the record keeps its ordinal and now shows deleted and read-only.
      await showLocated(seq, id, numericPosition(before.position) ?? undefined, false);
    });
  }

  async function runCount(): Promise<void> {
    const seq = begin('loading');
    await settle(seq, async () => {
      const { viewId, includeDeleted } = store.getState();
      try {
        const { count } = await readsFor(seq).countRecords(viewId, includeDeleted);
        if (isCurrent(seq)) {
          store.dispatch({ type: 'countLoaded', count, seq });
        }
      } catch (error) {
        fail(seq, error, { kind: 'count' });
      }
    });
  }

  async function runCheck(uncertain: UncertainSave): Promise<void> {
    const seq = begin('checking');
    const retry: RetryRequest = { kind: 'checkSave' };
    await settle(seq, async () => {
      const { viewId } = store.getState();
      try {
        const baseline = { count: uncertain.baselineCount, uniqueKey: uncertain.baselineKey };
        const candidates = await findLateCommits(readsFor(seq), viewId, baseline, () => isCurrent(seq));
        if (isCurrent(seq)) {
          store.dispatch({ type: 'uncertainChecked', candidates, seq });
        }
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }
        if (error instanceof ApiError) {
          // Every failure of the check offers the check again, which never posts.
          store.dispatch({ type: 'requestFailed', error, retry, seq });
        } else {
          fail(seq, error, retry);
        }
      }
    });
  }


  return {
    async mount() {
      await runMount(initialPosition);
    },

    dispose() {
      // Invalidate without dispatching to a component that is being unmounted.
      sequence++;
      readController.abort();
    },

    first: () => runMove('first'),
    previous: () => runMove('previous'),
    next: () => runMove('next'),
    last: () => runMove('last'),

    async goTo(text) {
      const state = store.getState();
      if (state.busy !== null || !canGoTo(state)) {
        return;
      }

      const entry = readInteger(text);
      if (entry === null) {
        store.dispatch({ type: 'goToRejected', message: goToMessage(state.count) });
        return;
      }

      // The entry is clamped to the fresh count, not to the count shown when it was typed.
      const seq = begin('loading');
      await settle(seq, () =>
        loadNear(seq, () => entry, null, loadAtRetry, clampPosition(entry, state.count), false),
      );
    },

    newRecord() {
      const state = store.getState();
      if (!canCreate(state)) {
        return;
      }

      store.dispatch({ type: 'enteredNew', seq: nextSeq(), count: state.count, notice: null });
    },

    edit(field, draft) {
      store.dispatch({ type: 'edited', field, draft });
    },

    async save(expectedLoadSeq) {
      const state = store.getState();
      if ((expectedLoadSeq !== undefined && expectedLoadSeq !== state.loadSeq) || !canSave(state)) {
        return;
      }

      const prepared = prepareSave(state);
      if (!prepared.ok) {
        store.dispatch({ type: 'localValidationFailed', errors: prepared.errors });
        return;
      }

      if (state.position === 'new') {
        await runCreate(prepared.values, prepared.snapshot);
      } else if (state.record !== null) {
        await runUpdate(state.record.globalRecordId, prepared.values, prepared.snapshot);
      }
    },

    async remove() {
      const state = store.getState();
      if (!canDelete(state) || state.record === null) {
        return;
      }

      await runDelete(state.record.globalRecordId);
    },

    async open(id, candidate) {
      if (store.getState().busy !== null) {
        return;
      }

      await runOpen(id, candidate, false);
    },

    async setIncludeDeleted(includeDeleted) {
      const state = store.getState();
      if (state.includeDeleted === includeDeleted) {
        return;
      }

      store.dispatch({ type: 'includeDeletedChanged', includeDeleted });
      // A write or a check in flight reads the flag when its response arrives; only a load is superseded.
      if (state.busy !== null && state.busy !== 'loading') {
        return;
      }

      if (state.position === 'new') {
        await runCount();
      } else if (state.record !== null) {
        await runOpen(state.record.globalRecordId, undefined, true);
      } else if (state.busy === 'loading') {
        // The first load is still in flight under the other set, so it is started again.
        await runMount(initialPosition);
      }
    },

    async retry() {
      const state = store.getState();
      const request = state.pendingError?.retry ?? null;
      if (state.busy !== null || request === null) {
        return;
      }

      switch (request.kind) {
        case 'mount':
          await runMount(request.position);
          return;
        case 'loadAt':
          await runLoadAt(request.position);
          return;
        case 'open':
          await runOpen(request.id, request.candidate, request.keepDrafts === true);
          return;
        case 'count':
          await runCount();
          return;
        case 'create':
          // Only a create known to have written nothing has this retry; it reads a fresh baseline first.
          await runCreate(request.values, request.snapshot ?? { names: Object.keys(request.values), drafts: state.drafts });
          return;
        case 'update':
          await runUpdate(
            request.id,
            request.values,
            request.snapshot ?? { names: Object.keys(request.values), drafts: state.drafts },
          );
          return;
        case 'delete':
          await runDelete(request.id);
          return;
        case 'checkSave':
          if (state.uncertainSave !== null) {
            await runCheck(state.uncertainSave);
          }
          return;
      }
    },

    async checkAgain() {
      const state = store.getState();
      if (state.busy !== null || state.uncertainSave === null) {
        return;
      }

      await runCheck(state.uncertainSave);
    },

    async saveAsNew() {
      const state = store.getState();
      if (state.busy !== null || state.uncertainSave === null || !permissionsOf(state.definition).canInsert) {
        return;
      }

      const prepared = prepareSave(state);
      if (!prepared.ok) {
        store.dispatch({ type: 'localValidationFailed', errors: prepared.errors });
        return;
      }

      store.dispatch({ type: 'uncertainSaveCleared' });
      await runCreate(prepared.values, prepared.snapshot);
    },

    patchFields(patch) {
      store.dispatch({ type: 'patchFields', ...patch });
    },

    dismissNotice() {
      store.dispatch({ type: 'noticeDismissed' });
    },
  };
}
