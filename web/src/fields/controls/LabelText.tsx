import type { StaticFieldProps } from '../fieldRegistry';

/**
 * Static text for a `label` field, rendered as a level-3 heading. A label has
 * no column, so it takes no value, focus or events.
 *
 * The resolved prompt is shown verbatim. Legacy replaced tabs with four spaces
 * only to lay out a WinForms label; HTML collapses whitespace, so the text is
 * not rewritten here.
 */
export function LabelText({ prompt }: StaticFieldProps): JSX.Element {
  return <h3 className="label-text">{prompt}</h3>;
}
