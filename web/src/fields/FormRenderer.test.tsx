import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { useRef } from 'react';
import type { RefObject } from 'react';
import { configureApi, resetApi } from '../api/client';
import type { FetchLike } from '../api/client';
import type { FieldDef, FieldEventResponse, FormDefinition, PageDef, RecordDto, SaveRequest } from '../api/contract';
import { validateField } from '../validation/validateField';
import type { FieldDraft } from '../validation/validateField';
import { PageFields, groupFields } from './GroupSection';
import { Notice } from '../components/Notice';
import { PageTabs, pageTabId } from '../components/PageTabs';
import { RecordEditor, useEditorFieldEvents } from '../screens/RecordEditor';
import type { RecordEditorProps } from '../screens/RecordEditor';
import { initialSessionState, recordSessionReducer } from '../state/recordSession';
import type { RecordSessionState } from '../state/recordSession';
import { useRecordSession } from '../state/useRecordSession';
import type { RecordSessionActions } from '../state/useRecordSession';

// SC-8, renderer part: a synthetic form definition rendered through the page tabs and the field registry, holding
// one field of every supported type, a null prompt, a read-only field, two positional groups and an unsupported
// field. The names are synthetic on purpose; no seeded form name is used.

afterEach(() => {
  cleanup();
  resetApi();
  vi.useRealTimers();
});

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

function pageOf(form: FormDefinition, pageId: number): PageDef {
  const page = form.pages.find((candidate) => candidate.pageId === pageId);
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
  form?: FormDefinition;
  drafts?: Drafts;
  errors?: { [field: string]: string[] };
  isDisabled?: (field: FieldDef) => boolean;
  onChange?: (field: FieldDef, draft: FieldDraft) => void;
};

