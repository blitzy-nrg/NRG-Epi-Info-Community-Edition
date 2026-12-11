import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { MouseEvent, RefObject } from 'react';
import { ApiError, api } from '../api/client';
import type { FormDefinition, FormSummary, SearchResult } from '../api/contract';
import { RecordNoticeBar } from '../components/ActionBar';
import { ConfirmDialog } from '../components/ConfirmDialog';
import { ConnectionBanner } from '../components/ConnectionBanner';
import { FindRecordDialog } from '../components/FindRecordDialog';
import { Notice } from '../components/Notice';
import { TopBar } from '../components/TopBar';
import type { TopBarMoves } from '../components/TopBar';
import {
  DELETED_NOTICE,
  MAX_UNCERTAIN_CANDIDATES,
  POSITION_CHANGED_NOTICE,
  RECORD_GONE_NOTICE,
  UNCERTAIN_SAVE_MESSAGE,
  canGoTo,
  canMove,
  hasUnsavedChanges,
  permissionsOf,
  positionText,
} from '../state/recordSession';
import type { PendingError, UncertainCandidate, UncertainSave } from '../state/recordSession';
import { useRecordSession } from '../state/useRecordSession';
import { RecordEditor, useEditorFieldEvents } from './RecordEditor';
import { RecordGrid } from './RecordGrid';

// The open form: the web counterpart of the legacy EnterMainForm shell (OpenView, the navigation toolbar, Find,
// New, Mark as deleted and the record-status display). It composes and renders only. Navigation, saving, locating
// an opened record and the uncertain-create rules live in the record session; the definition load is the one API
// call made here.

export type FormWorkspaceProps = {
  /** The form chosen in the forms list; its definition is read from the API. */
  form: FormSummary;
  /** The 1-based record shown first; the record session clamps it to the count and defaults it to 1. */
  initialPosition?: number;
  /** Returns to the forms list. */
  onClose: () => void;
};

/** `connection` is the retryable banner for a 503 or a request that got no response; `notice` is every other failure. */
type LoadFailure = { kind: 'connection' | 'notice'; detail: string };

/** The outcome of the definition load, tagged with the form it belongs to. */
type DefinitionResult =
  | { viewId: number; kind: 'loaded'; definition: FormDefinition }
  | { viewId: number; kind: 'failed'; failure: LoadFailure };

// A programming error's own text is never shown.
const DEFINITION_FAILED = 'The form could not be loaded.';

function describeLoadFailure(caught: unknown): LoadFailure {
  if (caught instanceof ApiError) {
    return { kind: caught.network || caught.status === 503 ? 'connection' : 'notice', detail: caught.detail };
  }

  return { kind: 'notice', detail: DEFINITION_FAILED };
}

/**
 * The workspace of one form. It reads the form definition, showing the form name, a loading line or the load error
 * and the Forms button until it arrives, and then hands it to the record session. A form change remounts it, as the
 * caller keys it by form. Its root, in every state, is the page's main landmark with the `workspace` class.
 */
export function FormWorkspace({ form, initialPosition, onClose }: FormWorkspaceProps): JSX.Element {
  const { viewId } = form;
  // Each increment runs the load effect once more; only Retry after a connection failure requests it again.
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<DefinitionResult | null>(null);
  const [retrying, setRetrying] = useState(false);
  const headingRef = useRef<HTMLHeadingElement>(null);
  useWorkspaceEntryFocus(headingRef);
  const returnFocusTo = useFocusReturn(!retrying, headingRef);

  useEffect(() => {
    // Cleanup aborts the earlier request on a StrictMode re-run, a form change, or a retry.
    const controller = new AbortController();
    const { signal } = controller;
    void api.getForm(viewId, { signal }).then(
      (definition) => {
        if (signal.aborted) {
          return;
        }
        setResult({ viewId, kind: 'loaded', definition });
        setRetrying(false);
      },
      (caught: unknown) => {
        if (signal.aborted) {
          return;
        }
        setResult({ viewId, kind: 'failed', failure: describeLoadFailure(caught) });
        setRetrying(false);
      },
    );
    return () => controller.abort();
  }, [viewId, attempt]);

  const current = result !== null && result.viewId === viewId ? result : null;
  if (current?.kind === 'loaded') {
    // The session is built from the definition once, so a different form must mount a new one.
    return (
      <WorkspaceSession
        key={viewId}
        definition={current.definition}
        headingRef={headingRef}
        initialPosition={initialPosition}
        onClose={onClose}
      />
    );
  }

  // The banner stays up while the retry is in flight, showing its own progress, so the failure is replaced only by
  // the retry's outcome.
  const retry = (): void => {
    returnFocusTo(document.activeElement);
    setRetrying(true);
    setAttempt((previous) => previous + 1);
  };

  let status: JSX.Element;
  if (current === null) {
    status = <p role="status">Loading form…</p>;
  } else if (current.failure.kind === 'connection') {
    status = <ConnectionBanner detail={current.failure.detail} onRetry={retry} busy={retrying} />;
  } else {
    status = <Notice tone="error" message={current.failure.detail} />;
  }

  return (
    <main className="workspace">
      <h1 ref={headingRef} tabIndex={-1}>{form.name}</h1>
      {status}
      <button type="button" className="button" onClick={onClose}>
        Forms
      </button>
    </main>
  );
}

