import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { StrictMode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, createApi } from '../api/client';
import type { CountResponse, FieldDef, FormDefinition, PageDef, RecordDto, Values } from '../api/contract';
import { maxLengthMessage, requiredMessage } from '../validation/messages';
import {
  DELETED_NOTICE,
  MAX_RECOVERY_ATTEMPTS,
  MAX_UNCERTAIN_CANDIDATES,
  POSITION_CHANGED_NOTICE,
  RECORD_GONE_NOTICE,
  UNEXPECTED_ERROR_MESSAGE,
  canCreate,
  canDelete,
  canMove,
  canSave,
  createSessionController,
  dataFieldsOf,
  draftFromScalar,
  findLateCommits,
  initialSessionState,
  isBlankQuery,
  isFieldEnabled,
  isRecordReadOnly,
  locateRecord,
  parseGoTo,
  permissionsOf,
  positionText,
  readSaveBaseline,
  recordSessionReducer,
} from './recordSession';
import type {
  Move,
  Position,
  RecordSessionAction,
  RecordSessionState,
  RetryRequest,
  SessionController,
  SessionDeps,
  SessionStore,
} from './recordSession';
import { useRecordSession } from './useRecordSession';

// The record session against an in-memory backend that applies the server's ordinal rules and logs its calls.

const VIEW_ID = 7;

type FieldSpec = {
  name: string;
  fieldType: FieldDef['fieldType'];
  pageId: number;
  tabIndex: number;
  prompt?: string;
  validation?: Partial<FieldDef['validation']>;
};

function makeField(spec: FieldSpec): FieldDef {
  return {
    name: spec.name,
    fieldType: spec.fieldType,
    prompt: spec.prompt ?? spec.name,
    tabIndex: spec.tabIndex,
    pageId: spec.pageId,
    unsupported: false,
    unsupportedType: null,
    validation: {
      required: false,
      readOnly: false,
      maxLength: null,
      lower: null,
      upper: null,
      pattern: null,
      ...spec.validation,
    },
    options: null,
  };
}

const headingField = makeField({ name: 'Heading', fieldType: 'label', pageId: 1, tabIndex: 1, prompt: 'About the person' });
const nameField = makeField({ name: 'Name', fieldType: 'text', pageId: 1, tabIndex: 2, validation: { maxLength: 10 } });
const ageField = makeField({ name: 'Age', fieldType: 'number', pageId: 1, tabIndex: 3, validation: { lower: 0, upper: 120 } });
const visitedField = makeField({ name: 'Visited', fieldType: 'checkbox', pageId: 2, tabIndex: 1 });
const codeField = makeField({ name: 'Code', fieldType: 'text', pageId: 2, tabIndex: 2, validation: { readOnly: true } });

const personPage: PageDef = { pageId: 1, name: 'Person', position: 1, fields: [headingField, nameField, ageField] };
const visitPage: PageDef = { pageId: 2, name: 'Visit', position: 2, fields: [visitedField, codeField] };

const definition: FormDefinition = {
  viewId: VIEW_ID,
  name: 'Sample',
  pages: [personPage, visitPage],
  gridColumns: ['Name', 'Age', 'Visited', 'Code'],
  unsupportedCheckCode: [],
};

/** The drafts of a new record: one null per data field; the label has none. */
const BLANK_VALUES: Values = { Name: null, Age: null, Visited: null, Code: null };

type Row = { globalRecordId: string; uniqueKey: number; recStatus: 0 | 1; values: Values };

const idOf = (uniqueKey: number): string => `rec-${String(uniqueKey).padStart(4, '0')}`;

function row(uniqueKey: number, recStatus: 0 | 1, values: Values): Row {
  return { globalRecordId: idOf(uniqueKey), uniqueKey, recStatus, values: { ...BLANK_VALUES, ...values } };
}

// Five records in UniqueKey order. The one keyed 30 is soft-deleted, so the active set holds four.
const SAMPLE_ROWS: readonly Row[] = [
  row(10, 1, { Name: 'Ann', Age: 34, Visited: true, Code: 'A1' }),
  row(20, 1, { Name: 'Ben', Age: 41, Visited: false, Code: 'B2' }),
  row(30, 0, { Name: 'Cy', Age: 29, Code: 'C3' }),
  row(40, 1, { Name: 'Dee', Age: 57, Visited: true }),
  row(50, 1, { Name: 'Eve', Visited: false, Code: 'E5' }),
];

function problem(status: number, code: string, errors: { [key: string]: string[] } | null = null): ApiError {
  return new ApiError({ status, code, detail: `The request failed with ${code}.`, errors });
}

function networkFailure(): ApiError {
  return new ApiError({ status: 0, code: 'network_error', detail: 'The server could not be reached.', network: true });
}

type Method = keyof SessionDeps;
type Call = { method: Method; args: unknown[] };

const call = (method: Method, ...args: unknown[]): Call => ({ method, args });

type HeldCreate = { commitLate(): RecordDto };

type FakeStore = SessionDeps & {
  readonly calls: Call[];
  callsOf(method: Method): Call[];
  /** The next call of the method is logged and then rejected with the error. */
  failNext(method: Method, error: ApiError): void;
  /** Runs the effect once the next call of the method has computed its result: another writer between two calls. */
  afterNext(method: Method, effect: () => void): void;
  /** The next create gets no response and writes nothing until commitLate appends its row. */
  holdCreate(): HeldCreate;
  /** Another writer's create; it is not logged as a call. */
  addRow(values: Values): RecordDto;
  /** Another writer's soft delete or restore. */
  setStatus(id: string, recStatus: 0 | 1): void;
  /** Removes the row entirely, as if it never existed. */
  erase(id: string): void;
  /** Leaves the row readable by id but out of every count and ordinal. */
  hide(id: string): void;
};

function createFakeStore(initial: readonly Row[]): FakeStore {
  const rows: Row[] = initial.map((entry) => ({ ...entry, values: { ...entry.values } }));
  const calls: Call[] = [];
  const failures = new Map<Method, ApiError>();
  const effects = new Map<Method, () => void>();
  const hidden = new Set<string>();
  let hold: { values: Values | null } | null = null;

  function ordered(includeDeleted: boolean): Row[] {
    return rows
      .filter((entry) => !hidden.has(entry.globalRecordId) && (includeDeleted || entry.recStatus === 1))
      .sort((a, b) => a.uniqueKey - b.uniqueKey);
  }

  // The server's rule: an active record's position and count are over the active set, a deleted one's over every row.
  function toDto(entry: Row): RecordDto {
    const set = ordered(entry.recStatus === 0);
    return {
      globalRecordId: entry.globalRecordId,
      uniqueKey: entry.uniqueKey,
      recStatus: entry.recStatus,
      position: set.filter((other) => other.uniqueKey <= entry.uniqueKey).length,
      count: set.length,
      values: { ...entry.values },
    };
  }

  function find(id: string): Row {
    const entry = rows.find((candidate) => candidate.globalRecordId === id);
    if (entry === undefined) {
      throw problem(404, 'record_not_found');
    }

    return entry;
  }

  function append(values: Values): RecordDto {
    const lastKey = rows.reduce((max, entry) => Math.max(max, entry.uniqueKey), 0);
    const entry = row(lastKey + 10, 1, values);
    rows.push(entry);
    return toDto(entry);
  }

  function enter(method: Method, args: unknown[], viewId: number): void {
    calls.push({ method, args });
    const failure = failures.get(method);
    if (failure !== undefined) {
      failures.delete(method);
      throw failure;
    }

    if (viewId !== VIEW_ID) {
      throw problem(404, 'form_not_found');
    }
  }

  function leave<T>(method: Method, result: T): T {
    const effect = effects.get(method);
    if (effect !== undefined) {
      effects.delete(method);
      effect();
    }

    return result;
  }

  return {
    calls,
    callsOf: (method) => calls.filter((entry) => entry.method === method),
    failNext(method, error) {
      failures.set(method, error);
    },
    afterNext(method, effect) {
      effects.set(method, effect);
    },
    holdCreate() {
      const held: { values: Values | null } = { values: null };
      hold = held;
      return {
        commitLate() {
          if (held.values === null) {
            throw new Error('The held create was never sent.');
          }

          return append(held.values);
        },
      };
    },
    addRow: (values) => append(values),
    setStatus(id, recStatus) {
      find(id).recStatus = recStatus;
    },
    erase(id) {
      rows.splice(rows.indexOf(find(id)), 1);
    },
    hide(id) {
      hidden.add(id);
    },

    async countRecords(viewId, includeDeleted): Promise<CountResponse> {
      enter('countRecords', [viewId, includeDeleted], viewId);
      return leave('countRecords', { count: ordered(includeDeleted).length });
    },
    async getRecordAt(viewId, position, includeDeleted) {
      enter('getRecordAt', [viewId, position, includeDeleted], viewId);
      const set = ordered(includeDeleted);
      if (!Number.isInteger(position) || position < 1 || position > set.length) {
        throw problem(404, 'position_out_of_range');
      }

      return leave('getRecordAt', toDto(set[position - 1]));
    },
    async getRecord(viewId, globalRecordId) {
      enter('getRecord', [viewId, globalRecordId], viewId);
      return leave('getRecord', toDto(find(globalRecordId)));
    },
    async createRecord(viewId, body) {
      enter('createRecord', [viewId, { values: { ...body.values } }], viewId);
      if (hold !== null) {
        const held = hold;
        hold = null;
        held.values = { ...body.values };
        throw networkFailure();
      }

      return leave('createRecord', append(body.values));
    },
    async updateRecord(viewId, globalRecordId, body) {
      enter('updateRecord', [viewId, globalRecordId, { values: { ...body.values } }], viewId);
      const entry = find(globalRecordId);
      if (entry.recStatus === 0) {
        throw problem(409, 'record_deleted');
      }

      entry.values = { ...entry.values, ...body.values };
      return leave('updateRecord', toDto(entry));
    },
    async deleteRecord(viewId, globalRecordId) {
      enter('deleteRecord', [viewId, globalRecordId], viewId);
      find(globalRecordId).recStatus = 0;
      leave('deleteRecord', undefined);
    },
  };
}

type TestStore = SessionStore & { readonly state: RecordSessionState };

function makeStore(initial: RecordSessionState): TestStore {
  let current = initial;
  return {
    getState: () => current,
    dispatch(action: RecordSessionAction) {
      current = recordSessionReducer(current, action);
    },
    get state() {
      return current;
    },
  };
}

type Harness = { fake: FakeStore; store: TestStore; controller: SessionController };

type HarnessOptions = {
  rows?: readonly Row[];
  includeDeleted?: boolean;
  initialPosition?: number;
  form?: FormDefinition;
};

function setup(options: HarnessOptions = {}): Harness {
  const fake = createFakeStore(options.rows ?? SAMPLE_ROWS);
  const store = makeStore(initialSessionState(options.form ?? definition, options.includeDeleted ?? false));
  const controller = createSessionController(fake, store, { initialPosition: options.initialPosition });
  return { fake, store, controller };
}

async function mounted(options: HarnessOptions = {}): Promise<Harness> {
  const harness = setup(options);
  await harness.controller.mount();
  return harness;
}

const WRITES: readonly Method[] = ['createRecord', 'updateRecord', 'deleteRecord'];

function writesOf(fake: FakeStore): Call[] {
  return fake.calls.filter((entry) => WRITES.includes(entry.method));
}

function callsSince(fake: FakeStore, mark: number): Call[] {
  return fake.calls.slice(mark);
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((accept, deny) => {
    resolve = accept;
    reject = deny;
  });
  return { promise, resolve, reject };
}

function shownRecord(state: RecordSessionState): RecordDto {
  if (state.record === null) {
    throw new Error('No record is shown.');
  }

  return state.record;
}

describe('isBlankQuery', () => {
  it.each([
    '0009', '000A', '000B', '000C', '000D', '0020', '0085', '00A0', '1680',
    '2000', '2001', '2002', '2003', '2004', '2005', '2006', '2007', '2008', '2009', '200A',
    '2028', '2029', '202F', '205F', '3000',
  ])('accepts U+%s alone and repeated as blank', (hex) => {
    const whitespace = String.fromCharCode(Number.parseInt(hex, 16));
    expect(isBlankQuery(whitespace)).toBe(true);
    expect(isBlankQuery(whitespace.repeat(3))).toBe(true);
  });

  it.each<[string, string, boolean]>([
    ['empty string', '', true],
    ['U+0085 followed by a space', '\u0085 ', true],
    ['U+FEFF', '\ufeff', false],
    ['U+180E', '\u180e', false],
    ['U+200B', '\u200b', false],
    ['a letter', 'a', false],
    ['a letter between spaces', ' a ', false],
  ])('classifies %s using the server rule', (_label, q, blank) => {
    expect(isBlankQuery(q)).toBe(blank);
  });
});

it.each([5, false, null])('preserves the scalar %j as a text-field draft', (value) => {
  expect(draftFromScalar(nameField, value)).toBe(value);
});

const MOVES: readonly Move[] = ['first', 'previous', 'next', 'last'];
const NO_MOVES: Record<Move, boolean> = { first: false, previous: false, next: false, last: false };

describe('position display and toolbar moves', () => {
  const initial = initialSessionState(definition);
  const failed = recordSessionReducer(initial, {
    type: 'requestFailed',
    error: networkFailure(),
    retry: { kind: 'mount', position: 1 },
  });

  it.each<[string, Parameters<typeof positionText>[0], string]>([
    ['known ordinal', { position: 3, count: 4 }, '[3] of 4'],
    ['new record', { position: 'new', count: 4 }, 'New of 4'],
    ['unknown ordinal', { position: null, count: 4 }, '\u2013 of 4'],
    ['empty set', { ...initial, position: 'new' }, 'New of 0'],
    ['zero count without record context', { position: null, count: 0 }, '\u2013 of 0'],
    [
      'shown deleted record in an empty active set',
      { ...initial, record: { ...SAMPLE_ROWS[2], position: 1, count: 1 } },
      '\u2013 of 0',
    ],
    ['refreshed positive count without a record', { ...failed, count: 4 }, '\u2013 of 4'],
    ['initial load', initial, ''],
    ['failed first load', failed, ''],
  ])('formats the position for %s', (_label, state, text) => {
    expect(positionText(state)).toBe(text);
  });

  it.each<[string, Position, number, Record<Move, boolean>]>([
    ['at 1', 1, 4, { first: false, previous: false, next: true, last: true }],
    ['in the middle', 2, 4, { first: true, previous: true, next: true, last: true }],
    ['at N', 4, 4, { first: true, previous: true, next: false, last: false }],
    ['at 1 of 1', 1, 1, NO_MOVES],
    ['on New', 'new', 4, { first: true, previous: true, next: false, last: false }],
    ['on New of an empty set', 'new', 0, NO_MOVES],
    ['before the first load of an empty set', null, 0, NO_MOVES],
    ['at an unknown ordinal', null, 4, { first: true, previous: false, next: false, last: true }],
  ])('canMove %s', (_label, position, count, expected) => {
    const moves = Object.fromEntries(MOVES.map((move) => [move, canMove({ position, count }, move)]));
    expect(moves).toEqual(expected);
  });

  it.each<[string, { position: number } | { message: string }]>([
    ['abc', { message: 'Enter a position from 1 to 4.' }],
    ['1.5', { message: 'Enter a position from 1 to 4.' }],
    ['', { message: 'Enter a position from 1 to 4.' }],
    ['0', { position: 1 }],
    ['99', { position: 4 }],
    [' 2 ', { position: 2 }],
  ])('parseGoTo reads "%s" against a count of 4', (text, expected) => {
    expect(parseGoTo(text, 4)).toEqual(expected);
  });
});

