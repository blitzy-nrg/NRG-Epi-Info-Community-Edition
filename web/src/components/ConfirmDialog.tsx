import { useId, useLayoutEffect, useRef } from 'react';
import type { KeyboardEvent, RefObject } from 'react';

/*
 * The delete confirmation and the modal-focus hook shared by FindRecordDialog
 * and MessageDialog. The stack isolates the topmost dialog, contains and
 * recovers its focus, and hands focus back when it closes.
 *
 * Dialogs are role="dialog" divs, not native <dialog> elements, because jsdom
 * does not implement showModal().
 */

export type ModalFocus<T extends HTMLElement> = {
  /** Attach to the role="dialog" element, which carries tabIndex={-1}. */
  dialogRef: RefObject<HTMLDivElement>;
  /** Attach to the element that receives focus when the dialog opens. */
  initialFocusRef: RefObject<T>;
  /** Attach to the role="dialog" element. */
  onKeyDown: (event: KeyboardEvent<HTMLDivElement>) => void;
};

type ModalFocusOptions = { returnFocusRef?: RefObject<HTMLElement> };
type ReturnTarget = { opener: HTMLElement | null; fallback?: RefObject<HTMLElement> };
type ModalEntry = {
  dialog: HTMLDivElement;
  initialFocusRef: RefObject<HTMLElement>;
  callbacks: RefObject<ModalFocusOptions & { onEscape: () => void }>;
  returnTo: ReturnTarget;
  lastFocused: HTMLElement | null;
};

const modalStack: ModalEntry[] = [];
const managedInert = new Set<Element>();
let observer: MutationObserver | undefined;
let pendingReturn: ReturnTarget | undefined;
let previousScrollLock: string | null = null;

const TABBABLE = 'button, input, select, textarea, a[href], [tabindex]';
const SCROLL_LOCK = 'data-modal-scroll-lock';

function canFocus(element: Element | null): element is HTMLElement {
  if (
    !(element instanceof HTMLElement) ||
    !element.isConnected ||
    element.matches(':disabled, input[type="hidden"]') ||
    element.closest('[inert]') !== null ||
    Boolean(element.parentElement?.closest('[hidden="until-found" i]'))
  ) {
    return false;
  }
  // Author CSS can override the default display: none for [hidden].
  // A descendant can override inherited visibility, but not a hidden ancestor subtree.
  const { display, visibility } = getComputedStyle(element);
  if (display === 'none' || visibility === 'hidden' || visibility === 'collapse') {
    return false;
  }
  for (let ancestor = element.parentElement; ancestor !== null; ancestor = ancestor.parentElement) {
    const style = getComputedStyle(ancestor);
    if (style.display === 'none' || style.getPropertyValue('content-visibility') === 'hidden') {
      return false;
    }
  }
  if (typeof element.checkVisibility !== 'function') {
    return true;
  }
  return element.checkVisibility({ visibilityProperty: true });
}

function tabOrder(tabIndex: number): number {
  // Positive tabindex values precede the implicit and explicit zeroes.
  return tabIndex || Number.POSITIVE_INFINITY;
}

function candidatesInTabOrder(candidates: NodeListOf<HTMLElement>): HTMLElement[] {
  return Array.from(candidates)
    .filter((element) => element.tabIndex >= 0)
    .sort((left, right) => tabOrder(left.tabIndex) - tabOrder(right.tabIndex));
}

function hasTabStopBeyond(candidates: NodeListOf<HTMLElement>, active: HTMLElement, backwards: boolean): boolean {
  const activeOrder = tabOrder(active.tabIndex);
  const direction = backwards ? Node.DOCUMENT_POSITION_PRECEDING : Node.DOCUMENT_POSITION_FOLLOWING;
  const edge = backwards ? 0 : candidates.length - 1;
  const step = backwards ? 1 : -1;
  // One usable stop beyond the active control is enough to leave movement native.
  // Start at the relevant DOM edge so the usual zero-tabindex case finds it quickly.
  for (let index = edge; index >= 0 && index < candidates.length; index += step) {
    const candidate = candidates[index];
    const tabIndex = candidate.tabIndex;
    if (tabIndex < 0) {
      continue;
    }
    const order = tabOrder(tabIndex);
    const beyond = order === activeOrder
      ? (active.compareDocumentPosition(candidate) & direction) !== 0
      : (backwards ? order < activeOrder : order > activeOrder);
    if (beyond && canFocus(candidate)) {
      return true;
    }
  }
  return false;
}