/** Renders the tabs and the fields of page 1; `showPage` re-renders the same tree with another page selected. */
function renderForm(overrides: RenderOverrides = {}) {
  const onSelect = vi.fn<(pageId: number) => void>();
  const onChange = overrides.onChange ?? vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
  const form = overrides.form ?? definition;
  const drafts = overrides.drafts ?? {};
  const errors = overrides.errors ?? {};
  const isDisabled = overrides.isDisabled ?? (() => false);

  const tree = (pageId: number) => (
    <>
      <PageTabs pages={form.pages} selectedPageId={pageId} onSelect={onSelect} />
      <PageFields page={pageOf(form, pageId)} drafts={drafts} errors={errors} isDisabled={isDisabled} onChange={onChange} />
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

  it.each([
    { position: 'no returned blank', values: ['B', 'A'], expected: ['', 'B', 'A'], emptyIndex: 0 },
    { position: 'a returned blank first', values: ['', 'A', 'B'], expected: ['', 'A', 'B'], emptyIndex: 0 },
    { position: 'a returned blank in the middle', values: ['B', '', 'A'], expected: ['B', '', 'A'], emptyIndex: 1 },
  ])('renders one empty legal-values choice with $position', ({ values, expected, emptyIndex }) => {
    const pickField: FieldDef = {
      ...fixtureField('pick'),
      options: values.map((value) => ({ value, label: value })),
    };
    const form = { ...definition, pages: [{ ...page1, fields: [pickField] }] };
    renderForm({ form, drafts: { pick: null } });

    const pick = asSelect(screen.getByRole('combobox', { name: 'Pick' }));
    expect(Array.from(pick.options, (option) => option.value)).toEqual(expected);
    expect(Array.from(pick.options, (option) => option.text)).toEqual(
      expected.map((value) => (value === '' ? 'No selection' : value)),
    );
    expect(pick.selectedIndex).toBe(emptyIndex);

    cleanup();
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ form, drafts: { pick: 'A' }, onChange });
    fireEvent.change(screen.getByRole('combobox', { name: 'Pick' }), { target: { value: '' } });
    expect(onChange).toHaveBeenCalledWith(pickField, null);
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

  it('keeps same-name field rows and group sections distinct through a page change', () => {
    const repeatedPage: PageDef = {
      ...page1,
      fields: [
        field({ name: 'Repeated', fieldType: 'unsupported', unsupported: true, unsupportedType: 'Image', tabIndex: 1 }),
        field({ name: 'Repeated', fieldType: 'unsupported', unsupported: true, unsupportedType: 'Grid', tabIndex: 1 }),
        field({ name: 'Repeated', fieldType: 'group', prompt: 'First group', tabIndex: 2 }),
        field({ name: 'Member', fieldType: 'unsupported', unsupported: true, unsupportedType: 'Text', tabIndex: 3 }),
        field({ name: 'Member', fieldType: 'unsupported', unsupported: true, unsupportedType: 'Number', tabIndex: 3 }),
        field({ name: 'Repeated', fieldType: 'group', prompt: 'Second group', tabIndex: 4 }),
        field({ name: 'SecondHeading', fieldType: 'label', prompt: 'Second group member', tabIndex: 5 }),
      ],
    };
    const form = { ...definition, pages: [repeatedPage, page2], gridColumns: ['later'] };
    const assertPage = (): void => {
      const placeholders = screen.getAllByText(/^Unsupported field:/);
      expect(placeholders.map((placeholder) => placeholder.textContent)).toEqual([
        'Unsupported field: Image', 'Unsupported field: Grid', 'Unsupported field: Text', 'Unsupported field: Number',
      ]);
      const first = screen.getByRole('region', { name: 'First group' });
      const second = screen.getByRole('region', { name: 'Second group' });
      expect(screen.getAllByRole('region')).toEqual([first, second]);
      expect(sectionOf(screen.getByRole('heading', { level: 2, name: 'First group' }))).toBe(first);
      expect(sectionOf(screen.getByRole('heading', { level: 2, name: 'Second group' }))).toBe(second);
      expect(placeholders.map((placeholder) => placeholder.closest('section'))).toEqual([null, null, first, first]);
      expect(sectionOf(screen.getByRole('heading', { level: 3, name: 'Second group member' }))).toBe(second);
    };

    const consoleError = vi.spyOn(console, 'error');
    try {
      const { showPage } = renderForm({ form });
      assertPage();

      showPage(page2.pageId);
      expect(screen.getByLabelText('Later field')).toBeTruthy();
      expect(screen.queryAllByText(/^Unsupported field:/)).toHaveLength(0);
      expect(screen.queryAllByRole('region')).toHaveLength(0);

      showPage(repeatedPage.pageId);
      assertPage();
      expect(consoleError.mock.calls.filter(([message]) =>
        typeof message === 'string' && message.includes('same key'),
      )).toEqual([]);
    } finally {
      consoleError.mockRestore();
    }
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

function fieldEventReply(effects: Partial<FieldEventResponse> = {}): Response {
  const response: FieldEventResponse = {
    enabled: [], disabled: [], cleared: [], assigned: {}, dialogs: [], diagnostics: [], ...effects,
  };
  return Response.json(response);
}

function holdResponse() {
  let resolve!: (response: Response) => void;
  const pending = new Promise<Response>((res) => {
    resolve = res;
  });
  return { pending, resolve };
}

function EditorWithFieldEvents({ returnFocusRef, ...props }: Omit<RecordEditorProps, 'fieldEvents' | 'onSave'> & {
  returnFocusRef?: RefObject<HTMLElement>;
}): JSX.Element {
  const { definition, state, actions } = props;
  const fieldEvents = useEditorFieldEvents(definition, state, actions, returnFocusRef);
  return (
    <>
      <RecordEditor
        {...props}
        fieldEvents={fieldEvents}
        notices={props.notices ?? (fieldEvents.notices.length > 0 ? fieldEvents.notices : undefined)}
        onSave={() => { void fieldEvents.save(); }}
      />
      {fieldEvents.dialog}
    </>
  );
}

function mountFieldEventEditor(editorDefinition = definition, withStickyBars = false) {
  const recordAt = (position: number): RecordDto => ({
    globalRecordId: `record-${position}`, uniqueKey: position, recStatus: 1, position, count: 2,
    values: { ...initialSessionState(editorDefinition).drafts, alpha: `Stored ${position}` },
  });
  const postEvent = vi.fn<FetchLike>().mockImplementation(() => Promise.resolve(fieldEventReply()));
  const loadNext = vi.fn<FetchLike>().mockImplementation(() => Promise.resolve(Response.json(recordAt(2))));
  const write = vi.fn<FetchLike>().mockImplementation(async (request) => {
    const { values } = (await request.clone().json()) as SaveRequest;
    const record = recordAt(request.url.endsWith('/record-2') ? 2 : 1);
    return Response.json({ ...record, values: { ...record.values, ...values } });
  });
  const fetch: FetchLike = (request) => {
    const route = `${request.method} ${new URL(request.url).pathname}`;
    switch (route) {
      case 'GET /api/forms/9/records/count':
        return Promise.resolve(Response.json({ count: 2 }));
      case 'GET /api/forms/9/records/at/1':
        return Promise.resolve(Response.json(recordAt(1)));
      case 'GET /api/forms/9/records/at/2':
        return loadNext(request);
      case 'POST /api/forms/9/checkcode/field-event':
        return postEvent(request);
      case 'POST /api/forms/9/records':
      case 'PUT /api/forms/9/records/record-1':
      case 'PUT /api/forms/9/records/record-2':
        return write(request);
      default:
        return Promise.reject(new Error(`Unexpected request: ${route}`));
    }
  };
  configureApi({ baseUrl: 'http://editor.test', fetch });

  function EditorWithSession({ showEditor = true }: { showEditor?: boolean }): JSX.Element {
    const session = useRecordSession(editorDefinition);
    const headingRef = useRef<HTMLHeadingElement>(null);
    const content = (
      <>
        <h1 ref={headingRef} tabIndex={-1}>{editorDefinition.name}</h1>
        <button onClick={session.actions.next}>Next</button>
        {showEditor ? (
          <EditorWithFieldEvents
            definition={editorDefinition}
            {...session}
            onRequestDelete={() => undefined}
            returnFocusRef={headingRef}
          />
        ) : null}
      </>
    );
    return withStickyBars ? <main className="workspace"><header className="top-bar" />{content}</main> : content;
  }

  const view = render(<EditorWithSession />);
  return { postEvent, loadNext, write, unmountEditorHost: () => view.rerender(<EditorWithSession showEditor={false} />) };
}

describe('record editor', () => {
  async function mockFieldGeometry(name: string, labelTop: number, fieldHeight: number, controlHeight = 44) {
    const { postEvent } = mountFieldEventEditor(definition, true);
    await screen.findByDisplayValue('Stored 1');
    const control = screen.getByLabelText(name);
    const field = control.closest('.field');
    const label = field?.querySelector('label.field-label, legend');
    const header = document.querySelector('.top-bar');
    const footer = screen.getByRole('button', { name: 'Save' }).closest('.action-bar');
    if (!field || !label || !header || !footer) {
      throw new Error('Expected a labelled field and both sticky bars.');
    }

    // jsdom has no layout. Move the prompt, wrapper and control together when native scrolling settles.
    vi.stubGlobal('innerHeight', 200);
    vi.spyOn(header, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 320, 53));
    vi.spyOn(footer, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 147, 320, 53));
    const fieldRect = vi.spyOn(field, 'getBoundingClientRect');
    const labelRect = vi.spyOn(label, 'getBoundingClientRect');
    const controlRect = vi.spyOn(control, 'getBoundingClientRect');
    function setRects(top: number, height: number, inputHeight: number, fieldTop = top): void {
      fieldRect.mockReturnValue(new DOMRect(20, fieldTop, 280, height));
      labelRect.mockReturnValue(new DOMRect(20, top, 280, 24));
      controlRect.mockReturnValue(new DOMRect(20, top + 28, 280, inputHeight));
    }
    setRects(labelTop, fieldHeight, controlHeight);
    Object.assign(control.style, { outlineStyle: 'solid', outlineWidth: '2px', outlineOffset: '2px' });
    const scrollBy = vi.spyOn(window, 'scrollBy').mockImplementation(() => undefined);
    vi.useFakeTimers({ toFake: ['requestAnimationFrame', 'cancelAnimationFrame', 'performance'] });

    await act(async () => {
      control.focus();
      vi.advanceTimersByTime(20);
    });
    return { control, setRects, scrollBy, postEvent };
  }

  it.each([
    { scenario: 'only the label is under the top bar', name: 'Alpha text', labelTop: 40, fieldHeight: 72, controlHeight: 44, delta: -13 },
    { scenario: 'the ring crosses the action bar', name: 'Alpha text', labelTop: 72, fieldHeight: 72, controlHeight: 44, delta: 1 },
    { scenario: 'the whole field does not fit', name: 'Notes', labelTop: 32, fieldHeight: 128, controlHeight: 80, delta: -21 },
    { scenario: 'the field already fits', name: 'Alpha text', labelTop: 60, fieldHeight: 72, controlHeight: 44, delta: 0 },
  ])('reveals the focused field when $scenario', async ({ name, labelTop, fieldHeight, controlHeight, delta }) => {
    try {
      const { control, scrollBy, postEvent } = await mockFieldGeometry(name, labelTop, fieldHeight, controlHeight);
      expect(scrollBy.mock.calls).toEqual(delta === 0 ? [] : [[{ top: delta, behavior: 'instant' }]]);
      expect(document.activeElement).toBe(control);
      expect(postEvent).toHaveBeenCalledTimes(1);
    } finally {
      vi.restoreAllMocks();
      vi.unstubAllGlobals();
    }
  });

  it.each([
    { scenario: 'only the label is covered after PageDown, with room to reveal', key: 'PageDown', endY: 260, labelTop: 29, delta: -24 },
    { scenario: 'only the label is covered after PageDown, but revealing would return to the start', key: 'PageDown', endY: 224, labelTop: 29, delta: 105 },
    { scenario: 'only the label is covered after PageUp', key: 'PageUp', endY: 140, labelTop: 29, delta: -24 },
    { scenario: 'the legend extends behind the top bar outside its wrapper', name: 'Zero', key: 'PageDown', endY: 260, labelTop: 49, fieldTop: 53, delta: -4 },
    { scenario: 'only a sliver clears the top bar', key: 'PageDown', endY: 280, labelTop: -15, delta: -68 },
    { scenario: 'revealing the sliver would return to the start', key: 'PageDown', endY: 268, labelTop: -15, delta: 61 },
    { scenario: 'the ring is wholly behind the action bar', key: 'PageUp', endY: 140, labelTop: 123, delta: 52 },
    { scenario: 'revealing from behind the action bar would undo PageUp', key: 'PageUp', endY: 170, labelTop: 123, delta: -77 },
    { scenario: 'only the ring crosses the action bar', key: 'PageUp', endY: 140, labelTop: 72, delta: 1 },
    { scenario: 'only the field wrapper crosses the action bar', key: 'PageUp', endY: 140, labelTop: 68, fieldHeight: 84, delta: 5 },
    { scenario: 'the label intersects the viewport but the ring is below it', key: 'PageUp', endY: 80, labelTop: 180, delta: 109 },
    { scenario: 'rounding a top reveal would clip the ring at the action bar', key: 'PageDown', endY: 260, labelTop: 52.75, controlHeight: 62, delta: 147 },
    { scenario: 'rounding a bottom reveal would clip the label at the top bar', key: 'PageUp', endY: 140, labelTop: 53.5, controlHeight: 62, delta: -147 },
    { scenario: 'the field already clears both bars', key: 'PageDown', endY: 260, labelTop: 53, delta: 0 },
    { scenario: 'the field is entirely outside the viewport', key: 'PageDown', endY: 260, labelTop: -76, delta: 0 },
    { scenario: 'an oversized field has a partially visible control', name: 'Notes', key: 'PageDown', endY: 260, labelTop: -15, controlHeight: 96, delta: 0 },
    { scenario: 'an oversized field has only its label covered', name: 'Notes', key: 'PageDown', endY: 260, labelTop: 29, fieldHeight: 128, delta: 0 },
    { scenario: 'an oversized field can reveal its wholly covered control', name: 'Notes', key: 'PageDown', endY: 380, labelTop: -94, controlHeight: 112, delta: -147 },
    { scenario: 'an oversized field cannot reveal without undoing PageDown', name: 'Notes', key: 'PageDown', endY: 260, labelTop: -94, controlHeight: 112, delta: 50 },
    { scenario: 'a select handles the key without document scrolling', name: 'Pick', key: 'PageDown', endY: 200, labelTop: 29, delta: 0 },
    { scenario: 'a textarea key does not raise document scrollend', name: 'Notes', key: 'PageDown', endY: 260, labelTop: 29, delta: -24, fallback: true },
    { scenario: 'an ancestor cancels the key', key: 'PageDown', endY: 260, labelTop: 29, delta: 0, prevent: true },
  ])('corrects native paging only as needed when $scenario', async ({
    name, key, endY, labelTop, fieldTop, controlHeight = 44, fieldHeight = 28 + controlHeight, delta, prevent, fallback,
  }) => {
    try {
      const { control, setRects, scrollBy, postEvent } = await mockFieldGeometry(name ?? 'Alpha text', 60, 72);
      vi.stubGlobal('scrollY', 200);
      if (prevent) {
        document.addEventListener('keydown', (event) => event.preventDefault(), { once: true });
      }
      expect(fireEvent.keyDown(control, { key })).toBe(!prevent);
      vi.stubGlobal('scrollY', endY);
      setRects(labelTop, fieldHeight, controlHeight, fieldTop);
      expect(scrollBy).not.toHaveBeenCalled();

      if (fallback || endY === 200) {
        vi.advanceTimersByTime(160);
      } else {
        document.dispatchEvent(new Event('scrollend'));
      }
      expect(scrollBy.mock.calls).toEqual(delta === 0 ? [] : [[{ top: delta, behavior: 'instant' }]]);
      expect(document.activeElement).toBe(control);
      expect(postEvent).toHaveBeenCalledTimes(1);
    } finally {
      vi.restoreAllMocks();
      vi.unstubAllGlobals();
    }
  });

  it.each([
    {
      outcome: 'a failed call',
      reply: () => Promise.resolve(Response.json({ code: 'internal_error', detail: 'The field event failed.' }, {
        status: 500, headers: { 'Content-Type': 'application/problem+json' },
      })),
      message: 'Check code could not run: The field event failed.',
    },
    {
      outcome: 'a runtime diagnostic',
      reply: () => Promise.resolve(fieldEventReply({
        diagnostics: [{ severity: 'error', form: 'Synthetic', line: 4, command: 'ASSIGN', message: 'Invalid value' }],
      })),
      message: 'Check code error (line 4): Invalid value',
    },
  ])('shows $outcome in the action bar and dismisses it without taking field focus', async ({ reply, message }) => {
    const { postEvent } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    postEvent.mockImplementationOnce(reply);
    act(() => alpha.focus());

    const notice = await screen.findByRole('alert');
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    const dismiss = screen.getByRole('button', { name: 'Dismiss' });
    expect(notice.textContent).toContain(message);
    expect(notice.closest('.action-bar')).toBe(save.parentElement);
    expect(save.disabled).toBe(false);
    expect(alpha.value).toBe('Stored 1');
    expect(fireEvent.mouseDown(dismiss, { button: 0 })).toBe(false);
    fireEvent.click(dismiss);

    expect(screen.queryByRole('alert')).toBeNull();
    expect(document.activeElement).toBe(alpha);
    expect(postEvent).toHaveBeenCalledTimes(1);
  });

  it('returns focus to the heading after sequential messages disable their opener', async () => {
    const { postEvent } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const heading = screen.getByRole('heading', { name: definition.name, level: 1 });
    const held = holdResponse();
    postEvent.mockReturnValueOnce(held.pending);

    act(() => { alpha.focus(); });
    expect(document.activeElement).toBe(alpha);
    await act(async () => {
      held.resolve(fieldEventReply({
        disabled: ['alpha'],
        dialogs: [{ message: 'First message', title: null }, { message: 'Second message', title: null }],
      }));
    });
    expect(alpha.disabled).toBe(true);
    expect(screen.getByText('First message')).toBeTruthy();
    const firstOk = screen.getByRole('button', { name: 'OK' });
    expect(document.activeElement).toBe(firstOk);

    fireEvent.click(firstOk);
    expect(screen.queryByText('First message')).toBeNull();
    expect(screen.getByText('Second message')).toBeTruthy();
    const secondOk = screen.getByRole('button', { name: 'OK' });
    expect(document.activeElement).toBe(secondOk);

    fireEvent.click(secondOk);
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(postEvent).toHaveBeenCalledTimes(1);
  });

  it.each([
    { position: 'under the growing bar', fieldBottom: 800, scroll: 59 },
    { position: 'above the growing bar', fieldBottom: 700, scroll: 0 },
  ])('keeps field focus $position when a failed field-event notice appears', async ({ fieldBottom, scroll }) => {
    const { postEvent } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const bar = screen.getByRole('button', { name: 'Save' }).closest('.action-bar');
    if (bar === null) {
      throw new Error('Expected the Save button to be in the action bar.');
    }

    // JSDOM has no layout or loaded spacing tokens. Keep the bar's bottom fixed as it grows upwards.
    const rootStyle = document.documentElement.style;
    rootStyle.setProperty('--space-4', '16px');
    const barRect = vi.spyOn(bar, 'getBoundingClientRect').mockImplementation(() => (
      bar.querySelector('.action-bar-notices') === null ? new DOMRect(0, 833, 1440, 67) : new DOMRect(0, 757, 1440, 143)
    ));
    const fieldRect = vi.spyOn(alpha, 'getBoundingClientRect').mockReturnValue(new DOMRect(20, fieldBottom - 44, 300, 44));
    const scrollBy = vi.spyOn(window, 'scrollBy').mockImplementation(() => undefined);
    postEvent.mockResolvedValueOnce(Response.json({ code: 'internal_error', detail: 'The field event failed.' }, {
      status: 500, headers: { 'Content-Type': 'application/problem+json' },
    }));

    try {
      act(() => alpha.focus());
      await screen.findByRole('alert');
      expect(document.activeElement).toBe(alpha);
      expect(scrollBy.mock.calls).toEqual(scroll > 0 ? [[{ top: scroll, behavior: 'instant' }]] : []);

      // Shrinking must not scroll, even if the still-focused field is too close to the new bar edge.
      fieldRect.mockReturnValue(new DOMRect(20, 780, 300, 44));
      scrollBy.mockClear();
      fireEvent.click(screen.getByRole('button', { name: 'Dismiss' }));
      expect(screen.queryByRole('alert')).toBeNull();
      expect(scrollBy).not.toHaveBeenCalled();
      expect(document.activeElement).toBe(alpha);
      expect(postEvent).toHaveBeenCalledTimes(1);
    } finally {
      scrollBy.mockRestore();
      fieldRect.mockRestore();
      barRect.mockRestore();
      rootStyle.removeProperty('--space-4');
    }
  });

  it.each([
    { activation: 'keyboard', detail: 0 },
    { activation: 'mouse', detail: 1 },
  ])('returns focus to the heading on $activation dismissal of a field-event notice', async ({ detail }) => {
    const { postEvent } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const heading = screen.getByRole('heading', { name: definition.name, level: 1 });
    postEvent.mockResolvedValueOnce(fieldEventReply({
      diagnostics: [{ severity: 'error', form: definition.name, line: 18, command: 'ASSIGN', message: 'Date required.' }],
    }));
    act(() => { alpha.focus(); });
    expect((await screen.findByRole('alert')).textContent).toContain('Check code error (line 18): Date required.');

    const dismiss = screen.getByRole('button', { name: 'Dismiss' });
    dismiss.focus();
    expect(document.activeElement).toBe(dismiss);
    // jsdom does not synthesize a button click on Enter; keyboard-generated clicks have detail 0.
    if (detail === 0) {
      fireEvent.keyDown(dismiss, { key: 'Enter' });
    }
    fireEvent.click(dismiss, { detail });
    expect(screen.queryByRole('button', { name: 'Dismiss' })).toBeNull();
    expect(document.activeElement).toBe(heading);
  });

  it.each<{ spec: FieldOverrides; draft: string; corrected: string; message: string }>([
    {
      spec: { name: 'Age', fieldType: 'number', validation: { lower: 0, upper: 120 } },
      draft: '121', corrected: '120',
      message: 'Value is not in the given range. Minimum Range: 0  Maximum Range: 120',
    },
    {
      spec: { name: 'FeverTemp', fieldType: 'number', validation: { lower: 80, upper: 110 } },
      draft: '111', corrected: '110',
      message: 'Value is not in the given range. Minimum Range: 80  Maximum Range: 110',
    },
    {
      spec: { name: 'Phone', fieldType: 'text', validation: { pattern: '###-###-####' } },
      draft: '5551234567', corrected: '555-123-4567',
      message: 'Phone must match the pattern ###-###-####.',
    },
    {
      spec: {
        name: 'OnsetDate', fieldType: 'date',
        validation: { lower: '2011-01-15', upper: '2012-12-31', pattern: 'MM-DD-YYYY' },
      },
      draft: '2011-01-01', corrected: '2011-05-04',
      message: 'Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012',
    },
  ])('shows the error under $spec.name on blur without sending FieldAfter', async ({ spec, draft, corrected, message }) => {
    const editorDefinition = { ...definition, pages: [{ ...page1, fields: [fixtureField('alpha'), field(spec)] }] };
    const { postEvent, write } = mountFieldEventEditor(editorDefinition);
    await screen.findByDisplayValue('Stored 1');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    const control = asInput(screen.getByLabelText(spec.name));
    const editor = screen.getByTestId('record-editor');

    fireEvent.focus(control);
    await waitFor(() => expect(editor.getAttribute('data-field-events')).toBe('idle'));
    expect(postEvent).toHaveBeenCalledTimes(1);
    expect(await postEvent.mock.calls[0][0].clone().json()).toMatchObject({ event: 'FieldBefore', fieldName: spec.name });
    fireEvent.change(control, { target: { value: draft } });
    expect(control.getAttribute('aria-invalid')).toBeNull();

    await act(async () => { fireEvent.blur(control); });

    const error = document.getElementById(control.getAttribute('aria-describedby') ?? '');
    expect(control.getAttribute('aria-invalid')).toBe('true');
    expect(error?.textContent).toBe(message);
    expect(control.closest('.field--invalid')?.querySelector('.field-errors')?.contains(error)).toBe(true);
    expect(postEvent).toHaveBeenCalledTimes(1);
    expect(editor.getAttribute('data-field-events')).toBe('idle');
    expect(screen.queryByRole('alert')).toBeNull();

    const save = screen.getByRole('button', { name: 'Save' });
    await act(async () => { fireEvent.click(save); });
    const firstAlert = screen.getByRole('alert');
    expect(firstAlert.textContent).toBe(`Fix 1 field: ${spec.name} (${message})`);
    expect(control.getAttribute('aria-invalid')).toBe('true');

    await act(async () => { fireEvent.click(save); });
    const secondAlert = screen.getByRole('alert');
    expect(secondAlert.textContent).toBe(firstAlert.textContent);
    expect(secondAlert).not.toBe(firstAlert);
    expect(firstAlert.isConnected).toBe(false);
    expect(write).not.toHaveBeenCalled();

    fireEvent.change(control, { target: { value: corrected } });
    expect(control.getAttribute('aria-invalid')).toBeNull();
    expect(screen.queryByText(message)).toBeNull();
    expect(screen.queryByRole('alert')).toBeNull();

    fireEvent.change(control, { target: { value: draft } });
    fireEvent.blur(control);
    expect(control.getAttribute('aria-invalid')).toBe('true');
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('keeps inline blur feedback for a newer draft after a pending PUT succeeds', async () => {
    const age = field({ name: 'Age', fieldType: 'number', validation: { lower: 0, upper: 120 } });
    const editorDefinition = { ...definition, pages: [{ ...page1, fields: [fixtureField('alpha'), age] }] };
    const { write } = mountFieldEventEditor(editorDefinition);
    const alpha = await screen.findByDisplayValue('Stored 1');
    const control = asInput(screen.getByLabelText('Age'));
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    const held = holdResponse();
    write.mockReturnValueOnce(held.pending);
    fireEvent.change(alpha, { target: { value: 'Saved text' } });
    fireEvent.click(save);
    await waitFor(() => expect(write).toHaveBeenCalledTimes(1));
    const request = write.mock.calls[0][0];
    expect(request.method).toBe('PUT');
    expect(await request.clone().json()).toEqual({ values: { alpha: 'Saved text' } });
    expect(save.disabled).toBe(true);
    expect(control.disabled).toBe(false);

    fireEvent.change(control, { target: { value: '121' } });
    fireEvent.blur(control);
    const message = 'Value is not in the given range. Minimum Range: 0  Maximum Range: 120';
    expect(control.getAttribute('aria-invalid')).toBe('true');
    expect(control.closest('.field')?.querySelector('.field-error')?.textContent).toBe(message);

    const record: RecordDto = {
      globalRecordId: 'record-1', uniqueKey: 1, recStatus: 1, position: 1, count: 2,
      values: { alpha: 'Saved text', Age: null },
    };
    await act(async () => { held.resolve(Response.json(record)); });

    expect(save.disabled).toBe(false);
    expect(control.value).toBe('121');
    expect(control.getAttribute('aria-invalid')).toBe('true');
    const error = document.getElementById(control.getAttribute('aria-describedby') ?? '');
    expect(error?.textContent).toBe(message);
    expect(control.closest('.field--invalid')?.querySelector('.field-errors')?.contains(error)).toBe(true);
  });

  it('aborts a field event at the deadline and saves after the remaining event applies', async () => {
    const { postEvent, write } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    const editor = screen.getByTestId('record-editor');
    const first = holdResponse();
    const second = holdResponse();
    const timeoutNotice = 'Check code did not respond in time.';
    postEvent.mockReturnValueOnce(first.pending).mockReturnValueOnce(second.pending);
    vi.useFakeTimers();

    fireEvent.change(alpha, { target: { value: 'Edited' } });
    fireEvent.focus(alpha);
    fireEvent.blur(alpha);
    fireEvent.click(save);
    await act(async () => vi.advanceTimersByTimeAsync(34_999));
    expect(postEvent).toHaveBeenCalledTimes(1);
    expect(postEvent.mock.calls[0][0].signal.aborted).toBe(false);
    expect(screen.queryByText(timeoutNotice)).toBeNull();
    expect(editor.getAttribute('data-field-events')).toBe('busy');
    expect(write).not.toHaveBeenCalled();

    await act(async () => vi.advanceTimersByTimeAsync(1));
    expect(postEvent.mock.calls[0][0].signal.aborted).toBe(true);
    expect(postEvent).toHaveBeenCalledTimes(2);
    expect(screen.getByText(timeoutNotice)).toBeTruthy();
    expect(editor.getAttribute('data-field-events')).toBe('busy');
    expect(write).not.toHaveBeenCalled();

    await act(async () => { second.resolve(fieldEventReply({ assigned: { notes: 'From second event' } })); });
    expect(screen.queryByText(timeoutNotice)).toBeNull();
    expect(editor.getAttribute('data-field-events')).toBe('idle');
    expect(write).toHaveBeenCalledTimes(1);
    expect(await write.mock.calls[0][0].clone().json()).toEqual({
      values: { alpha: 'Edited', notes: 'From second event' },
    });
  });

  it('saves effects from another event queued while Save was waiting', async () => {
    const { postEvent, write } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const first = holdResponse();
    const second = holdResponse();
    postEvent.mockReturnValueOnce(first.pending).mockReturnValueOnce(second.pending);

    fireEvent.focus(alpha);
    await waitFor(() => expect(postEvent).toHaveBeenCalledTimes(1));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    fireEvent.blur(alpha);

    await act(async () => { first.resolve(fieldEventReply({ assigned: { alpha: 'First effect' } })); });
    expect(postEvent).toHaveBeenCalledTimes(2);
    expect(await postEvent.mock.calls[1][0].json()).toMatchObject({
      event: 'FieldAfter', values: { alpha: 'First effect' },
    });
    expect(write).not.toHaveBeenCalled();

    await act(async () => { second.resolve(fieldEventReply({ assigned: { alpha: 'Second effect' } })); });
    expect(write).toHaveBeenCalledTimes(1);
    expect(await write.mock.calls[0][0].json()).toEqual({ values: { alpha: 'Second effect' } });
  });

  it.each(['New', 'Next', 'unmount'] as const)('drops a waiting Save after %s', async (departure) => {
    const { postEvent, write, unmountEditorHost } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const held = holdResponse();
    postEvent.mockReturnValueOnce(held.pending);
    fireEvent.change(alpha, { target: { value: 'Do not save' } });
    fireEvent.focus(alpha);
    await waitFor(() => expect(postEvent).toHaveBeenCalledTimes(1));
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    fireEvent.click(save);
    expect(save.disabled).toBe(true);
    expect(write).not.toHaveBeenCalled();

    if (departure === 'unmount') {
      unmountEditorHost();
      expect(screen.queryByTestId('record-editor')).toBeNull();
    } else {
      fireEvent.click(screen.getByRole('button', { name: departure }));
      await waitFor(() => expect(alpha.value).toBe(departure === 'Next' ? 'Stored 2' : ''));
      await waitFor(() => expect(save.disabled).toBe(false));
      fireEvent.change(alpha, { target: { value: 'Different draft' } });
    }

    expect(postEvent.mock.calls[0][0].signal.aborted).toBe(true);
    await act(async () => { held.resolve(fieldEventReply({ assigned: { alpha: 'Late effect' } })); });
    expect(write).not.toHaveBeenCalled();
    if (departure !== 'unmount') {
      expect(alpha.value).toBe('Different draft');
    }
  });

  it('disables Save while an intent drains and writes only once on repeated clicks', async () => {
    const { postEvent, write } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const held = holdResponse();
    postEvent.mockReturnValueOnce(held.pending);
    fireEvent.focus(alpha);
    await waitFor(() => expect(postEvent).toHaveBeenCalledTimes(1));
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });

    act(() => {
      // The ref guard also handles a second click before React commits the disabled flag.
      save.click();
      save.click();
    });
    expect(save.disabled).toBe(true);
    expect(write).not.toHaveBeenCalled();

    await act(async () => { held.resolve(fieldEventReply({ assigned: { alpha: 'From check code' } })); });
    await waitFor(() => expect(save.disabled).toBe(false));
    expect(write).toHaveBeenCalledTimes(1);
    expect(await write.mock.calls[0][0].json()).toEqual({ values: { alpha: 'From check code' } });
  });

  it.each([
    { transition: 'loading the next record', reason: 'loading' },
    { transition: 'receiving a deleted conflict', reason: 'deleted' },
  ] as const)('drops held field effects and aborts transport after $transition', async ({ reason }) => {
    const { postEvent, loadNext, write } = mountFieldEventEditor();
    const alpha = asInput(await screen.findByDisplayValue('Stored 1'));
    const held = holdResponse();
    const transition = holdResponse();
    postEvent.mockReturnValueOnce(held.pending);

    if (reason === 'loading') {
      loadNext.mockReturnValueOnce(transition.pending);
    } else {
      write.mockReturnValueOnce(transition.pending);
      fireEvent.change(alpha, { target: { value: 'Edited' } });
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(write).toHaveBeenCalledTimes(1));
    }

    fireEvent.focus(alpha);
    await waitFor(() => expect(postEvent).toHaveBeenCalledTimes(1));
    if (reason === 'loading') {
      fireEvent.click(screen.getByRole('button', { name: 'Next' }));
      await waitFor(() => expect(loadNext).toHaveBeenCalledTimes(1));
      expect(screen.getByText('Loading record…')).toBeTruthy();
    } else {
      await act(async () => {
        transition.resolve(Response.json({ code: 'record_deleted', detail: 'Already deleted.' }, {
          status: 409, headers: { 'Content-Type': 'application/problem+json' },
        }));
      });
      expect(screen.getByText('Deleted')).toBeTruthy();
    }

    expect(postEvent.mock.calls[0][0].signal.aborted).toBe(true);
    await act(async () => {
      held.resolve(fieldEventReply({
        assigned: { alpha: 'From old session' },
        disabled: ['alpha'],
        dialogs: [{ message: 'From old session', title: null }],
        diagnostics: [{ severity: 'error', form: 'Synthetic', line: null, command: 'ASSIGN', message: 'Late error' }],
      }));
    });
    expect(alpha.value).toBe(reason === 'loading' ? 'Stored 1' : 'Edited');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByText('Check code error: Late error')).toBeNull();
    expect(screen.getByTestId('record-editor').getAttribute('data-field-events')).toBe('idle');
  });

  it.each([
    {
      scope: 'one page',
      pages: [page1],
      edits: [{ label: 'Gamma number', value: 'abc' }],
      expected: 'Fix 1 field: Gamma number (Please enter a valid number.)',
    },
    {
      scope: 'multiple pages',
      pages: [page1, { ...page2, fields: [field({ name: 'Zip', fieldType: 'number', pageId: 2, tabIndex: 1 })] }],
      edits: [{ label: 'Phone', value: 'bad' }, { label: 'Gamma number', value: 'abc' }],
      expected: 'Fix 3 fields: Page One: Gamma number (Please enter a valid number.), '
        + 'Phone (Phone must match the pattern ###-###-####.); Zip (Please enter a valid number.)',
    },
  ])('reports every locally blocked field in rendered order across $scope', async ({ pages, edits, expected }) => {
    const { write } = mountFieldEventEditor({ ...definition, pages });
    await screen.findByDisplayValue('Stored 1');
    fireEvent.click(screen.getByRole('button', { name: 'New' }));
    for (const { label, value } of edits) {
      fireEvent.change(screen.getByLabelText(label), { target: { value } });
    }
    if (pages.length > 1) {
      fireEvent.click(screen.getByRole('tab', { name: 'Page Two' }));
      fireEvent.change(screen.getByLabelText('Zip'), { target: { value: 'bad' } });
    }
    expect(screen.queryByRole('alert')).toBeNull();

    const save = screen.getByRole('button', { name: 'Save' });
    save.focus();
    fireEvent.click(save);

    const summary = await screen.findByRole('alert');
    const feedback = screen.getByRole('region', { name: 'Record feedback' });
    expect(feedback.classList.contains('action-bar-feedback')).toBe(true);
    expect(feedback.tabIndex).toBe(0);
    expect(feedback.contains(summary)).toBe(true);
    expect(feedback.contains(save)).toBe(false);
    expect(summary.closest('.action-bar')).toBe(save.parentElement);
    expect(summary.textContent).toBe(expected);
    expect(write).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(save);
  });

  it.each([
    { source: 'local', draft: 'xx', message: 'Later field must match the pattern ##.', writes: 0 },
    { source: 'server', draft: '22', message: 'The server rejected the later field.', writes: 1 },
  ])('announces $source save errors on other pages and reveals them without focusing a field', async ({
    source, draft, message, writes,
  }) => {
    const validation = { pattern: '##' };
    const editorDefinition: FormDefinition = {
      ...definition,
      pages: [
        page1,
        {
          ...page2,
          fields: [
            field({ name: 'later', fieldType: 'text', prompt: 'Later field', pageId: 2, validation }),
            field({ name: 'NoPrompt', fieldType: 'text', pageId: 2, validation }),
          ],
        },
        {
          pageId: 3,
          name: 'Page Three',
          position: 3,
          fields: [field({ name: 'final', fieldType: 'text', prompt: 'Final field', pageId: 3, validation })],
        },
      ],
    };
    const record: RecordDto = {
      globalRecordId: 'record-1', uniqueKey: 1, recStatus: 1, position: 1, count: 1,
      values: initialSessionState(editorDefinition).drafts,
    };
    const transport = vi.fn<FetchLike>().mockImplementation((request) => {
      const route = `${request.method} ${new URL(request.url).pathname}`;
      switch (route) {
        case 'GET /api/forms/9/records/count':
          return Promise.resolve(Response.json({ count: 1 }));
        case 'GET /api/forms/9/records/at/1':
          return Promise.resolve(Response.json(record));
        case 'PUT /api/forms/9/records/record-1':
          return Promise.resolve(Response.json({
            type: 'about:blank', title: 'Validation failed', status: 400, detail: 'Review the invalid fields.',
            code: 'validation_failed',
            errors: { later: [message], NoPrompt: ['Invalid entry.'], final: ['Invalid final entry.'] },
          }, { status: 400, headers: { 'Content-Type': 'application/problem+json' } }));
        default:
          return Promise.reject(new Error(`Unexpected request: ${route}`));
      }
    });
    configureApi({ baseUrl: 'http://editor.test', fetch: transport });

    function EditorWithSession(): JSX.Element {
      const session = useRecordSession(editorDefinition);
      return <EditorWithFieldEvents definition={editorDefinition} {...session} onRequestDelete={vi.fn()} />;
    }

    render(<EditorWithSession />);
    const save = screen.getByRole<HTMLButtonElement>('button', { name: 'Save' });
    await waitFor(() => expect(save.disabled).toBe(false));
    const selectTab = (name: string): void => {
      fireEvent.click(screen.getByRole('tab', { name }));
    };
    selectTab('Page Two');
    for (const label of ['Later field', 'NoPrompt']) {
      fireEvent.change(screen.getByLabelText(label), { target: { value: draft } });
    }
    selectTab('Page Three');
    fireEvent.change(screen.getByLabelText('Final field'), { target: { value: draft } });
    selectTab('Page One');
    expect(screen.queryByRole('alert')).toBeNull();
    fireEvent.click(save);

    const summary = await screen.findByRole('alert');
    const noPrompt = source === 'local' ? 'NoPrompt must match the pattern ##.' : 'Invalid entry.';
    const final = source === 'local' ? 'Final field must match the pattern ##.' : 'Invalid final entry.';
    expect(summary.textContent).toContain(
      `Fix 3 fields: Page Two: Later field (${message}), NoPrompt (${noPrompt}); Page Three: Final field (${final})`,
    );
    expect(screen.queryByLabelText('Later field')).toBeNull();
    expect(transport.mock.calls.filter(([request]) => request.method === 'PUT')).toHaveLength(writes);

    const reveal = screen.getByRole('button', { name: 'Show Page Two' });
    reveal.focus();
    fireEvent.click(reveal);
    const selectedTab = screen.getByRole('tab', { name: 'Page Two' });
    expect(selectedTab.getAttribute('aria-selected')).toBe('true');
    expect(document.activeElement).toBe(selectedTab);
    expect(screen.getByTestId('record-editor').getAttribute('data-field-events')).toBe('idle');
    expect(screen.queryByRole('button', { name: 'Show Page Two' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Show Page Three' })).toBeTruthy();
    expect(screen.getByRole('alert').textContent).not.toContain('Page Two');

    const input = asInput(screen.getByLabelText('Later field'));
    expect(input.value).toBe(draft);
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(document.getElementById(input.getAttribute('aria-describedby') ?? '')?.textContent).toBe(message);
  });

  it.each([
    { name: 'the initial load', shown: 'none', busy: 'loading', editable: false },
    { name: 'a failed initial load', shown: 'none', busy: null, editable: false },
    { name: 'a pending move or open', shown: 'record', busy: 'loading', editable: false },
    { name: 'a load from New', shown: 'new', busy: 'loading', editable: false },
    { name: 'a pending delete', shown: 'record', busy: 'deleting', editable: false },
    { name: 'an idle record', shown: 'record', busy: null, editable: true },
    { name: 'an idle New draft', shown: 'new', busy: null, editable: true },
    { name: 'a pending save', shown: 'record', busy: 'saving', editable: true },
    { name: 'a pending check', shown: 'new', busy: 'checking', editable: true },
    { name: 'a loaded deleted record', shown: 'deleted', busy: null, editable: false },
    { name: 'a record rejected as deleted', shown: 'conflict', busy: null, editable: false },
  ] as const)('keeps fields and the loading status correct for $name', ({ shown, busy, editable }) => {
    const initial = initialSessionState(definition);
    const record: RecordDto = {
      globalRecordId: 'record-1',
      uniqueKey: 1,
      recStatus: 1,
      position: 1,
      count: 1,
      values: { ...initial.drafts, alpha: 'Stored value' },
    };
    const loaded: RecordSessionState = {
      ...initial,
      record,
      position: 1,
      count: 1,
      busy: null,
      drafts: record.values,
      fieldStates: { locked: 'enabled', notes: 'disabled' },
    };
    const showRecord = shown !== 'none' && shown !== 'new';
    const deleted = shown === 'deleted' || shown === 'conflict';
    const state: RecordSessionState = {
      ...(showRecord ? loaded : { ...initial, fieldStates: loaded.fieldStates }),
      record: shown === 'deleted' ? { ...record, recStatus: 0 } : showRecord ? record : null,
      position: shown === 'new' ? 'new' : showRecord ? 1 : null,
      deletedConflict: shown === 'conflict',
      busy,
    };
    const command = vi.fn<() => void>();
    const request = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);
    const edit = vi.fn<RecordSessionActions['edit']>();
    const actions: RecordSessionActions = {
      first: command,
      previous: command,
      next: command,
      last: command,
      goTo: command,
      newRecord: command,
      edit,
      checkField: command,
      save: request,
      remove: request,
      open: request,
      setIncludeDeleted: command,
      retry: request,
      checkAgain: request,
      saveAsNew: request,
      patchFields: command,
      dismissNotice: command,
    };
    const tree = (session: RecordSessionState) => (
      <EditorWithFieldEvents definition={definition} state={session} actions={actions} onRequestDelete={command} />
    );
    const view = render(tree(loaded));
    const status = screen.getByRole('status');
    const tab = screen.getByRole('tab', { name: 'Page One' });
    tab.focus();
    view.rerender(tree(state));

    expect(screen.getByRole('status')).toBe(status);
    expect(status.textContent).toBe(busy === 'loading' ? 'Loading record…' : '');
    expect(status.className).toBe(busy === 'loading' ? 'record-load-status' : 'visually-hidden');
    expect(document.activeElement).toBe(tab);
    const controls = screen.getByRole('tabpanel').querySelectorAll('input, select, textarea');
    const alwaysDisabled: readonly Element[] = [screen.getByLabelText('Locked'), screen.getByLabelText('Notes')];
    expect(controls).toHaveLength(13);
    for (const control of controls) {
      expect(isControlDisabled(control)).toBe(!editable || alwaysDisabled.includes(control));
    }
    expect(screen.queryByText('Deleted') !== null).toBe(deleted);
    if (deleted) {
      expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Save' }).disabled).toBe(true);
      expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Delete' }).disabled).toBe(true);
    }
    if (editable) {
      fireEvent.change(screen.getByLabelText('Alpha text'), { target: { value: 'Edited value' } });
      expect(edit).toHaveBeenCalledWith('alpha', 'Edited value');
    }
  });
});

it('names the first legal-values option without changing its empty value', () => {
  renderForm({ drafts: { pick: 'Blue' } });

  const pick = screen.getByRole('combobox', { name: 'Pick' });
  const emptyChoice = screen.getByRole('option', { name: 'No selection' });
  expect(pick.querySelector('option')).toBe(emptyChoice);
  expect(emptyChoice.getAttribute('value')).toBe('');
  expect(emptyChoice.textContent).toBe('No selection');
});

describe('field error announcements', () => {
  it('keeps one polite live region mounted across validation updates', () => {
    const page = { ...page1, fields: [fixtureField('alpha')] };
    const props = { page, drafts: { alpha: 'Pending edit' }, isDisabled: () => false, onChange: vi.fn() };
    const { container, rerender } = render(<PageFields {...props} errors={{}} />);
    const input = asInput(screen.getByLabelText('Alpha text'));
    const region = container.querySelector('div.field-errors');
    if (region === null) {
      throw new Error('Expected a persistent field error region.');
    }

    expect(region.getAttribute('aria-live')).toBe('polite');
    expect(region.hasAttribute('role')).toBe(false);
    expect(region.hasAttribute('aria-atomic')).toBe(false);
    expect(region.childNodes).toHaveLength(0);
    expect(input.getAttribute('aria-describedby')).toBeNull();

    const messages = ['First validation message', 'Second validation message'];
    rerender(<PageFields {...props} errors={{ alpha: messages }} />);

    expect(container.querySelectorAll('[aria-live]')).toHaveLength(1);
    expect(container.querySelector('[aria-live]')).toBe(region);
    const paragraphs = Array.from(region.querySelectorAll('p.field-error'));
    const ids = [`${input.id}-error-0`, `${input.id}-error-1`];
    expect(paragraphs.map((paragraph) => paragraph.id)).toEqual(ids);
    expect(paragraphs.map((paragraph) => paragraph.textContent)).toEqual(messages);
    expect(input.getAttribute('aria-describedby')).toBe(ids.join(' '));
    expect(input.value).toBe('Pending edit');
    for (const message of messages) {
      expect(screen.getAllByText(message)).toHaveLength(1);
    }

    rerender(<PageFields {...props} errors={{}} />);

    expect(container.querySelector('div.field-errors')).toBe(region);
    expect(region.childNodes).toHaveLength(0);
    expect(input.getAttribute('aria-describedby')).toBeNull();
  });

  it('does not render a live region for labels or unsupported fields', () => {
    const page = { ...page1, fields: [fixtureField('intro'), fixtureField('image')] };
    const { container } = render(
      <PageFields page={page} drafts={{}} errors={{}} isDisabled={() => false} onChange={vi.fn()} />,
    );

    expect(screen.getByRole('heading', { name: 'Introduction' })).toBeTruthy();
    expect(screen.getByText('Unsupported field: Image')).toBeTruthy();
    expect(container.querySelector('[aria-live], [role="status"], [role="alert"]')).toBeNull();
  });
});

describe('form renderer edit and static control coverage', () => {
  it('reports multiline text with its newline and trailing spaces unchanged', () => {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ onChange });

    const value = 'Line one\nLine two  ';
    fireEvent.change(screen.getByLabelText('Notes'), { target: { value } });
    expect(onChange).toHaveBeenCalledWith(fixtureField('notes'), value);
  });

  it.each([
    { action: 'setting', initialDraft: null, value: '2012-05-01', expectedDraft: '2012-05-01' },
    { action: 'clearing', initialDraft: '2012-03-04', value: '', expectedDraft: null },
  ])('reports $action a date field to onChange', ({ initialDraft, value, expectedDraft }) => {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ drafts: { when: initialDraft }, onChange });

    const when = asInput(screen.getByLabelText('When'));
    expect(when.value).toBe(initialDraft ?? '');
    fireEvent.change(when, { target: { value } });
    expect(onChange).toHaveBeenCalledWith(fixtureField('when'), expectedDraft);
  });

  it('reports selecting the second radio from an empty draft as option 1', () => {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ drafts: { choice: null }, onChange });

    const one = asInput(screen.getByRole('radio', { name: 'One' }));
    expect(one.checked).toBe(false);
    fireEvent.click(one);
    expect(onChange).toHaveBeenCalledWith(fixtureField('choice'), 1);
  });

  it('reports clearing a legal-values selection as null', () => {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderForm({ drafts: { pick: 'Blue' }, onChange });

    const pick = asSelect(screen.getByRole('combobox', { name: 'Pick' }));
    expect(pick.value).toBe('Blue');
    fireEvent.change(pick, { target: { value: '' } });
    expect(onChange).toHaveBeenCalledWith(fixtureField('pick'), null);
  });

  it('uses the field name for the level-3 heading of a label with a null prompt', () => {
    const labelDefinition: FormDefinition = {
      viewId: 10,
      name: 'Label form',
      pages: [
        {
          pageId: 3,
          name: 'Label page',
          position: 1,
          fields: [field({ name: 'UntitledLabel', fieldType: 'label', prompt: null, pageId: 3 })],
        },
      ],
      gridColumns: [],
      unsupportedCheckCode: [],
    };
    render(
      <PageFields page={labelDefinition.pages[0]} drafts={{}} errors={{}} isDisabled={() => false} onChange={vi.fn()} />,
    );

    expect(screen.getByRole('heading', { level: 3, name: 'UntitledLabel' })).toBeTruthy();
  });

  it('keeps the unsupported placeholder out of the tab order and rejects focus', () => {
    renderForm();

    const placeholder = screen.getByText('Unsupported field: Image');
    expect(placeholder.hasAttribute('tabindex')).toBe(false);
    expect(placeholder.tabIndex).toBe(-1);

    const activeInput = screen.getByRole('textbox', { name: 'Alpha text' });
    activeInput.focus();
    expect(document.activeElement).toBe(activeInput);
    placeholder.focus();
    expect(document.activeElement).toBe(activeInput);
  });
});

