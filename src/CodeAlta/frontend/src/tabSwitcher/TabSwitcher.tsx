import { useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode, type Ref } from "react";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { openTabSwitcher, refreshTabSwitcher, removeFromTabSwitcher, stepTabSwitcher, type TabSwitcherState } from "./recentTabs";

/** A tab of the switcher: what the strip shows of it. A preview has its title in italics, as in the strip. */
export type TabSwitcherItem = Readonly<{ id: string; label: string; icon: ReactNode; detail?: string; preview?: boolean; closable?: boolean }>;

/** Steps through the current owner's tabs without re-rendering that owner. `listing` says whether the list is open. */
export type TabSwitcherHandle = Readonly<{ step: (delta: 1 | -1) => void; listing: () => boolean; refresh: () => void }>;

/** Whether the key is Ctrl+Tab (optionally with Shift), not an operating-system shortcut. */
export function isTabSwitcherKey(event: Pick<KeyboardEvent, "key" | "ctrlKey" | "altKey" | "metaKey">): boolean {
  return event.key === "Tab" && event.ctrlKey && !event.altKey && !event.metaKey;
}

/**
 * A click with Ctrl held, as here: on macOS it asks for the context menu and no `click` follows.
 */
function clicked(act: () => void) {
  return {
    onClick: (event: MouseEvent) => { event.stopPropagation(); act(); },
    onContextMenu: (event: MouseEvent) => { event.preventDefault(); event.stopPropagation(); if (event.ctrlKey && event.button === 0) act(); },
  };
}

function sameItems(left: TabSwitcherState<TabSwitcherItem>, right: TabSwitcherState<TabSwitcherItem>): boolean {
  if (left.index !== right.index || left.order.length !== right.order.length) return false;
  return left.order.every((item, at) => {
    const other = right.order[at];
    return item.id === other.id && item.label === other.label && item.detail === other.detail
      && Boolean(item.preview) === Boolean(other.preview) && (item.closable !== false) === (other.closable !== false);
  });
}

/**
 * Highlights the tabs in MRU order while Ctrl is held. `items` starts with the current tab and is read once per
 * gesture. The current tab or owner changing cancels the gesture, as does leaving it by keyboard or pointer.
 *
 * A click on a tab shows it; the cross of the highlighted tab and of the one under the pointer closes it with
 * `closeTab` and leaves the list open. `closeTab` answers false when the owner first asks something or cannot close
 * the tab: the list goes.
 */
export function TabSwitcher({ current, items, show, closeTab, ref }: Readonly<{
  current: string | null; items: () => readonly TabSwitcherItem[]; show: (id: string) => void;
  closeTab: (id: string) => boolean; ref: Ref<TabSwitcherHandle>;
}>) {
  const { t } = useShellLanguage();
  const [state, setState] = useState<TabSwitcherState<TabSwitcherItem> | null>(null);
  // Subscribe before rendering: a quick press and release need not have a frame between them.
  const live = useRef<typeof state>(null);
  const stop = useRef<(() => void) | null>(null);
  const itemsRef = useRef(items);
  itemsRef.current = items;
  const shows = useRef(show);
  shows.current = show;
  const closeTabRef = useRef(closeTab);
  closeTabRef.current = closeTab;
  const front = useRef(current);
  front.current = current;
  // Closing a tab moves the current tab and the focus, which then does not leave the gesture.
  const closedOne = useRef(false);
  const list = useRef<HTMLDivElement>(null);
  const selected = useRef<HTMLDivElement>(null);

  function close(apply: boolean) {
    const closing = live.current;
    if (!closing) return;
    live.current = null;
    closedOne.current = false;
    stop.current?.(); stop.current = null;
    setState(null);
    const chosen = closing.order[closing.index]?.id;
    if (apply && chosen !== undefined && chosen !== front.current) shows.current(chosen);
  }

  function sync() {
    if (!live.current) return;
    const next = refreshTabSwitcher(live.current, itemsRef.current());
    if (!next) { close(false); return; }
    if (sameItems(live.current, next)) return;
    live.current = next; setState(next);
  }

  function choose(id: string) {
    const index = live.current?.order.findIndex(item => item.id === id) ?? -1;
    if (index < 0) return;
    live.current = { ...live.current!, index };
    close(true);
  }

  function remove(id: string) {
    const item = live.current?.order.find(entry => entry.id === id);
    if (!item || item.closable === false) return;
    closedOne.current = true;
    if (!closeTabRef.current(id)) { close(false); return; }
    const next = live.current ? removeFromTabSwitcher(live.current, id) : null;
    if (!next) { close(false); return; }
    live.current = next; setState(next);
  }

  // No current tab: the owner shows something else (a dialog, the settings) or has no tab left.
  useLayoutEffect(() => { if (current === null || !closedOne.current) close(false); }, [current]);
  useLayoutEffect(() => () => stop.current?.(), []);
  useLayoutEffect(() => { selected.current?.scrollIntoView({ block: "nearest" }); }, [state]);
  useEffect(() => { if (live.current) sync(); }, [items, state?.order]);
  useImperativeHandle(ref, () => ({
    listing: () => live.current !== null,
    refresh: sync,
    step(delta) {
      if (current === null) return;
      const next = live.current ? stepTabSwitcher(live.current, delta) : openTabSwitcher(itemsRef.current(), delta);
      if (!next) return;
      live.current = next; setState(next);
      if (stop.current) return;
      const released = (event: KeyboardEvent) => { if (event.key === "Control" && !event.ctrlKey) close(true); };
      const pressed = (event: KeyboardEvent) => {
        if (event.key === "Escape") { event.preventDefault(); event.stopPropagation(); }
        if (event.key !== "Control" && event.key !== "Shift" && !isTabSwitcherKey(event)) close(false);
      };
      const cancel = () => close(false);
      const pointed = (event: PointerEvent) => { if (!list.current?.contains(event.target as Node)) close(false); };
      const focused = () => { if (!closedOne.current) close(false); };
      window.addEventListener("keyup", released, true);
      window.addEventListener("keydown", pressed, true);
      window.addEventListener("pointerdown", pointed, true);
      window.addEventListener("focusin", focused, true);
      window.addEventListener("blur", cancel);
      stop.current = () => {
        window.removeEventListener("keyup", released, true);
        window.removeEventListener("keydown", pressed, true);
        window.removeEventListener("pointerdown", pointed, true);
        window.removeEventListener("focusin", focused, true);
        window.removeEventListener("blur", cancel);
      };
    },
  }));

  const highlighted = state?.order[state.index];
  return <>
    <span className="sr-only" role="status">{highlighted && [highlighted.label, highlighted.detail].filter(Boolean).join(" · ")}</span>
    {state && <div ref={list} className="tab-switcher" role="listbox" aria-label={t("Switch tabs")} onMouseDown={event => event.preventDefault()} onContextMenu={event => event.preventDefault()}>
      {state.order.map((item, at) => <div key={item.id} ref={at === state.index ? selected : undefined} role="option" aria-selected={at === state.index} className="tab-switcher-row" data-preview={item.preview || undefined} title={item.label}
        {...clicked(() => choose(item.id))}>
        {item.icon}<span className="tab-switcher-label">{item.label}</span>{item.detail && <span className="tab-switcher-detail">{item.detail}</span>}
        {item.closable !== false && <button type="button" className="tab-switcher-close" tabIndex={-1} aria-label={t("Close {name}", { name: item.label })} title={t("Close")}
          {...clicked(() => remove(item.id))}><AppIcon name="close" size={13} /></button>}
      </div>)}
    </div>}
  </>;
}
