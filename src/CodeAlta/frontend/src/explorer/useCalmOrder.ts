import { useLayoutEffect, useMemo, useState } from "react";
import { createCalmOrder } from "../calmOrder";

/** DOM interaction handlers that keep a calm-ordered Explorer list steady under pointer activity and scrolling. */
export type CalmInteractionHandlers = Readonly<{
  onPointerEnter: () => void;
  onPointerMove: () => void;
  onPointerDown: () => void;
  onScrollCapture: () => void;
}>;

// Throttle high-frequency pointermove events so gliding across the sidebar delays reordering without timer churn.
const pointerMoveThrottleMs = 250;

/**
 * Shared React hook wrapping `createCalmOrder` for Desktop Explorer lists (Card view, Tree view sessions,
 * and Recent project rail).
 *
 * Unlike `onPointerEnter -> down()`, pointer movement/entry resets the quiet window via `touched()` rather
 * than locking `down = true` indefinitely: a user who clicks a session and leaves the mouse parked over the
 * sidebar while typing in the auto-focused composer still sees their session settle calmly after `quietMs`,
 * while actively moving, pressing, or scrolling inside the sidebar never causes rows to jump under the pointer.
 */
export function useCalmOrder(resetKey: string) {
  const [revision, setRevision] = useState(0);
  // A new scope reads the latest order immediately. Dispose the old timer/listeners only on commit:
  // rendering a filter that React later abandons must not release the visible list.
  const binding = useMemo(() => {
    const calm = createCalmOrder({
      clock: {
        now: () => Date.now(),
        setTimer: (callback, ms) => window.setTimeout(callback, ms),
        clearTimer: timer => window.clearTimeout(timer as number),
      },
      onSettle: () => setRevision(value => value + 1),
    });
    let lastMove = -Infinity;
    let pressed = false;
    const endPress = () => {
      if (!pressed) return;
      pressed = false;
      window.removeEventListener("pointerup", endPress, true);
      window.removeEventListener("pointercancel", endPress, true);
      window.removeEventListener("blur", endPress);
      calm.up();
    };
    const handlers: CalmInteractionHandlers = {
      onPointerEnter: () => {
        lastMove = Date.now();
        calm.touched();
      },
      onPointerMove: () => {
        const now = Date.now();
        if (now - lastMove < pointerMoveThrottleMs) return;
        lastMove = now;
        calm.touched();
      },
      onPointerDown: () => {
        if (pressed) return;
        pressed = true;
        calm.down();
        // An outside release may never reach the window, or a child may stop propagation.
        window.addEventListener("pointerup", endPress, true);
        window.addEventListener("pointercancel", endPress, true);
        window.addEventListener("blur", endPress);
      },
      onScrollCapture: calm.scrolled,
    };
    return { calm, handlers, dispose: () => { endPress(); calm.dispose(); } };
  }, [resetKey]);
  useLayoutEffect(() => binding.dispose, [binding]);

  return {
    get held() { return binding.calm.held; },
    // Consumers memoize by tick even when a changed filter doesn't change their source rows.
    tick: `${revision}:${resetKey}`,
    shown: binding.calm.shown,
    handlers: binding.handlers,
  };
}

/** Composes multiple calm-order handler sets onto a single Explorer container (e.g. projects + sessions in Tree view). */
export function mergeCalmHandlers(...list: readonly CalmInteractionHandlers[]): CalmInteractionHandlers {
  return {
    onPointerEnter: () => { for (const item of list) item.onPointerEnter(); },
    onPointerMove: () => { for (const item of list) item.onPointerMove(); },
    onPointerDown: () => { for (const item of list) item.onPointerDown(); },
    onScrollCapture: () => { for (const item of list) item.onScrollCapture(); },
  };
}
