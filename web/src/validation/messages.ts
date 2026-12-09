import type { FieldDef } from '../api/contract';

// The client copy of src/EpiInfo.Domain/Validation/ValidationMessages.cs. Every finished sentence equals the
// server's byte for byte, so client feedback never disagrees with the server. The server writes the plan
// templates with positional items ({0}, {1}); here they carry named items, and the finished sentences match.

type MessageArg = string | number;

/** The six legacy SharedStrings.resx texts, as ValidationMessages carries them (server counterparts per member). */
export const LegacyMessages = Object.freeze({
  /** ValidationMessages.FieldIsRequiredLong: {0} is the prompt, {1} the page name; the resource's trailing space is dropped. */
  FIELD_IS_REQUIRED_LONG: '{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, save data, or close the form.',
  /** ValidationMessages.ValueNotInRange: {0} is the lower bound, {1} the upper; two spaces precede "Maximum", as in the resource. */
  VALUE_NOT_IN_RANGE: 'Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}',
  /** ValidationMessages.EnterValidNumber: the type failure of a number or option field. */
  ENTER_VALID_NUMBER: 'Please enter a valid number.',
  /** ValidationMessages.EnterValidDate: the type failure of a date field. */
  ENTER_VALID_DATE: 'Please enter a valid date.',
  /** ValidationMessages.MaxNoneMaskDigitsExceeded: a number over its digit pattern or the None length limit. */
  MAX_NONE_MASK_DIGITS_EXCEEDED: 'Mask digit of type None cannot exceed 40 digits. Please make smaller.',
  /** ValidationMessages.InvalidDropdownValue: a value that is not one of the field's options. */
  INVALID_DROPDOWN_VALUE: 'The value entered is invalid. Please click the drop-down arrow or press the down arrow key to see a list of valid choices.',
} as const);

/** The messages with no legacy key, as ValidationMessages.MustBeAtMost, MustBeTrueOrFalse, MustBeText and MustMatchPattern. */
export const PlanMessages = Object.freeze({
  /** ValidationMessages.MustBeAtMost: a text-family value longer than the effective maximum length. */
  MAX_LENGTH: '{prompt} must be at most {maxLength} characters.',
  /** ValidationMessages.MustBeTrueOrFalse: the type failure of a checkbox field. */
  CHECKBOX_TYPE: '{prompt} must be true or false.',
  /** ValidationMessages.MustBeText: the type failure of a text, multiline or legal-values field. */
  TEXT_TYPE: '{prompt} must be text.',
  /** ValidationMessages.MustMatchPattern: a text value that does not match its digit pattern. */
  PATTERN: '{prompt} must match the pattern {pattern}.',
} as const);

/** The invalid_criteria texts of a search, as ValidationMessages.CriteriaNumber, CriteriaWholeNumber, CriteriaDate, CriteriaBoolean and CriteriaTooLong. */
export const FindMessages = Object.freeze({
  /** ValidationMessages.CriteriaNumber: a number operand that does not parse, or is empty. */
  NUMBER: 'Enter a number.',
  /** ValidationMessages.CriteriaWholeNumber: an option operand outside the smallint range. */
  WHOLE_NUMBER: 'Enter a whole number from -32768 to 32767.',
  /** ValidationMessages.CriteriaDate: a date operand that is not a real YYYY-MM-DD date. */
  DATE: 'Enter a date as YYYY-MM-DD.',
  /** ValidationMessages.CriteriaBoolean: a checkbox operand other than true or false. */
  BOOLEAN: 'Enter true or false.',
  /** ValidationMessages.CriteriaTooLong: a LIKE pattern longer than SQL Server accepts. */
  TOO_LONG: 'The search value is too long.',
} as const);

/** Fills a template's {0} items from args, as ValidationMessages fills its templates with string.Format. */
export function formatMessage(template: string, ...args: ReadonlyArray<MessageArg>): string;
/** Fills a template's {name} items from values, as ValidationMessages fills its templates with string.Format. */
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

/** The required-field message of a field on the named page, as ValidationMessages.Required. */
export function requiredMessage(field: FieldDef, pageName: string): string {
  return formatMessage(LegacyMessages.FIELD_IS_REQUIRED_LONG, promptOf(field), pageName);
}

/** The type-failure message of a data field, as ValidationMessages.TypeMessage. */
export function typeMessage(field: FieldDef): string {
  switch (field.fieldType) {
    case 'number':
    case 'option':
      return LegacyMessages.ENTER_VALID_NUMBER;
    case 'date':
      return LegacyMessages.ENTER_VALID_DATE;
    case 'checkbox':
      return formatMessage(PlanMessages.CHECKBOX_TYPE, { prompt: promptOf(field) });
    case 'text':
    case 'multiline':
    case 'legalValues':
      return formatMessage(PlanMessages.TEXT_TYPE, { prompt: promptOf(field) });
    case 'label':
    case 'group':
    case 'unsupported':
      // The server throws for these, which hold no value and are never validated. A feedback helper returns
      // the text message instead, so a stray call can never break rendering.
      return formatMessage(PlanMessages.TEXT_TYPE, { prompt: promptOf(field) });
  }
}

/** The maximum-length message of a text-family field, as ValidationMessages.MaxLength. */
export function maxLengthMessage(field: FieldDef): string {
  const { maxLength } = field.validation;
  // Throws as the server does: a message for an unset limit would read "null".
  if (maxLength === null) {
    throw new TypeError('The field has no maximum length.');
  }
  return formatMessage(PlanMessages.MAX_LENGTH, { prompt: promptOf(field), maxLength: String(maxLength) });
}

/** The pattern message of a text field with a digit pattern, as ValidationMessages.Pattern. */
export function patternMessage(field: FieldDef): string {
  const { pattern } = field.validation;
  // Throws as the server does: a message for an unset pattern would read "null".
  if (pattern === null) {
    throw new TypeError('The field has no pattern.');
  }
  return formatMessage(PlanMessages.PATTERN, { prompt: promptOf(field), pattern });
}