describe('record navigation', () => {
  let h: Harness;

  beforeEach(() => {
    h = setup();
  });

  // Reads never write: no navigation sends a create, an update or a delete.
  afterEach(() => {
    expect(writesOf(h.fake)).toEqual([]);
  });

  it('keeps the position display empty until the first record of the active set loads', async () => {
    const holdCount = deferred<undefined>();
    const holdRecord = deferred<undefined>();
    const { countRecords, getRecordAt } = h.fake;
    vi.spyOn(h.fake, 'countRecords').mockImplementationOnce(async (...args) => {
      const count = await countRecords(...args);
      await holdCount.promise;
      return count;
    });
    vi.spyOn(h.fake, 'getRecordAt').mockImplementationOnce(async (...args) => {
      const record = await getRecordAt(...args);
      await holdRecord.promise;
      return record;
    });

    const mounting = h.controller.mount();
    expect(h.fake.calls).toEqual([call('countRecords', VIEW_ID, false)]);
    expect(positionText(h.store.state)).toBe('');

    holdCount.resolve(undefined);
    await waitFor(() => {
      expect(h.fake.calls).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 1, false)]);
    });
    expect(positionText(h.store.state)).toBe('');

    holdRecord.resolve(undefined);
    await mounting;
    expect(positionText(h.store.state)).toBe('[1] of 4');
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
    expect(h.store.state.drafts).toEqual({ Name: 'Ann', Age: 34, Visited: true, Code: 'A1' });
    expect(h.store.state.busy).toBeNull();
  });

  it('does not read a position when its count is superseded by the deleted toggle', async () => {
    const counts = vi.spyOn(h.fake, 'countRecords');
    const positions = vi.spyOn(h.fake, 'getRecordAt');
    const initial = h.controller.mount();
    const originalSignal = counts.mock.calls[0]?.[2]?.signal;
    expect(originalSignal?.aborted).toBe(false);

    const replacement = h.controller.setIncludeDeleted(true);
    expect(originalSignal?.aborted).toBe(true);
    await Promise.all([initial, replacement]);

    expect(h.fake.callsOf('countRecords')).toEqual([call('countRecords', VIEW_ID, false), call('countRecords', VIEW_ID, true)]);
    expect(h.fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 1, true)]);
    const replacementSignal = counts.mock.calls[1]?.[2]?.signal;
    expect(replacementSignal?.aborted).toBe(false);
    expect(positions.mock.calls[0]?.[3]?.signal).toBe(replacementSignal);
    expect(positionText(h.store.state)).toBe('[1] of 5');
  });

  it.each(['rejects on abort', 'resolves despite abort'])('ignores an obsolete record read that %s', async (outcome) => {
    await h.controller.mount();
    const held = deferred<RecordDto>();
    const getRecord = vi.spyOn(h.fake, 'getRecord').mockImplementationOnce((_viewId, _id, options) => {
      if (outcome === 'rejects on abort') {
        options?.signal?.addEventListener('abort', () => held.reject(networkFailure()), { once: true });
      }
      return held.promise;
    });
    const opening = h.controller.open('rec-0020');
    const signal = getRecord.mock.calls[0]?.[2]?.signal;
    expect(signal?.aborted).toBe(false);

    const count = deferred<CountResponse>();
    vi.spyOn(h.fake, 'countRecords').mockReturnValueOnce(count.promise);
    const replacement = h.controller.mount();
    const loading = h.store.state;
    expect(signal?.aborted).toBe(true);
    if (outcome === 'resolves despite abort') {
      held.resolve(NEXT_RECORD);
    }
    await opening;
    expect(h.store.state).toBe(loading);

    count.resolve({ count: 4 });
    await replacement;
    expect(h.store.state.pendingError).toBeNull();
    expect(h.store.state.notice).toBeNull();
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
  });

  it('mounts at the initial position, counted over the active set', async () => {
    h = await mounted({ initialPosition: 3 });

    expect(h.fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 3, false)]);
    expect(shownRecord(h.store.state).uniqueKey).toBe(40);
    expect(positionText(h.store.state)).toBe('[3] of 4');
  });

  it('makes no call for previous or first at the start', async () => {
    await h.controller.mount();
    const settled = h.store.state;
    const mark = h.fake.calls.length;

    await h.controller.previous();
    await h.controller.first();

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toBe(settled);
  });

  it.each([2, 4])('moves to First from position %i with a fresh active count', async (initialPosition) => {
    h = await mounted({ initialPosition });
    expect(h.store.state).toMatchObject({ position: initialPosition, count: 4 });
    h.fake.addRow({ Name: 'Fay' });

    const mark = h.fake.calls.length;
    await h.controller.first();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 1, false)]);
    expect(h.store.state).toMatchObject({ position: 1, count: 5, record: { globalRecordId: 'rec-0010' } });
  });

  it('steps next and previous from the middle with a fresh count', async () => {
    h = await mounted({ initialPosition: 2 });

    let mark = h.fake.calls.length;
    await h.controller.next();
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 3, false)]);
    expect(positionText(h.store.state)).toBe('[3] of 4');
    expect(shownRecord(h.store.state).uniqueKey).toBe(40);

    mark = h.fake.calls.length;
    await h.controller.previous();
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 2, false)]);
    expect(positionText(h.store.state)).toBe('[2] of 4');
    expect(shownRecord(h.store.state).uniqueKey).toBe(20);
  });

  it.each<[boolean, number]>([
    [false, 4],
    [true, 6],
  ])('keeps the selected-set count on Last after a concurrent insert (includeDeleted=%s)', async (includeDeleted, count) => {
    h = await mounted({ includeDeleted, rows: [...SAMPLE_ROWS, row(35, 0, {})] });
    h.fake.afterNext('countRecords', () => h.fake.addRow({ Name: 'Fay' }));
    const mark = h.fake.calls.length;

    await h.controller.last();

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, includeDeleted),
      call('getRecordAt', VIEW_ID, count, includeDeleted),
    ]);
    expect(shownRecord(h.store.state)).toMatchObject({ uniqueKey: 50, position: 4, count: 5 });
    expect(h.store.state.position).toBe(count);
    expect(h.store.state.count).toBe(count);
  });

  it('goes to the last record, where next and last make no call', async () => {
    await h.controller.mount();

    let mark = h.fake.calls.length;
    await h.controller.last();
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 4, false)]);
    expect(positionText(h.store.state)).toBe('[4] of 4');
    expect(shownRecord(h.store.state).uniqueKey).toBe(50);

    const settled = h.store.state;
    mark = h.fake.calls.length;
    await h.controller.next();
    await h.controller.last();
    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toBe(settled);
  });

  it.each([1, 2, 4])('enters New from position %i without a call, then steps back to the last record', async (initialPosition) => {
    h = await mounted({ initialPosition });
    const { count } = h.store.state;
    expect(h.store.state.position).toBe(initialPosition);
    expect(count).toBe(4);
    h.controller.edit('Name', 'Draft');
    expect(h.store.state.dirty.has('Name')).toBe(true);

    let mark = h.fake.calls.length;
    h.controller.newRecord();
    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toMatchObject({ position: 'new', count, record: null });
    expect(h.store.state.drafts).toEqual(BLANK_VALUES);
    expect(h.store.state.dirty.size).toBe(0);

    mark = h.fake.calls.length;
    await h.controller.previous();
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, count, false)]);
    expect(h.store.state).toMatchObject({ position: count, count, record: { globalRecordId: 'rec-0050' } });
  });

  it('rejects a go-to entry that is not an integer and clamps one that is', async () => {
    await h.controller.mount();

    const mark = h.fake.calls.length;
    for (const entry of ['abc', '1.5', '']) {
      await h.controller.goTo(entry);
      expect(h.store.state.goToError).toBe('Enter a position from 1 to 4.');
    }
    expect(callsSince(h.fake, mark)).toEqual([]);

    const loads: [string, number][] = [['0', 1], ['99', 4], [' 2 ', 2]];
    for (const [entry, expected] of loads) {
      const before = h.fake.calls.length;
      await h.controller.goTo(entry);
      expect(callsSince(h.fake, before)).toEqual([
        call('countRecords', VIEW_ID, false),
        call('getRecordAt', VIEW_ID, expected, false),
      ]);
      expect(h.store.state.position).toBe(expected);
      expect(h.store.state.goToError).toBeNull();
    }
  });

  it.each<[string, readonly Row[]]>([
    ['no records', []],
    ['only a deleted record', [SAMPLE_ROWS[2]]],
  ])('enters New and makes no navigation calls when the form has %s', async (_label, rows) => {
    h = await mounted({ rows });

    const state = h.store.state;
    expect(state).toMatchObject({ position: 'new', count: 0, record: null });
    expect(h.fake.calls).toEqual([call('countRecords', VIEW_ID, false)]);
    expect(state.notice).toBeNull();
    expect(state.formError).toBeNull();
    expect(state.pendingError).toBeNull();
    expect(state.busy).toBeNull();

    const mark = h.fake.calls.length;
    for (const move of MOVES) {
      expect(canMove(state, move), move).toBe(false);
      await h.controller[move]();
      expect(callsSince(h.fake, mark), move).toEqual([]);
      expect(h.store.state, move).toBe(state);
    }

    await h.controller.goTo('1');
    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toBe(state);
  });

  it('hides deleted records until the deleted toggle includes them', async () => {
    await h.controller.mount();
    const keys = [shownRecord(h.store.state).uniqueKey];
    for (let step = 0; step < 3; step++) {
      await h.controller.next();
      keys.push(shownRecord(h.store.state).uniqueKey);
    }
    expect(keys).toEqual([10, 20, 40, 50]);

    await h.controller.setIncludeDeleted(true);
    expect(positionText(h.store.state)).toBe('[5] of 5');
    expect(shownRecord(h.store.state).uniqueKey).toBe(50);
    expect(canMove(h.store.state, 'next')).toBe(false);

    await h.controller.goTo('3');
    const state = h.store.state;
    expect(h.fake.callsOf('getRecordAt').at(-1)).toEqual(call('getRecordAt', VIEW_ID, 3, true));
    expect(shownRecord(state)).toMatchObject({ uniqueKey: 30, recStatus: 0 });
    expect(positionText(state)).toBe('[3] of 5');
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
  });

  it.each<[boolean, number, string, Call[]]>([
    [true, 3, '[4] of 5', [
      call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 3, true),
      call('getRecord', VIEW_ID, idOf(40)), call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 3, true), call('getRecordAt', VIEW_ID, 4, true),
    ]],
    [false, 4, '[3] of 4', [call('getRecord', VIEW_ID, idOf(40))]],
  ])('relocates the shown row after a deleted predecessor when toggled to %s without Open', async (
    includeDeleted, initialPosition, expectedPosition, reads,
  ) => {
    h = await mounted({ includeDeleted: !includeDeleted, initialPosition });
    const mark = h.fake.calls.length;

    await h.controller.setIncludeDeleted(includeDeleted);

    expect(callsSince(h.fake, mark)).toEqual(reads);
    expect(positionText(h.store.state)).toBe(expectedPosition);
    expect(h.store.state).toMatchObject({
      includeDeleted, busy: null, relocationPending: false, notice: null, record: { globalRecordId: idOf(40) },
    });
  });

  it('opens a grid row immediately and ignores a late relocation result', async () => {
    await h.controller.mount();
    const held = deferred<RecordDto>();
    const reading = deferred<AbortSignal | undefined>();
    vi.spyOn(h.fake, 'getRecordAt').mockImplementationOnce((_viewId, _ordinal, _includeDeleted, options) => {
      reading.resolve(options?.signal);
      return held.promise;
    });

    const toggled = h.controller.setIncludeDeleted(true);
    const signal = await reading.promise;
    expect(h.store.state).toMatchObject({ includeDeleted: true, busy: null, position: null });
    expect(signal?.aborted).toBe(false);
    h.fake.addRow({ Name: 'Extra' });
    const opening = h.controller.open(idOf(30), 3);
    expect(h.store.state.busy).toBe('loading');
    expect(signal?.aborted).toBe(true);
    await opening;

    const opened = h.store.state;
    held.resolve(ACTIVE_RECORD);
    await toggled;
    expect(h.store.state).toBe(opened);
    expect(opened).toMatchObject({ position: 3, count: 6, record: { globalRecordId: idOf(30) } });
  });

  it.each(['another toggle', 'New'])('supersedes an unfinished relocation with %s', async (replacement) => {
    h = await mounted({ includeDeleted: true, initialPosition: 4 });
    const held = deferred<RecordDto>();
    const reads = vi.spyOn(h.fake, 'getRecord').mockReturnValueOnce(held.promise);
    const excluding = h.controller.setIncludeDeleted(false);
    const signal = reads.mock.calls[0]?.[2]?.signal;
    expect(signal?.aborted).toBe(false);

    if (replacement === 'another toggle') {
      await h.controller.setIncludeDeleted(true);
      expect(positionText(h.store.state)).toBe('[4] of 5');
    } else {
      h.controller.newRecord();
      await waitFor(() => expect(positionText(h.store.state)).toBe('New of 4'));
    }
    const settled = h.store.state;
    expect(signal?.aborted).toBe(true);
    held.resolve(dto(SAMPLE_ROWS[3], 3, 4));
    await excluding;
    expect(h.store.state).toBe(settled);
  });

  it.each<[Move, number, number]>([['previous', 30, 3], ['next', 50, 5]])(
    'locates the shown record before moving %s while toggle reconciliation is pending', async (move, key, position) => {
      h = await mounted({ initialPosition: 3 });
      const toggled = h.controller.setIncludeDeleted(true);
      expect(h.store.state.position).toBeNull();
      expect(canMove(h.store.state, move)).toBe(true);
      const moving = h.controller[move]();
      await Promise.all([toggled, moving]);

      expect(h.fake.callsOf('getRecord')).toContainEqual(call('getRecord', VIEW_ID, idOf(40)));
      expect(h.store.state).toMatchObject({ position, count: 5, record: { uniqueKey: key } });
    },
  );

  it('keeps the editor session and its drafts, overrides and errors when relocating at the first boundary', async () => {
    await h.controller.mount();
    h.controller.edit('Name', 'Kept');
    h.controller.patchFields({ fieldStates: { Age: 'disabled' }, markDirty: false });
    h.store.dispatch({ type: 'localValidationFailed', errors: { Name: ['Check the name.'] } });
    h.store.dispatch({ type: 'noticeShown', message: 'A field event failed.' });
    const before = h.store.state;
    const mark = h.fake.calls.length;

    await h.controller.setIncludeDeleted(true);

    const state = h.store.state;
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 1, true)]);
    expect(state).toMatchObject({ position: 1, count: 5, record: { uniqueKey: 10 }, notice: before.notice });
    expect(state.drafts).toBe(before.drafts);
    expect(state.dirty).toBe(before.dirty);
    expect(state.fieldStates).toBe(before.fieldStates);
    expect(state.fieldErrors).toBe(before.fieldErrors);
    expect(state.loadSeq).toBe(before.loadSeq);
    expect(canMove(state, 'first')).toBe(false);
    expect(canMove(state, 'previous')).toBe(false);
  });

  it.each([
    { origin: 'a loaded deleted row', initialPosition: 3, conflict: false, alreadyReadOnly: true, count: 4 },
    { origin: 'a save conflict', initialPosition: 4, conflict: true, alreadyReadOnly: true, count: 3 },
    { origin: 'a concurrent delete', initialPosition: 4, conflict: false, alreadyReadOnly: false, count: 3 },
  ])('shows the active count and deleted notice on toggling off after $origin', async ({
    initialPosition, conflict, alreadyReadOnly, count,
  }) => {
    h = await mounted({ includeDeleted: true, initialPosition });
    const id = shownRecord(h.store.state).globalRecordId;
    h.fake.setStatus(id, 0);
    if (conflict) {
      h.store.dispatch({ type: 'deletedConflict' });
    }
    expect(isRecordReadOnly(h.store.state)).toBe(alreadyReadOnly);
    const mark = h.fake.calls.length;
    const before = h.store.state;

    const toggling = h.controller.setIncludeDeleted(false);
    if (alreadyReadOnly) {
      expect(h.store.state.notice).toBe('This record has been deleted.');
    }
    await toggling;

    const state = h.store.state;
    expect(callsSince(h.fake, mark)).toEqual([
      ...(alreadyReadOnly ? [] : [call('getRecord', VIEW_ID, id)]), call('countRecords', VIEW_ID, false),
    ]);
    expect(positionText(state)).toBe(`\u2013 of ${count}`);
    expect(state).toMatchObject({ notice: 'This record has been deleted.', relocationPending: false, loadSeq: before.loadSeq });
    expect(shownRecord(state).globalRecordId).toBe(id);
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
  });

  it.each([
    { label: 'toggles on', startInclusive: false, toggle: true, position: '[4] of 5', notice: null },
    { label: 'toggles off', startInclusive: true, toggle: false, position: '\u2013 of 3', notice: 'This record has been deleted.' },
    { label: 'does not toggle', startInclusive: false, toggle: null, position: '\u2013 of 3', notice: null },
  ])('reconciles a held PUT conflict when the user $label', async ({ startInclusive, toggle, position, notice }) => {
    const h = await mounted({ includeDeleted: startInclusive, initialPosition: startInclusive ? 4 : 3 });
    const write = deferred<undefined>();
    const update = h.fake.updateRecord;
    vi.spyOn(h.fake, 'updateRecord').mockImplementationOnce(async (...args) => {
      await write.promise;
      return update(...args);
    });
    const id = idOf(40);
    h.controller.edit('Name', 'Kept');
    const { loadSeq, drafts, dirty } = h.store.state;
    const mark = h.fake.calls.length;
    const saving = h.controller.save();

    if (toggle !== null) {
      await h.controller.setIncludeDeleted(toggle);
      expect(h.store.state).toMatchObject({ busy: 'saving', relocationPending: true });
    }
    expect(callsSince(h.fake, mark)).toEqual([]);

    h.fake.afterNext(toggle === false ? 'getRecord' : 'countRecords', () => {
      expect(h.store.state).toMatchObject({ busy: null, loadSeq, notice });
    });
    h.fake.setStatus(id, 0);
    write.resolve(undefined);
    await saving;

    const state = h.store.state;
    expect(positionText(state)).toBe(position);
    expect(state).toMatchObject({ busy: null, relocationPending: false, notice, loadSeq, record: { globalRecordId: id } });
    expect(state.drafts).toBe(drafts);
    expect(state.dirty).toBe(dirty);
    expect(isRecordReadOnly(state)).toBe(true);
    expect(writesOf(h.fake)).toEqual([call('updateRecord', VIEW_ID, id, { values: { Name: 'Kept' } })]);
    const reads = callsSince(h.fake, mark + 1);
    if (toggle === true) {
      expect(reads).toEqual([
        call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 3, true),
        call('getRecord', VIEW_ID, id), call('countRecords', VIEW_ID, true),
        call('getRecordAt', VIEW_ID, 3, true), call('getRecordAt', VIEW_ID, 4, true),
      ]);
    } else {
      expect(reads).toEqual([
        ...(toggle === false ? [call('getRecord', VIEW_ID, id)] : []), call('countRecords', VIEW_ID, false),
      ]);
    }
  });

  it('resumes a toggle relocation interrupted by a PUT conflict', async () => {
    const h = await mounted({ initialPosition: 3 });
    const held = deferred<CountResponse>();
    const count = vi.spyOn(h.fake, 'countRecords').mockReturnValueOnce(held.promise);
    const toggling = h.controller.setIncludeDeleted(true);
    const signal = count.mock.calls[0]?.[2]?.signal;
    expect(signal?.aborted).toBe(false);
    const { loadSeq } = h.store.state;
    const mark = h.fake.calls.length;
    const id = idOf(40);
    h.fake.setStatus(id, 0);
    h.controller.edit('Name', 'Kept');

    await h.controller.save();

    const settled = h.store.state;
    expect(signal?.aborted).toBe(true);
    expect(callsSince(h.fake, mark).slice(0, 3)).toEqual([
      call('updateRecord', VIEW_ID, id, { values: { Name: 'Kept' } }),
      call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 3, true),
    ]);
    expect(settled).toMatchObject({
      busy: null, position: 4, count: 5, relocationPending: false, loadSeq,
      notice: null, record: { globalRecordId: id, recStatus: 0 }, drafts: { Name: 'Kept' },
    });
    held.resolve({ count: 99 });
    await toggling;
    expect(h.store.state).toBe(settled);
  });

  it.each(['PUT', 'DELETE'])('keeps the post-write locate when toggling during a successful %s', async (method) => {
    const h = await mounted({ initialPosition: 3 });
    const id = idOf(40);
    const updating = method === 'PUT';
    let toggling: Promise<void> | undefined;
    h.fake.afterNext(updating ? 'updateRecord' : 'deleteRecord', () => {
      toggling = h.controller.setIncludeDeleted(true);
    });
    if (updating) {
      h.controller.edit('Name', 'Saved');
      await h.controller.save();
    } else {
      await h.controller.remove();
    }
    await toggling;

    expect(h.store.state).toMatchObject({
      includeDeleted: true, busy: null, position: 4, count: 5, relocationPending: false, pendingError: null,
      record: { globalRecordId: id, recStatus: updating ? 1 : 0 }, dirty: new Set(),
    });
    expect(writesOf(h.fake)).toEqual(updating
      ? [call('updateRecord', VIEW_ID, id, { values: { Name: 'Saved' } })]
      : [call('deleteRecord', VIEW_ID, id)]);
  });

  it('clears the excluded-row notice immediately when toggling on and locates the row with its deleted status', async () => {
    await h.controller.mount();
    await h.controller.open(idOf(30));
    const excluded = h.store.state;
    expect(excluded.notice).toBe('This record has been deleted.');
    const mark = h.fake.calls.length;

    const toggling = h.controller.setIncludeDeleted(true);
    expect(h.store.state.notice).toBeNull();
    await toggling;

    expect(callsSince(h.fake, mark)).toEqual([
      call('getRecord', VIEW_ID, idOf(30)), call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 3, true),
    ]);
    expect(positionText(h.store.state)).toBe('[3] of 5');
    expect(h.store.state).toMatchObject({
      notice: null, relocationPending: false, loadSeq: excluded.loadSeq, record: { globalRecordId: idOf(30), recStatus: 0 },
    });
  });

  it('restarts the initial load when toggled before its first count returns', async () => {
    h = setup({ initialPosition: 3 });
    const mounting = h.controller.mount();
    const toggled = h.controller.setIncludeDeleted(true);
    await Promise.all([mounting, toggled]);

    expect(h.fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 3, true)]);
    expect(h.store.state).toMatchObject({
      includeDeleted: true, position: 3, count: 5, busy: null, record: { uniqueKey: 30 },
    });
  });

  it('retries a failed relocation without losing newer edits', async () => {
    await h.controller.mount();
    h.fake.failNext('countRecords', networkFailure());
    await h.controller.setIncludeDeleted(true);
    expect(h.store.state.busy).toBeNull();
    expect(h.store.state.pendingError?.retry).toEqual({ kind: 'relocate', candidate: 1 });
    h.controller.edit('Name', 'Later');
    const { loadSeq } = h.store.state;
    const mark = h.fake.calls.length;

    await h.controller.retry();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 1, true)]);
    expect(h.store.state).toMatchObject({
      position: 1, count: 5, pendingError: null, busy: null, drafts: { Name: 'Later' }, dirty: new Set(['Name']), loadSeq,
    });
  });

  it.each(['lookup', 'vanished-record recovery'])('reports a new failure when explicitly retrying %s', async (stage) => {
    h = await mounted({ includeDeleted: true, initialPosition: 4 });
    const firstFailure = networkFailure();
    const retryFailure = problem(500, 'internal_error');
    const id = idOf(40);
    h.fake.failNext('getRecord', firstFailure);
    await h.controller.setIncludeDeleted(false);
    expect(h.store.state.pendingError?.error).toBe(firstFailure);
    const { loadSeq } = h.store.state;

    if (stage === 'lookup') {
      h.fake.failNext('getRecord', retryFailure);
    } else {
      h.fake.erase(id);
      h.fake.failNext('countRecords', retryFailure);
    }
    await h.controller.retry();

    expect(h.store.state).toMatchObject({
      pendingError: { error: retryFailure, retry: { kind: 'relocate', candidate: 4 } },
      busy: null, loadSeq, relocationPending: true, position: null, record: { globalRecordId: id },
    });
    expect(h.store.state.pendingError?.error).toBe(retryFailure);

    await h.controller.retry();
    expect(h.store.state).toMatchObject({
      pendingError: null, busy: null, relocationPending: false, position: 3,
      count: stage === 'lookup' ? 4 : 3, record: { globalRecordId: stage === 'lookup' ? id : idOf(50) },
    });
  });

  it('shows an unexpected relocation Retry failure without leaving the old connection banner', async () => {
    await h.controller.mount();
    h.fake.failNext('countRecords', networkFailure());
    await h.controller.setIncludeDeleted(true);
    vi.spyOn(h.fake, 'countRecords').mockRejectedValueOnce(new Error('Unexpected read failure'));

    await h.controller.retry();

    expect(h.store.state).toMatchObject({ pendingError: null, notice: 'An unexpected error occurred.', busy: null });
  });

  it.each(['lookup', 'vanished-record recovery'])('preserves the Retry already shown when background %s fails', async (stage) => {
    h = await mounted({ includeDeleted: true, initialPosition: 4 });
    h.store.dispatch({ type: 'requestFailed', error: networkFailure(), retry: { kind: 'loadAt', position: 2 } });
    const pending = h.store.state.pendingError;
    const failure = problem(503, 'database_unavailable');
    if (stage === 'lookup') {
      h.fake.failNext('getRecord', failure);
    } else {
      h.fake.erase(idOf(40));
      h.fake.failNext('countRecords', failure);
    }

    await h.controller.setIncludeDeleted(false);

    expect(h.store.state.pendingError).toBe(pending);
    expect(h.store.state).toMatchObject({ busy: null, position: null, record: { globalRecordId: idOf(40) } });
  });

  it.each([
    { label: 'active set', includeDeleted: false, oldPosition: 5, gone: 50, next: 40, position: 3, count: 3 },
    { label: 'inclusive set', includeDeleted: true, oldPosition: 4, gone: 50, next: 40, position: 4, count: 4 },
    { label: 'inclusive set without a candidate', includeDeleted: true, oldPosition: null, gone: 30, next: 40, position: 3, count: 4 },
    { label: 'now-empty set', includeDeleted: true, oldPosition: 1, gone: 10, next: null, position: 'new', count: 0 },
  ])('recovers near the prior ordinal in the $label when the shown row vanishes', async ({
    includeDeleted, oldPosition, gone, next, position, count,
  }) => {
    h = await mounted({
      rows: count === 0 ? [SAMPLE_ROWS[0]] : SAMPLE_ROWS, includeDeleted: !includeDeleted, initialPosition: oldPosition ?? 1,
    });
    if (oldPosition === null) {
      await h.controller.open(idOf(gone));
      expect(h.store.state.position).toBeNull();
    }
    h.fake.erase(idOf(gone));
    const mark = h.fake.calls.length;

    await h.controller.setIncludeDeleted(includeDeleted);

    expect(callsSince(h.fake, mark).slice(count === 0 ? -2 : -3)).toEqual([
      call('getRecord', VIEW_ID, idOf(gone)), call('countRecords', VIEW_ID, includeDeleted),
      ...(count === 0 ? [] : [call('getRecordAt', VIEW_ID, position, includeDeleted)]),
    ]);
    expect(h.store.state).toMatchObject({
      position, count, relocationPending: false, notice: 'This record no longer exists', record: next === null ? null : { uniqueKey: next },
    });
  });

  it.each([
    { timing: 'before an active lookup', includeDeleted: false, lateEdit: false, empty: false, count: 3 },
    { timing: 'before an inclusive lookup', includeDeleted: true, lateEdit: false, empty: false, count: 4 },
    { timing: 'before a lookup in a now-empty set', includeDeleted: true, lateEdit: false, empty: true, count: 0 },
    { timing: 'during the recovery load', includeDeleted: false, lateEdit: true, empty: false, count: 3 },
  ])('keeps the vanished row and an edit made $timing', async ({ includeDeleted, lateEdit, empty, count }) => {
    h = await mounted({
      rows: empty ? [SAMPLE_ROWS[4]] : SAMPLE_ROWS,
      includeDeleted: !includeDeleted,
      initialPosition: empty ? 1 : includeDeleted ? 4 : 5,
    });
    const { record, loadSeq } = h.store.state;
    let edited: RecordSessionState | undefined;
    const edit = () => {
      h.controller.edit('Name', 'Kept');
      h.store.dispatch({ type: 'localValidationFailed', errors: { Name: ['Check the name.'] } });
      edited = h.store.state;
    };
    if (lateEdit) {
      h.fake.afterNext('getRecordAt', edit);
    } else {
      edit();
    }
    h.fake.erase(idOf(50));
    const mark = h.fake.calls.length;

    await h.controller.setIncludeDeleted(includeDeleted);

    const state = h.store.state;
    expect(edited).toBeDefined();
    expect(state).toMatchObject({ position: null, count, busy: null, relocationPending: false, loadSeq, notice: 'This record no longer exists' });
    expect(state.record).toBe(record);
    expect(state.drafts).toBe(edited?.drafts);
    expect(state.dirty).toBe(edited?.dirty);
    expect(state.fieldErrors).toBe(edited?.fieldErrors);
    expect(canSave(state)).toBe(true);
    const reads = callsSince(h.fake, mark);
    expect(reads.at(lateEdit ? -2 : -1)).toEqual(call('countRecords', VIEW_ID, includeDeleted));
    expect(reads.filter(({ method }) => method === 'getRecordAt')).toEqual([
      ...(includeDeleted && !empty ? [call('getRecordAt', VIEW_ID, 4, true)] : []),
      ...(lateEdit ? [call('getRecordAt', VIEW_ID, 3, false)] : []),
    ]);
  });

  it('shows the position-changed notice if inclusive relocation cannot verify the row', async () => {
    h = await mounted({ initialPosition: 3 });
    h.fake.afterNext('getRecord', () => h.fake.hide(idOf(40)));
    const before = h.store.state;

    await h.controller.setIncludeDeleted(true);

    expect(positionText(h.store.state)).toBe('\u2013 of 4');
    expect(h.store.state).toMatchObject({
      relocationPending: false, notice: "This record's position changed; open it from Records to see its place.",
      loadSeq: before.loadSeq, record: { uniqueKey: 40 },
    });
  });

  it('keeps a New draft and retries just the count when its toggle refresh fails', async () => {
    await h.controller.mount();
    h.controller.newRecord();
    h.controller.edit('Name', 'Draft');
    h.fake.failNext('countRecords', networkFailure());
    const mark = h.fake.calls.length;

    await h.controller.setIncludeDeleted(true);
    expect(h.store.state.pendingError?.retry).toEqual({ kind: 'count' });
    await h.controller.retry();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true), call('countRecords', VIEW_ID, true)]);
    expect(h.store.state).toMatchObject({ position: 'new', count: 5, pendingError: null, busy: null, drafts: { Name: 'Draft' } });
  });

  it('locates a record by id over the active set without deleted records', async () => {
    const active = await locateRecord(h.fake, VIEW_ID, 'rec-0040', false);
    expect(active).toMatchObject({
      kind: 'located',
      position: 3,
      count: 4,
      record: { globalRecordId: 'rec-0040', position: 3, count: 4 },
    });

    const deleted = await locateRecord(h.fake, VIEW_ID, 'rec-0030', false);
    expect(deleted).toMatchObject({
      kind: 'unplaced',
      count: 4,
      notice: 'This record has been deleted.',
      record: { globalRecordId: 'rec-0030', recStatus: 0 },
    });
  });

  it('verifies a correct candidate with one read and no lookup by id', async () => {
    const result = await locateRecord(h.fake, VIEW_ID, 'rec-0040', true, 4);

    expect(result).toMatchObject({ kind: 'located', position: 4, count: 5, record: { globalRecordId: 'rec-0040' } });
    expect(h.fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 4, true)]);
    expect(h.fake.callsOf('getRecord')).toEqual([]);
  });

  it.each<[string, number, boolean]>([
    ['a wrong candidate', 2, false],
    ['a candidate beyond the count', 9, false],
    ['a candidate whose read finds no record', 4, true],
  ])('relocates after %s by binary search', async (_label, candidate, vanishes) => {
    if (vanishes) {
      h.fake.failNext('getRecordAt', problem(404, 'position_out_of_range'));
    }

    const result = await locateRecord(h.fake, VIEW_ID, 'rec-0040', true, candidate);

    expect(result).toMatchObject({ kind: 'located', position: 4, count: 5, record: { globalRecordId: 'rec-0040' } });
    expect(h.fake.callsOf('getRecord')).toHaveLength(1);
    const n = 5;
    expect(h.fake.callsOf('getRecordAt').length).toBeLessThanOrEqual(1 + Math.ceil(Math.log2(n)) + 1);
  });

  it('starts at the binary search when there is no candidate', async () => {
    const result = await locateRecord(h.fake, VIEW_ID, 'rec-0020', true);

    expect(result).toMatchObject({ kind: 'located', position: 2, count: 5 });
    expect(h.fake.calls).toEqual([
      call('getRecord', VIEW_ID, 'rec-0020'),
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 3, true),
      call('getRecordAt', VIEW_ID, 1, true),
      call('getRecordAt', VIEW_ID, 2, true),
    ]);
  });

  it.each<[string, number | undefined]>([
    ['candidate', 4],
    ['binary-search', undefined],
  ])('propagates form_not_found from a %s probe unchanged', async (_label, candidate) => {
    const failure = problem(404, 'form_not_found');
    h.fake.failNext('getRecordAt', failure);

    await expect(locateRecord(h.fake, VIEW_ID, 'rec-0040', true, candidate)).rejects.toBe(failure);
  });

  it('shows the form_not_found detail without retry when opening at a candidate', async () => {
    h = await mounted({ includeDeleted: true });
    const failure = problem(404, 'form_not_found');
    h.fake.failNext('getRecordAt', failure);
    const mark = h.fake.calls.length;

    await h.controller.open('rec-0040', 4);

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 4, true)]);
    expect(h.store.state).toMatchObject({ notice: failure.detail, pendingError: null, busy: null, position: 1, count: 5 });
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
  });

  it('does not issue another binary-search probe after a newer load starts', async () => {
    h = await mounted({ includeDeleted: true });
    const mark = h.fake.callsOf('getRecordAt').length;
    let replacement: Promise<void> | undefined;
    h.fake.afterNext('getRecordAt', () => { replacement = h.controller.mount(); });

    await h.controller.open('rec-0020');
    await replacement;

    expect(h.fake.callsOf('getRecordAt').slice(mark)).toEqual([
      call('getRecordAt', VIEW_ID, 3, true),
      call('getRecordAt', VIEW_ID, 1, true),
    ]);
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
    expect(h.store.state.notice).toBeNull();
  });

  it('reads the last candidate from the fresh count of every record', async () => {
    // Another writer adds a record after the screen last counted.
    h.fake.addRow({ Name: 'Fay' });

    const result = await locateRecord(h.fake, VIEW_ID, 'rec-0060', true, 'last');

    expect(result).toMatchObject({ kind: 'located', position: 6, count: 6, record: { globalRecordId: 'rec-0060' } });
    expect(h.fake.calls).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 6, true)]);
  });

  it('leaves the ordinal unknown when the record cannot be found in the ordering again', async () => {
    // Once the record has been read by id, it drops out of the ordering, so no ordinal holds it.
    h.fake.afterNext('getRecord', () => h.fake.hide('rec-0040'));

    const result = await locateRecord(h.fake, VIEW_ID, 'rec-0040', true, 2);

    expect(result).toMatchObject({
      kind: 'unplaced',
      count: 4,
      notice: "This record's position changed; open it from Records to see its place.",
      record: { globalRecordId: 'rec-0040' },
    });

    h = await mounted({ includeDeleted: true });
    h.fake.afterNext('getRecord', () => h.fake.hide('rec-0040'));
    await h.controller.open('rec-0040', 2);

    const state = h.store.state;
    expect(shownRecord(state).globalRecordId).toBe('rec-0040');
    expect(state.position).toBeNull();
    expect(state.notice).toBe("This record's position changed; open it from Records to see its place.");
    expect(positionText(state)).toBe('\u2013 of 4');
  });
});

