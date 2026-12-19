import { useCallback, useEffect, useLayoutEffect, useRef, useState, type RefObject } from "react";
import { Button } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { modalDialogOpen } from "../modalDialogs";
import { useShellLanguage } from "../shellLanguage";
import { commentableSelection, selectedMarkdown } from "./selectionMarkdown";

/** Dispatched on `.session-workspace` (e.g. from EditMenu) to quote the active selection directly into the prompt. */
export const quoteSelectionEvent = "codealta:quote-selection";

type AnchorBox = Readonly<{ left: number; top: number }>;

type PillState = Readonly<{
  backward: boolean;
  quote: string;
}>;

const edgePadding = 8;
const pillGap = 6;

function onScrollbar(event: PointerEvent, scroller: HTMLElement): boolean {
  if (event.target !== scroller) return false;
  const bounds = scroller.getBoundingClientRect();
  return event.clientX >= bounds.left + scroller.clientWidth || event.clientY >= bounds.top + scroller.clientHeight;
}

function selectionIsBackward(selection: Selection): boolean {
  if (!selection.anchorNode || !selection.focusNode) return false;
  if (selection.anchorNode === selection.focusNode) return selection.anchorOffset > selection.focusOffset;
  const pos = selection.anchorNode.compareDocumentPosition(selection.focusNode);
  return (pos & Node.DOCUMENT_POSITION_PRECEDING) !== 0;
}

function selectedPassage(scroller: HTMLElement): PillState | null {
  const selection = scroller.ownerDocument.getSelection();
  const quote = selectedMarkdown(selection, scroller);
  if (!quote || !selection) return null;
  return {
    backward: selectionIsBackward(selection),
    quote,
  };
}

function edgeRectOfRange(range: Range, backward: boolean): DOMRect | null {
  const rects = Array.from(range.getClientRects()).filter(rect => rect.width > 0 || rect.height > 0);
  if (rects.length > 0) return backward ? rects[0] : rects[rects.length - 1];
  const fallback = range.getBoundingClientRect();
  return fallback.width > 0 || fallback.height > 0 ? fallback : null;
}

function positionForRect(
  rect: DOMRect,
  areaBox: DOMRect,
  scrollerBox: DOMRect,
  width: number,
  height: number,
): AnchorBox | null {
  // Hide when the anchor rect is scrolled completely outside the visible timeline viewport.
  if (rect.bottom < scrollerBox.top || rect.top > scrollerBox.bottom) return null;
  const areaWidth = Math.max(width + edgePadding * 2, areaBox.width);
  const centerX = rect.left + rect.width / 2 - areaBox.left;
  const left = Math.round(Math.max(edgePadding, Math.min(areaWidth - width - edgePadding, centerX - width / 2)));
  const roomBelow = scrollerBox.bottom - rect.bottom;
  const roomAbove = rect.top - scrollerBox.top;
  const flipped = roomBelow < height + pillGap + edgePadding && roomAbove > roomBelow;
  const rawTop = flipped
    ? rect.top - areaBox.top - height - pillGap
    : rect.bottom - areaBox.top + pillGap;
  const maxTop = Math.max(edgePadding, areaBox.height - height - edgePadding);
  const top = Math.round(Math.max(edgePadding, Math.min(maxTop, rawTop)));
  return { left, top };
}

/**
 * Floating selection pill (Quote + Copy Markdown, or Copy Markdown alone on read-only sessions)
 * for a session's timeline. Mounted inside `.session-timeline-area` alongside `BookmarkRail`.
 */