type WorkspaceView = 'editor' | 'grid';

/** A record to open once the session is idle: the controller drops a command that arrives while a request runs. */
type QueuedOpen = { id: string; candidate: number | undefined; opener: Element | null; fromGrid: boolean };

/** A draft-replacing action waiting for the user to discard the unsaved draft or keep editing; `run` performs it. */
type DraftExit = { run: () => void; message: string };

/** Session notices that report where the shown record stands; every other notice is an error detail. */
const NAVIGATION_NOTICES: ReadonlySet<string> = new Set([DELETED_NOTICE, POSITION_CHANGED_NOTICE, RECORD_GONE_NOTICE]);

const DELETE_TITLE = 'Delete record';
const DELETE_MESSAGE =
  'Mark this record as deleted? Deleted records are hidden unless Show deleted records is on, and cannot be restored.';
const DISCARD_TITLE = 'Discard unsaved changes?';
const DISCARD_MESSAGE = 'Your unsaved changes to this record will be lost.';
const UNCERTAIN_DISCARD_MESSAGE =
  'The save may have completed. The values on screen will be lost if you leave this draft.';

// The previous screen or loading heading can unmount and leave focus on the page.
function useWorkspaceEntryFocus(headingRef: RefObject<HTMLHeadingElement>): void {
  useEffect(() => {
    const active = document.activeElement;
    if (active === null || active === document.body) {
      headingRef.current?.focus();
    }
  }, [headingRef]);
}

/**
 * Returns focus to the request's control, or the form heading if the control is gone or disabled. Focus the user
 * has moved elsewhere stays there; focus parked on the heading by a closing dialog can return to the control.
 */
function useFocusReturn(idle: boolean, fallback: RefObject<HTMLHeadingElement>): (control: Element | null) => void {
  const pending = useRef<HTMLElement | null | undefined>(undefined);

  useEffect(() => {
    const control = pending.current;
    if (!idle || control === undefined) {
      return;
    }

    pending.current = undefined;
    const active = document.activeElement;
    if (active !== null && active !== document.body && active !== fallback.current) {
      return;
    }

    // Don't scroll the form when returning focus to a sticky bar or where the user just acted.
    if (control?.isConnected && !control.matches(':disabled')) {
      control.focus({ preventScroll: true });
    }
    if (document.activeElement === active) {
      fallback.current?.focus({ preventScroll: true });
    }
  }, [idle, fallback]);

  return useCallback((control: Element | null) => {
    // Only restore focus to a button or the go-to input, where Enter starts a move. Do not restore focus to
    // any other element, such as a data field: focusing a field fires FieldBefore check code.
    pending.current = control instanceof HTMLElement && control.matches('button, .top-bar-go-to input')
      ? control
      : null;
  }, []);
}

type RequestFailureProps = {
  pending: PendingError;
  busy: boolean;
  onRetry: () => void;
  onDismiss: () => void;
  returnFocusRef?: RefObject<HTMLElement>;
};

/** A failed request reported in the bottom bar; only repeatable requests offer Retry here. */
function RequestFailureNotice({ pending, busy, onRetry, onDismiss, returnFocusRef }: RequestFailureProps): JSX.Element {
  const { error, retry } = pending;
  // The save-outcome panel's Check again repeats the check, so the notice adds no second Retry for it.
  const action = retry === null || retry.kind === 'checkSave' ? undefined : { label: 'Retry', onClick: onRetry, disabled: busy };
  return <Notice tone="error" message={error.detail} action={action} onDismiss={onDismiss} returnFocusRef={returnFocusRef} />;
}

