import { useEffect, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { FormSummary } from '../api/contract';
import { ConnectionBanner } from '../components/ConnectionBanner';
import { Notice } from '../components/Notice';

export type FormsListProps = {
  /** Opens the workspace of the chosen form. */
  onOpen: (form: FormSummary) => void;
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
export function FormsList({ onOpen }: FormsListProps): JSX.Element {
  // Each increment runs the load effect once more; nothing else re-requests the list.
  const [attempt, setAttempt] = useState(0);
  const [forms, setForms] = useState<FormSummary[] | null>(null);
  const [failure, setFailure] = useState<LoadFailure | null>(null);
  const [loading, setLoading] = useState(true);

  useEffect(() => {
    // StrictMode mounts effects twice in development, and a retry can overlap a slow earlier request;
    // only the response of the effect still mounted may change the screen.
    let cancelled = false;
    api.listForms().then(
      (result) => {
        if (cancelled) {
          return;
        }
        setForms(result);
        setFailure(null);
        setLoading(false);
      },
      (caught: unknown) => {
        if (cancelled) {
          return;
        }
        setFailure(describeFailure(caught));
        setLoading(false);
      },
    );
    return () => {
      cancelled = true;
    };
  }, [attempt]);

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
        <ConnectionBanner detail={failure.detail} onRetry={retry} busy={loading} />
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
      <h1>Forms</h1>
      {content}
    </div>
  );
}
