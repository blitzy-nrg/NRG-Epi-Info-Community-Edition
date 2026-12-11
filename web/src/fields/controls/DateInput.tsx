import { useLayoutEffect, useRef } from 'react';
import type { FocusEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

type FieldDraft = FieldControlProps['draft'];
const INVALID_DATE_DRAFT = 'invalid-date';

function draftFrom(input: HTMLInputElement): FieldDraft {
  if (input.value !== '') {
    return input.value;
  }
  return input.validity.badInput ? INVALID_DATE_DRAFT : null;
}

/**
 * The control of a `date` field: a browser date input whose value is the draft's YYYY-MM-DD text, the form the
 * values shape sends. The field's display pattern (such as MM-DD-YYYY) is not rendered or parsed here; the browser
 * shows the date in the user's locale and reports a complete date as YYYY-MM-DD.
 *
 * A genuinely empty input is the empty draft, null, never today's date. The browser also reports "" for
 * incomplete or unconvertible input, but sets validity.badInput. Preserve that case as an invalid draft for
 * validateField without writing it back to the native date input. Reconcile on keyup and blur too, because
 * typing or clearing individual segments can leave the browser value unchanged.
 * A page switch remounts the control with blank segments because the browser cannot restore partial input
 * programmatically. The draft stays invalid until the user types or clears it with Backspace/Delete, so Save
 * reports "Please enter a valid date." instead of storing null.
 *
 * No min or max is set from the field's bounds. validateField owns the range check, its message formatted with the
 * field pattern, and the 1800-01-01 floor; a browser constraint would restrict the picker and mark dates invalid by
 * a rule that differs from the server's (a lower-only bound rejects every date there).
 */
export function DateInput({
  inputId,
  draft,
  disabled,
  required,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
}: FieldControlProps): JSX.Element {
  const inputRef = useRef<HTMLInputElement>(null);
  const sawNativeContent = useRef(false);
  const hasClearIntent = useRef(false);

  useLayoutEffect(() => {
    const input = inputRef.current;
    if (input?.validity.badInput && draft !== INVALID_DATE_DRAFT) {
      // React skips writing an unchanged empty value; an external draft must still replace partial segments.
      input.value = typeof draft === 'string' ? draft : '';
    }
  }, [draft]);

  function reconcileDraft(input: HTMLInputElement): boolean {
    const next = draftFrom(input);
    if (next !== null) {
      sawNativeContent.current = true;
    } else if (draft === INVALID_DATE_DRAFT && !sawNativeContent.current && !hasClearIntent.current) {
      return false;
    }
    if (next === (typeof draft === 'string' ? draft : null)) {
      return false;
    }
    onChange(next);
    return true;
  }

  function handleBlur(event: FocusEvent<HTMLInputElement>): void {
    const input = event.currentTarget;
    const changed = reconcileDraft(input);
    if (onBlur === undefined) {
      return;
    }
    if (changed) {
      // React batches a blur-only edit; wait for the draft to render before the caller validates it.
      queueMicrotask(() => {
        if (inputRef.current === input) {
          onBlur();
        }
      });
    } else {
      onBlur();
    }
  }

  return (
    <input
      type="date"
      id={inputId}
      className="field-control"
      ref={inputRef}
      value={typeof draft === 'string' && draft !== INVALID_DATE_DRAFT ? draft : ''}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={(event) => reconcileDraft(event.currentTarget)}
      onKeyDown={(event) => {
        if (event.key === 'Backspace' || event.key === 'Delete') {
          hasClearIntent.current = true;
        }
      }}
      onKeyUp={(event) => reconcileDraft(event.currentTarget)}
      onFocus={onFocus}
      onBlur={handleBlur}
    />
  );
}
