import type { FieldControlProps } from '../fieldRegistry';

/**
 * The single-line text control of a `text` field: plain text, phone numbers, and the metadata types the server
 * maps to text by their character column. It is purely controlled and holds no validation, state or check-code
 * logic; `FieldView` renders the `<label>` and the error messages that `describedBy` names.
 *
 * `maxLength` is the field's effective length from the definition, which already folds in the column capacity.
 * A pattern is shown as the placeholder, the cue a typist sees, but is not enforced while typing: the value is
 * checked against it on blur and again by the server, so the draft stays exactly what was typed.
 *
 * `onControlClick` is not taken: check code receives Click only from checkbox, option and legal-values controls,
 * so a text field reaches it through focus and blur alone.
 */
export function TextInput({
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
}: FieldControlProps): JSX.Element {
  return (
    <input
      type="text"
      id={inputId}
      className="field-control"
      value={typeof draft === 'string' ? draft : ''}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      maxLength={field.validation.maxLength ?? undefined}
      placeholder={field.validation.pattern ?? undefined}
      onChange={(event) => {
        onChange(event.currentTarget.value);
      }}
      onFocus={onFocus}
      onBlur={onBlur}
    />
  );
}
