import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import { Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { SlideThumb } from "../../stage/SlideThumb";
import type { PresenterSlidePreview } from "./PresenterView";

export type SpeakerFilmstripProps = Readonly<{
  slides: readonly Readonly<{ id: string; title: string }>[];
  /** The slide that shows. */
  activeIndex: number;
  /** The compiled slide the audience sees, for its picture; null when there is none. */
  previewOf?: (slideId: string) => PresenterSlidePreview | null;
  /** Goes to a slide, by its place in the deck. */
  onPick: (index: number) => void;
  /** Opens the board of all slides. */
  onOpenOverview: () => void;
}>;

/**
 * The slides of the show in a row under the speaker console: their pictures, numbers and titles. The slide that shows
 * stays in the middle of the row; the wheel and the two buttons at its ends scroll it.
 */
export function SpeakerFilmstrip({ slides, activeIndex, previewOf, onPick, onOpenOverview }: SpeakerFilmstripProps) {
  const scrollRef = useRef<HTMLDivElement>(null);
  // Whether slides wait beyond each end of the row.
  const [more, setMore] = useState<Readonly<{ before: boolean; after: boolean }>>({ before: false, after: false });
  const measure = useCallback(() => {
    const row = scrollRef.current;
    if (!row) return;
    const before = row.scrollLeft > 1, after = row.scrollLeft + row.clientWidth < row.scrollWidth - 1;
    setMore(now => now.before === before && now.after === after ? now : { before, after });
  }, []);

  const activeRef = useRef(activeIndex);
  activeRef.current = activeIndex;
  // Brings the slide that shows to the middle of the row.
  const center = useCallback((smooth: boolean) => {
    const row = scrollRef.current;
    const item = row?.querySelector<HTMLElement>(`[data-index="${activeRef.current}"]`);
    if (!row || !item) return;
    const left = item.offsetLeft - (row.clientWidth - item.offsetWidth) / 2;
    row.scrollTo({ left, behavior: smooth && !window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "smooth" : "auto" });
  }, []);

  useEffect(() => {
    const row = scrollRef.current;
    if (!row) return;
    measure();
    // A row that changes size keeps the slide that shows in its middle.
    let width = row.clientWidth;
    const resized = new ResizeObserver(() => {
      if (row.clientWidth !== width) { width = row.clientWidth; center(false); }
      measure();
    });
    resized.observe(row);
    // The wheel scrolls the row sideways; a wheel or a pad that already scrolls sideways is left alone.
    const onWheel = (event: WheelEvent) => {
      if (event.ctrlKey || Math.abs(event.deltaX) >= Math.abs(event.deltaY) || row.scrollWidth <= row.clientWidth) return;
      event.preventDefault();
      row.scrollLeft += event.deltaMode === WheelEvent.DOM_DELTA_LINE ? event.deltaY * 40 : event.deltaY;
    };
    row.addEventListener("wheel", onWheel, { passive: false });
    return () => { resized.disconnect(); row.removeEventListener("wheel", onWheel); };
  }, [measure, center]);

  // The slide that shows comes to the middle of the row: at once when the row opens, smoothly after.
  const placed = useRef(false);
  useLayoutEffect(() => {
    center(placed.current);
    placed.current = true;
    measure();
  }, [activeIndex, slides.length, measure, center]);

  const page = (direction: 1 | -1) => {
    const row = scrollRef.current;
    if (row) row.scrollBy({ left: direction * row.clientWidth * 0.8, behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
  };

  return (
    <nav className="slides-speaker-strip" aria-label="Slides">
      <Tooltip content="All slides (G)" placement="top" hoverOpenDelay={350}>
        <button type="button" className="slides-speaker-strip-all" onClick={onOpenOverview}>
          <AppIcon name="grid" size={16} />
          <span>All slides</span>
        </button>
      </Tooltip>
      <div className="slides-speaker-strip-track" data-more-before={more.before || undefined} data-more-after={more.after || undefined}>
        <div ref={scrollRef} className="slides-speaker-strip-row" onScroll={measure}>
          {slides.map((slide, index) => {
            const preview = previewOf?.(slide.id) ?? null;
            return (
              <button
                key={slide.id}
                type="button"
                className="slides-speaker-strip-item"
                data-index={index}
                data-active={index === activeIndex || undefined}
                aria-current={index === activeIndex ? "true" : undefined}
                aria-label={slide.title ? `Slide ${index + 1}: ${slide.title}` : `Slide ${index + 1}`}
                title={slide.title}
                onClick={() => onPick(index)}
              >
                {preview
                  ? <SlideThumb slide={{ title: slide.title, ...preview }} src={preview.src} className="slides-speaker-strip-thumb" />
                  : <span className="slides-speaker-strip-thumb slides-speaker-strip-thumb-empty" aria-hidden="true" />}
                <span className="slides-speaker-strip-caption" aria-hidden="true">
                  <span className="slides-speaker-strip-num">{index + 1}</span>
                  <span className="slides-speaker-strip-title">{slide.title}</span>
                </span>
              </button>
            );
          })}
        </div>
        {more.before && (
          <button type="button" className="slides-speaker-strip-page" data-side="before" aria-label="Earlier slides" tabIndex={-1} onClick={() => page(-1)}>
            <AppIcon name="chevronLeft" size={16} />
          </button>
        )}
        {more.after && (
          <button type="button" className="slides-speaker-strip-page" data-side="after" aria-label="Later slides" tabIndex={-1} onClick={() => page(1)}>
            <AppIcon name="chevronRight" size={16} />
          </button>
        )}
      </div>
    </nav>
  );
}
