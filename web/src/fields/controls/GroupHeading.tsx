import type { GroupHeadingProps } from '../fieldRegistry';

/**
 * The heading of a `group` field: its prompt, or its name when the prompt is
 * null. It renders only the `h2`. `GroupSection` wraps it in the
 * `<section aria-labelledby={headingId}>` that names the region and decides
 * which fields follow it, because the form definition carries no group
 * membership.
 */
export function GroupHeading({ field, headingId }: GroupHeadingProps): JSX.Element {
  return (
    <h2 id={headingId} className="group-heading">
      {field.prompt ?? field.name}
    </h2>
  );
}
