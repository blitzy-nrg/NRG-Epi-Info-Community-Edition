import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { StrictMode } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, createApi } from '../api/client';
import type { CountResponse, FieldDef, FormDefinition, PageDef, RecordDto, Values } from '../api/contract';
import { maxLengthMessage } from '../validation/messages';
import {
  MAX_UNCERTAIN_CANDIDATES,
  canCreate,
  canDelete,
  canMove,
  canSave,
  createSessionController,
  dataFieldsOf,
  findLateCommits,
  initialSessionState,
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
  SessionController,
  SessionDeps,
  SessionStore,
} from './recordSession';
import { useRecordSession } from './useRecordSession';

// The record session against an in-memory backend that applies the server's ordinal rules and logs its calls.

/* ---------------------------------------------------------------------- Form fixture */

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

/* ---------------------------------------------------------------------- Stored rows */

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

/* ---------------------------------------------------------------------- Fake backend */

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

/* ---------------------------------------------------------------------- Session harness */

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

/* ---------------------------------------------------------------------- Pure helpers */

const MOVES: readonly Move[] = ['first', 'previous', 'next', 'last'];
const NO_MOVES: Record<Move, boolean> = { first: false, previous: false, next: false, last: false };

describe('position display and toolbar moves', () => {
  it.each<[Position, number, string]>([
    [3, 4, '[3] of 4'],
    ['new', 4, 'New of 4'],
    [null, 4, '\u2013 of 4'],
    ['new', 0, 'New of 0'],
  ])('positionText for position %s of %i reads "%s"', (position, count, text) => {
    expect(positionText({ position, count })).toBe(text);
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

/* ---------------------------------------------------------------------- Navigation */

describe('record navigation', () => {
  let h: Harness;

  beforeEach(() => {
    h = setup();
  });

  // Reads never write: no navigation sends a create, an update or a delete.
  afterEach(() => {
    expect(writesOf(h.fake)).toEqual([]);
  });

  it('mounts at the first record of the active set', async () => {
    await h.controller.mount();

    expect(h.fake.calls).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 1, false)]);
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

  it('enters New without a call, and steps back to the last record from it', async () => {
    await h.controller.mount();
    h.controller.edit('Name', 'Draft');

    let mark = h.fake.calls.length;
    h.controller.newRecord();
    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(positionText(h.store.state)).toBe('New of 4');
    expect(h.store.state.record).toBeNull();
    expect(h.store.state.drafts).toEqual(BLANK_VALUES);
    expect(h.store.state.dirty.size).toBe(0);

    mark = h.fake.calls.length;
    await h.controller.previous();
    expect(callsSince(h.fake, mark)).toEqual([call('countRecords', VIEW_ID, false), call('getRecordAt', VIEW_ID, 4, false)]);
    expect(positionText(h.store.state)).toBe('[4] of 4');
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
  ])('enters New of 0 on mount when the form has %s', async (_label, rows) => {
    h = await mounted({ rows });

    const state = h.store.state;
    expect(positionText(state)).toBe('New of 0');
    expect(state.position).toBe('new');
    expect(h.fake.callsOf('getRecordAt')).toEqual([]);
    expect(state.notice).toBeNull();
    expect(state.formError).toBeNull();
    expect(state.pendingError).toBeNull();
    expect(state.busy).toBeNull();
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
    expect(h.store.state.includeDeleted).toBe(true);
    expect(h.store.state.count).toBe(5);
    expect(positionText(h.store.state)).toBe('[5] of 5');

    await h.controller.goTo('3');
    const state = h.store.state;
    expect(h.fake.callsOf('getRecordAt').at(-1)).toEqual(call('getRecordAt', VIEW_ID, 3, true));
    expect(shownRecord(state)).toMatchObject({ uniqueKey: 30, recStatus: 0 });
    expect(positionText(state)).toBe('[3] of 5');
    expect(isRecordReadOnly(state)).toBe(true);
    expect(canSave(state)).toBe(false);
    expect(canDelete(state)).toBe(false);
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
      call('countRecords', VIEW_ID, true),
      call('getRecord', VIEW_ID, 'rec-0020'),
      call('countRecords', VIEW_ID, true),
      call('getRecordAt', VIEW_ID, 3, true),
      call('getRecordAt', VIEW_ID, 1, true),
      call('getRecordAt', VIEW_ID, 2, true),
    ]);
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

/* ---------------------------------------------------------------------- Delete and recovery */

describe('deleting a record', () => {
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

/* ---------------------------------------------------------------------- Saving */

describe('saving a record', () => {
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

  it('blocks a save locally when a draft fails validation', async () => {
    const h = await mounted();
    h.controller.edit('Name', 'abcdefghijk');

    const mark = h.fake.calls.length;
    await h.controller.save();

    expect(callsSince(h.fake, mark)).toEqual([]);
    expect(h.store.state.fieldErrors).toEqual({ Name: [maxLengthMessage(nameField)] });
    expect(maxLengthMessage(nameField)).toBe('Name must be at most 10 characters.');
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

  it('turns the record read-only and keeps the drafts when a PUT finds it deleted', async () => {
    const h = await mounted();
    h.controller.edit('Name', 'Bea');
    h.fake.failNext('updateRecord', problem(409, 'record_deleted'));

    await h.controller.save();

    const state = h.store.state;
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

    mark = h.fake.calls.length;
    await h.controller.retry();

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
});

/* ---------------------------------------------------------------------- Uncertain create */

describe('a create whose outcome is unknown', () => {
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

/* ---------------------------------------------------------------------- Reducer */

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

describe('recordSessionReducer', () => {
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

/* ---------------------------------------------------------------------- Permissions */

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
