import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createCalmOrder, type CalmOrder } from "../calmOrder";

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
  const [tick, setTick] = useState(0);
  const calmRef = useRef<CalmOrder | null>(null);
  const lastMoveRef = useRef(-Infinity);
  const releasePointerRef = useRef<(() => void) | null>(null);

  if (!calmRef.current) {
    calmRef.current = createCalmOrder({
      clock: {
        now: () => Date.now(),
        setTimer: (callback, ms) => window.setTimeout(callback, ms),
        clearTimer: timer => window.clearTimeout(timer as number),
      },
      onSettle: () => setTick(value => value + 1),
    });
  }

  const lastResetKeyRef = useRef(resetKey);
  if (lastResetKeyRef.current !== resetKey) {
    lastResetKeyRef.current = resetKey;
    releasePointerRef.current?.();
    calmRef.current.settle();
  }

  useEffect(() => () => {
    releasePointerRef.current?.();
    calmRef.current?.dispose();
  }, []);

  const handlers = useMemo<CalmInteractionHandlers>(() => {
    const endPress = () => {
      if (!releasePointerRef.current) return;
      releasePointerRef.current();
      calmRef.current?.up();
    };
    return {
      onPointerEnter: () => {
        lastMoveRef.current = Date.now();
        calmRef.current?.touched();
      },
      onPointerMove: () => {
        const now = Date.now();
        if (now - lastMoveRef.current < pointerMoveThrottleMs) return;
        lastMoveRef.current = now;
        calmRef.current?.touched();
      },
      onPointerDown: () => {
        calmRef.current?.down();
        if (!releasePointerRef.current && typeof window !== "undefined") {
          const cleanup = () => {
            window.removeEventListener("pointerup", endPress);
            window.removeEventListener("pointercancel", endPress);
            releasePointerRef.current = null;
          };
          releasePointerRef.current = cleanup;
          window.addEventListener("pointerup", endPress, { once: true });
          window.addEventListener("pointercancel", endPress, { once: true });
        }
      },
      onScrollCapture: () => {
        calmRef.current?.scrolled();
      },
    };
  }, []);

  const shown = useCallback((shownIds: readonly string[], latestIds: readonly string[]) => {
    calmRef.current?.shown(shownIds, latestIds);
  }, []);

  const settle = useCallback(() => {
    releasePointerRef.current?.();
    calmRef.current?.settle();
  }, []);

  return {
    get held() { return calmRef.current?.held ?? null; },
    tick,
    shown,
    settle,
    handlers,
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
