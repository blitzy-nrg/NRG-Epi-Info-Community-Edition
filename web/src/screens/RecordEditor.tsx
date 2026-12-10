import { useId, useLayoutEffect, useRef, useState } from 'react';
import type { RefObject } from 'react';
import type { FieldDef, FormDefinition, PageDef } from '../api/contract';
import { useFieldEvents } from '../checkcode/fieldEvents';
import { ActionBar } from '../components/ActionBar';
import { MessageDialog } from '../components/MessageDialog';
import { Notice } from '../components/Notice';
import { PageTabs, pageTabId } from '../components/PageTabs';
import { fieldPrompt } from '../fields/fieldRegistry';
import { PageFields } from '../fields/GroupSection';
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
  /** Asks to soft-delete the shown record; the workspace confirms before calling `actions.remove`. */
  onRequestDelete: () => void;
  /** The workspace heading, used when field-event feedback leaves no focused control. */
  returnFocusRef?: RefObject<HTMLElement>;
};

/* -------------------------------------------------------------- Check-code field events (P1) */
// The editor forwards focus, blur and click to fieldEvents.ts and shows what it returns; the API's interpreter
// decides every effect. The blur handler of a writable record also calls actions.checkField, which shows the field's
// validation errors and needs no check code. The P0 editor is this block removed: no import from ../checkcode/ or of
// MessageDialog, PageFields' onFieldBlur calling actions.checkField alone, `data-field-events` always "idle", and
// Save calling `actions.save` directly.

type EditorFieldEvents = {
  /** Empty for a deleted record, which raises no field event. */
  handlers: Pick<FieldHandlers, 'onFieldFocus' | 'onFieldBlur' | 'onFieldClick'>;
  busy: boolean;
  /** The first DIALOG still to show and the field-event notices, rendered by the editor as they are. */
  dialog: JSX.Element | null;
  notices: JSX.Element[];
  save: () => Promise<void>;
  savePending: boolean;
};

function useEditorFieldEvents(
  definition: FormDefinition,
  state: RecordSessionState,
  actions: RecordSessionActions,
  returnFocusRef?: RefObject<HTMLElement>,
): EditorFieldEvents {
  const deleted = isRecordReadOnly(state);
  // A record being loaded or deleted, or never shown, raises no event either.
  const active = !deleted && isDraftSessionReady(state);
  const { loadSeq } = state;
  const events = useFieldEvents({
    definition,
    sessionId: loadSeq,
    drafts: state.drafts,
    active,
    patchFields: actions.patchFields,
  });

  const pendingSave = useRef<{ readonly loadSeq: number } | null>(null);
  const [savePending, setSavePending] = useState(false);
  useLayoutEffect(() => {
    setSavePending(false);
    return () => {
      // Cancel the intent whenever the field-event queue ends, including on unmount.
      pendingSave.current = null;
    };
  }, [active, definition.viewId, loadSeq]);

  async function save(): Promise<void> {
    if (!active || !canSave(state) || pendingSave.current !== null) {
      return;
    }
    const intent = { loadSeq };
    pendingSave.current = intent;
    setSavePending(true);
    try {
      await events.drain();
      if (pendingSave.current === intent) {
        // The controller also checks its store, which can advance before this editor renders again.
        await actions.save(intent.loadSeq);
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
    save,
    savePending,
  };
}

/* ------------------------------------------------------------------------------------ Editor */

// Loading and deleting can replace the drafts. Saving uses a snapshot so later edits can stay.
function isDraftSessionReady(state: RecordSessionState): boolean {
  return (state.record !== null || state.position === 'new') && state.busy !== 'loading' && state.busy !== 'deleting';
}

// Only the selected page is mounted, so summarize off-page errors rather than leave Save feedback empty;
// selected-page errors use their own live regions.
function offPageErrorSummary(
  pages: PageDef[],
  selectedPageId: number,
  errors: RecordSessionState['fieldErrors'],
): string | null {
  const parts: string[] = [];
  for (const page of pages) {
    if (page.pageId === selectedPageId) {
      continue;
    }

    const prompts = page.fields
      .filter((field) => Object.hasOwn(errors, field.name) && errors[field.name].length > 0)
      .map(fieldPrompt);
    if (prompts.length > 0) {
      parts.push(`${page.name} (${prompts.join(', ')})`);
    }
  }

  return parts.length > 0 ? `Errors on other pages: ${parts.join('; ')}.` : null;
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
  definition, state, actions, onRequestDelete, returnFocusRef,
}: RecordEditorProps): JSX.Element {
  const panelId = useId();
  const editorRef = useRef<HTMLDivElement>(null);
  const focusRevealedTab = useRef(false);
  const pages = definition.pages;
  const [selectedPageId, setSelectedPageId] = useState<number | null>(() => pages[0]?.pageId ?? null);
  // Pages arrive in position order; a selection that names no page of the definition falls back to the first.
  const selectedPage = pages.find((page) => page.pageId === selectedPageId) ?? pages[0];
  const { fieldErrors } = state;
  // The pages the off-page summary names, each with a control that reveals it.
  const pageErrors = pages
    .filter(
      ({ pageId, fields }) =>
        pageId !== selectedPage?.pageId
        && fields.some((field) => Object.hasOwn(fieldErrors, field.name) && fieldErrors[field.name].length > 0),
    )
    .map(({ pageId, name }) => ({ pageId, name }));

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

  const fieldEvents = useEditorFieldEvents(definition, state, actions, returnFocusRef);
  const deleted = isRecordReadOnly(state);
  const loading = state.busy === 'loading';
  const draftSessionReady = isDraftSessionReady(state);
  const { formError } = state;
  let message = formError;
  if (selectedPage !== undefined) {
    const summary = offPageErrorSummary(pages, selectedPage.pageId, fieldErrors);
    message = formError && summary ? `${formError} ${summary}` : formError || summary;
  }

  const handleSave = (): void => {
    void fieldEvents.save();
  };

  return (
    <div
      ref={editorRef}
      data-testid="record-editor"
      data-field-events={fieldEvents.busy ? 'busy' : 'idle'}
      data-deleted={deleted ? 'true' : 'false'}
    >
      {deleted ? <span className="badge badge--deleted">Deleted</span> : null}
      <p role="status" className={loading ? undefined : 'visually-hidden'}>
        {loading ? 'Loading record…' : null}
      </p>
      {selectedPage === undefined ? (
        <p>This form has no pages.</p>
      ) : (
        <>
          <PageTabs
            pages={pages}
            selectedPageId={selectedPage.pageId}
            onSelect={setSelectedPageId}
            panelId={panelId}
          />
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
        </>
      )}
      {fieldEvents.notices}
      <ActionBar
        onSave={handleSave}
        onNew={() => actions.newRecord()}
        onDelete={onRequestDelete}
        saveDisabled={fieldEvents.savePending || !canSave(state)}
        newDisabled={!canCreate(state)}
        deleteDisabled={!canDelete(state)}
        message={message}
        pageErrors={pageErrors}
        onShowPage={(pageId) => {
          focusRevealedTab.current = true;
          setSelectedPageId(pageId);
        }}
      />
      {fieldEvents.dialog}
    </div>
  );
}