describe('date control', () => {
  const invalidDateDraft = 'invalid-date';
  const dateField = fixtureField('when');
  const datePage = { ...page1, fields: [dateField] };

  function setBadInput(input: HTMLInputElement, badInput: boolean): void {
    Object.defineProperty(input, 'validity', { configurable: true, value: { badInput } });
  }

  function renderDate(draft: FieldDraft) {
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    const tree = (value: FieldDraft) => (
      <PageFields page={datePage} drafts={{ when: value }} errors={{}} isDisabled={() => false} onChange={onChange} />
    );
    const { rerender } = render(tree(draft));
    return {
      input: asInput(screen.getByLabelText('When')),
      onChange,
      showDraft: (next: FieldDraft) => rerender(tree(next)),
    };
  }

  it('reports an invalid draft when a complete date becomes partial', () => {
    const { input, onChange } = renderDate('2012-03-04');
    setBadInput(input, true);

    fireEvent.change(input, { target: { value: '' } });

    expect(onChange.mock.calls).toEqual([[dateField, invalidDateDraft]]);
    expect(validateField(dateField, datePage.name, invalidDateDraft)).toEqual({
      ok: false,
      messages: ['Please enter a valid date.'],
    });
  });

  it('reports a partial date on keyup without a change event', () => {
    const { input, onChange, showDraft } = renderDate(null);
    setBadInput(input, true);

    fireEvent.keyUp(input, { key: '5' });
    showDraft(invalidDateDraft);
    fireEvent.keyUp(input, { key: 'ArrowRight' });

    expect(onChange.mock.calls).toEqual([[dateField, invalidDateDraft]]);
  });

  it.each(['keyup', 'blur'])('reports null when the last segment is cleared before %s', (event) => {
    const { input, onChange, showDraft } = renderDate(null);
    setBadInput(input, true);
    fireEvent.keyUp(input, { key: '5' });
    showDraft(invalidDateDraft);
    setBadInput(input, false);

    if (event === 'keyup') {
      fireEvent.keyUp(input, { key: 'Backspace' });
    } else {
      fireEvent.blur(input);
    }

    expect(onChange.mock.calls).toEqual([[dateField, invalidDateDraft], [dateField, null]]);
  });

  it('keeps the invalid draft out of the native date value', () => {
    const { input } = renderDate(invalidDateDraft);

    expect(input.value).toBe('');
    expect(input.defaultValue).toBe('');
  });

  it('clears native bad input when an external draft becomes null', () => {
    const { input, onChange, showDraft } = renderDate(invalidDateDraft);
    setBadInput(input, true);
    const setValue = vi.spyOn(input, 'value', 'set');
    try {
      showDraft(null);

      expect(setValue).toHaveBeenCalledWith('');
      expect(onChange).not.toHaveBeenCalled();
    } finally {
      setValue.mockRestore();
    }
  });

  it.each(['change', 'blur'])('blocks FieldAfter and Save when a partial replacement is first reported by %s', async (event) => {
    const dateDefinition = { ...definition, pages: [datePage], gridColumns: ['when'] };
    const record: RecordDto = {
      globalRecordId: 'stored-record',
      uniqueKey: 1,
      recStatus: 1,
      position: 1,
      count: 1,
      values: { when: '2012-03-04' },
    };
    const fetch = vi
      .fn<(request: Request) => Promise<Response>>()
      .mockResolvedValueOnce(Response.json({ count: 1 }))
      .mockResolvedValueOnce(Response.json(record))
      .mockRejectedValue(new Error('Unexpected request while saving a partial date.'));
    configureApi({ baseUrl: 'http://api.test', fetch });
    function DateEditor() {
      const { state, actions } = useRecordSession(dateDefinition);
      return <EditorWithFieldEvents definition={dateDefinition} state={state} actions={actions} onRequestDelete={vi.fn()} />;
    }

    try {
      render(<DateEditor />);
      const input = asInput(await screen.findByDisplayValue('2012-03-04'));
      setBadInput(input, true);
      if (event === 'change') {
        fireEvent.change(input, { target: { value: '' } });
      } else {
        input.value = '';
      }
      fireEvent.blur(input);
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));

      expect(await screen.findByText('Please enter a valid date.')).toBeTruthy();
      expect(fetch.mock.calls.map(([request]) => [request.method, new URL(request.url).pathname])).toEqual([
        ['GET', `/api/forms/${definition.viewId}/records/count`],
        ['GET', `/api/forms/${definition.viewId}/records/at/1`],
      ]);
    } finally {
      resetApi();
    }
  });

  it.each(['Backspace', 'Delete'])('keeps a partial date across page switches until %s clears it', async (key) => {
    const dateDefinition = {
      ...definition,
      pages: [{ ...datePage, name: 'Page 1' }, { ...page2, name: 'Page 2' }],
      gridColumns: ['when'],
    };
    const record: RecordDto = {
      globalRecordId: 'stored-record',
      uniqueKey: 1,
      recStatus: 1,
      position: 1,
      count: 1,
      values: { when: '2012-03-04', later: 'Unchanged' },
    };
    const formPath = `/api/forms/${dateDefinition.viewId}`;
    const eventPath = `${formPath}/checkcode/field-event`;
    const recordPath = `${formPath}/records/${record.globalRecordId}`;
    const fetch = vi
      .fn<(request: Request) => Promise<Response>>()
      .mockResolvedValueOnce(Response.json({ count: 1 }))
      .mockResolvedValueOnce(Response.json(record))
      .mockImplementation(async (request) => {
        const path = new URL(request.url).pathname;
        if (request.method === 'POST' && path === eventPath) {
          return Response.json({ enabled: [], disabled: [], cleared: [], assigned: {}, dialogs: [], diagnostics: [] });
        }
        if (request.method === 'PUT' && path === recordPath) {
          return Response.json({ ...record, values: { ...record.values, when: null } });
        }
        throw new Error(`Unexpected ${request.method} ${path} in the date editor.`);
      });
    const putRequests = () => fetch.mock.calls.map(([request]) => request).filter((request) => request.method === 'PUT');
    configureApi({ baseUrl: 'http://api.test', fetch });
    let draft: FieldDraft = null;
    function DateEditor() {
      const { state, actions } = useRecordSession(dateDefinition);
      draft = state.drafts.when;
      return <EditorWithFieldEvents definition={dateDefinition} state={state} actions={actions} onRequestDelete={vi.fn()} />;
    }

    try {
      render(<DateEditor />);
      const input = asInput(await screen.findByDisplayValue('2012-03-04'));
      setBadInput(input, true);
      fireEvent.change(input, { target: { value: '' } });
      expect(draft).toBe(invalidDateDraft);

      fireEvent.click(screen.getByRole('tab', { name: 'Page 2' }));
      expect(screen.queryByLabelText('When')).toBeNull();
      fireEvent.click(screen.getByRole('tab', { name: 'Page 1' }));
      const remounted = asInput(screen.getByLabelText('When'));
      expect(remounted).not.toBe(input);
      expect(remounted.value).toBe('');
      expect(remounted.validity.badInput).toBe(false);
      fireEvent.focus(remounted);
      fireEvent.keyUp(remounted, { key: 'Tab' });
      fireEvent.blur(remounted);
      expect(draft).toBe(invalidDateDraft);

      const save = screen.getByRole('button', { name: 'Save' });
      fireEvent.click(save);
      const error = await screen.findByText('Please enter a valid date.');
      expect(remounted.closest('.field')?.contains(error)).toBe(true);
      expect(putRequests()).toHaveLength(0);
      const fieldEventRequests = fetch.mock.calls
        .map(([request]) => request)
        .filter((request) => new URL(request.url).pathname === eventPath);
      expect(await Promise.all(fieldEventRequests.map((request) => request.json()))).toMatchObject([
        { event: 'FieldBefore', fieldName: 'when' },
      ]);

      fireEvent.keyDown(remounted, { key });
      fireEvent.keyUp(remounted, { key });
      expect(draft).toBeNull();
      fireEvent.click(save);
      await vi.waitFor(() => expect(putRequests()).toHaveLength(1));
      const [put] = putRequests();
      expect(new URL(put.url).pathname).toBe(recordPath);
      expect(await put.json()).toEqual({ values: { when: null } });
    } finally {
      resetApi();
    }
  });
});

