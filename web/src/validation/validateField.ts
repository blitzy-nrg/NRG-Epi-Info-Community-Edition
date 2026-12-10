import type { FieldDef, Scalar } from '../api/contract';
import { fieldTraits } from '../fields/fieldRegistry';
import {
  LegacyMessages,
  formatMessage,
  maxLengthMessage,
  patternMessage,
  requiredMessage,
  typeMessage,
} from './messages';

// The client copy of the per-field rules of src/EpiInfo.Domain/Validation/RecordValidator.cs, for feedback before a
// save; the server still enforces every rule. Messages follow the server's order, using YYYY-MM-DD for date bounds
// whose pattern needs the server's time zone. No locale API is used: number drafts pass a fixed grammar before
// Number reads them, and dates are judged and formatted by integer arithmetic on their YYYY-MM-DD text, never
// through a Date, which would bring in time zones and two-digit-year rules.

/**
 * What a field control holds, the value RecordValidator receives once validateField has typed it: the typed string
 * for text, multiline, legal-values and date fields (a date input's YYYY-MM-DD); the typed string, or a number
 * from a loaded record or a check-code assignment, for number fields; a boolean for checkboxes; the 0-based integer
 * index for option fields; null when empty.
 */
export type FieldDraft = string | number | boolean | null;

/** The result of validateField: the JSON scalar to send, or the messages RecordValidator reports for the field. */
export type FieldCheck = { ok: true; value: Scalar } | { ok: false; messages: string[] };

/** How a field's pattern is enforced, as FormDefinitionBuilder's PatternKind. */
export type PatternKind = 'none' | 'numberDigits' | 'numberNoneLimit' | 'textDigits' | 'dateParts' | 'unenforced';

/** The earliest date a date field accepts, as FieldValueCodec.MinimumDate; legacy rejects earlier dates. */
export const MINIMUM_DATE = '1800-01-01';

type FieldType = FieldDef['fieldType'];

type CalendarDate = { year: number; month: number; day: number };

// DateTime.MinValue, the comparison value for a null or unreadable date bound.
const UNSET_DATE_BOUND = '0001-01-01';

// RecordValidator.NoneMaskTextLimit: legacy rejects the typed text of a None-pattern number above 39 characters.
const NONE_MASK_TEXT_LIMIT = 39;

// The smallint range of an option column; an integral index outside it can be no option (DecodeStatus.NotAnOption).
const OPTION_MIN = -32768;
const OPTION_MAX = 32767;

// Without the u flag, \d is ASCII only, and without the m flag, $ matches only at the end of the text.
// Require the point before the optional fractional digit run so the integer and fraction runs cannot overlap.
const NUMBER_DRAFT = /^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$/;
const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/;

// FormDefinitionBuilder.NoneNumberPattern and TextMaskCharacters: a text pattern holding any MaskedTextBox mask
// character other than the digit slot is not a digit pattern.
const NONE_NUMBER_PATTERN = 'None';
const TEXT_MASK_CHARACTERS = ['0', '9', 'L', '?', '&', 'C', 'A', 'a', '<', '>', '|', '\\'];

// char.IsLetterOrDigit: a Unicode letter or decimal digit. It is tested on one UTF-16 code unit at a time, as .NET
// tests a char, so a lone surrogate is neither.
const LETTER_OR_DIGIT = /^[\p{L}\p{Nd}]$/u;

const DAYS_IN_MONTH = [31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];

/**
 * The canonical decimal of a finite number, as FieldValueCodec.CanonicalDecimal: the shortest round-trip digits, in
 * plain notation, unsigned. A non-finite number is a programming error and throws a RangeError.
 */
export function canonicalDecimal(n: number): string {
  if (!Number.isFinite(n)) {
    throw new RangeError('The number must be finite.');
  }

  // String(n) writes the shortest round-trip digits, as .NET's "R" format does. The runtimes switch to exponent
  // notation at different magnitudes, and expanding the exponent makes both agree. String(-0) is already "0".
  let text = String(n);
  if (text.startsWith('-')) {
    text = text.slice(1);
  }

  const exponentAt = text.indexOf('e');
  if (exponentAt >= 0) {
    text = expandExponent(text.slice(0, exponentAt), Number(text.slice(exponentAt + 1)));
  }

  return normaliseDecimal(text);
}