describe('record session effect lifecycle', () => {
  afterEach(cleanup);

  it('aborts a held initial count on unmount and does not load a record after it resolves', async () => {
    const fake = createFakeStore(SAMPLE_ROWS);
    const held = deferred<CountResponse>();
    const counts = vi.spyOn(fake, 'countRecords').mockReturnValueOnce(held.promise);
    const { unmount } = renderHook(() => useRecordSession(definition, { deps: fake }));
    const signal = counts.mock.calls[0]?.[2]?.signal;
    expect(signal?.aborted).toBe(false);

    unmount();
    expect(signal?.aborted).toBe(true);
    await act(async () => held.resolve({ count: 4 }));

    expect(fake.callsOf('getRecordAt')).toEqual([]);
  });

  it('loads normally when StrictMode mounts again after cleanup', async () => {
    const fake = createFakeStore(SAMPLE_ROWS);
    const held = deferred<CountResponse>();
    const counts = vi.spyOn(fake, 'countRecords').mockReturnValueOnce(held.promise);
    const { result } = renderHook(() => useRecordSession(definition, { deps: fake }), { wrapper: StrictMode });

    await waitFor(() => expect(positionText(result.current.state)).toBe('[1] of 4'));
    expect(counts).toHaveBeenCalledTimes(2);
    expect(counts.mock.calls[0]?.[2]?.signal?.aborted).toBe(true);
    expect(counts.mock.calls[1]?.[2]?.signal?.aborted).toBe(false);
    const loaded = result.current.state;
    await act(async () => held.resolve({ count: 0 }));

    expect(result.current.state).toBe(loaded);
    expect(fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 1, false)]);
  });
});

