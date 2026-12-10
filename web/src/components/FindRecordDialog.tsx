import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { FieldDef, FormDefinition, Scalar, SearchRequest, SearchResponse, SearchResult } from '../api/contract';
import { FindMessages, promptOf } from '../validation/messages';
import { useModalFocus } from './ConfirmDialog';
import { ConnectionBanner } from './ConnectionBanner';
import { Notice } from './Notice';

export type FindRecordDialogProps = {
  /** The open form; its supported data fields are the searchable fields. */
  definition: FormDefinition;
  /** The record grid's deleted-records toggle, read when Search is pressed. */
  includeDeleted: boolean;
  /** Receives the chosen result as the API returned it; the caller locates and loads the record. */
  onOpen: (result: SearchResult) => void;
  /** Close and Escape. */
  onClose: () => void;
};

type Operator = '=' | '<' | '<=' | '>' | '>=' | '<>';

const OPERATORS: readonly Operator[] = ['=', '<', '<=', '>', '>=', '<>'];

/** The field types Find offers: every data field type. Labels, groups and unsupported fields hold no value. */
type SearchableType = 'text' | 'multiline' | 'number' | 'date' | 'checkbox' | 'option' | 'legalValues';
type SearchableField = FieldDef & { fieldType: SearchableType };

/** One criterion row; each field appears in at most one row. */
type Criterion = { field: SearchableField; operator: Operator; operand: string };

type SearchOutcome = (
  | { kind: 'results'; response: SearchResponse }
  | { kind: 'validation'; rowErrors: Readonly<Record<string, string[]>>; aboveRows: string[] }
  | { kind: 'connection'; detail: string }
  | { kind: 'notice'; message: string }
) & { revision: number };

type SentSearch = { viewId: number; request: SearchRequest; revision: number };

const NO_MATCH = 'No records match.';
const STALE_RESULTS = 'The criteria have changed; search again to update the results.';
const SEARCH_FAILED = 'The search failed; try again.';

function isSearchable(field: FieldDef): field is SearchableField {
  switch (field.fieldType) {
    case 'text':
    case 'multiline':
    case 'number':
    case 'date':
    case 'checkbox':
    case 'option':
    case 'legalValues':
      return true;
    case 'label':
    case 'group':
    case 'unsupported':
      return false;
  }
}

/** Number, option and date operands take a comparison operator; text, legal values and checkboxes do not. */
function takesOperator(type: SearchableType): boolean {
  return type === 'number' || type === 'option' || type === 'date';
}

function isOperator(value: string): value is Operator {
  return OPERATORS.some((operator) => operator === value);
}

/**
 * The criterion's `value` string. The server parses the operator prefix (none for `=`) and owns every other
 * rule; an empty operand is sent as null, which the server reads as "empty" (IS NULL for text and dates).
 * Text is sent exactly as typed: wildcards and the legacy " or " text stay part of the value.
 */
function serialise(row: Criterion): string | null {
  if (row.field.fieldType === 'checkbox') {
    return row.operand;
  }
  if (row.operand === '') {
    return null;
  }
  if (takesOperator(row.field.fieldType) && row.operator !== '=') {
    return row.operator + row.operand;
  }
  return row.operand;
}

/** The local block: an empty number or option operand cannot be searched and is not sent. */
function isBlocked(row: Criterion): boolean {
  return (row.field.fieldType === 'number' || row.field.fieldType === 'option') && row.operand === '';
}

function initialOperand(field: SearchableField): string {
  return field.fieldType === 'checkbox' ? 'true' : '';
}

/**
 * The first field not yet chosen at or after `from` in searchable order, wrapping to the start; `''` when
 * every field is chosen. A name that is not in the list starts the scan at the first field.
 */
function nextAvailable(searchable: readonly SearchableField[], rows: readonly Criterion[], from: string): string {
  const chosen = new Set(rows.map((row) => row.field.name));
  const start = Math.max(0, searchable.findIndex((field) => field.name === from));
  const ordered = [...searchable.slice(start), ...searchable.slice(0, start)];
  return ordered.find((field) => !chosen.has(field.name))?.name ?? '';
}

/** A grid cell's text: empty for no value, an option's label for its stored index, otherwise the value as text. */
function formatCell(field: FieldDef | undefined, value: Scalar | undefined): string {
  if (value === null || value === undefined) {
    return '';
  }
  if (typeof value === 'boolean') {
    return value ? 'true' : 'false';
  }
  if (field !== undefined && field.fieldType === 'option' && field.options !== null) {
    const match = field.options.find((option) => String(option.value) === String(value));
    if (match !== undefined) {
      return match.label;
    }
  }
  return String(value);
}