function expandExponent(mantissa: string, exponent: number): string {
  const dot = mantissa.indexOf('.');
  const integerPart = dot >= 0 ? mantissa.slice(0, dot) : mantissa;
  const fractionPart = dot >= 0 ? mantissa.slice(dot + 1) : '';
  const digits = integerPart + fractionPart;
  const point = integerPart.length + exponent;

  if (point <= 0) {
    return `0.${'0'.repeat(-point)}${digits}`;
  }

  if (point >= digits.length) {
    return digits + '0'.repeat(point - digits.length);
  }

  return `${digits.slice(0, point)}.${digits.slice(point)}`;
}

// Keeps one integer digit, and drops trailing fraction zeros and a bare point.
function normaliseDecimal(text: string): string {
  const dot = text.indexOf('.');
  const integerDigits = (dot >= 0 ? text.slice(0, dot) : text).replace(/^0+/, '');
  const fractionDigits = dot >= 0 ? text.slice(dot + 1).replace(/0+$/, '') : '';
  const integerPart = integerDigits.length === 0 ? '0' : integerDigits;
  return fractionDigits.length === 0 ? integerPart : `${integerPart}.${fractionDigits}`;
}

/**
 * Reads a typed number draft as the number the server receives, as FieldValueCodec.Decode reads a JSON number: the
 * trimmed draft must match the number grammar and give a finite double, or the result is null.
 */
export function parseNumberDraft(draft: string): number | null {
  const trimmed = draft.trim();
  if (!NUMBER_DRAFT.test(trimmed)) {
    return null;
  }

  const value = Number(trimmed);
  return Number.isFinite(value) ? value : null;
}

/**
 * Whether a draft is empty, as FieldValueCodec.Decode's DecodeStatus.Empty: null for every type, and "" for text,
 * multiline, legal-values and date fields only. For number, option and checkbox fields "" is a type failure, as a
 * JSON string is on the server, so their controls store null when the user clears them.
 */
export function isEmptyDraft(field: FieldDef, draft: FieldDraft): boolean {
  if (draft === null) {
    return true;
  }

  return draft === '' && fieldTraits(field.fieldType).emptyStringIsEmpty;
}

/** Whether text is exactly YYYY-MM-DD naming a real date from 0001-01-01, as FieldValueCodec.TryParseIsoDate. */
export function isRealIsoDate(text: string): boolean {
  return parseIsoDate(text) !== null;
}

function parseIsoDate(text: string): CalendarDate | null {
  if (!ISO_DATE.test(text)) {
    return null;
  }

  const year = Number(text.slice(0, 4));
  const month = Number(text.slice(5, 7));
  const day = Number(text.slice(8, 10));

  // Year 0000 is no DateTime year, so TryParseIsoDate rejects it.
  if (year < 1 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) {
    return null;
  }

  return { year, month, day };
}