describe('deleting a record', () => {
  it.each<[boolean, Method, ApiError]>([
    [false, 'countRecords', networkFailure()],
    [true, 'getRecordAt', problem(503, 'database_unavailable')],
  ])('stays read-only after DELETE when the follow-up fails (includeDeleted=%s)', async (includeDeleted, method, failure) => {
    const h = await mounted({ includeDeleted, initialPosition: 2 });
    h.fake.failNext(method, failure);

    await h.controller.remove();

    const failed = h.store.state;
    expect(failed.busy).toBeNull();
    expect(failed.record).toMatchObject({ globalRecordId: idOf(20), recStatus: 0 });
    expect(failed.position).toBe(includeDeleted ? 2 : null);
    expect(failed.pendingError?.error).toBe(failure);
    expect(failed.pendingError?.retry).toMatchObject({ kind: 'postWrite', read: { kind: 'delete', id: idOf(20) } });
    expect(isRecordReadOnly(failed)).toBe(true);
    expect(canSave(failed)).toBe(false);
    expect(canDelete(failed)).toBe(false);
    expect(isFieldEnabled(failed, nameField)).toBe(false);

    const retry = h.controller.retry();
    expect(isRecordReadOnly(h.store.state)).toBe(true);
    await retry;

    expect(writesOf(h.fake)).toEqual([call('deleteRecord', VIEW_ID, idOf(20))]);
    expect(h.store.state).toMatchObject({
      pendingError: null,
      position: 2,
      count: includeDeleted ? 5 : 3,
      record: { globalRecordId: idOf(includeDeleted ? 20 : 40), recStatus: includeDeleted ? 0 : 1 },
    });
  });

  it.each([false, true])('restarts the acknowledged DELETE read on a toggle (includeDeleted=%s)', async (includeDeleted) => {
    const h = await mounted({ includeDeleted, initialPosition: includeDeleted ? 4 : 3 });
    let toggled: Promise<void> | undefined;
    h.fake.afterNext('countRecords', () => {
      expect(h.store.state).toMatchObject({ busy: 'loading', record: { uniqueKey: 40, recStatus: 0 } });
      toggled = h.controller.setIncludeDeleted(!includeDeleted);
    });

    await h.controller.remove();
    await toggled;

    expect(h.store.state).toMatchObject({
      includeDeleted: !includeDeleted,
      busy: null,
      position: includeDeleted ? 3 : 4,
      count: includeDeleted ? 3 : 5,
      record: { uniqueKey: includeDeleted ? 50 : 40, recStatus: includeDeleted ? 1 : 0 },
    });
    expect(writesOf(h.fake)).toEqual([call('deleteRecord', VIEW_ID, idOf(40))]);
  });

  it('reconciles the selected set after a failed DELETE without replacing its Retry', async () => {
    const h = await mounted({ initialPosition: 3 });
    const failure = networkFailure();
    h.fake.failNext('deleteRecord', failure);
    const deleting = h.controller.remove();
    await h.controller.setIncludeDeleted(true);
    await deleting;

    expect(h.store.state).toMatchObject({
      includeDeleted: true, position: 4, count: 5, busy: null,
      record: { uniqueKey: 40, recStatus: 1 }, pendingError: { error: failure, retry: { kind: 'delete', id: idOf(40) } },
    });
    expect(h.fake.callsOf('deleteRecord')).toHaveLength(1);
  });

  it('reloads the count and the same position without deleted records', async () => {
    const h = await mounted({ initialPosition: 2 });

    const mark = h.fake.calls.length;
    await h.controller.remove();

    expect(callsSince(h.fake, mark)).toEqual([
      call('deleteRecord', VIEW_ID, 'rec-0020'),
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 2, false),
    ]);
    expect(positionText(h.store.state)).toBe('[2] of 3');
    expect(shownRecord(h.store.state).uniqueKey).toBe(40);
  });

  it('enters New of 0 after deleting the only active record', async () => {
    const h = await mounted({ rows: [SAMPLE_ROWS[0], SAMPLE_ROWS[2]] });
    expect(positionText(h.store.state)).toBe('[1] of 1');

    const mark = h.fake.calls.length;
    await h.controller.remove();

    expect(callsSince(h.fake, mark)).toEqual([call('deleteRecord', VIEW_ID, 'rec-0010'), call('countRecords', VIEW_ID, false)]);
    expect(positionText(h.store.state)).toBe('New of 0');
    expect(h.store.state.record).toBeNull();
  });

  it('reloads the same record at the same position with deleted records', async () => {
    const h = await mounted({ includeDeleted: true, initialPosition: 2 });
    expect(positionText(h.store.state)).toBe('[2] of 5');

    const mark = h.fake.calls.length;
    await h.controller.remove();

    expect(callsSince(h.fake, mark)).toEqual([
      call('deleteRecord', VIEW_ID, 'rec-0020'),
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 2, true),
    ]);
    const state = h.store.state;
    expect(shownRecord(state)).toMatchObject({ globalRecordId: 'rec-0020', recStatus: 0 });
    expect(positionText(state)).toBe('[2] of 5');
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
  });
});

