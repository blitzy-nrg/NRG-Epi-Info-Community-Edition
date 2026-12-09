import { useEffect, useId, useRef } from 'react';
import type { KeyboardEvent, RefObject } from 'react';

/*
 * The delete confirmation, and the one modal-focus hook every dialog of the
 * client shares: FindRecordDialog and MessageDialog import useModalFocus from
 * here, so initial focus, the Tab trap, Escape and focus return are
 * implemented once.
 *
 * Dialogs are role="dialog" divs, not native <dialog> elements, because jsdom
 * does not implement showModal(); the hook supplies the focus behaviour that
 * showModal() would.
 */

export type ModalFocus<T extends HTMLElement> = {
  /** Attach to the role="dialog" element, which carries tabIndex={-1}. */
  dialogRef: RefObject<HTMLDivElement>;
  /** Attach to the element that receives focus when the dialog opens. */
  initialFocusRef: RefObject<T>;
  /** Attach to the role="dialog" element. */
  onKeyDown: (event: KeyboardEvent<HTMLDivElement>) => void;
};

// Every element that can sit in the tab order; an explicit tabindex of -1
// takes any of them out of it.
const TABBABLE = ['button', 'input:not([type="hidden"])', 'select', 'textarea', 'a[href]', '[tabindex]']
  .map((selector) => `${selector}:not([tabindex="-1"])`)
  .join(', ');

function tabbableWithin(container: HTMLElement): HTMLElement[] {
  return Array.from(container.querySelectorAll<HTMLElement>(TABBABLE)).filter(
    (element) => !element.matches(':disabled') && element.closest('[hidden]') === null,
  );
}

/**
 * Focus management for a modal dialog. On open it remembers the focused
 * element and focuses initialFocusRef, or the dialog itself when that ref is
 * unset or its element cannot take focus (a disabled picker, for example). On
 * close it returns focus to the remembered element while that is still in the
 * document. Tab and Shift+Tab cycle inside the dialog, a press outside it
 * never takes focus away, and Escape calls the latest onEscape.
 */
export function useModalFocus<T extends HTMLElement>(onEscape: () => void): ModalFocus<T> {
  const dialogRef = useRef<HTMLDivElement>(null);
  const initialFocusRef = useRef<T>(null);
  const onEscapeRef = useRef(onEscape);

  // Callers pass a new closure on every render; reading it through a ref keeps
  // the mount effect below from re-running and pulling focus back.
  useEffect(() => {
    onEscapeRef.current = onEscape;
  });

  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const initial = initialFocusRef.current;
    if (initial !== null) {
      initial.focus();
    }
    // focus() on a disabled or hidden element is a silent no-op, which would
    // leave keyboard focus behind the backdrop.
    if (initial === null || document.activeElement !== initial) {
      dialogRef.current?.focus();
    }
    return () => {
      if (opener !== null && opener.isConnected) {
        opener.focus();
      }
    };
  }, []);

  // A press on the backdrop would move focus to <body>, outside the dialog,
  // where Escape and the Tab trap no longer reach it. Cancelling the default
  // keeps focus where it was. A press inside any modal is left alone, so a
  // dialog stacked above this one (a check-code message over Find) stays
  // usable.
  useEffect(() => {
    const keepFocusInside = (event: MouseEvent): void => {
      const dialog = dialogRef.current;
      const target = event.target;
      if (
        dialog !== null &&
        target instanceof Element &&
        !dialog.contains(target) &&
        target.closest('[aria-modal="true"]') === null
      ) {
        event.preventDefault();
      }
    };
    document.addEventListener('mousedown', keepFocusInside, true);
    return () => {
      document.removeEventListener('mousedown', keepFocusInside, true);
    };
  }, []);

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.key === 'Escape') {
      // Stopped here so an outer Escape handler never also fires.
      event.preventDefault();
      event.stopPropagation();
      onEscapeRef.current();
      return;
    }
    if (event.key !== 'Tab') {
      return;
    }
    const dialog = event.currentTarget;
    const tabbable = tabbableWithin(dialog);
    if (tabbable.length === 0) {
      event.preventDefault();
      dialog.focus();
      return;
    }
    const first = tabbable[0];
    const last = tabbable[tabbable.length - 1];
    const active = document.activeElement;
    // -1 when focus is on the dialog itself or on an untabbable descendant.
    const index = active instanceof HTMLElement ? tabbable.indexOf(active) : -1;
    if (event.shiftKey) {
      if (index <= 0) {
        event.preventDefault();
        last.focus();
      }
    } else if (index === -1 || index === tabbable.length - 1) {
      event.preventDefault();
      first.focus();
    }
  };

  return { dialogRef, initialFocusRef, onKeyDown };
}

export type ConfirmDialogProps = {
  title: string;
  message: string;
  confirmLabel: string;
  cancelLabel?: string;
  onConfirm: () => void;
  onCancel: () => void;
};

/**
 * A modal confirmation for a destructive action, such as the soft delete of a
 * record. Cancel takes the initial focus because it is the safe choice, and
 * Escape cancels. The backdrop has no click handler, so a stray click beside
 * the box never dismisses it.
 */
export function ConfirmDialog({
  title,
  message,
  confirmLabel,
  cancelLabel = 'Cancel',
  onConfirm,
  onCancel,
}: ConfirmDialogProps): JSX.Element {
  const titleId = useId();
  const messageId = useId();
  const { dialogRef, initialFocusRef, onKeyDown } = useModalFocus<HTMLButtonElement>(onCancel);

  return (
    <div className="dialog-backdrop">
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        aria-describedby={messageId}
        className="dialog"
        tabIndex={-1}
        ref={dialogRef}
        onKeyDown={onKeyDown}
      >
        <h2 id={titleId}>{title}</h2>
        <p id={messageId}>{message}</p>
        <button type="button" className="button" ref={initialFocusRef} onClick={onCancel}>
          {cancelLabel}
        </button>
        <button type="button" className="button button--danger" onClick={onConfirm}>
          {confirmLabel}
        </button>
      </div>
    </div>
  );
}
