import type { ChangeEvent, MouseEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

// The value of the first, empty choice. It never becomes a draft: an empty legal-values field holds null, the
// empty form a loaded record and validateField use.
const EMPTY_CHOICE = '';

function toDraft(value: string): string | null {
  return value === EMPTY_CHOICE ? null : value;
}

/**
 * The control of a `legalValues` field: a native `<select>` whose first choice is empty, followed by the field's
 * options. An option's value and text are both the code-table text, so the draft is that text, unchanged.
 *
 * The options keep the order the form definition gives them. The server sorts them only when the field asks for
 * sorted values, and the client never re-sorts them. A stored value that is not among the options is shown as one
 * extra choice, so loading a record never blanks it. The control does not judge that value: validateField reports
 * it when the record is saved.
 *
 * The native `<select>` supplies keyboard type-ahead. The label, validation and check-code rules belong to the
 * caller. A click passes the current value, and whether the `<select>` itself was the click target. That flag is
 * false for a click on an `<option>` that bubbled up, so the caller can raise one event per mouse click.
 */
export function SelectInput({
  field,
  inputId,
  draft,
  disabled,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
  onControlClick,
}: FieldControlProps): JSX.Element {
  const current = typeof draft === 'string' ? draft : EMPTY_CHOICE;
  const options = field.options ?? [];
  const listed = options.some((option) => String(option.value) === current);

  function handleChange(event: ChangeEvent<HTMLSelectElement>): void {
    onChange(toDraft(event.currentTarget.value));
  }

  function handleClick(event: MouseEvent<HTMLSelectElement>): void {
    onControlClick?.(toDraft(event.currentTarget.value), event.target === event.currentTarget);
  }

  return (
    <select
      id={inputId}
      className="field-control"
      value={current}
      disabled={disabled}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={handleChange}
      onClick={handleClick}
      onFocus={onFocus}
      onBlur={onBlur}
    >
      <option value={EMPTY_CHOICE} />
      {options.map((option, index) => (
        <option key={index} value={String(option.value)}>
          {option.label}
        </option>
      ))}
      {current !== EMPTY_CHOICE && !listed ? <option value={current}>{current}</option> : null}
    </select>
  );
}
