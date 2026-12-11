import type { GroupHeadingProps } from '../fieldRegistry';

/**
 * The resolved prompt of a `group` field, rendered as an `h2`. `GroupSection`
 * wraps it in the `<section aria-labelledby={headingId}>` that names the region
 * and decides which fields follow it, because the form definition carries no
 * group membership.
 */
export function GroupHeading({ prompt, headingId }: GroupHeadingProps): JSX.Element {
  return (
    <h2 id={headingId} className="group-heading">
      {prompt}
    </h2>
  );
}