function failureOutcome(error: unknown, { request, revision }: SentSearch): SearchOutcome {
  if (!(error instanceof ApiError)) {
    return { kind: 'notice', message: SEARCH_FAILED, revision };
  }
  if (error.status === 400) {
    // Request-shape keys such as `criteria` can also be real field names; only field errors use the sent names.
    const namesField =
      error.code === 'invalid_criteria' || error.code === 'unknown_field' || error.code === 'unsupported_field';
    const sentFields = new Set(namesField ? request.criteria.map(({ field }) => field) : []);
    const fieldEntries: [string, string[]][] = [];
    const aboveRows: string[] = [];
    for (const [key, messages] of Object.entries(error.errors ?? {})) {
      if (messages.length === 0) {
        continue;
      }
      if (sentFields.has(key)) {
        fieldEntries.push([key, messages]);
      } else {
        aboveRows.push(...messages);
      }
    }
    if (fieldEntries.length === 0 && aboveRows.length === 0) {
      aboveRows.push(error.detail);
    }
    return { kind: 'validation', rowErrors: Object.fromEntries(fieldEntries), aboveRows, revision };
  }
  if (error.status === 503 || error.network) {
    return { kind: 'connection', detail: error.detail, revision };
  }
  return { kind: 'notice', message: error.detail, revision };
}

/** Own keys only, so a field named like an Object.prototype member (`constructor`) never reads the prototype. */
function messagesFor(map: Readonly<Record<string, string[]>>, key: string): readonly string[] {
  return Object.hasOwn(map, key) ? map[key] : [];
}

type RowChange = Partial<Pick<Criterion, 'operator' | 'operand'>>;

/** The invalid state of a row's operand control, present only while the row has messages. */
type InvalidAttributes = { 'aria-invalid'?: 'true'; 'aria-describedby'?: string };

/** The operand control of one row; the field-type switch here is Find's own operand mapping. */
function renderOperand(
  row: Criterion,
  controlId: string,
  invalid: InvalidAttributes,
  onOperand: (operand: string) => void,
): JSX.Element {
  const { field } = row;
  switch (field.fieldType) {
    case 'text':
    case 'multiline':
      return (
        <input
          type="text"
          id={controlId}
          className="field-control"
          value={row.operand}
          onChange={(event) => onOperand(event.target.value)}
          {...invalid}
        />
      );
    case 'legalValues': {
      const listId = `${controlId}-options`;
      return (
        <>
          <input
            type="text"
            id={controlId}
            className="field-control"
            list={listId}
            value={row.operand}
            onChange={(event) => onOperand(event.target.value)}
            {...invalid}
          />
          <datalist id={listId}>
            {(field.options ?? []).map((option, index) => (
              <option key={index} value={option.label} />
            ))}
          </datalist>
        </>
      );
    }
    case 'number':
      return (
        <input
          type="number"
          step="any"
          id={controlId}
          className="field-control"
          value={row.operand}
          onChange={(event) => onOperand(event.target.value)}
          {...invalid}
        />
      );
    case 'date':
      return (
        <input
          type="date"
          id={controlId}
          className="field-control"
          value={row.operand}
          onChange={(event) => onOperand(event.target.value)}
          {...invalid}
        />
      );
    case 'option':
      return (
        <select
          id={controlId}
          className="field-control"
          value={row.operand}
          onChange={(event) => onOperand(event.target.value)}
          {...invalid}
        >
          <option value="" />
          {(field.options ?? []).map((option) => (
            <option key={String(option.value)} value={String(option.value)}>
              {option.label}
            </option>
          ))}
        </select>
      );
    case 'checkbox':
      return (
        <select
          id={controlId}
          className="field-control"
          value={row.operand}
          onChange={(event) => onOperand(event.target.value)}
          {...invalid}
        >
          <option value="true">true</option>
          <option value="false">false</option>
        </select>
      );
  }
}

type CriterionRowProps = {
  row: Criterion;
  /** Unique within the document; the row's control, list and message ids derive from it. */
  id: string;
  messages: readonly string[];
  onChange: (change: RowChange) => void;
  onRemove: () => void;
};

function CriterionRow({ row, id, messages, onChange, onRemove }: CriterionRowProps): JSX.Element {
  const { field } = row;
  const prompt = promptOf(field);
  const controlId = `${id}-value`;
  const messagesId = `${id}-messages`;
  const hasMessages = messages.length > 0;
  const invalid: InvalidAttributes = hasMessages ? { 'aria-invalid': 'true', 'aria-describedby': messagesId } : {};

  return (
    <div className={hasMessages ? 'field field--invalid' : 'field'} data-criterion={field.name}>
      <label htmlFor={controlId} className="field-label">
        {prompt}
      </label>
      {takesOperator(field.fieldType) ? (
        <select
          id={`${id}-operator`}
          aria-label={`${prompt} operator`}
          className="field-control"
          value={row.operator}
          onChange={(event) => {
            const { value } = event.target;
            if (isOperator(value)) {
              onChange({ operator: value });
            }
          }}
        >
          {OPERATORS.map((operator) => (
            <option key={operator} value={operator}>
              {operator}
            </option>
          ))}
        </select>
      ) : null}
      {renderOperand(row, controlId, invalid, (operand) => onChange({ operand }))}
      {hasMessages ? (
        <div id={messagesId}>
          {messages.map((message, index) => (
            <p key={index} className="field-error">
              {message}
            </p>
          ))}
        </div>
      ) : null}
      <button type="button" className="button" aria-label={`Remove ${prompt}`} onClick={onRemove}>
        Remove
      </button>
    </div>
  );
}

