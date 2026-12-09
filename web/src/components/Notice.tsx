export type NoticeProps = { message: string; tone?: 'info' | 'error'; onDismiss?: () => void };

/**
 * A non-modal, non-blocking notice for a 500 detail, a failed field-event call,
 * a check-code error diagnostic or a navigation message. It never takes focus
 * or changes the values on screen.
 *
 * Error notices are announced assertively as alerts; informational notices
 * are announced politely as status messages.
 */
export function Notice({ message, tone = 'info', onDismiss }: NoticeProps): JSX.Element {
  const isError = tone === 'error';
  return (
    <div role={isError ? 'alert' : 'status'} className={isError ? 'notice notice--error' : 'notice'}>
      <p>{message}</p>
      {onDismiss === undefined ? null : (
        <button type="button" className="button" onClick={onDismiss}>
          Dismiss
        </button>
      )}
    </div>
  );
}
