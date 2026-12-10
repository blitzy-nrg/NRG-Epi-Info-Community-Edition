import { useRef } from 'react';
import type { RefObject } from 'react';

export type NoticeProps = {
  message: string;
  tone?: 'info' | 'error';
  onDismiss?: () => void;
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
export function Notice({ message, tone = 'info', onDismiss, returnFocusRef }: NoticeProps): JSX.Element {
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
      {onDismiss === undefined ? null : (
        <button type="button" className="button" onClick={dismiss}>
          Dismiss
        </button>
      )}
    </div>
  );
}
