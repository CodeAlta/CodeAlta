import { useState } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { buildSlideThumbnailSvgDataUri, type BoardArtboard } from "../../stage";

export type SlideSorterProps = Readonly<{
  slides: readonly BoardArtboard[];
  selectedSlideIds: readonly string[];
  onSelectSlides: (ids: readonly string[]) => void;
  onOpenSlide: (slideId: string) => void;
  onReorderSlide?: (slideId: string, beforeSlideId: string | null) => void | Promise<void>;
  onDuplicateSlides?: (slideIds: readonly string[]) => void | Promise<void>;
  onToggleSkipSlide?: (slide: BoardArtboard) => void | Promise<void>;
  onDeleteSlides?: (slideIds: readonly string[]) => void | Promise<void>;
  onAddSlide?: (afterSlideId?: string | null) => void | Promise<void>;
}>;

/**
 * Lightweight sectioned Slide Sorter grid (`viewMode === "grid"` for slides) backed by deterministic still thumbnails
 * (`SlideThumbnailCache`) instead of live iframes. Supports Shift/Ctrl multi-select, drag-to-reorder, and batch actions.
 */
export function SlideSorter({
  slides,
  selectedSlideIds,
  onSelectSlides,
  onOpenSlide,
  onReorderSlide,
  onDuplicateSlides,
  onToggleSkipSlide,
  onDeleteSlides,
  onAddSlide,
}: SlideSorterProps) {
  const [dragId, setDragId] = useState<string | null>(null);
  const [dropOverId, setDropOverId] = useState<string | null>(null);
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

  return (
    <div className="slides-sorter" role="region" aria-label="Slide sorter">
      <div className="slides-sorter-bar">
        <span className="slides-sorter-summary">
          {slides.length} {slides.length === 1 ? "slide" : "slides"}
          {selectedSlideIds.length > 1 ? ` · ${selectedSlideIds.length} selected` : ""}
        </span>
        <div className="slides-sorter-actions">
          {onAddSlide && (
            <Button size="small" minimal icon={<AppIcon name="plus" size={13} />} onClick={() => void onAddSlide(selectedSlideIds.at(-1) ?? null)}>
              Add slide
            </Button>
          )}
          {onDuplicateSlides && selectedSlideIds.length > 0 && (
            <Button size="small" minimal icon={<AppIcon name="duplicate" size={13} />} onClick={() => void onDuplicateSlides(selectedSlideIds)}>
              Duplicate
            </Button>
          )}
          {onToggleSkipSlide && firstSelectedSlide && (
            <Button size="small" minimal icon={<AppIcon name={firstSelectedSlide.skipped ? "eye" : "hide"} size={13} />} onClick={() => void onToggleSkipSlide(firstSelectedSlide)}>
              {firstSelectedSlide.skipped ? "Include" : "Skip"}
            </Button>
          )}
          {canDeleteSelection && (
            <Button size="small" minimal intent="danger" icon={<AppIcon name="trash" size={13} />} onClick={() => void onDeleteSlides!(selectedSlideIds)}>
              Delete ({selectedSlideIds.length})
            </Button>
          )}
        </div>
      </div>

      <div className="slides-sorter-grid" role="listbox" aria-multiselectable="true" aria-label="Slides grid">
        {slides.map((slide, idx) => {
          const isSelected = selectedSet.has(slide.id);
          return (
            <div
              key={slide.id}
              role="option"
              aria-selected={isSelected}
              tabIndex={0}
              className="slides-sorter-card"
              data-selected={isSelected || undefined}
              data-skipped={slide.skipped || undefined}
              data-dragging={dragId === slide.id || undefined}
              data-drop-over={dropOverId === slide.id || undefined}
              draggable={Boolean(onReorderSlide && slides.length > 1)}
              onClick={e => handleCardClick(slide, idx, e)}
              onDoubleClick={() => onOpenSlide(slide.id)}
              onKeyDown={e => {
                if (e.key === "Enter") { e.preventDefault(); onOpenSlide(slide.id); }
              }}
              onDragStart={e => {
                if (!onReorderSlide) return;
                e.dataTransfer.effectAllowed = "move";
                e.dataTransfer.setData("text/plain", slide.id);
                setDragId(slide.id);
              }}
              onDragEnd={() => { setDragId(null); setDropOverId(null); }}
              onDragOver={e => {
                if (!dragId || dragId === slide.id || !onReorderSlide) return;
                e.preventDefault();
                e.dataTransfer.dropEffect = "move";
                setDropOverId(slide.id);
              }}
              onDrop={e => {
                if (!dragId || dragId === slide.id || !onReorderSlide) return;
                e.preventDefault();
                void onReorderSlide(dragId, slide.id);
                setDragId(null);
                setDropOverId(null);
              }}
            >
              <div className="slides-sorter-thumb-wrap">
                <img
                  className="slides-sorter-thumb"
                  src={buildSlideThumbnailSvgDataUri(slide)}
                  alt={slide.title}
                  loading="lazy"
                />
                <span className="slides-sorter-badge">{idx + 1}</span>
                {slide.skipped && <Tag minimal className="slides-sorter-skip-tag">Skipped</Tag>}
              </div>
              <div className="slides-sorter-caption">
                <span className="slides-sorter-title" title={slide.title}>{slide.title}</span>
                <span className="slides-sorter-sub">
                  {slide.section ? `${slide.section} · ` : ""}{slide.layout ?? "content"}
                  {slide.hasNotes ? " · Notes" : ""}
                </span>
              </div>
            </div>
          );
        })}
      </div>
    </div>
  );
}
