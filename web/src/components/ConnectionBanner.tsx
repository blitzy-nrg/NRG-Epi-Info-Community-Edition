export type ConnectionBannerProps = {
  /** The problem's `detail`, or the caller's own sentence for a network failure. */
  detail: string;
  /** Repeats exactly the failed request; the caller decides what that is. */
  onRetry: () => void;
  /** True while the retried request is in flight, so a second click cannot resend it. */
  busy?: boolean;
};

/**
 * The connection error shown for a 503 `database_unavailable` or a network
 * failure. It is presentational only: it never calls the API and leaves the
 * screen's unsaved values untouched.
 */
export function ConnectionBanner({ detail, onRetry, busy = false }: ConnectionBannerProps): JSX.Element {
  // onRetry is called with no argument rather than passed as the handler: a
  // retry function with an optional parameter would otherwise receive the
  // click event as that argument and stop repeating the identical request.
  const retry = (): void => {
    onRetry();
  };

  return (
    <div role="alert" className="connection-banner">
      <p>{detail}</p>
      <button type="button" className="button" onClick={retry} disabled={busy}>
        Retry
      </button>
    </div>
  );
}
