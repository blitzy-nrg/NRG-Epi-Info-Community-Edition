import type { ComponentType } from 'react';
import type { FieldDef } from '../api/contract';
import type { FieldDraft } from '../validation/validateField';
import { CheckboxInput } from './controls/CheckboxInput';
import { DateInput } from './controls/DateInput';
import { GroupHeading } from './controls/GroupHeading';
import { LabelText } from './controls/LabelText';
import { NumberInput } from './controls/NumberInput';
import { RadioGroup } from './controls/RadioGroup';
import { SelectInput } from './controls/SelectInput';
import { TextArea } from './controls/TextArea';
import { TextInput } from './controls/TextInput';
import { UnsupportedPlaceholder } from './controls/UnsupportedPlaceholder';

export type FieldControlProps = {
  field: FieldDef;
  prompt: string;
  inputId: string;
  draft: FieldDraft;
  disabled: boolean;
  required: boolean;
  invalid: boolean;
  describedBy: string | undefined;
  onChange: (draft: FieldDraft) => void;
  onFocus?: () => void;
  onBlur?: () => void;
  // React runs onClick before onChange, so report the post-click state: a checkbox passes
  // event.currentTarget.checked and a radio its integer option value. A select reports a click only after a primary
  // mouse press on the select and a release, with no selection change between release and click. It passes the
  // current value and whether the select was the click target; bubbled option clicks raise no FieldClick. Controls
  // hold no check-code logic.
  onControlClick?: (draft: FieldDraft, fromControlItself: boolean) => void;
};

export type StaticFieldProps = { field: FieldDef; prompt: string };
export type GroupHeadingProps = { field: FieldDef; prompt: string; headingId: string };
export type FieldRenderer =
  | {
      kind: 'input';
      labelling: 'label' | 'legend';
      /** True when the role exposes no required state in the accessibility tree and FieldView describes it in text. */
      describesRequired: boolean;
      Control: ComponentType<FieldControlProps>;
    }
  | { kind: 'label'; Component: ComponentType<StaticFieldProps> }
  | { kind: 'group'; Heading: ComponentType<GroupHeadingProps> }
  | { kind: 'unsupported'; Component: ComponentType<StaticFieldProps> };

const labelRenderer: FieldRenderer = { kind: 'label', Component: LabelText };
const groupRenderer: FieldRenderer = { kind: 'group', Heading: GroupHeading };
const textRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: false, Control: TextInput };
const multilineRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: false, Control: TextArea };
const numberRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: false, Control: NumberInput };
const dateRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: true, Control: DateInput };
const checkboxRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: true, Control: CheckboxInput };
const optionRenderer: FieldRenderer = { kind: 'input', labelling: 'legend', describesRequired: true, Control: RadioGroup };
const legalValuesRenderer: FieldRenderer = { kind: 'input', labelling: 'label', describesRequired: true, Control: SelectInput };
const unsupportedRenderer: FieldRenderer = { kind: 'unsupported', Component: UnsupportedPlaceholder };

/** The display prompt, kept verbatim unless it has no meaningful text. */
export function fieldPrompt(field: Pick<FieldDef, 'name' | 'prompt'>): string {
  const { name, prompt } = field;
  return prompt !== null && prompt.trim() !== '' ? prompt : name;
}

type FieldType = FieldDef['fieldType'];

type FindOperand = Readonly<{
  kind: 'text' | 'datalist' | 'number' | 'date' | 'optionSelect' | 'booleanSelect';
  takesOperator: boolean;
  initialOperand: '' | 'true';
  emptyOperandBlocked: boolean;
}>;

