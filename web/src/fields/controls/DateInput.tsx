import type { ChangeEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

/**
 * The control of a `date` field: a browser date input whose value is the draft's YYYY-MM-DD text, the form the
 * values shape sends. The field's display pattern (such as MM-DD-YYYY) is not rendered or parsed here; the browser
 * shows the date in the user's locale and always reports YYYY-MM-DD.
 *
 * An empty input is the empty draft, null, never today's date: a legacy date picker showed a null value as blank.
 * The browser also reports "" while a typed date is incomplete, so a partial entry is empty too.
 *
 * No min or max is set from the field's bounds. validateField owns the range check, its message formatted with the
 * field pattern, and the 1800-01-01 floor; a browser constraint would restrict the picker and mark dates invalid by
 * a rule that differs from the server's (a lower-only bound rejects every date there).
 */
export function DateInput({
  inputId,
  draft,
  disabled,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
}: FieldControlProps): JSX.Element {
  function handleChange(event: ChangeEvent<HTMLInputElement>): void {
    const text = event.currentTarget.value;
    onChange(text === '' ? null : text);
  }

  return (
    <input
      type="date"
      id={inputId}
      className="field-control"
      value={typeof draft === 'string' ? draft : ''}
      disabled={disabled}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={handleChange}
      onFocus={onFocus}
      onBlur={onBlur}
    />
  );
}
