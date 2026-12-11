import type { ChangeEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

type Draft = FieldControlProps['draft'];

/**
 * The control of a `number` field: a decimal-keypad text input in place of the legacy masked text box. It keeps
 * the typed text verbatim, never parsing, rounding, trimming or reformatting it: on blur, validateField checks the
 * trimmed draft against the number grammar and counts the untrimmed draft against the 39-character limit of a
 * `None` pattern, while a digit pattern is judged on the canonical decimal of the parsed number. It is not
 * `type="number"`, which hides the typed text those two checks need, and it sets no maxLength, min, max, step or
 * pattern attribute: bounds and patterns are reported with the legacy messages rather than blocked by the browser.
 * FieldView handles the label, error text and field events; a number field raises no Click, so onControlClick is
 * unused.
 */
export function NumberInput({
  inputId,
  draft,
  disabled,
  required,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
}: FieldControlProps): JSX.Element {
  // Clearing the input stores null, the empty value: for a number field validateField reads "" as a type failure,
  // as the server reads a JSON string, so an empty text would block the save and bypass the required check.
  // Every other text, whitespace included, is passed on verbatim.
  function handleChange(event: ChangeEvent<HTMLInputElement>): void {
    const text = event.currentTarget.value;
    onChange(text === '' ? null : text);
  }

  return (
    <input
      type="text"
      inputMode="decimal"
      id={inputId}
      className="field-control"
      value={displayText(draft)}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={handleChange}
      onFocus={onFocus}
      onBlur={onBlur}
    />
  );
}

// A loaded value or a check-code assignment arrives as a number. String writes its shortest round-trip digits,
// which the number grammar accepts, so the shown text validates back to the same number. Null, and a boolean that
// no number field holds, show an empty input.
function displayText(draft: Draft): string {
  if (typeof draft === 'string') {
    return draft;
  }

  return typeof draft === 'number' ? String(draft) : '';
}