describe('recovering a vanished position', () => {
  it('reloads the count and the clamped position when the next record vanished', async () => {
    const h = await mounted({ initialPosition: 2 });
    // Another writer deletes the last two records between the count and the load.
    h.fake.afterNext('countRecords', () => {
      h.fake.setStatus('rec-0040', 0);
      h.fake.setStatus('rec-0050', 0);
    });

    const mark = h.fake.calls.length;
    await h.controller.next();

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 3, false),
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 2, false),
    ]);
    const state = h.store.state;
    expect(positionText(state)).toBe('[2] of 2');
    expect(shownRecord(state).uniqueKey).toBe(20);
    expect(state.pendingError).toBeNull();
    expect(state.notice).toBeNull();
    expect(writesOf(h.fake)).toEqual([]);
  });

  it('does not retry a vanished position after a newer load starts', async () => {
    const h = await mounted({ initialPosition: 2 });
    let replacement: Promise<void> | undefined;
    const controller = createSessionController({
      ...h.fake,
      async getRecordAt(viewId, position, includeDeleted) {
        try {
          return await h.fake.getRecordAt(viewId, position, includeDeleted);
        } catch (error) {
          replacement = controller.mount();
          throw error;
        }
      },
    }, h.store);
    h.fake.failNext('getRecordAt', problem(404, 'position_out_of_range'));
    const mark = h.fake.calls.length;

    await controller.next();
    await replacement;

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 3, false),
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 1, false),
    ]);
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
    expect(h.store.state.pendingError).toBeNull();
  });

  it('shows that a record no longer exists when its PUT finds no record, then recovers', async () => {
    const h = await mounted({ initialPosition: 2 });
    h.controller.edit('Name', 'Zed');
    h.fake.erase('rec-0020');

    const mark = h.fake.calls.length;
    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([
      call('updateRecord', VIEW_ID, 'rec-0020', { values: { Name: 'Zed' } }),
      call('countRecords', VIEW_ID, false),
      call('getRecordAt', VIEW_ID, 2, false),
    ]);
    const state = h.store.state;
    expect(state.notice).toBe('This record no longer exists');
    expect(positionText(state)).toBe('[2] of 3');
    expect(shownRecord(state).uniqueKey).toBe(40);
  });
});

describe('retrying a post-write read', () => {
  it('restarts failed vanished-record recovery in the newly selected set without retrying DELETE', async () => {
    const h = await mounted({ initialPosition: 3 });
    h.fake.erase(idOf(40));
    const failure = networkFailure();
    h.fake.failNext('countRecords', failure);

    const mark = h.fake.calls.length;
    await h.controller.remove();
    expect(h.store.state).toMatchObject({
      notice: 'This record no longer exists',
      pendingError: { error: failure, retry: { kind: 'postWrite', read: { kind: 'recover' } } },
    });

    const retrying = h.controller.retry();
    await Promise.all([retrying, h.controller.setIncludeDeleted(true)]);

    expect(h.store.state).toMatchObject({
      includeDeleted: true, position: 1, count: 4, pendingError: null, record: { globalRecordId: idOf(10) },
    });
    expect(callsSince(h.fake, mark)).toEqual([
      call('deleteRecord', VIEW_ID, idOf(40)),
      call('countRecords', VIEW_ID, false),
      call('countRecords', VIEW_ID, false),
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 1, true),
    ]);
  });

  it.each<[string, boolean]>([
    ['before', false],
    ['during', false],
    ['before', true],
    ['during', true],
  ])('reloads the same deleted record when toggled %s Retry (recovery exhausted=%s)', async (timing, exhausted) => {
    const h = await mounted({ initialPosition: 3 });
    const failure = exhausted ? problem(404, 'position_out_of_range') : networkFailure();
    const failedReads = exhausted
      ? Array.from({ length: MAX_RECOVERY_ATTEMPTS + 1 }, () => [
        call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 3, false),
      ]).flat()
      : [call('countRecords', VIEW_ID, false)];
    if (exhausted) {
      let remaining = MAX_RECOVERY_ATTEMPTS + 1;
      const vanish = () => {
        h.fake.failNext('getRecordAt', failure);
        if (--remaining > 0) {
          h.fake.afterNext('countRecords', vanish);
        }
      };
      h.fake.afterNext('countRecords', vanish);
    } else {
      h.fake.failNext('countRecords', failure);
    }

    const mark = h.fake.calls.length;
    await h.controller.remove();
    const pending = h.store.state.pendingError;
    expect(pending?.error).toBe(failure);
    expect(h.store.state).toMatchObject({ position: null, count: 3, record: { globalRecordId: idOf(40), recStatus: 0 } });
    expect(callsSince(h.fake, mark)).toEqual([call('deleteRecord', VIEW_ID, idOf(40)), ...failedReads]);

    const inclusiveReads = [
      call('getRecord', VIEW_ID, idOf(40)),
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 3, true),
      call('getRecordAt', VIEW_ID, 4, true),
    ];
    const retryMark = h.fake.calls.length;
    if (timing === 'before') {
      await h.controller.setIncludeDeleted(true);
      expect(callsSince(h.fake, retryMark)).toEqual(inclusiveReads);
      expect(h.store.state).toMatchObject({ position: 4, count: 5, busy: null });
      expect(h.store.state.pendingError).toBe(pending);
      await h.controller.retry();
    } else {
      const retrying = h.controller.retry();
      expect(callsSince(h.fake, retryMark)).toEqual([call('countRecords', VIEW_ID, false)]);
      await Promise.all([retrying, h.controller.setIncludeDeleted(true)]);
    }

    const state = h.store.state;
    expect(state).toMatchObject({
      includeDeleted: true, position: 4, count: 5, pendingError: null, busy: null,
      record: { globalRecordId: idOf(40), recStatus: 0 },
    });
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
    expect(callsSince(h.fake, retryMark)).toEqual([
      ...(timing === 'before' ? inclusiveReads : [call('countRecords', VIEW_ID, false)]),
      ...inclusiveReads,
    ]);
    expect(writesOf(h.fake)).toEqual([call('deleteRecord', VIEW_ID, idOf(40))]);
  });

  it.each(['before', 'during'])('locates the saved POST record and keeps newer edits when toggled %s Retry', async (timing) => {
    const h = await mounted({ includeDeleted: true });
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    const failure = networkFailure();
    h.fake.afterNext('createRecord', () => {
      h.controller.edit('Name', 'Later');
      h.fake.failNext('countRecords', failure);
    });

    const mark = h.fake.calls.length;
    await h.controller.save();
    const pending = h.store.state.pendingError;
    expect(pending?.error).toBe(failure);
    expect(h.store.state).toMatchObject({ position: null, count: 6, record: { globalRecordId: idOf(60) } });
    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 5, true),
      call('createRecord', VIEW_ID, { values: { Name: 'Neo' } }),
      call('countRecords', VIEW_ID, true),
    ]);

    const retryMark = h.fake.calls.length;
    if (timing === 'before') {
      await h.controller.setIncludeDeleted(false);
      expect(callsSince(h.fake, retryMark)).toEqual([call('getRecord', VIEW_ID, idOf(60))]);
      expect(h.store.state).toMatchObject({ position: 5, count: 5, busy: null });
      expect(h.store.state.pendingError).toBe(pending);
      await h.controller.retry();
    } else {
      let toggled: Promise<void> | undefined;
      h.fake.afterNext('getRecordAt', () => {
        toggled = h.controller.setIncludeDeleted(false);
      });
      await h.controller.retry();
      await toggled;
    }

    expect(h.store.state).toMatchObject({
      includeDeleted: false, position: 5, count: 5, pendingError: null, busy: null,
      record: { globalRecordId: idOf(60), values: { Name: 'Neo' } },
      drafts: { Name: 'Later' }, dirty: new Set(['Name']),
    });
    expect(callsSince(h.fake, retryMark)).toEqual([
      ...(timing === 'before'
        ? [call('getRecord', VIEW_ID, idOf(60))]
        : [call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 6, true)]),
      call('getRecord', VIEW_ID, idOf(60)),
    ]);
    expect(writesOf(h.fake)).toEqual([call('createRecord', VIEW_ID, { values: { Name: 'Neo' } })]);
  });
});