function daysInMonth(year: number, month: number): number {
  const leap = (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0;
  return month === 2 && leap ? 29 : DAYS_IN_MONTH[month - 1];
}

/** How a field's pattern is enforced, as FormDefinitionBuilder.ClassifyPattern. */
export function classifyPattern(fieldType: FieldType, pattern: string | null): PatternKind {
  const traits = fieldTraits(fieldType);
  if (pattern === null || pattern === '' || traits.valueFamily === 'none') {
    return 'none';
  }

  switch (traits.patternRule) {
    case 'numberMask':
      if (pattern === NONE_NUMBER_PATTERN) {
        return 'numberNoneLimit';
      }

      return isDigitCountPattern(pattern) ? 'numberDigits' : 'unenforced';
    case 'textMask':
      return isTextDigitPattern(pattern) ? 'textDigits' : 'unenforced';
    case 'dateParts':
      return hasEachDatePartOnce(pattern) ? 'dateParts' : 'unenforced';
    case 'none':
      return 'unenforced';
  }
}

// One or more digit slots with at most one point, and nothing else.
function isDigitCountPattern(pattern: string): boolean {
  let slots = 0;
  let points = 0;
  for (const unit of pattern) {
    if (unit === '#') {
      slots++;
    } else if (unit === '.') {
      points++;
    } else {
      return false;
    }
  }

  return slots > 0 && points <= 1;
}

function isTextDigitPattern(pattern: string): boolean {
  return pattern.includes('#') && !TEXT_MASK_CHARACTERS.some((mask) => pattern.includes(mask));
}

// The runs of letters and digits must be exactly MM, DD and YYYY, case-sensitive, each once; every other character
// separates them. A pattern missing a part, repeating one, or holding another letter or digit (a time part, say)
// is not a date-parts pattern.
function hasEachDatePartOnce(pattern: string): boolean {
  let month = 0;
  let day = 0;
  let year = 0;
  let start = 0;
  while (start < pattern.length) {
    if (!isLetterOrDigit(pattern[start])) {
      start++;
      continue;
    }

    let end = start;
    while (end < pattern.length && isLetterOrDigit(pattern[end])) {
      end++;
    }

    switch (pattern.slice(start, end)) {
      case 'MM':
        month++;
        break;
      case 'DD':
        day++;
        break;
      case 'YYYY':
        year++;
        break;
      default:
        return false;
    }

    start = end;
  }

  return month === 1 && day === 1 && year === 1;
}

function isLetterOrDigit(unit: string): boolean {
  return LETTER_OR_DIGIT.test(unit);
}

// The invariant culture's names, which .NET's custom date format writes for MMM, MMMM, ddd and dddd.
const MONTH_NAMES = [
  'January', 'February', 'March', 'April', 'May', 'June',
  'July', 'August', 'September', 'October', 'November', 'December',
];
const MONTH_ABBREVIATIONS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const DAY_NAMES = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];
const DAY_ABBREVIATIONS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];

// The invariant culture's standard date formats for an Unspecified date at midnight. "U" is handled apart
// because it converts to UTC from the server's time zone.
const STANDARD_DATE_FORMATS: ReadonlyMap<string, string> = new Map([
  ['d', 'MM/dd/yyyy'],
  ['D', 'dddd, dd MMMM yyyy'],
  ['f', 'dddd, dd MMMM yyyy HH:mm'],
  ['F', 'dddd, dd MMMM yyyy HH:mm:ss'],
  ['g', 'MM/dd/yyyy HH:mm'],
  ['G', 'MM/dd/yyyy HH:mm:ss'],
  ['m', 'MMMM dd'],
  ['M', 'MMMM dd'],
  ['o', "yyyy'-'MM'-'dd'T'HH':'mm':'ss.fffffffK"],
  ['O', "yyyy'-'MM'-'dd'T'HH':'mm':'ss.fffffffK"],
  ['r', "ddd, dd MMM yyyy HH':'mm':'ss 'GMT'"],
  ['R', "ddd, dd MMM yyyy HH':'mm':'ss 'GMT'"],
  ['s', "yyyy'-'MM'-'dd'T'HH':'mm':'ss"],
  ['t', 'HH:mm'],
  ['T', 'HH:mm:ss'],
  ['u', "yyyy'-'MM'-'dd HH':'mm':'ss'Z'"],
  ['y', 'yyyy MMMM'],
  ['Y', 'yyyy MMMM'],
]);

// Sakamoto's month offsets for the day of the week in the proleptic Gregorian calendar that DateTime uses.
const WEEKDAY_OFFSETS = [0, 3, 2, 5, 0, 3, 5, 1, 4, 6, 2, 4];

// The most fraction digits an f or F run may write; a longer run is a FormatException in .NET.
const MAX_FRACTION_DIGITS = 7;

type DateFormatStatus = 'ok' | 'invalid';

type FormatOutput = { text: string; needsServerZone: boolean };

/**
 * Formats a YYYY-MM-DD bound like ValidationMessages.FormatBound: as an Unspecified date at midnight, in the
 * invariant culture, using FormDefinitionBuilder.LegacyDateFormat (e.g. MM-DD-YYYY writes 2011-01-15 as
 * 01-15-2011). A null pattern uses YYYY-MM-DD. An invalid date or format gives an empty string; a format that
 * needs the server's time zone gives null.
 */
