import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { ChangeEvent, FormEvent } from 'react';
import { ApiError, api } from '../api/client';
import type { FieldDef, FormDefinition, ListResponse, RecordSummary, Scalar } from '../api/contract';
import { ConnectionBanner } from '../components/ConnectionBanner';
import { Notice } from '../components/Notice';
import { fieldTraits } from '../fields/fieldRegistry';
import { isBlankQuery } from '../state/recordSession';
import { promptOf } from '../validation/messages';

export type RecordGridProps = {
  /** The open form: its gridColumns are the columns, its fields supply the headers. */
  definition: FormDefinition;
  /** The session's deleted-records toggle, which is also the set navigation and Find use. */
  includeDeleted: boolean;
  /** Changes the session's toggle; the list reloads from page 1 once the prop follows. */
  onIncludeDeletedChange: (value: boolean) => void;
  /** A grid row is opening; keep the grid visible until that record read settles. */
  openingRecord?: boolean;
  /**
   * Opens a row. candidatePosition is the row's ordinal in the toggle's set, for the session to verify, when
   * the list is unfiltered; it is null when a q filter makes the row's place in the list no ordinal.
   */
  onOpen: (globalRecordId: string, candidatePosition: number | null) => void;
};

/** Rows per request; the API accepts 1 to 200. */
const PAGE_SIZE = 50;
/** Typing applies the search after this pause; Enter applies it at once. */
const SEARCH_DEBOUNCE_MS = 300;
const LOAD_FAILED = 'The records could not be loaded.';

/** The q and page of the next request, held together so a new q and its page reset change in one update. */
type ListQuery = { q: string; page: number };

/** A successful response with the request that produced it, so the rows shown carry their own q and set. */
type Loaded = { viewId: number; q: string; includeDeleted: boolean; response: ListResponse };

type FailureView =
  | { kind: 'connection'; detail: string }
  | { kind: 'query'; messages: string[] }
  | { kind: 'notice'; message: string };

function describeFailure(error: unknown): FailureView {
  if (!(error instanceof ApiError)) {
    // A programming error's own text is never shown.
    return { kind: 'notice', message: LOAD_FAILED };
  }
  if (error.network || error.status === 503) {
    return { kind: 'connection', detail: error.detail };
  }
  // The one 400 the user causes here: a q whose LIKE pattern is longer than SQL Server accepts.
  const queryMessages = error.status === 400 && error.code === 'bad_request' ? error.errors?.q : undefined;
  if (queryMessages !== undefined && queryMessages.length > 0) {
    return { kind: 'query', messages: queryMessages };
  }
  return { kind: 'notice', message: error.detail };
}

function valueOf(item: RecordSummary, name: string): Scalar | undefined {
  // Own members only, so a field named like an Object.prototype member never reads the prototype.
  return Object.hasOwn(item.values, name) ? item.values[name] : undefined;
}

function formatCell(value: Scalar | undefined, field: FieldDef | undefined): string {
  if (value === null || value === undefined) {
    return '';
  }
  if (typeof value === 'boolean') {
    return value ? 'Yes' : 'No';
  }
  if (typeof value === 'number') {
    // An option field stores the 0-based index of its choice; the label is what the user picked.
    const option = field !== undefined && fieldTraits(field.fieldType).optionMembership === 'index'
      ? field.options?.find((choice) => choice.value === value)
      : undefined;
    return option === undefined ? String(value) : option.label;
  }
  return value;
}

function recordCountText(total: number): string {
  return total === 1 ? '1 record' : `${String(total)} records`;
}

/**
 * The records list of the open form: a contains search over the grid columns, paging, and the deleted-records
 * toggle. It only reads (GET .../records) and leaves locating an opened record to the session.
 */