describe('saving a record', () => {
  it('uses PUT after a confirmed POST even when the locate and its recovery fail', async () => {
    const h = await mounted({ includeDeleted: true });
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    const failure = networkFailure();
    h.fake.afterNext('createRecord', () => {
      h.fake.addRow({ Name: 'Other' });
      h.fake.failNext('getRecord', problem(404, 'record_not_found'));
      h.fake.afterNext('getRecordAt', () => h.fake.failNext('countRecords', failure));
    });

    await h.controller.save();

    expect(h.store.state).toMatchObject({
      position: null,
      record: { globalRecordId: idOf(60) },
      notice: 'This record no longer exists',
      pendingError: { error: failure, retry: { kind: 'postWrite', read: { kind: 'save', id: idOf(60) } } },
    });
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
    h.controller.edit('Name', 'Revised');
    await h.controller.save();

    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
    expect(h.fake.callsOf('updateRecord')).toEqual([call('updateRecord', VIEW_ID, idOf(60), { values: { Name: 'Revised' } })]);
  });

  it('keeps edits made after the POST snapshot when the locate fails and Retry reloads the saved record', async () => {
    const h = await mounted({ includeDeleted: true });
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    h.fake.afterNext('createRecord', () => {
      h.controller.edit('Name', 'Later');
      h.fake.failNext('countRecords', networkFailure());
    });

    await h.controller.save();

    expect(h.store.state.pendingError?.retry).toMatchObject({ kind: 'postWrite', read: { kind: 'save', id: idOf(60) } });
    await h.controller.retry();

    expect(h.store.state).toMatchObject({
      position: 6,
      count: 6,
      record: { globalRecordId: idOf(60), values: { Name: 'Neo' } },
      drafts: { Name: 'Later' },
      dirty: new Set(['Name']),
      pendingError: null,
    });
    expect(writesOf(h.fake)).toEqual([call('createRecord', VIEW_ID, { values: { Name: 'Neo' } })]);
  });

  it('restarts the confirmed POST locate in the active set when toggled during its GET', async () => {
    const h = await mounted({ includeDeleted: true });
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    let toggled: Promise<void> | undefined;
    h.fake.afterNext('createRecord', () => {
      h.controller.edit('Name', 'Later');
      h.fake.afterNext('countRecords', () => {
        expect(h.store.state).toMatchObject({ busy: 'loading', position: null, record: { uniqueKey: 60 } });
        toggled = h.controller.setIncludeDeleted(false);
      });
    });

    await h.controller.save();
    await toggled;

    expect(h.store.state).toMatchObject({
      includeDeleted: false, position: 5, count: 5, busy: null,
      record: { uniqueKey: 60 }, drafts: { Name: 'Later' }, dirty: new Set(['Name']),
    });
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
  });

  it.each([
    { failure: problem(500, 'internal_error'), retryKind: 'create' },
    { failure: networkFailure(), retryKind: 'checkSave' },
    { failure: problem(400, 'empty_record'), retryKind: null },
  ])('refreshes the count after POST fails with $failure.code during a toggle', async ({ failure, retryKind }) => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Kept');
    h.fake.afterNext('getRecordAt', () => {
      void h.controller.setIncludeDeleted(true);
      h.fake.failNext('createRecord', failure);
    });

    await h.controller.save();

    expect(h.store.state).toMatchObject({
      includeDeleted: true, position: 'new', count: 5, busy: null, drafts: { Name: 'Kept' },
    });
    expect(h.store.state.pendingError?.retry?.kind ?? null).toBe(retryKind);
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
  });

  it.each([problem(503, 'database_unavailable'), problem(409, 'record_deleted')])(
    'reconciles the selected set after a PUT fails with $code during a toggle', async (failure) => {
      const h = await mounted({ initialPosition: 3 });
      h.controller.edit('Name', 'Kept');
      const deleted = failure.status === 409;
      if (deleted) {
        h.fake.setStatus(idOf(40), 0);
      }
      h.fake.failNext('updateRecord', failure);

      const saving = h.controller.save();
      await h.controller.setIncludeDeleted(true);
      await saving;

      expect(h.store.state).toMatchObject({
        includeDeleted: true, position: 4, count: 5, busy: null,
        record: { uniqueKey: 40 }, drafts: { Name: 'Kept' }, dirty: new Set(['Name']),
      });
      expect(isRecordReadOnly(h.store.state)).toBe(deleted);
      expect(h.store.state.pendingError?.retry?.kind ?? null).toBe(deleted ? null : 'update');
      expect(h.fake.callsOf('updateRecord')).toHaveLength(1);
      if (!deleted) {
        await h.controller.retry();
        expect(h.store.state).toMatchObject({ position: 4, count: 5, pendingError: null, dirty: new Set() });
        expect(h.fake.callsOf('updateRecord')).toHaveLength(2);
      }
    },
  );

  it('does not save or change state when the expected load sequence is stale', async () => {
    const h = await mounted();
    const expectedLoadSeq = h.store.state.loadSeq;
    await h.controller.next();
    h.controller.edit('Name', 'Bea');
    const destination = h.store.state;
    const mark = h.fake.calls.length;
    expect(destination.loadSeq).not.toBe(expectedLoadSeq);
    expect(canSave(destination)).toBe(true);

    await h.controller.save(expectedLoadSeq);

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toBe(destination);
  });

  it('replaces a 403 notice with validation feedback when the next Save is blocked locally', async () => {
    const h = await mounted();
    const denied = problem(403, 'permission_denied');
    h.controller.edit('Name', 'Bea');
    h.fake.failNext('updateRecord', denied);
    await h.controller.save();
    expect(h.store.state.notice).toBe(denied.detail);

    h.controller.edit('Name', 'abcdefghijk');
    const mark = h.fake.calls.length;
    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state.notice).toBeNull();
    expect(h.store.state.fieldErrors).toEqual({ Name: [maxLengthMessage(nameField)] });
    expect(maxLengthMessage(nameField)).toBe('Name must be at most 10 characters.');
  });

  it.each<[string, 'PUT' | 'POST', string | null, string | null | undefined, 'blocked' | 'saved']>([
    ['a missing stored value and a populated draft', 'PUT', null, 'Assigned', 'blocked'],
    ['a populated stored value and a cleared draft', 'PUT', 'A1', null, 'saved'],
    ['an untouched empty stored value', 'PUT', '', undefined, 'blocked'],
    ['a populated draft on New', 'POST', 'A1', 'Assigned', 'blocked'],
  ])('gates a required read-only field with %s (%s)', async (_label, method, storedCode, displayCode, outcome) => {
    const requiredCode = {
      ...codeField,
      prompt: 'Visit code',
      validation: { ...codeField.validation, required: true },
    };
    const form: FormDefinition = {
      ...definition,
      pages: [personPage, { ...visitPage, fields: [visitedField, requiredCode] }],
    };
    const h = await mounted({ form, rows: [row(10, 1, { Name: 'Ann', Code: storedCode })] });
    if (method === 'POST') {
      h.controller.newRecord();
    }
    h.controller.edit('Name', 'Bea');
    if (displayCode !== undefined) {
      h.controller.patchFields({ values: { Code: displayCode }, markDirty: true });
      expect(h.store.state.drafts.Code).toBe(displayCode);
    }
    expect(h.store.state.dirty.has('Code')).toBe(displayCode !== undefined);
    const drafts = h.store.state.drafts;
    const mark = h.fake.calls.length;

    await h.controller.save();

    if (outcome === 'saved') {
      expect(callsSince(h.fake, mark)).toEqual([call('updateRecord', VIEW_ID, 'rec-0010', { values: { Name: 'Bea' } })]);
      expect(h.store.state.fieldErrors).toEqual({});
      expect(shownRecord(h.store.state).values.Code).toBe(storedCode);
    } else {
      expect(callsSince(h.fake, mark)).toEqual([]);
      expect(h.store.state.fieldErrors).toEqual({
        Code: [
          'Visit code is a required field (page Visit). Please fill in this field before attempting to leave the record, save data, or close the form.',
        ],
      });
      expect(h.store.state.drafts).toEqual(drafts);
    }
  });

  it('sends only the dirty fields on PUT and takes the saved record as the drafts', async () => {
    const h = await mounted();
    h.controller.edit('Name', 'Bea');

    const mark = h.fake.calls.length;
    await h.controller.save();

    const sent = callsSince(h.fake, mark);
    expect(sent).toEqual([call('updateRecord', VIEW_ID, 'rec-0010', { values: { Name: 'Bea' } })]);
    const state = h.store.state;
    expect(state.dirty.size).toBe(0);
    expect(state.drafts).toEqual(shownRecord(state).values);
    expect(state.drafts).toEqual({ Name: 'Bea', Age: 34, Visited: true, Code: 'A1' });
    expect(positionText(state)).toBe('[1] of 4');
  });

  it.each<[boolean, string]>([
    [false, '\u2013 of 3'],
    [true, '[1] of 6'],
  ])('refreshes the selected count and keeps the record read-only after a PUT conflict (includeDeleted=%s)', async (
    includeDeleted, expectedPosition,
  ) => {
    const h = await mounted({ includeDeleted });
    h.controller.edit('Name', 'Bea');
    h.fake.setStatus(idOf(10), 0);
    if (includeDeleted) {
      // A soft delete does not change the inclusive count; another writer adds a row.
      h.fake.addRow({ Name: 'Extra' });
    }
    const mark = h.fake.calls.length;

    await h.controller.save();

    const state = h.store.state;
    expect(callsSince(h.fake, mark)).toEqual([
      call('updateRecord', VIEW_ID, idOf(10), { values: { Name: 'Bea' } }),
      call('countRecords', VIEW_ID, includeDeleted),
    ]);
    expect(positionText(state)).toBe(expectedPosition);
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
    expect(state.drafts.Name).toBe('Bea');
    expect(state.dirty.has('Name')).toBe(true);
    expect(state.pendingError).toBeNull();
  });

  it.each<[string, ApiError]>([
    ['a 503', problem(503, 'database_unavailable')],
    ['a network failure', networkFailure()],
  ])('keeps the drafts after %s on PUT and retries the same PUT', async (_label, failure) => {
    const h = await mounted();
    h.controller.edit('Name', 'Bea');
    h.fake.failNext('updateRecord', failure);

    await h.controller.save();

    const failed = h.store.state;
    expect(failed.pendingError?.error).toBe(failure);
    expect(failed.pendingError?.retry).toMatchObject({ kind: 'update', id: 'rec-0010', values: { Name: 'Bea' } });
    expect(failed.drafts.Name).toBe('Bea');
    expect(failed.dirty.has('Name')).toBe(true);

    const mark = h.fake.calls.length;
    await h.controller.retry();

    expect(callsSince(h.fake, mark)).toEqual([call('updateRecord', VIEW_ID, 'rec-0010', { values: { Name: 'Bea' } })]);
    expect(h.store.state.pendingError).toBeNull();
    expect(h.store.state.dirty.size).toBe(0);
    expect(shownRecord(h.store.state).values.Name).toBe('Bea');
  });

  it.each<[string, ApiError]>([
    ['a 500', problem(500, 'internal_error')],
    ['a 503 without Save-Outcome', problem(503, 'database_unavailable')],
  ])('re-reads the baseline and resends the same POST on retry after %s', async (_label, failure) => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    h.fake.failNext('createRecord', failure);

    let mark = h.fake.calls.length;
    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 5, true),
      call('createRecord', VIEW_ID, { values: { Name: 'Neo' } }),
    ]);
    const failed = h.store.state;
    expect(failed.uncertainSave).toBeNull();
    expect(failed.pendingError?.retry).toMatchObject({ kind: 'create', values: { Name: 'Neo' } });
    expect(failed.position).toBe('new');
    expect(failed.drafts.Name).toBe('Neo');

    const held = deferred<undefined>();
    const create = h.fake.createRecord;
    vi.spyOn(h.fake, 'createRecord').mockImplementationOnce(async (...args) => {
      const record = await create(...args);
      await held.promise;
      return record;
    });
    mark = h.fake.calls.length;
    const retrying = h.controller.retry();
    await waitFor(() => expect(h.fake.callsOf('createRecord')).toHaveLength(2));
    const inFlight = h.store.state;
    held.resolve(undefined);
    await retrying;

    expect(inFlight.busy).toBe('saving');
    expect(inFlight.pendingError).toBe(failed.pendingError);
    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 5, true),
      call('createRecord', VIEW_ID, { values: { Name: 'Neo' } }),
    ]);
    const saved = h.store.state;
    expect(saved.pendingError).toBeNull();
    expect(shownRecord(saved).uniqueKey).toBe(60);
    expect(positionText(saved)).toBe('[5] of 5');
  });

  it('shows an empty_record rejection in the action bar with no retry', async () => {
    const h = await mounted();
    h.controller.newRecord();
    const failure = problem(400, 'empty_record');
    h.fake.failNext('createRecord', failure);

    await h.controller.save();

    expect(h.fake.callsOf('createRecord')).toEqual([call('createRecord', VIEW_ID, { values: {} })]);
    const state = h.store.state;
    expect(state.formError).toBe(failure.detail);
    expect(state.pendingError).toBeNull();
    expect(state.uncertainSave).toBeNull();
  });

  it.each<[string, string, Values, Values]>([
    ['read-only field with a displayed value', 'Code', { Code: 'Assigned', Name: '' }, { Name: null }],
    ['writable field supplied as an empty string', 'Name', { Name: '' }, { Name: null }],
    ['writable field omitted from the payload', 'Name', { Age: null }, { Age: null }],
  ])('shows empty_record on New despite a required %s', async (_label, requiredName, drafts, values) => {
    const form: FormDefinition = {
      ...definition,
      pages: definition.pages.map((page) => ({
        ...page,
        fields: page.fields.map((field) => field.name === requiredName
          ? { ...field, validation: { ...field.validation, required: true } }
          : field),
      })),
    };
    const h = await mounted({ form });
    h.controller.newRecord();
    h.controller.patchFields({ values: drafts, markDirty: true });
    const failure = problem(400, 'empty_record');
    h.fake.failNext('createRecord', failure);

    await h.controller.save();

    expect(h.fake.callsOf('createRecord')).toEqual([call('createRecord', VIEW_ID, { values })]);
    expect(h.store.state).toMatchObject({
      position: 'new', formError: failure.detail, pendingError: null, uncertainSave: null,
    });
    expect(h.store.state.fieldErrors).toEqual({});
  });

  it('replaces an earlier required error when the next Save returns empty_record', async () => {
    const requiredCode = { ...codeField, validation: { ...codeField.validation, required: true } };
    const form: FormDefinition = {
      ...definition,
      pages: [personPage, { ...visitPage, fields: [visitedField, requiredCode] }],
    };
    const h = await mounted({ form });
    h.controller.newRecord();
    h.controller.edit('Name', 'Bea');

    await h.controller.save();

    expect(h.fake.callsOf('createRecord')).toEqual([]);
    const errors = { Code: [requiredMessage(requiredCode, visitPage.name)] };
    expect(h.store.state.fieldErrors).toEqual(errors);

    h.controller.edit('Name', '');
    expect(h.store.state.fieldErrors).toEqual(errors);
    const failure = problem(400, 'empty_record');
    h.fake.failNext('createRecord', failure);

    const saving = h.controller.save();
    const started = h.store.state;
    await saving;

    expect(h.fake.callsOf('createRecord')).toEqual([call('createRecord', VIEW_ID, { values: { Name: null } })]);
    expect(h.store.state.formError).toBe(failure.detail);
    expect(h.store.state.fieldErrors).toEqual({});
    expect(started.fieldErrors).toEqual({});
  });

  it('blocks New locally when an empty string is the dirty number draft', async () => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Age', '');
    const mark = h.fake.calls.length;

    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state.fieldErrors).toEqual({ Age: ['Please enter a valid number.'] });
  });

  it('shows validation_failed messages under their fields with no retry', async () => {
    const h = await mounted();
    h.controller.edit('Name', 'Bea');
    h.fake.failNext('updateRecord', problem(400, 'validation_failed', { Name: ['The server rejected this name.'] }));

    await h.controller.save();

    const state = h.store.state;
    expect(state.fieldErrors).toEqual({ Name: ['The server rejected this name.'] });
    expect(state.formError).toBeNull();
    expect(state.pendingError).toBeNull();
    expect(state.drafts.Name).toBe('Bea');
  });

  it.each<[number, string, 'formError' | 'notice']>([
    [413, 'payload_too_large', 'formError'],
    [415, 'unsupported_media_type', 'formError'],
    [403, 'permission_denied', 'notice'],
  ])('offers no retry after %i %s', async (status, code, shownIn) => {
    const h = await mounted();
    h.controller.edit('Name', 'Bea');
    const failure = problem(status, code);
    h.fake.failNext('updateRecord', failure);

    await h.controller.save();

    const state = h.store.state;
    expect(state.pendingError).toBeNull();
    expect(state[shownIn]).toBe(failure.detail);
    expect(state.drafts.Name).toBe('Bea');

    const mark = h.fake.calls.length;
    await h.controller.retry();
    expect(callsSince(h.fake, mark)).toEqual([]);
  });

  const denied = problem(403, 'permission_denied');
  const unavailable = problem(503, 'database_unavailable');
  it.each<[
    string, 'createRecord' | 'updateRecord', [ApiError, 'notice' | 'formError' | 'pendingError'][],
  ]>([
    ['POST 403 → 503', 'createRecord', [[denied, 'notice'], [unavailable, 'pendingError']]],
    ['POST 409 → 413 → 415 → 503', 'createRecord', [
      [problem(409, 'conflict'), 'notice'],
      [problem(413, 'payload_too_large'), 'formError'],
      [problem(415, 'unsupported_media_type'), 'formError'],
      [unavailable, 'pendingError'],
    ]],
    ['PUT 403 → 503', 'updateRecord', [[denied, 'notice'], [unavailable, 'pendingError']]],
  ])('shows only the latest save feedback for %s and keeps the draft', async (_label, method, attempts) => {
    const h = await mounted();
    const creating = method === 'createRecord';
    if (creating) {
      h.controller.newRecord();
    }
    const values = { Name: 'Sample' };
    h.controller.edit('Name', values.Name);
    const { drafts, dirty, position } = h.store.state;
    const snapshot = { names: ['Name'], drafts };
    const retry: RetryRequest = creating
      ? { kind: 'create', values, snapshot }
      : { kind: 'update', id: idOf(10), values, snapshot };
    const write = creating ? call(method, VIEW_ID, { values }) : call(method, VIEW_ID, idOf(10), { values });

    for (const [error, shownIn] of attempts) {
      h.fake.failNext(method, error);
      const mark = h.fake.calls.length;
      const saving = h.controller.save();
      const started = h.store.state;
      await saving;

      expect(started, error.code).toMatchObject({ busy: 'saving', notice: null, formError: null, pendingError: null });
      expect(callsSince(h.fake, mark).filter(({ method }) => WRITES.includes(method))).toEqual([write]);
      const settled = h.store.state;
      expect(settled, error.code).toMatchObject({
        busy: null,
        position,
        notice: shownIn === 'notice' ? error.detail : null,
        formError: shownIn === 'formError' ? error.detail : null,
        uncertainSave: null,
      });
      expect(settled.pendingError).toEqual(shownIn === 'pendingError' ? { error, retry } : null);
      expect(settled.drafts).toBe(drafts);
      expect(settled.dirty).toBe(dirty);
    }
  });
});

