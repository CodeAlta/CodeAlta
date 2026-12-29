import { useEffect, useState, type RefObject } from "react";

/** How the buttons at the right of the title bar show: folded into a handle once unused, or always. */
export type TitleBarButtons = "auto" | "always";
export const titleBarButtonsChoices: readonly TitleBarButtons[] = ["auto", "always"];
export const titleBarButtonsStorageKey = "codealta.desktop.title-bar-buttons.v1";

/** Dispatched on `window` when the reserved folded width of the title bar actions changes, so the dock recalculates crowding. */
export const titleBarRoomChangedEvent = "codealta:titlebar-room-changed";

/**
 * What the buttons show: all of them in the room the tab strip leaves them (`shown`), the handle and what needs
 * attention (`folded`), or all of them over the end of the tab strip, which keeps the room of the folded ones (`peek`).
 */
export type TitleBarFold = "shown" | "folded" | "peek";

/** How long the buttons show when the window opens, so that the user sees what is there. */
export const launchMilliseconds = 10_000;
/** How long the buttons stay once the pointer and the focus left them. */
export const leaveMilliseconds = 1_000;

type Timers = Readonly<{ set: (run: () => void, milliseconds: number) => unknown; clear: (timer: unknown) => void }>;

/**
 * The fold of the title bar buttons. `held` says whether they must stay as they are for now (the pointer or the
 * keyboard is on them, one of their menus is open): a fold that is due waits for it to end, checking again after
 * `leaveMilliseconds`. The first fold comes `launchMilliseconds` after the mode is first `auto`; once the buttons
 * folded or were folded by the user, a change of mode to `auto` folds them after `leaveMilliseconds`.
 */
export function createTitleBarFold({ held, changed, timers }: {
  held: (fold: TitleBarFold) => boolean; changed: (fold: TitleBarFold) => void; timers: Timers;
}) {
  let fold: TitleBarFold = "shown";
  let mode: TitleBarButtons = "always";
  let launched = false;
  let timer: unknown;
  const set = (next: TitleBarFold) => { if (fold !== next) { fold = next; changed(next); } };
  const cancel = () => { if (timer !== undefined) { timers.clear(timer); timer = undefined; } };
  const later = (milliseconds: number) => { cancel(); timer = timers.set(attempt, milliseconds); };
  function attempt() {
    timer = undefined;
    launched = true;
    if (mode !== "auto" || fold === "folded") return;
    if (held(fold)) later(leaveMilliseconds); else set("folded");
  }
  function foldNow() { cancel(); launched = true; set("folded"); }
  return Object.freeze({
    get: (): TitleBarFold => fold,
    setMode(next: TitleBarButtons) {
      if (mode === next) return;
      mode = next;
      cancel();
      if (next === "always") { set("shown"); return; }
      // Chosen in Settings, the buttons fold as soon as they are left; at the start of the window, once they were seen.
      later(launched ? leaveMilliseconds : launchMilliseconds);
    },
    /** The pointer or the keyboard came to the handle. */
    enter() { if (mode === "auto" && fold === "folded") { cancel(); set("peek"); } else if (fold === "peek") cancel(); },
    /** The pointer stayed in the peeking box: cancel any pending fold without opening from folded. */
    keep() { if (fold === "peek") cancel(); },
    /** The pointer or the keyboard left them. */
    leave() { if (mode === "auto" && fold === "peek") later(leaveMilliseconds); },
    /** The handle was pressed. */
    toggle() { if (mode !== "auto") return; if (fold === "folded") { cancel(); set("peek"); } else foldNow(); },
    /** Escape was pressed on them. */
    escape() { if (mode === "auto" && fold !== "folded") foldNow(); },
    /** Stops the timer; a later `setMode` starts again where the fold is. */
    dispose() { cancel(); mode = "always"; },
  });
}
export type TitleBarFoldController = ReturnType<typeof createTitleBarFold>;

/** Horizontal edges and width of a DOM box, in CSS pixels. */
export type HorizontalBox = Readonly<{ left: number; right: number; width: number }>;

/**
 * Width of the non-draggable exclusion region that covers the title bar actions box and any visible child
 * overflowing its left edge (for example a flex item pushed left under `justify-content: flex-end`).
 * Expressed from `container.right` so horizontal CSS transforms (such as the peek slide-in) cancel out.
 */
export function titleBarActionsRegionWidth(container: HorizontalBox, visibleChildren: readonly HorizontalBox[]): number {
  let width = Math.max(0, container.width);
  for (const child of visibleChildren) {
    if (child.width <= 0) continue;
    const span = container.right - child.left;
    if (span > width) width = span;
  }
  return width <= 0.01 ? 0 : Math.ceil(width - 0.01);
}

/**
 * Whether the buttons in `box` must stay as they are: the pointer is on them, the keyboard focus is on one, or one of
 * their menus is open. While they all show in their own room, the pointer on the tab strip they share the title bar
 * with holds them too: folding them would move its tabs under the pointer.
 */
export function titleBarButtonsHeld(box: HTMLElement | null, fold: TitleBarFold): boolean {
  if (!box) return false;
  if (box.matches(":hover") || box.querySelector(":focus-visible, .bp6-popover-open, .plugin-buttons[data-menu-open]")) return true;
  return fold === "shown" && !!box.closest(".ide-shell")?.querySelector("[data-titlebar-end]:hover, [data-titlebar-crowded]:hover");
}

/** The fold of the buttons in `box`, for a mode, with what the box does when the pointer or the keyboard comes and goes. */
export function useTitleBarFold(mode: TitleBarButtons, box: RefObject<HTMLElement | null>) {
  const [fold, setFold] = useState<TitleBarFold>("shown");
  const [controller] = useState(() => createTitleBarFold({
    held: current => titleBarButtonsHeld(box.current, current), changed: setFold,
    timers: { set: (run, milliseconds) => window.setTimeout(run, milliseconds), clear: timer => window.clearTimeout(timer as number) },
  }));
  useEffect(() => { controller.setMode(mode); }, [controller, mode]);
  useEffect(() => controller.dispose, [controller]);
  return { fold, controller };
}
