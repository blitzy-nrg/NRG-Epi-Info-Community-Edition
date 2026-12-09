import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import type { FieldDef, FormDefinition, PageDef } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { PageFields, groupFields } from './GroupSection';
import { PageTabs } from '../components/PageTabs';

// SC-8, renderer part: a synthetic form definition rendered through the page tabs and the field registry, holding
// one field of every supported type, a null prompt, a read-only field, two positional groups and an unsupported
// field. The names are synthetic on purpose; no seeded form name is used.

afterEach(cleanup);

type FieldOverrides = Partial<Omit<FieldDef, 'validation'>> & {
  name: string;
  fieldType: FieldDef['fieldType'];
  validation?: Partial<FieldDef['validation']>;
};

let nextTabIndex = 1;

/** A complete FieldDef: the exact type has no optional member, so every one is filled. */
function field(overrides: FieldOverrides): FieldDef {
  const { validation, ...rest } = overrides;
  return {
    prompt: null,
    tabIndex: nextTabIndex++,
    pageId: 1,
    unsupported: false,
    unsupportedType: null,
    options: null,
    ...rest,
    validation: {
      required: false,
      readOnly: false,
      maxLength: null,
      lower: null,
      upper: null,
      pattern: null,
      ...validation,
    },
  };
}

const page1: PageDef = {
  pageId: 1,
  name: 'Page One',
  position: 1,
  fields: [
    field({ name: 'intro', fieldType: 'label', prompt: 'Introduction' }),
    field({ name: 'alpha', fieldType: 'text', prompt: 'Alpha text', validation: { maxLength: 30 } }),
    field({ name: 'notes', fieldType: 'multiline', prompt: 'Notes' }),
    field({ name: 'gamma', fieldType: 'number', prompt: 'Gamma number' }),
    field({ name: 'when', fieldType: 'date', prompt: 'When' }),
    field({ name: 'flag', fieldType: 'checkbox', prompt: 'Flag' }),
    field({
      name: 'choice',
      fieldType: 'option',
      prompt: 'Choice',
      options: [
        { value: 0, label: 'Zero' },
        { value: 1, label: 'One' },
      ],
    }),
    field({
      name: 'pick',
      fieldType: 'legalValues',
      prompt: 'Pick',
      options: [
        { value: 'Red', label: 'Red' },
        { value: 'Blue', label: 'Blue' },
      ],
    }),
    field({ name: 'NullPromptField', fieldType: 'text', prompt: null }),
    field({ name: 'locked', fieldType: 'text', prompt: 'Locked', validation: { readOnly: true } }),
    field({ name: 'contact', fieldType: 'group', prompt: 'Contact details' }),
    field({ name: 'phone', fieldType: 'text', prompt: 'Phone', validation: { pattern: '###-###-####' } }),
    field({ name: 'email', fieldType: 'text', prompt: 'Email' }),
    field({ name: 'billing', fieldType: 'group', prompt: 'Billing' }),
    field({ name: 'card', fieldType: 'text', prompt: 'Card' }),
    field({ name: 'image', fieldType: 'unsupported', prompt: 'Photo', unsupported: true, unsupportedType: 'Image' }),
  ],
};

const page2: PageDef = {
  pageId: 2,
  name: 'Page Two',
  position: 2,
  fields: [field({ name: 'later', fieldType: 'text', prompt: 'Later field', pageId: 2 })],
};

const definition: FormDefinition = {
  viewId: 9,
  name: 'Synthetic',
  pages: [page1, page2],
  gridColumns: ['alpha'],
  unsupportedCheckCode: [],
};

function pageOf(pageId: number): PageDef {
  const page = definition.pages.find((candidate) => candidate.pageId === pageId);
  if (page === undefined) {
    throw new Error(`The fixture has no page ${pageId}.`);
  }
  return page;
}

function fixtureField(name: string): FieldDef {
  const found = definition.pages.flatMap((page) => page.fields).find((candidate) => candidate.name === name);
  if (found === undefined) {
    throw new Error(`The fixture has no field ${name}.`);
  }
  return found;
}

