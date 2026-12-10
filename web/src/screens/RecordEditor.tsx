import { useId, useLayoutEffect, useRef, useState } from 'react';
import type { MouseEvent, ReactNode, RefObject } from 'react';
import type { FieldDef, FormDefinition, PageDef } from '../api/contract';
import { useFieldEvents } from '../checkcode/fieldEvents';
import { ActionBar } from '../components/ActionBar';
import { MessageDialog } from '../components/MessageDialog';
import { Notice } from '../components/Notice';
import { PageTabs, pageTabId } from '../components/PageTabs';
import { fieldPrompt } from '../fields/fieldRegistry';
import { PageFields, groupFields } from '../fields/GroupSection';
import type { FieldHandlers } from '../fields/GroupSection';
import { canCreate, canDelete, canSave, isFieldEnabled, isRecordReadOnly } from '../state/recordSession';
import type { RecordSessionState } from '../state/recordSession';
import type { RecordSessionActions } from '../state/useRecordSession';

// The record editor: one page of the open record at a time, behind one pill tab per page, with the Save, New and
// Delete bar. It holds no record logic of its own: navigation, validation and saving run through the session's
// actions, field events through useFieldEvents, and every field is drawn by PageFields from the definition.

export type RecordEditorProps = {
  definition: FormDefinition;
  state: RecordSessionState;
  actions: RecordSessionActions;
  fieldEvents: EditorFieldEvents;
  /** Workspace notices shared with the grid view, in display order. */
  notices?: ReactNode;
  /** Starts the workspace's Save command and supplies the activating control for focus return. */
  onSave: (opener: HTMLButtonElement | undefined) => void;
  /** Asks to soft-delete the shown record; the workspace confirms before calling `actions.remove`. */
  onRequestDelete: () => void;
};

/* -------------------------------------------------------------- Check-code field events (P1) */
// This block defines the P1 wiring. The workspace hosts the hook and renders its dialog so the queue survives
// Records toggles; the editor forwards focus, blur and click. The workspace shares notices between both views.
// The API decides every effect. The blur handler of a writable record also calls actions.checkField for inline validation.
// For P0, replace this block with a plain save adapter of the same shape and remove the check-code imports:
// onFieldBlur calls actions.checkField alone, there are no notices or dialog, `data-field-events` is always "idle",
// and both commands record an attempt before calling the session directly.

export type EditorFieldEvents = {
  /** Empty for a deleted record, which raises no field event. */
  handlers: Pick<FieldHandlers, 'onFieldFocus' | 'onFieldBlur' | 'onFieldClick'>;
  busy: boolean;
  /** The first DIALOG still to show, even when the editor is hidden. */
  dialog: JSX.Element | null;
  notices: JSX.Element[];
  save: () => Promise<void>;
  saveAsNew: () => Promise<void>;
  savePending: boolean;
  /** The latest accepted save command in this record session, retained while pending or while field errors remain. */
  saveAttempt: { loadSeq: number; attempt: number } | null;
};

