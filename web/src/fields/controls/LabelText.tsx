import type { StaticFieldProps } from '../fieldRegistry';

/**
 * Static text for a `label` field, rendered as a level-3 heading. A label has
 * no column, so it takes no value, focus or events.
 *
 * The prompt is shown exactly as stored, falling back to the field name when
 * it is null. Legacy replaced tabs with four spaces only to lay out a WinForms
 * label; HTML collapses whitespace, so the text is not rewritten here.
 */
export function LabelText({ field }: StaticFieldProps): JSX.Element {
  return <h3 className="label-text">{field.prompt ?? field.name}</h3>;
}
