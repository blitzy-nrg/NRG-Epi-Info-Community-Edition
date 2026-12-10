import type { FieldDef } from '../api/contract';
import { fieldTraits } from '../fields/fieldRegistry';

// The six legacy templates keep the resource and server wording, including positional items ({0}, {1})
// where present. The four supplemental templates use named items here and positional items in
// ValidationMessages.cs. Finished sentences match the server's byte for byte except for date range bounds
// whose patterns need the server's time zone; the client writes those bounds as YYYY-MM-DD.
// PlanMessages mirrors ValidationMessages.MustBeAtMost, MustBeTrueOrFalse, MustBeText and MustMatchPattern;
// FindMessages mirrors its CriteriaNumber, CriteriaWholeNumber, CriteriaDate, CriteriaBoolean and CriteriaTooLong.

type MessageArg = string | number;

/** The six legacy SharedStrings.resx texts under their resource keys, as ValidationMessages carries them. */
export const LegacyMessages = Object.freeze({
  /** ValidationMessages.FieldIsRequiredLong: {0} is the prompt, {1} the page name; the resource's trailing space is dropped. */
  FIELD_IS_REQUIRED_LONG: '{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, save data, or close the form.',
  /** ValidationMessages.ValueNotInRange: {0} is the lower bound, {1} the upper; two spaces precede "Maximum", as in the resource. */
  VALUE_NOT_IN_RANGE: 'Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}',
  ENTER_VALID_NUMBER: 'Please enter a valid number.',
  ENTER_VALID_DATE: 'Please enter a valid date.',
  /** ValidationMessages.MaxNoneMaskDigitsExceeded: a number over its digit pattern or the None length limit. */
  MAX_NONE_MASK_DIGITS_EXCEEDED: 'Mask digit of type None cannot exceed 40 digits. Please make smaller.',
  INVALID_DROPDOWN_VALUE: 'The value entered is invalid. Please click the drop-down arrow or press the down arrow key to see a list of valid choices.',
} as const);

export const PlanMessages = Object.freeze({
  MAX_LENGTH: '{prompt} must be at most {maxLength} characters.',
  CHECKBOX_TYPE: '{prompt} must be true or false.',
  TEXT_TYPE: '{prompt} must be text.',
  PATTERN: '{prompt} must match the pattern {pattern}.',
} as const);

export const FindMessages = Object.freeze({
  NUMBER: 'Enter a number.',
  WHOLE_NUMBER: 'Enter a whole number from -32768 to 32767.',
  DATE: 'Enter a date as YYYY-MM-DD.',
  BOOLEAN: 'Enter true or false.',
  TOO_LONG: 'The search value is too long.',
} as const);

/** Fills positional items such as {0} from args, as ValidationMessages does with string.Format. */
export function formatMessage(template: string, ...args: ReadonlyArray<MessageArg>): string;
/** Fills named items such as {prompt} from values; the server's corresponding templates use positional items. */
export function formatMessage(template: string, values: Readonly<Record<string, MessageArg>>): string;
export function formatMessage(
  template: string,
  ...rest: ReadonlyArray<MessageArg | Readonly<Record<string, MessageArg>>>
): string {
  const [first] = rest;
  const named = rest.length === 1 && typeof first === 'object' ? first : null;
  // One pass with a function replacer: a substituted prompt holding "{1}" is never filled again, and "$&" or
  // "$1" in a value is written literally. An item with no value stays as written.
  return template.replace(/\{([A-Za-z0-9]+)\}/g, (item: string, key: string) => {
    let value: unknown;
    if (named !== null) {
      // Own keys only, so an item such as {constructor} never reads the prototype.
      value = Object.hasOwn(named, key) ? named[key] : undefined;
    } else if (/^[0-9]+$/.test(key)) {
      value = rest[Number(key)];
    }
    return typeof value === 'string' || typeof value === 'number' ? String(value) : item;
  });
}

/** The text that names a field in its messages, as ValidationMessages.PromptOf: the prompt, or the name when it is null. */
export function promptOf(field: Pick<FieldDef, 'name' | 'prompt'>): string {
  // Only null falls back: the server keeps an empty prompt as stored.
  return field.prompt ?? field.name;
}

export function requiredMessage(field: FieldDef, pageName: string): string {
  return formatMessage(LegacyMessages.FIELD_IS_REQUIRED_LONG, promptOf(field), pageName);
}

export function typeMessage(field: FieldDef): string {
  switch (fieldTraits(field.fieldType).typeMessage) {
    case 'number':
      return LegacyMessages.ENTER_VALID_NUMBER;
    case 'date':
      return LegacyMessages.ENTER_VALID_DATE;
    case 'boolean':
      return formatMessage(PlanMessages.CHECKBOX_TYPE, { prompt: promptOf(field) });
    case 'none':
      // The server throws for fields that hold no value. Use the text message if called for one here.
    case 'text':
      return formatMessage(PlanMessages.TEXT_TYPE, { prompt: promptOf(field) });
  }
}

export function maxLengthMessage(field: FieldDef): string {
  const { maxLength } = field.validation;
  // Throws as the server does: a message for an unset limit would read "null".
  if (maxLength === null) {
    throw new TypeError('The field has no maximum length.');
  }
  return formatMessage(PlanMessages.MAX_LENGTH, { prompt: promptOf(field), maxLength: String(maxLength) });
}

export function patternMessage(field: FieldDef): string {
  const { pattern } = field.validation;
  // Throws as the server does: a message for an unset pattern would read "null".
  if (pattern === null) {
    throw new TypeError('The field has no pattern.');
  }
  return formatMessage(PlanMessages.PATTERN, { prompt: promptOf(field), pattern });
}
