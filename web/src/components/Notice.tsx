export type NoticeProps = { message: string; tone?: 'info' | 'error'; onDismiss?: () => void };

/**
 * A non-blocking notice: a 500 detail, a failed field-event call, a check-code
 * error diagnostic or a navigation message. It only displays text and never
 * touches the values on screen.
 *
 * Both tones use role="status", a polite live region, so even an error is
 * announced without interrupting the user the way role="alert" would.
 */
export function Notice({ message, tone = 'info', onDismiss }: NoticeProps): JSX.Element {
  return (
    <div role="status" className={tone === 'error' ? 'notice notice--error' : 'notice'}>
      <p>{message}</p>
      {onDismiss === undefined ? null : (
        <button type="button" className="button" onClick={onDismiss}>
          Dismiss
        </button>
      )}
    </div>
  );
}
