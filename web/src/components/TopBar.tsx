import { useId, useState } from 'react';
import type { ChangeEvent, KeyboardEvent, ReactNode } from 'react';

/** Which record moves are available; the record session decides them. */
export type TopBarMoves = { first: boolean; previous: boolean; next: boolean; last: boolean };

export type TopBarProps = {
  formName: string;
  /** The session's position display ("<p> of <N>", "New of <N>", "– of <N>"), shown as given. */
  positionText: string;
  /** N, the size of the navigation set, for the go-to range message. */
  count: number;
  canMove: TopBarMoves;
  onFirst: () => void;
  onPrevious: () => void;
  onNext: () => void;
  onLast: () => void;
  /** Receives the integer as entered; the workspace clamps it to 1..count. */
  onGoTo: (position: number) => void;
  /** Disables the go-to controls, for example while a record is loading. */
  goToDisabled?: boolean;
  /** Workspace controls (Forms, Records, Find), placed after the form name. */
  children?: ReactNode;
};

// An optionally signed run of digits. A type="number" input reports '' for text
// the browser cannot parse, so non-numeric entries also fail here.
const INTEGER = /^[+-]?\d+$/;

/**
 * The sticky workspace bar: form name, record position and the first,
 * previous, next, last and go-to moves.
 *
 * Every control is a direct child of the header: app.css orders the position
 * display and everything after it onto a second row from 640 px, and lets the
 * items wrap freely below that.
 */
export function TopBar({
  formName,
  positionText,
  count,
  canMove,
  onFirst,
  onPrevious,
  onNext,
  onLast,
  onGoTo,
  goToDisabled = false,
  children,
}: TopBarProps): JSX.Element {
  const inputId = useId();
  const messageId = `${inputId}-message`;
  const [draft, setDraft] = useState('');
  const [invalid, setInvalid] = useState(false);

  const goToUnavailable = goToDisabled || count < 1;
  // The message names the current range, so it is withheld while the set is
  // empty, where no range exists; the draft keeps its invalid state.
  const showMessage = invalid && count >= 1;

  function submitGoTo(): void {
    const entry = draft.trim();
    if (!INTEGER.test(entry)) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
    onGoTo(Number(entry));
  }

  function handleChange(event: ChangeEvent<HTMLInputElement>): void {
    setDraft(event.target.value);
    setInvalid(false);
  }

  function handleKeyDown(event: KeyboardEvent<HTMLInputElement>): void {
    if (event.key !== 'Enter') {
      return;
    }
    event.preventDefault();
    if (!goToUnavailable) {
      submitGoTo();
    }
  }

  return (
    <header className="top-bar">
      <h1>{formName}</h1>
      {children}
      <output aria-label="Record position">{positionText}</output>
      <button type="button" className="button" disabled={!canMove.first} onClick={onFirst}>
        First record
      </button>
      <button type="button" className="button" disabled={!canMove.previous} onClick={onPrevious}>
        Previous record
      </button>
      <button type="button" className="button" disabled={!canMove.next} onClick={onNext}>
        Next record
      </button>
      <button type="button" className="button" disabled={!canMove.last} onClick={onLast}>
        Last record
      </button>
      <label htmlFor={inputId}>Go to record</label>
      <input
        id={inputId}
        type="number"
        inputMode="numeric"
        min={1}
        max={count}
        step={1}
        value={draft}
        disabled={goToUnavailable}
        aria-invalid={showMessage ? 'true' : undefined}
        aria-describedby={showMessage ? messageId : undefined}
        onChange={handleChange}
        onKeyDown={handleKeyDown}
      />
      <button type="button" className="button" disabled={goToUnavailable} onClick={submitGoTo}>
        Go
      </button>
      {showMessage ? (
        <p id={messageId} role="alert" className="field-error">
          {`Enter a position from 1 to ${count}.`}
        </p>
      ) : null}
    </header>
  );
}
