import { useStickyBarBlockSize } from './TopBar';

type PageWithErrors = { pageId: number; name: string };

export type ActionBarProps = {
  onSave: () => void;
  onNew: () => void;
  onDelete: () => void;
  saveDisabled: boolean;
  newDisabled: boolean;
  deleteDisabled: boolean;
  message?: string | null;
  pageErrors: readonly PageWithErrors[];
  onShowPage: (pageId: number) => void;
};

/**
 * The editor's sticky Save, New and Delete bar. The form-level save message, which also names the
 * invalid fields on other pages, follows the buttons, with a control to reveal each such page.
 * Presentational only: the workspace decides every disabled flag (deleted record, permissions),
 * the message text and the pages with errors.
 */
export function ActionBar({
  onSave,
  onNew,
  onDelete,
  saveDisabled,
  newDisabled,
  deleteDisabled,
  message,
  pageErrors,
  onShowPage,
}: ActionBarProps): JSX.Element {
  const barRef = useStickyBarBlockSize<HTMLDivElement>('--action-bar-block-size');
  return (
    <div className="action-bar" ref={barRef}>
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
      {pageErrors.map(({ pageId, name }) => (
        <button key={pageId} type="button" className="button" onClick={() => onShowPage(pageId)}>
          Show {name}
        </button>
      ))}
    </div>
  );
}