describe('field accessibility semantics', () => {
  function renderFields(fields: FieldDef[], overrides: RenderOverrides = {}) {
    return render(
      <PageFields
        page={{ pageId: 1, name: 'Field semantics', position: 1, fields }}
        drafts={overrides.drafts ?? {}}
        errors={overrides.errors ?? {}}
        isDisabled={overrides.isDisabled ?? (() => false)}
        onChange={overrides.onChange ?? vi.fn()}
      />,
    );
  }

  it('uses the field name wherever a whitespace-only prompt would give it no name', () => {
    const prompt = ' \t\n ';
    renderFields([
      field({ name: 'Named group', fieldType: 'group', prompt }),
      field({ name: 'Named heading', fieldType: 'label', prompt }),
      field({ name: 'Named text', fieldType: 'text', prompt }),
      field({ name: 'Named choices', fieldType: 'option', prompt, options: [{ value: 0, label: 'Zero' }] }),
      field({ name: 'Named placeholder', fieldType: 'unsupported', prompt, unsupported: true }),
    ]);

    expect(screen.getByRole('heading', { level: 2, name: 'Named group' })).toBeTruthy();
    expect(screen.getByRole('heading', { level: 3, name: 'Named heading' })).toBeTruthy();
    expect(screen.getByLabelText('Named text')).toBe(screen.getByRole('textbox', { name: 'Named text' }));
    expect(screen.getByRole('group', { name: 'Named choices' }).tagName).toBe('FIELDSET');
    expect(screen.getByText('Named placeholder').tagName).toBe('SPAN');
  });

  it('keeps meaningful prompt text with surrounding whitespace verbatim in the label', () => {
    const prompt = '  Enter notes  ';
    renderFields([field({ name: 'Notes', fieldType: 'text', prompt })]);

    const input = asInput(screen.getByRole('textbox', { name: 'Enter notes' }));
    expect(input.labels?.[0]?.textContent).toBe(prompt);
  });

  it.each([
    { name: 'Option 1', value: 0 },
    { name: 'Option 2', value: 1 },
  ])('names a blank radio label $name without changing its integer value', ({ name, value }) => {
    const choice = field({
      name: 'Blank choices',
      fieldType: 'option',
      options: [
        { label: '', value: 0 },
        { label: ' \t ', value: 1 },
      ],
    });
    const onChange = vi.fn<(field: FieldDef, draft: FieldDraft) => void>();
    renderFields([choice], { onChange });

    fireEvent.click(screen.getByRole('radio', { name }));
    expect(onChange.mock.calls).toEqual([[choice, value]]);
  });

  const textControlTypes: FieldDef['fieldType'][] = ['text', 'multiline', 'number'];

  it.each(textControlTypes)('marks an editable required %s control without a redundant description', (fieldType) => {
    const prompt = 'Required response';
    renderFields([field({ name: 'Response', fieldType, prompt, validation: { required: true } })]);

    const control = screen.getByLabelText(prompt, { exact: true });
    const wrapper = control.closest('.field');
    expect(control.getAttribute('aria-required')).toBe('true');
    expect(control.getAttribute('aria-describedby')).toBeNull();
    expect(document.getElementById(`${control.id}-required`)).toBeNull();
    expect(wrapper?.classList.contains('field--required')).toBe(true);
    expect(wrapper?.querySelector('label')?.textContent).toBe(prompt);
  });

  const describedControlTypes: FieldDef['fieldType'][] = ['date', 'checkbox', 'legalValues'];

  it.each(describedControlTypes.flatMap((fieldType) => [
    { fieldType, state: 'before validation', messages: [] },
    { fieldType, state: 'with errors', messages: ['First error', 'Second error'] },
  ]))('describes an editable required $fieldType control $state', ({ fieldType, messages }) => {
    const prompt = 'Required response';
    const response = field({ name: 'Response', fieldType, prompt, validation: { required: true } });
    renderFields([response], { errors: { [response.name]: messages } });

    const control = screen.getByLabelText(prompt, { exact: true });
    const wrapper = control.closest('.field');
    const requiredId = `${control.id}-required`;
    const description = document.getElementById(requiredId);
    const errorIds = messages.map((message) => screen.getByText(message).id);
    expect(control.getAttribute('aria-required')).toBe('true');
    expect(control.getAttribute('aria-invalid')).toBe(messages.length > 0 ? 'true' : null);
    expect(control.getAttribute('aria-describedby')).toBe([requiredId, ...errorIds].join(' '));
    expect(description?.textContent).toBe('Required');
    expect(description?.hasAttribute('hidden')).toBe(true);
    expect(control.nextElementSibling).toBe(description);
    expect(description?.nextElementSibling?.classList.contains('field-errors')).toBe(true);
    expect(wrapper?.classList.contains('field--required')).toBe(true);
    expect(wrapper?.querySelector('label')?.textContent).toBe(prompt);
  });

  it.each(describedControlTypes.flatMap((fieldType) => [
    { fieldType, state: 'read-only', required: true, readOnly: true, disabled: false },
    { fieldType, state: 'disabled', required: true, readOnly: false, disabled: true },
    { fieldType, state: 'optional', required: false, readOnly: false, disabled: false },
  ]))('omits the required description for a $state $fieldType control', ({ fieldType, required, readOnly, disabled }) => {
    const response = field({ name: 'Response', fieldType, validation: { required, readOnly } });
    renderFields([response], { isDisabled: () => disabled });

    const control = screen.getByLabelText(response.name);
    expect(isControlDisabled(control)).toBe(readOnly || disabled);
    expect(control.getAttribute('aria-required')).toBeNull();
    expect(control.getAttribute('aria-describedby')).toBeNull();
    expect(document.getElementById(`${control.id}-required`)).toBeNull();
  });

  function contactMethod(validation?: FieldOverrides['validation']): FieldDef {
    return field({
      name: 'Contact method',
      fieldType: 'option',
      validation,
      options: [
        { label: 'Phone', value: 0 },
        { label: 'Email', value: 1 },
      ],
    });
  }

  it('describes every required radio without changing its group name or making it invalid', () => {
    const choice = contactMethod({ required: true });
    renderFields([choice]);

    const group = screen.getByRole('group', { name: choice.name });
    expect(group.closest('.field')?.classList.contains('field--required')).toBe(true);
    expect(group.querySelector('legend')?.textContent).toBe(choice.name);
    const requiredId = `${group.id}-required`;
    const description = document.getElementById(requiredId);
    expect(description?.textContent).toBe('Required');
    expect(description?.hasAttribute('hidden')).toBe(true);
    const radios = screen.getAllByRole('radio');
    expect(radios).toHaveLength(2);
    for (const radio of radios) {
      expect(radio.hasAttribute('required')).toBe(false);
      expect(radio.getAttribute('aria-invalid')).toBeNull();
      expect(radio.getAttribute('aria-describedby')).toBe(requiredId);
    }
  });

  it.each([
    { lock: 'read-only', readOnly: true, disabled: false },
    { lock: 'disabled by the editor', readOnly: false, disabled: true },
  ])('omits required indicators when the required field is $lock', ({ readOnly, disabled }) => {
    const validation = { required: true, readOnly };
    const text = field({ name: 'Response', fieldType: 'text', validation });
    const choice = contactMethod(validation);
    renderFields([text, choice], { isDisabled: () => disabled });

    const input = asInput(screen.getByLabelText(text.name));
    expect(input.disabled).toBe(true);
    expect(input.getAttribute('aria-required')).toBeNull();
    expect(input.closest('.field')?.classList.contains('field--required')).toBe(false);
    const group = screen.getByRole('group', { name: choice.name });
    expect(group.closest('.field')?.classList.contains('field--required')).toBe(false);
    expect(document.getElementById(`${group.id}-required`)).toBeNull();
    for (const radio of screen.getAllByRole('radio')) {
      expect(isControlDisabled(radio)).toBe(true);
      expect(radio.hasAttribute('required')).toBe(false);
      expect(radio.getAttribute('aria-describedby')).toBeNull();
    }
  });

  it('links every invalid radio directly to each field error in order', () => {
    const choice = contactMethod();
    const messages = ['Select a contact method.', 'The stored selection is unavailable.'];
    renderFields([choice], { errors: { [choice.name]: messages } });

    const ids = messages.map((message) => screen.getByText(message).id);
    expect(ids).not.toContain('');
    expect(screen.getByRole('group', { name: choice.name }).getAttribute('aria-describedby')).toBeNull();
    for (const radio of screen.getAllByRole('radio')) {
      expect(radio.getAttribute('aria-invalid')).toBe('true');
      expect(radio.getAttribute('aria-describedby')).toBe(ids.join(' '));
    }
  });
});