function describeCandidate({ record, ordinal }: UncertainCandidate): string {
  const status = record.recStatus === 0 ? ', deleted' : '';
  return `Record ${ordinal} of all records, unique key ${record.uniqueKey}${status}`;
}

type SaveOutcomePanelProps = {
  uncertain: UncertainSave;
  busy: boolean;
  canInsert: boolean;
  onOpen: (candidate: UncertainCandidate) => void;
  onCheckAgain: () => void;
  onSaveAsNew: (event: MouseEvent<HTMLButtonElement>) => void;
};

/**
 * A create whose outcome is unknown: the draft stays on screen, the records written since the save started are
 * listed for opening, and only "Save as a new record" sends another POST.
 */
function SaveOutcomePanel({
  uncertain,
  busy,
  canInsert,
  onOpen,
  onCheckAgain,
  onSaveAsNew,
}: SaveOutcomePanelProps): JSX.Element {
  const { candidates } = uncertain;

  let found: JSX.Element;
  if (candidates === null) {
    found = <p>Check again to look for the record before saving it again.</p>;
  } else if (candidates.length === 0) {
    found = <p>No new record has been found yet.</p>;
  } else {
    found = (
      <ul>
        {candidates.slice(0, MAX_UNCERTAIN_CANDIDATES).map((candidate) => (
          <li key={candidate.record.globalRecordId}>
            {describeCandidate(candidate)}{' '}
            <button
              type="button"
              className="button"
              aria-label={`Open record ${candidate.ordinal}`}
              onClick={() => {
                onOpen(candidate);
              }}
            >
              Open
            </button>
          </li>
        ))}
      </ul>
    );
  }

  return (
    <section className="save-outcome" role="alert" aria-label="Save outcome">
      <p>{UNCERTAIN_SAVE_MESSAGE}</p>
      {found}
      <button type="button" className="button" disabled={busy} onClick={onCheckAgain}>
        Check again
      </button>
      <button type="button" className="button" disabled={busy || !canInsert} onClick={onSaveAsNew}>
        Save as a new record
      </button>
    </section>
  );
}

type WorkspaceSessionProps = {
  definition: FormDefinition;
  headingRef: RefObject<HTMLHeadingElement>;
  initialPosition: number | undefined;
  onClose: () => void;
};

/**
 * The loaded form: the top bar, the session's banners and notices, and the record editor or the records list. The
 * session state, drafts included, lives here, so it survives switching between the editor and the list, and every
 * banner and notice renders beside the editor, never instead of it.
 *
 * The controller silently drops a command that arrives while a request runs. So the moves and the go-to box are
 * disabled while one runs, as legacy EnableDisableNavigationButtons kept the toolbar in step with the record, and an
 * open chosen from the list, Find or the save-outcome panel waits for the request in flight instead of being lost.
 */
