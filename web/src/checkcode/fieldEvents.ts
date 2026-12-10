import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { ApiError, api } from '../api/client';
import type {
  Diagnostic,
  FieldDef,
  FieldEventRequest,
  FieldEventResponse,
  FormDefinition,
  Scalar,
} from '../api/contract';
import type { FieldHandlers } from '../fields/GroupSection';
import { dataFieldsOf, draftFromScalar } from '../state/recordSession';
import type { FieldPatch, FieldState } from '../state/recordSession';
import { coerceFieldDraft, validateField } from '../validation/validateField';
import type { FieldDraft } from '../validation/validateField';

// The client half of check-code field events. FieldBefore and FieldAfter follow legacy GuiMediator OpenField and
// CloseField timing. FieldClick follows legacy ClickField timing except for legal-values controls: a mouse click on
// the <select> itself raises FieldClick, while legacy raised it after a validated selection change. A changed
// selection reaches check code through FieldAfter on blur (C-32).
// Each event goes to the API, and its effects are copied into the editor. The client holds no check-code logic:
// the API's interpreter decides every effect, and field names come from the form definition or the response.

/** The event a request names. */
export type FieldEventName = FieldEventRequest['event'];

/**
 * What one response changes in the editor: exactly the record session's `patchFields` payload. `values` holds the
 * drafts of the cleared and assigned fields and `fieldStates` the check-code enabled overrides, both keyed by stored
 * field name. `markDirty` is set, so the next save sends each patched writable value (a cleared writable field is
 * stored as NULL). A value patched into a read-only field is only shown; the client omits read-only fields from
 * save requests (C-17).
 */
export type FieldEventPatch = FieldPatch;

/** One DIALOG of a response, in execution order. */
export type FieldEventDialog = FieldEventResponse['dialogs'][number];

/** A non-blocking message: a check-code runtime error, or a field-event call that failed. */
export type FieldEventNotice = { readonly id: number; readonly message: string };

type NoticeKind = 'diagnostic' | 'failure';
type StoredNotice = { readonly kind: NoticeKind; readonly notice: FieldEventNotice };
type NoticeState = {
  readonly entries: readonly StoredNotice[];
  readonly acknowledgedFailures: ReadonlySet<string>;
};

/** A response reduced to what the editor applies. */
export type AppliedFieldEvent = {
  readonly patch: FieldEventPatch;
  readonly dialogs: readonly FieldEventDialog[];
  readonly notices: readonly string[];
};

export type UseFieldEventsOptions = {
  definition: FormDefinition;
  /**
   * Per-workspace epoch (`RecordSessionState.loadSeq`). It starts at 0 on mount and increments on every record
   * load and on New; `recordSaved` leaves it unchanged. A form change remounts the workspace and resets the epoch
   * to 0. Each form gets a fresh queue object when active, so equal epochs across forms never share a queue.
   */
  sessionId: number;
  /** The current drafts, keyed by stored field name. */
  drafts: Readonly<Record<string, FieldDraft>>;
  /** False for a deleted record, while a record loads, and when neither a record nor New is shown. */
  active: boolean;
  /** Applies a response's effects to the record session. */
  patchFields: (patch: FieldEventPatch) => void;
};

type FocusHandler = NonNullable<FieldHandlers['onFieldFocus']>;
type BlurHandler = NonNullable<FieldHandlers['onFieldBlur']>;
type ClickHandler = NonNullable<FieldHandlers['onFieldClick']>;

/** What the editor passes to PageFields and renders: the three handlers, the queue state, dialogs and notices. */
export type FieldEvents = {
  onFieldFocus: FocusHandler;
  onFieldBlur: BlurHandler;
  onFieldClick: ClickHandler;
  /** True while the session's queue holds a request; the editor shows it as `data-field-events="busy"`. */
  busy: boolean;
  /** The DIALOG messages still to show, oldest first; the editor shows the first one. */
  dialogs: readonly FieldEventDialog[];
  /** Removes the first dialog. */
  dismissDialog: () => void;
  notices: readonly FieldEventNotice[];
  dismissNotice: (id: number) => void;
  /** Resolves when the originating session's queue is empty or the session ends. It never rejects. */
  drain: () => Promise<void>;
};

