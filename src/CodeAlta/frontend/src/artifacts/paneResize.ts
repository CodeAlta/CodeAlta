import type { PointerEvent as ReactPointerEvent } from "react";

/**
 * The edge a pane is dragged by, which says which way a drag makes it larger: `"right"` for a rail on the left,
 * `"left"` for a pane on the right, `"top"` for a drawer at the bottom (its size is then its height, and the drag is vertical).
 */
export type PaneResizeEdge = "left" | "right" | "top";

/**
 * Pure size calculation for a clamped pane resize drag: the width of a side pane, or the height of a bottom drawer.
 * The start and current positions are along the axis of the drag (x for a side pane, y for a drawer).
 */
export function computeResizedPaneWidth(
  startWidth: number,
  startClient: number,
  currentClient: number,
  edge: PaneResizeEdge,
  minWidth: number,
  maxWidth: number,
): number {
  const delta = currentClient - startClient;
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
 * Starts a pointer-captured pane resize drag (horizontal, or vertical for the `"top"` edge) that cannot be hijacked by nested iframes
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
  const along = (pointer: Readonly<{ clientX: number; clientY: number }>) => edge === "top" ? pointer.clientY : pointer.clientX;
  const startX = along(event);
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
    onWidth(computeResizedPaneWidth(startWidth, startX, along(moveEvent), edge, minWidth, maxWidth));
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
