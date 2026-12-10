import { useId, useLayoutEffect, useRef, useState } from 'react';
import type { ChangeEvent, FocusEvent, KeyboardEvent, ReactNode, RefObject } from 'react';

/** Publish a sticky bar's border-box block size for the document scrollport. */
export function useStickyBarBlockSize<T extends HTMLElement>(
  property: '--top-bar-block-size' | '--action-bar-block-size',
): RefObject<T> {
  const ref = useRef<T>(null);

  useLayoutEffect(() => {
    const bar = ref.current;
    if (bar === null || typeof ResizeObserver === 'undefined') {
      return undefined;
    }

    const rootStyle = document.documentElement.style;
    const observer = new ResizeObserver(([entry]) => {
      // Older observers omit borderBoxSize; the bars use horizontal writing mode.
      const blockSize = entry?.borderBoxSize?.[0]?.blockSize ?? bar.getBoundingClientRect().height;
      rootStyle.setProperty(property, `${blockSize}px`);
    });
    observer.observe(bar, { box: 'border-box' });

    return () => {
      observer.disconnect();
      rootStyle.removeProperty(property);
    };
  }, [property]);

  return ref;
}

/** Which record moves are available; the record session decides them. */
export type TopBarMoves = { first: boolean; previous: boolean; next: boolean; last: boolean };

export type TopBarProps = {
  formName: string;
  /** Programmatic focus target when a workspace control is removed or disabled. */
  headingRef?: RefObject<HTMLHeadingElement>;
  /** The session's position display ("[p] of N", "New of N", "– of N", or empty when the count is unknown). */
  positionText: string;
  /** N, the size of the navigation set, for the go-to range message. */
  count: number;
  canMove: TopBarMoves;
  onFirst: () => void;
  onPrevious: () => void;
  onNext: () => void;
  onLast: () => void;
  /**
   * Receives the entered integer, or signed MAX_SAFE_INTEGER for larger
   * magnitudes; the session clamps it to 1..count using the fresh count of the selected set.
   */
  onGoTo: (position: number) => void;
  /** Disables the go-to controls, for example while a record is loading. */
  goToDisabled?: boolean;
  /** Workspace controls (Forms, Records, Find), placed after the form name. */
  children?: ReactNode;
};

// After trimming, only optionally signed decimal digits form a position.
const INTEGER = /^[+-]?\d+$/;

// Native Tab scrolling can leave a partially visible control and its outline
// clipped. Reveal the whole target without scrolling the document.
function revealControl({ currentTarget: bar, target }: FocusEvent<HTMLElement>): void {
  if (!(target instanceof HTMLElement) || !target.matches('button, input') || bar.scrollWidth <= bar.clientWidth) {
    return;
  }

  const style = getComputedStyle(target);
  const ring = style.outlineStyle === 'none' ? 0 : parseFloat(style.outlineWidth) + parseFloat(style.outlineOffset);
  const clipLeft = bar.getBoundingClientRect().left + bar.clientLeft;
  const { left, right } = target.getBoundingClientRect();
  const start = left - ring - clipLeft;
  const end = right + ring - (clipLeft + bar.clientWidth);
  if (start < 0) {
    bar.scrollLeft += Math.floor(start);
  } else if (end > 0) {
    bar.scrollLeft += Math.ceil(end);
  }
}

/**
 * The sticky workspace bar: form name, record position and the first,
 * previous, next, last and go-to moves. Layout never changes their tab order.
 */
export function TopBar({
  formName,
  headingRef,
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
  const barRef = useStickyBarBlockSize<HTMLElement>('--top-bar-block-size');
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
    const position = Number(entry);
    onGoTo(Number.isSafeInteger(position) ? position : Math.sign(position) * Number.MAX_SAFE_INTEGER);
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
    <header className="top-bar" ref={barRef} onFocus={revealControl}>
      <h1 ref={headingRef} tabIndex={headingRef === undefined ? undefined : -1}>{formName}</h1>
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
      <div className="top-bar-go-to">
        <label htmlFor={inputId}>Go to record</label>
        <input
          id={inputId}
          type="text"
          inputMode="numeric"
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
      </div>
    </header>
  );
}