export function formatDateWithPattern(iso: string, pattern: string | null): string | null {
  const date = parseIsoDate(iso);
  if (date === null) {
    return '';
  }

  let format = legacyDateFormat(pattern);

  // A one-character format is a .NET standard format, not a custom one.
  if (format.length === 1) {
    if (format === 'U') {
      return null;
    }

    const expansion = STANDARD_DATE_FORMATS.get(format);
    if (expansion === undefined) {
      return '';
    }

    format = expansion;
  }

  const output: FormatOutput = { text: '', needsServerZone: false };
  if (formatCustomDate(date, format, output) === 'invalid') {
    return '';
  }

  return output.needsServerZone ? null : output.text;
}

// FormDefinitionBuilder.LegacyDateFormat, which repeats legacy DateField.GetRange: each '-' becomes the quoted
// literal, then Y becomes y and D becomes d. A null or empty pattern formats as yyyy-MM-dd.
function legacyDateFormat(pattern: string | null): string {
  if (pattern === null || pattern === '') {
    return 'yyyy-MM-dd';
  }

  return pattern.replaceAll('-', "'-'").replaceAll('Y', 'y').replaceAll('D', 'd');
}

// .NET's custom date format (DateTimeFormat.FormatCustomized) under the invariant culture, for an Unspecified
// bound at midnight. K writes nothing; z runs need the server's time zone. Read the whole format so an invalid
// specifier still produces an empty bound rather than the bound's YYYY-MM-DD text.
function formatCustomDate(date: CalendarDate, format: string, output: FormatOutput): DateFormatStatus {
  let i = 0;
  while (i < format.length) {
    const specifier = format[i];
    let tokenLength = 1;
    switch (specifier) {
      case 'y':
        tokenLength = repeatLength(format, i);
        output.text += tokenLength <= 2
          ? padDigits(date.year % 100, tokenLength)
          : padDigits(date.year, tokenLength);
        break;
      case 'M':
        tokenLength = repeatLength(format, i);
        output.text += tokenLength <= 2
          ? padDigits(date.month, tokenLength)
          : (tokenLength === 3 ? MONTH_ABBREVIATIONS : MONTH_NAMES)[date.month - 1];
        break;
      case 'd':
        tokenLength = repeatLength(format, i);
        output.text += tokenLength <= 2
          ? padDigits(date.day, tokenLength)
          : (tokenLength === 3 ? DAY_ABBREVIATIONS : DAY_NAMES)[dayOfWeek(date)];
        break;
      case 'h':
        // Midnight is hour 12 on the 12-hour clock.
        tokenLength = repeatLength(format, i);
        output.text += padDigits(12, Math.min(tokenLength, 2));
        break;
      case 'H':
      case 'm':
      case 's':
        tokenLength = repeatLength(format, i);
        output.text += padDigits(0, Math.min(tokenLength, 2));
        break;
      case 'f':
      case 'F':
        tokenLength = repeatLength(format, i);
        if (tokenLength > MAX_FRACTION_DIGITS) {
          return 'invalid';
        }

        if (specifier === 'f') {
          output.text += '0'.repeat(tokenLength);
        } else if (output.text.endsWith('.')) {
          // F writes no zero digits, and then drops the point that would have preceded them.
          output.text = output.text.slice(0, -1);
        }

        break;
      case 't':
        tokenLength = repeatLength(format, i);
        output.text += tokenLength === 1 ? 'A' : 'AM';
        break;
      case 'g':
        tokenLength = repeatLength(format, i);
        output.text += 'A.D.';
        break;
      case 'K':
        break;
      case 'z':
        tokenLength = repeatLength(format, i);
        output.needsServerZone = true;
        break;
      case ':':
      case '/':
        // The invariant time and date separators.
        output.text += specifier;
        break;
      case "'":
      case '"': {
        const quotedLength = appendQuoted(format, i, output);
        if (quotedLength === null) {
          return 'invalid';
        }

        tokenLength = quotedLength;
        break;
      }
      case '%': {
        // "%x" applies the single character x as a custom format of its own.
        if (i + 1 >= format.length || format[i + 1] === '%') {
          return 'invalid';
        }

        const status = formatCustomDate(date, format[i + 1], output);
        if (status !== 'ok') {
          return status;
        }

        tokenLength = 2;
        break;
      }
      case '\\':
        if (i + 1 >= format.length) {
          return 'invalid';
        }

        output.text += format[i + 1];
        tokenLength = 2;
        break;
      default:
        output.text += specifier;
        break;
    }

    i += tokenLength;
  }

  return 'ok';
}

