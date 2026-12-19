/** The slides the board of a show keeps for what is typed, and the one a press of Enter goes to; -1 when none. */
export type SlideOverviewMatch = Readonly<{ shown: readonly number[]; selected: number }>;

/**
 * What the board of all slides shows for `query`: the slides whose number starts with it or whose title holds it, in
 * the order of the deck. The slide that has exactly that number is selected, so that a number and Enter go to it;
 * else the first one kept. Nothing typed keeps every slide and selects `current`, the slide that shows.
 */
export function matchSlides(titles: readonly string[], query: string, current: number): SlideOverviewMatch {
  const text = query.trim().toLowerCase();
  if (!text) {
    return { shown: titles.map((_, index) => index), selected: titles.length ? Math.max(0, Math.min(titles.length - 1, current)) : -1 };
  }
  const shown: number[] = [];
  let exact = -1;
  titles.forEach((title, index) => {
    const number = String(index + 1);
    if (number.startsWith(text) || title.toLowerCase().includes(text)) shown.push(index);
    if (number === text) exact = index;
  });
  return { shown, selected: exact >= 0 ? exact : shown[0] ?? -1 };
}

/** Where a key of the board goes. */
export type SlideOverviewMove = "left" | "right" | "up" | "down" | "pageUp" | "pageDown" | "first" | "last";

/**
 * The place among `count` shown slides that a key goes to from `at`, in a grid of `columns` where `page` slides fill
 * the view. Left and right walk the slides in order, across the rows. Up on the first row stays; down past the last
 * slide goes to it from a row above, and stays on the last row.
 */
export function moveInSlideGrid(at: number, count: number, columns: number, move: SlideOverviewMove, page: number): number {
  if (count <= 0) return -1;
  const last = count - 1;
  const from = Math.max(0, Math.min(last, at));
  const wide = Math.max(1, columns);
  switch (move) {
    case "left": return Math.max(0, from - 1);
    case "right": return Math.min(last, from + 1);
    case "up": return from - wide < 0 ? from : from - wide;
    case "down": return from + wide <= last ? from + wide : Math.floor(from / wide) < Math.floor(last / wide) ? last : from;
    case "pageUp": return Math.max(0, from - Math.max(wide, page));
    case "pageDown": return Math.min(last, from + Math.max(wide, page));
    case "first": return 0;
    case "last": return last;
  }
}

/** The key of the board that moves the selection, or null: Home and End are the box's own once something is typed. */
export function slideOverviewMoveOf(key: string, typed: boolean): SlideOverviewMove | null {
  switch (key) {
    case "ArrowLeft": return "left";
    case "ArrowRight": return "right";
    case "ArrowUp": return "up";
    case "ArrowDown": return "down";
    case "PageUp": return "pageUp";
    case "PageDown": return "pageDown";
    case "Home": return typed ? null : "first";
    case "End": return typed ? null : "last";
    default: return null;
  }
}
