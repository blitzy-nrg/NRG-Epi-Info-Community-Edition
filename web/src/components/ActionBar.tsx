import { useLayoutEffect, useRef } from 'react';
import type { MouseEvent, ReactNode, RefObject } from 'react';
import { useStickyBarBlockSize } from './TopBar';

type PageWithErrors = { pageId: number; name: string };

export type ActionBarProps = {
  onSave: (event: MouseEvent<HTMLButtonElement>) => void;
  onNew: () => void;
  onDelete: () => void;
  saveDisabled: boolean;
  newDisabled: boolean;
  deleteDisabled: boolean;
  /** Non-blocking workspace notices shown above the action buttons. */
  notices?: ReactNode;
  message?: string | null;
  /** Re-inserts an unchanged alert for a new blocked Save. */
  messageKey?: number;
  pageErrors: readonly PageWithErrors[];
  onShowPage: (pageId: number) => void;
};

function useBottomBar(): RefObject<HTMLDivElement> {
  const barRef = useStickyBarBlockSize<HTMLDivElement>('--action-bar-block-size');
  const previousHeight = useRef(0);

  useLayoutEffect(() => {
    const bar = barRef.current;
    if (bar === null) {
      return;
    }

    // Read the new height before paint; the observer's scroll padding only helps future focus moves.
    const { top, bottom, height } = bar.getBoundingClientRect();
    const oldHeight = previousHeight.current;
    previousHeight.current = height;
    if (height <= oldHeight) {
      return;
    }

    const focused = document.activeElement;
    if (focused === null || focused === document.body || focused === document.documentElement || bar.contains(focused)) {
      return;
    }

    const field = focused.getBoundingClientRect();
    const gap = Number.parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--space-4')) || 0;
    const overlap = field.bottom + gap - top;
    if (field.top < bottom && overlap > 0) {
      window.scrollBy({ top: overlap, behavior: 'instant' });
    }
  });

  return barRef;
}

/** The bounded feedback scrollport used by both workspace views. */
function BottomFeedback({ notices, children }: { notices?: ReactNode; children?: ReactNode }): JSX.Element {
  const ref = useRef<HTMLDivElement>(null);
  const hasNotices = notices !== null && notices !== undefined;

  useLayoutEffect(() => {
    const region = ref.current;
    if (hasNotices && region !== null && !region.contains(document.activeElement)) {
      // Show a newly appearing notice even if the user previously scrolled through a save summary.
      region.scrollTop = 0;
    }
  }, [hasNotices]);

  return (
    <div className="action-bar-feedback" role="region" aria-label="Record feedback" tabIndex={0} ref={ref}>
      {hasNotices ? (
        <div
          className="action-bar-notices"
          onMouseDown={(event) => {
            // Pointer dismissal must not blur the field and raise another FieldAfter.
            if (event.button === 0 && event.target instanceof Element && event.target.closest('[data-notice-dismiss]')) {
              event.preventDefault();
            }
          }}
        >
          {notices}
        </div>
      ) : null}
      {children}
    </div>
  );
}

/** The grid's sticky bar, mounted only while there are workspace notices. */
export function RecordNoticeBar({ notices }: { notices: ReactNode }): JSX.Element {
  const barRef = useBottomBar();
  return (
    <div className="action-bar action-bar--notices" ref={barRef}>
      <BottomFeedback notices={notices} />
    </div>
  );
}

/** The editor's sticky Save, New and Delete bar with notices and ordered validation feedback. */
export function ActionBar({
  onSave,
  onNew,
  onDelete,
  saveDisabled,
  newDisabled,
  deleteDisabled,
  notices,
  message,
  messageKey,
  pageErrors,
  onShowPage,
}: ActionBarProps): JSX.Element {
  const barRef = useBottomBar();
  return (
    <div className="action-bar" ref={barRef}>
      {(notices !== null && notices !== undefined) || message || pageErrors.length > 0 ? (
        <BottomFeedback notices={notices}>
          {message ? <p key={messageKey} role="alert" className="field-error">{message}</p> : null}
          {pageErrors.length > 0 ? (
            <div className="action-bar-page-errors">
              {pageErrors.map(({ pageId, name }) => (
                <button key={pageId} type="button" className="button" onClick={() => onShowPage(pageId)}>
                  Show {name}
                </button>
              ))}
            </div>
          ) : null}
        </BottomFeedback>
      ) : null}
      <button type="button" className="button button--primary" disabled={saveDisabled} onClick={onSave}>
        Save
      </button>
      <button type="button" className="button" disabled={newDisabled} onClick={onNew}>
        New
      </button>
      <button type="button" className="button button--danger" disabled={deleteDisabled} onClick={onDelete}>
        Delete
      </button>
    </div>
  );
}
