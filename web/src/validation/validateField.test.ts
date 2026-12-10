import { describe, expect, it } from 'vitest';
import type { FieldDef } from '../api/contract';
import { FindMessages, LegacyMessages, PlanMessages, formatMessage, promptOf } from './messages';
import {
  MINIMUM_DATE,
  canonicalDecimal,
  classifyPattern,
  coerceFieldDraft,
  formatDateWithPattern,
  isEmptyDraft,
  isRealIsoDate,
  parseNumberDraft,
  rangeMessage,
  validateField,
} from './validateField';
import type { FieldCheck } from './validateField';

// The client mirrors the server's per-field rules (src/EpiInfo.Domain/Validation/RecordValidator.cs) and uses
// YYYY-MM-DD bounds in range messages when the pattern needs the server's time zone.

type FieldType = FieldDef['fieldType'];

type FieldOverrides = Partial<Omit<FieldDef, 'validation' | 'unsupported'>> & {
  validation?: Partial<FieldDef['validation']>;
};

const PAGE = 'Page 1';

// The number-draft grammar that FieldValueCodecTests asserts on every shared vector.
const NUMBER_DRAFT = /^[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?$/;

/** A complete FieldDef; `unsupported` follows `fieldType`, as the contract requires. */
function makeField(overrides: FieldOverrides = {}): FieldDef {
  const { validation, ...rest } = overrides;
  const fieldType = rest.fieldType ?? 'text';
  return {
    name: 'Field',
    prompt: 'Field',
    tabIndex: 1,
    pageId: 1,
    unsupportedType: fieldType === 'unsupported' ? 'Grid' : null,
    options: null,
    ...rest,
    fieldType,
    unsupported: fieldType === 'unsupported',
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

function messagesOf(check: FieldCheck): string[] {
  if (!check.ok) {
    return check.messages;
  }

  return [];
}

// BEGIN canonical-decimal vectors (mirrored from tests/EpiInfo.Domain.Tests/Values/FieldValueCodecTests.cs)
const canonicalDecimalVectors: ReadonlyArray<readonly [string, string]> = [
  ['1e2', '100'],
  ['98.250', '98.25'],
  ['2.5e-3', '0.0025'],
  ['-12.5', '12.5'],
  ['0', '0'],
  ['-0', '0'],
  ['0.5', '0.5'],
  ['.5', '0.5'],
  ['+7', '7'],
  ['120', '120'],
  ['1e21', '1000000000000000000000'],
  ['1.5e-7', '0.00000015'],
  ['0.30000000000000004', '0.30000000000000004'],
  ['123.456e1', '1234.56'],
];
// END canonical-decimal vectors

describe('canonical decimal (vectors shared with FieldValueCodecTests)', () => {
  it.each(canonicalDecimalVectors)('writes %s as %s', (input, expected) => {
    expect(NUMBER_DRAFT.test(input)).toBe(true);
    expect(canonicalDecimal(Number(input))).toBe(expected);
    expect(parseNumberDraft(input)).toBe(Number(input));
  });

  it('rejects a number that is not finite', () => {
    expect(() => canonicalDecimal(Number.POSITIVE_INFINITY)).toThrow(RangeError);
    expect(() => canonicalDecimal(Number.NaN)).toThrow(RangeError);
  });

  it('parseNumberDraft reads only trimmed drafts of the number grammar that give a finite number', () => {
    expect(parseNumberDraft(' 12 ')).toBe(12);
    expect(parseNumberDraft('1.')).toBe(1);
    expect(parseNumberDraft('')).toBeNull();
    expect(parseNumberDraft('1,5')).toBeNull();
    expect(parseNumberDraft('0x10')).toBeNull();
    expect(parseNumberDraft('1e400')).toBeNull();
  });

  it.each([
    '1', '12.', '.25', '1.5', '+1', '-1', '1e5', '1E+5', '1.e3', '+.5e-2',
    '.e3', '.', ' \t ', '+', '-+1', '1..2', '1.2.3', 'e5', '1e', '1e+', '1e--2',
    '\t7\n', '1\n2', '0b10', '1_5', '\u0661', '-1e309',
  ])('parseNumberDraft agrees with the number grammar for %j', (draft) => {
    const trimmed = draft.trim();
    const accepted = NUMBER_DRAFT.test(trimmed) && Number.isFinite(Number(trimmed));

    expect(parseNumberDraft(draft) !== null).toBe(accepted);
  });

  it.each(['x', 'e'])('quickly rejects a long digit run followed by %j', (suffix) => {
    const draft = `${'1'.repeat(50_000)}${suffix}`;
    const start = performance.now();
    const result = parseNumberDraft(draft);
    const elapsed = performance.now() - start;

    expect(result).toBeNull();
    expect(elapsed).toBeLessThan(1_000);
  });
});

describe('message texts', () => {
  it('carries the six legacy SharedStrings.resx texts verbatim', () => {
    expect(LegacyMessages.FIELD_IS_REQUIRED_LONG).toBe(
      '{0} is a required field (page {1}). Please fill in this field before attempting to leave the record, save data, or close the form.',
    );
    // The resource ends in a space, which is dropped.
    expect(LegacyMessages.FIELD_IS_REQUIRED_LONG.endsWith('form.')).toBe(true);
    expect(LegacyMessages.VALUE_NOT_IN_RANGE).toBe(
      'Value is not in the given range. Minimum Range: {0}  Maximum Range: {1}',
    );
    expect(LegacyMessages.VALUE_NOT_IN_RANGE).toContain('{0}  Maximum');
    expect(LegacyMessages.ENTER_VALID_NUMBER).toBe('Please enter a valid number.');
    expect(LegacyMessages.ENTER_VALID_DATE).toBe('Please enter a valid date.');
    expect(LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED).toBe(
      'Mask digit of type None cannot exceed 40 digits. Please make smaller.',
    );
    expect(LegacyMessages.INVALID_DROPDOWN_VALUE).toBe(
      'The value entered is invalid. Please click the drop-down arrow or press the down arrow key to see a list of valid choices.',
    );
  });

  it('carries the plan messages that have no legacy key', () => {
    expect(PlanMessages.MAX_LENGTH).toBe('{prompt} must be at most {maxLength} characters.');
    expect(PlanMessages.CHECKBOX_TYPE).toBe('{prompt} must be true or false.');
    expect(PlanMessages.TEXT_TYPE).toBe('{prompt} must be text.');
    expect(PlanMessages.PATTERN).toBe('{prompt} must match the pattern {pattern}.');
  });

  it('carries the five search-criteria messages', () => {
    expect(FindMessages.NUMBER).toBe('Enter a number.');
    expect(FindMessages.WHOLE_NUMBER).toBe('Enter a whole number from -32768 to 32767.');
    expect(FindMessages.DATE).toBe('Enter a date as YYYY-MM-DD.');
    expect(FindMessages.BOOLEAN).toBe('Enter true or false.');
    expect(FindMessages.TOO_LONG).toBe('The search value is too long.');
  });
});

describe('formatMessage', () => {
  it('fills positional items', () => {
    expect(formatMessage('{0} of {1}', 'Age', 120)).toBe('Age of 120');
  });

  it('fills named items', () => {
    expect(formatMessage(PlanMessages.MAX_LENGTH, { prompt: 'Zip code', maxLength: 5 })).toBe(
      'Zip code must be at most 5 characters.',
    );
  });

  it('fills in one pass, so an item inside a value is written as it stands', () => {
    expect(formatMessage(LegacyMessages.FIELD_IS_REQUIRED_LONG, 'Odd {1}', PAGE)).toBe(
      'Odd {1} is a required field (page Page 1). Please fill in this field before attempting to leave the record, save data, or close the form.',
    );
    expect(formatMessage(PlanMessages.PATTERN, { prompt: '{pattern}', pattern: '###' })).toBe(
      '{pattern} must match the pattern ###.',
    );
  });

  it('writes replacement tokens in a value literally', () => {
    expect(formatMessage('{0}!', 'a$&b')).toBe('a$&b!');
    expect(formatMessage('{prompt}', { prompt: "$1$'$`$$" })).toBe("$1$'$`$$");
  });

  it('leaves an item with no value unchanged', () => {
    expect(formatMessage('{0} {1} {name}', 'a')).toBe('a {1} {name}');
    expect(formatMessage('{prompt} {other} {constructor}', { prompt: 'x' })).toBe('x {other} {constructor}');
  });
});

describe('promptOf', () => {
  it('names a field by its prompt, or by its name when the prompt is null', () => {
    expect(promptOf({ name: 'Zip', prompt: 'Zip code' })).toBe('Zip code');
    expect(promptOf({ name: 'Zip', prompt: null })).toBe('Zip');
    // The server's PromptOf falls back on null only, so an empty prompt is kept.
    expect(promptOf({ name: 'Zip', prompt: '' })).toBe('');
  });
});

const DATA_TYPES = [
  'text',
  'multiline',
  'legalValues',
  'date',
  'number',
  'option',
  'checkbox',
] as const satisfies ReadonlyArray<FieldType>;

const EMPTY_STRING_TYPES = ['text', 'multiline', 'legalValues', 'date'] as const satisfies ReadonlyArray<FieldType>;

describe('validateField: empty values', () => {
  it.each(DATA_TYPES)('reads null as no value for an optional %s field', (fieldType) => {
    const field = makeField({ fieldType });

    expect(isEmptyDraft(field, null)).toBe(true);
    expect(validateField(field, PAGE, null)).toEqual({ ok: true, value: null });
  });

  it.each(EMPTY_STRING_TYPES)('reads "" as no value for a %s field', (fieldType) => {
    const field = makeField({ fieldType });

    expect(isEmptyDraft(field, '')).toBe(true);
    expect(validateField(field, PAGE, '')).toEqual({ ok: true, value: null });
  });

  it.each([
    ['number', LegacyMessages.ENTER_VALID_NUMBER],
    ['option', LegacyMessages.ENTER_VALID_NUMBER],
    ['checkbox', 'Answer must be true or false.'],
  ] as const)('rejects "" as a type failure for a %s field', (fieldType, message) => {
    const field = makeField({ fieldType, name: 'Answer', prompt: 'Answer' });

    expect(isEmptyDraft(field, '')).toBe(false);
    expect(validateField(field, PAGE, '')).toEqual({ ok: false, messages: [message] });
  });
});

describe('validateField: required', () => {
  const zip = makeField({ name: 'Zip', prompt: 'Zip code', validation: { required: true, maxLength: 5 } });
  const zipRequired =
    'Zip code is a required field (page Page 1). Please fill in this field before attempting to leave the record, save data, or close the form.';

  it('reports only the required message for an empty required text field', () => {
    expect(validateField(zip, PAGE, null)).toEqual({ ok: false, messages: [zipRequired] });
    expect(validateField(zip, PAGE, '')).toEqual({ ok: false, messages: [zipRequired] });
  });

  it('names the field by its name when the prompt is null', () => {
    const unprompted = makeField({ name: 'Zip', prompt: null, validation: { required: true } });

    expect(messagesOf(validateField(unprompted, PAGE, null))).toEqual([
      'Zip is a required field (page Page 1). Please fill in this field before attempting to leave the record, save data, or close the form.',
    ]);
  });

  it('accepts false for a required checkbox, because false is a value', () => {
    const consent = makeField({ fieldType: 'checkbox', name: 'Consent', prompt: 'Consent', validation: { required: true } });

    expect(validateField(consent, PAGE, false)).toEqual({ ok: true, value: false });
  });

  it('gives the type message, not the required message, for "" in a required number field', () => {
    const age = makeField({ fieldType: 'number', name: 'Age', prompt: 'Age', validation: { required: true } });

    expect(messagesOf(validateField(age, PAGE, ''))).toEqual([LegacyMessages.ENTER_VALID_NUMBER]);
  });

  it('checks a filled required field as any other', () => {
    expect(validateField(zip, PAGE, '12345')).toEqual({ ok: true, value: '12345' });
    expect(messagesOf(validateField(zip, PAGE, '123456'))).toEqual(['Zip code must be at most 5 characters.']);
  });
});

describe('validateField: type', () => {
  const count = makeField({ fieldType: 'number', name: 'Count', prompt: 'Count' });

  it.each([
    ['12', 12],
    [' 12 ', 12],
    ['+1.5', 1.5],
    ['.5', 0.5],
    ['1.', 1],
    ['1e2', 100],
  ] as const)('accepts the number draft %j as %j', (draft, value) => {
    expect(validateField(count, PAGE, draft)).toEqual({ ok: true, value });
  });

  it('accepts a finite number as a number draft', () => {
    expect(validateField(count, PAGE, 42.5)).toEqual({ ok: true, value: 42.5 });
  });

  it.each(['abc', '1,5', '--1', '0x10', '1e400', true, Number.NaN, Number.POSITIVE_INFINITY] as const)(
    'rejects %s as a number',
    (draft) => {
      expect(validateField(count, PAGE, draft)).toEqual({ ok: false, messages: [LegacyMessages.ENTER_VALID_NUMBER] });
    },
  );

  it('accepts an integral option index and rejects a fractional one', () => {
    const choice = makeField({
      fieldType: 'option',
      name: 'Choice',
      prompt: 'Choice',
      options: [
        { value: 0, label: 'A' },
        { value: 1, label: 'B' },
        { value: 2, label: 'C' },
      ],
    });

    expect(validateField(choice, PAGE, 2)).toEqual({ ok: true, value: 2 });
    expect(validateField(choice, PAGE, 1.5)).toEqual({ ok: false, messages: [LegacyMessages.ENTER_VALID_NUMBER] });
  });

  const visit = makeField({ fieldType: 'date', name: 'Visit', prompt: 'Visit date' });

  it.each(['2012-02-29', '1800-01-01'])('accepts the real date %s', (draft) => {
    expect(validateField(visit, PAGE, draft)).toEqual({ ok: true, value: draft });
  });

  it.each(['2011-02-29', '2012-13-01', '2012-04-31', '01-15-2011', '1799-12-31'])('rejects %s as a date', (draft) => {
    expect(validateField(visit, PAGE, draft)).toEqual({ ok: false, messages: [LegacyMessages.ENTER_VALID_DATE] });
  });

  it('keeps the legacy floor in the type check, not in isRealIsoDate', () => {
    expect(MINIMUM_DATE).toBe('1800-01-01');
    expect(isRealIsoDate('1799-12-31')).toBe(true);
    expect(isRealIsoDate('0001-01-01')).toBe(true);
    expect(isRealIsoDate('0000-01-01')).toBe(false);
    expect(isRealIsoDate('2011-02-29')).toBe(false);
    expect(isRealIsoDate('2012-2-29')).toBe(false);
  });

  it('rejects the string "true" for a checkbox', () => {
    const seen = makeField({ fieldType: 'checkbox', name: 'Seen', prompt: 'Seen' });

    expect(validateField(seen, PAGE, 'true')).toEqual({ ok: false, messages: ['Seen must be true or false.'] });
  });

  it.each(['text', 'multiline', 'legalValues'] as const)('rejects a number for a %s field', (fieldType) => {
    const note = makeField({ fieldType, name: 'Note', prompt: 'Note' });

    expect(validateField(note, PAGE, 5)).toEqual({ ok: false, messages: ['Note must be text.'] });
  });

  it('stops at a failed type check, so no later check reports', () => {
    const age = makeField({
      fieldType: 'number',
      name: 'Age',
      prompt: 'Age',
      validation: { lower: 0, upper: 120, pattern: '###' },
    });
    const phone = makeField({
      name: 'Phone',
      prompt: 'Phone Number',
      validation: { maxLength: 3, pattern: '###-###-####' },
    });

    expect(messagesOf(validateField(age, PAGE, 'abc'))).toEqual([LegacyMessages.ENTER_VALID_NUMBER]);
    expect(messagesOf(validateField(phone, PAGE, 12345678))).toEqual(['Phone Number must be text.']);
  });
});

describe('validateField: length', () => {
  const zip = makeField({ name: 'Zip', prompt: 'Zip code', validation: { maxLength: 5 } });

  it('rejects text longer than maxLength', () => {
    expect(validateField(zip, PAGE, '123456')).toEqual({
      ok: false,
      messages: ['Zip code must be at most 5 characters.'],
    });
    expect(validateField(zip, PAGE, '12345')).toEqual({ ok: true, value: '12345' });
  });

  it('counts UTF-16 code units, the unit of an nvarchar capacity', () => {
    const astral = String.fromCodePoint(0x1f600, 0x1f680);
    const note = makeField({ name: 'Note', prompt: 'Note', validation: { maxLength: 3 } });

    expect(astral.length).toBe(4);
    expect(messagesOf(validateField(note, PAGE, astral))).toEqual(['Note must be at most 3 characters.']);
    expect(validateField(makeField({ validation: { maxLength: 4 } }), PAGE, astral)).toEqual({
      ok: true,
      value: astral,
    });
  });
});

describe('validateField: number range and digit pattern', () => {
  const age = makeField({
    fieldType: 'number',
    name: 'Age',
    prompt: 'Age',
    validation: { lower: 0, upper: 120, pattern: '###' },
  });
  const ageRange = 'Value is not in the given range. Minimum Range: 0  Maximum Range: 120';

  it('reports a value above the upper bound with the bounds as canonical decimals', () => {
    expect(validateField(age, PAGE, 121)).toEqual({ ok: false, messages: [ageRange] });
    expect(rangeMessage(age)).toBe(ageRange);
    expect(validateField(age, PAGE, 120)).toEqual({ ok: true, value: 120 });
  });

  it('reports the range before the pattern', () => {
    expect(messagesOf(validateField(age, PAGE, 1000))).toEqual([
      ageRange,
      LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED,
    ]);
  });

  it('checks no range unless both bounds are set', () => {
    const lowerOnly = makeField({ fieldType: 'number', name: 'Age', prompt: 'Age', validation: { lower: 0 } });
    const upperOnly = makeField({ fieldType: 'number', name: 'Age', prompt: 'Age', validation: { upper: 120 } });

    expect(validateField(lowerOnly, PAGE, -5)).toEqual({ ok: true, value: -5 });
    expect(validateField(upperOnly, PAGE, 500)).toEqual({ ok: true, value: 500 });
  });

  it('formats a negative or exponent bound as the server does', () => {
    const offset = makeField({ fieldType: 'number', validation: { lower: -2.5, upper: 1e2 } });
    const message = 'Value is not in the given range. Minimum Range: 2.5  Maximum Range: 100';

    expect(rangeMessage(offset)).toBe(message);
    expect(validateField(offset, PAGE, -2.5)).toEqual({ ok: true, value: -2.5 });
    expect(validateField(offset, PAGE, -3)).toEqual({ ok: false, messages: [message] });
  });

  const fever = makeField({
    fieldType: 'number',
    name: 'FeverTemp',
    prompt: 'Fever temperature',
    validation: { lower: 80, upper: 110, pattern: '###.#' },
  });

  it('reports only the range for a value that fits the pattern', () => {
    expect(messagesOf(validateField(fever, PAGE, 111))).toEqual([
      'Value is not in the given range. Minimum Range: 80  Maximum Range: 110',
    ]);
  });

  it('judges the pattern by the canonical decimal of the value', () => {
    expect(messagesOf(validateField(fever, PAGE, 98.25))).toEqual([LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED]);
    expect(validateField(fever, PAGE, 98.2)).toEqual({ ok: true, value: 98.2 });
    expect(validateField(fever, PAGE, '9.82e1')).toEqual({ ok: true, value: 98.2 });
  });

  it('judges exponent drafts by their canonical decimal', () => {
    const tenths = makeField({ fieldType: 'number', validation: { pattern: '###.#' } });
    const units = makeField({ fieldType: 'number', validation: { pattern: '###' } });

    // 2.5e-3 is 0.0025: four fraction digits against one slot.
    expect(messagesOf(validateField(tenths, PAGE, '2.5e-3'))).toEqual([LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED]);
    expect(validateField(units, PAGE, '1e2')).toEqual({ ok: true, value: 100 });
    expect(messagesOf(validateField(units, PAGE, '1e3'))).toEqual([LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED]);
  });

  it('limits the typed draft of a None-pattern number to 39 characters', () => {
    const big = makeField({ fieldType: 'number', name: 'Big', prompt: 'Big', validation: { pattern: 'None' } });
    const thirtyNine = '1'.repeat(39);

    expect(validateField(big, PAGE, thirtyNine)).toEqual({ ok: true, value: Number(thirtyNine) });
    expect(messagesOf(validateField(big, PAGE, '1'.repeat(40)))).toEqual([
      LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED,
    ]);
  });
});

describe('validateField: text digit pattern', () => {
  const phone = makeField({ name: 'Phone', prompt: 'Phone Number', validation: { pattern: '###-###-####' } });
  const phonePattern = 'Phone Number must match the pattern ###-###-####.';

  it('accepts a value with a digit at every slot and the literals in place', () => {
    expect(validateField(phone, PAGE, '555-123-4567')).toEqual({ ok: true, value: '555-123-4567' });
  });

  it('rejects a value of another length, a non-digit or a non-ASCII digit', () => {
    expect(validateField(phone, PAGE, '5551234567')).toEqual({ ok: false, messages: [phonePattern] });
    expect(messagesOf(validateField(phone, PAGE, 'abc-def-ghij'))).toEqual([phonePattern]);
    // The server tests char.IsAsciiDigit, so ARABIC-INDIC DIGIT THREE is not a digit here either.
    expect(messagesOf(validateField(phone, PAGE, '555-123-456\u0663'))).toEqual([phonePattern]);
  });

  it('reports the length before the pattern', () => {
    const capped = makeField({
      name: 'Phone',
      prompt: 'Phone Number',
      validation: { maxLength: 20, pattern: '###-###-####' },
    });

    expect(messagesOf(validateField(capped, PAGE, '5'.repeat(21)))).toEqual([
      'Phone Number must be at most 20 characters.',
      phonePattern,
    ]);
  });

  it.each(['multiline', 'legalValues'] as const)('does not enforce a digit pattern on a %s field', (fieldType) => {
    const field = makeField({
      fieldType,
      name: 'Phone',
      prompt: 'Phone Number',
      validation: { pattern: '###-###-####' },
      options: fieldType === 'legalValues' ? [{ value: '5551234567', label: '5551234567' }] : null,
    });

    expect(classifyPattern(fieldType, '###-###-####')).toBe('unenforced');
    expect(validateField(field, PAGE, '5551234567')).toEqual({ ok: true, value: '5551234567' });
  });
});

describe('validateField: date range', () => {
  const bounds = { pattern: 'MM-DD-YYYY', lower: '2011-01-15', upper: '2012-12-31' };
  const interview = makeField({ fieldType: 'date', name: 'Interview', prompt: 'Interview date', validation: bounds });

  it.each([
    ['MM-DD-YYYY zzz', 'Value is not in the given range. Minimum Range: 2011-01-15  Maximum Range: 2012-12-31'],
    ['MM-DD-YYYY', 'Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012'],
  ] as const)('rejects an out-of-range draft locally with pattern %s', (pattern, message) => {
    const field = makeField({ fieldType: 'date', validation: { ...bounds, pattern } });

    expect(validateField(field, PAGE, '2013-01-01')).toEqual({ ok: false, messages: [message] });
  });

  it('accepts a date within the bounds', () => {
    expect(validateField(interview, PAGE, '2012-06-01')).toEqual({ ok: true, value: '2012-06-01' });
  });

  it('rejects every date under a lower-only bound, as legacy DateField.IsInRange does', () => {
    const lowerOnly = makeField({ fieldType: 'date', validation: { ...bounds, upper: null } });
    const lowerOnlyRange = 'Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: ';

    expect(messagesOf(validateField(lowerOnly, PAGE, '2020-01-01'))).toEqual([lowerOnlyRange]);
    expect(messagesOf(validateField(lowerOnly, PAGE, '2011-01-15'))).toEqual([lowerOnlyRange]);
    expect(lowerOnlyRange.endsWith('Maximum Range: ')).toBe(true);
  });

  it('reads a missing lower bound as the earliest date under an upper-only bound', () => {
    const upperOnly = makeField({ fieldType: 'date', validation: { ...bounds, lower: null } });

    expect(validateField(upperOnly, PAGE, '2012-01-01')).toEqual({ ok: true, value: '2012-01-01' });
    expect(messagesOf(validateField(upperOnly, PAGE, '2013-01-01'))).toEqual([
      'Value is not in the given range. Minimum Range:   Maximum Range: 12-31-2012',
    ]);
  });

  it.each([
    [null, null, '2020-01-01', []],
    [
      '0001-01-01', null, '2020-01-01',
      ['Value is not in the given range. Minimum Range: 01-01-0001  Maximum Range: '],
    ],
    [
      null, '0001-01-01', '2020-01-01',
      ['Value is not in the given range. Minimum Range:   Maximum Range: 01-01-0001'],
    ],
    [
      '0001-01-01', '0001-01-01', '1800-01-01',
      ['Value is not in the given range. Minimum Range: 01-01-0001  Maximum Range: 01-01-0001'],
    ],
    ['0001-01-01', '2012-12-31', '2012-01-01', []],
    [
      '2011-01-15', null, '2020-01-01',
      ['Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: '],
    ],
  ] as const)('checks DTO date bounds %s to %s against %s', (lower, upper, date, messages) => {
    const field = makeField({ fieldType: 'date', validation: { ...bounds, lower, upper } });

    expect(validateField(field, PAGE, date)).toEqual(
      messages.length === 0 ? { ok: true, value: date } : { ok: false, messages },
    );
  });

  it('writes the bounds as YYYY-MM-DD when the field has no pattern', () => {
    const plain = makeField({ fieldType: 'date', validation: { ...bounds, pattern: null } });
    const plainRange = 'Value is not in the given range. Minimum Range: 2011-01-15  Maximum Range: 2012-12-31';

    expect(messagesOf(validateField(plain, PAGE, '2013-01-01'))).toEqual([plainRange]);
    expect(rangeMessage(plain)).toBe(plainRange);
  });

  it('formats a date with a field pattern', () => {
    expect(formatDateWithPattern('2011-01-15', 'MM-DD-YYYY')).toBe('01-15-2011');
    expect(formatDateWithPattern('2011-01-15', null)).toBe('2011-01-15');
    expect(formatDateWithPattern('2011-02-30', 'MM-DD-YYYY')).toBe('');
  });

  // Keep these rows in sync with RangeMessageFormatsBoundsFromTheDefinition in RecordValidatorTests.cs.
  it.each([
    ['number', null, -2.5, 1e2,
      'Value is not in the given range. Minimum Range: 2.5  Maximum Range: 100'],
    ['date', 'YYYY-MM-DDK', '2011-01-15', null,
      'Value is not in the given range. Minimum Range: 2011-01-15  Maximum Range: '],
    ['date', 'MM-DD-YYYY', '2011-01-15', '2012-12-31',
      'Value is not in the given range. Minimum Range: 01-15-2011  Maximum Range: 12-31-2012'],
  ] as const)('formats %s range bounds with pattern %j', (fieldType, pattern, lower, upper, expected) => {
    const field = makeField({ fieldType, validation: { pattern, lower, upper } });

    expect(rangeMessage(field)).toBe(expected);
  });

  it.each(['YYYY-MM-DD z', 'YYYY-MM-DD zz', 'YYYY-MM-DD zzz', '%z', 'U'])(
    'uses ISO bound text in the range message for server-zone pattern %j',
    (pattern) => {
      const lowerOnly = makeField({ fieldType: 'date', validation: { ...bounds, pattern, upper: null } });
      const upperOnly = makeField({ fieldType: 'date', validation: { ...bounds, pattern, lower: null } });

      expect(formatDateWithPattern(bounds.lower, pattern)).toBeNull();
      expect(rangeMessage(lowerOnly)).toBe(
        'Value is not in the given range. Minimum Range: 2011-01-15  Maximum Range: ',
      );
      expect(rangeMessage(upperOnly)).toBe(
        'Value is not in the given range. Minimum Range:   Maximum Range: 2012-12-31',
      );
    },
  );

  it.each([
    ['%K', ''],
    ['o', '2011-01-15T00:00:00.0000000'],
    ['O', '2011-01-15T00:00:00.0000000'],
    ["YYYY 'zzz' \\z", '2011 zzz z'],
    ['YYYY zzz ffffffff', ''],
  ] as const)('formats Unspecified date text without a host-zone lookup for %j', (pattern, expected) => {
    expect(formatDateWithPattern(bounds.lower, pattern)).toBe(expected);
  });
});

describe('validateField: options', () => {
  it('accepts an option index in the list and rejects any other', () => {
    const choice = makeField({
      fieldType: 'option',
      name: 'Choice',
      prompt: 'Choice',
      options: [
        { value: 0, label: 'A' },
        { value: 1, label: 'B' },
      ],
    });

    expect(validateField(choice, PAGE, 1)).toEqual({ ok: true, value: 1 });
    expect(validateField(choice, PAGE, 2)).toEqual({ ok: false, messages: [LegacyMessages.INVALID_DROPDOWN_VALUE] });
    // Outside the smallint range of an option column, an integer can be no option at all.
    expect(messagesOf(validateField(choice, PAGE, 40000))).toEqual([LegacyMessages.INVALID_DROPDOWN_VALUE]);
  });

  it('accepts a legal value only as listed, with no case folding', () => {
    const answer = makeField({
      fieldType: 'legalValues',
      name: 'Answer',
      prompt: 'Answer',
      options: [
        { value: 'Yes', label: 'Yes' },
        { value: 'No', label: 'No' },
      ],
    });

    expect(validateField(answer, PAGE, 'Yes')).toEqual({ ok: true, value: 'Yes' });
    expect(messagesOf(validateField(answer, PAGE, 'yes'))).toEqual([LegacyMessages.INVALID_DROPDOWN_VALUE]);
    expect(messagesOf(validateField(answer, PAGE, 'Maybe'))).toEqual([LegacyMessages.INVALID_DROPDOWN_VALUE]);
  });

  it('admits no value for a field without an option list, as the server does', () => {
    const unlisted = makeField({ fieldType: 'legalValues', name: 'Answer', prompt: 'Answer', options: null });

    expect(messagesOf(validateField(unlisted, PAGE, 'Yes'))).toEqual([LegacyMessages.INVALID_DROPDOWN_VALUE]);
  });
});

describe('coerceFieldDraft', () => {
  it.each([
    ['option', -32768, -32768],
    ['option', 32767, 32767],
    ['option', -32769, null],
    ['option', 32768, null],
    ['option', 1.5, null],
    ['legalValues', 'Unlisted', 'Unlisted'],
    ['number', ' 1e2 ', 100],
    ['number', '1e400', null],
    ['date', '1800-01-01', '1800-01-01'],
    ['date', '1799-12-31', null],
    ['date', '2011-02-29', null],
    ['checkbox', false, false],
    ['checkbox', 'false', null],
    ['text', '', null],
    ['multiline', 7, null],
  ] as const)('coerces a %s draft of %j to %j without field validation', (fieldType, draft, expected) => {
    expect(coerceFieldDraft(makeField({ fieldType }), draft)).toBe(expected);
  });
});

describe('validateField: fields that are not validated', () => {
  it.each([
    ['read-only', makeField({ fieldType: 'number', validation: { required: true, readOnly: true, pattern: '###' } })],
    ['label', makeField({ fieldType: 'label', validation: { required: true } })],
    ['group', makeField({ fieldType: 'group', validation: { required: true } })],
    ['unsupported', makeField({ fieldType: 'unsupported', validation: { required: true } })],
  ] as const)('returns a %s field unchecked, even when required and empty', (_kind, field) => {
    for (const draft of [null, '', 'abc', 12345, true]) {
      expect(validateField(field, PAGE, draft)).toEqual({ ok: true, value: draft });
    }
  });
});

describe('classifyPattern', () => {
  it('classifies each pattern kind as FormDefinitionBuilder.ClassifyPattern does', () => {
    expect(classifyPattern('text', null)).toBe('none');
    expect(classifyPattern('number', 'None')).toBe('numberNoneLimit');
    expect(classifyPattern('number', '###.#')).toBe('numberDigits');
    expect(classifyPattern('text', '###-###-####')).toBe('textDigits');
    expect(classifyPattern('date', 'MM-DD-YYYY')).toBe('dateParts');
    expect(classifyPattern('text', 'AAA')).toBe('unenforced');
  });
});