export function SelectionCommentLayer({
  sessionId,
  scroll,
  active,
  blocked = false,
  onQuote = null,
}: {
  sessionId: string;
  scroll: RefObject<HTMLDivElement | null>;
  active: boolean;
  /** True when another overlay occupies the timeline (e.g. askMode !== "none"). */
  blocked?: boolean;
  /** Inserts the recovered Markdown as a quote in this pane's prompt editor; null when read-only. */
  onQuote?: ((quote: string) => boolean) | null;
}) {
  const { t } = useShellLanguage();
  const layerRef = useRef<HTMLDivElement>(null);
  const [pill, setPill] = useState<PillState | null>(null);
  const [copied, setCopied] = useState(false);

  const dragging = useRef(false);
  const copyTimer = useRef<number | undefined>(undefined);
  const pillRef = useRef<PillState | null>(null);
  pillRef.current = pill;

  const enabled = active && !blocked;
  const enabledRef = useRef(enabled);
  enabledRef.current = enabled;
  const blockedRef = useRef(blocked);
  blockedRef.current = blocked;
  const onQuoteRef = useRef(onQuote);
  onQuoteRef.current = onQuote;

  const inspectSelection = useCallback(() => {
    if (!enabledRef.current || dragging.current || modalDialogOpen()) {
      setPill(null);
      return;
    }
    const scroller = scroll.current;
    setCopied(false);
    setPill(scroller ? selectedPassage(scroller) : null);
  }, [scroll]);

  const quoteSelection = useCallback((existing?: PillState | null) => {
    if (blockedRef.current || !onQuoteRef.current || modalDialogOpen()) return;
    const scroller = scroll.current;
    if (!scroller || scroller.closest("[inert], [hidden]")) return;
    const target = existing ?? selectedPassage(scroller);
    if (!target) return;
    if (!onQuoteRef.current(target.quote)) return;
    const selection = scroller.ownerDocument.getSelection();
    if (selection && !selection.isCollapsed && selection.anchorNode && scroller.contains(selection.anchorNode)) {
      selection.removeAllRanges();
    }
    setPill(null);
  }, [scroll]);

  useLayoutEffect(() => {
    if (!enabled) dragging.current = false;
    window.clearTimeout(copyTimer.current);
    setCopied(false);
    setPill(null);
  }, [enabled, sessionId]);

  // Measure the translated pill and keep it positioned beside the selection across scroll and split resizes.
  useLayoutEffect(() => {
    const layer = layerRef.current;
    const box = layer?.firstElementChild;
    const scroller = scroll.current;
    if (!enabled || !layer || !(box instanceof HTMLElement) || !scroller || !pill) return;
    let frame = 0;
    const place = () => {
      frame = 0;
      const area = layer.getBoundingClientRect();
      const range = commentableSelection(scroller.ownerDocument.getSelection(), scroller)?.range ?? null;
      const rect = range && edgeRectOfRange(range, pill.backward);
      if (!rect) { setPill(null); return; }
      const pos = positionForRect(rect, area, scroller.getBoundingClientRect(), box.offsetWidth, box.offsetHeight);
      if (!pos) { setPill(null); return; }
      box.style.left = `${pos.left}px`;
      box.style.top = `${pos.top}px`;
    };
    const schedule = () => { if (!frame) frame = requestAnimationFrame(place); };
    place();
    const observer = new ResizeObserver(schedule);
    observer.observe(layer);
    observer.observe(box);
    scroller.addEventListener("scroll", schedule, true);
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      scroller.removeEventListener("scroll", schedule, true);
    };
  }, [pill, enabled, scroll]);

  useEffect(() => () => {
    window.clearTimeout(copyTimer.current);
  }, []);

  // The press that activates an unfocused split happens before that pane starts listening
  // on the document. Track the start locally even while this pane is not the active one.
  useEffect(() => {
    const scroller = scroll.current;
    if (!scroller || blocked) return;
    const start = (event: PointerEvent) => {
      dragging.current = event.button === 0 && !onScrollbar(event, scroller);
    };
    scroller.addEventListener("pointerdown", start, true);
    return () => {
      dragging.current = false;
      scroller.removeEventListener("pointerdown", start, true);
    };
  }, [scroll, blocked, sessionId]);

  // Selection, pointer and keyboard tracking.
  useEffect(() => {
    const scroller = scroll.current;
    if (!scroller || !enabled) return;
    const doc = scroller.ownerDocument;
    let checkFrame = 0;

    const scheduleInspect = () => {
      cancelAnimationFrame(checkFrame);
      checkFrame = requestAnimationFrame(() => inspectSelection());
    };

    const onPointerDown = (event: PointerEvent) => {
      const target = event.target instanceof Element ? event.target : null;
      if (target && layerRef.current?.contains(target)) return;
      if (modalDialogOpen() || scroller.closest("[inert], [hidden]")) return;
      cancelAnimationFrame(checkFrame);
      dragging.current = false;
      if (onScrollbar(event, scroller)) return;
      setPill(null);
    };

    const onPointerUp = () => {
      if (!dragging.current) return;
      dragging.current = false;
      scheduleInspect();
    };

    const cancelDrag = () => {
      dragging.current = false;
      cancelAnimationFrame(checkFrame);
    };

    const onKeyUp = (event: KeyboardEvent) => {
      // With caret browsing the key can land on the page rather than on the timeline.
      if (event.isComposing || !(event.target === doc.body || event.target instanceof Node && scroller.contains(event.target))) return;
      if (event.key.startsWith("Arrow") || ["Home", "End", "PageUp", "PageDown"].includes(event.key)) scheduleInspect();
    };

    const onSelectionChange = () => {
      if (dragging.current) return;
      const selection = doc.getSelection();
      if (!selection || selection.isCollapsed) {
        if (pillRef.current) setPill(null);
      } else if (pillRef.current) scheduleInspect();
    };

    const onWindowKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        cancelAnimationFrame(checkFrame);
        // Hide the pill without preventing default so Escape still performs its normal action.
        setPill(null);
      }
    };

    doc.addEventListener("pointerdown", onPointerDown, true);
    window.addEventListener("pointerup", onPointerUp, true);
    doc.addEventListener("keyup", onKeyUp);
    doc.addEventListener("selectionchange", onSelectionChange);
    window.addEventListener("keydown", onWindowKeyDown);
    window.addEventListener("pointercancel", cancelDrag, true);
    window.addEventListener("blur", cancelDrag);

    return () => {
      cancelAnimationFrame(checkFrame);
      dragging.current = false;
      doc.removeEventListener("pointerdown", onPointerDown, true);
      window.removeEventListener("pointerup", onPointerUp, true);
      doc.removeEventListener("keyup", onKeyUp);
      doc.removeEventListener("selectionchange", onSelectionChange);
      window.removeEventListener("keydown", onWindowKeyDown);
      window.removeEventListener("pointercancel", cancelDrag, true);
      window.removeEventListener("blur", cancelDrag);
    };
  }, [enabled, inspectSelection, scroll, sessionId]);

  // Listen for EditMenu's "Quote selection" dispatched on this pane's `.session-workspace`.
  useEffect(() => {
    const scroller = scroll.current;
    const workspace = scroller?.closest<HTMLElement>(".session-workspace") ?? scroller?.parentElement ?? null;
    if (!scroller || !workspace || !onQuote) return;
    const onQuoteCommand = () => quoteSelection();
    workspace.addEventListener(quoteSelectionEvent, onQuoteCommand);
    return () => workspace.removeEventListener(quoteSelectionEvent, onQuoteCommand);
  }, [onQuote, quoteSelection, scroll, sessionId]);

  async function copySelectedMarkdown() {
    if (!pill) return;
    try {
      await navigator.clipboard.writeText(pill.quote);
      if (pillRef.current !== pill || !layerRef.current) return;
      setCopied(true);
      window.clearTimeout(copyTimer.current);
      copyTimer.current = window.setTimeout(() => setCopied(false), 1200);
    } catch {
      /* Clipboard unavailable: leave state unchanged. */
    }
  }

  return (
    <div ref={layerRef} className="selection-comment-layer">
      {enabled && pill && (
        <div
          className="selection-comment-pill"
          role="toolbar"
          aria-label={t("Selection actions")}
          onPointerDown={event => event.preventDefault()}
        >
          {onQuote ? (
            <>
              <Button
                size="small"
                variant="minimal"
                className="selection-comment-pill-primary"
                icon={<AppIcon name="comment" size={14} />}
                title={t("Quote selection")}
                onClick={() => quoteSelection(pill)}
              >
                {t("Quote")}
              </Button>
              <span className="selection-comment-pill-divider" aria-hidden="true" />
              <Button
                size="small"
                variant="minimal"
                className="selection-comment-pill-copy"
                icon={<AppIcon name={copied ? "check" : "copy"} size={14} />}
                aria-label={t(copied ? "Copied" : "Copy Markdown")}
                title={t(copied ? "Copied" : "Copy Markdown")}
                onClick={() => void copySelectedMarkdown()}
              />
            </>
          ) : (
            <Button
              size="small"
              variant="minimal"
              className="selection-comment-pill-copy selection-comment-pill-copy-only"
              icon={<AppIcon name={copied ? "check" : "copy"} size={14} />}
              onClick={() => void copySelectedMarkdown()}
            >
              {t(copied ? "Copied" : "Copy Markdown")}
            </Button>
          )}
        </div>
      )}
    </div>
  );
}
