import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type PointerEvent } from "react";
import { composerAvailableHeight, composerBounds, composerMinimum, resizeComposerHeight } from "./composerHeight";
import { useShellLanguage } from "./shellLanguage";

export function useComposerLayout(preferredHeight: number | undefined, onHeight: (height: number | undefined) => void) {
  // A FlexLayout factory can mount these nodes after its owning component's effects.
  // A callback ref makes the observer follow the actual portal DOM lifetime.
  const [workspace, workspaceRef] = useState<HTMLDivElement | null>(null);
  const barRef = useRef<HTMLDivElement>(null);
  const regionRef = useRef<HTMLDivElement>(null);
  const [layout, setLayout] = useState({ available: 0, rendered: 0, surface: 0, minimum: 0 });
  useLayoutEffect(() => {
    const region = regionRef.current;
    if (!workspace || !region) return;
    // The prompt surface and its editor, where the region shows them: an ask in the place of the prompt hides them.
    const prompt = () => {
      const surface = region.querySelector<HTMLElement>(":scope > .prompt-surface");
      const editor = surface?.querySelector<HTMLElement>(":scope > .prompt-editor");
      return surface && editor && surface.offsetHeight > 0 && editor.offsetHeight > 0 ? { surface, editor } : null;
    };
    // The height of what a container holds, not the height it is given: a least height or a resized region stretches it,
    // so measuring its own box or scrollHeight would keep the room of what showed in it once it is gone, and mixing
    // integer-rounded scrollHeight/offsetHeight with sub-pixel layout at fractional DPI oscillates by 1px (#723).
    const held = (container: HTMLElement) => {
      let top = Infinity, bottom = -Infinity;
      for (const child of Array.from(container.children)) {
        if (!(child instanceof HTMLElement)) continue;
        const childStyle = getComputedStyle(child);
        if (childStyle.display === "none" || childStyle.display === "contents" || childStyle.position === "absolute" || childStyle.position === "fixed") continue;
        const box = child.getBoundingClientRect();
        top = Math.min(top, box.top - parseFloat(childStyle.marginTop));
        bottom = Math.max(bottom, box.bottom + parseFloat(childStyle.marginBottom));
      }
      if (top > bottom) return 0;
      const containerStyle = getComputedStyle(container);
      return bottom - top
        + parseFloat(containerStyle.paddingTop) + parseFloat(containerStyle.paddingBottom)
        + parseFloat(containerStyle.borderTopWidth) + parseFloat(containerStyle.borderBottomWidth);
    };
    const measure = () => {
      const style = getComputedStyle(workspace);
      let chromeHeight = 0;
      for (const child of Array.from(workspace.children)) {
        if (!(child instanceof HTMLElement) || child.classList.contains("timeline-scroll") || child.classList.contains("session-timeline-area") || child === region) continue;
        const childStyle = getComputedStyle(child);
        if (childStyle.display === "none" || childStyle.position === "fixed" || childStyle.position === "absolute") continue;
        chromeHeight += child.offsetHeight + parseFloat(childStyle.marginTop) + parseFloat(childStyle.marginBottom);
      }
      const available = composerAvailableHeight(workspace.clientHeight,
        parseFloat(style.paddingTop) + parseFloat(style.paddingBottom), chromeHeight);
      const rendered = Math.round(region.getBoundingClientRect().height);
      const shown = prompt();
      // A surface that was hidden when the region last changed (a tab not in front) is watched once it shows.
      if (shown && watched !== shown.surface) watch(shown);
      const natural = shown ? held(shown.surface) : 0;
      const { surface, region: minimum } = shown
        ? composerMinimum(held(region) - shown.surface.getBoundingClientRect().height + natural, natural, shown.editor.getBoundingClientRect().height)
        : { surface: 0, region: 0 };
      setLayout(old => old.available === available && old.rendered === rendered && old.surface === surface && old.minimum === minimum
        ? old : { available, rendered, surface, minimum });
    };
    let watched: HTMLElement | null = null;
    const sizes = new ResizeObserver(measure);
    sizes.observe(workspace);
    // The surface and its editor change size inside a region that does not (a picture, a panel, a line of text at the
    // largest height): they are observed too, and found again when the region holds other children. So are the parts of
    // the surface, and what comes into it and goes: held at its least height, the surface itself does not change size
    // when one of them shrinks or goes.
    const watch = (shown: { surface: HTMLElement; editor: HTMLElement }) => {
      sizes.observe(shown.surface); sizes.observe(shown.editor);
      for (const part of Array.from(shown.surface.children)) sizes.observe(part);
      if (watched !== shown.surface) { watched = shown.surface; children.observe(shown.surface, { childList: true }); }
    };
    const changed = () => {
      sizes.disconnect(); sizes.observe(workspace);
      for (const child of Array.from(workspace.children)) sizes.observe(child);
      for (const child of Array.from(region.children)) sizes.observe(child);
      const shown = prompt();
      if (shown) watch(shown);
      measure();
    };
    const children = new MutationObserver(changed);
    children.observe(workspace, { childList: true });
    children.observe(region, { childList: true });
    changed();
    return () => { sizes.disconnect(); children.disconnect(); };
  }, [workspace]);
  const bounds = composerBounds(layout.available, layout.minimum);
  const height = preferredHeight === undefined ? undefined : resizeComposerHeight(preferredHeight, 0, bounds);
  // The region grows with what it holds up to the largest height, or has the height the splitter gave it; the prompt
  // surface never gets less than its smallest layout.
  const regionStyle = { ...height !== undefined ? { height } : layout.available > 0 ? { maxHeight: bounds.max } : {},
    ["--prompt-surface-min" as string]: `${layout.surface}px` } as CSSProperties;
  const pendingHeight = useRef<number | null>(null);
  useLayoutEffect(() => { pendingHeight.current = null; }, [preferredHeight]);
  const resize = (delta: number) => {
    // Hidden/unplaced panes have no viewport. Never save a zero-height preference.
    if (layout.available <= 0) return;
    const base = pendingHeight.current ?? height ?? regionRef.current?.getBoundingClientRect().height ?? layout.rendered;
    const next = resizeComposerHeight(base, delta, bounds);
    pendingHeight.current = next;
    onHeight(next);
  };
  return { workspaceRef, barRef, regionRef, height, regionStyle,
    splitter: { value: layout.rendered, min: bounds.min, max: bounds.max, automatic: preferredHeight === undefined,
      onResize: resize, onReset: () => onHeight(undefined) } };
}