/**
 * Find a record by field values (legacy FindRecordDialog). Each supported data field can be chosen once; the
 * server combines the criteria with AND, parses every operand and returns at most 200 matches in UniqueKey
 * order. Only an empty number or option operand is blocked here. Open hands the chosen result to the caller,
 * which locates the record with the result's position as its candidate ordinal.
 */
export function FindRecordDialog({ definition, includeDeleted, onOpen, onClose }: FindRecordDialogProps): JSX.Element {
  const titleId = useId();
  const pickerId = useId();
  const rowIdBase = useId();
  const { dialogRef, initialFocusRef, onKeyDown } = useModalFocus<HTMLSelectElement>(onClose);

  // Legacy also offered RecStatus and GlobalRecordId; system fields are never offered here, and the server
  // rejects them as unsupported_field.
  const searchable = useMemo(
    () =>
      [...definition.pages]
        .sort((left, right) => left.position - right.position)
        .flatMap((page) => [...page.fields].sort((left, right) => left.tabIndex - right.tabIndex))
        .filter(isSearchable),
    [definition],
  );
  const fieldsByName = useMemo(() => {
    const byName = new Map<string, FieldDef>();
    for (const page of definition.pages) {
      for (const field of page.fields) {
        if (!byName.has(field.name)) {
          byName.set(field.name, field);
        }
      }
    }
    return byName;
  }, [definition]);

  const [{ rows, revision }, setCriteria] = useState<{ rows: Criterion[]; revision: number }>({ rows: [], revision: 0 });
  const [selected, setSelected] = useState('');
  const [outcome, setOutcome] = useState<SearchOutcome | null>(null);
  const [searching, setSearching] = useState(false);
  const lastSearch = useRef<SentSearch | null>(null);
  const activeSearch = useRef<AbortController | null>(null);

  useEffect(() => {
    return () => {
      activeSearch.current?.abort();
      activeSearch.current = null;
    };
  }, []);

  const chosen = new Set(rows.map((row) => row.field.name));
  const available = searchable.filter((field) => !chosen.has(field.name));
  const pickerValue = available.some((field) => field.name === selected) ? selected : (available.at(0)?.name ?? '');
  const noneLeft = available.length === 0;

  const currentOutcome = outcome?.revision === revision ? outcome : null;
  const validation = currentOutcome?.kind === 'validation' ? currentOutcome : null;
  const rowErrors = validation?.rowErrors ?? {};
  const aboveRows = validation?.aboveRows ?? [];
  const response = currentOutcome?.kind === 'results' ? currentOutcome.response : null;
  const staleResults = outcome?.kind === 'results' && currentOutcome === null;
  // A connection failure still offers Retry for the exact request, even after the criteria change.
  const connectionFailure = outcome?.kind === 'connection' ? outcome : null;

  let status = '';
  if (searching && connectionFailure === null) {
    status = 'Searching…';
  } else if (staleResults) {
    status = STALE_RESULTS;
  } else if (response !== null && response.items.length > 0 && !response.truncated) {
    status = response.total === 1 ? '1 record matches.' : `${response.total} records match.`;
  } else if (validation !== null) {
    status = rows.flatMap(({ field }) => {
      const messages = messagesFor(rowErrors, field.name);
      return messages.length === 0 ? [] : [`${promptOf(field)}: ${messages.join(' ')}`];
    }).join(' ');
  }

  function addCriterion(): void {
    const field = available.find((candidate) => candidate.name === pickerValue);
    if (field === undefined) {
      return;
    }
    const row: Criterion = { field, operator: '=', operand: initialOperand(field) };
    const next = [...rows, row];
    setCriteria((previous) => ({ rows: next, revision: previous.revision + 1 }));
    setSelected(nextAvailable(searchable, next, field.name));
  }

  function removeCriterion(name: string): void {
    const next = rows.filter((row) => row.field.name !== name);
    setCriteria((previous) => ({ rows: next, revision: previous.revision + 1 }));
    // With every field chosen the picker was empty, so the returned field becomes the selection.
    setSelected(nextAvailable(searchable, next, pickerValue === '' ? name : pickerValue));
  }

  function updateRow(name: string, change: RowChange): void {
    setCriteria((previous) => ({
      rows: previous.rows.map((row) => (row.field.name === name ? { ...row, ...change } : row)),
      revision: previous.revision + 1,
    }));
  }

  async function send(search: SentSearch): Promise<void> {
    activeSearch.current?.abort();
    const controller = new AbortController();
    const { signal } = controller;
    activeSearch.current = controller;
    setSearching(true);
    try {
      const result = await api.searchRecords(search.viewId, search.request, { signal });
      if (!signal.aborted) {
        setOutcome({ kind: 'results', response: result, revision: search.revision });
      }
    } catch (error) {
      if (!signal.aborted) {
        setOutcome(failureOutcome(error, search));
      }
    } finally {
      if (!signal.aborted) {
        activeSearch.current = null;
        setSearching(false);
      }
    }
  }

  function search(): void {
    const blocked = rows.filter(isBlocked);
    if (blocked.length > 0) {
      setOutcome({
        kind: 'validation',
        rowErrors: Object.fromEntries(blocked.map((row): [string, string[]] => [row.field.name, [FindMessages.NUMBER]])),
        aboveRows: [],
        revision,
      });
      return;
    }
    const request: SearchRequest = {
      criteria: rows.map((row) => ({ field: row.field.name, value: serialise(row) })),
      includeDeleted,
    };
    const sent: SentSearch = { viewId: definition.viewId, request, revision };
    lastSearch.current = sent;
    setOutcome(null);
    void send(sent);
  }

  // Repeats the stored request exactly, whatever the rows hold now.
  function retry(): void {
    const sent = lastSearch.current;
    if (sent !== null && !searching) {
      void send(sent);
    }
  }

  return (
    <div className="dialog-backdrop">
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="dialog"
        tabIndex={-1}
        ref={dialogRef}
        onKeyDown={onKeyDown}
      >
        <h2 id={titleId}>Find record</h2>
        <p role="status" className="visually-hidden">{status}</p>
        <label htmlFor={pickerId} className="field-label">
          Field
        </label>
        <select
          id={pickerId}
          ref={initialFocusRef}
          className="field-control"
          value={pickerValue}
          disabled={noneLeft}
          onChange={(event) => setSelected(event.target.value)}
        >
          {available.map((field) => (
            <option key={field.name} value={field.name}>
              {promptOf(field)}
            </option>
          ))}
        </select>
        <button type="button" className="button" disabled={noneLeft} onClick={addCriterion}>
          Add criterion
        </button>
        {aboveRows.length > 0 ? (
          <div role="alert">
            {aboveRows.map((message, index) => (
              <p key={index} className="field-error">
                {message}
              </p>
            ))}
          </div>
        ) : null}
        {rows.map((row, index) => (
          <CriterionRow
            key={row.field.name}
            row={row}
            id={`${rowIdBase}-row${index}`}
            messages={messagesFor(rowErrors, row.field.name)}
            onChange={(change) => updateRow(row.field.name, change)}
            onRemove={() => removeCriterion(row.field.name)}
          />
        ))}
        <button
          type="button"
          className="button button--primary"
          disabled={rows.length === 0 || searching}
          onClick={search}
        >
          Search
        </button>
        <button type="button" className="button" onClick={onClose}>
          Close
        </button>
        {connectionFailure !== null ? (
          <ConnectionBanner detail={connectionFailure.detail} onRetry={retry} busy={searching} />
        ) : null}
        {outcome?.kind === 'notice' ? <Notice tone="error" message={outcome.message} /> : null}
        {staleResults ? <p>{STALE_RESULTS}</p> : null}
        {response !== null && response.items.length === 0 ? <Notice message={NO_MATCH} /> : null}
        {response?.truncated ? (
          <p role="status">{`Showing the first 200 of ${response.total} matches; refine the search.`}</p>
        ) : null}
        {response !== null && response.items.length > 0 ? (
          <div className="table-scroll">
            <table className="record-grid">
              <caption className="visually-hidden">Matching records</caption>
              <thead>
                <tr>
                  <th scope="col">Position</th>
                  {definition.gridColumns.map((name) => {
                    const field = fieldsByName.get(name);
                    return (
                      <th key={name} scope="col">
                        {field === undefined ? name : promptOf(field)}
                      </th>
                    );
                  })}
                  <th scope="col">
                    <span className="visually-hidden">Actions</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {response.items.map((item) => (
                  <tr key={item.globalRecordId}>
                    <td>{item.position}</td>
                    {definition.gridColumns.map((name) => (
                      <td key={name}>
                        {formatCell(
                          fieldsByName.get(name),
                          Object.hasOwn(item.values, name) ? item.values[name] : undefined,
                        )}
                      </td>
                    ))}
                    <td>
                      <button type="button" className="button" onClick={() => onOpen(item)}>
                        Open
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : null}
      </div>
    </div>
  );
}
