import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from "react";
import { Button, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { SlideThumb } from "../../stage/SlideThumb";
import { useShellLanguage } from "../../shellLanguage";
import { matchSlides, moveInSlideGrid, slideOverviewMoveOf } from "./slideOverviewModel";

/** A slide as the board shows it: what the audience sees of it, never its notes. */
export type SlideOverviewSlide = Readonly<{
  id: string;
  title: string;
  preview: Readonly<{ src: string; width: number; height: number; mode: string }> | null;
}>;

export type SlideOverviewProps = Readonly<{
  slides: readonly SlideOverviewSlide[];
  /** The slide that shows. */
  activeIndex: number;
  /** Goes to a slide, by its place in the deck. */
  onPick: (index: number) => void;
  onClose: () => void;
}>;

// The room kept around the selected slide when the grid scrolls to it.
const revealRoom = 18;

/**
 * The board of all slides of a show: their pictures in a grid, with their numbers and titles, and a box that finds a
 * slide by its number or its title. The arrows walk the grid, Enter goes to the selected slide and Escape closes the
 * board, wherever the focus is in the window while it is open.
 */
export function SlideOverview({ slides, activeIndex, onPick, onClose }: SlideOverviewProps) {
  const { t } = useShellLanguage();
  const gridId = useId();
  const gridRef = useRef<HTMLDivElement>(null);
  const findRef = useRef<HTMLInputElement>(null);
  const titles = useMemo(() => slides.map(slide => slide.title), [slides]);
  const [query, setQuery] = useState("");
  const [selected, setSelected] = useState(() => matchSlides(titles, "", activeIndex).selected);
  const shown = useMemo(() => matchSlides(titles, query, activeIndex).shown, [titles, query, activeIndex]);
  // What is typed changes the slides kept and the selected one, which Enter goes to.
  const find = (value: string) => {
    setQuery(value);
    setSelected(matchSlides(titles, value, activeIndex).selected);
  };

  const cellOf = (index: number) => gridRef.current?.querySelector<HTMLElement>(`[data-index="${index}"]`) ?? null;
  // The board opens on the slide that shows, in the middle of the grid; after that the grid moves only as far as the selected slide needs.
  const opened = useRef(false);
  useLayoutEffect(() => {
    const grid = gridRef.current;
    const cell = selected >= 0 ? cellOf(selected) : null;
    if (!grid || !cell) return;
    const reveal = () => {
      const top = cell.offsetTop, bottom = top + cell.offsetHeight;
      if (!opened.current) grid.scrollTop = top - (grid.clientHeight - cell.offsetHeight) / 2;
      else if (top - revealRoom < grid.scrollTop) grid.scrollTop = top - revealRoom;
      else if (bottom + revealRoom > grid.scrollTop + grid.clientHeight) grid.scrollTop = bottom + revealRoom - grid.clientHeight;
      opened.current = true;
    };
    reveal();
    const observer = new ResizeObserver(reveal);
    observer.observe(grid);
    return () => observer.disconnect();
  }, [selected, shown]);

  useLayoutEffect(() => { findRef.current?.focus({ preventScroll: true }); }, []);

  const live = useRef({ shown, selected, query, onPick, onClose });
  live.current = { shown, selected, query, onPick, onClose };
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      const now = live.current;
      const target = event.target instanceof HTMLElement ? event.target : null;
      // What the board takes goes no further: not to the keys of the show, which it covers, nor to the tab behind it.
      const handled = () => { event.preventDefault(); event.stopPropagation(); };
      if (event.defaultPrevented || event.isComposing || event.keyCode === 229 || event.ctrlKey || event.metaKey || event.altKey) return;
      if (event.key === "Tab") {
        handled();
        const field = findRef.current;
        const close = field?.closest(".slides-overview-bar")?.querySelector("button");
        (target === field ? close : field)?.focus({ preventScroll: true });
        return;
      }
      if (event.shiftKey && event.key.length > 1) return;
      if (event.repeat && (event.key === "Escape" || event.key === "Enter")) { handled(); return; }
      if (event.key === "Escape") {
        handled();
        now.onClose();
        return;
      }
      if (event.key === "Enter") {
        // Enter on a button of the window presses that button.
        if (target?.closest("button, a")) return;
        handled();
        if (now.selected >= 0) now.onPick(now.selected);
        return;
      }
      const move = slideOverviewMoveOf(event.key, now.query.length > 0);
      if (!move) {
        // A letter or a digit typed beside the box goes into it.
        if (target !== findRef.current && event.key.length === 1 && event.key !== " ") findRef.current?.focus({ preventScroll: true });
        return;
      }
      handled();
      const cells = Array.from(gridRef.current?.children ?? []) as HTMLElement[];
      const first = cells[0];
      if (!first || !gridRef.current) return;
      const next = cells.findIndex(cell => cell.offsetTop !== first.offsetTop);
      const columns = next < 0 ? cells.length : next;
      const row = next < 0 ? gridRef.current.clientHeight : (cells[next]?.offsetTop ?? 0) - first.offsetTop;
      const page = columns * Math.max(1, Math.floor(gridRef.current.clientHeight / Math.max(1, row)));
      const to = moveInSlideGrid(now.shown.indexOf(now.selected), now.shown.length, columns, move, page);
      if (to >= 0) setSelected(now.shown[to]!);
    };
    window.addEventListener("keydown", onKey, true);
    return () => window.removeEventListener("keydown", onKey, true);
  }, []);

  const count = query.trim() ? t("{shown} of {total}", { shown: shown.length, total: slides.length })
    : slides.length === 1 ? t("1 slide") : t("{count} slides", { count: slides.length });
  return (
    <div className="slides-overview" role="dialog" aria-modal="true" aria-label={t("All slides")}>
      <header className="slides-overview-bar">
        <label className="slides-overview-field">
          <AppIcon name="search" size={14} />
          <input
            ref={findRef}
            className="slides-overview-find"
            type="text"
            value={query}
            placeholder={t("Slide number or title")}
            aria-label={t("Find a slide")}
            role="combobox"
            aria-expanded="true"
            aria-controls={gridId}
            aria-activedescendant={selected >= 0 ? `${gridId}-${selected}` : undefined}
            autoComplete="off"
            spellCheck={false}
            onChange={event => find(event.target.value)}
          />
        </label>
        <span className="slides-overview-count" aria-live="polite">{count}</span>
        <Tooltip content={t("Close (Esc)")} placement="bottom" hoverOpenDelay={350}>
          <Button className="slides-present-hud-button" size="small" variant="minimal" icon={<AppIcon name="close" size={15} />} aria-label={t("Close")} onClick={onClose} />
        </Tooltip>
      </header>
      <div ref={gridRef} id={gridId} className="slides-overview-grid" role="listbox" aria-label={t("Slides")}>
        {shown.map(index => {
          const slide = slides[index]!;
          const preview = slide.preview;
          return (
            <div
              key={slide.id}
              id={`${gridId}-${index}`}
              className="slides-overview-cell"
              role="option"
              aria-selected={index === selected}
              aria-current={index === activeIndex || undefined}
              aria-label={slide.title ? t("Slide {number}: {title}", { number: index + 1, title: slide.title }) : t("Slide {number}", { number: index + 1 })}
              data-index={index}
              data-current={index === activeIndex || undefined}
              data-selected={index === selected || undefined}
              onClick={() => onPick(index)}
            >
              {preview
                ? <SlideThumb slide={{ title: slide.title, ...preview }} src={preview.src} className="slides-overview-thumb" />
                : <div className="slides-overview-thumb slides-overview-thumb-empty" aria-hidden="true">{slide.title}</div>}
              <div className="slides-overview-caption" aria-hidden="true">
                <span className="slides-overview-num">{index + 1}</span>
                <span className="slides-overview-title">{slide.title}</span>
              </div>
            </div>
          );
        })}
      </div>
      {shown.length === 0 && <p className="slides-overview-none">{t("No slide matches")}</p>}
    </div>
  );
}
