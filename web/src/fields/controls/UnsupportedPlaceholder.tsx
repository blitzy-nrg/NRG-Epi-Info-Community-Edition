import type { FieldDef } from '../../api/contract';

// FieldView renders the prompt, so the placeholder takes only the field.
type UnsupportedPlaceholderProps = { field: FieldDef };

/**
 * Disabled placeholder naming a field type the client does not render.
 * It has no input, takes no focus, holds no value and raises no events, so its column is never written.
 */
export function UnsupportedPlaceholder({ field }: UnsupportedPlaceholderProps): JSX.Element {
  return (
    <div className="unsupported-placeholder" aria-disabled="true">
      {`Unsupported field: ${field.unsupportedType ?? field.fieldType}`}
    </div>
  );
}