export function ComposerSplitter({ value, min, max, automatic, onResize, onReset }: {
  value: number; min: number; max: number; automatic: boolean; onResize: (delta: number) => void; onReset: () => void;
}) {
  const { t } = useShellLanguage();
  const handle = useRef<HTMLDivElement>(null);
  const pointer = useRef<{ id: number; y: number } | null>(null);
  useEffect(() => {
    const blur = () => {
      const id = pointer.current?.id;
      pointer.current = null;
      if (id !== undefined && handle.current?.hasPointerCapture(id)) handle.current.releasePointerCapture(id);
    };
    window.addEventListener("blur", blur);
    return () => { window.removeEventListener("blur", blur); blur(); };
  }, []);
  function end(event: PointerEvent<HTMLDivElement>) {
    if (pointer.current?.id !== event.pointerId) return;
    pointer.current = null;
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
  }
  return <div ref={handle} className="composer-splitter" role="separator" aria-label={t("Resize timeline and composer")} aria-orientation="horizontal"
    aria-valuemin={Math.min(min, value)} aria-valuemax={Math.max(max, value)} aria-valuenow={value}
    aria-valuetext={t(automatic ? "Automatic, {height} pixels" : "{height} pixels", { height: value })}
    title={t("Arrow Up enlarges composer; Arrow Down shrinks; Home resets to automatic")} tabIndex={0}
    onKeyDown={event => {
      if (event.key !== "ArrowUp" && event.key !== "ArrowDown" && event.key !== "Home") return;
      event.stopPropagation();
      if (event.defaultPrevented || event.repeat || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229
        || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
      event.preventDefault();
      if (event.key === "Home") onReset(); else onResize(event.key === "ArrowUp" ? 16 : -16);
    }}
    onDoubleClick={onReset}
    onPointerDown={event => {
      if (!event.isPrimary || event.button !== 0 || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
      pointer.current = { id: event.pointerId, y: event.clientY };
      event.currentTarget.focus(); event.currentTarget.setPointerCapture(event.pointerId); event.preventDefault();
    }}
    onPointerMove={event => {
      if (pointer.current?.id !== event.pointerId || !event.currentTarget.hasPointerCapture(event.pointerId)) return;
      const delta = pointer.current.y - event.clientY;
      pointer.current.y = event.clientY;
      onResize(delta);
    }} onPointerUp={end} onPointerCancel={end}
    onLostPointerCapture={() => { pointer.current = null; }}><span /></div>;
}