type FieldType = FieldDef['fieldType'];

// The data types: a field of one of these has a column, so it holds a value check code can read. Label, group and
// unsupported fields (relate fields and command buttons among them) raise no event.
const EVENT_FIELD_TYPES: ReadonlySet<FieldType> = new Set<FieldType>([
  'text',
  'multiline',
  'number',
  'date',
  'checkbox',
  'option',
  'legalValues',
]);

// Which control clicks raise FieldClick. Checkbox and radio clicks fire after the control toggles, as in legacy.
// A legal-values control reports a click only after a primary mouse press on the <select> and a release, with
// no selection change between release and click. The click must target the <select> itself; clicks that bubble
// from an <option> are ignored. A keyboard commit or change alone reaches check code through FieldAfter on blur.
type ClickRule = 'anyClick' | 'ownClick';
const CLICK_RULES: Readonly<Partial<Record<FieldType, ClickRule>>> = {
  checkbox: 'anyClick',
  option: 'anyClick',
  legalValues: 'ownClick',
};

const NO_DIALOGS: readonly FieldEventDialog[] = [];
const NO_NOTICES: NoticeState = { entries: [], acknowledgedFailures: new Set<string>() };

/**
 * Whether a field raises field events: a data field that is not read-only. A read-only control is disabled, as in
 * legacy, so it is never entered, left or clicked.
 */
export function isEventField(field: FieldDef): boolean {
  return EVENT_FIELD_TYPES.has(field.fieldType) && !field.validation.readOnly;
}

function draftIn(drafts: Readonly<Record<string, FieldDraft>>, name: string): FieldDraft {
  return Object.hasOwn(drafts, name) ? drafts[name] : null;
}

function pageNameOf(definition: FormDefinition, field: FieldDef): string {
  return definition.pages.find((page) => page.pageId === field.pageId)?.name ?? '';
}

// FieldAfter fires only when the blurred field passes client validation, including its required check.
function passesFieldChecks(definition: FormDefinition, field: FieldDef, draft: FieldDraft): boolean {
  return validateField(field, pageNameOf(definition, field), draft).ok;
}

/**
 * The request for one event. `values` holds every data field of the definition, read-only ones included, keyed by
 * stored name: the complete current record. Drafts are coerced to JSON scalars, not checked against the current
 * option lists or other validation rules.
 */
export function buildFieldEventRequest(
  definition: FormDefinition,
  event: FieldEventName,
  field: FieldDef,
  drafts: Readonly<Record<string, FieldDraft>>,
): FieldEventRequest {
  const values = Object.fromEntries(
    dataFieldsOf(definition).map(({ field: dataField }): [string, Scalar] => [
      dataField.name,
      coerceFieldDraft(dataField, draftIn(drafts, dataField.name)),
    ]),
  );

  return { event, fieldName: field.name, values };
}

function overridesOf(
  fields: ReadonlyMap<string, FieldDef>,
  names: readonly string[],
  state: FieldState,
): [string, FieldState][] {
  // A read-only field stays disabled whatever check code says, so it gets no override.
  return names.flatMap((name): [string, FieldState][] => {
    const field = fields.get(name);
    return field === undefined || field.validation.readOnly ? [] : [[name, state]];
  });
}

function draftsOf(fields: ReadonlyMap<string, FieldDef>, entries: readonly [string, Scalar][]): [string, Scalar][] {
  return entries.flatMap(([name, value]): [string, Scalar][] => {
    const field = fields.get(name);
    return field === undefined ? [] : [[name, draftFromScalar(field, value)]];
  });
}