function repeatLength(format: string, start: number): number {
  let end = start + 1;
  while (end < format.length && format[end] === format[start]) {
    end++;
  }

  return end - start;
}

function padDigits(value: number, minimumDigits: number): string {
  return String(value).padStart(minimumDigits, '0');
}

// Appends a quoted literal, in which a backslash escapes the next character, and returns the characters it spans,
// or null when the closing quote or an escaped character is missing.
function appendQuoted(format: string, start: number, output: FormatOutput): number | null {
  const quote = format[start];
  let position = start + 1;
  while (position < format.length) {
    const unit = format[position];
    position++;
    if (unit === quote) {
      return position - start;
    }

    if (unit === '\\') {
      if (position >= format.length) {
        return null;
      }

      output.text += format[position];
      position++;
    } else {
      output.text += unit;
    }
  }

  return null;
}

// 0 is Sunday.
function dayOfWeek({ year, month, day }: CalendarDate): number {
  const y = month < 3 ? year - 1 : year;
  return (y + Math.floor(y / 4) - Math.floor(y / 100) + Math.floor(y / 400) + WEEKDAY_OFFSETS[month - 1] + day) % 7;
}

/**
 * The range message of a number or date field, as ValidationMessages.Range. A date bound whose pattern needs
 * the server's time zone is shown as its YYYY-MM-DD text instead.
 */
export function rangeMessage(field: FieldDef): string {
  const { lower, upper } = field.validation;
  return formatMessage(
    LegacyMessages.VALUE_NOT_IN_RANGE,
    formatBound(field, lower) ?? (typeof lower === 'string' ? lower : ''),
    formatBound(field, upper) ?? (typeof upper === 'string' ? upper : ''),
  );
}

// ValidationMessages.FormatBound: a number bound as its unsigned canonical decimal; a date bound with the field's
// pattern, or null when the pattern needs the server's time zone; "" for a null or unreadable bound.
function formatBound(field: FieldDef, bound: number | string | null): string | null {
  if (bound === null) {
    return '';
  }

  switch (fieldTraits(field.fieldType).rangeRule) {
    case 'number':
      if (typeof bound !== 'number' || !Number.isFinite(bound)) {
        return '';
      }

      return canonicalDecimal(bound);
    case 'date':
      return typeof bound === 'string' ? formatDateWithPattern(bound, field.validation.pattern) : '';
    default:
      return '';
  }
}

// The outcome of reading a non-empty draft as its field's JSON value, as FieldValueCodec.Decode's DecodeStatus.
type DecodedDraft =
  | { status: 'value'; value: string | number | boolean }
  | { status: 'typeMismatch' }
  | { status: 'notAnOption' };

const TYPE_MISMATCH: DecodedDraft = { status: 'typeMismatch' };
const NOT_AN_OPTION: DecodedDraft = { status: 'notAnOption' };

/**
 * Validates one field's draft as RecordValidator.CheckField validates its value, and types the value to send.
 *
 * The checks run in the server's order: required, which alone is reported for an empty required field; then, for
 * a non-empty draft, type, which ends the checks when it fails; then length, range, pattern and options. Date range
 * failures are reported even when bound formatting requires the server's time zone. On an existing record the caller
 * passes the displayed value, the stored value overlaid with the edits, which is the value the server's required gate
 * judges for an edited field.
 *
 * Label, group and unsupported fields hold no value, and a read-only field's value is never sent, because the server
 * drops it. They are returned unchecked with the draft as given. For a required read-only field the server
 * judges its stored value, or NULL on a new record, which a draft cannot show; judging the draft instead could block
 * a save the server accepts, for example after check code cleared the field, so the server's own 400 reports it.
 */
