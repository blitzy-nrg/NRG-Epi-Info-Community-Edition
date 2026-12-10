import type { ChangeEvent, MouseEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

// An empty legal-values selection becomes null in the draft, as in a loaded record and validateField.
const EMPTY_CHOICE = '';

// The empty choice's accessible name; its value stays EMPTY_CHOICE.
const EMPTY_LABEL = 'No selection';

function toDraft(value: string): string | null {
  return value === EMPTY_CHOICE ? null : value;
}

/**
 * The control of a `legalValues` field: a native `<select>` that keeps the options in definition order. A blank
 * option from the definition serves as the empty choice in place; otherwise the control adds an empty choice
 * first. The empty choice reads "No selection" and its value stays empty. An option's value and label are the
 * code-table text. A non-empty selection becomes the draft unchanged.
 *
 * The server sorts the options only when the field asks for sorted values, and the client never re-sorts them. A
 * stored value that is not among the options is shown as one extra choice, so loading a record never blanks it. If
 * the field is not dirty, Save omits it from PUT and the stored value stays unchanged. On Save, validateField checks
 * option membership only for nonempty values that would be sent on PUT or POST, and the server checks membership
 * for those values if submitted.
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
  required,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
  onControlClick,
}: FieldControlProps): JSX.Element {
  const current = typeof draft === 'string' ? draft : EMPTY_CHOICE;
  const options = field.options ?? [];
  const hasEmptyChoice = options.some((option) => String(option.value) === EMPTY_CHOICE);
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
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={handleChange}
      onClick={handleClick}
      onFocus={onFocus}
      onBlur={onBlur}
    >
      {!hasEmptyChoice ? <option value={EMPTY_CHOICE}>{EMPTY_LABEL}</option> : null}
      {options.map((option, index) => {
        const value = String(option.value);
        return (
          <option key={index} value={value}>
            {value === EMPTY_CHOICE ? EMPTY_LABEL : option.label}
          </option>
        );
      })}
      {current !== EMPTY_CHOICE && !listed ? <option value={current}>{current}</option> : null}
    </select>
  );
}