type Drafts = { [field: string]: FieldDraft };

type RenderOverrides = {
  drafts?: Drafts;
  errors?: { [field: string]: string[] };
  isDisabled?: (field: FieldDef) => boolean;
  onChange?: (field: FieldDef, draft: FieldDraft) => void;
};

/** Renders the tabs and the fields of page 1; `showPage` re-renders the same tree with another page selected. */
function renderForm(overrides: RenderOverrides = {}) {
  const onSelect = vi.fn<(pageId: number) => void>();
  const onChange = overrides.onChange ?? vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
  const drafts = overrides.drafts ?? {};
  const errors = overrides.errors ?? {};
  const isDisabled = overrides.isDisabled ?? (() => false);

  const tree = (pageId: number) => (
    <>
      <PageTabs pages={definition.pages} selectedPageId={pageId} onSelect={onSelect} />
      <PageFields page={pageOf(pageId)} drafts={drafts} errors={errors} isDisabled={isDisabled} onChange={onChange} />
    </>
  );

  const view = render(tree(1));
  return { onSelect, showPage: (pageId: number) => view.rerender(tree(pageId)) };
}

function asInput(element: HTMLElement): HTMLInputElement {
  expect(element).toBeInstanceOf(HTMLInputElement);
  if (!(element instanceof HTMLInputElement)) {
    throw new Error(`Expected an input, found ${element.tagName}.`);
  }
  return element;
}

function asSelect(element: HTMLElement): HTMLSelectElement {
  expect(element).toBeInstanceOf(HTMLSelectElement);
  if (!(element instanceof HTMLSelectElement)) {
    throw new Error(`Expected a select, found ${element.tagName}.`);
  }
  return element;
}

function sectionOf(heading: HTMLElement): HTMLElement {
  const section = heading.closest('section');
  expect(section).not.toBeNull();
  if (section === null) {
    throw new Error(`No section wraps the heading ${heading.textContent ?? ''}.`);
  }
  return section;
}

function isControlDisabled(element: Element): boolean {
  if (
    element instanceof HTMLInputElement ||
    element instanceof HTMLSelectElement ||
    element instanceof HTMLTextAreaElement
  ) {
    return element.disabled;
  }
  throw new Error(`Not a form control: ${element.tagName}.`);
}