export function validateField(field: FieldDef, pageName: string, draft: FieldDraft): FieldCheck {
  if (fieldTraits(field.fieldType).valueFamily === 'none' || field.validation.readOnly) {
    return { ok: true, value: draft };
  }

  if (draft === null || isEmptyDraft(field, draft)) {
    return field.validation.required
      ? { ok: false, messages: [requiredMessage(field, pageName)] }
      : { ok: true, value: null };
  }

  const decoded = decodeDraft(field.fieldType, draft);
  if (decoded.status === 'notAnOption') {
    return { ok: false, messages: [LegacyMessages.INVALID_DROPDOWN_VALUE] };
  }

  if (decoded.status === 'typeMismatch') {
    return { ok: false, messages: [typeMessage(field)] };
  }

  const { value } = decoded;
  const messages: string[] = [];
  if (exceedsMaxLength(field, value)) {
    messages.push(maxLengthMessage(field));
  }

  if (!isInRange(field, value)) {
    messages.push(rangeMessage(field));
  }

  const patternFailure = patternFailureOf(field, value, draft);
  if (patternFailure !== null) {
    messages.push(patternFailure);
  }

  if (!isAmongOptions(field, value)) {
    messages.push(LegacyMessages.INVALID_DROPDOWN_VALUE);
  }

  return messages.length > 0 ? { ok: false, messages } : { ok: true, value };
}

/**
 * Coerces a draft to its JSON scalar without applying required, length, configured bounds, pattern or option
 * membership checks. Empty drafts become null. Ill-typed drafts and option integers outside smallint become null
 * to keep the complete field-event record acceptable; the endpoint would reject either with `bad_request`.
 */
export function coerceFieldDraft(field: FieldDef, draft: FieldDraft): Scalar {
  if (draft === null || isEmptyDraft(field, draft)) {
    return null;
  }

  const decoded = decodeDraft(field.fieldType, draft);
  return decoded.status === 'value' ? decoded.value : null;
}

function decodeDraft(type: FieldType, draft: string | number | boolean): DecodedDraft {
  switch (fieldTraits(type).valueFamily) {
    case 'text':
      return typeof draft === 'string' ? { status: 'value', value: draft } : TYPE_MISMATCH;
    case 'date':
      // ISO dates of four-digit years compare as text in calendar order.
      return typeof draft === 'string' && isRealIsoDate(draft) && draft >= MINIMUM_DATE
        ? { status: 'value', value: draft }
        : TYPE_MISMATCH;
    case 'number': {
      const number = numberOf(draft);
      return number === null ? TYPE_MISMATCH : { status: 'value', value: number };
    }
    case 'index': {
      const index = numberOf(draft);
      if (index === null || !Number.isInteger(index)) {
        return TYPE_MISMATCH;
      }

      return index < OPTION_MIN || index > OPTION_MAX ? NOT_AN_OPTION : { status: 'value', value: index };
    }
    case 'boolean':
      return typeof draft === 'boolean' ? { status: 'value', value: draft } : TYPE_MISMATCH;
    case 'none':
      return TYPE_MISMATCH;
  }
}

// A typed number draft is read with the number grammar; a number draft must be finite; a boolean is no number.
function numberOf(draft: string | number | boolean): number | null {
  if (typeof draft === 'string') {
    return parseNumberDraft(draft);
  }

  return typeof draft === 'number' && Number.isFinite(draft) ? draft : null;
}

// String length counts UTF-16 code units, the unit of an nchar or nvarchar capacity; the effective maximum length
// already includes the column's capacity.
function exceedsMaxLength(field: FieldDef, value: string | number | boolean): boolean {
  const { maxLength } = field.validation;
  return fieldTraits(field.fieldType).checksTextLength && maxLength !== null
    && typeof value === 'string' && value.length > maxLength;
}

function isInRange(field: FieldDef, value: string | number | boolean): boolean {
  const { rangeRule } = fieldTraits(field.fieldType);
  if (rangeRule === 'number' && typeof value === 'number') {
    return isInNumberRange(field, value);
  }

  if (rangeRule === 'date' && typeof value === 'string') {
    return isInDateRange(field, value);
  }

  return true;
}

// Legacy checks a number range only when both bounds are set, and both bounds are inclusive.
function isInNumberRange(field: FieldDef, value: number): boolean {
  const { lower, upper } = field.validation;
  if (typeof lower !== 'number' || !Number.isFinite(lower) || typeof upper !== 'number' || !Number.isFinite(upper)) {
    return true;
  }

  return !(value < lower || value > upper);
}

