import { useCallback, useLayoutEffect, useRef, useState } from 'react';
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
import { validateField } from '../validation/validateField';
import type { FieldDraft } from '../validation/validateField';

// The client half of check-code field events. It raises FieldBefore, FieldAfter and FieldClick at the moments legacy
// GuiMediator raised OpenField, CloseField and ClickField, sends each event to the API, and copies the returned effects
// into the editor. It holds no check-code logic: the API's interpreter decides every effect, and every field name here
// comes from the form definition or the response.

/** The event a request names. */
export type FieldEventName = FieldEventRequest['event'];

/**
 * What one response changes in the editor: exactly the record session's `patchFields` payload. `values` holds the
 * drafts of the cleared and assigned fields and `fieldStates` the check-code enabled overrides, both keyed by stored
 * field name; `markDirty` is set, so the next save sends every patched value (a cleared field is stored as NULL).
 */
export type FieldEventPatch = FieldPatch;

/** One DIALOG of a response, in execution order. */
export type FieldEventDialog = FieldEventResponse['dialogs'][number];

/** A non-blocking message: a check-code runtime error, or a field-event call that failed. */
export type FieldEventNotice = { readonly id: number; readonly message: string };

/** A response reduced to what the editor applies. */
export type AppliedFieldEvent = {
  readonly patch: FieldEventPatch;
  readonly dialogs: readonly FieldEventDialog[];
  readonly notices: readonly string[];
};

