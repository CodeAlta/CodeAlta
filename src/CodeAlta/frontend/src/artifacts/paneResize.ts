import type { PointerEvent as ReactPointerEvent } from "react";

/** Direction a drag increases a side pane's width: `"right"` for left-edge rails, `"left"` for right-edge panes. */
export type PaneResizeEdge = "left" | "right";

/** Pure width calculation for a clamped horizontal pane resize drag. */
export function computeResizedPaneWidth(
  startWidth: number,
  startClientX: number,
  currentClientX: number,
  edge: PaneResizeEdge,
  minWidth: number,
  maxWidth: number,
): number {
  const delta = currentClientX - startClientX;
  const raw = edge === "right" ? startWidth + delta : startWidth - delta;
  return Math.max(minWidth, Math.min(maxWidth, Math.round(raw)));
}

export type BeginPaneResizeOptions = Readonly<{
  event: ReactPointerEvent<HTMLElement>;
  startWidth: number;
  edge: PaneResizeEdge;
  minWidth: number;
  maxWidth: number;
  onWidth: (nextWidth: number) => void;
  onEnd: () => void;
}>;

/**
 * Starts a pointer-captured horizontal pane resize drag that cannot be hijacked by nested iframes
 * and always cleans up on pointerup, pointercancel, lostpointercapture, window blur, or unmount.
 * Returns a cleanup callback suitable for storing in a ref for unmount disposal.
 */
export function beginPaneResize({
  event,
  startWidth,
  edge,
  minWidth,
  maxWidth,
  onWidth,
  onEnd,
}: BeginPaneResizeOptions): () => void {
  if (event.button !== 0) return () => undefined;
  event.preventDefault();
  event.stopPropagation();
  const target = event.currentTarget;
  const pointerId = event.pointerId;
  const startX = event.clientX;
  try { target.setPointerCapture(pointerId); } catch { /* synthetic/non-capturable pointer */ }

  let finished = false;
  const finish = () => {
    if (finished) return;
    finished = true;
    try {
      if (target.hasPointerCapture(pointerId)) target.releasePointerCapture(pointerId);
    } catch { /* already released */ }
    window.removeEventListener("pointermove", onMove);
    window.removeEventListener("pointerup", onEndEvent);
    window.removeEventListener("pointercancel", onEndEvent);
    window.removeEventListener("blur", finish);
    target.removeEventListener("lostpointercapture", onLostCapture);
    onEnd();
  };
  const onMove = (moveEvent: PointerEvent) => {
    if (moveEvent.pointerId !== pointerId) return;
    onWidth(computeResizedPaneWidth(startWidth, startX, moveEvent.clientX, edge, minWidth, maxWidth));
  };
  const onEndEvent = (endEvent: PointerEvent) => {
    if (endEvent.pointerId !== pointerId) return;
    finish();
  };
  const onLostCapture = (lostEvent: PointerEvent) => {
    if (lostEvent.pointerId !== pointerId) return;
    finish();
  };

  window.addEventListener("pointermove", onMove);
  window.addEventListener("pointerup", onEndEvent);
  window.addEventListener("pointercancel", onEndEvent);
  window.addEventListener("blur", finish);
  target.addEventListener("lostpointercapture", onLostCapture);
  return finish;
}