// Skip the date range check only when both bounds are null. Otherwise compare inclusively, using
// DateTime.MinValue for a null or unreadable bound as legacy DateField.IsInRange does for an unset bound.
// An explicit 0001-01-01 is checked; a lower-only bound rejects every valid input date, preserving a legacy defect.
function isInDateRange(field: FieldDef, value: string): boolean {
  if (field.validation.lower === null && field.validation.upper === null) {
    return true;
  }

  return dateBoundOf(field.validation.lower) <= value && value <= dateBoundOf(field.validation.upper);
}

function dateBoundOf(bound: number | string | null): string {
  return typeof bound === 'string' && isRealIsoDate(bound) ? bound : UNSET_DATE_BOUND;
}

// The message of a failed pattern check, or null when the value fits or no rule applies.
function patternFailureOf(
  field: FieldDef,
  value: string | number | boolean,
  draft: string | number | boolean,
): string | null {
  const { pattern } = field.validation;
  if (pattern === null) {
    return null;
  }

  const kind = classifyPattern(field.fieldType, pattern);
  let fits: boolean;
  switch (kind) {
    case 'numberDigits':
      fits = typeof value !== 'number' || fitsDigitPattern(pattern, value);
      break;
    case 'numberNoneLimit': {
      // The client checks the untrimmed draft; the server checks the raw JSON token.
      // JSON.stringify can produce a longer token than the draft, but a finite number's token
      // is at most 25 characters, so it always fits the server's 39-character limit.
      const text = typeof draft === 'string' ? draft : String(draft);
      fits = text.length <= NONE_MASK_TEXT_LIMIT;
      break;
    }
    case 'textDigits':
      fits = typeof value !== 'string' || fitsTextDigitPattern(pattern, value);
      break;
    default:
      // A date pattern only fixes its display; the type check already admits exactly the real dates.
      fits = true;
      break;
  }

  if (fits) {
    return null;
  }

  return kind === 'textDigits' ? patternMessage(field) : LegacyMessages.MAX_NONE_MASK_DIGITS_EXCEEDED;
}

// The canonical decimal's integer digits (a lone 0 before the point counts as one) may not exceed the slots before
// the pattern's point, nor its fraction digits the slots after it.
function fitsDigitPattern(pattern: string, value: number): boolean {
  const point = pattern.indexOf('.');
  const integerSlots = countDigitSlots(point < 0 ? pattern : pattern.slice(0, point));
  const fractionSlots = point < 0 ? 0 : countDigitSlots(pattern.slice(point + 1));

  const canonical = canonicalDecimal(value);
  const dot = canonical.indexOf('.');
  const integerDigits = Math.max(1, dot < 0 ? canonical.length : dot);
  const fractionDigits = dot < 0 ? 0 : canonical.length - dot - 1;

  return integerDigits <= integerSlots && fractionDigits <= fractionSlots;
}

function countDigitSlots(part: string): number {
  let slots = 0;
  for (const unit of part) {
    if (unit === '#') {
      slots++;
    }
  }

  return slots;
}

// Same length, an ASCII digit at every slot and the identical character elsewhere, compared by UTF-16 code unit.
function fitsTextDigitPattern(pattern: string, text: string): boolean {
  if (text.length !== pattern.length) {
    return false;
  }

  for (let i = 0; i < pattern.length; i++) {
    const fits = pattern[i] === '#' ? text[i] >= '0' && text[i] <= '9' : text[i] === pattern[i];
    if (!fits) {
      return false;
    }
  }

  return true;
}

// Option values are 0-based indexes, compared numerically; legal values must equal a choice exactly, with no
// trimming or case folding. A field without an option list admits no value.
function isAmongOptions(field: FieldDef, value: string | number | boolean): boolean {
  const options = field.options ?? [];
  switch (fieldTraits(field.fieldType).optionMembership) {
    case 'index':
      return options.some((option) => typeof option.value === 'number' && option.value === value);
    case 'exact':
      return options.some((option) => typeof option.value === 'string' && option.value === value);
    case 'none':
      return true;
  }
}