export function useEditorFieldEvents(
  definition: FormDefinition,
  state: RecordSessionState,
  actions: RecordSessionActions,
  returnFocusRef?: RefObject<HTMLElement>,
): EditorFieldEvents {
  const deleted = isRecordReadOnly(state);
  // A record being loaded or deleted, or never shown, raises no event either.
  const active = !deleted && isDraftSessionReady(state);
  const { loadSeq, fieldErrors } = state;
  const events = useFieldEvents({
    definition,
    sessionId: loadSeq,
    drafts: state.drafts,
    active,
    patchFields: actions.patchFields,
  });

  const pendingSave = useRef<{ readonly loadSeq: number } | null>(null);
  const [savePending, setSavePending] = useState(false);
  const [saveAttempt, setSaveAttempt] = useState<EditorFieldEvents['saveAttempt']>(null);
  const hasFieldErrors = Object.keys(fieldErrors).length > 0;
  useLayoutEffect(() => {
    setSavePending(false);
    return () => {
      // Cancel the intent whenever the field-event queue ends, including on unmount.
      pendingSave.current = null;
    };
  }, [active, definition.viewId, loadSeq]);

  useLayoutEffect(() => {
    // An empty map during the drain or write does not settle the verdict of this attempt.
    if (saveAttempt !== null && (saveAttempt.loadSeq !== loadSeq || (!savePending && !hasFieldErrors))) {
      setSaveAttempt(null);
    }
  }, [saveAttempt, loadSeq, savePending, hasFieldErrors]);

  async function runSave(command: 'save' | 'saveAsNew'): Promise<void> {
    if (!active || pendingSave.current !== null || (command === 'save' && !canSave(state))) {
      return;
    }
    const intent = { loadSeq };
    pendingSave.current = intent;
    setSaveAttempt((last) => ({ loadSeq, attempt: last?.loadSeq === loadSeq ? last.attempt + 1 : 1 }));
    setSavePending(true);
    try {
      await events.drain();
      if (pendingSave.current === intent) {
        // The controller checks its current store and snapshots only after the drained effects are applied.
        if (command === 'save') {
          await actions.save(intent.loadSeq);
        } else {
          await actions.saveAsNew();
        }
      }
    } finally {
      if (pendingSave.current === intent) {
        pendingSave.current = null;
        setSavePending(false);
      }
    }
  }

  const current = events.dialogs[0];
  const dialogOpen = current !== undefined;

  // A DIALOG is modal: opening it moves focus from the active control to its OK button, and closing it restores
  // focus to that control, or to the heading when it is no longer usable, in a microtask after the dialog unmounts.
  // Legacy showed a MessageBox, which raised no Leave or Enter on the form's controls, so these focus moves neither
  // validate the field nor raise a field event. Without this, a Before block that shows a DIALOG would show it
  // again on every close. The open phase is covered by `dialogOpen`, which the handlers already see; the focus
  // return by a flag held for one macrotask.
  const dialogWasOpenRef = useRef(false);
  const focusReturnRef = useRef(false);
  useLayoutEffect(() => {
    const closed = dialogWasOpenRef.current && !dialogOpen;
    dialogWasOpenRef.current = dialogOpen;
    if (!closed) {
      return undefined;
    }

    focusReturnRef.current = true;
    const timer = window.setTimeout(() => {
      focusReturnRef.current = false;
    }, 0);
    return () => {
      window.clearTimeout(timer);
      focusReturnRef.current = false;
    };
  }, [dialogOpen]);

  const movedByDialog = (): boolean => dialogOpen || focusReturnRef.current;
  const handlers: EditorFieldEvents['handlers'] = deleted
    ? {}
    : {
        onFieldFocus: (field: FieldDef) => {
          if (!movedByDialog()) {
            events.onFieldFocus(field);
          }
        },
        onFieldBlur: (field: FieldDef) => {
          if (!movedByDialog()) {
            actions.checkField(field.name);
            events.onFieldBlur(field);
          }
        },
        onFieldClick: events.onFieldClick,
      };

  return {
    handlers,
    busy: events.busy,
    // One dialog at a time, in execution order: closing it shows the next.
    dialog:
      current === undefined ? null : (
        <MessageDialog
          message={current.message}
          title={current.title}
          onClose={events.dismissDialog}
          returnFocusRef={returnFocusRef}
        />
      ),
    // A failed call or a check-code runtime error; neither blocks Save or changes what is on screen.
    notices: events.notices.map((notice) => (
      <Notice
        key={notice.id}
        message={notice.message}
        tone="error"
        onDismiss={() => events.dismissNotice(notice.id)}
        returnFocusRef={returnFocusRef}
      />
    )),
    save: () => runSave('save'),
    saveAsNew: () => runSave('saveAsNew'),
    savePending,
    saveAttempt,
  };
}

/* ------------------------------------------------------------------------------------ Editor */

// Loading and deleting can replace the drafts. Saving uses a snapshot so later edits can stay.
function isDraftSessionReady(state: RecordSessionState): boolean {
  return (state.record !== null || state.position === 'new') && state.busy !== 'loading' && state.busy !== 'deleting';
}

// Summarize a rejected Save in the same order as the controls, including fields on the visible page.
function saveErrorFeedback(
  pages: readonly PageDef[],
  selectedPageId: number | undefined,
  errors: RecordSessionState['fieldErrors'],
): { summary: string | null; pageErrors: Pick<PageDef, 'pageId' | 'name'>[] } {
  const pageErrors: Pick<PageDef, 'pageId' | 'name'>[] = [];
  if (Object.keys(errors).length === 0) {
    return { summary: null, pageErrors };
  }

  const parts: string[] = [];
  let fieldCount = 0;
  for (const { pageId, name, fields } of pages) {
    const descriptions = groupFields(fields)
      .flatMap((item) => item.kind === 'field' ? [item.field] : item.members)
      .flatMap((field) => {
        const messages = Object.hasOwn(errors, field.name) ? errors[field.name] : [];
        return messages.length === 0 ? [] : [`${fieldPrompt(field)} (${messages.join(' ')})`];
      });
    if (descriptions.length === 0) {
      continue;
    }

    fieldCount += descriptions.length;
    const description = descriptions.join(', ');
    if (pageId === selectedPageId) {
      parts.push(description);
    } else {
      parts.push(`${name}: ${description}`);
      pageErrors.push({ pageId, name });
    }
  }

  const summary = fieldCount === 0 ? null : `Fix ${fieldCount} ${fieldCount === 1 ? 'field' : 'fields'}: ${parts.join('; ')}`;
  return { summary, pageErrors };
}

