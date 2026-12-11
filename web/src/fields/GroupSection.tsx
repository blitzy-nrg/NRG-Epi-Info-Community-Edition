import { useId } from 'react';
import type { FieldDef, PageDef } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { fieldPrompt, fieldRenderer, isGroupField } from './fieldRegistry';
import { FieldView } from './FieldView';

/** One entry of a rendered page: a field outside any group, or a group heading with the fields that follow it. */
export type PageItem =
  | { kind: 'field'; field: FieldDef }
  | { kind: 'group'; group: FieldDef; members: FieldDef[] };

/**
 * What the editor supplies for every field of a page. `drafts` and `errors` are keyed by the stored field name
 * (`FieldDef.name`); `errors` has the shape of a 400 `errors` map. The focus, blur and click handlers are the
 * check-code field-event contract: the P0 editor passes none, and the field-event layer supplies all three.
 */
export type FieldHandlers = {
  drafts: { readonly [field: string]: FieldDraft };
  errors: { readonly [field: string]: readonly string[] };
  isDisabled: (field: FieldDef) => boolean;
  onChange: (field: FieldDef, draft: FieldDraft) => void;
  onFieldFocus?: (field: FieldDef) => void;
  onFieldBlur?: (field: FieldDef) => void;
  onFieldClick?: (field: FieldDef, draft: FieldDraft, fromControlItself: boolean) => void;
};

export type PageFieldsProps = FieldHandlers & { page: PageDef };

export type GroupSectionProps = FieldHandlers & { group: FieldDef; members: readonly FieldDef[] };

// The draft of a field the editor has no entry for, as the record session reads one: null is empty for every type.
const EMPTY_DRAFT: FieldDraft = null;

/**
 * Splits a page's fields into the fields before the first group and one section per group.
 *
 * Membership is positional: a group takes every field that follows it, in the order given, up to the next group or
 * the end of the page. Legacy instead boxes the fields named in the group's `metaFields.List`, which the form
 * definition does not carry, so a field placed after a group's members renders inside that group here; this is the
 * recorded deviation C-33. Groups never nest. The fields are not re-sorted: the server sends them in `tabIndex`
 * order, and sorting again could order ties differently.
 */
export function groupFields(fields: readonly FieldDef[]): PageItem[] {
  const items: PageItem[] = [];
  let members: FieldDef[] | null = null;

  for (const field of fields) {
    if (isGroupField(field)) {
      const opened: FieldDef[] = [];
      items.push({ kind: 'group', group: field, members: opened });
      members = opened;
    } else if (members === null) {
      items.push({ kind: 'field', field });
    } else {
      members.push(field);
    }
  }

  return items;
}

// Metadata can repeat a stored field name. Count occurrences separately for each sibling list.
function occurrenceKeys(): (name: string) => string {
  const counts = new Map<string, number>();
  return (name) => {
    const occurrence = (counts.get(name) ?? 0) + 1;
    counts.set(name, occurrence);
    return `${name}:${occurrence}`;
  };
}

// The one place a field is wired to the editor's handlers, shared by PageFields and GroupSection so the two agree.
function renderField(field: FieldDef, handlers: FieldHandlers, key: string): JSX.Element {
  const { drafts, errors, isDisabled, onChange, onFieldFocus, onFieldBlur, onFieldClick } = handlers;
  const name = field.name;

  return (
    <FieldView
      key={key}
      field={field}
      draft={Object.hasOwn(drafts, name) ? drafts[name] : EMPTY_DRAFT}
      errors={Object.hasOwn(errors, name) ? errors[name] : undefined}
      disabled={isDisabled(field)}
      onChange={(draft) => onChange(field, draft)}
      onFocus={onFieldFocus ? () => onFieldFocus(field) : undefined}
      onBlur={onFieldBlur ? () => onFieldBlur(field) : undefined}
      onControlClick={onFieldClick ? (draft, own) => onFieldClick(field, draft, own) : undefined}
    />
  );
}

/**
 * A group field as a region: its heading, which the registry supplies, names the `<section>`, and its members
 * follow in a nested field grid, wired exactly as the page's ungrouped fields are.
 */
export function GroupSection({ group, members, ...handlers }: GroupSectionProps): JSX.Element {
  const headingId = useId();
  const renderer = fieldRenderer(group);
  // groupFields opens a section only for a group field, so the heading always exists in use; the region is named by
  // it only when it does, so the section never points at a missing id.
  const heading = renderer.kind === 'group'
    ? <renderer.Heading field={group} prompt={fieldPrompt(group)} headingId={headingId} />
    : null;

  const memberKey = occurrenceKeys();
  return (
    <section
      className="group-section"
      aria-labelledby={heading === null ? undefined : headingId}
      data-field={group.name}
    >
      {heading}
      <div className="field-grid">{members.map((member) => renderField(member, handlers, memberKey(member.name)))}</div>
    </section>
  );
}

/** The fields of one page, in the order the definition gives, with each group drawn as a GroupSection. */
export function PageFields({ page, ...handlers }: PageFieldsProps): JSX.Element {
  const itemKey = occurrenceKeys();
  return (
    <div className="field-grid">
      {groupFields(page.fields).map((item) => {
        const field = item.kind === 'field' ? item.field : item.group;
        const key = `${page.pageId}:${itemKey(field.name)}`;
        return item.kind === 'field' ? (
          renderField(item.field, handlers, key)
        ) : (
          <GroupSection key={key} group={item.group} members={item.members} {...handlers} />
        );
      })}
    </div>
  );
}