export function RecordGrid({
  definition, includeDeleted, onIncludeDeletedChange, openingRecord = false, onOpen,
}: RecordGridProps): JSX.Element {
  const { viewId, gridColumns } = definition;
  const searchId = useId();
  const queryErrorId = useId();
  const [queryText, setQueryText] = useState('');
  const [query, setQuery] = useState<ListQuery>({ q: '', page: 1 });
  const [retries, setRetries] = useState(0);
  const [loaded, setLoaded] = useState<Loaded | null>(null);
  const [failure, setFailure] = useState<{ viewId: number; query: ListQuery; includeDeleted: boolean; error: unknown } | null>(null);
  const [loading, setLoading] = useState(true);
  const debounce = useRef<number | null>(null);
  const tableScroll = useRef<HTMLDivElement>(null);
  const searchInput = useRef<HTMLInputElement>(null);
  const previousPageButton = useRef<HTMLButtonElement>(null);
  const nextPageButton = useRef<HTMLButtonElement>(null);
  const retryButton = useRef<HTMLButtonElement>(null);
  const pendingFocus = useRef<HTMLButtonElement | null>(null);
  const movedFocus = useRef<Element | null>(null);

  const fieldsByName = useMemo(() => {
    const fields = new Map<string, FieldDef>();
    for (const page of definition.pages) {
      for (const field of page.fields) {
        if (!fields.has(field.name)) {
          fields.set(field.name, field);
        }
      }
    }
    return fields;
  }, [definition]);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    setLoading(true);
    const { q, page } = query;
    // Omit q only when the API considers it blank; otherwise send it as typed.
    void api
      .listRecords(viewId, { q: isBlankQuery(q) ? undefined : q, includeDeleted, page, pageSize: PAGE_SIZE }, { signal })
      .then(
        (response) => {
          if (signal.aborted) {
            return;
          }
          setLoaded({ viewId, q, includeDeleted, response });
          setFailure(null);
          setLoading(false);
        },
        (error: unknown) => {
          if (signal.aborted) {
            return;
          }
          setFailure({ viewId, query, includeDeleted, error });
          setLoading(false);
        },
      );
    return () => controller.abort();
  }, [viewId, query, includeDeleted, retries]);

  useEffect(
    () => () => {
      if (debounce.current !== null) {
        window.clearTimeout(debounce.current);
      }
    },
    [],
  );

  useEffect(() => {
    const trackFocus = (event: FocusEvent): void => {
      const control = pendingFocus.current;
      if (control !== null && event.target instanceof Element && event.target !== control) {
        movedFocus.current = event.target;
      }
    };
    document.addEventListener('focusin', trackFocus);
    return () => document.removeEventListener('focusin', trackFocus);
  }, []);

  const cancelDebounce = (): void => {
    if (debounce.current !== null) {
      window.clearTimeout(debounce.current);
      debounce.current = null;
    }
  };

  const changeQueryText = (event: ChangeEvent<HTMLInputElement>): void => {
    const text = event.target.value;
    setQueryText(text);
    cancelDebounce();
    debounce.current = window.setTimeout(() => {
      debounce.current = null;
      setQuery((current) => (current.q === text ? current : { q: text, page: 1 }));
    }, SEARCH_DEBOUNCE_MS);
  };

  const submitSearch = (event: FormEvent<HTMLFormElement>): void => {
    event.preventDefault();
    cancelDebounce();
    // Always a new object, even for an unchanged q, so Enter always runs the search again.
    setQuery({ q: queryText, page: 1 });
  };

  const changeIncludeDeleted = (event: ChangeEvent<HTMLInputElement>): void => {
    setQuery((current) => (current.page === 1 ? current : { ...current, page: 1 }));
    onIncludeDeletedChange(event.target.checked);
  };

  const retry = (): void => {
    pendingFocus.current = retryButton.current;
    movedFocus.current = null;
    setRetries((count) => count + 1);
  };

  const shown = loaded !== null && loaded.viewId === viewId && loaded.includeDeleted === includeDeleted ? loaded : null;
  // Start at the first row when a response is shown, not while the previous rows are still visible.
  useLayoutEffect(() => {
    if (shown !== null && tableScroll.current !== null) {
      tableScroll.current.scrollTop = 0;
    }
  }, [shown]);

  // Wait for the outcome to re-enable the buttons or remove Retry. Leave focus elsewhere alone.
  useLayoutEffect(() => {
    const control = pendingFocus.current;
    if (loading || control === null) {
      return;
    }

    pendingFocus.current = null;
    const moved = movedFocus.current;
    movedFocus.current = null;
    const active = document.activeElement;
    if (active !== null && active !== document.body && active !== control) {
      return;
    }
    // A control the user moved to may still own the next step even while disabled.
    if (moved?.isConnected) {
      return;
    }

    const previous = previousPageButton.current;
    const next = nextPageButton.current;
    const search = searchInput.current;
    const candidates = control === previous || control === next ? [control, previous, next, search] : [control, search];
    const target = candidates.find((candidate) => candidate !== null && candidate.isConnected && !candidate.matches(':disabled'));
    // Let focus scroll the target out from under the sticky toolbar.
    target?.focus();
  }, [loading]);

  const response = shown === null ? null : shown.response;
  const items = response === null ? [] : response.items;
  const pageCount = response === null ? 1 : Math.max(1, Math.ceil(response.total / Math.max(1, response.pageSize)));
  const failureView = failure !== null && failure.viewId === viewId && failure.includeDeleted === includeDeleted
    && failure.query === query ? describeFailure(failure.error) : null;
  const queryMessages = failureView?.kind === 'query' ? failureView.messages : [];
  const queryErrorIds = queryMessages.map((_, index) => `${queryErrorId}-${String(index)}`);
  const pending = loading || (shown === null && failureView === null);
  // Only an unfiltered page in the selected set supplies an ordinal; under a q filter the session locates it.
  const ordinalsKnown = shown !== null && isBlankQuery(shown.q);

  const candidateFor = (index: number): number | null =>
    response !== null && ordinalsKnown ? (response.page - 1) * response.pageSize + index + 1 : null;

  // Paging moves from the page shown, which differs from the last request only after a failure, and keeps
  // the q of the rows shown. A new object always sends a request, so a failed page can be asked for again.
  const goToPage = (page: number, control: HTMLButtonElement): void => {
    if (shown !== null) {
      pendingFocus.current = control;
      movedFocus.current = null;
      setQuery({ q: shown.q, page });
    }
  };

  const headerOf = (name: string): string => {
    const field = fieldsByName.get(name);
    return field === undefined ? name : promptOf(field);
  };

  return (
    <section className="records-section" aria-label="Records">
      {/* The editor's .field and .field-label stack the label, the input and its error; no new class is added. */}
      <form role="search" className="field" onSubmit={submitSearch}>
        <label className="field-label" htmlFor={searchId}>
          Search records
        </label>
        <input
          ref={searchInput}
          id={searchId}
          type="search"
          value={queryText}
          onChange={changeQueryText}
          aria-invalid={queryMessages.length > 0 ? 'true' : undefined}
          aria-describedby={queryErrorIds.length > 0 ? queryErrorIds.join(' ') : undefined}
        />
        <div aria-live="polite" aria-atomic="true">
          {queryMessages.map((message, index) => (
            <p key={queryErrorIds[index]} id={queryErrorIds[index]} className="field-error">
              {message}
            </p>
          ))}
        </div>
      </form>
      <div className="record-load-row">
        <label>
          <input type="checkbox" checked={includeDeleted} onChange={changeIncludeDeleted} disabled={openingRecord} />{' '}
          Show deleted records
        </label>
        <p role="status" className={pending || openingRecord ? 'record-load-status' : 'visually-hidden'}>
          {openingRecord ? 'Loading record…' : pending ? 'Loading records…' : null}
        </p>
      </div>
      {failureView?.kind === 'connection' ? (
        <ConnectionBanner detail={failureView.detail} onRetry={retry} busy={loading} retryButtonRef={retryButton} />
      ) : null}
      {failureView?.kind === 'notice' ? <Notice tone="error" message={failureView.message} /> : null}
      <div className="table-scroll" ref={tableScroll}>
        <table className="record-grid" aria-busy={pending}>
          <caption className="visually-hidden">{`${definition.name} records`}</caption>
          <thead>
            <tr>
              {gridColumns.map((name) => (
                <th key={name} scope="col">
                  {headerOf(name)}
                </th>
              ))}
              <th scope="col" className="record-grid-status">Status</th>
              <th scope="col" className="record-grid-action">
                <span className="visually-hidden">Actions</span>
              </th>
            </tr>
          </thead>
          <tbody>
            {items.map((item, index) => (
              <tr key={item.globalRecordId}>
                {gridColumns.map((name) => {
                  const text = formatCell(valueOf(item, name), fieldsByName.get(name));
                  return (
                    <td key={name} className="record-grid-value" title={text || undefined}>
                      <span>{text}</span>
                    </td>
                  );
                })}
                <td className="record-grid-status">
                  {item.recStatus === 0 ? <span className="badge badge--deleted">Deleted</span> : null}
                </td>
                <td className="record-grid-action">
                  <button
                    type="button"
                    className="button"
                    disabled={openingRecord}
                    onClick={() => {
                      onOpen(item.globalRecordId, candidateFor(index));
                    }}
                  >
                    Open
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        {response !== null && items.length === 0 && !loading ? (
          // A page past the end still reports the set's total, so it is told apart from an empty set.
          <p>{response.total === 0 ? 'No records.' : 'No records on this page.'}</p>
        ) : null}
      </div>
      <p aria-live="polite" className="record-grid-summary">
        {response === null
          ? ''
          : `Page ${String(response.page)} of ${String(pageCount)}, ${recordCountText(response.total)}`}
      </p>
      <button
        ref={previousPageButton}
        type="button"
        className="button"
        disabled={response === null || loading || response.page <= 1}
        onClick={(event) => {
          if (response !== null) {
            goToPage(Math.min(response.page - 1, pageCount), event.currentTarget);
          }
        }}
      >
        Previous page
      </button>
      <button
        ref={nextPageButton}
        type="button"
        className="button"
        disabled={response === null || loading || response.page >= pageCount}
        onClick={(event) => {
          if (response !== null) {
            goToPage(response.page + 1, event.currentTarget);
          }
        }}
      >
        Next page
      </button>
    </section>
  );
}
