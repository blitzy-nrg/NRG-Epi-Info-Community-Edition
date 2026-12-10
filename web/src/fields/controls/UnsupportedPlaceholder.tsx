import type { FieldDef } from '../../api/contract';

// Declared here rather than imported as StaticFieldProps from ../fieldRegistry: the registry imports this
// component, and a control imports only the contract and React. The registry also passes the resolved prompt,
// which this placeholder ignores because FieldView renders it; ComponentType<StaticFieldProps> still accepts a
// component that takes only the field.
type UnsupportedPlaceholderProps = { field: FieldDef };

/**
 * The disabled placeholder for a field whose type the client does not render, naming that type. It is not a
 * control: it takes no focus, raises no event and holds no value, so its column is never written. The prompt
 * is not rendered here; FieldView decides what accompanies the placeholder.
 */
export function UnsupportedPlaceholder({ field }: UnsupportedPlaceholderProps): JSX.Element {
  // One text node, so the sentence matches as a single string. fieldType stands in when the definition
  // names no metaFieldTypes type.
  return (
    <div className="unsupported-placeholder" aria-disabled="true">
      {`Unsupported field: ${field.unsupportedType ?? field.fieldType}`}
    </div>
  );
}
