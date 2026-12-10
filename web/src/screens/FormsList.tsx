import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { FormSummary } from '../api/contract';
import { ConnectionBanner } from '../components/ConnectionBanner';
import { Notice } from '../components/Notice';

export type FormsListProps = {
  /** Opens the workspace of the chosen form. */
  onOpen: (form: FormSummary) => void;
  /** Receives the list after a successful initial load or Retry. */
  onLoaded?: (forms: FormSummary[]) => void;
};

/**
 * How a failed load is shown: `connection` is the retryable banner for a 503 or a request that got no
 * response; `notice` is a fixed error notice for every other failure.
 */
type LoadFailure = { kind: 'connection' | 'notice'; detail: string };

const UNEXPECTED_FAILURE = 'The forms could not be loaded.';

function describeFailure(caught: unknown): LoadFailure {
  if (caught instanceof ApiError) {
    return { kind: caught.network || caught.status === 503 ? 'connection' : 'notice', detail: caught.detail };
  }
  return { kind: 'notice', detail: UNEXPECTED_FAILURE };
}

function pageCountText(pageCount: number): string {
  return pageCount === 1 ? '1 page' : `${pageCount} pages`;
}

/**
 * The list of forms in the configured database, in the order `GET /api/forms` returns them. Choosing a
 * form hands it to `onOpen`; the list itself only reads. It loads once on mount, and again only when the
 * user retries after a connection failure.
 */
export function FormsList({ onOpen, onLoaded }: FormsListProps): JSX.Element {
  // Each increment runs the load effect once more; nothing else re-requests the list.
  const [attempt, setAttempt] = useState(0);
  const [forms, setForms] = useState<FormSummary[] | null>(null);
  const [failure, setFailure] = useState<LoadFailure | null>(null);
  const [loading, setLoading] = useState(true);
  const loadedCallback = useRef(onLoaded);
  const headingRef = useRef<HTMLHeadingElement>(null);
  const retryButtonRef = useRef<HTMLButtonElement>(null);

  // A new callback receives future results without triggering another load.
  useEffect(() => {
    loadedCallback.current = onLoaded;
  }, [onLoaded]);

  useEffect(() => {
    // Cleanup aborts the earlier request when StrictMode re-runs the effect or a retry replaces it.
    const controller = new AbortController();
    const { signal } = controller;
    void api.listForms({ signal }).then(
      (result) => {
        if (signal.aborted) {
          return;
        }
        setForms(result);
        setFailure(null);
        setLoading(false);
        loadedCallback.current?.(result);
      },
      (caught: unknown) => {
        if (signal.aborted) {
          return;
        }
        setFailure(describeFailure(caught));
        setLoading(false);
      },
    );
    return () => controller.abort();
  }, [attempt]);

  // Wait for the outcome to remove the banner or re-enable Retry. Leave focus elsewhere alone.
  useLayoutEffect(() => {
    if (attempt === 0 || loading) {
      return;
    }

    const active = document.activeElement;
    const retryButton = retryButtonRef.current;
    if (active === null || active === document.body || active === retryButton) {
      (retryButton ?? headingRef.current)?.focus({ preventScroll: true });
    }
  }, [attempt, loading]);

  // The banner stays up while the retry is in flight, showing its own progress, so the failure is
  // replaced only by the retry's outcome.
  const retry = (): void => {
    setLoading(true);
    setAttempt((previous) => previous + 1);
  };

  let content: JSX.Element;
  if (failure !== null) {
    content =
      failure.kind === 'connection' ? (
        <ConnectionBanner detail={failure.detail} onRetry={retry} busy={loading} retryButtonRef={retryButtonRef} />
      ) : (
        <Notice tone="error" message={failure.detail} />
      );
  } else if (forms === null) {
    content = <p role="status">Loading forms…</p>;
  } else if (forms.length === 0) {
    content = <p>No forms are available.</p>;
  } else {
    content = (
      <ul>
        {forms.map((form) => (
          <li key={form.viewId}>
            <button type="button" className="button" onClick={() => onOpen(form)}>
              {form.name}
            </button>
            <span>{pageCountText(form.pageCount)}</span>
          </li>
        ))}
      </ul>
    );
  }

  return (
    <div className="forms-list">
      <h1 ref={headingRef} tabIndex={-1}>Forms</h1>
      <p role="status" className="visually-hidden">
        {attempt > 0 && !loading && failure === null ? 'Connection restored. Forms loaded.' : null}
      </p>
      {content}
    </div>
  );
}