/**
 * The open record, a page at a time.
 *
 * As legacy Canvas.EnableDisableCurrentRecord does, a deleted record (recStatus 0, or a save rejected with 409
 * record_deleted) disables every field, and otherwise read-only fields are disabled and the rest follow the
 * check-code overrides. A deleted record also shows the "Deleted" badge, as legacy DisplayRecordStatus showed it on
 * the status bar, and its Save and Delete are disabled. The selected page survives record navigation;
 * revealing a page from the error summary focuses its tab, not a field that would raise FieldBefore.
 */
export function RecordEditor({
  definition, state, actions, fieldEvents, notices, onSave, onRequestDelete,
}: RecordEditorProps): JSX.Element {
  const panelId = useId();
  const editorRef = useRef<HTMLDivElement>(null);
  const focusRevealedTab = useRef(false);
  const pages = definition.pages;
  const [selectedPageId, setSelectedPageId] = useState<number | null>(() => pages[0]?.pageId ?? null);
  // Pages arrive in position order; a selection that names no page of the definition falls back to the first.
  const selectedPage = pages.find((page) => page.pageId === selectedPageId) ?? pages[0];
  const { loadSeq, fieldErrors } = state;
  const { savePending, saveAttempt } = fieldEvents;
  const currentAttempt = saveAttempt?.loadSeq === loadSeq && !savePending ? saveAttempt.attempt : undefined;
  const { summary, pageErrors } = currentAttempt === undefined
    ? { summary: null, pageErrors: [] }
    : saveErrorFeedback(pages, selectedPage?.pageId, fieldErrors);

  const handleSave = (event: MouseEvent<HTMLButtonElement>): void => {
    onSave(event.currentTarget);
  };

  useLayoutEffect(() => {
    if (focusRevealedTab.current) {
      focusRevealedTab.current = false;
      // The reveal button disappears from the summary now that its page is visible.
      editorRef.current?.querySelector<HTMLButtonElement>('[role="tab"][aria-selected="true"]')?.focus();
    }
  }, [selectedPageId]);

  const panelRef = useRef<HTMLDivElement>(null);
  const [hasFocusableControl, setHasFocusableControl] = useState(false);

  // Read the rendered controls after every commit: a record or field-state change can disable them on the same page.
  useLayoutEffect(() => {
    const panel = panelRef.current;
    const focusable =
      'input:not(:disabled), select:not(:disabled), textarea:not(:disabled), button:not(:disabled), [tabindex]:not([tabindex="-1"])';
    const hasControl = panel !== null && panel.querySelector(focusable) !== null;
    if (hasControl !== hasFocusableControl) {
      setHasFocusableControl(hasControl);
    }
  });

  const deleted = isRecordReadOnly(state);
  const loading = state.busy === 'loading';
  const draftSessionReady = isDraftSessionReady(state);
  const { formError } = state;
  const message = formError && summary ? `${formError} ${summary}` : formError || summary;

  return (
    <div
      ref={editorRef}
      data-testid="record-editor"
      data-field-events={fieldEvents.busy ? 'busy' : 'idle'}
      data-deleted={deleted ? 'true' : 'false'}
    >
      {deleted ? <span className="badge badge--deleted">Deleted</span> : null}
      <div className="record-load-row">
        {selectedPage === undefined ? (
          <p>This form has no pages.</p>
        ) : (
          <PageTabs
            pages={pages}
            selectedPageId={selectedPage.pageId}
            onSelect={setSelectedPageId}
            panelId={panelId}
          />
        )}
        <p role="status" className={loading ? 'record-load-status' : 'visually-hidden'}>
          {loading ? 'Loading record…' : null}
        </p>
      </div>
      {selectedPage !== undefined ? (
        <div
          className="field-card"
          id={panelId}
          ref={panelRef}
          role="tabpanel"
          aria-labelledby={pageTabId(panelId, selectedPage.pageId)}
          tabIndex={hasFocusableControl ? undefined : 0}
        >
          <PageFields
            page={selectedPage}
            drafts={state.drafts}
            errors={state.fieldErrors}
            isDisabled={(field) => !draftSessionReady || !isFieldEnabled(state, field)}
            onChange={(field, draft) => actions.edit(field.name, draft)}
            {...fieldEvents.handlers}
          />
        </div>
      ) : null}
      <ActionBar
        notices={notices}
        onSave={handleSave}
        onNew={() => actions.newRecord()}
        onDelete={onRequestDelete}
        saveDisabled={savePending || !canSave(state)}
        newDisabled={!canCreate(state)}
        deleteDisabled={!canDelete(state)}
        message={message}
        messageKey={summary === null ? undefined : currentAttempt}
        pageErrors={pageErrors}
        onShowPage={(pageId) => {
          focusRevealedTab.current = true;
          setSelectedPageId(pageId);
        }}
      />
    </div>
  );
}
