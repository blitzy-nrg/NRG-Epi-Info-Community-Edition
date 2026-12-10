import { useId, useLayoutEffect, useRef, useState } from 'react';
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
};

/* -------------------------------------------------------------- Check-code field events (P1) */
// The editor only forwards focus, blur and click to fieldEvents.ts and shows what it returns; the API's interpreter
// decides every effect. The P0 editor is this block removed: no import from ../checkcode/ or of MessageDialog, no
// field-event handlers on PageFields, `data-field-events` always "idle", and Save calling `actions.save` directly.

type EditorFieldEvents = {
  /** Empty for a deleted record, which raises no field event. */
  handlers: Pick<FieldHandlers, 'onFieldFocus' | 'onFieldBlur' | 'onFieldClick'>;
  busy: boolean;
  /** The first DIALOG still to show and the field-event notices, rendered by the editor as they are. */
  dialog: JSX.Element | null;
  notices: JSX.Element[];
  /** Resolves once every field event queued so far has settled; it never rejects. */
  drain: () => Promise<void>;
};

function useEditorFieldEvents(
  definition: FormDefinition,
  state: RecordSessionState,
  actions: RecordSessionActions,
): EditorFieldEvents {
  const deleted = isRecordReadOnly(state);
  const shown = state.record !== null || state.position === 'new';
  const events = useFieldEvents({
    definition,
    // loadSeq changes on every record load, New and form change, which ends the previous queue.
    sessionId: state.loadSeq,
    drafts: state.drafts,
    // A record being loaded or deleted, or never shown, raises no event either.
    active: shown && !deleted && state.busy !== 'loading' && state.busy !== 'deleting',
    patchFields: actions.patchFields,
  });

  const current = events.dialogs[0];
  const dialogOpen = current !== undefined;

  // A DIALOG is modal: opening it moves focus from the field that holds it to its OK button, and closing it gives
  // focus back to that field in a microtask after the dialog unmounts. Legacy showed a MessageBox, which raised no
  // Leave or Enter on the form's controls, so neither move raises a field event here. Without this, a Before block
  // that shows a DIALOG would show it again on every close. The open phase is covered by `dialogOpen`, which the
  // handlers of the render that mounts the dialog already see; the focus return by a flag held for one macrotask.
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
        <MessageDialog message={current.message} title={current.title} onClose={events.dismissDialog} />
      ),
    // A failed call or a check-code runtime error; neither blocks Save or changes what is on screen.
    notices: events.notices.map((notice) => (
      <Notice
        key={notice.id}
        message={notice.message}
        tone="error"
        onDismiss={() => events.dismissNotice(notice.id)}
      />
    )),
    drain: events.drain,
  };
}

/** Waits for the queued field events, so their effects are saved too, then saves; a field-event failure never blocks it. */
async function saveAfterFieldEvents(drain: () => Promise<void>, save: () => Promise<void>): Promise<void> {
  try {
    await drain();
  } catch {
    // drain() never rejects. Were it to, the save must still run, and its own outcome is the session's to show.
  }

  await save();
}

/* ------------------------------------------------------------------------------------ Editor */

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
 * the status bar, and its Save and Delete are disabled. The selected page survives record navigation; nothing here
 * moves focus, because a programmatic focus would raise FieldBefore on a record load or New.
 */
export function RecordEditor({ definition, state, actions, onRequestDelete }: RecordEditorProps): JSX.Element {
  const panelId = useId();
  const pages = definition.pages;
  const [selectedPageId, setSelectedPageId] = useState<number | null>(() => pages[0]?.pageId ?? null);
  // Pages arrive in position order; a selection that names no page of the definition falls back to the first.
  const selectedPage = pages.find((page) => page.pageId === selectedPageId) ?? pages[0];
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

  const fieldEvents = useEditorFieldEvents(definition, state, actions);
  const deleted = isRecordReadOnly(state);
  const { formError } = state;
  let message = formError;
  if (selectedPage !== undefined) {
    const summary = offPageErrorSummary(pages, selectedPage.pageId, state.fieldErrors);
    message = formError && summary ? `${formError} ${summary}` : formError || summary;
  }

  // canSave disables Save while a request is in flight, and the session's own guard drops a save that starts while
  // one runs, so a double click saves once.
  const handleSave = (): void => {
    void saveAfterFieldEvents(fieldEvents.drain, actions.save);
  };

  return (
    <div
      data-testid="record-editor"
      data-field-events={fieldEvents.busy ? 'busy' : 'idle'}
      data-deleted={deleted ? 'true' : 'false'}
    >
      {deleted ? <span className="badge badge--deleted">Deleted</span> : null}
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
              isDisabled={(field) => !isFieldEnabled(state, field)}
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
        saveDisabled={!canSave(state)}
        newDisabled={!canCreate(state)}
        deleteDisabled={!canDelete(state)}
        message={message}
      />
      {fieldEvents.dialog}
    </div>
  );
}