describe('a create whose outcome is unknown', () => {
  it('clears the old notice but keeps the save check when Save as New is blocked locally', async () => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Sample');
    h.fake.failNext('createRecord', networkFailure());
    await h.controller.save();
    vi.spyOn(h.fake, 'countRecords').mockRejectedValueOnce(new Error('Unexpected read failure'));
    await h.controller.checkAgain();
    const { pendingError, uncertainSave, notice } = h.store.state;
    expect(pendingError?.retry).toEqual({ kind: 'checkSave' });
    expect(uncertainSave).not.toBeNull();
    expect(notice).toBe(UNEXPECTED_ERROR_MESSAGE);

    h.controller.edit('Name', 'abcdefghijk');
    const mark = h.fake.calls.length;
    await h.controller.saveAsNew();

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state.notice).toBeNull();
    expect(h.store.state.pendingError).toBe(pendingError);
    expect(h.store.state.uncertainSave).toBe(uncertainSave);
    expect(h.store.state.fieldErrors).toEqual({ Name: [maxLengthMessage(nameField)] });
  });

  it.each([false, true])('reconciles New after toggling during a save check (check fails=%s)', async (fails) => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Kept');
    const held = h.fake.holdCreate();
    await h.controller.save();
    const created = held.commitLate();
    const failure = networkFailure();
    h.fake.afterNext('countRecords', () => {
      void h.controller.setIncludeDeleted(true);
      if (fails) {
        h.fake.failNext('getRecordAt', failure);
      }
    });

    await h.controller.retry();

    expect(h.store.state).toMatchObject({
      includeDeleted: true, position: 'new', count: 6, busy: null, drafts: { Name: 'Kept' },
    });
    expect(h.store.state.uncertainSave?.candidates?.map(({ record }) => record.globalRecordId) ?? null)
      .toEqual(fails ? null : [created.globalRecordId]);
    expect(h.store.state.pendingError).toEqual(fails ? { error: failure, retry: { kind: 'checkSave' } } : null);
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
  });

  it('blocks another ordinary Save when a committed create returns a 201 without values', async () => {
    const h = await mounted();
    const posts: Request[] = [];
    const client = createApi({
      baseUrl: 'http://api.test',
      async fetch(request) {
        posts.push(request);
        const committed = h.fake.addRow({ Name: 'Created' });
        return new Response(JSON.stringify({ ...committed, values: undefined }), { status: 201 });
      },
    });
    const controller = createSessionController({ ...h.fake, createRecord: client.createRecord }, h.store);
    controller.newRecord();
    controller.edit('Name', 'Created');
    await controller.save();

    expect(h.store.state.pendingError?.error).toMatchObject({ status: 201, code: 'unexpected_response' });
    expect(h.store.state.uncertainSave?.values).toEqual({ Name: 'Created' });
    expect(h.store.state.drafts.Name).toBe('Created');
    expect(canSave(h.store.state)).toBe(false);

    await controller.save();
    await controller.retry();

    expect(posts.map(({ method }) => method)).toEqual(['POST']);
    expect(h.store.state.uncertainSave?.candidates?.map(({ record }) => record.values.Name)).toEqual(['Created']);
  });

  it('never resends the POST by itself, and lists the record that committed late', async () => {
    // 1. A new record with one edit.
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'late');

    // 2. The POST gets no response, and its write has not committed yet.
    const late = h.fake.holdCreate();
    let mark = h.fake.calls.length;
    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 5, true),
      call('createRecord', VIEW_ID, { values: { Name: 'late' } }),
    ]);
    const uncertain = h.store.state;
    expect(uncertain.uncertainSave).toEqual({ values: { Name: 'late' }, baselineCount: 5, baselineKey: 50, candidates: null });
    expect(uncertain.pendingError?.retry).toEqual({ kind: 'checkSave' });
    expect(uncertain.pendingError?.error.network).toBe(true);
    expect(uncertain.position).toBe('new');
    expect(uncertain.drafts.Name).toBe('late');

    // 3. Retry only looks for the record, and nothing has committed yet.
    mark = h.fake.calls.length;
    await h.controller.retry();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true)]);
    expect(h.store.state.uncertainSave?.candidates).toEqual([]);
    expect(h.store.state.pendingError).toBeNull();
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);

    // 4. Save sends nothing while the outcome is unknown.
    expect(canSave(h.store.state)).toBe(false);
    mark = h.fake.calls.length;
    await h.controller.save();
    expect(callsSince(h.fake, mark)).toEqual([]);

    // 5. The write commits late, and Check again lists exactly that record.
    late.commitLate();
    mark = h.fake.calls.length;
    await h.controller.checkAgain();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 6, true)]);
    const candidates = h.store.state.uncertainSave?.candidates ?? [];
    expect(candidates.map(({ record, ordinal }) => [record.uniqueKey, ordinal])).toEqual([[60, 6]]);
    const [candidate] = candidates;
    expect(candidate.record).toMatchObject({ globalRecordId: 'rec-0060', values: { Name: 'late' } });
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);

    // 6. Only "Save as a new record" sends a second POST.
    mark = h.fake.calls.length;
    await h.controller.saveAsNew();

    expect(callsSince(h.fake, mark)).toEqual([
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 6, true),
      call('createRecord', VIEW_ID, { values: { Name: 'late' } }),
    ]);
    expect(h.fake.callsOf('createRecord')).toHaveLength(2);
    expect(h.store.state.uncertainSave).toBeNull();
    expect(shownRecord(h.store.state).uniqueKey).toBe(70);
    expect(positionText(h.store.state)).toBe('[6] of 6');

    // 7. The listed record opens at its place in the active set.
    await h.controller.open(candidate.record.globalRecordId, candidate.ordinal);

    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0060');
    expect(positionText(h.store.state)).toBe('[5] of 6');
    expect(h.fake.callsOf('createRecord')).toHaveLength(2);
  });
});

describe('create baselines', () => {
  it('does not post when the final baseline read resolves after disposal', async () => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    const held = deferred<RecordDto>();
    const reading = deferred<undefined>();
    const positions = vi.spyOn(h.fake, 'getRecordAt').mockImplementationOnce(() => {
      reading.resolve(undefined);
      return held.promise;
    });
    const saving = h.controller.save();
    await reading.promise;
    const signal = positions.mock.calls[0]?.[3]?.signal;
    expect(signal?.aborted).toBe(false);

    const beforeDisposal = h.store.state;
    h.controller.dispose();
    expect(signal?.aborted).toBe(true);
    held.resolve(dto(SAMPLE_ROWS[4], 4, 4));
    await saving;

    expect(writesOf(h.fake)).toEqual([]);
    expect(h.store.state).toBe(beforeDisposal);
  });

  it.each(['a newer load', 'disposal'])('lets a sent POST finish after %s without applying its obsolete outcome', async (invalidation) => {
    const h = await mounted({ includeDeleted: true });
    const posted = deferred<Request>();
    const finish = deferred<undefined>();
    const client = createApi({
      baseUrl: 'http://api.test',
      async fetch(request) {
        posted.resolve(request);
        await finish.promise;
        return new Response(JSON.stringify(h.fake.addRow({ Name: 'Neo' })), { status: 201 });
      },
    });
    const controller = createSessionController({ ...h.fake, createRecord: client.createRecord }, h.store);
    controller.newRecord();
    controller.edit('Name', 'Neo');
    const saving = controller.save();
    const request = await posted.promise;
    expect(request.method).toBe('POST');

    if (invalidation === 'a newer load') {
      await controller.mount();
    } else {
      controller.dispose();
    }
    const mark = h.fake.calls.length;
    const current = h.store.state;
    expect(request.signal.aborted).toBe(false);
    finish.resolve(undefined);
    await saving;

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state).toBe(current);
    expect((await h.fake.getRecord(VIEW_ID, 'rec-0060')).values.Name).toBe('Neo');
  });

  it('aborts the count after a successful POST without publishing a fallback result or error', async () => {
    const h = await mounted({ includeDeleted: true });
    h.controller.newRecord();
    h.controller.edit('Name', 'Neo');
    const reading = deferred<AbortSignal | undefined>();
    const held = deferred<CountResponse>();
    h.fake.afterNext('createRecord', () => {
      vi.spyOn(h.fake, 'countRecords').mockImplementationOnce((_viewId, _includeDeleted, options) => {
        reading.resolve(options?.signal);
        options?.signal?.addEventListener('abort', () => held.reject(networkFailure()), { once: true });
        return held.promise;
      });
    });
    const saving = h.controller.save();
    const signal = await reading.promise;
    expect(signal?.aborted).toBe(false);

    const beforeDisposal = h.store.state;
    h.controller.dispose();
    expect(signal?.aborted).toBe(true);
    await saving;

    expect(h.store.state).toBe(beforeDisposal);
    expect(writesOf(h.fake)).toEqual([call('createRecord', VIEW_ID, { values: { Name: 'Neo' } })]);
  });

  it('stops probing for late commits after a newer load starts', async () => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Late');
    const late = h.fake.holdCreate();
    await h.controller.save();
    late.commitLate();
    h.fake.addRow({ Name: 'Other' });

    const mark = h.fake.callsOf('getRecordAt').length;
    let replacement: Promise<void> | undefined;
    h.fake.afterNext('getRecordAt', () => { replacement = h.controller.mount(); });
    await h.controller.checkAgain();
    await replacement;

    expect(h.fake.callsOf('getRecordAt').slice(mark)).toEqual([
      call('getRecordAt', VIEW_ID, 6, true),
      call('getRecordAt', VIEW_ID, 1, false),
    ]);
    expect(shownRecord(h.store.state).globalRecordId).toBe('rec-0010');
    expect(h.store.state.pendingError).toBeNull();
    expect(h.fake.callsOf('createRecord')).toHaveLength(1);
  });

  it('probes at most 20 ordinals past the baseline', async () => {
    const fake = createFakeStore(SAMPLE_ROWS);
    for (let added = 0; added < 25; added++) {
      fake.addRow({ Name: `Later ${added}` });
    }

    const candidates = await findLateCommits(fake, VIEW_ID, { count: 5, uniqueKey: 50 });

    expect(MAX_UNCERTAIN_CANDIDATES).toBe(20);
    expect(fake.callsOf('getRecordAt')).toHaveLength(20);
    expect(candidates.map(({ ordinal }) => ordinal)).toEqual(Array.from({ length: 20 }, (_, index) => index + 6));
    expect(candidates.every(({ record }) => record.uniqueKey > 50)).toBe(true);
  });

  it('keeps only records whose uniqueKey exceeds the baseline key', async () => {
    const fake = createFakeStore(SAMPLE_ROWS);

    const candidates = await findLateCommits(fake, VIEW_ID, { count: 3, uniqueKey: 40 });

    expect(fake.callsOf('getRecordAt')).toEqual([call('getRecordAt', VIEW_ID, 4, true), call('getRecordAt', VIEW_ID, 5, true)]);
    expect(candidates.map(({ record, ordinal }) => [record.uniqueKey, ordinal])).toEqual([[50, 5]]);
  });

  it('reads the newest record of every record as the baseline, and key 0 on an empty form', async () => {
    const empty = createFakeStore([]);
    expect(await readSaveBaseline(empty, VIEW_ID)).toEqual({ count: 0, uniqueKey: 0 });
    expect(empty.callsOf('getRecordAt')).toEqual([]);

    const sample = createFakeStore(SAMPLE_ROWS);
    expect(await readSaveBaseline(sample, VIEW_ID)).toEqual({ count: 5, uniqueKey: 50 });
    expect(sample.calls).toEqual([call('countRecords', VIEW_ID, true), call('getRecordAt', VIEW_ID, 5, true)]);
  });
});

describe('retrying a count refresh', () => {
  it('repeats only the count request and clears the failure without losing the New draft', async () => {
    const h = await mounted();
    h.controller.newRecord();
    h.controller.edit('Name', 'Draft');
    h.store.dispatch({ type: 'requestFailed', error: networkFailure(), retry: { kind: 'count' } });
    h.fake.addRow({ Name: 'Fay' });

    const mark = h.fake.calls.length;
    await h.controller.retry();

    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false)]);
    expect(h.store.state).toMatchObject({ position: 'new', count: 5, pendingError: null, busy: null });
    expect(h.store.state.drafts.Name).toBe('Draft');
    expect(h.store.state.dirty.has('Name')).toBe(true);
  });
});

function dto(entry: Row, position: number, count: number): RecordDto {
  return {
    globalRecordId: entry.globalRecordId,
    uniqueKey: entry.uniqueKey,
    recStatus: entry.recStatus,
    position,
    count,
    values: { ...entry.values },
  };
}

function loadedState(record: RecordDto, seq = 1): RecordSessionState {
  return recordSessionReducer(initialSessionState(definition), {
    type: 'recordLoaded',
    seq,
    record,
    position: record.position,
    count: record.count,
    notice: null,
  });
}

const ACTIVE_RECORD = dto(SAMPLE_ROWS[0], 1, 4);
const NEXT_RECORD = dto(SAMPLE_ROWS[1], 2, 4);
const DELETED_RECORD = dto(SAMPLE_ROWS[2], 3, 5);

describe('checking a field on blur', () => {
  it('reports the latest dirty draft without a request and clears the error on the next edit', async () => {
    const h = await mounted();
    const mark = h.fake.calls.length;
    h.controller.edit('Age', '121');
    expect(h.store.state.fieldErrors).toEqual({});

    h.controller.checkField('Age');

    expect(h.store.state.fieldErrors).toEqual({
      Age: ['Value is not in the given range. Minimum Range: 0  Maximum Range: 120'],
    });
    h.controller.edit('Age', '120');
    expect(h.store.state.fieldErrors).toEqual({});
    expect(callsSince(h.fake, mark)).toEqual([]);
  });

  it.each([
    { operation: 'PUT', includeDeleted: false, method: 'updateRecord', position: 1 },
    { operation: 'POST with relocation', includeDeleted: true, method: 'createRecord', position: 6 },
  ] as const)('keeps feedback for a newer draft after $operation succeeds', async ({ includeDeleted, method, position }) => {
    const h = await mounted({ includeDeleted });
    const held = deferred<undefined>();
    const holdResponse = async (response: Promise<RecordDto>) => {
      const record = await response;
      await held.promise;
      return record;
    };
    if (method === 'createRecord') {
      const create = h.fake.createRecord;
      vi.spyOn(h.fake, method).mockImplementationOnce((...args) => holdResponse(create(...args)));
      h.controller.newRecord();
    } else {
      const update = h.fake.updateRecord;
      vi.spyOn(h.fake, method).mockImplementationOnce((...args) => holdResponse(update(...args)));
    }
    h.controller.edit('Name', 'Bea');
    h.controller.edit('Age', '35');
    const saving = h.controller.save();
    await waitFor(() => expect(h.fake.callsOf(method)).toHaveLength(1));
    expect(h.store.state.busy).toBe('saving');

    h.controller.edit('Age', '121');
    h.controller.checkField('Age');
    const errors = { Age: ['Value is not in the given range. Minimum Range: 0  Maximum Range: 120'] };
    expect(h.store.state.fieldErrors).toEqual(errors);
    // Seed feedback for a saved field to check that only retained drafts keep their errors.
    h.store.dispatch({ type: 'fieldChecked', field: 'Name', messages: ['Check the name.'] });
    expect(h.store.state.fieldErrors.Name).toEqual(['Check the name.']);

    held.resolve(undefined);
    await saving;

    expect(h.store.state).toMatchObject({
      position, busy: null, formError: null,
      record: { values: { Name: 'Bea', Age: 35 } },
      drafts: { Name: 'Bea', Age: '121' },
      dirty: new Set(['Age']),
    });
    expect(h.store.state.fieldErrors).toEqual(errors);
  });

  const invalidDrafts = { ...ACTIVE_RECORD.values, Age: '121', Code: 121 };
  it.each<{ reason: string; field: string; overrides: Partial<RecordSessionState> }>([
    { reason: 'an untouched invalid draft', field: 'Age', overrides: { dirty: new Set() } },
    {
      reason: 'an untouched field with a server error', field: 'Age',
      overrides: { dirty: new Set(), fieldErrors: { Age: ['Rejected by the server.'] } },
    },
    { reason: 'a read-only field', field: 'Code', overrides: {} },
    { reason: 'a loaded deleted record', field: 'Age', overrides: { record: DELETED_RECORD } },
    { reason: 'a deleted conflict', field: 'Age', overrides: { deletedConflict: true } },
    { reason: 'a non-data field', field: 'Heading', overrides: {} },
    { reason: 'a passing draft', field: 'Age', overrides: { drafts: { ...invalidDrafts, Age: '120' } } },
  ])('does not dispatch feedback for $reason', ({ field, overrides }) => {
    const initial = {
      ...loadedState(ACTIVE_RECORD),
      drafts: invalidDrafts,
      dirty: new Set([field]),
      ...overrides,
    };
    const store = makeStore(initial);
    const dispatch = vi.spyOn(store, 'dispatch');
    const controller = createSessionController(createFakeStore(SAMPLE_ROWS), store);

    controller.checkField(field);

    expect(dispatch).not.toHaveBeenCalled();
    expect(store.state).toBe(initial);
  });
});

