export type ActionBarProps = {
  onSave: () => void;
  onNew: () => void;
  onDelete: () => void;
  saveDisabled: boolean;
  newDisabled: boolean;
  deleteDisabled: boolean;
  message?: string | null;
};

/**
 * The editor's sticky Save, New and Delete bar, with the form-level save
 * message after the buttons. Presentational only: the workspace decides every
 * disabled flag (deleted record, permissions) and the message text.
 */
export function ActionBar({
  onSave,
  onNew,
  onDelete,
  saveDisabled,
  newDisabled,
  deleteDisabled,
  message,
}: ActionBarProps): JSX.Element {
  return (
    <div className="action-bar">
      <button type="button" className="button button--primary" disabled={saveDisabled} onClick={onSave}>
        Save
      </button>
      <button type="button" className="button" disabled={newDisabled} onClick={onNew}>
        New
      </button>
      <button type="button" className="button button--danger" disabled={deleteDisabled} onClick={onDelete}>
        Delete
      </button>
      {message ? (
        <p role="alert" className="field-error">
          {message}
        </p>
      ) : null}
    </div>
  );
}
