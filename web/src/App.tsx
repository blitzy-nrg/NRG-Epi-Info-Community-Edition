import { useEffect, useRef, useState } from 'react';
import { api } from './api/client';
import type { FormSummary } from './api/contract';
import { FormWorkspace } from './screens/FormWorkspace';
import { FormsList } from './screens/FormsList';
import { findLaunchForm, readLaunchParams } from './startup/launchParams';

// The client's screen controller, the web counterpart of the legacy EnterMainForm view flow: Open View shows the
// forms list, choosing a form opens it (OpenView), and Close View returns to the list. EntryPoint.Main's
// open-a-view-by-name start is the launch-parameter lookup below. There is no router: the current screen is held
// here in state, and every data load belongs to the screens.

export type AppProps = {
  /** The location search string holding the launch parameters; `window.location.search` when omitted. */
  search?: string;
};

type Screen =
  | { kind: 'forms' }
  | { kind: 'workspace'; form: FormSummary; initialPosition: number; launchId: number };

/**
 * `opens` counts every form opened, by the user or by the launch parameters. The count numbers each workspace,
 * so re-opening a form, even the same one, mounts a fresh workspace with a fresh record session. It also tells
 * the launch lookup whether a screen has already been chosen.
 */
type AppState = { screen: Screen; opens: number };

const INITIAL_STATE: AppState = { screen: { kind: 'forms' }, opens: 0 };

function openForm(state: AppState, form: FormSummary, initialPosition: number): AppState {
  const launchId = state.opens + 1;
  return { screen: { kind: 'workspace', form, initialPosition, launchId }, opens: launchId };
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
  const launchLookup = useRef<AbortController | null>(null);

  // Launch parameters are read once, at start-up, as legacy read its command line once; a later `search` prop
  // does not reopen anything.
  useEffect(() => {
    const { view, record } = readLaunchParams(props.search ?? window.location.search);
    if (view === null) {
      return;
    }

    // StrictMode re-runs this effect in development; cleanup aborts the earlier lookup.
    const controller = new AbortController();
    const { signal } = controller;
    launchLookup.current = controller;
    void api.listForms({ signal }).then(
      (forms) => {
        if (signal.aborted) {
          return;
        }
        const form = findLaunchForm(forms, view);
        if (form === null) {
          // An unknown view leaves the forms list on screen.
          return;
        }
        // The forms list stays usable while this lookup runs, so a form the user opened first wins over the
        // launch result, even after the user has gone back to the list.
        setState((current) => (current.opens === 0 ? openForm(current, form, record ?? 1) : current));
      },
      () => {
        // The forms list loads the same list and shows its own failure with Retry; the launch is not retried.
      },
    );
    return () => {
      controller.abort();
      launchLookup.current = null;
    };
  }, []);

  const openFromList = (form: FormSummary): void => {
    launchLookup.current?.abort();
    setState((current) => openForm(current, form, 1));
  };

  const returnToList = (): void => {
    setState(closeForm);
  };

  return (
    <div className="app">
      {screen.kind === 'workspace' ? (
        <FormWorkspace
          key={`${screen.form.viewId}:${screen.launchId}`}
          form={screen.form}
          initialPosition={screen.initialPosition}
          onClose={returnToList}
        />
      ) : (
        // The workspace root is the page's main landmark, so the forms list gets one here too; no style targets
        // the element, so the wrapper changes nothing visible.
        <main>
          <FormsList onOpen={openFromList} />
        </main>
      )}
    </div>
  );
}

export default App;