function tryFocus(element: HTMLElement | null, options?: FocusOptions): boolean {
  if (!canFocus(element)) {
    return false;
  }
  element.focus(options);
  return document.activeElement === element;
}

function isInside(modal: ModalEntry, target: EventTarget | null): boolean {
  return target instanceof Node && modal.dialog.contains(target);
}

function focusInside(modal: ModalEntry, element: HTMLElement | null): boolean {
  return isInside(modal, element) && tryFocus(element);
}

function recoverFocus(modal: ModalEntry): void {
  if (focusInside(modal, modal.lastFocused) || focusInside(modal, modal.initialFocusRef.current)) {
    return;
  }
  if (!candidatesInTabOrder(modal.dialog.querySelectorAll<HTMLElement>(TABBABLE)).some((element) => tryFocus(element))) {
    tryFocus(modal.dialog);
  }
}

function syncBackground(records: MutationRecord[] = []): void {
  // Only undo attributes we set. A subsequent app write to inert takes ownership.
  for (const record of records.concat(observer?.takeRecords() ?? [])) {
    if (record.attributeName === 'inert' && record.target instanceof Element) {
      managedInert.delete(record.target);
    }
  }
  const outside = new Set<Element>();
  const top = modalStack.at(-1);
  if (top !== undefined && document.body.contains(top.dialog)) {
    // Starting at the dialog also excludes siblings inside a shared backdrop.
    // For a nested modal, an ancestor cannot itself be inert: isolate its other branches.
    for (
      let branch: Element = top.dialog;
      branch !== document.body && branch.parentElement;
      branch = branch.parentElement
    ) {
      for (const sibling of branch.parentElement.children) {
        if (sibling !== branch) {
          outside.add(sibling);
        }
      }
    }
  }
  for (const element of managedInert) {
    if (!outside.has(element)) {
      element.removeAttribute('inert');
      managedInert.delete(element);
    }
  }
  for (const element of outside) {
    if (!element.hasAttribute('inert')) {
      element.setAttribute('inert', '');
      managedInert.add(element);
    }
  }
  // Do not mistake the hook's own synchronous writes for app changes.
  observer?.takeRecords();
}

function checkFocus(modal: ModalEntry): void {
  const active = document.activeElement;
  if (modalStack.at(-1) === modal && (!isInside(modal, active) || !canFocus(active))) {
    recoverFocus(modal);
  }
}

function onFocusIn(event: FocusEvent): void {
  const top = modalStack.at(-1);
  if (top === undefined) {
    return;
  }
  const target = event.target;
  if (isInside(top, target) && target instanceof Element && canFocus(target)) {
    if (target !== top.dialog) {
      top.lastFocused = target;
    }
  } else {
    event.stopPropagation();
    recoverFocus(top);
  }
}

function onFocusOut(event: FocusEvent): void {
  const top = modalStack.at(-1);
  if (top !== undefined && event.relatedTarget === null) {
    // A bare blur emits no focusin. Wait until the browser finishes any
    // native focus transition before treating body as lost focus.
    setTimeout(() => checkFocus(top), 0);
  }
}

function blockOutsidePress(event: MouseEvent): void {
  const top = modalStack.at(-1);
  if (top !== undefined && !isInside(top, event.target)) {
    event.preventDefault();
    event.stopPropagation();
    checkFocus(top);
  }
}

type ModalKey = Pick<globalThis.KeyboardEvent, 'key' | 'shiftKey' | 'preventDefault' | 'stopPropagation'>;

