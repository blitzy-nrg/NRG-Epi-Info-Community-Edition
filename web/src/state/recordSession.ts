import { ApiError, isUncertainSave } from '../api/client';
import type { Api } from '../api/client';
import type { FieldDef, FormDefinition, RecordDto, Scalar, Values } from '../api/contract';
import { isDataField } from '../fields/fieldRegistry';
import { requiredMessage } from '../validation/messages';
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
type RelativeMove = Extract<Move, 'previous' | 'next'>;

/** A foreground request; background reads leave the session idle. A toggle can supersede a load, not a write or check. */
export type Busy = 'loading' | 'saving' | 'deleting' | 'checking';

/**
 * What a save validated: the dirty field names it judged and the drafts it judged them by. A field edited while the
 * save was in flight differs from its snapshot draft, so the saved response does not overwrite it.
 */
export type SaveSnapshot = {
  readonly names: readonly string[];
  readonly drafts: Readonly<Record<string, FieldDraft>>;
};

/** The read to run after a write settles, with positions for reloading either selected set. */
type PostWriteRead =
  | { kind: 'save'; id: string; candidate?: 'last'; activePosition: number; inclusivePosition: number }
  | { kind: 'delete'; id: string; activePosition: number; inclusivePosition?: number }
  | { kind: 'recover'; activePosition: number; inclusivePosition?: number };

/** The request that Retry reissues. */
export type RetryRequest =
  | { kind: 'mount'; position: number }
  | { kind: 'loadAt'; position: number }
  | { kind: 'move'; move: RelativeMove }
  | { kind: 'open'; id: string; candidate?: number | 'last'; keepDrafts?: boolean; preferred?: number }
  /** Reconciles the shown record without starting a new editor session. */
  | { kind: 'relocate'; candidate?: number }
  /** Refreshes the count of the selected set. */
  | { kind: 'count' }
  | { kind: 'create'; values: Values; snapshot?: SaveSnapshot }
  | { kind: 'update'; id: string; values: Values; snapshot?: SaveSnapshot }
  | { kind: 'delete'; id: string }
  /** Repeats only the read needed after a write, over the selected set. */
  | { kind: 'postWrite'; read: PostWriteRead }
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
  /** A toggle invalidated the ordinal; a relative move can locate it if reconciliation has not finished. */
  readonly relocationPending: boolean;
  /** The size of the selected set, refreshed asynchronously when the toggle changes. */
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
  /**
   * Per-workspace epoch used as the field-event `sessionId`. It starts at 0 on mount and increments on every record
   * load and on New; `recordSaved` leaves it unchanged. A form change remounts the workspace and resets the epoch
   * to 0. Each form gets a fresh queue object when active, so equal epochs across forms never share a queue.
   */
  readonly loadSeq: number;
  /** The sequence of the latest request; a completion carrying an older sequence is stale and ignored. */
  readonly requestSeq: number;
};

/**
 * The field-event seam: check-code overrides and values. When `markDirty` is set, patched values are marked dirty
 * so the next save sends the writable ones. Patched read-only values are shown but never sent in a save request (C-17).
 */
export type FieldPatch = {
  fieldStates?: Readonly<Record<string, FieldState>>;
  values?: Values;
  markDirty: boolean;
};

