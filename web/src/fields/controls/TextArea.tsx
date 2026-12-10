import type { FieldControlProps } from '../fieldRegistry';

/**
 * The control for a `multiline` field: a `<textarea>` over the field's long-text column. `FieldView`
 * renders the `<label>` and the error text; this component renders only the control.
 *
 * The draft is the text exactly as typed, newlines and surrounding whitespace included, so nothing is
 * trimmed here. `maxLength` is the effective limit from the form definition; it is null for a long-text
 * column without a metadata limit, and the attribute is then omitted. Multiline fields raise no Click
 * check-code event, so `onControlClick` is not wired.
 */
export function TextArea({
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
    <textarea
      id={inputId}
      className="field-control"
      value={typeof draft === 'string' ? draft : ''}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      maxLength={field.validation.maxLength ?? undefined}
      onChange={(event) => onChange(event.currentTarget.value)}
      onFocus={onFocus}
      onBlur={onBlur}
    />
  );
}
