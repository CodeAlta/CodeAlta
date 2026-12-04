import { useRef, useState } from "react";
import { Button, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import type { BoardArtboard } from "../../stage/boardModel";
import { SlideThumb } from "../../stage/SlideThumb";

export type SlideSorterProps = Readonly<{
  slides: readonly BoardArtboard[];
  selectedSlideIds: readonly string[];
  /** Address prefix of the compiled documents of the view: each card shows the slide itself. */
  previewPrefix?: string;
  onSelectSlides: (ids: readonly string[]) => void;
  onOpenSlide: (slideId: string) => void;
  onReorderSlide?: (slideId: string, beforeSlideId: string | null) => void | Promise<void>;
  onDuplicateSlides?: (slideIds: readonly string[]) => void | Promise<void>;
  onToggleSkipSlide?: (slide: BoardArtboard) => void | Promise<void>;
  onDeleteSlides?: (slideIds: readonly string[]) => void | Promise<void>;
  onAddSlide?: (afterSlideId?: string | null) => void | Promise<void>;
}>;

/** Where a dragged slide lands among the others: before the slide it is dropped on, or after it. */
export function sorterDropBefore(slides: readonly Readonly<{ id: string }>[], targetId: string, after: boolean): string | null {
  if (!after) return targetId;
  const index = slides.findIndex(s => s.id === targetId);
  return index >= 0 && index + 1 < slides.length ? slides[index + 1]!.id : null;
}

/** The slide the arrow keys of the sorter go to from a slide, in a grid of that many columns; null when there is none. */
export function sorterKeyTarget(count: number, index: number, key: string, columns: number): number | null {
  const step = key === "ArrowRight" ? 1 : key === "ArrowLeft" ? -1 : key === "ArrowDown" ? columns : key === "ArrowUp" ? -columns : 0;
  const next = key === "Home" ? 0 : key === "End" ? count - 1 : step !== 0 ? index + step : -1;
  return next >= 0 && next < count && next !== index ? next : null;
}

/**
 * Slide Sorter (the grid view of a deck): every slide as a card that shows the slide itself, in deck order. Click
 * selects (Shift for a range, Ctrl for several), a double click or Enter opens the slide, the arrow keys walk the grid,
 * Delete removes the selection and Ctrl+D duplicates it; a card dragged onto another lands before or after it,
 * whichever half it is dropped on.
 */
export function SlideSorter({
  slides,
  selectedSlideIds,
  previewPrefix,
  onSelectSlides,
  onOpenSlide,
  onReorderSlide,
  onDuplicateSlides,
  onToggleSkipSlide,
  onDeleteSlides,
  onAddSlide,
}: SlideSorterProps) {
  const gridRef = useRef<HTMLDivElement>(null);
  const [dragId, setDragId] = useState<string | null>(null);
  const [drop, setDrop] = useState<Readonly<{ id: string; after: boolean }> | null>(null);
  const selectedSet = new Set(selectedSlideIds);

  const handleCardClick = (slide: BoardArtboard, idx: number, event: React.MouseEvent) => {
    if (event.shiftKey && selectedSlideIds.length > 0) {
      const anchorIdx = slides.findIndex(s => s.id === selectedSlideIds[selectedSlideIds.length - 1]);
      if (anchorIdx >= 0) {
        const start = Math.min(anchorIdx, idx);
        const end = Math.max(anchorIdx, idx);
        onSelectSlides(slides.slice(start, end + 1).map(s => s.id));
        return;
      }
    }
    if (event.ctrlKey || event.metaKey) {
      const next = selectedSet.has(slide.id)
        ? selectedSlideIds.filter(id => id !== slide.id)
        : [...selectedSlideIds, slide.id];
      onSelectSlides(next.length > 0 ? next : [slide.id]);
      return;
    }
    onSelectSlides([slide.id]);
  };

  const canDeleteSelection = Boolean(onDeleteSlides && selectedSlideIds.length > 0 && selectedSlideIds.length < slides.length);
  const firstSelectedSlide = slides.find(s => selectedSet.has(s.id)) ?? null;
  const canDrag = Boolean(onReorderSlide && slides.length > 1);

  const columnsOfGrid = () => {
    const grid = gridRef.current;
    return grid ? Math.max(1, getComputedStyle(grid).gridTemplateColumns.split(" ").filter(Boolean).length) : 1;
  };

  const focusCard = (slideId: string) => {
    requestAnimationFrame(() => gridRef.current?.querySelector<HTMLElement>(`[data-slide-id="${CSS.escape(slideId)}"]`)?.focus());
  };

  const onCardKeyDown = (slide: BoardArtboard, idx: number, e: React.KeyboardEvent) => {
    if (e.key === "Enter") { e.preventDefault(); onOpenSlide(slide.id); return; }
    if (e.key === "Delete" && canDeleteSelection) { e.preventDefault(); void onDeleteSlides!(selectedSlideIds); return; }
    if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "d" && onDuplicateSlides && selectedSlideIds.length > 0) {
      e.preventDefault();
      void onDuplicateSlides(selectedSlideIds);
      return;
    }
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    const next = sorterKeyTarget(slides.length, idx, e.key, columnsOfGrid());
    if (next === null) return;
    e.preventDefault();
    const target = slides[next]!;
    onSelectSlides([target.id]);
    focusCard(target.id);
  };

  return (
    <div className="slides-sorter" role="region" aria-label="Slide sorter">
      <div className="slides-sorter-bar">
        <span className="slides-sorter-summary">
          {slides.length} {slides.length === 1 ? "slide" : "slides"}
          {selectedSlideIds.length > 1 ? ` · ${selectedSlideIds.length} selected` : ""}
        </span>
        <div className="slides-sorter-actions">
          {onAddSlide && (
            <Tooltip content="Add a slide after the selection" placement="bottom">
              <Button size="small" variant="minimal" icon={<AppIcon name="plus" size={13} />} aria-label="Add slide" onClick={() => void onAddSlide(selectedSlideIds.at(-1) ?? null)}>
                <span className="slides-sorter-action-label">Add</span>
              </Button>
            </Tooltip>
          )}
          {onDuplicateSlides && (
            <Tooltip content="Duplicate the selection (Ctrl+D)" placement="bottom">
              <Button size="small" variant="minimal" disabled={selectedSlideIds.length === 0} icon={<AppIcon name="duplicate" size={13} />} aria-label="Duplicate slides" onClick={() => void onDuplicateSlides(selectedSlideIds)}>
                <span className="slides-sorter-action-label">Duplicate</span>
              </Button>
            </Tooltip>
          )}
          {onToggleSkipSlide && (
            <Tooltip content={firstSelectedSlide?.skipped ? "Show the slide again when presenting" : "Skip the slide when presenting"} placement="bottom">
              <Button size="small" variant="minimal" disabled={!firstSelectedSlide} icon={<AppIcon name={firstSelectedSlide?.skipped ? "eye" : "hide"} size={13} />}
                aria-label={firstSelectedSlide?.skipped ? "Include slide" : "Skip slide"} onClick={() => { if (firstSelectedSlide) void onToggleSkipSlide(firstSelectedSlide); }}>
                <span className="slides-sorter-action-label">{firstSelectedSlide?.skipped ? "Include" : "Skip"}</span>
              </Button>
            </Tooltip>
          )}
          {onDeleteSlides && (
            <Tooltip content="Delete the selection (Delete); Ctrl+Z brings it back" placement="bottom">
              <Button size="small" variant="minimal" intent="danger" disabled={!canDeleteSelection} icon={<AppIcon name="trash" size={13} />} aria-label="Delete slides" onClick={() => void onDeleteSlides(selectedSlideIds)}>
                <span className="slides-sorter-action-label">Delete</span>
              </Button>
            </Tooltip>
          )}
        </div>
      </div>

      <div ref={gridRef} className="slides-sorter-grid" role="listbox" aria-multiselectable="true" aria-label="Slides grid">
        {slides.map((slide, idx) => {
          const isSelected = selectedSet.has(slide.id);
          const showSection = Boolean(slide.section && slide.section !== slides[idx - 1]?.section);
          return (
            <div
              key={slide.id}
              role="option"
              aria-selected={isSelected}
              tabIndex={isSelected || (selectedSlideIds.length === 0 && idx === 0) ? 0 : -1}
              className="slides-sorter-card"
              data-slide-id={slide.id}
              data-selected={isSelected || undefined}
              data-skipped={slide.skipped || undefined}
              data-dragging={dragId === slide.id || undefined}
              data-drop={drop?.id === slide.id ? (drop.after ? "after" : "before") : undefined}
              draggable={canDrag}
              onClick={e => handleCardClick(slide, idx, e)}
              onDoubleClick={() => onOpenSlide(slide.id)}
              onKeyDown={e => onCardKeyDown(slide, idx, e)}
              onDragStart={e => {
                if (!canDrag) return;
                e.dataTransfer.effectAllowed = "move";
                e.dataTransfer.setData("text/plain", slide.id);
                setDragId(slide.id);
              }}
              onDragEnd={() => { setDragId(null); setDrop(null); }}
              onDragOver={e => {
                if (!dragId || dragId === slide.id || !onReorderSlide) return;
                e.preventDefault();
                e.dataTransfer.dropEffect = "move";
                const box = e.currentTarget.getBoundingClientRect();
                const after = e.clientX - box.left > box.width / 2;
                setDrop(current => current?.id === slide.id && current.after === after ? current : { id: slide.id, after });
              }}
              onDragLeave={e => {
                if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setDrop(current => current?.id === slide.id ? null : current);
              }}
              onDrop={e => {
                if (!dragId || dragId === slide.id || !onReorderSlide) return;
                e.preventDefault();
                const box = e.currentTarget.getBoundingClientRect();
                const before = sorterDropBefore(slides.filter(s => s.id !== dragId), slide.id, e.clientX - box.left > box.width / 2);
                void onReorderSlide(dragId, before);
                setDragId(null);
                setDrop(null);
              }}
            >
              <div className="slides-sorter-thumb-wrap">
                <SlideThumb slide={slide} src={previewPrefix ? `${previewPrefix}${slide.file}` : null} className="slides-sorter-thumb" />
                {slide.skipped && <Tag minimal className="slides-sorter-skip-tag">Skipped</Tag>}
              </div>
              <div className="slides-sorter-caption">
                <span className="slides-sorter-number">{idx + 1}</span>
                <span className="slides-sorter-title" title={slide.title}>{slide.title}</span>
                {slide.hasNotes && <span className="slides-sorter-notes" title="Has speaker notes"><AppIcon name="notes" size={11} /></span>}
              </div>
              {showSection && <span className="slides-sorter-section" title={`Section: ${slide.section}`}>{slide.section}</span>}
            </div>
          );
        })}
      </div>
    </div>
  );
}
