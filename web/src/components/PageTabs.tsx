import { useId, useMemo, useRef } from 'react';
import type { KeyboardEvent } from 'react';
import type { PageDef } from '../api/contract';

export type PageTabsProps = {
  pages: PageDef[];
  selectedPageId: number;
  onSelect: (pageId: number) => void;
  /** Id of the panel showing the selected page, controlled only by the selected tab. */
  panelId?: string;
};

/** Stable tab ID shared by the tab button and the panel it labels. */
export function pageTabId(base: string, pageId: number): string {
  return `${base}-tab-${pageId}`;
}

/** The index a navigation key moves to from `current`, or null for a key the tablist leaves alone. */
function moveTarget(key: string, current: number, count: number): number | null {
  switch (key) {
    case 'ArrowRight':
      return (current + 1) % count;
    case 'ArrowLeft':
      return (current - 1 + count) % count;
    case 'Home':
      return 0;
    case 'End':
      return count - 1;
    default:
      return null;
  }
}

/**
 * One pill tab per form page, in page position order.
 *
 * Follows the standard tablist pattern: the selected tab is the only tab stop,
 * ArrowRight and ArrowLeft move to the next or previous tab with wrapping, and
 * Home and End move to the first and last. Selection follows focus, so every
 * keyboard move also selects the page it lands on.
 */
export function PageTabs({ pages, selectedPageId, onSelect, panelId }: PageTabsProps): JSX.Element {
  const generatedBase = useId();
  const tabIdBase = panelId ?? generatedBase;
  // Sorted defensively on a copy: the API already sends position order, and the prop is never mutated.
  const ordered = useMemo(() => [...pages].sort((a, b) => a.position - b.position), [pages]);
  const buttons = useRef(new Map<number, HTMLButtonElement>());

  const selectedIndex = ordered.findIndex((page) => page.pageId === selectedPageId);
  // With no matching page the first tab stays reachable by Tab.
  const tabStop = selectedIndex >= 0 ? selectedIndex : 0;

  function handleKeyDown(event: KeyboardEvent<HTMLDivElement>): void {
    // Alt, Ctrl and Meta combinations stay with the browser (Alt+ArrowLeft is Back).
    if (ordered.length === 0 || event.altKey || event.ctrlKey || event.metaKey) {
      return;
    }
    // Moves start from the focused tab, which differs from the selected one
    // when the parent has not yet applied, or has declined, the last selection.
    const focused = ordered.findIndex((page) => buttons.current.get(page.pageId) === event.target);
    const target = moveTarget(event.key, focused >= 0 ? focused : tabStop, ordered.length);
    if (target === null) {
      return;
    }
    const page = ordered[target];
    if (page === undefined) {
      return;
    }
    event.preventDefault();
    onSelect(page.pageId);
    buttons.current.get(page.pageId)?.focus();
  }

  return (
    <div role="tablist" aria-label="Pages" className="page-tabs" onKeyDown={handleKeyDown}>
      {ordered.map((page, index) => (
        <button
          key={page.pageId}
          ref={(element) => {
            if (element) {
              buttons.current.set(page.pageId, element);
            } else {
              buttons.current.delete(page.pageId);
            }
          }}
          id={pageTabId(tabIdBase, page.pageId)}
          type="button"
          role="tab"
          className="page-tab"
          aria-selected={page.pageId === selectedPageId}
          aria-controls={page.pageId === selectedPageId ? panelId : undefined}
          tabIndex={index === tabStop ? 0 : -1}
          onClick={() => onSelect(page.pageId)}
        >
          {page.name}
        </button>
      ))}
    </div>
  );
}
