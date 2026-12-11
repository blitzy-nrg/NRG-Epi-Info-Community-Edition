import { useRef } from 'react';
import type { ChangeEvent, MouseEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

// An empty legal-values selection becomes null in the draft, as in a loaded record and validateField.
const EMPTY_CHOICE = '';

// The empty choice's accessible name; its value stays EMPTY_CHOICE.
const EMPTY_LABEL = 'No selection';

function toDraft(value: string): string | null {
  return value === EMPTY_CHOICE ? null : value;
}

/**
 * The control of a `legalValues` field: a native `<select>` that keeps the options in definition order. A blank
 * option from the definition serves as the empty choice in place; otherwise the control adds an empty choice
 * first. The empty choice reads "No selection" and its value stays empty. An option's value and label are the
 * code-table text. A non-empty selection becomes the draft unchanged.
 *
 * The server sorts the options only when the field asks for sorted values, and the client never re-sorts them. A
 * stored value that is not among the options is shown as one extra choice, so loading a record never blanks it. If
 * the field is not dirty, Save omits it from PUT and the stored value stays unchanged. On Save, validateField checks
 * option membership only for nonempty values that would be sent on PUT or POST, and the server checks membership
 * for those values if submitted.
 *
 * The native `<select>` supplies keyboard type-ahead. A click is reported only after a primary mouse press on the
 * `<select>` itself and a release, with no selection change between release and click. It reports the current
 * selection and whether the `<select>` itself was the click target. Keyboard commits, bubbled `<option>` clicks
 * and selection changes raise no FieldClick. The label, validation and check-code rules belong to the caller.
 */
export function SelectInput({
  field,
  inputId,
  draft,
  disabled,
  required,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
  onControlClick,
}: FieldControlProps): JSX.Element {
  const mousePress = useRef<'none' | 'pressed' | 'released'>('none');
  const current = typeof draft === 'string' ? draft : EMPTY_CHOICE;
  const options = field.options ?? [];
  const hasEmptyChoice = options.some((option) => String(option.value) === EMPTY_CHOICE);
  const listed = options.some((option) => String(option.value) === current);

  function handleChange(event: ChangeEvent<HTMLSelectElement>): void {
    // A native mouse pick changes the selection before mouseup, not after it.
    if (mousePress.current === 'released') {
      mousePress.current = 'pressed';
    }
    onChange(toDraft(event.currentTarget.value));
  }

  function handleMouseDown(event: MouseEvent<HTMLSelectElement>): void {
    mousePress.current = event.button === 0 && event.target === event.currentTarget ? 'pressed' : 'none';
  }

  function handleMouseUp(): void {
    if (mousePress.current === 'pressed') {
      mousePress.current = 'released';
    }
  }

  function resetMousePress(): void {
    mousePress.current = 'none';
  }

  function handleClick(event: MouseEvent<HTMLSelectElement>): void {
    const released = mousePress.current === 'released';
    resetMousePress();
    if (released) {
      onControlClick?.(toDraft(event.currentTarget.value), event.target === event.currentTarget);
    }
  }

  function handleBlur(): void {
    resetMousePress();
    onBlur?.();
  }

  return (
    <select
      id={inputId}
      className="field-control"
      value={current}
      disabled={disabled}
      aria-required={required ? 'true' : undefined}
      aria-invalid={invalid ? 'true' : undefined}
      aria-describedby={describedBy}
      onChange={handleChange}
      onMouseDown={handleMouseDown}
      onMouseUp={handleMouseUp}
      onClick={handleClick}
      onKeyDown={resetMousePress}
      onFocus={onFocus}
      onBlur={handleBlur}
    >
      {!hasEmptyChoice ? <option value={EMPTY_CHOICE}>{EMPTY_LABEL}</option> : null}
      {options.map((option, index) => {
        const value = String(option.value);
        return (
          <option key={index} value={value}>
            {value === EMPTY_CHOICE ? EMPTY_LABEL : option.label}
          </option>
        );
      })}
      {current !== EMPTY_CHOICE && !listed ? <option value={current}>{current}</option> : null}
    </select>
  );
}
