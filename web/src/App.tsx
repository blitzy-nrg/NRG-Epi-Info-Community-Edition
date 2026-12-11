import { lazy, Suspense, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import type { FormSummary } from './api/contract';
import { Notice } from './components/Notice';
import type { FormWorkspaceProps } from './screens/FormWorkspace';
import { FormsList } from './screens/FormsList';
import { findLaunchForm, readLaunchParams } from './startup/launchParams';

// The client's screen controller, the web counterpart of the legacy EnterMainForm view flow: Open View shows the
// forms list, choosing a form opens it (OpenView), and Close View returns to the list. EntryPoint.Main's
// open-a-view-by-name start uses the loaded forms list. There is no router: the current screen is held here in
// state, and every data load belongs to the screens.

export type AppProps = {
  /** The location search string holding the launch parameters; `window.location.search` when omitted. */
  search?: string;
};

function WorkspaceLoadShell({ name, children }: { name: string; children: ReactNode }): JSX.Element {
  const headingRef = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    const active = document.activeElement;
    if (active === null || active === document.body) {
      headingRef.current?.focus();
    }
  }, [headingRef]);

  return (
    <main className="workspace">
      <h1 ref={headingRef} tabIndex={-1}>{name}</h1>
      {children}
    </main>
  );
}

function WorkspaceLoadFailure({ form, onClose }: FormWorkspaceProps): JSX.Element {
  // A fresh page can recover a stale build or a failed module fetch cached by the browser.
  return (
    <WorkspaceLoadShell name={form.name}>
      <Notice tone="error" message="The form could not be loaded." action={{ label: 'Back to forms', onClick: onClose }} />
      <button type="button" className="button" onClick={() => window.location.reload()}>
        Reload app
      </button>
    </WorkspaceLoadShell>
  );
}

function lazyWorkspace() {
  return lazy(() => import('./screens/FormWorkspace').then(
    ({ FormWorkspace }) => ({ default: FormWorkspace }),
    () => ({ default: WorkspaceLoadFailure }),
  ));
}

type Screen =
  | { kind: 'forms' }
  | { kind: 'workspace'; form: FormSummary; initialPosition: number; launchId: number; Workspace: ReturnType<typeof lazyWorkspace> };

/**
 * `opens` counts every form opened, by the user or by the launch parameters. The count numbers each workspace,
 * so re-opening a form, even the same one, mounts a fresh workspace with a fresh record session. It also tells
 * the launch lookup whether a screen has already been chosen.
 */
type AppState = { screen: Screen; opens: number };

const INITIAL_STATE: AppState = { screen: { kind: 'forms' }, opens: 0 };

function openForm(
  state: AppState, form: FormSummary, initialPosition: number, Workspace: ReturnType<typeof lazyWorkspace>,
): AppState {
  const launchId = state.opens + 1;
  return { screen: { kind: 'workspace', form, initialPosition, launchId, Workspace }, opens: launchId };
}

function closeForm(state: AppState): AppState {
  return { screen: { kind: 'forms' }, opens: state.opens };
}

/**
 * The root component. It starts on the forms list, opens the chosen form's workspace at its first record, and
 * returns to the list when the workspace's Forms button is used. A `view` launch parameter naming a form (ignoring
 * case) opens that form instead, at the `record` position when one is given.
 */
export function App(props: AppProps): JSX.Element {
  const [state, setState] = useState<AppState>(INITIAL_STATE);
  const { screen } = state;

  // Launch parameters are read once, at start-up, as legacy read its command line once; a later `search` prop
  // does not reopen anything.
  const [{ view, record }] = useState(() => readLaunchParams(props.search ?? window.location.search));

  const openFromLaunch = (forms: FormSummary[]): void => {
    if (view === null) {
      return;
    }
    const form = findLaunchForm(forms, view);
    if (form === null) {
      // An unknown view leaves the forms list on screen.
      return;
    }
    const Workspace = lazyWorkspace();
    // A form the user opened first wins over the launch result, even after the user has gone back to the list.
    setState((current) => (current.opens === 0 ? openForm(current, form, record ?? 1, Workspace) : current));
  };

  const openFromList = (form: FormSummary): void => {
    // Each open gets a fresh lazy payload, so a failed load does not poison the next open.
    const Workspace = lazyWorkspace();
    setState((current) => openForm(current, form, 1, Workspace));
  };

  const returnToList = (): void => {
    setState(closeForm);
  };

  return (
    <div className="app">
      {screen.kind === 'workspace' ? (
        <Suspense fallback={
          // Match FormWorkspace's definition-loading view so the chunk and API wait look the same.
          <WorkspaceLoadShell name={screen.form.name}>
            <p role="status">Loading form…</p>
            <button type="button" className="button" onClick={returnToList}>
              Forms
            </button>
          </WorkspaceLoadShell>
        }>
          <screen.Workspace
            key={`${screen.form.viewId}:${screen.launchId}`}
            form={screen.form}
            initialPosition={screen.initialPosition}
            onClose={returnToList}
          />
        </Suspense>
      ) : (
        // The workspace root is the page's main landmark, so the forms list gets one here too; no style targets
        // the element, so the wrapper changes nothing visible.
        <main>
          <FormsList onOpen={openFromList} onLoaded={openFromLaunch} />
        </main>
      )}
    </div>
  );
}

export default App;
