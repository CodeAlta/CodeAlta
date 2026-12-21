import { useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type MouseEvent as ReactMouseEvent, type PointerEvent, type RefObject } from "react";
import { Actions, Model, TabNode, TabSetNode, type Action } from "flexlayout-react";
import { sessionTabDrop, type SessionTabDrop } from "./sessionTabDrag";
import { modalDialogOpen } from "./modalDialogs";

// Native HTML5 drags enter WebView2/OLE host drop handling. Pointer capture keeps
// session docking entirely in the WebApp while FlexLayout still owns the model.
/**
 * What a drag does outside its window, where the page has no pane: the window under the pointer is told (`over`, with no
 * point once the pointer is back or the drag ended), and a release there moves the tab to it, or to a new window (`drop`).
 */
export type SessionTabDragOut = Readonly<{
  over: (node: TabNode, point: Readonly<{ x: number; y: number }> | null) => void;
  drop: (node: TabNode, point: Readonly<{ x: number; y: number }>) => void;
}>;

export function useSessionTabDrag(root: RefObject<HTMLDivElement | null>, model: Model, capture: () => () => boolean,
  allowed: (action: Action, current: () => boolean) => boolean, apply: (action: Action, current: () => boolean) => void, out?: SessionTabDragOut,
  lateClick?: (id: string, at: number) => void) {
  const [preview, setPreview] = useState<SessionTabDrop | null>(null);
  const gesture = useRef<{ pointerId: number; node: TabNode; header: HTMLElement; x: number; y: number;
    dragging: boolean; current: () => boolean; outside?: boolean; told?: number } | null>(null);
  const outLatest = useRef(out); outLatest.current = out;
  // Whether a point of the page is outside its window: the captured pointer keeps reporting there while the button is held.
  const outsideOf = (clientX: number, clientY: number) => {
    const window = root.current?.ownerDocument.defaultView;
    return !!window && (clientX < 0 || clientY < 0 || clientX >= window.innerWidth || clientY >= window.innerHeight);
  };
  const suppressClick = useRef(false);
  // The press the dock stopped holding before its release: the release of that pointer is still the dock's, and it is
  // a click of the tab when the press had not become a drag and was not given up.
  const lost = useRef<{ pointerId: number; press: TabPress | null } | null>(null);
  // The release of a press on its tab that came after the list of sessions was replaced and before the window was drawn
  // with it: this render cannot say whether the tab may be shown, the next one does. `at` is the time of the release.
  const awaited = useRef<{ press: TabPress; at: number } | null>(null);
  const lateClickLatest = useRef(lateClick); lateClickLatest.current = lateClick;
  const giveUpClick = () => { if (lost.current?.press) lost.current = { pointerId: lost.current.pointerId, press: null }; };

  /** Stops holding the press. `click` says whether its release may still be a click of its tab. */
  function cancel(click = true, updatePreview = true) {
    const pending = gesture.current;
    gesture.current = null;
    if (pending?.outside) outLatest.current?.over(pending.node, null);
    if (pending) lost.current = { pointerId: pending.pointerId, press: click && !pending.dragging ? pending : null };
    if (pending && root.current?.hasPointerCapture(pending.pointerId)) root.current.releasePointerCapture(pending.pointerId);
    if (updatePreview) setPreview(null);
  }
  function current() {
    const pending = gesture.current;
    return !!pending && pending.current() && model.getNodeById(pending.node.getId()) === pending.node
      && allowed(Actions.selectTab(pending.node.getId()), pending.current)
      && !root.current?.ownerDocument.querySelector(modalDialog);
  }
  useLayoutEffect(() => {
    if (gesture.current && !current()) cancel();
    const late = awaited.current, fresh = capture();
    if (!late || !fresh()) return;
    awaited.current = null;
    if (!show(late.press, fresh)) return;
    focusTabSoon(late.press);
    lateClickLatest.current?.(late.press.node.getId(), late.at);
  });
  useEffect(() => {
    const window = root.current?.ownerDocument.defaultView;
    const blur = () => cancel();
    const forget = () => { lost.current = null; awaited.current = null; };
    // A new press, wherever it is in the window, ends what was left of the one before: its release is not a click of that
    // tab. So does the release of that press outside the dock, which the dock does not see.
    const pressed = (event: globalThis.PointerEvent) => { if (event.isPrimary && !gesture.current) forget(); };
    const released = (event: globalThis.PointerEvent) => { if (lost.current?.pointerId === event.pointerId) lost.current = null; };
    // The Escape key gives up a press the dock no longer holds, wherever the keyboard is; any key says that the person
    // went on with something else than the release that waits.
    // An Escape that ends a text composition is not that key.
    const key = (event: globalThis.KeyboardEvent) => {
      awaited.current = null;
      if (event.key === "Escape" && !event.isComposing && event.keyCode !== 229) giveUpClick();
    };
    // The pointer goes away from where its press was, anywhere in the window: that is the start of a drag the dock no
    // longer follows, not a click. Nor is it one once another button is held: the main button can then be released and
    // pressed again without a release or a press of the pointer.
    const moved = (event: globalThis.PointerEvent) => {
      const held = lost.current;
      if (held?.pointerId === event.pointerId && held.press && (event.buttons & ~1 || draggedFrom(held.press, event.clientX, event.clientY))) giveUpClick();
    };
    window?.addEventListener("blur", blur);
    window?.addEventListener("pointerdown", pressed, true);
    window?.addEventListener("pointerup", released);
    window?.addEventListener("keydown", key, true);
    window?.addEventListener("pointermove", moved, true);
    return () => {
      window?.removeEventListener("blur", blur); window?.removeEventListener("pointerdown", pressed, true); window?.removeEventListener("pointerup", released);
      window?.removeEventListener("keydown", key, true); window?.removeEventListener("pointermove", moved, true);
      cancel(false, false); forget();
    };
  }, [model, root]);

  function dropAt(clientX: number, clientY: number): SessionTabDrop | null {
    const pending = gesture.current, container = root.current;
    if (!pending || !container || !current()) return null;
    const bounds = container.getBoundingClientRect(), point = { x: clientX - bounds.x, y: clientY - bounds.y };
    const hit = container.ownerDocument.elementFromPoint(clientX, clientY);
    // Do not dock through a dialog, popup or another workspace surface.
    if (!hit || !container.contains(hit) || hit.closest('[role="menu"], .session-tab-more')) return null;
    let drop: SessionTabDrop | null = null;
    model.visitNodes(node => {
      if (drop || !(node instanceof TabSetNode)) return;
      const rect = node.getRect();
      if (point.x < rect.x || point.x >= rect.x + rect.width || point.y < rect.y || point.y >= rect.y + rect.height) return;
      const strip = hit.closest(".flexlayout__tabset_tabbar_outer");
      const headers = strip ? Array.from(strip.querySelectorAll<HTMLElement>('[role="tab"]')).map(header => {
        const id = header.querySelector<HTMLElement>("[data-session-node]")?.dataset.sessionNode;
        const tab = id ? model.getNodeById(id) : undefined;
        return { tab, rect: header.getBoundingClientRect() };
      }).filter(value => value.tab instanceof TabNode && value.tab.getParent() === node && value.rect.width > 0) : [];
      let insertion: { index: number; rect: { x: number; y: number; width: number; height: number } } | undefined;
      if (headers.length) {
        const before = headers.find(value => clientX < value.rect.x + value.rect.width / 2);
        const header = before ?? headers[headers.length - 1];
        insertion = { index: before ? node.getTabNodes().indexOf(before.tab as TabNode) : -1,
          rect: { x: (before ? header.rect.x : header.rect.right) - bounds.x - 2, y: header.rect.y - bounds.y,
            width: 3, height: header.rect.height } };
      }
      const candidate = sessionTabDrop(pending.node, node, rect, point, insertion);
      if (candidate && allowed(candidate.action, pending.current)) drop = candidate;
    });
    return drop;
  }
  /**
   * Keeps a mouse press in the tabs of a title-bar tab bar from starting a move of the window. In a web view without
   * `app-region` (WebKitGTK) the desktop shell moves the window on the mouse press of a drag region, which reaches it
   * from the document, and cancels that press: the compositor then keeps the release, and the close button and the
   * selected tab never get their click. The press stops at the dock, and its click still comes.
   *
   * It is the mouse press that is kept, not the pointer press: once the window was moved from the rest of the title
   * bar, the web view never saw its release and takes the button as still held, and reports every press that follows
   * as a move of the pointer, with no pointer press, until a release. Only the mouse press comes each time.
   *
   * The gaps between the tabs and beside them, and the space around the buttons that end the bar, are kept too, as
   * the stylesheet keeps them where `app-region` exists: a press that misses a tab or a button by a pixel moves no
   * window. The buttons themselves are no part of the shell's drag region, and keep their mouse press.
   */
  function keepTabBarPress(event: ReactMouseEvent<HTMLDivElement>) {
    if (event.button !== 0 || cssSupportsAppRegion()) return;
    const target = event.target as HTMLElement;
    const kept = target.closest('[data-neoastra-drag-region] :is(.flexlayout__tabset_tabbar_inner, .flexlayout__tab_toolbar)');
    if (!kept || kept.classList.contains("flexlayout__tab_toolbar") && target.closest("button")) return;
    event.preventDefault(); event.stopPropagation();
    pressOutsidePopovers(event);
  }
  function down(event: PointerEvent<HTMLDivElement>) {
    if (event.isPrimary && !gesture.current) suppressClick.current = false;
    if (gesture.current || !event.isPrimary || event.button !== 0 || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
    const target = event.target as HTMLElement;
    if (target.closest('.flexlayout__tab_button_trailing, button, input, [role="button"]')) return;
    const header = target.closest<HTMLElement>('.flexlayout__tab_button[role="tab"]');
    const id = header?.querySelector<HTMLElement>("[data-session-node]")?.dataset.sessionNode;
    const node = id ? model.getNodeById(id) : undefined, captured = capture();
    if (!header || !(node instanceof TabNode) || !node.isEnableDrag() || !captured()
      || event.currentTarget.ownerDocument.querySelector(modalDialog)
      || !allowed(Actions.selectTab(node.getId()), captured)) return;
    // Do not select on down: App selection would invalidate the captured gesture
    // and may remove a temporary tab before its drop geometry has been used.
    suppressClick.current = false;
    gesture.current = { pointerId: event.pointerId, node, header, x: event.clientX, y: event.clientY, dragging: false, current: captured };
    event.preventDefault(); event.stopPropagation();
    pressOutsidePopovers(event);
    header.focus({ preventScroll: true });
    event.currentTarget.setPointerCapture(event.pointerId);
  }
  function move(event: PointerEvent<HTMLDivElement>) {
    const pending = gesture.current;
    if (!pending || pending.pointerId !== event.pointerId) return;
    // The move that ends the hold counts: a press that is that far from where it began is no click.
    const near = !draggedFrom(pending, event.clientX, event.clientY);
    if (!current()) { cancel(near); return; }
    // No button at all is what a web view says of a pointer that enters or leaves it; another button alone means that
    // the main one was released while it was held, which is no click.
    if (!(event.buttons & 1)) { cancel(near && event.buttons === 0); return; }
    event.preventDefault(); event.stopPropagation();
    if (!pending.dragging && !draggedFrom(pending, event.clientX, event.clientY)) return;
    pending.dragging = true;
    // Outside the window the tab goes to another one: the window under the pointer draws where, a few times a second.
    if (outLatest.current && outsideOf(event.clientX, event.clientY)) {
      pending.outside = true;
      setPreview(null);
      if (!pending.told || event.timeStamp - pending.told > 60) { pending.told = event.timeStamp; outLatest.current.over(pending.node, { x: event.clientX, y: event.clientY }); }
      return;
    }
    if (pending.outside) { pending.outside = false; pending.told = undefined; outLatest.current?.over(pending.node, null); }
    setPreview(dropAt(event.clientX, event.clientY));
  }
  /**
   * A press that the dock stopped holding before it became a drag is still a click of its tab when it is released on
   * that tab: the window was drawn again between the press and the release (another list of sessions), or the web
   * view reported a move of the pointer with no button (WebKitGTK does when the pointer enters or leaves it). The tab
   * is shown when it is still there and may still be shown, as the window is at the release.
   *
   * Where the release is, is judged at the release. Whether the tab may be shown cannot be when the release comes
   * after the list of sessions was replaced and before the window is drawn with it: what this render knows is no
   * longer true. The render that follows shows the tab (`awaited`), and tells it as a late click.
   */
  function clickReleased(press: TabPress, clientX: number, clientY: number, at: number): boolean {
    const container = root.current, id = press.node.getId(), fresh = capture();
    const header = container?.ownerDocument.elementFromPoint(clientX, clientY)?.closest<HTMLElement>('.flexlayout__tab_button[role="tab"]');
    if (!container || draggedFrom(press, clientX, clientY) || !header || !container.contains(header)
      || header.querySelector<HTMLElement>("[data-session-node]")?.dataset.sessionNode !== id) return false;
    if (fresh()) return show(press, fresh);
    awaited.current = { press, at };
    return false;
  }
  /** Whether the release of a press on its tab waits for the window to be drawn again, to be a click of it or not. */
  const clickAwaited = () => !!awaited.current;
  /** Shows the tab of a press when it is still there and may be shown. */
  function show(press: TabPress, fresh: () => boolean): boolean {
    const id = press.node.getId();
    if (model.getNodeById(id) !== press.node || root.current?.ownerDocument.querySelector(modalDialog) || !allowed(Actions.selectTab(id), fresh)) return false;
    apply(Actions.selectTab(id), fresh);
    return true;
  }
  // A moved tab gets a new button, but its factory/editor remains mounted. Do
  // not steal focus from an editor, a popup, or a dialog opened meanwhile.
  function focusTabSoon(press: TabPress) {
    requestAnimationFrame(() => {
      const container = root.current, document = container?.ownerDocument;
      if (!container || !document || model.getNodeById(press.node.getId()) !== press.node
        || modalDialogOpen()
        || document.activeElement !== document.body && document.activeElement !== press.header) return;
      Array.from(container.querySelectorAll<HTMLElement>("[data-session-node]")).find(node => node.dataset.sessionNode === press.node.getId())
        ?.closest<HTMLElement>('[role="tab"]')?.focus({ preventScroll: true });
    });
  }
  /** Ends a press on a tab; returns the id of the tab when the press was a plain click that selected it. */
  function up(event: PointerEvent<HTMLDivElement>): string | undefined {
    const pending = gesture.current;
    if (!pending) {
      const held = lost.current;
      if (held?.pointerId !== event.pointerId) return undefined;
      lost.current = null; suppressClick.current = true;
      event.preventDefault(); event.stopPropagation();
      // The release of another button of the pointer is not the release of the press.
      if (!held.press || event.button !== 0 || !clickReleased(held.press, event.clientX, event.clientY, event.timeStamp)) return undefined;
      focusTabSoon(held.press);
      return held.press.node.getId();
    }
    if (pending.pointerId !== event.pointerId) return undefined;
    // Released outside the window: another window takes the tab, or a new one does.
    if (outLatest.current && pending.dragging && current() && outsideOf(event.clientX, event.clientY)) {
      suppressClick.current = true;
      pending.outside = false;
      cancel(); lost.current = null; event.preventDefault(); event.stopPropagation();
      outLatest.current.over(pending.node, null);
      outLatest.current.drop(pending.node, { x: event.clientX, y: event.clientY });
      return undefined;
    }
    const valid = current(), drop = valid && pending.dragging ? dropAt(event.clientX, event.clientY) : null;
    suppressClick.current = true;
    cancel(); lost.current = null; event.preventDefault(); event.stopPropagation();
    let clicked = false;
    if (drop) apply(drop.action, pending.current);
    else if (valid && !pending.dragging) { apply(Actions.selectTab(pending.node.getId()), pending.current); clicked = true; }
    // What the press was held with is no longer true, and the window has not been drawn again yet to say so.
    else if (!pending.dragging) clicked = clickReleased(pending, event.clientX, event.clientY, event.timeStamp);
    focusTabSoon(pending);
    return clicked ? pending.node.getId() : undefined;
  }
  // The pointer is gone (cancelled, or captured by something else): no release of it is a click.
  function end(event: PointerEvent<HTMLDivElement>) {
    if (gesture.current?.pointerId === event.pointerId) cancel(false);
  }
  function keyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (!gesture.current || event.key !== "Escape" || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return false;
    cancel(false); event.preventDefault(); event.stopPropagation(); return true;
  }
  function click(detail: number) {
    const suppressed = detail > 0 && suppressClick.current;
    suppressClick.current = false;
    return suppressed;
  }
  return { preview, down, keepTabBarPress, move, up, clickAwaited, end, keyDown, click };
}

/** A press on a tab: the tab, its button, and where the pointer was. */
type TabPress = Readonly<{ node: TabNode; header: HTMLElement; x: number; y: number }>;

/** Whether the pointer went far enough from where it was pressed for the press to be a drag. */
function draggedFrom(press: Readonly<{ x: number; y: number }>, clientX: number, clientY: number) {
  return Math.hypot(clientX - press.x, clientY - press.y) >= 5;
}

/** A dialog that takes the whole window: no tab is pressed, dragged or shown under it. */
const modalDialog = 'dialog[open], [role="dialog"][aria-modal="true"]';

/** Whether the web view moves the window by the CSS `app-region` of its title bar, as Chromium does. */
function cssSupportsAppRegion() {
  return typeof CSS !== "undefined" && CSS.supports("app-region", "drag");
}

/**
 * A press whose default is prevented has no mouse press, and one stopped at the dock does not reach the document: the
 * popovers that close on a press outside them (a menu,
 * the form of a review) are given one, or they stay open over the tab shown next and take its keyboard back.
 */
function pressOutsidePopovers(event: PointerEvent<HTMLDivElement> | ReactMouseEvent<HTMLDivElement>) {
  event.currentTarget.ownerDocument.dispatchEvent(new MouseEvent("mousedown", { bubbles: true, button: 0, clientX: event.clientX, clientY: event.clientY }));
}
