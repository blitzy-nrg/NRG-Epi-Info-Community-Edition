import { useId, useState } from 'react';
import type { RefObject } from 'react';
import { useModalFocus } from './ConfirmDialog';

export type MessageDialogProps = {
  message: string;
  title: string | null;
  onClose: () => void;
  /** A stable focus target if the opener was disabled or removed. */
  returnFocusRef?: RefObject<HTMLElement>;
};

/**
 * The message box of a check-code DIALOG statement. It shows one dialog of a
 * field-event response; the caller holds the queue and renders the next
 * dialog after onClose, so dialogs appear one after another in execution
 * order. Each presentation mounts a new dialog and focuses OK so even two
 * identical messages are announced separately.
 */
export function MessageDialog({ message, title, onClose, returnFocusRef }: MessageDialogProps): JSX.Element {
  const [presentation, setPresentation] = useState(0);
  const close = (): void => {
    setPresentation((previous) => previous + 1);
    onClose();
  };
  return (
    <MessagePresentation
      key={JSON.stringify([presentation, message, title])}
      message={message}
      title={title}
      onClose={close}
      returnFocusRef={returnFocusRef}
    />
  );
}

// The message is plain text; the .dialog rules keep the program's line breaks.
function MessagePresentation({ message, title, onClose, returnFocusRef }: MessageDialogProps): JSX.Element {
  const titleId = useId();
  const messageId = useId();
  const { dialogRef, initialFocusRef, onKeyDown } = useModalFocus<HTMLButtonElement>(onClose, { returnFocusRef });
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
