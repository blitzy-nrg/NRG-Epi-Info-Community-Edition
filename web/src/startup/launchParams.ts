import type { FormSummary } from '../api/contract';

// The legacy Enter command-line switches as URL query parameters. Epi.Windows.Enter/EntryPoint.cs `Main` read
// `title`, `project`, `view` and `record` through Epi.Windows/CommandLine.cs. Here `view` names the form
// (FormSummary.name) and `record` is its 1-based "[n] of N" position; `project` is replaced by the configured
// connection string and `title` is dropped, so both are ignored. App.tsx reads these at start-up and opens the
// form; this module only parses and looks up, and calls no API.

export type LaunchParams = { view: string | null; record: number | null };

const DIGITS = /^[0-9]+$/;

/**
 * Reads the launch parameters from a location search string, with or without its leading `?`.
 *
 * Names match ignoring case and values are trimmed, as CommandLine lower-cases switch names and trims values.
 * Legacy GetArgument throws on a repeated switch and aborts startup. Here only the repeated member becomes null
 * (counting case variants): a repeated `view` leaves the forms list visible, while a repeated `record` still lets
 * a valid `view` open at position 1.
 */
export function readLaunchParams(search: string): LaunchParams {
  const views: string[] = [];
  const records: string[] = [];
  for (const [name, value] of new URLSearchParams(search)) {
    const key = name.toLowerCase();
    if (key === 'view') {
      views.push(value);
    } else if (key === 'record') {
      records.push(value);
    }
  }
  return { view: parseView(single(views)), record: parseRecord(single(records)) };
}

/**
 * Returns the first form, in list order, whose name equals `view` ignoring case, or null when none does.
 * `toLowerCase` is locale-independent, so the match never depends on the browser's language.
 */
export function findLaunchForm(forms: readonly FormSummary[], view: string): FormSummary | null {
  const wanted = view.trim().toLowerCase();
  if (wanted === '') {
    return null;
  }
  return forms.find((form) => form.name.toLowerCase() === wanted) ?? null;
}

function single(values: readonly string[]): string | null {
  return values.length === 1 ? values[0] : null;
}

function parseView(raw: string | null): string | null {
  const view = raw?.trim() ?? '';
  return view === '' ? null : view;
}

// Only a positive integer within the safe range is a position. Anything else, including the `*` legacy passed
// for a new record, yields null, and App.tsx then opens the form at its first record.
function parseRecord(raw: string | null): number | null {
  const text = raw?.trim() ?? '';
  if (!DIGITS.test(text)) {
    return null;
  }
  const position = Number(text);
  return Number.isSafeInteger(position) && position >= 1 ? position : null;
}
