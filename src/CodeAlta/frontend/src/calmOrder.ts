/**
 * Single source of truth for calm recency ordering across Mobile, Desktop Explorer Card View,
 * Desktop Explorer Tree View, and Desktop Explorer Recent Project Rail (issues #234, #660).
 *
 * Framework-free so both the vanilla-DOM Mobile bundle and React Desktop Explorer share it directly.
 */

/** The clock and the timers of the calm order: the window's, or a test's. */
export type CalmClock = Readonly<{
  now(): number;
  setTimer(callback: () => void, ms: number): unknown;
  clearTimer(timer: unknown): void;
}>;

/** How long the list waits: after the last change of its order, after the last pointer/touch/scroll, and at most since the first change. */
export type CalmTiming = Readonly<{ quietMs: number; maxWaitMs: number }>;

/** The list moves its rows 5 s after its order last changed, 5 s after the last interaction, and at most 15 s after it first changed. */
export const calmTiming: CalmTiming = { quietMs: 5000, maxWaitMs: 15_000 };

/**
 * Orders items as the list shows them, the latest active first, while keeping an order already shown:
 * items in `held` stay in their previous relative order, and any item not in `held` yet is inserted
 * right after the item it follows in `latestFirst` so nothing already shown jumps for it.
 */
export function keepOrder<T>(latestFirst: readonly T[], held: ReadonlyMap<T, number> | null): T[] {
  if (!held) return [...latestFirst];
  const kept = latestFirst.filter(item => held.has(item)).sort((a, b) => held.get(a)! - held.get(b)!);
  let previous: T | null = null;
  for (const item of latestFirst) {
    if (!held.has(item)) kept.splice(previous === null ? 0 : kept.indexOf(previous) + 1, 0, item);
    previous = item;
  }
  return kept;
}

/** Hold objects by stable id across snapshots, always taking their data from the new list. */
export function keepOrderById<T>(latest: T[], held: ReadonlyMap<string, number> | null, id: (item: T) => string): T[] {
  if (!held || latest.length < 2) return latest;
  const byId = new Map(latest.map(item => [id(item), item]));
  return keepOrder(latest.map(id), held).map(key => byId.get(key)!);
}

/**
 * Controls when a recency-sorted list applies a new order. While the user looks at or interacts with the list,
 * rows update their timestamps and live status in place; a changed order waits until the list has been quiet for
 * `quietMs` after the last order change and after the last pointer/touch/scroll interaction, never while pressed
 * (`down`), and at most `maxWaitMs` after the order first changed (still respecting `quietMs` after interaction),
 * so sessions taking turns cannot postpone reordering forever. `settle` applies the latest order immediately
 * (when switching views/filters/sort modes or explicitly refreshing).
 *
 * The order shown is held as the rank of each item (`held`); null means the list follows the latest order as it is.
 */
export function createCalmOrder(options: Readonly<{ clock: CalmClock; timing?: CalmTiming; onSettle: () => void }>) {
  const { clock, onSettle } = options;
  const timing = options.timing ?? calmTiming;
  let held: Map<string, number> | null = null;
  // Since when the order shown is not the latest one, and when it last changed; null while it is the latest.
  let staleSince: number | null = null, changedAt = 0;
  let touchedAt = -Infinity, down = false;
  let latestKey = "";
  let timer: unknown = null;

  const due = () => Math.max(Math.min(changedAt + timing.quietMs, staleSince! + timing.maxWaitMs), touchedAt + timing.quietMs);
  const stop = () => { if (timer !== null) clock.clearTimer(timer); timer = null; };
  const schedule = () => {
    stop();
    if (staleSince === null || down) return;
    timer = clock.setTimer(fire, Math.max(0, due() - clock.now()));
  };
  function fire() {
    timer = null;
    if (staleSince === null || down) return;
    if (clock.now() < due()) { schedule(); return; }
    release();
    onSettle();
  }
  const release = () => { stop(); held = null; staleSince = null; };
  const noteInteraction = () => { touchedAt = clock.now(); if (!down) schedule(); };

  return {
    /** The ranks of the items as last shown, which the next drawing keeps; null to draw the latest order. */
    get held(): ReadonlyMap<string, number> | null { return held; },
    /** Whether a new order waits. */
    get waiting() { return staleSince !== null; },
    /** The list was drawn in this order, top to bottom, while the latest order is `latest`. */
    shown(ids: readonly string[], latest: readonly string[]) {
      held = new Map(ids.map((id, index) => [id, index]));
      const key = latest.join("\n"), changed = key !== latestKey;
      latestKey = key;
      if (ids.length === latest.length && ids.every((id, index) => id === latest[index])) { stop(); staleSince = null; return; }
      // A drawing for a live update that leaves the latest order as it was does not push the reorder back.
      if (!changed && staleSince !== null) return;
      const now = clock.now();
      if (staleSince === null) staleSince = now;
      changedAt = now;
      schedule();
    },
    /** A pointer/finger went down on the list: nothing moves until it is lifted and the list is quiet again. */
    down() { down = true; touchedAt = clock.now(); stop(); },
    /** The pointer/finger was lifted. */
    up() { down = false; touchedAt = clock.now(); schedule(); },
    /** The user interacted with the list (pointer entered/moved over it): wait `quietMs` before reordering. */
    touched: noteInteraction,
    /** The list scrolled: wait `quietMs` before reordering. */
    scrolled: noteInteraction,
    /** Takes the latest order now (the user came back to the list, changed filter/sort, or refreshed it): the caller draws it. */
    settle() { release(); down = false; },
    /** Stops the timer. */
    dispose: stop,
  };
}

/** The calm order of a list. */
export type CalmOrder = ReturnType<typeof createCalmOrder>;
