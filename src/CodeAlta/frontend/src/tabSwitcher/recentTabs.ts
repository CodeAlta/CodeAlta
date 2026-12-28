/** Records the tab just shown, retaining history only for tabs still open. */
export function rememberRecent(recent: readonly string[], id: string, open: readonly string[]): readonly string[] {
  const remaining = new Set(open);
  return [id, ...recent.filter(value => value !== id && remaining.has(value))];
}

/**
 * The tabs by how recently they were shown: `current` first, then the others as `recent` remembers them, then the
 * ones it never saw in the order they have in `all`. A remembered tab that is no longer in `all` is dropped.
 */
export function recentOrder(recent: readonly string[], all: readonly string[], current: string): string[] {
  const open = new Set(all);
  const seen = new Set<string>();
  const order: string[] = [];
  for (const id of [current, ...recent, ...all]) if (open.has(id) && !seen.has(id)) { seen.add(id); order.push(id); }
  return order;
}

/** The tabs of the switcher, the one shown first, and the one the keyboard is on. */
export type TabSwitcherState<T> = Readonly<{ order: readonly T[]; index: number }>;

/**
 * Starts the switcher on the tab shown before the current one, or, going back, on the one shown longest ago.
 * Null when there is no other tab to go to.
 */
export function openTabSwitcher<T>(order: readonly T[], delta: 1 | -1): TabSwitcherState<T> | null {
  return order.length < 2 ? null : { order, index: delta > 0 ? 1 : order.length - 1 };
}

/** The switcher moved by `delta` places, around its tabs. */
export function stepTabSwitcher<T>(state: TabSwitcherState<T>, delta: 1 | -1): TabSwitcherState<T> {
  return { ...state, index: (state.index + delta + state.order.length) % state.order.length };
}

/** The switcher without a tab that closed. The highlight stays on its tab, or takes the next one. Null once empty. */
export function removeFromTabSwitcher<T extends Readonly<{ id: string }>>(state: TabSwitcherState<T>, id: string): TabSwitcherState<T> | null {
  const at = state.order.findIndex(item => item.id === id);
  if (at < 0) return state;
  const order = state.order.filter((_item, index) => index !== at);
  return order.length ? { order, index: Math.min(at < state.index ? state.index - 1 : state.index, order.length - 1) } : null;
}

/** Updates an open switcher's rows from the owner's current tabs while keeping their order and highlight. Null once empty. */
export function refreshTabSwitcher<T extends Readonly<{ id: string }>>(state: TabSwitcherState<T>, current: readonly T[]): TabSwitcherState<T> | null {
  const byId = new Map(current.map(item => [item.id, item]));
  const highlighted = state.order[state.index]?.id;
  const order: T[] = [];
  let index = state.index;
  for (let at = 0; at < state.order.length; at++) {
    const item = byId.get(state.order[at].id);
    if (item) order.push(item);
    else if (at < state.index) index--;
  }
  if (!order.length) return null;
  const kept = highlighted !== undefined ? order.findIndex(item => item.id === highlighted) : -1;
  return { order, index: kept >= 0 ? kept : Math.min(index, order.length - 1) };
}