describe('form renderer', () => {
  it('renders one tab per page and shows the selected page only', () => {
    const { onSelect, showPage } = renderForm();

    const tabs = screen.getAllByRole('tab');
    expect(tabs).toHaveLength(2);
    expect(tabs[0]).toBe(screen.getByRole('tab', { name: 'Page One' }));
    expect(tabs[1]).toBe(screen.getByRole('tab', { name: 'Page Two' }));
    expect(screen.getByRole('tab', { name: 'Page One' }).getAttribute('aria-selected')).toBe('true');

    fireEvent.click(screen.getByRole('tab', { name: 'Page Two' }));
    expect(onSelect).toHaveBeenCalledWith(2);

    showPage(2);
    expect(screen.getByRole('tab', { name: 'Page Two' }).getAttribute('aria-selected')).toBe('true');
    expect(asInput(screen.getByLabelText('Later field')).type).toBe('text');
    expect(screen.queryByLabelText('Alpha text')).toBeNull();
  });

  it('renders one accessible input per supported data type, labelled by its prompt', () => {
    renderForm({
      drafts: {
        alpha: 'Some text',
        notes: 'Line one',
        gamma: '12.5',
        when: '2012-03-04',
        flag: true,
        choice: 1,
        pick: 'Blue',
      },
    });

    const alpha = asInput(screen.getByLabelText('Alpha text'));
    expect(alpha.type).toBe('text');
    expect(alpha.maxLength).toBe(30);
    expect(alpha.value).toBe('Some text');

    const notes = screen.getByLabelText('Notes');
    expect(notes.tagName).toBe('TEXTAREA');
    if (!(notes instanceof HTMLTextAreaElement)) {
      throw new Error(`Expected a textarea, found ${notes.tagName}.`);
    }
    expect(notes.value).toBe('Line one');

    const gamma = asInput(screen.getByLabelText('Gamma number'));
    expect(gamma.type).toBe('text');
    expect(gamma.getAttribute('inputmode')).toBe('decimal');
    expect(gamma.value).toBe('12.5');

    const when = asInput(screen.getByLabelText('When'));
    expect(when.type).toBe('date');
    expect(when.value).toBe('2012-03-04');

    expect(asInput(screen.getByRole('checkbox', { name: 'Flag' })).checked).toBe(true);

    const choice = screen.getByRole('group', { name: 'Choice' });
    expect(choice.tagName).toBe('FIELDSET');
    const radios = screen.getAllByRole('radio');
    expect(radios).toHaveLength(2);
    const zero = asInput(screen.getByRole('radio', { name: 'Zero' }));
    const one = asInput(screen.getByRole('radio', { name: 'One' }));
    expect(radios).toEqual([zero, one]);
    expect(choice.contains(zero)).toBe(true);
    expect(choice.contains(one)).toBe(true);
    expect(zero.checked).toBe(false);
    expect(one.checked).toBe(true);

    const pick = asSelect(screen.getByRole('combobox', { name: 'Pick' }));
    expect(pick.tagName).toBe('SELECT');
    expect(Array.from(pick.options, (option) => option.value)).toEqual(['', 'Red', 'Blue']);
    expect(pick.value).toBe('Blue');

    // A null checkbox draft, the empty form a loaded NULL takes, shows the box unchecked.
    cleanup();
    renderForm({ drafts: { flag: null } });
    expect(asInput(screen.getByRole('checkbox', { name: 'Flag' })).checked).toBe(false);
  });

  it('labels a field whose prompt is null with its name', () => {
    renderForm();

    const input = asInput(screen.getByLabelText('NullPromptField'));
    expect(input.type).toBe('text');
  });

  it('disables a read-only field always, and every control of a deleted record', () => {
    renderForm({ isDisabled: () => false });
    expect(asInput(screen.getByLabelText('Locked')).disabled).toBe(true);
    expect(asInput(screen.getByLabelText('Alpha text')).disabled).toBe(false);

    cleanup();
    renderForm({ isDisabled: () => true });
    const controls = Array.from(document.body.querySelectorAll('input, select, textarea'));
    // Eleven inputs (two of them radios), one textarea and one select on page 1.
    expect(controls).toHaveLength(13);
    for (const control of controls) {
      expect(isControlDisabled(control)).toBe(true);
    }
    expect(asInput(screen.getByRole('radio', { name: 'Zero' })).disabled).toBe(true);
    expect(asInput(screen.getByRole('radio', { name: 'One' })).disabled).toBe(true);
    expect(asSelect(screen.getByRole('combobox', { name: 'Pick' })).disabled).toBe(true);
  });

  it('renders labels as level-3 headings and groups as level-2 headings', () => {
    renderForm();

    expect(screen.getByRole('heading', { level: 3, name: 'Introduction' })).toBeTruthy();
    expect(screen.getByRole('heading', { level: 2, name: 'Contact details' })).toBeTruthy();
    expect(screen.getByRole('heading', { level: 2, name: 'Billing' })).toBeTruthy();
  });

  it('wraps a group heading and the fields after it in a section, up to the next group', () => {
    renderForm();

    const contactHeading = screen.getByRole('heading', { level: 2, name: 'Contact details' });
    const contact = sectionOf(contactHeading);
    expect(contactHeading.id).not.toBe('');
    expect(contact.getAttribute('aria-labelledby')).toBe(contactHeading.id);
    expect(screen.getByRole('region', { name: 'Contact details' })).toBe(contact);
    expect(contact.contains(screen.getByLabelText('Phone'))).toBe(true);
    expect(contact.contains(screen.getByLabelText('Email'))).toBe(true);
    // Locked comes before the group; Card follows the next group heading.
    expect(contact.contains(screen.getByLabelText('Locked'))).toBe(false);
    expect(contact.contains(screen.getByLabelText('Card'))).toBe(false);

    const billingHeading = screen.getByRole('heading', { level: 2, name: 'Billing' });
    const billing = sectionOf(billingHeading);
    expect(billing.getAttribute('aria-labelledby')).toBe(billingHeading.id);
    expect(billing.contains(screen.getByLabelText('Card'))).toBe(true);
    // Membership is positional (C-33): the unsupported field after Card belongs to Billing.
    expect(billing.contains(screen.getByText('Unsupported field: Image'))).toBe(true);
    expect(billing.contains(screen.getByLabelText('Phone'))).toBe(false);
  });

  it('groups fields positionally in groupFields', () => {
    const summary = (fields: readonly FieldDef[]): string[] =>
      groupFields(fields).map((item) =>
        item.kind === 'field'
          ? `field:${item.field.name}`
          : `group:${item.group.name}[${item.members.map((member) => member.name).join(',')}]`,
      );

    expect(groupFields([])).toEqual([]);

    const alpha = fixtureField('alpha');
    const notes = fixtureField('notes');
    expect(groupFields([alpha, notes])).toEqual([
      { kind: 'field', field: alpha },
      { kind: 'field', field: notes },
    ]);

    const contact = fixtureField('contact');
    const billing = fixtureField('billing');
    const card = fixtureField('card');
    expect(groupFields([contact, billing, card])).toEqual([
      { kind: 'group', group: contact, members: [] },
      { kind: 'group', group: billing, members: [card] },
    ]);

    expect(summary(page1.fields)).toEqual([
      'field:intro',
      'field:alpha',
      'field:notes',
      'field:gamma',
      'field:when',
      'field:flag',
      'field:choice',
      'field:pick',
      'field:NullPromptField',
      'field:locked',
      'group:contact[phone,email]',
      'group:billing[card,image]',
    ]);
  });

  it('renders an unsupported field as a placeholder naming its type, with no input', () => {
    renderForm();

    const placeholder = screen.getByText('Unsupported field: Image');
    expect(placeholder).not.toBeInstanceOf(HTMLInputElement);
    expect(placeholder.querySelector('input, select, textarea')).toBeNull();
    expect(placeholder.getAttribute('aria-disabled')).toBe('true');
    expect(screen.queryByLabelText('Photo')).toBeNull();
  });

  it('marks an invalid field and links each of its messages in order', () => {
    renderForm({ errors: { alpha: ['First message', 'Second message'] } });

    const alpha = asInput(screen.getByLabelText('Alpha text'));
    expect(alpha.getAttribute('aria-invalid')).toBe('true');
    const ids = (alpha.getAttribute('aria-describedby') ?? '').split(' ').filter((id) => id !== '');
    expect(ids).toHaveLength(2);
    expect(ids.map((id) => document.getElementById(id)?.textContent)).toEqual(['First message', 'Second message']);

    const wrapper = alpha.closest('.field');
    expect(wrapper).not.toBeNull();
    expect(wrapper?.classList.contains('field--invalid')).toBe(true);

    // A field without messages stays unmarked.
    const notes = screen.getByLabelText('Notes');
    expect(notes.getAttribute('aria-invalid')).toBeNull();
    expect(notes.closest('.field')?.classList.contains('field--invalid')).toBe(false);
  });

  it('reports each edit to onChange as the field and its draft', () => {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ onChange });

    fireEvent.change(screen.getByLabelText('Alpha text'), { target: { value: 'abc' } });
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ name: 'alpha' }), 'abc');

    fireEvent.click(screen.getByRole('checkbox', { name: 'Flag' }));
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ name: 'flag' }), true);

    fireEvent.click(screen.getByRole('radio', { name: 'Zero' }));
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ name: 'choice' }), 0);

    fireEvent.change(screen.getByRole('combobox', { name: 'Pick' }), { target: { value: 'Red' } });
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ name: 'pick' }), 'Red');

    // The number control passes the typed text on; validateField parses it on blur.
    fireEvent.change(screen.getByLabelText('Gamma number'), { target: { value: '1e2' } });
    expect(onChange).toHaveBeenCalledWith(expect.objectContaining({ name: 'gamma' }), '1e2');

    expect(onChange).toHaveBeenCalledTimes(5);
  });
});

