import type { FocusEvent } from 'react';
import type { FieldControlProps } from '../fieldRegistry';

// True when focus moves between elements that are both inside the fieldset, for example from one radio to
// another with the arrow keys. Such moves are neither an entry into the field nor an exit from it.
function focusStaysInside(event: FocusEvent<HTMLFieldSetElement>): boolean {
  const other = event.relatedTarget;
  return other instanceof Node && event.currentTarget.contains(other);
}

/**
 * The control of an `option` field: a fieldset named by its legend, holding one radio per option in the
 * definition's order. The draft is the stored 0-based option index, taken from the option object and never
 * parsed from the DOM value attribute, so a null draft shows no radio checked.
 *
 * The legend carries the resolved prompt, because the registry marks this control as legend-labelled and
 * FieldView renders no label for it. Native radio keyboard handling stands in
 * for legacy CustomRadioButton, which only made Tab an input key. The legacy column layout of the Vertical and
 * Left patterns, and its disabled "Option 1" stand-in for an empty list, are not carried: an empty or null
 * option list renders the legend alone.
 *
 * onFocus and onBlur fire once per visit, when focus enters or leaves the fieldset, never while it moves
 * between its radios. onControlClick receives the post-click state, the clicked option's value, because React
 * runs onClick before onChange; acting on it is left to the caller. The control validates nothing and holds no
 * state.
 */
export function RadioGroup({
  field,
  prompt,
  inputId,
  draft,
  disabled,
  invalid,
  describedBy,
  onChange,
  onFocus,
  onBlur,
  onControlClick,
}: FieldControlProps): JSX.Element {
  return (
    <fieldset
      id={inputId}
      className="field-control"
      disabled={disabled}
      onFocus={(event) => {
        if (!focusStaysInside(event)) {
          onFocus?.();
        }
      }}
      onBlur={(event) => {
        if (!focusStaysInside(event)) {
          onBlur?.();
        }
      }}
    >
      <legend className="field-label">{prompt}</legend>
      {(field.options ?? []).map((option, i) => (
        <label key={i}>
          {/* disabled is repeated on each radio, not left to the fieldset alone, so that every radio reports
              its own disabled state. */}
          <input
            type="radio"
            name={inputId}
            id={`${inputId}-${i}`}
            value={String(option.value)}
            checked={draft === option.value}
            disabled={disabled}
            aria-invalid={invalid ? 'true' : undefined}
            aria-describedby={describedBy}
            onChange={() => onChange(option.value)}
            onClick={() => onControlClick?.(option.value, true)}
          />{' '}
          {option.label.trim() === '' ? `Option ${i + 1}` : option.label}
        </label>
      ))}
    </fieldset>
  );
}