describe('page tab and panel linkage', () => {
  it.each([true, false])('keeps stable, unique tab IDs (panel ID supplied: %s)', (withPanel) => {
    const panelId = 'record-panel';
    const onSelect = vi.fn<(pageId: number) => void>();
    const tabs = (selectedPageId: number) => (
      <>
        <PageTabs
          pages={[page2, page1]}
          selectedPageId={selectedPageId}
          onSelect={onSelect}
          panelId={withPanel ? panelId : undefined}
        />
        {withPanel ? <div id={panelId} role="tabpanel" aria-labelledby={pageTabId(panelId, selectedPageId)} /> : null}
      </>
    );

    const { rerender } = render(tabs(page1.pageId));
    const first = screen.getByRole('tab', { name: page1.name });
    const second = screen.getByRole('tab', { name: page2.name });
    const ids = [first.id, second.id];
    expect(ids).not.toContain('');
    expect(new Set(ids).size).toBe(ids.length);
    expect([first.tabIndex, second.tabIndex]).toEqual([0, -1]);
    expect(first.getAttribute('aria-controls')).toBe(withPanel ? panelId : null);
    expect(second.getAttribute('aria-controls')).toBeNull();
    if (withPanel) {
      expect(ids).toEqual([`${panelId}-tab-${page1.pageId}`, `${panelId}-tab-${page2.pageId}`]);
      expect(screen.getByRole('tabpanel', { name: page1.name }).id).toBe(panelId);
    }

    rerender(tabs(page2.pageId));

    expect(screen.getAllByRole('tab').map((tab) => tab.id)).toEqual(ids);
    expect([first.tabIndex, second.tabIndex]).toEqual([-1, 0]);
    expect(first.getAttribute('aria-controls')).toBeNull();
    expect(second.getAttribute('aria-controls')).toBe(withPanel ? panelId : null);
    if (withPanel) {
      expect(screen.getByRole('tabpanel', { name: page2.name }).id).toBe(panelId);
    }
  });

  const command = vi.fn<() => void>();
  const promiseCommand = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);
  const actions: RecordSessionActions = {
    first: command,
    previous: command,
    next: command,
    last: command,
    goTo: command,
    newRecord: command,
    edit: command,
    checkField: command,
    save: promiseCommand,
    remove: promiseCommand,
    open: promiseCommand,
    setIncludeDeleted: command,
    retry: promiseCommand,
    checkAgain: promiseCommand,
    saveAsNew: promiseCommand,
    patchFields: command,
    dismissNotice: command,
  };

  it.each([
    { content: 'a label only', onlyField: fixtureField('intro') },
    { content: 'a read-only field', onlyField: fixtureField('locked') },
    { content: 'an empty radio group', onlyField: { ...fixtureField('choice'), options: [] } },
  ])('adds a panel tab stop for $content but not for an editable page', ({ onlyField }) => {
    const editorDefinition = { ...definition, pages: [{ ...page1, fields: [onlyField] }, page2], gridColumns: ['later'] };
    const state = recordSessionReducer(initialSessionState(editorDefinition), { type: 'enteredNew', seq: 1, count: 0 });
    render(<EditorWithFieldEvents definition={editorDefinition} state={state} actions={actions} onRequestDelete={command} />);

    const first = screen.getByRole('tab', { name: page1.name });
    const second = screen.getByRole('tab', { name: page2.name });
    const panel = screen.getByRole('tabpanel', { name: page1.name });
    expect(panel.getAttribute('aria-labelledby')).toBe(first.id);
    expect(panel.getAttribute('tabindex')).toBe('0');
    expect(document.activeElement).toBe(document.body);

    fireEvent.click(second);

    expect(screen.getByRole('tabpanel', { name: page2.name })).toBe(panel);
    expect(panel.getAttribute('aria-labelledby')).toBe(second.id);
    expect(panel.getAttribute('tabindex')).toBeNull();
    expect(asInput(screen.getByRole('textbox', { name: 'Later field' })).disabled).toBe(false);

    fireEvent.click(first);

    expect(screen.getByRole('tabpanel', { name: page1.name }).getAttribute('tabindex')).toBe('0');
  });

  it('adds a tab stop to the same named panel when a deleted record loads', () => {
    const editorDefinition = { ...definition, pages: [page2], gridColumns: ['later'] };
    const loadRecord = (recStatus: 0 | 1, state = initialSessionState(editorDefinition, true)) =>
      recordSessionReducer(state, {
        type: 'recordLoaded',
        seq: state.requestSeq + 1,
        record: { globalRecordId: 'record-1', uniqueKey: 1, recStatus, position: 1, count: 1, values: { later: null } },
        position: 1,
        count: 1,
        notice: null,
      });
    const active = loadRecord(1);
    const { rerender } = render(
      <EditorWithFieldEvents definition={editorDefinition} state={active} actions={actions} onRequestDelete={command} />,
    );
    const panel = screen.getByRole('tabpanel', { name: page2.name });
    expect(panel.getAttribute('tabindex')).toBeNull();

    rerender(
      <EditorWithFieldEvents definition={editorDefinition} state={loadRecord(0, active)} actions={actions} onRequestDelete={command} />,
    );

    expect(screen.getByRole('tabpanel', { name: page2.name })).toBe(panel);
    expect(asInput(screen.getByRole('textbox', { name: 'Later field' })).disabled).toBe(true);
    expect(panel.getAttribute('tabindex')).toBe('0');
  });
});

