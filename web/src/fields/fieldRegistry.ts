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
  // event.currentTarget.checked, a radio its integer option value, and a select its current value
  // with fromControlItself = event.target === event.currentTarget. The check-code field-event layer
  // ignores bubbled option clicks; change raises no field event. Controls hold no check-code logic.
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

export function fieldRenderer(field: FieldDef): FieldRenderer {
  switch (field.fieldType) {
    case 'label':
      return labelRenderer;
    case 'group':
      return groupRenderer;
    case 'text':
      return textRenderer;
    case 'multiline':
      return multilineRenderer;
    case 'number':
      return numberRenderer;
    case 'date':
      return dateRenderer;
    case 'checkbox':
      return checkboxRenderer;
    case 'option':
      return optionRenderer;
    case 'legalValues':
      return legalValuesRenderer;
    case 'unsupported':
      return unsupportedRenderer;
    default: {
      // New contract types must be mapped above; unexpected runtime values use the placeholder.
      const unreachable: never = field.fieldType;
      void unreachable;
      return unsupportedRenderer;
    }
  }
}

export function isGroupField(field: FieldDef): boolean {
  return fieldRenderer(field).kind === 'group';
}
