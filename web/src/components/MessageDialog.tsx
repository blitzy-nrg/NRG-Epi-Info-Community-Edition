import { useId } from 'react';
import { useModalFocus } from './ConfirmDialog';

export type MessageDialogProps = { message: string; title: string | null; onClose: () => void };

/**
 * The message box of a check-code DIALOG statement. It shows one dialog of a
 * field-event response; the caller holds the queue and renders the next
 * dialog after onClose, so dialogs appear one after another in execution
 * order. OK takes the initial focus and Escape closes, both through the
 * shared modal-focus hook.
 *
 * The message is plain text, and the .dialog rules of app.css keep the line
 * breaks the program wrote.
 */
export function MessageDialog({ message, title, onClose }: MessageDialogProps): JSX.Element {
  const titleId = useId();
  const messageId = useId();
  const { dialogRef, initialFocusRef, onKeyDown } = useModalFocus<HTMLButtonElement>(onClose);
  // A DIALOG without TITLETEXT has no title, which legacy represents as "";
  // a blank heading would leave the dialog without an accessible name.
  const heading = title === null || title.trim() === '' ? 'Message' : title;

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
        <h2 id={titleId}>{heading}</h2>
        <p id={messageId}>{message}</p>
        <button type="button" className="button button--primary" ref={initialFocusRef} onClick={onClose}>
          OK
        </button>
      </div>
    </div>
  );
}
