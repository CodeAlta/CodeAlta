import { useEffect, useMemo, useRef, useState } from "react";
import { Button, InputGroup, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { extractMarkdownToc, type MarkdownTocItem } from "./markdownParser";

export type MarkdownTocProps = Readonly<{
  /** Raw Markdown text of the document. */
  text: string;
  /** Current 1-based cursor line in the editor (used to highlight the active heading/slide). */
  activeLine: number;
  /** Container element bounding the floating panel's drag & resize area. */
  boundsRef: React.RefObject<HTMLDivElement | null>;
  /** Called when the user clicks a TOC item to navigate to its 1-based line. */
  onNavigateLine: (line: number) => void;
}>;

type RectState = {
  /** Offset from right edge when `x === null`; explicit left offset once dragged. */
  x: number | null;
  y: number;
  width: number;
  height: number;
};

const MIN_WIDTH = 190;
const MAX_WIDTH = 440;
const MIN_HEIGHT = 140;
const DEFAULT_WIDTH = 256;
const DEFAULT_HEIGHT = 360;
const EDGE_MARGIN = 12;

/**
 * Floating, collapsible, mouse-draggable, and mouse-resizable Table of Contents overlay for `<MarkdownEditor>`.
 * - Initially docked cleanly at the top-right corner of the editor surface.
 * - For Slides decks (`deck.md`), groups entries by Section and displays slide numbers, titles, layout pills, and notes badges.
 * - For regular Markdown documents, displays a nested heading outline (`H1`–`H6`) synced to the active cursor line.
 */
export function MarkdownToc({ text, activeLine, boundsRef, onNavigateLine }: MarkdownTocProps) {
  const toc = useMemo(() => extractMarkdownToc(text), [text]);
  const [collapsed, setCollapsed] = useState(false);
  const [userToggled, setUserToggled] = useState(false);
  const [filter, setFilter] = useState("");
  const [rect, setRect] = useState<RectState>({
    x: null,
    y: EDGE_MARGIN,
    width: DEFAULT_WIDTH,
    height: DEFAULT_HEIGHT,
  });
  const panelRef = useRef<HTMLDivElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const dragCleanupRef = useRef<(() => void) | null>(null);

  // Auto-collapse on narrow editor surfaces unless the user explicitly toggled it.
  useEffect(() => {
    const bounds = boundsRef.current;
    if (!bounds || userToggled) return;
    const sync = () => {
      if (bounds.clientWidth > 0 && bounds.clientWidth < 680) {
        setCollapsed(true);
      }
    };
    sync();
    const ro = new ResizeObserver(sync);
    ro.observe(bounds);
    return () => ro.disconnect();
  }, [boundsRef, userToggled]);

  // Keep dragged/resized panel clamped inside the editor surface when the window resizes.
  useEffect(() => {
    const bounds = boundsRef.current;
    if (!bounds) return;
    const clamp = () => {
      const bw = bounds.clientWidth;
      const bh = bounds.clientHeight;
      if (bw <= 0 || bh <= 0) return;
      setRect(prev => {
        const maxW = Math.max(MIN_WIDTH, Math.min(MAX_WIDTH, bw - EDGE_MARGIN * 2));
        const maxH = Math.max(MIN_HEIGHT, Math.floor(bh * 0.78));
        const width = Math.min(prev.width, maxW);
        const height = Math.min(prev.height, maxH);
        const y = Math.max(EDGE_MARGIN, Math.min(prev.y, Math.max(EDGE_MARGIN, bh - height - EDGE_MARGIN)));
        const x = prev.x === null ? null : Math.max(EDGE_MARGIN, Math.min(prev.x, Math.max(EDGE_MARGIN, bw - width - EDGE_MARGIN)));
        if (x === prev.x && y === prev.y && width === prev.width && height === prev.height) return prev;
        return { x, y, width, height };
      });
    };
    const ro = new ResizeObserver(clamp);
    ro.observe(bounds);
    return () => ro.disconnect();
  }, [boundsRef]);

  const filteredItems = useMemo(() => {
    const q = filter.trim().toLowerCase();
    if (!q) return toc.items;
    return toc.items.filter(item => {
      if (item.title.toLowerCase().includes(q)) return true;
      if (item.kind === "slide") {
        return item.slideId.toLowerCase().includes(q)
          || (item.section?.toLowerCase().includes(q) ?? false)
          || (item.layout?.toLowerCase().includes(q) ?? false)
          || String(item.slideNumber) === q;
      }
      return false;
    });
  }, [toc.items, filter]);

  const activeItemLine = useMemo(() => {
    let best = -1;
    for (const item of toc.items) {
      if (item.line <= activeLine) best = item.line;
      else break;
    }
    return best;
  }, [toc.items, activeLine]);

  // Keep the active TOC row scrolled into view when navigating the document.
  useEffect(() => {
    if (collapsed || activeItemLine < 0) return;
    const activeBtn = listRef.current?.querySelector<HTMLElement>("[data-active='true']");
    activeBtn?.scrollIntoView({ block: "nearest" });
  }, [collapsed, activeItemLine]);

  const minHeadingLevel = useMemo(() => {
    let min = 6;
    for (const item of toc.items) {
      if (item.kind === "heading" && item.level < min) min = item.level;
    }
    return min;
  }, [toc.items]);

  // Only show the floating TOC when the document actually has navigable structure (2+ headings or 1+ slide).
  const hasStructure = toc.isSlidesDeck ? toc.items.length >= 1 : toc.items.length >= 2;

  useEffect(() => {
    if (!hasStructure) {
      dragCleanupRef.current?.();
      dragCleanupRef.current = null;
    }
  }, [hasStructure]);

  useEffect(() => () => { dragCleanupRef.current?.(); dragCleanupRef.current = null; }, []);

  if (!hasStructure) return null;

  const startDrag = (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    if (event.target instanceof Element && event.target.closest("button, input")) return;
    const bounds = boundsRef.current;
    const panel = panelRef.current;
    if (!bounds || !panel) return;
    event.preventDefault();
    event.stopPropagation();

    dragCleanupRef.current?.();
    const boundsRect = bounds.getBoundingClientRect();
    const panelRect = panel.getBoundingClientRect();
    const startLeft = panelRect.left - boundsRect.left;
    const startTop = panelRect.top - boundsRect.top;
    const startClientX = event.clientX;
    const startClientY = event.clientY;
    const panelW = panelRect.width;
    const panelH = panelRect.height;

    const onMove = (e: PointerEvent) => {
      const nextX = Math.max(EDGE_MARGIN, Math.min(startLeft + (e.clientX - startClientX), Math.max(EDGE_MARGIN, boundsRect.width - panelW - EDGE_MARGIN)));
      const nextY = Math.max(EDGE_MARGIN, Math.min(startTop + (e.clientY - startClientY), Math.max(EDGE_MARGIN, boundsRect.height - panelH - EDGE_MARGIN)));
      setRect(prev => ({ ...prev, x: Math.round(nextX), y: Math.round(nextY) }));
    };
    const cleanup = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", cleanup);
      window.removeEventListener("pointercancel", cleanup);
      window.removeEventListener("blur", cleanup);
      if (dragCleanupRef.current === cleanup) dragCleanupRef.current = null;
    };
    dragCleanupRef.current = cleanup;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", cleanup);
    window.addEventListener("pointercancel", cleanup);
    window.addEventListener("blur", cleanup);
  };

  const startResize = (edge: "se" | "sw") => (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    const bounds = boundsRef.current;
    const panel = panelRef.current;
    if (!bounds || !panel) return;
    event.preventDefault();
    event.stopPropagation();

    dragCleanupRef.current?.();
    const boundsRect = bounds.getBoundingClientRect();
    const panelRect = panel.getBoundingClientRect();
    const startLeft = panelRect.left - boundsRect.left;
    const startTop = panelRect.top - boundsRect.top;
    const startW = panelRect.width;
    const startH = panelRect.height;
    const startClientX = event.clientX;
    const startClientY = event.clientY;
    // Clamp width and height against the panel's current offset inside the editor surface so resizing never clips outside bounds.
    const maxWForEdge = edge === "sw"
      ? Math.max(MIN_WIDTH, Math.min(MAX_WIDTH, startLeft + startW - EDGE_MARGIN))
      : Math.max(MIN_WIDTH, Math.min(MAX_WIDTH, boundsRect.width - startLeft - EDGE_MARGIN));
    const maxH = Math.max(MIN_HEIGHT, Math.min(Math.floor(boundsRect.height * 0.85), Math.floor(boundsRect.height - startTop - EDGE_MARGIN)));

    const onMove = (e: PointerEvent) => {
      const dx = e.clientX - startClientX;
      const dy = e.clientY - startClientY;
      const nextH = Math.round(Math.max(MIN_HEIGHT, Math.min(maxH, startH + dy)));
      if (edge === "sw") {
        // Anchored to right edge (ideal when docked in the top-right corner!)
        const nextW = Math.round(Math.max(MIN_WIDTH, Math.min(maxWForEdge, startW - dx)));
        const nextX = rect.x === null ? null : Math.round(Math.max(EDGE_MARGIN, startLeft + (startW - nextW)));
        setRect(prev => ({ ...prev, x: nextX, width: nextW, height: nextH }));
      } else {
        const nextW = Math.round(Math.max(MIN_WIDTH, Math.min(maxWForEdge, startW + dx)));
        setRect(prev => ({ ...prev, x: Math.round(startLeft), y: Math.round(startTop), width: nextW, height: nextH }));
      }
    };
    const cleanup = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", cleanup);
      window.removeEventListener("pointercancel", cleanup);
      window.removeEventListener("blur", cleanup);
      if (dragCleanupRef.current === cleanup) dragCleanupRef.current = null;
    };
    dragCleanupRef.current = cleanup;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", cleanup);
    window.addEventListener("pointercancel", cleanup);
    window.addEventListener("blur", cleanup);
  };

  const toggleCollapsed = () => {
    setUserToggled(true);
    setCollapsed(c => !c);
  };

  const posStyle: React.CSSProperties = rect.x === null
    ? { top: rect.y, right: EDGE_MARGIN, width: collapsed ? undefined : rect.width, maxHeight: collapsed ? undefined : rect.height }
    : { top: rect.y, left: rect.x, width: collapsed ? undefined : rect.width, maxHeight: collapsed ? undefined : rect.height };

  const titleLabel = toc.isSlidesDeck ? `Slides (${toc.items.length})` : "Outline";

  if (collapsed) {
    return (
      <div
        ref={panelRef}
        className="ca-md-toc ca-md-toc-collapsed"
        style={posStyle}
        onPointerDown={startDrag}
      >
        <Tooltip content={`Show ${titleLabel}`}>
          <Button
            size="small"
            minimal
            icon={<AppIcon name={toc.isSlidesDeck ? "artifact" : "list"} size={13} />}
            text={titleLabel}
            aria-label={`Expand ${titleLabel}`}
            onClick={toggleCollapsed}
          />
        </Tooltip>
      </div>
    );
  }

  let lastSection: string | undefined;

  return (
    <aside
      ref={panelRef}
      className="ca-md-toc"
      aria-label={toc.isSlidesDeck ? "Slides table of contents" : "Document table of contents"}
      style={{ ...posStyle, height: rect.height }}
      onMouseDown={e => e.stopPropagation()}
    >
      <div className="ca-md-toc-head" onPointerDown={startDrag} title="Drag to move outline">
        <span className="ca-md-toc-title">
          <AppIcon name={toc.isSlidesDeck ? "artifact" : "list"} size={13} />
          <span>{toc.isSlidesDeck ? "Slides" : "Outline"}</span>
          <Tag minimal round className="ca-md-toc-count">{toc.items.length}</Tag>
        </span>
        <Tooltip content="Collapse outline">
          <Button
            size="small"
            minimal
            icon={<AppIcon name="close" size={13} />}
            aria-label="Collapse outline"
            onClick={toggleCollapsed}
          />
        </Tooltip>
      </div>

      {toc.items.length > 10 && (
        <div className="ca-md-toc-filter">
          <InputGroup
            size="small"
            placeholder={toc.isSlidesDeck ? "Filter slides…" : "Filter headings…"}
            value={filter}
            onChange={e => setFilter(e.currentTarget.value)}
            rightElement={filter ? (
              <Button size="small" minimal icon={<AppIcon name="close" size={11} />} aria-label="Clear filter" onClick={() => setFilter("")} />
            ) : undefined}
          />
        </div>
      )}

      <div ref={listRef} className="ca-md-toc-list" role="navigation">
        {filteredItems.length === 0 ? (
          <div className="ca-md-toc-empty">No matching entries</div>
        ) : (
          filteredItems.map((item: MarkdownTocItem) => {
            const isActive = item.line === activeItemLine;
            if (item.kind === "slide") {
              const showSection = Boolean(item.section && item.section !== lastSection);
              if (item.section) lastSection = item.section;
              return (
                <div key={`slide:${item.slideNumber}:${item.line}`} className="ca-md-toc-slide-group">
                  {showSection && <div className="ca-md-toc-section">{item.section}</div>}
                  <button
                    type="button"
                    className="ca-md-toc-item ca-md-toc-slide"
                    data-active={isActive || undefined}
                    data-skipped={item.skipped || undefined}
                    title={`Slide ${item.slideNumber} (${item.slideId}) — Ln ${item.line}`}
                    onClick={() => onNavigateLine(item.line)}
                  >
                    <span className="ca-md-toc-slide-num">{String(item.slideNumber).padStart(2, "0")}</span>
                    <span className="ca-md-toc-slide-body">
                      <span className="ca-md-toc-slide-title">{item.title}</span>
                      {(item.layout || item.hasNotes || item.skipped) && (
                        <span className="ca-md-toc-slide-meta">
                          {item.layout && <span className="ca-md-toc-badge">{item.layout}</span>}
                          {item.hasNotes && <span className="ca-md-toc-badge ca-md-toc-badge-notes">notes</span>}
                          {item.skipped && <span className="ca-md-toc-badge ca-md-toc-badge-skip">skip</span>}
                        </span>
                      )}
                    </span>
                  </button>
                </div>
              );
            }
            const indent = Math.max(0, item.level - minHeadingLevel);
            return (
              <button
                key={`h:${item.line}:${item.title}`}
                type="button"
                className="ca-md-toc-item ca-md-toc-heading"
                data-level={item.level}
                data-active={isActive || undefined}
                style={{ paddingLeft: 10 + indent * 12 }}
                title={`${item.title} — Ln ${item.line}`}
                onClick={() => onNavigateLine(item.line)}
              >
                <span className="ca-md-toc-heading-text">{item.title}</span>
              </button>
            );
          })
        )}
      </div>

      <div
        className="ca-md-toc-resize ca-md-toc-resize-sw"
        role="separator"
        aria-label="Resize outline"
        title="Drag to resize"
        onPointerDown={startResize("sw")}
      />
      <div
        className="ca-md-toc-resize ca-md-toc-resize-se"
        role="separator"
        aria-label="Resize outline"
        title="Drag to resize"
        onPointerDown={startResize("se")}
      />
    </aside>
  );
}