describe('recordSessionReducer', () => {
  it.each<[string, string | null]>([
    [DELETED_NOTICE, DELETED_NOTICE],
    [POSITION_CHANGED_NOTICE, POSITION_CHANGED_NOTICE],
    [RECORD_GONE_NOTICE, RECORD_GONE_NOTICE],
    [problem(403, 'permission_denied').detail, null],
  ])('clears the form error and preserves only navigation notices (%s)', (notice, expectedNotice) => {
    const state: RecordSessionState = {
      ...loadedState(ACTIVE_RECORD),
      drafts: { ...ACTIVE_RECORD.values, Name: 'Draft' },
      dirty: new Set(['Name']),
      fieldStates: { Age: 'disabled' },
      fieldErrors: { Name: ['Check the name.'] },
      formError: 'Check the form.',
      notice,
      pendingError: { error: networkFailure(), retry: { kind: 'count' } },
    };

    const cleared = recordSessionReducer(state, { type: 'saveFeedbackCleared' });

    expect(cleared).toEqual({ ...state, notice: expectedNotice, formError: null });
    expect(cleared.pendingError).toBe(state.pendingError);
  });

  it.each<[string, RetryRequest | null, boolean]>([
    ['no Retry', null, true],
    ['create', { kind: 'create', values: { Name: 'Draft' } }, true],
    ['update', { kind: 'update', id: idOf(10), values: { Name: 'Draft' } }, true],
    ['mount', { kind: 'mount', position: 1 }, false],
    ['loadAt', { kind: 'loadAt', position: 1 }, false],
    ['move', { kind: 'move', move: 'next' }, false],
    ['open', { kind: 'open', id: idOf(10) }, false],
    ['relocate', { kind: 'relocate' }, false],
    ['count', { kind: 'count' }, false],
    ['delete', { kind: 'delete', id: idOf(10) }, false],
    ['postWrite', { kind: 'postWrite', read: { kind: 'recover', activePosition: 1 } }, false],
    ['checkSave', { kind: 'checkSave' }, false],
  ])('clears a pending failure for %s only if superseded by the new Save', (_label, retry, clear) => {
    const state = {
      ...loadedState(ACTIVE_RECORD),
      pendingError: { error: problem(503, 'database_unavailable'), retry },
    };

    const cleared = recordSessionReducer(state, { type: 'saveFeedbackCleared' });

    if (clear) {
      expect(cleared).toEqual({ ...state, pendingError: null });
    } else {
      expect(cleared).toBe(state);
    }
  });

  it('copies blur messages for only the checked field, preserving other feedback', () => {
    const state = {
      ...loadedState(ACTIVE_RECORD),
      fieldErrors: { Name: ['Check the name.'], Age: ['Previous age error.'] },
      formError: 'Review the form.',
    };
    const messages = ['Check the age.'];

    const checked = recordSessionReducer(state, { type: 'fieldChecked', field: 'Age', messages });

    expect(checked.fieldErrors).toEqual({ Name: ['Check the name.'], Age: ['Check the age.'] });
    expect(checked.fieldErrors.Age).not.toBe(messages);
    expect(checked.formError).toBe(state.formError);
    expect(state.fieldErrors.Age).toEqual(['Previous age error.']);
  });

  it.each([
    { reason: 'the name is not a draft key', state: loadedState(ACTIVE_RECORD), field: 'toString' },
    { reason: 'the record is deleted', state: loadedState(DELETED_RECORD), field: 'Age' },
    { reason: 'a save found the record deleted', state: { ...loadedState(ACTIVE_RECORD), deletedConflict: true }, field: 'Age' },
  ])('ignores blur feedback when $reason', ({ state, field }) => {
    expect(recordSessionReducer(state, { type: 'fieldChecked', field, messages: ['Invalid.'] })).toBe(state);
  });
  it.each<[string, 'count' | 'checkSave', number, 'clear' | 'keep' | 'ignore']>([
    ['clears a count failure on current success', 'count', 2, 'clear'],
    ['preserves an uncertain save check failure on current count success', 'checkSave', 2, 'keep'],
    ['ignores a stale count completion with a count failure pending', 'count', 1, 'ignore'],
  ])('%s', (_label, kind, seq, outcome) => {
    const state: RecordSessionState = {
      ...initialSessionState(definition),
      position: 'new',
      count: 4,
      requestSeq: 2,
      pendingError: { error: networkFailure(), retry: { kind } },
      uncertainSave: kind === 'checkSave'
        ? { values: { Name: 'Draft' }, baselineCount: 5, baselineKey: 50, candidates: null }
        : null,
    };

    const next = recordSessionReducer(state, { type: 'countLoaded', count: 5, seq });

    if (outcome === 'ignore') {
      expect(next).toBe(state);
      return;
    }

    expect(next.count).toBe(5);
    expect(next.busy).toBeNull();
    expect(next.pendingError).toBe(outcome === 'clear' ? null : state.pendingError);
    expect(next.uncertainSave).toBe(state.uncertainSave);
  });

  it('merges patched field states and values, marking the values dirty only when asked', () => {
    const state = loadedState(ACTIVE_RECORD);

    const patched = recordSessionReducer(state, {
      type: 'patchFields',
      fieldStates: { Name: 'disabled', Code: 'enabled' },
      values: { Age: 50, Visited: false },
      markDirty: true,
    });

    expect(patched.fieldStates).toEqual({ Name: 'disabled', Code: 'enabled' });
    expect(patched.drafts).toEqual({ ...state.drafts, Age: 50, Visited: false });
    expect([...patched.dirty].sort()).toEqual(['Age', 'Visited']);
    expect(isFieldEnabled(patched, nameField)).toBe(false);
    expect(isFieldEnabled(patched, ageField)).toBe(true);
    // A read-only field stays disabled whatever check code says.
    expect(isFieldEnabled(patched, codeField)).toBe(false);

    const merged = recordSessionReducer(patched, {
      type: 'patchFields',
      fieldStates: { Name: 'enabled' },
      values: { Name: 'Kit' },
      markDirty: false,
    });

    expect(merged.fieldStates).toEqual({ Name: 'enabled', Code: 'enabled' });
    expect(merged.drafts.Name).toBe('Kit');
    expect([...merged.dirty].sort()).toEqual(['Age', 'Visited']);
    expect(isFieldEnabled(merged, nameField)).toBe(true);
  });

  it('keeps every field of a deleted record disabled after an enabled override', () => {
    const everyField = Object.fromEntries(dataFieldsOf(definition).map(({ field }) => [field.name, 'enabled' as const]));

    const state = recordSessionReducer(loadedState(DELETED_RECORD), {
      type: 'patchFields',
      fieldStates: everyField,
      markDirty: false,
    });

    expect(dataFieldsOf(definition).map(({ field }) => [field.name, isFieldEnabled(state, field)])).toEqual([
      ['Name', false],
      ['Age', false],
      ['Visited', false],
      ['Code', false],
    ]);
  });

  it('resets the field states and starts a new session on recordLoaded', () => {
    const patched = recordSessionReducer(loadedState(ACTIVE_RECORD), {
      type: 'patchFields',
      fieldStates: { Name: 'disabled' },
      values: { Age: 50 },
      markDirty: true,
    });

    const reloaded = recordSessionReducer(patched, {
      type: 'recordLoaded',
      seq: 2,
      record: NEXT_RECORD,
      position: 2,
      count: 4,
      notice: null,
    });

    expect(reloaded.fieldStates).toEqual({});
    expect(reloaded.loadSeq).toBe(patched.loadSeq + 1);
    expect(reloaded.dirty.size).toBe(0);
    expect(reloaded.drafts).toEqual({ Name: 'Ben', Age: 41, Visited: false, Code: 'B2' });
  });

  it('invalidates the old field-event session on a same-record reload but preserves unsaved field state', () => {
    const patched = recordSessionReducer(loadedState(ACTIVE_RECORD), {
      type: 'patchFields',
      fieldStates: { Name: 'disabled' },
      values: { Age: 50 },
      markDirty: true,
    });
    const draft = recordSessionReducer(patched, {
      type: 'localValidationFailed', errors: { Age: ['Check the age.'] },
    });
    const eventSession = draft.loadSeq;
    const toggled = recordSessionReducer(draft, { type: 'includeDeletedChanged', includeDeleted: true });
    const reloaded = recordSessionReducer(toggled, {
      type: 'recordLoaded',
      seq: 2,
      record: { ...ACTIVE_RECORD, values: { ...ACTIVE_RECORD.values, Name: 'Fresh', Age: 35 } },
      position: 1,
      count: 5,
      notice: null,
      keepDrafts: true,
    });

    expect(reloaded.loadSeq).toBe(eventSession + 1);
    expect(reloaded.drafts).toMatchObject({ Name: 'Fresh', Age: 50 });
    expect(reloaded.dirty).toEqual(draft.dirty);
    expect(reloaded.fieldStates).toEqual(draft.fieldStates);
    expect(reloaded.fieldErrors).toEqual(draft.fieldErrors);
  });

  it('ignores a completion older than the latest request', () => {
    const started = recordSessionReducer(loadedState(ACTIVE_RECORD), { type: 'started', busy: 'loading', seq: 5 });

    const stale: RecordSessionAction[] = [
      { type: 'recordLoaded', seq: 4, record: NEXT_RECORD, position: 2, count: 4, notice: null },
      { type: 'enteredNew', seq: 4, count: 4 },
      { type: 'countLoaded', seq: 4, count: 9 },
    ];
    for (const action of stale) {
      expect(recordSessionReducer(started, action)).toBe(started);
    }

    const current = recordSessionReducer(started, {
      type: 'recordLoaded',
      seq: 5,
      record: NEXT_RECORD,
      position: 2,
      count: 4,
      notice: null,
    });
    expect(shownRecord(current).globalRecordId).toBe('rec-0020');
    expect(current.busy).toBeNull();
  });

  it.each<[string, RecordSessionAction]>([
    ['started', { type: 'started', busy: 'saving', seq: 2 }],
    ['recordLoaded', { type: 'recordLoaded', seq: 2, record: NEXT_RECORD, position: 2, count: 4, notice: null }],
    ['enteredNew', { type: 'enteredNew', seq: 2, count: 4 }],
    ['countLoaded', { type: 'countLoaded', count: 3 }],
    ['goToRejected', { type: 'goToRejected', message: 'Enter a position from 1 to 4.' }],
    ['edited', { type: 'edited', field: 'Age', draft: '77' }],
    ['saveFeedbackCleared', { type: 'saveFeedbackCleared' }],
    ['localValidationFailed', { type: 'localValidationFailed', errors: { Name: ['Too long.'] } }],
    ['requestRejected', { type: 'requestRejected', error: problem(415, 'unsupported_media_type') }],
    ['requestFailed', { type: 'requestFailed', error: networkFailure(), retry: { kind: 'loadAt', position: 1 } }],
    ['deletedConflict', { type: 'deletedConflict' }],
    [
      'uncertainSaveDetected',
      { type: 'uncertainSaveDetected', error: networkFailure(), values: { Name: 'x' }, baselineCount: 5, baselineKey: 50 },
    ],
    ['includeDeletedChanged', { type: 'includeDeletedChanged', includeDeleted: true }],
    ['patchFields', { type: 'patchFields', fieldStates: { Age: 'disabled' }, values: { Age: 12 }, markDirty: true }],
    ['noticeShown', { type: 'noticeShown', message: 'Shown.' }],
  ])('applies %s purely, without mutating its input', (_label, action) => {
    const state = recordSessionReducer(loadedState(ACTIVE_RECORD), { type: 'edited', field: 'Name', draft: 'Kit' });
    const before = structuredClone(state);

    const first = recordSessionReducer(state, action);
    const second = recordSessionReducer(state, action);

    expect(first).toEqual(second);
    expect(state).toEqual(before);
  });
});

type PermissionedDefinition = FormDefinition & { canInsert: boolean; canUpdate: boolean };

const withPermissions = (canInsert: boolean, canUpdate: boolean): PermissionedDefinition => ({
  ...definition,
  canInsert,
  canUpdate,
});

describe('form permissions', () => {
  it('defaults both permissions to true when the definition carries none', () => {
    expect(permissionsOf(definition)).toEqual({ canInsert: true, canUpdate: true });
    expect(permissionsOf(withPermissions(false, true))).toEqual({ canInsert: false, canUpdate: true });
    expect(permissionsOf(withPermissions(true, false))).toEqual({ canInsert: true, canUpdate: false });
  });

  it('disables New when the form allows no insert', async () => {
    const h = await mounted({ form: withPermissions(false, true) });
    const settled = h.store.state;
    expect(canCreate(settled)).toBe(false);
    expect(canSave(settled)).toBe(true);

    h.controller.newRecord();

    expect(h.store.state).toBe(settled);
    expect(positionText(h.store.state)).toBe('[1] of 4');
    expect(writesOf(h.fake)).toEqual([]);
  });

  it('disables Save and Delete of an existing record when the form allows no update', async () => {
    const h = await mounted({ form: withPermissions(true, false) });
    expect(canCreate(h.store.state)).toBe(true);
    expect(canDelete(h.store.state)).toBe(false);

    h.controller.edit('Name', 'Bea');
    expect(canSave(h.store.state)).toBe(false);
    await h.controller.save();
    await h.controller.remove();
    expect(writesOf(h.fake)).toEqual([]);

    h.controller.newRecord();
    expect(canSave(h.store.state)).toBe(true);
  });
});