export type UseFieldEventsOptions = {
  definition: FormDefinition;
  /** The editor session (`RecordSessionState.loadSeq`): it changes on every record load, New and form change. */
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
  /** Resolves once every request queued so far has settled. It never rejects, so it never blocks a save. */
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

// Which mouse clicks raise FieldClick. Legacy ClickFieldHandler raised ClickField for checkbox and option fields once
// the control had toggled; a legal-values control raises it for a click on the <select> itself, never for a click on
// one of its <option>s that bubbles up, so one mouse click dispatches once (C-32). A change of selection raises no
// FieldClick: it reaches check code through FieldAfter on blur, where legacy FieldChangeHandler raised ClickField
// after a validated drop-down change.
type ClickRule = 'anyClick' | 'ownClick';
const CLICK_RULES: Readonly<Partial<Record<FieldType, ClickRule>>> = {
  checkbox: 'anyClick',
  option: 'anyClick',
  legalValues: 'ownClick',
};

const NO_DIALOGS: readonly FieldEventDialog[] = [];
const NO_NOTICES: readonly FieldEventNotice[] = [];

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

// A copy of a field that validateField judges by its JSON type alone, so the interpreter sees what the user typed (an
// out-of-range number is still sent as a number) and the request passes the server's type-only shape check. A
// read-only field is unchecked by validateField, so the copy is not read-only. validateField's membership check
// rejects every value of a field without an option list, so a legal-values copy is judged as text, whose type check is
// the same string check, and an option copy keeps its options.
function typeOnly(field: FieldDef): FieldDef {
  return {
    ...field,
    fieldType: field.fieldType === 'legalValues' ? 'text' : field.fieldType,
    validation: { required: false, readOnly: false, maxLength: null, lower: null, upper: null, pattern: null },
    options: field.fieldType === 'option' ? field.options : null,
  };
}

// Legacy CloseFieldHandler runs After only when IsValidData accepts the control: its type, range, pattern and list
// checks. Required is not among them; legacy checks it when the record is left, so an empty field still raises After.
function passesFieldChecks(definition: FormDefinition, field: FieldDef, draft: FieldDraft): boolean {
  const optional: FieldDef = { ...field, validation: { ...field.validation, required: false } };
  return validateField(optional, pageNameOf(definition, field), draft).ok;
}

/**
 * The request for one event. `values` holds every data field of the definition, read-only ones included, keyed by
 * stored name: the complete current record. Each draft is sent as its JSON scalar; an empty draft, or one whose type
 * does not fit its field, is sent as null.
 */
export function buildFieldEventRequest(
  definition: FormDefinition,
  event: FieldEventName,
  field: FieldDef,
  drafts: Readonly<Record<string, FieldDraft>>,
): FieldEventRequest {
  const values = Object.fromEntries(
    dataFieldsOf(definition).map(({ field: dataField, pageName }): [string, Scalar] => {
      const check = validateField(typeOnly(dataField), pageName, draftIn(drafts, dataField.name));
      return [dataField.name, check.ok ? check.value : null];
    }),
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
 * is ignored. A value assigned to a read-only field is shown, and the server drops it on save (C-17). Info and warning
 * diagnostics reach users through the form definition's unsupportedCheckCode instead. The server already keeps each
 * field in at most one of enabled and disabled, and of cleared and assigned.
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

// One editor session's queue. Its object identity is the session: a job whose session object is no longer the
// current one is never sent, and a response that arrives for it is discarded.
type Session = { readonly id: number; tail: Promise<void>; pending: number };

// The session of no editor: before the first commit and after the editor unmounts. loadSeq is never negative.
const DETACHED_SESSION_ID = -1;

function createSession(id: number): Session {
  return { id, tail: Promise.resolve(), pending: 0 };
}

/**
 * Raises the editor's field events and applies their responses.
 *
 * FieldBefore fires when a field gains focus. FieldAfter fires when it loses focus holding a value that passes the
 * field's type, length, range, pattern and option checks. FieldClick fires per the click rules above, carrying the
 * control's post-click value. Nothing fires while `active` is false, so a deleted record and a record being loaded
 * raise no events.
 *
 * One request is in flight at a time per session. Each request is built when it is sent, from the drafts left by every
 * earlier response, and each response's effects go to `patchFields`, its dialogs to `dialogs` and its error
 * diagnostics to `notices`. A failed call adds a notice and changes nothing else. A new `sessionId` ends the session:
 * its queued requests are never sent, its late responses are discarded, and its dialogs and notices are cleared.
 */
export function useFieldEvents(options: UseFieldEventsOptions): FieldEvents {
  const { sessionId } = options;

  // Read by jobs when they run, not when they are queued. Assigning them on every render is idempotent.
  const definitionRef = useRef(options.definition);
  const draftsRef = useRef(options.drafts);
  const activeRef = useRef(options.active);
  const patchFieldsRef = useRef(options.patchFields);
  definitionRef.current = options.definition;
  draftsRef.current = options.drafts;
  activeRef.current = options.active;
  patchFieldsRef.current = options.patchFields;

  const sessionRef = useRef(createSession(DETACHED_SESSION_ID));
  const noticeSeqRef = useRef(0);
  const [pending, setPending] = useState(0);
  const [dialogs, setDialogs] = useState(NO_DIALOGS);
  const [notices, setNotices] = useState(NO_NOTICES);

  useLayoutEffect(() => {
    sessionRef.current = createSession(sessionId);
    setPending(0);
    setDialogs((current) => (current.length === 0 ? current : NO_DIALOGS));
    setNotices((current) => (current.length === 0 ? current : NO_NOTICES));

    return () => {
      sessionRef.current = createSession(DETACHED_SESSION_ID);
    };
  }, [sessionId]);

  const addNotices = useCallback((messages: readonly string[]): void => {
    if (messages.length === 0) {
      return;
    }

    // The ids are taken here, outside the state updater, which React may call twice.
    const added = messages.map((message): FieldEventNotice => {
      noticeSeqRef.current += 1;
      return { id: noticeSeqRef.current, message };
    });
    setNotices((current) => [...current, ...added]);
  }, []);

  const enqueue = useCallback(
    (event: FieldEventName, field: FieldDef, clickDraft?: FieldDraft): void => {
      if (!activeRef.current || !isEventField(field)) {
        return;
      }

      const session = sessionRef.current;
      const isCurrent = (): boolean => session === sessionRef.current;

      // Set inside the DOM event handler, so the editor shows busy before the request starts and can never show idle
      // while one is queued.
      session.pending += 1;
      setPending(session.pending);

      const job = async (): Promise<void> => {
        // A record that became read-only or began loading while the job waited raises no event either.
        if (!isCurrent() || !activeRef.current) {
          return;
        }

        const definition = definitionRef.current;
        const drafts =
          clickDraft === undefined ? draftsRef.current : { ...draftsRef.current, [field.name]: clickDraft };
        const request = buildFieldEventRequest(definition, event, field, drafts);
        const response = await api.runFieldEvent(definition.viewId, request);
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

        addNotices(applied.notices);
      };

      session.tail = session.tail
        .then(job)
        .catch((error: unknown) => {
          if (isCurrent()) {
            addNotices([fieldEventFailureNotice(error)]);
          }
        })
        .finally(() => {
          session.pending -= 1;
          if (isCurrent()) {
            setPending(session.pending);
          }
        })
        // The tail is what drain() hands out, so it must never reject.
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
    setNotices((current) =>
      current.some((notice) => notice.id === id) ? current.filter((notice) => notice.id !== id) : current,
    );
  }, []);

  const drain = useCallback((): Promise<void> => sessionRef.current.tail, []);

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