function handleKeyDown(modal: ModalEntry, event: ModalKey, fromOutside = false): void {
  if (event.key === 'Escape') {
    event.preventDefault();
    event.stopPropagation();
    modal.callbacks.current?.onEscape();
    return;
  }
  if (event.key !== 'Tab') {
    return;
  }
  const { dialog } = modal;
  const candidates = dialog.querySelectorAll<HTMLElement>(TABBABLE);
  const active = document.activeElement;
  if (
    !fromOutside &&
    active instanceof HTMLElement &&
    active !== dialog &&
    dialog.contains(active) &&
    active.tabIndex >= 0 &&
    active.matches(TABBABLE) &&
    canFocus(active) &&
    hasTabStopBeyond(candidates, active, event.shiftKey)
  ) {
    return;
  }

  event.preventDefault();
  const ordered = candidatesInTabOrder(candidates);
  const index = canFocus(active) ? ordered.indexOf(active) : -1;
  const step = event.shiftKey ? -1 : 1;
  const next = index + step;
  const count = ordered.length;
  const wrap = event.shiftKey ? count - 1 : 0;
  const target = index < 0 || next < 0 || next >= count ? wrap : next;
  for (let attempt = 0, candidate = target; attempt < count; attempt += 1) {
    if (tryFocus(ordered[candidate] ?? null)) {
      return;
    }
    candidate = (candidate + step + count) % count;
  }
  tryFocus(dialog);
}

function onDocumentKeyDown(event: globalThis.KeyboardEvent): void {
  const top = modalStack.at(-1);
  if (top === undefined) {
    return;
  }
  // Escape is claimed before any nested handler. Ordinary Tab events inside
  // the dialog are handled by its returned onKeyDown instead.
  const fromOutside = !isInside(top, event.target);
  if (event.key === 'Escape' || (event.key === 'Tab' && fromOutside)) {
    handleKeyDown(top, event, fromOutside);
    if (fromOutside && event.key === 'Tab') {
      event.stopPropagation();
    }
  }
}

function startModalGuards(): void {
  const root = document.documentElement;
  previousScrollLock = root.getAttribute(SCROLL_LOCK);
  // Reserve only an existing classic scrollbar gutter; overlay scrollbars take no layout space.
  const reserveGutter = root.clientWidth < window.innerWidth && getComputedStyle(root).scrollbarGutter === 'auto';
  root.setAttribute(SCROLL_LOCK, reserveGutter ? 'reserve-gutter' : '');

  document.addEventListener('focusin', onFocusIn, true);
  document.addEventListener('focusout', onFocusOut, true);
  document.addEventListener('keydown', onDocumentKeyDown, true);
  document.addEventListener('mousedown', blockOutsidePress, true);
  document.addEventListener('click', blockOutsidePress, true);
  observer = new MutationObserver((records) => {
    syncBackground(records);
    const top = modalStack.at(-1);
    if (top !== undefined) {
      checkFocus(top);
    }
  });
  observer.observe(document.body, {
    subtree: true,
    childList: true,
    attributeFilter: ['disabled', 'hidden', 'inert', 'tabindex', 'class', 'style', 'type'],
  });
}

function stopModalGuards(): void {
  observer?.disconnect();
  observer = undefined;
  document.removeEventListener('focusin', onFocusIn, true);
  document.removeEventListener('focusout', onFocusOut, true);
  document.removeEventListener('keydown', onDocumentKeyDown, true);
  document.removeEventListener('mousedown', blockOutsidePress, true);
  document.removeEventListener('click', blockOutsidePress, true);

  const root = document.documentElement;
  if (previousScrollLock === null) {
    root.removeAttribute(SCROLL_LOCK);
  } else {
    root.setAttribute(SCROLL_LOCK, previousScrollLock);
  }
  previousScrollLock = null;
}