/**
 * Reduces a response to the editor's changes, in the order they apply: the enabled and disabled overrides, the cleared
 * fields (a null draft), the assigned values, the dialogs in execution order, and one notice per `error` diagnostic.
 * Names are matched exactly, as the response carries stored casing, and a name that is no data field of the definition
 * is ignored. A value assigned to a read-only field is shown but not sent: the client omits read-only fields from
 * save requests (C-17). Info and warning diagnostics reach users through the form definition's unsupportedCheckCode
 * instead. The server already keeps each field in at most one of enabled and disabled, and of cleared and assigned.
 */
export function applyFieldEventResponse(definition: FormDefinition, response: FieldEventResponse): AppliedFieldEvent {
  const fields = new Map(dataFieldsOf(definition).map(({ field }): [string, FieldDef] => [field.name, field]));

  // Object.fromEntries defines each name as an own member, so a field name such as __proto__ stays a field name.
  const fieldStates = Object.fromEntries([
    ...overridesOf(fields, response.enabled, 'enabled'),
    ...overridesOf(fields, response.disabled, 'disabled'),
  ]);
  const values = Object.fromEntries([
    ...draftsOf(fields, response.cleared.map((name): [string, Scalar] => [name, null])),
    ...draftsOf(fields, Object.entries(response.assigned)),
  ]);

  return {
    patch: { fieldStates, values, markDirty: true },
    dialogs: response.dialogs.map(({ message, title }) => ({ message, title })),
    notices: response.diagnostics.filter((diagnostic) => diagnostic.severity === 'error').map(diagnosticNotice),
  };
}

/** The notice of a check-code runtime error, naming its source line when one applies. */
export function diagnosticNotice(d: Diagnostic): string {
  return d.line === null ? `Check code error: ${d.message}` : `Check code error (line ${d.line}): ${d.message}`;
}

/** The notice of a field-event call that failed; values and field states stay as they were. */
export function fieldEventFailureNotice(error: unknown): string {
  return error instanceof ApiError && error.detail.trim() !== ''
    ? `Check code could not run: ${error.detail}`
    : 'Check code could not run.';
}

function hasChanges(patch: FieldEventPatch): boolean {
  return Object.keys(patch.values ?? {}).length > 0 || Object.keys(patch.fieldStates ?? {}).length > 0;
}

// Leave time for the API's default 30-second database command timeout to return its own error.
const FIELD_EVENT_TIMEOUT_MS = 35_000;
const FIELD_EVENT_TIMEOUT = new Error('Check code did not respond in time.');
const MAX_FIELD_EVENT_FAILURE_NOTICES = 5;

async function runFieldEventWithDeadline(
  viewId: number,
  request: FieldEventRequest,
  controller: AbortController,
): Promise<FieldEventResponse> {
  const { signal } = controller;
  const timer = setTimeout(() => controller.abort(FIELD_EVENT_TIMEOUT), FIELD_EVENT_TIMEOUT_MS);
  try {
    // Settle on abort even if the transport never settles (including while reading the response body).
    return await new Promise<FieldEventResponse>((resolve, reject) => {
      signal.addEventListener('abort', () => reject(signal.reason), { once: true });
      void api.runFieldEvent(viewId, request, { signal }).then(resolve, reject);
    });
  } finally {
    clearTimeout(timer);
  }
}

// Object identity distinguishes queues, including when the same loadSeq becomes active again.
type Session = { tail: Promise<void>; pending: number; inFlight: AbortController | null };

function createSession(): Session {
  return { tail: Promise.resolve(), pending: 0, inFlight: null };
}