describe('off-page save errors', () => {
  const command = vi.fn<() => void>();
  const promiseCommand = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);
  const actions: RecordSessionActions = {
    first: command,
    previous: command,
    next: command,
    last: command,
    goTo: command,
    newRecord: command,
    edit: command,
    checkField: command,
    save: promiseCommand,
    remove: promiseCommand,
    open: promiseCommand,
    setIncludeDeleted: command,
    retry: promiseCommand,
    checkAgain: promiseCommand,
    saveAsNew: promiseCommand,
    patchFields: command,
    dismissNotice: command,
  };

  function newSession(editorDefinition: FormDefinition) {
    return recordSessionReducer(initialSessionState(editorDefinition), { type: 'enteredNew', seq: 1, count: 0 });
  }

  function editor(state: ReturnType<typeof initialSessionState>) {
    return <EditorWithFieldEvents definition={state.definition} state={state} actions={actions} onRequestDelete={command} />;
  }

  const activateSave = async (): Promise<void> => {
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Save' })); });
  };

  it('keeps notices, the save summary and page links in one keyboard-scrollable region above the actions', async () => {
    const failed = recordSessionReducer(newSession(definition), {
      type: 'localValidationFailed', errors: { later: ['Enter a value.'] },
    });
    render(
      <EditorWithFieldEvents
        definition={definition}
        state={failed}
        actions={actions}
        notices={<Notice tone="error" message="Check code could not run." />}
        onRequestDelete={command}
      />,
    );
    await activateSave();

    const feedback = screen.getByRole('region', { name: 'Record feedback' });
    expect(feedback.classList.contains('action-bar-feedback')).toBe(true);
    expect(feedback.tabIndex).toBe(0);
    expect(feedback.contains(screen.getByRole('button', { name: 'Show Page Two' }))).toBe(true);
    expect(Array.from(feedback.querySelectorAll('[role="alert"]'), (alert) => alert.textContent)).toEqual([
      'Check code could not run.', 'Fix 1 field: Page Two: Later field (Enter a value.)',
    ]);
    expect(Array.from(feedback.parentElement?.querySelectorAll(':scope > button') ?? [], (button) => button.textContent))
      .toEqual(['Save', 'New', 'Delete']);
  });

  it('announces an off-page failure and retains the field summary when the inline error becomes visible', async () => {
    const state = newSession(definition);
    const { rerender } = render(editor(state));
    expect(screen.queryByRole('alert')).toBeNull();

    const message = 'Enter a value for the later field.';
    const failed = recordSessionReducer(state, { type: 'localValidationFailed', errors: { later: [message] } });
    rerender(editor(failed));
    expect(screen.queryByRole('alert')).toBeNull();
    await activateSave();

    expect(screen.getByRole('alert').textContent).toBe(`Fix 1 field: Page Two: Later field (${message})`);
    const currentPanel = screen.getByRole('tabpanel', { name: page1.name });
    const regions = Array.from(currentPanel.querySelectorAll('.field-errors'));
    expect(regions.length).toBeGreaterThan(0);
    expect(regions.every((region) => region.textContent === '')).toBe(true);
    expect(screen.queryByText(message)).toBeNull();

    fireEvent.click(screen.getByRole('tab', { name: page2.name }));

    expect(screen.getByRole('alert').textContent).toBe(`Fix 1 field: Later field (${message})`);
    expect(screen.queryByRole('button', { name: 'Show Page Two' })).toBeNull();
    const error = screen.getByText(message);
    expect(error.id).not.toBe('');
    expect(error.closest('.field-errors')?.getAttribute('aria-live')).toBe('polite');
    expect(screen.getByRole('textbox', { name: 'Later field' }).getAttribute('aria-describedby')).toBe(error.id);

    // Some reads start a fresh event session while preserving errors on the draft.
    rerender(editor({ ...failed, loadSeq: failed.loadSeq + 1 }));
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByText(message)).toBe(error);
  });

  it('lists fields with messages in definition order, including the current page and the name for a blank prompt', async () => {
    const details = field({ name: 'details', fieldType: 'text', prompt: 'Additional details', pageId: 2 });
    const optional = field({ name: 'optional', fieldType: 'text', prompt: 'Optional detail', pageId: 2 });
    const blank = field({ name: 'ReviewNote', fieldType: 'text', prompt: ' \t\n ', pageId: 3 });
    const thirdPage = { pageId: 3, name: 'Page Three', position: 3, fields: [blank] };
    const editorDefinition = { ...definition, pages: [page1, { ...page2, fields: [...page2.fields, details, optional] }, thirdPage] };
    const failed = recordSessionReducer(newSession(editorDefinition), {
      type: 'localValidationFailed',
      errors: {
        ReviewNote: ['Enter a review note.'],
        details: ['Add details.'],
        missingField: ['This key names no field in the form.'],
        optional: [],
        alpha: ['Update the current field.'],
        later: ['Enter a value.', 'Use a shorter value.'],
      },
    });
    render(editor(failed));
    await activateSave();

    expect(screen.getByRole('alert').textContent).toBe(
      'Fix 4 fields: Alpha text (Update the current field.); '
        + 'Page Two: Later field (Enter a value. Use a shorter value.), Additional details (Add details.); '
        + 'Page Three: ReviewNote (Enter a review note.)',
    );
    expect(screen.getByText('Update the current field.').closest('.field-errors')?.getAttribute('aria-live')).toBe('polite');
  });

  it.each([
    { pages: definition.pages, form: 'with pages', suffix: ' Fix 1 field: Page Two: Later field (Enter a value.)' },
    { pages: [], form: 'without pages', suffix: '' },
  ])('preserves the form error $form', async ({ pages, suffix }) => {
    const state = newSession({ ...definition, pages });
    const failed = recordSessionReducer(state, { type: 'localValidationFailed', errors: { later: ['Enter a value.'] } });
    const formError = 'Review the invalid entries.';
    render(editor({ ...failed, formError }));

    expect(screen.getByRole('alert').textContent).toBe(formError);
    await activateSave();
    expect(screen.getByRole('alert').textContent).toBe(`${formError}${suffix}`);
  });
});
