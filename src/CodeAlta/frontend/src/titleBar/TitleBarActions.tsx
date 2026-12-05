import { useEffect, useLayoutEffect, useRef, type ReactNode } from "react";
import { Button } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { titleBarRoomChangedEvent, useTitleBarFold, type TitleBarButtons } from "./titleBarFold";

/** The room kept before the buttons, so that the last tab strip's buttons do not touch them. */
const gapPixels = 12;

/**
 * The buttons at the right of the title bar. With `auto`, they show when the window opens, then fold into a handle
 * once unused: the tab strip takes their room, and only what needs attention stays (titleBar.css). The pointer or the
 * keyboard on the handle shows them again over the end of the tab strip, without moving a tab.
 */
export function TitleBarActions({ mode, children }: { mode: TitleBarButtons; children: ReactNode }) {
  const { t } = useShellLanguage();
  const box = useRef<HTMLDivElement>(null);
  const handle = useRef<HTMLButtonElement>(null);
  const { fold, controller } = useTitleBarFold(mode, box);
  // Escape folds the buttons with the focus on one of them: the focus goes to the handle once it shows, without showing them again.
  const refocus = useRef<"due" | "moving" | null>(null);
  useLayoutEffect(() => {
    if (refocus.current !== "due" || fold !== "folded") return;
    refocus.current = "moving";
    handle.current?.focus();
    refocus.current = null;
  }, [fold]);
  // Folded, the tab strip leaves the buttons the room the box takes; a peek keeps that room, shown they take their own.
  useLayoutEffect(() => {
    const element = box.current;
    const shell = element?.closest<HTMLElement>(".ide-shell");
    if (!element || !shell) return;
    const notify = () => window.dispatchEvent(new Event(titleBarRoomChangedEvent));
    if (fold === "shown") {
      if (shell.style.getPropertyValue("--window-actions-room")) {
        shell.style.removeProperty("--window-actions-room");
        notify();
      }
      return;
    }
    if (fold !== "folded") return;
    const measure = () => {
      if (element.querySelector(".bp6-popover-open, .plugin-buttons[data-menu-open]")) return;
      const next = `${Math.ceil(element.getBoundingClientRect().width) + gapPixels}px`;
      if (shell.style.getPropertyValue("--window-actions-room") !== next) {
        shell.style.setProperty("--window-actions-room", next);
        notify();
      }
    };
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    measure();
    return () => observer.disconnect();
  }, [fold]);
  useLayoutEffect(() => {
    const shell = box.current?.closest<HTMLElement>(".ide-shell");
    return () => {
      if (shell?.style.getPropertyValue("--window-actions-room")) {
        shell.style.removeProperty("--window-actions-room");
        window.dispatchEvent(new Event(titleBarRoomChangedEvent));
      }
    };
  }, []);
  // A tap or click outside the peeking bar (and outside its portalled menus) folds it right away, especially on touch.
  useEffect(() => {
    if (fold !== "peek") return;
    const onPointerDown = (event: PointerEvent) => {
      const target = event.target as HTMLElement | null;
      if (!target || box.current?.contains(target) || target.closest(".bp6-overlay-content, .session-tab-popup")) return;
      controller.escape();
    };
    document.addEventListener("pointerdown", onPointerDown, true);
    return () => document.removeEventListener("pointerdown", onPointerDown, true);
  }, [fold, controller]);
  const label = t("Title bar buttons");
  return <div ref={box} className="window-actions" data-fold={mode === "auto" ? fold : undefined}
    onPointerEnter={event => { if (event.pointerType !== "touch") controller.keep(); }}
    onPointerLeave={event => { if (event.pointerType !== "touch") controller.leave(); }}
    // The menus of the buttons are in this tree but not in this box: what happens in them is not on the buttons.
    onFocus={event => {
      if (refocus.current !== "moving" && event.currentTarget.contains(event.target) && event.target.matches(":focus-visible")) {
        if ((event.target as Node) === handle.current || fold === "peek") controller.enter();
      }
    }}
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) controller.leave(); }}
    onKeyDown={event => {
      if (event.key !== "Escape" || fold === "folded" || !event.currentTarget.contains(event.target as Node)) return;
      // Leave Escape to an open popover or plugin context menu first.
      if (event.currentTarget.querySelector(".bp6-popover-open, .plugin-buttons[data-menu-open]")) return;
      event.preventDefault();
      event.stopPropagation();
      if (event.currentTarget.contains(document.activeElement)) refocus.current = "due";
      controller.escape();
    }}>
    {/* Placed before the actions in DOM order so keyboard users Tab forward from the handle into the revealed buttons. */}
    {mode === "auto" && fold !== "shown" && <Button ref={handle} variant="minimal" size="small" className="window-actions-handle"
      icon={<AppIcon name={fold === "peek" ? "chevronRight" : "chevronLeft"} size={14} />} aria-label={label} title={label}
      aria-expanded={fold === "peek"}
      onPointerEnter={event => { if (event.pointerType !== "touch") controller.enter(); }}
      onClick={controller.toggle} />}
    {children}
  </div>;
}