// An optional `seq` marks a completion; when it is older than the latest request the action is ignored.
export type RecordSessionAction =
  | { type: 'started'; busy: Busy; seq: number }
  | { type: 'backgroundReadStarted'; seq: number; retryingRelocation?: boolean }
  | { type: 'recordRelocated'; seq: number; result: LocateResult }
  | {
      type: 'recordLoaded';
      seq: number;
      record: RecordDto;
      position: number | null;
      count: number;
      notice: string | null;
      /** Retains dirty drafts, overrides and field errors on a same-record reload. */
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
  | { type: 'recordDeleted'; seq: number }
  | { type: 'enteredNew'; seq: number; count: number; notice?: string | null }
  | { type: 'countLoaded'; count: number; seq?: number }
  | { type: 'goToRejected'; message: string }
  | { type: 'edited'; field: string; draft: FieldDraft }
  | { type: 'fieldChecked'; field: string; messages: readonly string[] }
  /** Supersedes the previous save's feedback before validating a new explicit save; Retry keeps its feedback. */
  | { type: 'saveFeedbackCleared' }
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

/** Whether the notice reports the shown record's status or position rather than a request failure. */
export function isNavigationNotice(notice: string | null): boolean {
  return notice === DELETED_NOTICE || notice === POSITION_CHANGED_NOTICE || notice === RECORD_GONE_NOTICE;
}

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

/** Mirrors the records API's LikePatterns.IsBlank (string.IsNullOrWhiteSpace). */
export function isBlankQuery(q: string): boolean {
  for (let i = 0; i < q.length; i += 1) {
    const code = q.charCodeAt(i);
    const isWhitespace = (code >= 0x0009 && code <= 0x000d)
      || code === 0x0020 || code === 0x0085 || code === 0x00a0 || code === 0x1680
      || (code >= 0x2000 && code <= 0x200a)
      || code === 0x2028 || code === 0x2029 || code === 0x202f || code === 0x205f || code === 0x3000;
    if (!isWhitespace) {
      return false;
    }
  }
  return true;
}

/** A data field with the name of its page, which the required message names. */
export type DataField = { field: FieldDef; pageName: string };

/** The outcome of a go-to entry: the clamped position, or the message that rejects the entry. */
export type GoToResult = { position: number } | { message: string };

/** Every data field, in page position, then tabIndex, order: the order the definition already holds. */
export function dataFieldsOf(definition: FormDefinition): DataField[] {
  return definition.pages.flatMap((page) =>
    page.fields.filter(isDataField).map((field) => ({ field, pageName: page.name })),
  );
}

/**
 * The draft is the typed JSON value itself, with null as the empty draft. Stored values follow their column's type,
 * and the server converts check-code assignments to the target field's scalar before returning them.
 */
export function draftFromScalar(field: FieldDef, value: Scalar): FieldDraft {
  return value;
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
    relocationPending: false,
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

/** Converts trimmed, optionally signed decimal digits to a number; all other input returns null. */
export function readInteger(text: string): number | null {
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

/**
 * The top bar's position display: "[p] of N", "New of N", or "– of N" for an unknown ordinal.
 * With no record or New shown, the initial zero count leaves the display empty.
 */
export function positionText(
  state: Pick<RecordSessionState, 'position' | 'count'> & Partial<Pick<RecordSessionState, 'record'>>,
): string {
  if (state.position === 'new') {
    return `New of ${state.count}`;
  }

  if (state.position === null) {
    return state.record === null && state.count === 0 ? '' : `\u2013 of ${state.count}`;
  }

  return `[${state.position}] of ${state.count}`;
}

/**
 * Whether a toolbar move is available, after legacy EnableDisableNavigationButtons: nothing moves in an empty set,
 * first and previous stop at 1, next and last stop at N and on a new record, and an unknown ordinal allows only first
 * and last unless a toggle left its relocation pending. At 1 of 1 every move is off, where legacy left next and last on.
 */
export function canMove(
  state: Pick<RecordSessionState, 'position' | 'count'> & Partial<Pick<RecordSessionState, 'relocationPending'>>,
  move: Move,
): boolean {
  const { position, count, relocationPending } = state;
  if (relocationPending && (move === 'previous' || move === 'next')) {
    return true;
  }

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
    relocationPending: false,
    count: action.count,
    notice: action.notice,
    formError: null,
    pendingError: null,
    uncertainSave: null,
    deletedConflict: false,
    busy: null,
    loadSeq: state.loadSeq + 1,
  };

  const sameRecord = state.record !== null && state.record.globalRecordId === action.record.globalRecordId;
  if (action.keepDrafts === true && sameRecord) {
    // Stored values refresh in a new event session, while unsaved edits, overrides and field errors stay.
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
    relocationPending: action.position === null && state.relocationPending,
    count: action.count,
    notice: action.notice,
    drafts,
    dirty: kept,
    fieldErrors: Object.fromEntries(Object.entries(state.fieldErrors).filter(([name]) => kept.has(name))),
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
      return {
        ...state,
        busy: action.busy,
        goToError: null,
        requestSeq: action.seq,
        fieldErrors: action.busy === 'saving' ? {} : state.fieldErrors,
      };
    case 'backgroundReadStarted': {
      const { pendingError } = state;
      return {
        ...state,
        busy: null,
        requestSeq: action.seq,
        pendingError: action.retryingRelocation && pendingError?.retry?.kind === 'relocate' ? null : pendingError,
      };
    }
    case 'recordRelocated': {
      const { result } = action;
      if (isStale(state, action.seq) || state.record?.globalRecordId !== result.record.globalRecordId) {
        return state;
      }

      const { notice, pendingError } = state;
      const navigationNotice = isNavigationNotice(notice);
      return {
        ...state,
        record: result.record,
        position: result.kind === 'located' ? result.position : null,
        count: result.count,
        relocationPending: false,
        notice: result.kind === 'unplaced' ? result.notice : navigationNotice ? null : notice,
        pendingError: pendingError?.retry?.kind === 'relocate' || pendingError?.retry?.kind === 'count' ? null : pendingError,
      };
    }
    case 'recordLoaded':
      return action.seq < state.requestSeq ? state : loaded(state, action);
    case 'recordSaved':
      return action.seq < state.requestSeq ? state : saved(state, action);
    case 'recordDeleted':
      if (isStale(state, action.seq) || state.record === null) {
        return state;
      }

      return {
        ...state,
        record: { ...state.record, recStatus: 0 },
        position: state.includeDeleted ? state.position : null,
        relocationPending: state.includeDeleted && state.relocationPending,
        count: state.includeDeleted ? state.count : Math.max(0, state.count - 1),
        pendingError: null,
      };
    case 'enteredNew':
      if (action.seq < state.requestSeq) {
        return state;
      }

      return {
        ...state,
        requestSeq: action.seq,
        position: 'new',
        relocationPending: false,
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

      return {
        ...state,
        count: action.count,
        busy: action.seq === undefined ? state.busy : null,
        pendingError: state.pendingError?.retry?.kind === 'count' ? null : state.pendingError,
      };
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
    case 'fieldChecked':
      if (isRecordReadOnly(state) || !Object.hasOwn(state.drafts, action.field)) {
        return state;
      }

      return { ...state, fieldErrors: { ...state.fieldErrors, [action.field]: [...action.messages] } };
    case 'saveFeedbackCleared': {
      const notice = isNavigationNotice(state.notice) ? state.notice : null;
      const kind = state.pendingError?.retry?.kind;
      const pendingError = kind === undefined || kind === 'create' || kind === 'update' ? null : state.pendingError;
      if (state.formError === null && notice === state.notice && pendingError === state.pendingError) {
        return state;
      }

      return { ...state, formError: null, notice, pendingError };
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
        notice: !state.includeDeleted && state.relocationPending ? DELETED_NOTICE : state.notice,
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
    case 'includeDeletedChanged': {
      const { includeDeleted } = action;
      const excluded = state.record !== null && !includeDeleted && isRecordReadOnly(state);
      return {
        ...state,
        includeDeleted,
        position: state.position === 'new' ? 'new' : null,
        relocationPending: state.record !== null && !excluded,
        notice: excluded ? DELETED_NOTICE : includeDeleted && state.notice === DELETED_NOTICE ? null : state.notice,
        pendingError: state.pendingError?.retry?.kind === 'relocate' ? null : state.pendingError,
      };
    }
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

/**
 * Finds the displayed ordinal of a record opened by id.
 *
 * Without deleted records, the record's own position and count are over the active set and were read with its values;
 * a deleted record has no place in that set and is shown with the active count. With deleted records, a supplied
 * candidate is checked against the selected count and verified with getRecordAt. Without a verified candidate,
 * the lookup starts by id, then searches by uniqueKey with a fresh count. Only position_out_of_range is treated
 * as a vanished ordinal; other probe errors propagate unchanged.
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

  if (candidate !== undefined) {
    const { count } = await deps.countRecords(viewId, true);
    const ordinal = candidate === 'last' ? count : candidate;
    if (Number.isInteger(ordinal) && ordinal >= 1 && ordinal <= count) {
      checkCurrent(isCurrent);
      try {
        const probe = await deps.getRecordAt(viewId, ordinal, true);
        if (probe.globalRecordId === id) {
          return { kind: 'located', record: probe, position: ordinal, count };
        }
      } catch (error) {
        // A vanished candidate is a mismatch: the search below finds the ordinal again.
        if (!isProblem(error, 404, POSITION_OUT_OF_RANGE)) {
          throw error;
        }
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
      if (isProblem(error, 404, POSITION_OUT_OF_RANGE)) {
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

export type SessionOptions = { initialPosition?: number };

/**
 * The editor's commands. They never reject: an API failure becomes state, and any other error the notice
 * UNEXPECTED_ERROR_MESSAGE. Foreground requests gate repeated commands; edits, patches, notice dismissal and the
 * deleted toggle still work. A later mount or toggle can supersede a load. Background reads do not gate commands,
 * and a newer request replaces them.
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
  /** Shows validation errors for an edited field when the user leaves it. */
  checkField(name: string): void;
  /** Saves the current draft only if it still belongs to the expected editor session, when given. */
  save(expectedLoadSeq?: number): Promise<void>;
  /** Soft-deletes the shown record; the screen asks for confirmation before calling it. */
  remove(): Promise<void>;
  open(id: string, candidate?: number | 'last'): Promise<void>;
  /** Switches sets immediately; when idle, locates the shown record or refreshes the count in the background. */
  setIncludeDeleted(includeDeleted: boolean): Promise<void>;
  retry(): Promise<void>;
  checkAgain(): Promise<void>;
  /** The only command that sends another POST once a create's outcome is unknown. */
  saveAsNew(): Promise<void>;
  patchFields(patch: FieldPatch): void;
  dismissNotice(): void;
};

type RelocationRecovery = { record: RecordDto; background: boolean };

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
 * Prepares only dirty writable fields for Save. An all-empty POST bypasses per-field validation so the server can
 * return `empty_record` first. Otherwise validates dirty writable drafts in full and checks the remaining fields
 * for required values. A read-only field's required check uses the stored value on PUT or null on POST, not its draft.
 */
function prepareSave(state: RecordSessionState): PreparedSave {
  const creating = state.position === 'new';
  const fields = dataFieldsOf(state.definition);
  const emptyCreate = creating && fields.every(({ field }) =>
    field.validation.readOnly || !state.dirty.has(field.name) || isEmptyDraft(field, draftOf(state.drafts, field.name)),
  );
  const storedValues = creating ? null : (state.record?.values ?? null);
  const errors: [string, string[]][] = [];
  const values: [string, Scalar][] = [];
  const names: string[] = [];
  for (const { field, pageName } of fields) {
    const dirty = state.dirty.has(field.name);
    if (dirty) {
      names.push(field.name);
    }

    if (emptyCreate) {
      if (dirty && !field.validation.readOnly) {
        values.push([field.name, null]);
      }
      continue;
    }

    if (field.validation.readOnly) {
      const storedValue = storedValues === null ? null : draftOf(storedValues, field.name);
      if (field.validation.required && isEmptyDraft(field, storedValue)) {
        errors.push([field.name, [requiredMessage(field, pageName)]]);
      }
      continue;
    }

    const draft = draftOf(state.drafts, field.name);
    if (dirty) {
      const check = validateField(field, pageName, draft);
      if (!check.ok) {
        errors.push([field.name, check.messages]);
      } else {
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
  let countNeedsRefresh = false;
  let relocationCandidate: number | undefined;
  let backgroundCountSeq: number | undefined;
  let postWrite: { seq: number; read: PostWriteRead } | undefined;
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

  function acceptCount(seq: number): boolean {
    if (!isCurrent(seq)) {
      return false;
    }

    countNeedsRefresh = false;
    return true;
  }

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
    const operation = store.getState().busy;
    try {
      await task();
    } catch (error) {
      fail(seq, error, null);
    }

    const state = store.getState();
    if (isCurrent(seq) && state.requestSeq === seq && state.busy === null) {
      if (operation !== null && operation !== 'loading' && state.relocationPending) {
        await runRelocation(relocationCandidate);
      } else if (countNeedsRefresh) {
        await runCount(true);
      }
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
    retryFor: (position: number, exhausted: boolean) => RetryRequest,
    provisional: number,
    recovering: boolean,
    relocation?: RelocationRecovery,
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

        if (relocation !== undefined && keepVanishedDraft(seq, relocation.record, count)) {
          return;
        }
        if (count === 0) {
          acceptCount(seq);
          store.dispatch({ type: 'enteredNew', seq, count, notice });
          return;
        }

        target = clampPosition(target ?? pick(count), count);
        const record = await reads.getRecordAt(viewId, target, includeDeleted);
        // Relocation leaves editing enabled, so there may be a new draft since the count returned.
        if (relocation !== undefined && keepVanishedDraft(seq, relocation.record, count)) {
          return;
        }
        if (!acceptCount(seq)) {
          return;
        }

        // Keep the requested ordinal and its selected-set count; the DTO describes a later, status-specific snapshot.
        store.dispatch({
          type: 'recordLoaded',
          seq,
          record,
          position: target,
          count,
          notice,
        });
        return;
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }

        const canReportFailure = relocation?.background !== true || store.getState().pendingError === null;
        if (isProblem(error, 404, POSITION_OUT_OF_RANGE)) {
          if (attempts < MAX_RECOVERY_ATTEMPTS) {
            attempts++;
            continue;
          }
          if (canReportFailure) {
            store.dispatch({ type: 'requestFailed', error, retry: retryFor(target ?? provisional, true), seq });
          }
        } else if (canReportFailure) {
          fail(seq, error, retryFor(target ?? provisional, false));
        }
        return;
      }
    }
  }

  const loadAtRetry = (position: number): RetryRequest => ({ kind: 'loadAt', position });

  function keepVanishedDraft(seq: number, record: RecordDto, count: number): boolean {
    if (!hasUnsavedChanges(store.getState()) || !acceptCount(seq)) {
      return false;
    }

    store.dispatch({
      type: 'recordRelocated', seq, result: { kind: 'unplaced', record, count, notice: RECORD_GONE_NOTICE },
    });
    return true;
  }

  /** The vanished-record recovery: the notice first, then the record nearest the preferred position. */
  async function recover(
    seq: number,
    preferred: number,
    notice: string | null,
    retryFor: (position: number) => RetryRequest = loadAtRetry,
    relocation?: RelocationRecovery,
  ): Promise<void> {
    if (!isCurrent(seq)) {
      return;
    }

    if (notice !== null) {
      store.dispatch({ type: 'noticeShown', message: notice, seq });
    }

    await loadNear(seq, () => preferred, notice, retryFor, preferred, true, relocation);
  }

  function preferredPosition(): number {
    return numericPosition(store.getState().position) ?? 1;
  }

  async function runMount(position: number): Promise<void> {
    const seq = begin('loading');
    const retryFor = (target: number, exhausted: boolean): RetryRequest =>
      exhausted ? loadAtRetry(target) : { kind: 'mount', position: target };
    await settle(seq, () => loadNear(seq, () => position, null, retryFor, position, false));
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
    if (state.relocationPending && state.record !== null && (move === 'previous' || move === 'next')) {
      const record = state.record;
      await settle(seq, () => moveFromUnplaced(seq, move, record));
      return;
    }

    const provisional = clampPosition(moveTarget(move, state.position, state.count), state.count);
    await settle(seq, () =>
      loadNear(seq, (count) => moveTarget(move, state.position, count), null, loadAtRetry, provisional, false),
    );
  }

  /** A relative move needs the shown record's position; leave its drafts in place if there is no move to make. */
  async function moveFromUnplaced(seq: number, move: RelativeMove, record: RecordDto): Promise<void> {
    const { viewId, includeDeleted } = store.getState();
    try {
      const result = await locateRecord(
        readsFor(seq), viewId, record.globalRecordId, includeDeleted, undefined, () => isCurrent(seq),
      );
      if (!isCurrent(seq)) {
        return;
      }

      if (result.kind === 'located' && canMove(result, move)) {
        const target = moveTarget(move, result.position, result.count);
        await loadNear(seq, () => target, null, loadAtRetry, target, false);
      } else {
        showLocateResult(seq, result, true);
      }
    } catch (error) {
      if (!isCurrent(seq)) {
        return;
      }

      if (isProblem(error, 404, RECORD_NOT_FOUND)) {
        await recover(seq, includeDeleted ? 1 : record.position, RECORD_GONE_NOTICE);
      } else {
        fail(seq, error, { kind: 'move', move });
      }
    }
  }

  function showLocateResult(seq: number, result: LocateResult, keepDrafts: boolean): void {
    if (!acceptCount(seq)) {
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
  }

  /** Opens a record by id at the ordinal locateRecord finds; a record that no longer exists runs the recovery. */
  async function showLocated(
    seq: number,
    id: string,
    candidate: number | 'last' | undefined,
    keepDrafts: boolean,
    preferred = preferredPosition(),
    retryOverride?: RetryRequest,
  ): Promise<void> {
    const { viewId, includeDeleted } = store.getState();
    const retry: RetryRequest = retryOverride ?? { kind: 'open', id, candidate, keepDrafts, preferred };
    try {
      const result = await locateRecord(readsFor(seq), viewId, id, includeDeleted, candidate, () => isCurrent(seq));
      showLocateResult(seq, result, keepDrafts);
    } catch (error) {
      if (!isCurrent(seq)) {
        return;
      }

      if (isProblem(error, 404, RECORD_NOT_FOUND)) {
        await recover(
          seq, preferred, RECORD_GONE_NOTICE, retryOverride !== undefined || keepDrafts ? () => retry : loadAtRetry,
        );
        return;
      }

      fail(seq, error, retry);
    }
  }

  async function runOpen(
    id: string,
    candidate: number | 'last' | undefined,
    keepDrafts: boolean,
    preferred?: number,
  ): Promise<void> {
    const seq = begin('loading');
    await settle(seq, () => showLocated(seq, id, candidate, keepDrafts, preferred));
  }

  /** A toggle supersedes the read and restarts it in the selected set, never repeating the write. */
  async function runPostWriteRead(read: PostWriteRead): Promise<void> {
    const seq = begin('loading');
    const retry: RetryRequest = { kind: 'postWrite', read };
    const retryFor = (): RetryRequest => retry;
    postWrite = { seq, read };
    await settle(seq, async () => {
      const { includeDeleted } = store.getState();
      const preferred = includeDeleted ? read.inclusivePosition ?? 1 : read.activePosition;
      if (read.kind === 'recover') {
        await recover(seq, preferred, RECORD_GONE_NOTICE, retryFor);
      } else if (read.kind === 'delete' && !includeDeleted) {
        await loadNear(seq, () => preferred, null, retryFor, preferred, false);
      } else {
        const candidate = read.kind === 'delete' ? read.inclusivePosition : read.candidate;
        await showLocated(seq, read.id, candidate, read.kind === 'save', preferred, retry);
      }
    });
    if (postWrite?.seq === seq) {
      postWrite = undefined;
    }
  }

  /** Acknowledge the saved identity and drafts before a separate read locates it over the selected set. */
  async function showSavedLocated(
    seq: number,
    record: RecordDto,
    snapshot: SaveSnapshot,
    candidate: 'last' | undefined,
    fallbackCount: number,
    inclusivePosition = 1,
  ): Promise<void> {
    if (!isCurrent(seq)) {
      return;
    }

    store.dispatch({ type: 'recordSaved', seq, record, position: null, count: fallbackCount, notice: null, snapshot });
    await runPostWriteRead({
      kind: 'save', id: record.globalRecordId, candidate, activePosition: record.position, inclusivePosition,
    });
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

      // The response carries the active ordinal; use it directly if that is still the selected set.
      if (!store.getState().includeDeleted) {
        if (!acceptCount(seq)) {
          return;
        }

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

  function positionsBeforeWrite(state: RecordSessionState): { activePosition: number; inclusivePosition?: number } {
    return {
      activePosition: (state.includeDeleted ? null : numericPosition(state.position)) ?? state.record?.position ?? 1,
      inclusivePosition: state.includeDeleted ? numericPosition(state.position) ?? undefined : undefined,
    };
  }

  async function runUpdate(id: string, values: Values, snapshot: SaveSnapshot): Promise<void> {
    const seq = begin('saving');
    const before = store.getState();
    const positions = positionsBeforeWrite(before);
    await settle(seq, async () => {
      let updated: RecordDto;
      try {
        updated = await deps.updateRecord(before.viewId, id, { values });
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }

        if (isProblem(error, 409, RECORD_DELETED)) {
          // The conflict carries no selected-set count; refresh it after the editor goes read-only.
          countNeedsRefresh = true;
          store.dispatch({ type: 'deletedConflict', seq });
          return;
        }

        if (isProblem(error, 404, RECORD_NOT_FOUND)) {
          await runPostWriteRead({ kind: 'recover', ...positions });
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
        if (!acceptCount(seq)) {
          return;
        }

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

      if (before.includeDeleted && !after.relocationPending) {
        // An update moves no record, so a known inclusive ordinal stays.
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

      // The active ordinal in the response cannot place a record in the inclusive set.
      await showSavedLocated(seq, updated, snapshot, undefined, after.count, positions.inclusivePosition);
    });
  }

  async function runDelete(id: string): Promise<void> {
    const seq = begin('deleting');
    const before = store.getState();
    const positions = positionsBeforeWrite(before);
    await settle(seq, async () => {
      try {
        await deps.deleteRecord(before.viewId, id);
      } catch (error) {
        if (!isCurrent(seq)) {
          return;
        }

        if (isProblem(error, 404, RECORD_NOT_FOUND)) {
          await runPostWriteRead({ kind: 'recover', ...positions });
          return;
        }

        fail(seq, error, { kind: 'delete', id });
        return;
      }

      if (!isCurrent(seq)) {
        return;
      }

      store.dispatch({ type: 'recordDeleted', seq });
      await runPostWriteRead({ kind: 'delete', id, ...positions });
    });
  }

  /** Verifies the shown row in the selected set without delaying a grid Open or starting a new editor session. */
  async function runRelocation(candidate?: number, retryingRelocation = false): Promise<void> {
    const { viewId, includeDeleted, record, relocationPending } = store.getState();
    if (record === null || !relocationPending) {
      return;
    }

    const seq = nextSeq();
    store.dispatch({ type: 'backgroundReadStarted', seq, retryingRelocation });
    const retry: RetryRequest = { kind: 'relocate', candidate };
    try {
      const result = await locateRecord(
        readsFor(seq), viewId, record.globalRecordId, includeDeleted, candidate, () => isCurrent(seq),
      );
      if (acceptCount(seq)) {
        store.dispatch({ type: 'recordRelocated', seq, result });
      }
    } catch (error) {
      if (!isCurrent(seq)) {
        return;
      }

      if (isProblem(error, 404, RECORD_NOT_FOUND)) {
        await recover(seq, candidate ?? record.position, RECORD_GONE_NOTICE, () => retry, { record, background: !retryingRelocation });
      } else if (retryingRelocation || store.getState().pendingError === null) {
        // An automatic read must not replace a write or navigation Retry already on screen.
        fail(seq, error, retry);
      }
    }
  }

  async function runCount(background = false): Promise<void> {
    const seq = background ? nextSeq() : begin('loading');
    if (background) {
      backgroundCountSeq = seq;
      store.dispatch({ type: 'backgroundReadStarted', seq });
    }

    const { viewId, includeDeleted } = store.getState();
    try {
      const { count } = await readsFor(seq).countRecords(viewId, includeDeleted);
      if (acceptCount(seq)) {
        store.dispatch({ type: 'countLoaded', count, seq });
      }
    } catch (error) {
      // A failed refresh must not replace a write or navigation Retry already on screen.
      if (!background || store.getState().pendingError === null) {
        fail(seq, error, { kind: 'count' });
      }
    } finally {
      if (backgroundCountSeq === seq) {
        backgroundCountSeq = undefined;
      }
    }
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
      // Keep it unclamped for Retry if that count cannot be read.
      const seq = begin('loading');
      await settle(seq, () =>
        loadNear(seq, () => entry, null, loadAtRetry, entry, false),
      );
    },

    newRecord() {
      const state = store.getState();
      if (!canCreate(state)) {
        return;
      }

      // A count already in flight for this set is also the count to show on New.
      const counting = backgroundCountSeq === state.requestSeq;
      store.dispatch({ type: 'enteredNew', seq: counting ? state.requestSeq : nextSeq(), count: state.count, notice: null });
      if (countNeedsRefresh && !counting) {
        void runCount(true);
      }
    },

    edit(field, draft) {
      store.dispatch({ type: 'edited', field, draft });
    },

    checkField(name) {
      const state = store.getState();
      if (isRecordReadOnly(state) || !state.dirty.has(name)) {
        return;
      }

      const dataField = dataFieldsOf(state.definition).find(({ field }) => field.name === name);
      if (dataField === undefined || dataField.field.validation.readOnly) {
        return;
      }

      const { field, pageName } = dataField;
      const check = validateField(field, pageName, draftOf(state.drafts, name));
      if (!check.ok) {
        store.dispatch({ type: 'fieldChecked', field: name, messages: check.messages });
      }
    },

    async save(expectedLoadSeq) {
      const state = store.getState();
      if ((expectedLoadSeq !== undefined && expectedLoadSeq !== state.loadSeq) || !canSave(state)) {
        return;
      }

      store.dispatch({ type: 'saveFeedbackCleared' });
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

      countNeedsRefresh = true;
      // Keep the last known ordinal for recovery and verification, even if a write interrupts the read.
      relocationCandidate = numericPosition(state.position) ?? (state.relocationPending ? relocationCandidate : undefined);
      store.dispatch({ type: 'includeDeletedChanged', includeDeleted });
      // A write or save check keeps its request; if it leaves the row unplaced, settle locates it in the new set.
      if (state.busy !== null && state.busy !== 'loading') {
        return;
      }

      if (state.busy === 'loading' && postWrite?.seq === state.requestSeq) {
        await runPostWriteRead(postWrite.read);
      } else if (state.busy === 'loading' && state.record === null && state.position !== 'new') {
        // The initial load is still in flight in the other set.
        await runMount(initialPosition);
      } else if (store.getState().relocationPending) {
        await runRelocation(relocationCandidate);
      } else {
        await runCount(true);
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
        case 'move':
          await runMove(request.move);
          return;
        case 'open':
          await runOpen(request.id, request.candidate, request.keepDrafts === true, request.preferred);
          return;
        case 'relocate':
          await runRelocation(request.candidate, true);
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
        case 'postWrite':
          await runPostWriteRead(request.read);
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

      store.dispatch({ type: 'saveFeedbackCleared' });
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