type FieldTypeTraits = Readonly<{
  valueFamily: 'none' | 'text' | 'number' | 'date' | 'boolean' | 'index';
  emptyStringIsEmpty: boolean;
  checksTextLength: boolean;
  patternRule: 'none' | 'numberMask' | 'textMask' | 'dateParts';
  rangeRule: 'none' | 'number' | 'date';
  optionMembership: 'none' | 'index' | 'exact';
  typeMessage: 'none' | 'text' | 'number' | 'date' | 'boolean';
  find: FindOperand | null;
  /**
   * Checkbox and radio clicks raise FieldClick after the toggle. A legal-values mouse click raises it only when
   * the select is the target; bubbled option clicks and change events raise none.
   */
  click: 'none' | 'anyClick' | 'ownClick';
}>;

type FieldRegistration = Readonly<{ renderer: FieldRenderer; traits: FieldTypeTraits }>;

const noValue: FieldTypeTraits = {
  valueFamily: 'none',
  emptyStringIsEmpty: false,
  checksTextLength: false,
  patternRule: 'none',
  rangeRule: 'none',
  optionMembership: 'none',
  typeMessage: 'none',
  find: null,
  click: 'none',
};

const findText: FindOperand = { kind: 'text', takesOperator: false, initialOperand: '', emptyOperandBlocked: false };
const textValue: FieldTypeTraits = {
  ...noValue, valueFamily: 'text', emptyStringIsEmpty: true, checksTextLength: true, typeMessage: 'text', find: findText,
};

/** Rendering and field behavior share one entry per contract field type. */
const registry: Readonly<Record<FieldType, FieldRegistration>> = {
  label: { renderer: labelRenderer, traits: noValue },
  group: { renderer: groupRenderer, traits: noValue },
  text: { renderer: textRenderer, traits: { ...textValue, patternRule: 'textMask' } },
  multiline: { renderer: multilineRenderer, traits: textValue },
  number: {
    renderer: numberRenderer,
    traits: {
      ...noValue,
      valueFamily: 'number', patternRule: 'numberMask', rangeRule: 'number', typeMessage: 'number',
      find: { kind: 'number', takesOperator: true, initialOperand: '', emptyOperandBlocked: true },
    },
  },
  date: {
    renderer: dateRenderer,
    traits: {
      ...noValue,
      valueFamily: 'date', emptyStringIsEmpty: true, patternRule: 'dateParts', rangeRule: 'date', typeMessage: 'date',
      find: { kind: 'date', takesOperator: true, initialOperand: '', emptyOperandBlocked: false },
    },
  },
  checkbox: {
    renderer: checkboxRenderer,
    traits: {
      ...noValue,
      valueFamily: 'boolean', typeMessage: 'boolean', click: 'anyClick',
      find: { kind: 'booleanSelect', takesOperator: false, initialOperand: 'true', emptyOperandBlocked: false },
    },
  },
  option: {
    renderer: optionRenderer,
    traits: {
      ...noValue,
      valueFamily: 'index', optionMembership: 'index', typeMessage: 'number', click: 'anyClick',
      find: { kind: 'optionSelect', takesOperator: true, initialOperand: '', emptyOperandBlocked: true },
    },
  },
  legalValues: {
    renderer: legalValuesRenderer,
    traits: { ...textValue, optionMembership: 'exact', click: 'ownClick', find: { ...findText, kind: 'datalist' } },
  },
  unsupported: { renderer: unsupportedRenderer, traits: noValue },
};

function registrationFor(type: FieldType): FieldRegistration {
  // An unexpected runtime type still renders a placeholder and has no value to validate or search.
  return Object.hasOwn(registry, type) ? registry[type] : registry.unsupported;
}

export function fieldTraits(type: FieldType): FieldTypeTraits {
  return registrationFor(type).traits;
}

export function fieldRenderer(field: FieldDef): FieldRenderer {
  return registrationFor(field.fieldType).renderer;
}

export function isGroupField(field: FieldDef): boolean {
  return fieldRenderer(field).kind === 'group';
}

/** A data field has a column and holds a value. */
export function isDataField(field: FieldDef): boolean {
  return fieldTraits(field.fieldType).valueFamily !== 'none';
}
