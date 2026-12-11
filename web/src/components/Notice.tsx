import { useRef } from 'react';
import type { RefObject } from 'react';

export type NoticeProps = {
  message: string;
  tone?: 'info' | 'error';
  onDismiss?: () => void;
  /** Optional button displayed inside the notice, before Dismiss. */
  action?: { label: string; onClick: () => void; disabled?: boolean };
  /** Where to move focus if the dismissed notice holds it. */
  returnFocusRef?: RefObject<HTMLElement>;
};

/**
 * A non-modal, non-blocking notice for a 500 detail, a failed field-event call,
 * a check-code error diagnostic or a navigation message. Showing it never
 * moves focus or changes the values on screen.
 *
 * Error notices are announced assertively as alerts; informational notices
 * are announced politely as status messages.
 */
export function Notice({ message, tone = 'info', onDismiss, action, returnFocusRef }: NoticeProps): JSX.Element {
  const noticeRef = useRef<HTMLDivElement>(null);
  const isError = tone === 'error';

  const dismiss = (): void => {
    if (noticeRef.current?.contains(document.activeElement)) {
      returnFocusRef?.current?.focus({ preventScroll: true });
    }
    onDismiss?.();
  };

  return (
    <div ref={noticeRef} role={isError ? 'alert' : 'status'} className={isError ? 'notice notice--error' : 'notice'}>
      <p>{message}</p>
      {action === undefined ? null : (
        <button type="button" className="button" onClick={() => action.onClick()} disabled={action.disabled}>
          {action.label}
        </button>
      )}
      {onDismiss === undefined ? null : (
        <button type="button" className="button" data-notice-dismiss onClick={dismiss}>
          Dismiss
        </button>
      )}
    </div>
  );
}
