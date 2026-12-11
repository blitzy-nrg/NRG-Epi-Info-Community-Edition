import type { FieldControlProps } from '../fieldRegistry';

/**
 * The control of a `checkbox` field: one native checkbox. Its `<label>`, holding the prompt, is rendered by
 * FieldView with `htmlFor={inputId}`, so the control carries no text of its own.
 *
 * A stored NULL is shown unchecked, as legacy reads a null checkbox as false, but the draft is left as loaded:
 * reading a record never rewrites a value, and only the user's own click produces `true` or `false`. Where check
 * code needs a boolean for a null checkbox, the server supplies `false`.
 */
export function CheckboxInput({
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
  return (
    <input
      type="checkbox"
      id={inputId}
      className="field-control"
      checked={draft === true}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={(event) => onChange(event.currentTarget.checked)}
      // The browser toggles the box before dispatching click, and React runs onClick before onChange, so this
      // reports the post-click state, as a legacy checkbox did when it raised Click.
      onClick={(event) => onControlClick?.(event.currentTarget.checked, true)}
      onFocus={onFocus}
      onBlur={onBlur}
    />
  );
}