function WorkspaceSession({ definition, headingRef, initialPosition, onClose }: WorkspaceSessionProps): JSX.Element {
  const { state, actions } = useRecordSession(definition, { initialPosition });
  const fieldEvents = useEditorFieldEvents(definition, state, actions, headingRef);
  const [view, setView] = useState<WorkspaceView>('editor');
  const lastView = useRef(view);
  useLayoutEffect(() => {
    if (lastView.current !== view) {
      // The scroll offset belongs to the previous pane; keeping it can hide the new pane's start under the sticky top bar.
      lastView.current = view;
      (document.scrollingElement ?? document.documentElement).scrollTop = 0;
    }
  }, [view]);
  const [findOpen, setFindOpen] = useState(false);
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [draftExit, setDraftExit] = useState<DraftExit | null>(null);
  const [queuedOpen, setQueuedOpen] = useState<QueuedOpen | null>(null);
  const [openingFromGrid, setOpeningFromGrid] = useState(false);
  const [dismissedFailure, setDismissedFailure] = useState<PendingError | null>(null);
  const deleteOpener = useRef<HTMLElement | null>(null);

  useWorkspaceEntryFocus(headingRef);
  const idle = state.busy === null;
  // Check again and Retry can reserve the session while an accepted save is still draining field events.
  const busyForRetry = !idle || fieldEvents.savePending;
  const gridOpenPending = queuedOpen?.fromGrid === true || openingFromGrid;
  const returnFocusTo = useFocusReturn(!busyForRetry && !gridOpenPending, headingRef);

  useLayoutEffect(() => {
    if (openingFromGrid && idle) {
      // Reveal the settled record (or the failed request's editor) before paint.
      setView('editor');
      setOpeningFromGrid(false);
    }
  }, [idle, openingFromGrid]);

  useEffect(() => {
    if (queuedOpen === null || !idle) {
      return;
    }

    setQueuedOpen(null);
    setOpeningFromGrid(queuedOpen.fromGrid);
    returnFocusTo(queuedOpen.opener);
    void actions.open(queuedOpen.id, queuedOpen.candidate);
  }, [queuedOpen, idle, actions, returnFocusTo]);

  const hasUncertainSave = state.uncertainSave !== null;
  const needsDiscard = hasUnsavedChanges(state) || hasUncertainSave;

  // Protect the same drafts on browser exits as on in-app navigation.
  useEffect(() => {
    if (!needsDiscard) {
      return;
    }

    const beforeUnload = (event: BeforeUnloadEvent): void => {
      event.preventDefault();
    };
    window.addEventListener('beforeunload', beforeUnload);
    return () => window.removeEventListener('beforeunload', beforeUnload);
  }, [needsDiscard]);

  const leaveDraft = useCallback((run: (opener: Element | null) => void): void => {
    const opener = document.activeElement;
    if (!needsDiscard) {
      run(opener);
      return;
    }

    setDraftExit({
      run: () => run(opener),
      message: hasUncertainSave ? UNCERTAIN_DISCARD_MESSAGE : DISCARD_MESSAGE,
    });
  }, [hasUncertainSave, needsDiscard]);

  const editorActions = useMemo(() => ({
    ...actions,
    newRecord: () => leaveDraft(actions.newRecord),
  }), [actions, leaveDraft]);

  /** Every record move shows the editor, as legacy navigation always showed the record. */
  const move = (run: () => void): void => {
    leaveDraft((opener) => {
      returnFocusTo(opener);
      setView('editor');
      run();
    });
  };

  const goTo = (position: number): void => {
    if (canGoTo(state)) {
      move(() => {
        // The session clamps against a fresh count, not the one in the toolbar.
        actions.goTo(String(position));
      });
    }
  };

  /** Opens a record by id; `candidate` is the ordinal the session verifies when deleted records are shown. */
  const openRecord = (id: string, candidate: number | undefined, beforeOpen?: () => void): void => {
    leaveDraft((opener) => {
      beforeOpen?.();
      setView('editor');
      setQueuedOpen({ id, candidate, opener, fromGrid: false });
    });
  };

  const openFound = (found: SearchResult): void => {
    openRecord(found.globalRecordId, found.position, () => setFindOpen(false));
  };

  const runFromControl = (run: () => Promise<void>, opener = document.activeElement): void => {
    returnFocusTo(opener);
    void run();
  };

  const retry = (): void => {
    const request = state.pendingError?.retry;
    if (request?.kind === 'mount' || request?.kind === 'loadAt' || (request?.kind === 'open' && !request.keepDrafts)) {
      leaveDraft((opener) => runFromControl(actions.retry, opener));
    } else {
      runFromControl(actions.retry);
    }
  };

  const requestDelete = (): void => {
    const active = document.activeElement;
    deleteOpener.current = active instanceof HTMLElement ? active : null;
    setConfirmOpen(true);
  };

  const confirmDelete = (): void => {
    setConfirmOpen(false);
    // The dialog can park focus on the heading while Delete is disabled.
    returnFocusTo(deleteOpener.current);
    void actions.remove();
  };

  const moves: TopBarMoves = {
    first: idle && canMove(state, 'first'),
    previous: idle && canMove(state, 'previous'),
    next: idle && canMove(state, 'next'),
    last: idle && canMove(state, 'last'),
  };

  const pending = state.pendingError === dismissedFailure ? null : state.pendingError;
  const showConnectionBanner = pending !== null && pending.retry !== null && (pending.error.network || pending.error.status === 503);
  const requestNotice = pending !== null && !showConnectionBanner ? (
    <RequestFailureNotice
      pending={pending}
      busy={busyForRetry}
      onRetry={retry}
      onDismiss={() => setDismissedFailure(pending)}
      returnFocusRef={headingRef}
    />
  ) : null;
  const notice = state.notice;
  const notices = requestNotice !== null || fieldEvents.notices.length > 0 || notice !== null ? (
    <>
      {requestNotice}
      {fieldEvents.notices}
      {notice !== null ? (
        <Notice
          tone={NAVIGATION_NOTICES.has(notice) ? 'info' : 'error'}
          message={notice}
          onDismiss={actions.dismissNotice}
          returnFocusRef={headingRef}
        />
      ) : null}
    </>
  ) : null;

  return (
    <main className="workspace">
      <TopBar
        formName={definition.name}
        headingRef={headingRef}
        positionText={positionText(state)}
        count={state.count}
        canMove={moves}
        onFirst={() => {
          move(actions.first);
        }}
        onPrevious={() => {
          move(actions.previous);
        }}
        onNext={() => {
          move(actions.next);
        }}
        onLast={() => {
          move(actions.last);
        }}
        onGoTo={goTo}
        goToDisabled={!idle}
      >
        <button type="button" className="button" onClick={() => leaveDraft(onClose)}>
          Forms
        </button>
        <button
          type="button"
          className="button"
          aria-pressed={view === 'grid'}
          disabled={gridOpenPending}
          onClick={() => {
            // Toggle back to the editor with the draft intact.
            setView((current) => (current === 'grid' ? 'editor' : 'grid'));
          }}
        >
          Records
        </button>
        <button
          type="button"
          className="button"
          aria-haspopup="dialog"
          onClick={() => {
            setFindOpen(true);
          }}
        >
          Find
        </button>
      </TopBar>
      {showConnectionBanner ? (
        <ConnectionBanner detail={pending.error.detail} onRetry={retry} busy={busyForRetry} retrying={!idle} />
      ) : null}
      {state.uncertainSave !== null ? (
        <SaveOutcomePanel
          uncertain={state.uncertainSave}
          busy={busyForRetry}
          canInsert={permissionsOf(definition).canInsert}
          onOpen={(candidate) => {
            openRecord(candidate.record.globalRecordId, candidate.ordinal);
          }}
          onCheckAgain={() => {
            runFromControl(actions.checkAgain);
          }}
          onSaveAsNew={(event) => {
            runFromControl(fieldEvents.saveAsNew, event.currentTarget);
          }}
        />
      ) : null}
      {view === 'editor' ? (
        <RecordEditor
          definition={definition}
          state={state}
          actions={editorActions}
          fieldEvents={fieldEvents}
          notices={notices}
          onSave={(opener) => runFromControl(fieldEvents.save, opener)}
          onRequestDelete={requestDelete}
        />
      ) : (
        <>
          <RecordGrid
            definition={definition}
            includeDeleted={state.includeDeleted}
            onIncludeDeletedChange={actions.setIncludeDeleted}
            openingRecord={gridOpenPending}
            onOpen={(id, candidatePosition) => {
              leaveDraft((opener) => {
                setQueuedOpen({ id, candidate: candidatePosition ?? undefined, opener, fromGrid: true });
              });
            }}
          />
          {notices === null ? null : <RecordNoticeBar notices={notices} />}
        </>
      )}
      {fieldEvents.dialog}
      {findOpen ? (
        <FindRecordDialog
          definition={definition}
          includeDeleted={state.includeDeleted}
          onOpen={openFound}
          onClose={() => {
            setFindOpen(false);
          }}
        />
      ) : null}
      {confirmOpen ? (
        <ConfirmDialog
          title={DELETE_TITLE}
          message={DELETE_MESSAGE}
          confirmLabel="Delete"
          cancelLabel="Cancel"
          returnFocusRef={headingRef}
          onConfirm={confirmDelete}
          onCancel={() => {
            setConfirmOpen(false);
          }}
        />
      ) : null}
      {draftExit !== null ? (
        <ConfirmDialog
          title={DISCARD_TITLE}
          message={draftExit.message}
          confirmLabel="Discard changes"
          cancelLabel="Keep editing"
          returnFocusRef={headingRef}
          onConfirm={() => {
            setDraftExit(null);
            draftExit.run();
          }}
          onCancel={() => setDraftExit(null)}
        />
      ) : null}
    </main>
  );
}
