import { useId, useLayoutEffect, useRef, useState } from 'react';
import type { FocusEvent, KeyboardEvent, MouseEvent, ReactNode, RefObject } from 'react';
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

// EditorFieldEvents and useEditorFieldEvents define the P1 field-event wiring.
// The workspace hosts the hook and renders its dialog so the queue survives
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
    // A failed call leaves values and field states unchanged. A check-code runtime error is reported
    // with earlier effects still applied. Neither blocks Save.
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

// Use the live edges, not scroll-padding, which also reserves clearance for native focus scrolling.
function editorBand(control: HTMLElement): { top: number; bottom: number; viewportBottom: number } | undefined {
  const editor = control.closest('[data-deleted]');
  const topBar = editor?.closest('.workspace')?.querySelector(':scope > .top-bar');
  const actionBar = editor?.querySelector(':scope > .action-bar');
  if (!topBar || !actionBar || document.documentElement.hasAttribute('data-modal-scroll-lock')) {
    return undefined;
  }

  const viewportBottom = window.innerHeight;
  return {
    top: Math.max(0, topBar.getBoundingClientRect().bottom),
    bottom: Math.min(viewportBottom, actionBar.getBoundingClientRect().top),
    viewportBottom,
  };
}

type VerticalBounds = { top: number; bottom: number };

function outlinedBounds(control: HTMLElement): VerticalBounds {
  const { top, bottom } = control.getBoundingClientRect();
  const { outlineStyle, outlineWidth, outlineOffset } = getComputedStyle(control);
  const ring = outlineStyle === 'none' ? 0 : Math.max(0, (parseFloat(outlineWidth) || 0) + (parseFloat(outlineOffset) || 0));
  return { top: top - ring, bottom: bottom + ring };
}

function fieldBounds(control: HTMLElement): (VerticalBounds & { labelTop: number; ring: VerticalBounds }) | undefined {
  const field = control.closest('.field');
  if (field === null) {
    return undefined;
  }

  const fieldRect = field.getBoundingClientRect();
  const ring = outlinedBounds(control);
  const labelTop = field.querySelector('label.field-label, legend')?.getBoundingClientRect().top ?? fieldRect.top;
  return {
    top: Math.min(fieldRect.top, ring.top, labelTop),
    bottom: Math.max(fieldRect.bottom, ring.bottom),
    labelTop,
    ring,
  };
}

function revealField(control: HTMLElement): void {
  const band = editorBand(control);
  const bounds = fieldBounds(control);
  if (band === undefined || bounds === undefined) {
    return;
  }

  const { top, bottom, labelTop } = bounds;
  const delta = bottom - top > band.bottom - band.top
    ? Math.floor(labelTop - band.top)
    : top < band.top ? Math.floor(top - band.top) : Math.max(0, Math.ceil(bottom - band.bottom));
  if (delta !== 0) {
    window.scrollBy({ top: delta, behavior: 'instant' });
  }
}

function correctCoveredControl(control: HTMLElement, startY: number, direction: 1 | -1): void {
  const band = editorBand(control);
  const bounds = fieldBounds(control);
  if (band === undefined || bounds === undefined) {
    return;
  }

  const { top, bottom, labelTop, ring } = bounds;
  const fits = bottom - top <= band.bottom - band.top;
  // For an oversized field, only correct when a bar wholly covers the outlined control.
  const coverage = fits ? bounds : ring;
  if (coverage.bottom <= 0 || coverage.top >= band.viewportBottom) {
    return;
  }
  const covered = fits ? top < band.top || bottom > band.bottom : ring.bottom <= band.top || ring.top >= band.bottom;
  if (!covered) {
    return;
  }

  const reveal = !fits ? Math.floor(labelTop - band.top)
    : top < band.top ? Math.floor(top - band.top) : Math.ceil(bottom - band.bottom);
  // Rounding to clear one edge can clip the other when the band is a tight fit.
  const clearsBars = fits ? top - reveal >= band.top && bottom - reveal <= band.bottom
    : band.top < band.bottom && ring.bottom - reveal > band.top && ring.top - reveal < band.bottom;
  // If revealing it would undo the page turn, keep paging until the whole field has passed the viewport edge.
  const canReveal = clearsBars && (window.scrollY + reveal - startY) * direction > 0;
  const leaveViewport = direction === 1 ? Math.ceil(bottom) : Math.floor(top - band.viewportBottom);
  window.scrollBy({ top: canReveal ? reveal : leaveViewport, behavior: 'instant' });
}

// Listen for document scroll only: PageUp/PageDown can instead act within a select or textarea.
// Sample until quiet as a fallback when scrollend is unavailable or no document scrolling occurs.
function afterNativePageScroll(startY: number, settle: () => void): () => void {
  let frame = 0;
  let lastY = startY;
  let lastMove = performance.now();

  function stop(): void {
    cancelAnimationFrame(frame);
    document.removeEventListener('scrollend', onScrollEnd);
  }

  function finish(): void {
    stop();
    settle();
  }

  function onScrollEnd(): void {
    if (window.scrollY !== startY) {
      finish();
    }
  }

  function sample(now: number): void {
    if (window.scrollY !== lastY) {
      lastY = window.scrollY;
      lastMove = now;
    }
    if (now - lastMove >= 100) {
      finish();
    } else {
      frame = requestAnimationFrame(sample);
    }
  }

  document.addEventListener('scrollend', onScrollEnd);
  frame = requestAnimationFrame(sample);
  return stop;
}

function isEditorControl(target: EventTarget): target is HTMLElement {
  return target instanceof HTMLElement && target.matches('input, select, textarea') && target.closest('.field') !== null;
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
  const pendingFieldScroll = useRef<(() => void) | null>(null);

  const cancelFieldScroll = (): void => {
    pendingFieldScroll.current?.();
    pendingFieldScroll.current = null;
  };

  useLayoutEffect(() => () => { pendingFieldScroll.current?.(); }, []);

  function handleFieldFocus({ target }: FocusEvent<HTMLDivElement>): void {
    if (!isEditorControl(target)) {
      return;
    }

    cancelFieldScroll();
    // Let the browser finish its native focus scroll before measuring the field.
    const frame = requestAnimationFrame(() => {
      pendingFieldScroll.current = null;
      if (document.activeElement === target) {
        revealField(target);
      }
    });
    pendingFieldScroll.current = () => cancelAnimationFrame(frame);
  }

  function handleFieldPaging(event: KeyboardEvent<HTMLDivElement>): void {
    const { key, target, nativeEvent } = event;
    if ((key !== 'PageDown' && key !== 'PageUp') || event.defaultPrevented || !isEditorControl(target) ||
        document.activeElement !== target) {
      return;
    }

    cancelFieldScroll();
    const startY = window.scrollY;
    pendingFieldScroll.current = afterNativePageScroll(startY, () => {
      pendingFieldScroll.current = null;
      // Ancestors can still cancel the key after it bubbles past the field card.
      if (!nativeEvent.defaultPrevented && document.activeElement === target && window.scrollY !== startY) {
        correctCoveredControl(target, startY, key === 'PageDown' ? 1 : -1);
      }
    });
  }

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
          onFocus={handleFieldFocus}
          onBlur={cancelFieldScroll}
          onKeyDown={handleFieldPaging}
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
