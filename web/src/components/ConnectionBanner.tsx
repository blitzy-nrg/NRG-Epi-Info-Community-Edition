import type { RefObject } from 'react';

export type ConnectionBannerProps = {
  /** The problem's `detail`, or the caller's own sentence for a network failure. */
  detail: string;
  /** Repeats exactly the failed request; the caller decides what that is. */
  onRetry: () => void;
  /** True when Retry is temporarily unavailable. */
  busy?: boolean;
  /** Override the progress announcement when Retry is blocked by another command. Defaults to busy. */
  retrying?: boolean;
  /** Lets a caller return focus to Retry after a failed attempt. */
  retryButtonRef?: RefObject<HTMLButtonElement>;
};

/**
 * Shows a 503 `database_unavailable` or network error and announces retry
 * progress without renaming the Retry button. It never calls the API or
 * changes the screen's unsaved values.
 */
export function ConnectionBanner({ detail, onRetry, busy = false, retrying = busy, retryButtonRef }: ConnectionBannerProps): JSX.Element {
  // onRetry is called with no argument rather than passed as the handler: a
  // retry function with an optional parameter would otherwise receive the
  // click event as that argument and stop repeating the identical request.
  const retry = (): void => {
    onRetry();
  };

  return (
    <div role="alert" className="connection-banner">
      <p>{detail}</p>
      {/* Share one flex item so the empty live region adds no gap. */}
      <span>
        <button type="button" className="button" onClick={retry} disabled={busy} ref={retryButtonRef}>
          Retry
        </button>
        <span aria-live="polite" aria-atomic="true">{retrying ? ' Retrying…' : null}</span>
      </span>
    </div>
  );
}
