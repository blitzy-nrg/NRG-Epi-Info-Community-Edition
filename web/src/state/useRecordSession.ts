import { useEffect, useMemo, useReducer, useRef } from 'react';
import { api } from '../api/client';
import type { FormDefinition } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { createSessionController, initialSessionState, recordSessionReducer } from './recordSession';
import type {
  FieldPatch,
  RecordSessionAction,
  RecordSessionState,
  SessionController,
  SessionDeps,
  SessionStore,
} from './recordSession';

// The React binding of the record session. Every navigation, save, delete, locate, retry and uncertain-save rule
// lives in recordSession.ts; this hook holds the state, hands the controller a store whose getState is always
// current, starts the initial load and returns action functions whose identities never change.

export type UseRecordSessionOptions = {
  /** The 1-based record shown first; the controller clamps it to the count and defaults it to 1. */
  initialPosition?: number;
  /** The API seam, `api` by default. It must keep its identity across renders, or every render reloads. */
  deps?: SessionDeps;
};

/**
 * The editor's commands. The void ones start their request and return at once; the controller turns every failure
 * into state, so nothing they start can reject. The promise-returning ones resolve when their request has settled.
 */
export type RecordSessionActions = {
  readonly first: () => void;
  readonly previous: () => void;
  readonly next: () => void;
  readonly last: () => void;
  /** Loads the position typed into the go-to box, or shows the range message for an entry that is not an integer. */
  readonly goTo: (text: string) => void;
  readonly newRecord: () => void;
  readonly edit: (field: string, draft: FieldDraft) => void;
  readonly checkField: (name: string) => void;
  readonly save: (expectedLoadSeq?: number) => Promise<void>;
  /** Soft-deletes the shown record; the screen asks for confirmation first. */
  readonly remove: () => Promise<void>;
  /** Opens a record by id; `candidate` is the ordinal to verify when deleted records are shown. */
  readonly open: (id: string, candidate?: number | 'last') => Promise<void>;
  readonly setIncludeDeleted: (flag: boolean) => void;
  readonly retry: () => Promise<void>;
  readonly checkAgain: () => Promise<void>;
  /** The only command that sends another POST once a create's outcome is unknown. */
  readonly saveAsNew: () => Promise<void>;
  /** The field-event seam: check-code overrides and values, whose session id is `state.loadSeq`. */
  readonly patchFields: (patch: FieldPatch) => void;
  readonly dismissNotice: () => void;
};

function bindActions(controller: SessionController): RecordSessionActions {
  return {
    first: () => {
      void controller.first();
    },
    previous: () => {
      void controller.previous();
    },
    next: () => {
      void controller.next();
    },
    last: () => {
      void controller.last();
    },
    goTo: (text) => {
      void controller.goTo(text);
    },
    newRecord: () => {
      controller.newRecord();
    },
    edit: (field, draft) => {
      controller.edit(field, draft);
    },
    checkField: (name) => {
      controller.checkField(name);
    },
    save: (expectedLoadSeq) => controller.save(expectedLoadSeq),
    remove: () => controller.remove(),
    open: (id, candidate) => controller.open(id, candidate),
    setIncludeDeleted: (flag) => {
      void controller.setIncludeDeleted(flag);
    },
    retry: () => controller.retry(),
    checkAgain: () => controller.checkAgain(),
    saveAsNew: () => controller.saveAsNew(),
    patchFields: (patch) => {
      controller.patchFields(patch);
    },
    dismissNotice: () => {
      controller.dismissNotice();
    },
  };
}

/**
 * Binds the record session of one form to a component.
 *
 * `definition` must not change while the component is mounted: the session state is built from it once, so the
 * workspace is keyed by form and remounted when the form changes.
 */
export function useRecordSession(
  definition: FormDefinition,
  options?: UseRecordSessionOptions,
): { state: RecordSessionState; actions: RecordSessionActions } {
  const deps = options?.deps ?? api;
  const initialPosition = options?.initialPosition;
  const [state, reactDispatch] = useReducer(recordSessionReducer, definition, initialSessionState);

  // The store applies each action to the ref synchronously before dispatching it to React, so the next command
  // sees the updated state even before React commits. React applies the same actions in the same order with the
  // same pure reducer, so the ref and React state converge.
  const stateRef = useRef(state);

  // initialPosition is read once, by the initial load; a later value must not restart the session.
  const controller = useMemo(() => {
    const store: SessionStore = {
      getState: () => stateRef.current,
      dispatch: (action: RecordSessionAction) => {
        stateRef.current = recordSessionReducer(stateRef.current, action);
        reactDispatch(action);
      },
    };
    return createSessionController(deps, store, { initialPosition });
  }, [definition, deps]);

  // Cleanup cancels the old load; StrictMode's next setup starts a new one on the same controller.
  useEffect(() => {
    void controller.mount();
    return () => controller.dispose();
  }, [controller]);

  const actions = useMemo(() => bindActions(controller), [controller]);

  return { state, actions };
}
