import { useLayoutEffect, useRef, type ReactNode } from "react";
import { Button } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { useTitleBarFold, type TitleBarButtons } from "./titleBarFold";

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
    if (fold === "shown") { shell.style.removeProperty("--window-actions-room"); return; }
    if (fold !== "folded") return;
    const measure = () => {
      if (element.querySelector(".bp6-popover-open")) return;
      shell.style.setProperty("--window-actions-room", `${Math.ceil(element.getBoundingClientRect().width) + gapPixels}px`);
    };
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    measure();
    return () => observer.disconnect();
  }, [fold]);
  useLayoutEffect(() => {
    const shell = box.current?.closest<HTMLElement>(".ide-shell");
    return () => { shell?.style.removeProperty("--window-actions-room"); };
  }, []);
  const label = t("Title bar buttons");
  return <div ref={box} className="window-actions" data-fold={mode === "auto" ? fold : undefined}
    onPointerEnter={controller.enter} onPointerLeave={controller.leave}
    // The menus of the buttons are in this tree but not in this box: what happens in them is not on the buttons.
    onFocus={event => {
      if (refocus.current !== "moving" && event.currentTarget.contains(event.target) && event.target.matches(":focus-visible")) controller.enter();
    }}
    onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) controller.leave(); }}
    onKeyDown={event => {
      if (event.key !== "Escape" || fold === "folded" || !event.currentTarget.contains(event.target as Node)) return;
      if (event.currentTarget.contains(document.activeElement)) refocus.current = "due";
      controller.escape();
    }}>
    {children}
    {mode === "auto" && fold !== "shown" && <Button ref={handle} variant="minimal" size="small" className="window-actions-handle"
      icon={<AppIcon name={fold === "peek" ? "chevronRight" : "chevronLeft"} size={14} />} aria-label={label} title={label}
      aria-expanded={fold === "peek"} onClick={controller.toggle} />}
  </div>;
}