function unregisterModal(modal: ModalEntry): void {
  const index = modalStack.indexOf(modal);
  if (index < 0) {
    return;
  }
  const wasTop = index === modalStack.length - 1;
  const destination = {
    opener: modal.returnTo.opener,
    fallback: modal.callbacks.current?.returnFocusRef ?? modal.returnTo.fallback,
  };
  modalStack.splice(index, 1);
  const next = modalStack[index];
  if (next !== undefined && isInside(modal, next.returnTo.opener)) {
    next.returnTo = destination;
  }
  syncBackground();
  if (modalStack.length === 0) {
    stopModalGuards();
  }
  if (wasTop) {
    pendingReturn = destination;
    queueMicrotask(() => {
      if (pendingReturn !== destination) {
        return;
      }
      pendingReturn = undefined;
      const top = modalStack.at(-1);
      if (top !== undefined) {
        if (!focusInside(top, destination.opener)) {
          recoverFocus(top);
        }
      } else {
        // Returning to a sticky opener must not move the background viewport.
        const options = { preventScroll: true };
        if (!tryFocus(destination.opener, options)) {
          tryFocus(destination.fallback?.current ?? null, options);
        }
      }
    });
  }
}

/**
 * The topmost dialog owns focus, Tab and Escape while the background is inert
 * and viewport scrolling is locked.
 * On open, focus the initial element or the dialog itself if it cannot accept
 * focus. Escaped or lost focus returns to the last usable control, then the
 * initial control, the first tabbable, or the dialog.
 *
 * On close, update inertness and release the scroll lock if this is the last
 * modal, before restoring focus to the opener, preceding modal or returnFocusRef.
 * Restoration runs in a microtask so a replacement mounted in the same commit
 * can inherit the opener without focusing the background between presentations.
 */
export function useModalFocus<T extends HTMLElement>(
  onEscape: () => void,
  { returnFocusRef }: ModalFocusOptions = {},
): ModalFocus<T> {
  const dialogRef = useRef<HTMLDivElement>(null);
  const initialFocusRef = useRef<T>(null);
  const callbacks = useRef({ onEscape, returnFocusRef });

  // Keep the latest committed callbacks without treating a rerender as a new modal.
  useLayoutEffect(() => {
    callbacks.current = { onEscape, returnFocusRef };
  });

  useLayoutEffect(() => {
    const dialog = dialogRef.current;
    if (dialog === null) {
      return;
    }
    const active = document.activeElement;
    // React runs a child's layout effects before its parent's. Insert a modal
    // mounted around an already registered descendant beneath that descendant.
    const childIndex = modalStack.findIndex((entry) => dialog.contains(entry.dialog));
    const child = modalStack[childIndex];
    const modal: ModalEntry = {
      dialog,
      initialFocusRef,
      callbacks,
      returnTo: child?.returnTo ?? pendingReturn ?? {
        opener: active instanceof HTMLElement && active !== document.body ? active : null,
      },
      lastFocused: null,
    };
    if (childIndex < 0) {
      pendingReturn = undefined;
      modalStack.push(modal);
    } else {
      modalStack.splice(childIndex, 0, modal);
    }
    if (modalStack.length === 1) {
      startModalGuards();
    }
    syncBackground();
    if (modalStack.at(-1) === modal && !focusInside(modal, initialFocusRef.current)) {
      tryFocus(dialog);
    }
    return () => unregisterModal(modal);
  }, []);

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    const top = modalStack.at(-1);
    if (top !== undefined && top.dialog === event.currentTarget) {
      handleKeyDown(top, event);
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
  /** A stable focus target for when the Delete trigger is disabled or removed. */
  returnFocusRef?: RefObject<HTMLElement>;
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
  cancelLabel,
  onConfirm,
  onCancel,
  returnFocusRef,
}: ConfirmDialogProps): JSX.Element {
  // Keep the dialog and both buttons accessible by name even when labels are blank.
  const heading = title.trim() === '' ? 'Confirm' : title;
  const confirmText = confirmLabel.trim() === '' ? 'Confirm' : confirmLabel;
  const cancelText = cancelLabel?.trim() ? cancelLabel : 'Cancel';

  const titleId = useId();
  const messageId = useId();
  const { dialogRef, initialFocusRef, onKeyDown } = useModalFocus<HTMLButtonElement>(onCancel, {
    returnFocusRef,
  });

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
        <button type="button" className="button" ref={initialFocusRef} onClick={onCancel}>
          {cancelText}
        </button>
        <button type="button" className="button button--danger" onClick={onConfirm}>
          {confirmText}
        </button>
      </div>
    </div>
  );
}
