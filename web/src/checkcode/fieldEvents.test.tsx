import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { useState } from 'react';
import { ApiError, configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type { Diagnostic, FieldDef, FieldEventRequest, FieldEventResponse, FormDefinition } from '../api/contract';
import { MessageDialog } from '../components/MessageDialog';
import { Notice } from '../components/Notice';
import { fieldTraits } from '../fields/fieldRegistry';
import { PageFields } from '../fields/GroupSection';
import { draftFromScalar } from '../state/recordSession';
import type { FieldDraft } from '../validation/validateField';
import {
  applyFieldEventResponse,
  buildFieldEventRequest,
  diagnosticNotice,
  fieldEventFailureNotice,
  isEventField,
  useFieldEvents,
} from './fieldEvents';
import type { FieldEventPatch, FieldEvents } from './fieldEvents';

// SC-10: a field-event response reaches the screen, and the queue and trigger rules hold (one request at a time per
// editor session, built at send time; FieldBefore on focus, FieldAfter on a valid blur, FieldClick per control, C-32).
// The form is synthetic, never a seeded one. Fields render through the real PageFields chain, and every request goes
// to a stub transport whose answers each test releases explicitly.

// Node's Request, which openapi-fetch builds every call on, rejects relative URLs, so the client uses an absolute base.
const BASE = 'http://api.test';
const FIELD_EVENT_URL = `${BASE}/api/forms/7/checkcode/field-event`;

// The client's own sentence for a call that received no response (src/api/client.ts).
const NETWORK_DETAIL = 'The server could not be reached. Check the connection and try again.';

type FieldSpec = {
  name: string;
  fieldType: FieldDef['fieldType'];
  validation?: Partial<FieldDef['validation']>;
  options?: FieldDef['options'];
};

/** A complete FieldDef on page 1 whose prompt is its name: the exact type has no optional member. */
function field(tabIndex: number, spec: FieldSpec): FieldDef {
  const unsupported = spec.fieldType === 'unsupported';
  return {
    name: spec.name,
    fieldType: spec.fieldType,
    prompt: spec.name,
    tabIndex,
    pageId: 1,
    unsupported,
    unsupportedType: unsupported ? 'Image' : null,
    validation: {
      required: false,
      readOnly: false,
      maxLength: null,
      lower: null,
      upper: null,
      pattern: null,
      ...spec.validation,
    },
    options: spec.options ?? null,
  };
}

const TRIGGER = field(1, { name: 'Trigger', fieldType: 'text' });
const TARGET = field(2, { name: 'Target', fieldType: 'text' });
const LOCKED = field(3, { name: 'Locked', fieldType: 'text', validation: { readOnly: true } });
const FLAG = field(4, { name: 'Flag', fieldType: 'checkbox' });
const CHOICE = field(5, {
  name: 'Choice',
  fieldType: 'legalValues',
  options: [
    { value: 'A', label: 'A' },
    { value: 'B', label: 'B' },
  ],
});
const AMOUNT = field(6, { name: 'Amount', fieldType: 'number', validation: { lower: 0, upper: 10 } });
const NEEDED = field(7, { name: 'Needed', fieldType: 'text', validation: { required: true } });
const CAPTION = field(8, { name: 'Caption', fieldType: 'label' });
const VISIT_DATE = field(9, {
  name: 'VisitDate',
  fieldType: 'date',
  validation: { lower: '2011-01-15', upper: '2012-12-31', pattern: 'MM-DD-YYYY zzz' },
});
const PICK = field(10, {
  name: 'Pick',
  fieldType: 'option',
  options: [
    { value: 0, label: 'Zero' },
    { value: 1, label: 'One' },
    { value: 2, label: 'Two' },
  ],
});

const PAGE = {
  pageId: 1,
  name: 'Page 1',
  position: 1,
  fields: [TRIGGER, TARGET, LOCKED, FLAG, CHOICE, AMOUNT, NEEDED, CAPTION, VISIT_DATE, PICK],
};

const definition: FormDefinition = {
  viewId: 7,
  name: 'Synthetic',
  pages: [PAGE],
  gridColumns: ['Trigger', 'Target'],
  unsupportedCheckCode: [],
};

// Every data field of the definition: the label is not one.
const DATA_FIELD_NAMES = ['Amount', 'Choice', 'Flag', 'Locked', 'Needed', 'Pick', 'Target', 'Trigger', 'VisitDate'];

function emptyResponse(): FieldEventResponse {
  return { enabled: [], disabled: [], cleared: [], assigned: {}, dialogs: [], diagnostics: [] };
}

function runtimeError(line: number, message: string): Diagnostic {
  return { severity: 'error', form: 'Synthetic', line, command: 'ASSIGN', message };
}

type Deferred<T> = { promise: Promise<T>; resolve: (value: T) => void; reject: (reason: unknown) => void };

function deferred<T>(): Deferred<T> {
  let resolve: (value: T) => void = () => undefined;
  let reject: (reason: unknown) => void = () => undefined;
  const promise = new Promise<T>((onResolve, onReject) => {
    resolve = onResolve;
    reject = onReject;
  });
  return { promise, resolve, reject };
}

type SentCall = { url: string; method: string; body: FieldEventRequest; signal: AbortSignal };

/** A response to answer with, or the rejection fetch raises when no response arrives. */
type Outcome = Response | Error;

let calls: SentCall[] = [];
// One held answer per call, in call order, unless autoReply answers every call at once.
let replies: Deferred<Response>[] = [];
let autoReply: (() => Response) | null = null;

const stub: FetchLike = async (request) => {
  const body: unknown = JSON.parse(await request.text());
  calls.push({ url: request.url, method: request.method, body: body as FieldEventRequest, signal: request.signal });
  if (autoReply !== null) {
    return autoReply();
  }
  const reply = deferred<Response>();
  replies.push(reply);
  return reply.promise;
};

function ok(body: FieldEventResponse): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function internalError(detail = 'An unexpected error occurred.'): Response {
  const body = {
    type: 'about:blank',
    title: 'Internal Server Error',
    status: 500,
    detail,
    code: 'internal_error',
  };
  return new Response(JSON.stringify(body), { status: 500, headers: { 'Content-Type': 'application/problem+json' } });
}

/** The bodies sent so far, after checking that every call went to the field-event endpoint. */
function sentRequests(): FieldEventRequest[] {
  for (const call of calls) {
    expect(call.method).toBe('POST');
    expect(call.url).toBe(FIELD_EVENT_URL);
  }
  return calls.map((call) => call.body);
}

function sent(event: FieldEventRequest['event']): FieldEventRequest[] {
  return sentRequests().filter((request) => request.event === event);
}

async function waitForCalls(count: number): Promise<void> {
  await waitFor(() => {
    expect(calls).toHaveLength(count);
  });
}

function heldReply(index: number): Deferred<Response> {
  const reply = replies.at(index);
  if (reply === undefined) {
    throw new Error(`Request ${index + 1} has not been sent.`);
  }
  return reply;
}

function complete(reply: Deferred<Response>, outcome: Outcome): void {
  if (outcome instanceof Error) {
    reply.reject(outcome);
  } else {
    reply.resolve(outcome);
  }
}

/** Releases the answer of request `index` without waiting for the requests queued behind it. */
async function answer(index: number, outcome: Outcome): Promise<void> {
  const reply = heldReply(index);
  await act(async () => {
    complete(reply, outcome);
  });
}

/**
 * Releases the answer of request `index` and waits, inside act, until `queue` settles: by default the current
 * session's queue as it stands once the answer is released.
 */
async function settle(index: number, outcome: Outcome, queue?: Promise<unknown>): Promise<void> {
  const reply = heldReply(index);
  await act(async () => {
    complete(reply, outcome);
    await (queue ?? events().drain());
  });
}

/** Waits, inside act, until every request queued in the current session has settled. */
async function settleQueue(): Promise<void> {
  await act(async () => {
    await events().drain();
  });
}

type HarnessProps = {
  sessionId: number;
  active: boolean;
  initialDrafts?: Readonly<Record<string, FieldDraft>>;
  /** Enabled state by field name; false disables the field as a check-code DISABLE does. */
  initialOverrides?: Readonly<Record<string, boolean>>;
};

// The hook's result as of the latest render, so a test can await drain() of the session it means.
let latest: FieldEvents | undefined;

function events(): FieldEvents {
  if (latest === undefined) {
    throw new Error('The harness has not rendered.');
  }
  return latest;
}

/**
 * The editor in miniature: drafts, dirty names and enabled overrides as local state, the page through PageFields,
 * the first dialog through MessageDialog and every notice through Notice. A user edit sets a draft; a patch sets its
 * drafts, marks them dirty and stores its overrides. Read-only enforcement is FieldView's.
 */
function Harness({ sessionId, active, initialDrafts = {}, initialOverrides = {} }: HarnessProps): JSX.Element {
  const [drafts, setDrafts] = useState<Readonly<Record<string, FieldDraft>>>(initialDrafts);
  const [dirty, setDirty] = useState<ReadonlySet<string>>(new Set<string>());
  const [overrides, setOverrides] = useState<Readonly<Record<string, boolean>>>(initialOverrides);

  const patchFields = (patch: FieldEventPatch): void => {
    const values = patch.values ?? {};
    const states = Object.entries(patch.fieldStates ?? {}).map(([name, state]): [string, boolean] => [
      name,
      state === 'enabled',
    ]);
    setDrafts((current) => ({ ...current, ...values }));
    if (patch.markDirty) {
      setDirty((current) => new Set([...current, ...Object.keys(values)]));
    }
    setOverrides((current) => ({ ...current, ...Object.fromEntries(states) }));
  };

  const fieldEvents = useFieldEvents({ definition, sessionId, drafts, active, patchFields });
  latest = fieldEvents;
  const dialog = fieldEvents.dialogs.at(0);

  return (
    <div
      data-testid="editor"
      data-field-events={fieldEvents.busy ? 'busy' : 'idle'}
      data-dirty={[...dirty].sort().join(',')}
    >
      <PageFields
        page={PAGE}
        drafts={drafts}
        errors={{}}
        isDisabled={(f) => !active || overrides[f.name] === false}
        onChange={(f, draft) => setDrafts((current) => ({ ...current, [f.name]: draft }))}
        onFieldFocus={fieldEvents.onFieldFocus}
        onFieldBlur={fieldEvents.onFieldBlur}
        onFieldClick={fieldEvents.onFieldClick}
      />
      {fieldEvents.notices.map((notice) => (
        <Notice key={notice.id} message={notice.message} onDismiss={() => fieldEvents.dismissNotice(notice.id)} />
      ))}
      {dialog === undefined ? null : (
        <MessageDialog message={dialog.message} title={dialog.title} onClose={fieldEvents.dismissDialog} />
      )}
    </div>
  );
}

function renderHarness(props: Partial<HarnessProps> = {}): { rerender: (next: Partial<HarnessProps>) => void } {
  const initial: HarnessProps = { sessionId: 1, active: true, ...props };
  const view = render(<Harness {...initial} />);
  return { rerender: (next) => view.rerender(<Harness {...initial} {...next} />) };
}

function editor(): HTMLElement {
  return screen.getByTestId('editor');
}

function queueState(): string | null {
  return editor().getAttribute('data-field-events');
}

function dirtyNames(): string | null {
  return editor().getAttribute('data-dirty');
}

function input(label: string): HTMLInputElement {
  const element = screen.getByLabelText(label);
  if (!(element instanceof HTMLInputElement)) {
    throw new Error(`${label} is not an input.`);
  }
  return element;
}

function select(label: string): HTMLSelectElement {
  const element = screen.getByRole('combobox', { name: label });
  if (!(element instanceof HTMLSelectElement)) {
    throw new Error(`${label} is not a select.`);
  }
  return element;
}

beforeEach(() => {
  calls = [];
  replies = [];
  autoReply = null;
  configureApi({ baseUrl: BASE, fetch: stub });
});

afterEach(() => {
  cleanup();
  resetApi();
  latest = undefined;
});

describe('applyFieldEventResponse', () => {
  it('turns a cleared field into the empty draft and marks it dirty', () => {
    const { patch } = applyFieldEventResponse(definition, {
      ...emptyResponse(),
      cleared: ['Target', 'Caption', 'NotOnTheForm'],
    });

    expect(patch.markDirty).toBe(true);
    expect(patch.values).toEqual({ Target: draftFromScalar(TARGET, null) });
    expect(patch.values?.Target).toBeNull();
  });

  it('gives a read-only field no enabled override', () => {
    const { patch } = applyFieldEventResponse(definition, { ...emptyResponse(), enabled: ['Locked', 'Target'] });

    expect(Object.hasOwn(patch.fieldStates ?? {}, 'Locked')).toBe(false);
    expect(patch.fieldStates).toEqual({ Target: 'enabled' });
  });
});

describe('buildFieldEventRequest', () => {
  it('sends a draft whose type does not fit its field as null, and every data field read-only ones included', () => {
    const request = buildFieldEventRequest(definition, 'FieldAfter', TRIGGER, { Amount: 'abc', Locked: 'kept' });

    expect(request).toEqual({
      event: 'FieldAfter',
      fieldName: 'Trigger',
      values: {
        Trigger: null,
        Target: null,
        Locked: 'kept',
        Flag: null,
        Choice: null,
        Amount: null,
        Needed: null,
        Pick: null,
        VisitDate: null,
      },
    });
  });

  it('preserves a stored unlisted option on another page when a different field raises an event', () => {
    const option = {
      ...field(1, { name: 'StoredOption', fieldType: 'option', options: [{ value: 0, label: 'Current' }] }),
      pageId: 2,
    };
    const otherPage = { pageId: 2, name: 'Page 2', position: 2, fields: [option] };
    const request = buildFieldEventRequest({ ...definition, pages: [PAGE, otherPage] }, 'FieldAfter', TRIGGER, {
      Trigger: 'ready',
      StoredOption: draftFromScalar(option, 7),
    });

    expect(request).toMatchObject({ fieldName: 'Trigger', values: { Trigger: 'ready', StoredOption: 7 } });
  });
});

describe('isEventField', () => {
  it.each<{ fieldType: FieldDef['fieldType']; readOnly: boolean; expected: boolean }>([
    { fieldType: 'text', readOnly: false, expected: true },
    { fieldType: 'multiline', readOnly: false, expected: true },
    { fieldType: 'number', readOnly: false, expected: true },
    { fieldType: 'date', readOnly: false, expected: true },
    { fieldType: 'checkbox', readOnly: false, expected: true },
    { fieldType: 'option', readOnly: false, expected: true },
    { fieldType: 'legalValues', readOnly: false, expected: true },
    { fieldType: 'label', readOnly: false, expected: false },
    { fieldType: 'group', readOnly: false, expected: false },
    { fieldType: 'unsupported', readOnly: false, expected: false },
    { fieldType: 'text', readOnly: true, expected: false },
    { fieldType: 'checkbox', readOnly: true, expected: false },
  ])('is $expected for a $fieldType field with readOnly $readOnly', ({ fieldType, readOnly, expected }) => {
    expect(isEventField(field(1, { name: 'Probe', fieldType, validation: { readOnly } }))).toBe(expected);
  });
});

describe('fieldTraits click rules', () => {
  it.each<{ fieldType: FieldDef['fieldType']; expected: ReturnType<typeof fieldTraits>['click'] }>([
    { fieldType: 'label', expected: 'none' },
    { fieldType: 'group', expected: 'none' },
    { fieldType: 'text', expected: 'none' },
    { fieldType: 'multiline', expected: 'none' },
    { fieldType: 'number', expected: 'none' },
    { fieldType: 'date', expected: 'none' },
    { fieldType: 'checkbox', expected: 'anyClick' },
    { fieldType: 'option', expected: 'anyClick' },
    { fieldType: 'legalValues', expected: 'ownClick' },
    { fieldType: 'unsupported', expected: 'none' },
  ])('uses $expected for $fieldType', ({ fieldType, expected }) => {
    expect(fieldTraits(fieldType).click).toBe(expected);
  });
});

describe('useFieldEvents', () => {
  it('applies enabled, disabled, cleared, assigned and dialogs to the editor, one dialog at a time', async () => {
    renderHarness({ initialDrafts: { Choice: 'A' }, initialOverrides: { Amount: false } });
    expect(input('Amount').disabled).toBe(true);

    fireEvent.focus(input('Trigger'));
    await waitForCalls(1);
    expect(sentRequests()).toMatchObject([{ event: 'FieldBefore', fieldName: 'Trigger' }]);

    await settle(
      0,
      ok({
        ...emptyResponse(),
        enabled: ['Amount'],
        disabled: ['Target'],
        cleared: ['Choice'],
        assigned: { Trigger: 'x' },
        dialogs: [
          { message: 'First', title: null },
          { message: 'Second', title: 'T' },
        ],
      }),
    );

    expect(input('Target').disabled).toBe(true);
    expect(input('Amount').disabled).toBe(false);
    expect(select('Choice').value).toBe('');
    expect(input('Trigger').value).toBe('x');
    expect(dirtyNames()).toBe('Choice,Trigger');
    expect(within(screen.getByRole('dialog')).getByText('First')).toBeTruthy();
    expect(screen.queryByText('Second')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'OK' }));
    expect(within(screen.getByRole('dialog', { name: 'T' })).getByText('Second')).toBeTruthy();
    expect(screen.queryByText('First')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'OK' }));
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('keeps a read-only field disabled when check code enables it', async () => {
    renderHarness({ initialOverrides: { Amount: false } });

    fireEvent.focus(input('Trigger'));
    await waitForCalls(1);
    await settle(0, ok({ ...emptyResponse(), enabled: ['Locked', 'Amount'] }));

    expect(input('Amount').disabled).toBe(false);
    expect(input('Locked').disabled).toBe(true);
  });

  it('sends every data field of the current record, typed, with null for an empty or ill-typed draft', async () => {
    renderHarness({ initialDrafts: { Amount: '42', Trigger: '', Flag: true, Choice: 'B', Pick: 1 } });

    fireEvent.focus(input('Target'));
    await waitForCalls(1);
    const [request] = sentRequests();

    expect(request.event).toBe('FieldBefore');
    expect(request.fieldName).toBe('Target');
    expect(Object.keys(request.values).sort()).toEqual(DATA_FIELD_NAMES);
    expect(request.values).toEqual({
      Amount: 42,
      Trigger: null,
      Flag: true,
      Choice: 'B',
      Target: null,
      Locked: null,
      Needed: null,
      Pick: 1,
      VisitDate: null,
    });

    await settle(0, ok(emptyResponse()));
  });

  it('sends one request at a time, each built from the effects of the ones before it', async () => {
    renderHarness();

    fireEvent.focus(input('Trigger'));
    fireEvent.focus(input('Target'));
    expect(queueState()).toBe('busy');
    await waitForCalls(1);
    expect(calls).toHaveLength(1);

    await answer(0, ok({ ...emptyResponse(), assigned: { Amount: 5 } }));
    await waitForCalls(2);
    expect(queueState()).toBe('busy');

    const [first, second] = sentRequests();
    expect(first).toMatchObject({ event: 'FieldBefore', fieldName: 'Trigger' });
    expect(first.values.Amount).toBeNull();
    expect(second).toMatchObject({ event: 'FieldBefore', fieldName: 'Target' });
    expect(second.values.Amount).toBe(5);

    await settle(1, ok(emptyResponse()));
    expect(queueState()).toBe('idle');
    expect(input('Amount').value).toBe('5');
  });

  it('sends a burst of 40 field events in order without skipping or going idle early', async () => {
    renderHarness();
    const fields = ['Trigger', 'Target', 'Amount'];
    const visits = Array.from({ length: 20 }, (_, index) => fields[index % fields.length]);
    const expected = visits.flatMap((fieldName) => [
      { event: 'FieldBefore', fieldName },
      { event: 'FieldAfter', fieldName },
    ]);

    const [first, ...rest] = visits;
    fireEvent.focus(input(first));
    await waitForCalls(1);
    await act(async () => {
      fireEvent.blur(input(first));
      for (const fieldName of rest) {
        const control = input(fieldName);
        fireEvent.focus(control);
        fireEvent.blur(control);
      }
    });
    expect(calls).toHaveLength(1);
    expect(queueState()).toBe('busy');
    expect(screen.queryByRole('status')).toBeNull();

    for (const [index, request] of expected.entries()) {
      await waitForCalls(index + 1);
      expect(calls[index].body).toMatchObject(request);
      expect(queueState()).toBe('busy');
      await answer(index, ok(emptyResponse()));
    }
    await settleQueue();
    expect(sentRequests().map(({ event, fieldName }) => ({ event, fieldName }))).toEqual(expected);
    expect(queueState()).toBe('idle');
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('discards a response that arrives after its editor session ended', async () => {
    const view = renderHarness();

    fireEvent.focus(input('Trigger'));
    await waitForCalls(1);
    const endedQueue = events().drain();
    view.rerender({ sessionId: 2 });
    expect(queueState()).toBe('idle');

    await settle(
      0,
      ok({
        ...emptyResponse(),
        disabled: ['Target'],
        assigned: { Target: 'late' },
        dialogs: [{ message: 'Late', title: null }],
      }),
      endedQueue,
    );

    expect(input('Target').disabled).toBe(false);
    expect(input('Target').value).toBe('');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(dirtyNames()).toBe('');
    expect(queueState()).toBe('idle');
  });

  it('never sends the queued requests of an editor session that ended', async () => {
    const view = renderHarness();

    fireEvent.focus(input('Trigger'));
    fireEvent.focus(input('Target'));
    await waitForCalls(1);
    // A wrongly sent second request is answered at once, so the queue still drains and the count assertion fails.
    autoReply = () => ok(emptyResponse());
    const endedQueue = events().drain();
    view.rerender({ sessionId: 2 });

    expect(calls[0].signal.aborted).toBe(true);
    await act(async () => endedQueue);
    await answer(0, ok(emptyResponse()));

    expect(calls).toHaveLength(1);
    expect(queueState()).toBe('idle');
  });

  it('sends no queued request once the record stops taking events', async () => {
    const view = renderHarness();

    fireEvent.focus(input('Trigger'));
    fireEvent.focus(input('Target'));
    await waitForCalls(1);
    autoReply = () => ok(emptyResponse());
    const queue = events().drain();
    view.rerender({ active: false });
    expect(calls[0].signal.aborted).toBe(true);
    await act(async () => queue);
    expect(queueState()).toBe('idle');

    view.rerender({ active: true });
    await answer(0, new TypeError('Aborted transport'));
    expect(calls).toHaveLength(1);
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('shows an error diagnostic as a notice and keeps the effects before it', async () => {
    const error: Diagnostic = {
      severity: 'error',
      form: 'Synthetic',
      line: 3,
      command: 'ASSIGN',
      message: 'Unknown field X.',
    };
    renderHarness();

    fireEvent.focus(input('Trigger'));
    await waitForCalls(1);
    await settle(0, ok({ ...emptyResponse(), disabled: ['Target'], diagnostics: [error] }));

    expect(diagnosticNotice(error)).toContain('line 3');
    expect(within(screen.getByRole('status')).getByText(diagnosticNotice(error))).toBeTruthy();
    expect(input('Target').disabled).toBe(true);

    fireEvent.focus(input('Trigger'));
    await waitForCalls(2);
    await settle(1, ok({ ...emptyResponse(), diagnostics: [{ ...error, severity: 'warning' }] }));

    expect(screen.getAllByRole('status')).toHaveLength(1);

    fireEvent.click(screen.getByRole('button', { name: 'Dismiss' }));
    expect(screen.queryByRole('status')).toBeNull();
  });

  function expectNoticeMessages(messages: readonly string[]): void {
    const notices = screen.getAllByRole('status');
    expect(notices).toHaveLength(messages.length);
    messages.forEach((message, index) => {
      expect(within(notices[index]).getByText(message)).toBeTruthy();
    });
  }

  it('shows all six distinct error diagnostics from one successful response in order', async () => {
    renderHarness();
    const diagnostics = Array.from({ length: 6 }, (_, index) => runtimeError(index + 1, `Unknown field ${index + 1}.`));
    autoReply = () => ok({ ...emptyResponse(), diagnostics });

    fireEvent.focus(input('Trigger'));
    await settleQueue();

    expect(calls).toHaveLength(1);
    expectNoticeMessages(diagnostics.map(({ line, message }) => `Check code error (line ${line}): ${message}`));
  });

  it('evicts only the oldest failures and leaves an earlier diagnostic in place', async () => {
    renderHarness();
    const trigger = input('Trigger');
    const outcomes = [
      ok({ ...emptyResponse(), diagnostics: [runtimeError(3, 'Unknown field X.')] }),
      ...Array.from({ length: 7 }, (_, index) => internalError(`Failure ${index + 1}.`)),
    ];
    for (const response of outcomes) {
      autoReply = () => response;
      fireEvent.focus(trigger);
      await settleQueue();
    }

    expect(calls).toHaveLength(outcomes.length);
    expectNoticeMessages([
      'Check code error (line 3): Unknown field X.',
      'Check code could not run: Failure 3.',
      'Check code could not run: Failure 4.',
      'Check code could not run: Failure 5.',
      'Check code could not run: Failure 6.',
      'Check code could not run: Failure 7.',
    ]);
  });

  it('clears every failure on success and keeps earlier and new error diagnostics', async () => {
    renderHarness();
    const trigger = input('Trigger');
    const outcomes = [
      ok({ ...emptyResponse(), diagnostics: [runtimeError(3, 'Unknown field X.')] }),
      internalError('First failure.'),
      internalError('Second failure.'),
    ];
    for (const response of outcomes) {
      autoReply = () => response;
      fireEvent.focus(trigger);
      await settleQueue();
    }
    expectNoticeMessages([
      'Check code error (line 3): Unknown field X.',
      'Check code could not run: First failure.',
      'Check code could not run: Second failure.',
    ]);

    autoReply = () => ok({ ...emptyResponse(), diagnostics: [runtimeError(9, 'Unknown field Y.')] });
    fireEvent.focus(trigger);
    await settleQueue();

    expectNoticeMessages(['Check code error (line 3): Unknown field X.', 'Check code error (line 9): Unknown field Y.']);
  });

  it('coalesces identical diagnostics in and across responses without merging different lines', async () => {
    renderHarness();
    const trigger = input('Trigger');
    const error = runtimeError(3, 'Unknown field X.');
    const diagnostics = [error, error, { ...error, line: 4 }];
    autoReply = () => ok({ ...emptyResponse(), diagnostics });
    const messages = ['Check code error (line 3): Unknown field X.', 'Check code error (line 4): Unknown field X.'];

    fireEvent.focus(trigger);
    await settleQueue();
    expectNoticeMessages(messages);

    fireEvent.focus(trigger);
    await settleQueue();
    expect(calls).toHaveLength(2);
    expectNoticeMessages(messages);
  });

  it('coalesces repeated failures and hides a dismissed message until the next success', async () => {
    renderHarness();
    autoReply = () => internalError();
    const trigger = input('Trigger');
    const message = 'Check code could not run: An unexpected error occurred.';

    fireEvent.focus(trigger);
    fireEvent.focus(trigger);
    await settleQueue();
    expect(calls).toHaveLength(2);
    expectNoticeMessages([message]);

    fireEvent.click(screen.getByRole('button', { name: 'Dismiss' }));
    expect(screen.queryByRole('status')).toBeNull();
    fireEvent.focus(trigger);
    await settleQueue();
    expect(calls).toHaveLength(3);
    expect(screen.queryByRole('status')).toBeNull();

    autoReply = () => internalError('Different failure.');
    fireEvent.focus(trigger);
    await settleQueue();
    expectNoticeMessages(['Check code could not run: Different failure.']);

    autoReply = () => ok(emptyResponse());
    fireEvent.focus(trigger);
    await settleQueue();
    expect(screen.queryByRole('status')).toBeNull();

    autoReply = () => internalError();
    fireEvent.focus(trigger);
    await settleQueue();
    expectNoticeMessages([message]);
  });

  it('keeps a failure notice dismissed when the FieldAfter from blur fails later', async () => {
    renderHarness();
    const trigger = input('Trigger');
    await act(async () => {
      trigger.focus();
    });
    expect(document.activeElement).toBe(trigger);
    await waitForCalls(1);
    await settle(0, new TypeError('fetch failed'));
    expectNoticeMessages([`Check code could not run: ${NETWORK_DETAIL}`]);

    const dismiss = screen.getByRole('button', { name: 'Dismiss' });
    fireEvent.blur(trigger, { relatedTarget: dismiss });
    await waitForCalls(2);
    expect(sent('FieldAfter')).toMatchObject([{ fieldName: 'Trigger' }]);
    fireEvent.click(dismiss);
    expect(screen.queryByRole('status')).toBeNull();

    await settle(1, new TypeError('fetch failed'));
    expect(screen.queryByRole('status')).toBeNull();
    expect(queueState()).toBe('idle');
  });

  it('does not carry a dismissed failure into the next editor session', async () => {
    const view = renderHarness();
    autoReply = () => internalError();
    const trigger = input('Trigger');
    const message = 'Check code could not run: An unexpected error occurred.';

    fireEvent.focus(trigger);
    await settleQueue();
    expectNoticeMessages([message]);
    fireEvent.click(screen.getByRole('button', { name: 'Dismiss' }));
    expect(screen.queryByRole('status')).toBeNull();

    view.rerender({ sessionId: 2 });
    fireEvent.focus(trigger);
    await settleQueue();
    expectNoticeMessages([message]);
  });

  it('keeps only the five newest distinct notices in arrival order', async () => {
    renderHarness();
    const messages = Array.from({ length: 7 }, (_, index) => `Failure ${index + 1}.`);
    for (const message of messages) {
      autoReply = () => internalError(message);
      fireEvent.focus(input('Trigger'));
      await settleQueue();
    }
    expect(calls).toHaveLength(messages.length);
    expect(events().notices.map(({ message }) => message)).toEqual(
      messages.slice(-5).map((message) => `Check code could not run: ${message}`),
    );
  });

  it.each([
    {
      kind: 'a 500 problem',
      outcome: (): Outcome => internalError(),
      error: new ApiError({ status: 500, code: 'internal_error', detail: 'An unexpected error occurred.' }),
    },
    {
      kind: 'no response',
      outcome: (): Outcome => new TypeError('fetch failed'),
      error: new ApiError({ status: 0, code: 'network_error', detail: NETWORK_DETAIL, network: true }),
    },
  ])('shows a notice, changes nothing and still drains when the call fails with $kind', async ({ outcome, error }) => {
    renderHarness({ initialDrafts: { Trigger: 'typed', Choice: 'B' }, initialOverrides: { Amount: false } });

    fireEvent.focus(input('Trigger'));
    await waitForCalls(1);
    let drained = false;
    const queue = events()
      .drain()
      .then(() => {
        drained = true;
      });
    await act(async () => {
      await Promise.resolve();
    });
    expect(drained).toBe(false);

    await settle(0, outcome(), queue);

    expect(drained).toBe(true);
    const message = fieldEventFailureNotice(error);
    expect(message.startsWith('Check code could not run')).toBe(true);
    expect(within(screen.getByRole('status')).getByText(message)).toBeTruthy();
    expect(input('Trigger').value).toBe('typed');
    expect(select('Choice').value).toBe('B');
    expect(input('Amount').disabled).toBe(true);
    expect(input('Target').disabled).toBe(false);
    expect(dirtyNames()).toBe('');
    expect(queueState()).toBe('idle');
  });

  it.each([
    { draft: 'abc', expected: 0, reason: 'not a number' },
    { draft: '42', expected: 0, reason: 'out of range' },
    { draft: '7', expected: 1, reason: 'valid' },
  ])('raises FieldAfter on blur of a number holding $draft ($reason) only when valid', async ({ draft, expected }) => {
    autoReply = () => ok(emptyResponse());
    renderHarness();

    fireEvent.change(input('Amount'), { target: { value: draft } });
    fireEvent.blur(input('Amount'));
    await settleQueue();

    const after = sent('FieldAfter');
    expect(after).toHaveLength(expected);
    for (const request of after) {
      expect(request.fieldName).toBe('Amount');
      expect(request.values.Amount).toBe(Number(draft));
    }
  });

  it.each([
    { draft: '2013-01-01', valid: false },
    { draft: '2012-12-31', valid: true },
  ])('raises FieldAfter for $draft only when in range, even with a server-zone pattern', async ({ draft, valid }) => {
    autoReply = () => ok(emptyResponse());
    renderHarness();
    const visit = input('VisitDate');

    fireEvent.change(visit, { target: { value: draft } });
    fireEvent.blur(visit);
    await settleQueue();

    expect(visit.value).toBe(draft);
    expect(sentRequests()).toMatchObject(valid
      ? [{ event: 'FieldAfter', fieldName: 'VisitDate', values: { VisitDate: draft } }]
      : []);
  });

  it.each([
    { fieldName: 'Needed', required: true },
    { fieldName: 'Target', required: false },
  ])('raises FieldAfter on blur of an empty field only when optional (required: $required)', async ({ fieldName, required }) => {
    autoReply = () => ok(emptyResponse());
    renderHarness();

    fireEvent.blur(input(fieldName));
    await settleQueue();

    expect(sent('FieldAfter')).toMatchObject(required ? [] : [{ fieldName, values: { [fieldName]: null } }]);
  });

  it('sends no request when a text field reports a control click', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness();

    act(() => { events().onFieldClick(TRIGGER, 'value', true); });
    await settleQueue();

    expect(sentRequests()).toEqual([]);
  });

  it('raises FieldClick once for a checkbox click, carrying the toggled value', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness();

    const flag = screen.getByRole('checkbox', { name: 'Flag' });
    fireEvent.click(flag);
    await settleQueue();

    expect(sent('FieldClick')).toMatchObject([{ fieldName: 'Flag', values: { Flag: true } }]);
    expect(flag).toHaveProperty('checked', true);
  });

  it('raises FieldClick once for each radio click, carrying the selected integer', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness({ initialDrafts: { Pick: 1 } });

    const pick = within(screen.getByRole('group', { name: 'Pick' }));
    const zero = pick.getByRole('radio', { name: 'Zero' });
    const two = pick.getByRole('radio', { name: 'Two' });
    expect(pick.getByRole('radio', { name: 'One' })).toHaveProperty('checked', true);

    fireEvent.click(zero);
    await settleQueue();
    expect(sentRequests()).toHaveLength(1);
    expect(sent('FieldClick')).toMatchObject([{ fieldName: 'Pick', values: { Pick: 0 } }]);
    expect(zero).toHaveProperty('checked', true);

    fireEvent.click(two);
    await settleQueue();
    expect(sentRequests()).toHaveLength(2);
    expect(sent('FieldClick')[1]).toMatchObject({ fieldName: 'Pick', values: { Pick: 2 } });
    expect(two).toHaveProperty('checked', true);
  });

  function choiceRequest(event: FieldEventRequest['event'], value: 'A' | 'B'): FieldEventRequest {
    return {
      event,
      fieldName: 'Choice',
      values: Object.fromEntries(DATA_FIELD_NAMES.map((name) => [name, name === 'Choice' ? value : null] as const)),
    };
  }

  it('raises FieldClick for a click on the legal-values select itself, not an option click or a change', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness({ initialDrafts: { Choice: 'A' } });
    const choice = select('Choice');
    const mouseClick = choiceRequest('FieldClick', 'A');

    fireEvent.mouseDown(choice);
    fireEvent.mouseUp(choice, { detail: 1 });
    fireEvent.click(choice, { detail: 1 });
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick]);

    const option = within(choice).getByRole('option', { name: 'B' });
    fireEvent.mouseDown(option);
    fireEvent.mouseUp(option, { detail: 1 });
    fireEvent.click(option, { detail: 1 });
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick]);

    fireEvent.change(choice, { target: { value: 'B' } });
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick]);
    expect(choice.value).toBe('B');
  });

  it('raises no second FieldClick on a legal-values keyboard commit and sends the new value on blur', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness({ initialDrafts: { Choice: 'A' } });
    const choice = select('Choice');
    const mouseClick = choiceRequest('FieldClick', 'A');

    // Headless Chrome delivers the click as the popup opens, before any change.
    fireEvent.mouseDown(choice);
    fireEvent.mouseUp(choice, { detail: 1 });
    fireEvent.click(choice, { detail: 1 });
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick]);

    fireEvent.change(choice, { target: { value: 'B' } });
    fireEvent.click(choice, { detail: 0 });
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick]);
    expect(choice.value).toBe('B');

    fireEvent.blur(choice);
    await settleQueue();
    expect(sentRequests()).toEqual([mouseClick, choiceRequest('FieldAfter', 'B')]);
  });

  const beforeChoice = choiceRequest('FieldBefore', 'A');
  const clickNewChoice = choiceRequest('FieldClick', 'B');

  it.each([
    {
      sequence: 'mouse open and mouse pick',
      opening: ['press', 'focus'],
      mouseUp: true,
      expected: [beforeChoice, clickNewChoice],
    },
    {
      sequence: 'mouse open and keyboard commit',
      opening: ['press', 'focus'],
      mouseUp: false,
      expected: [beforeChoice],
    },
    {
      sequence: 'a held press released before a keyboard commit',
      opening: ['press', 'focus', 'release'],
      mouseUp: false,
      expected: [beforeChoice],
    },
    {
      sequence: 'keyboard only',
      opening: ['focus', 'keyboardOpen'],
      mouseUp: false,
      expected: [beforeChoice],
    },
    {
      sequence: 'a stale press followed by keydown',
      opening: ['press', 'focus', 'keyDown'],
      mouseUp: false,
      expected: [beforeChoice],
    },
    {
      sequence: 'press, blur and refocus before a keyboard commit',
      opening: ['press', 'focus', 'blur', 'focus'],
      mouseUp: false,
      expected: [beforeChoice, choiceRequest('FieldAfter', 'A'), beforeChoice],
    },
  ] as const)('pairs native legal-values clicks with mouse gestures: $sequence', async ({ opening, mouseUp, expected }) => {
    autoReply = () => ok(emptyResponse());
    renderHarness({ initialDrafts: { Choice: 'A' } });
    const choice = select('Choice');
    const open = {
      press: () => fireEvent.mouseDown(choice, { detail: 1 }),
      focus: () => fireEvent.focus(choice),
      release: () => fireEvent.mouseUp(choice, { detail: 1 }),
      blur: () => fireEvent.blur(choice),
      keyboardOpen: () => fireEvent.keyDown(choice, { key: 'ArrowDown', altKey: true }),
      keyDown: () => fireEvent.keyDown(choice, { key: 'ArrowDown' }),
    };

    for (const step of opening) {
      open[step]();
    }
    await settleQueue();

    // Desktop Chrome delivers the popup click after change, with detail 0 even for a mouse pick.
    fireEvent.change(choice, { target: { value: 'B' } });
    if (mouseUp) {
      fireEvent.mouseUp(choice, { detail: 0 });
    }
    fireEvent.click(choice, { detail: 0 });
    await settleQueue();
    expect(sentRequests()).toEqual(expected);

    fireEvent.blur(choice);
    await settleQueue();
    expect(sentRequests()).toEqual([...expected, choiceRequest('FieldAfter', 'B')]);
  });

  it('raises no event while the record is not active', async () => {
    autoReply = () => ok(emptyResponse());
    renderHarness({ active: false });

    const pick = within(screen.getByRole('group', { name: 'Pick' }));
    const controls = [
      input('Trigger'),
      screen.getByRole('checkbox', { name: 'Flag' }),
      select('Choice'),
      pick.getByRole('radio', { name: 'Zero' }),
    ];
    for (const control of controls) {
      fireEvent.mouseDown(control);
      fireEvent.focus(control);
      fireEvent.click(control, { detail: 1 });
      fireEvent.blur(control);
    }
    expect(queueState()).toBe('idle');
    await settleQueue();

    expect(calls).toHaveLength(0);
  });
});