/**
 * Raises the editor's field events and applies their responses.
 *
 * FieldBefore fires when a field gains focus. FieldAfter fires when it loses focus holding a value that passes client
 * validation (`validateField`): the required, type, length, range, pattern and option checks. Building the request is
 * separate: the client coerces the field drafts to JSON scalars without running `validateField` on the payload.
 * FieldClick fires per the click rules above, carrying the control's post-click value. Nothing fires while `active`
 * is false, so a deleted record and a record being loaded raise no events.
 *
 * Every qualifying event joins the session's queue in trigger order. One request is in flight at a time, with a
 * 35-second deadline measured from send time. Each request uses the drafts left by earlier responses; effects,
 * dialogs and diagnostics are applied in order. Save waits for the queue to drain.
 *
 * Failure adds a notice without changing drafts or field states. Identical messages coalesce, and only the five newest
 * failure notices are kept. Dismissing a failure hides that message until the next successful response, which clears
 * all failure notices and acknowledgements. Diagnostic notices stay until dismissed or the session ends.
 *
 * A new `sessionId`, form change, inactivity or unmount ends the queue: the in-flight request is aborted silently,
 * jobs still waiting are never sent, and late effects and failures are ignored. Dialogs, notices and acknowledgements
 * do not carry over.
 */
export function useFieldEvents(options: UseFieldEventsOptions): FieldEvents {
  const { active, sessionId } = options;
  const { viewId } = options.definition;

  // Read by jobs when they run, not when they are queued. Assigning them on every render is idempotent.
  const definitionRef = useRef(options.definition);
  const draftsRef = useRef(options.drafts);
  const activeRef = useRef(options.active);
  const patchFieldsRef = useRef(options.patchFields);
  definitionRef.current = options.definition;
  draftsRef.current = options.drafts;
  activeRef.current = options.active;
  patchFieldsRef.current = options.patchFields;

  const sessionRef = useRef<Session | null>(null);
  const noticeSeqRef = useRef(0);
  const [pending, setPending] = useState(0);
  const [dialogs, setDialogs] = useState(NO_DIALOGS);
  // Update notices and acknowledgements together so a queued failure sees dismissals in order.
  const [noticeState, setNoticeState] = useState(NO_NOTICES);
  const { entries: storedNotices } = noticeState;
  const notices = useMemo(() => storedNotices.map(({ notice }) => notice), [storedNotices]);

  useLayoutEffect(() => {
    const session = active ? createSession() : null;
    sessionRef.current = session;
    setPending(0);
    setDialogs((current) => (current.length === 0 ? current : NO_DIALOGS));
    setNoticeState(NO_NOTICES);

    return () => {
      sessionRef.current = null;
      session?.inFlight?.abort();
    };
  }, [active, sessionId, viewId]);

  const addNotices = useCallback((kind: NoticeKind, messages: readonly string[]): void => {
    if (messages.length === 0) {
      return;
    }

    // The ids are taken here, outside the state updater, which React may call twice.
    const added = messages.map((message): StoredNotice => {
      noticeSeqRef.current += 1;
      return { kind, notice: { id: noticeSeqRef.current, message } };
    });
    setNoticeState((current) => {
      const shown = new Set(current.entries.map(({ notice }) => notice.message));
      const fresh = added.filter(({ notice }) => {
        if (shown.has(notice.message) || (kind === 'failure' && current.acknowledgedFailures.has(notice.message))) {
          return false;
        }
        shown.add(notice.message);
        return true;
      });
      if (fresh.length === 0) {
        return current;
      }

      const combined = [...current.entries, ...fresh];
      if (kind === 'diagnostic') {
        return { ...current, entries: combined };
      }

      const failures = combined.filter((entry) => entry.kind === 'failure').length;
      let toEvict = failures - MAX_FIELD_EVENT_FAILURE_NOTICES;
      const entries = toEvict <= 0
        ? combined
        : combined.filter((entry) => {
            if (entry.kind === 'diagnostic' || toEvict === 0) {
              return true;
            }
            toEvict -= 1;
            return false;
          });
      return { ...current, entries };
    });
  }, []);

  const enqueue = useCallback(
    (event: FieldEventName, field: FieldDef, clickDraft?: FieldDraft): void => {
      const session = sessionRef.current;
      if (session === null || !activeRef.current || !isEventField(field)) {
        return;
      }

      const isCurrent = (): boolean => session === sessionRef.current && activeRef.current;

      // Set inside the DOM event handler, so the editor shows busy before the request starts and can never show idle
      // while one is queued.
      session.pending += 1;
      setPending(session.pending);

      const job = async (): Promise<void> => {
        // A record that became read-only or began loading while the job waited raises no event either.
        if (!isCurrent()) {
          return;
        }

        const definition = definitionRef.current;
        const drafts =
          clickDraft === undefined ? draftsRef.current : { ...draftsRef.current, [field.name]: clickDraft };
        const request = buildFieldEventRequest(definition, event, field, drafts);
        const controller = new AbortController();
        session.inFlight = controller;
        const response = await runFieldEventWithDeadline(definition.viewId, request, controller).finally(() => {
          session.inFlight = null;
        });
        if (!isCurrent()) {
          return;
        }

        const applied = applyFieldEventResponse(definition, response);
        if (hasChanges(applied.patch)) {
          // The next queued job may run before React renders the patched drafts, so it reads them from here.
          draftsRef.current = { ...draftsRef.current, ...applied.patch.values };
          patchFieldsRef.current(applied.patch);
        }

        if (applied.dialogs.length > 0) {
          setDialogs((current) => [...current, ...applied.dialogs]);
        }

        setNoticeState((current) => {
          const hasFailures = current.entries.some(({ kind }) => kind === 'failure');
          if (!hasFailures && current.acknowledgedFailures.size === 0) {
            return current;
          }
          return {
            ...NO_NOTICES,
            entries: hasFailures ? current.entries.filter(({ kind }) => kind === 'diagnostic') : current.entries,
          };
        });
        addNotices('diagnostic', applied.notices);
      };

      session.tail = session.tail
        .then(job)
        .catch((error: unknown) => {
          if (isCurrent()) {
            const message = error === FIELD_EVENT_TIMEOUT ? FIELD_EVENT_TIMEOUT.message : fieldEventFailureNotice(error);
            addNotices('failure', [message]);
          }
        })
        .finally(() => {
          session.pending -= 1;
          if (isCurrent()) {
            setPending(session.pending);
          }
        })
        // The drain must settle even if a queue job fails unexpectedly.
        .catch(() => undefined);
    },
    [addNotices],
  );

  const onFieldFocus = useCallback<FocusHandler>(
    (field) => {
      enqueue('FieldBefore', field);
    },
    [enqueue],
  );

  const onFieldBlur = useCallback<BlurHandler>(
    (field) => {
      if (!activeRef.current || !isEventField(field)) {
        return;
      }

      if (passesFieldChecks(definitionRef.current, field, draftIn(draftsRef.current, field.name))) {
        enqueue('FieldAfter', field);
      }
    },
    [enqueue],
  );

  const onFieldClick = useCallback<ClickHandler>(
    (field, draft, fromControlItself) => {
      const rule = CLICK_RULES[field.fieldType];
      if (rule === 'anyClick' || (rule === 'ownClick' && fromControlItself)) {
        enqueue('FieldClick', field, draft);
      }
    },
    [enqueue],
  );

  const dismissDialog = useCallback((): void => {
    setDialogs((current) => (current.length === 0 ? current : current.slice(1)));
  }, []);

  const dismissNotice = useCallback((id: number): void => {
    setNoticeState((current) => {
      const dismissed = current.entries.find(({ notice }) => notice.id === id);
      if (dismissed === undefined) {
        return current;
      }
      return {
        entries: current.entries.filter(({ notice }) => notice.id !== id),
        acknowledgedFailures:
          dismissed.kind === 'failure'
            ? new Set([...current.acknowledgedFailures, dismissed.notice.message])
            : current.acknowledgedFailures,
      };
    });
  }, []);

  const drain = useCallback(async (): Promise<void> => {
    const session = sessionRef.current;
    while (session !== null && session === sessionRef.current) {
      const tail = session.tail;
      await tail;
      if (tail === session.tail) {
        return;
      }
    }
  }, []);

  return {
    onFieldFocus,
    onFieldBlur,
    onFieldClick,
    busy: pending > 0,
    dialogs,
    dismissDialog,
    notices,
    dismissNotice,
    drain,
  };
}
