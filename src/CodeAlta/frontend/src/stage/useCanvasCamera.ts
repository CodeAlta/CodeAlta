import { useCallback, useRef, useState } from "react";
import type { WorldBounds } from "./boardModel";

/** World-to-screen spatial camera state: world `(wx, wy)` maps to screen `((wx - x) * zoom, (wy - y) * zoom)`. */
export type CameraState = Readonly<{
  /** World X coordinate pinned to the left edge of the viewport. */
  x: number;
  /** World Y coordinate pinned to the top edge of the viewport. */
  y: number;
  /** Scale factor clamped to `[MIN_ZOOM, MAX_ZOOM]`. */
  zoom: number;
}>;

export const MIN_CAMERA_ZOOM = 0.1;
export const MAX_CAMERA_ZOOM = 8.0;

export function clampCameraZoom(zoom: number): number {
  if (!Number.isFinite(zoom)) return 1;
  return Math.max(MIN_CAMERA_ZOOM, Math.min(MAX_CAMERA_ZOOM, zoom));
}

/** Converts a viewport-relative screen point `(sx, sy)` into world coordinates. */
export function screenToWorld(camera: CameraState, sx: number, sy: number): Readonly<{ x: number; y: number }> {
  return { x: camera.x + sx / camera.zoom, y: camera.y + sy / camera.zoom };
}

/** Converts a world coordinate `(wx, wy)` into viewport-relative screen coordinates. */
export function worldToScreen(camera: CameraState, wx: number, wy: number): Readonly<{ x: number; y: number }> {
  return { x: (wx - camera.x) * camera.zoom, y: (wy - camera.y) * camera.zoom };
}

/**
 * Pure cursor-anchored zoom: adjusts `camera.zoom` to `nextZoom` while keeping the world point under
 * viewport-relative `(anchorX, anchorY)` pinned at the exact same screen pixel.
 */
export function zoomCameraAt(camera: CameraState, nextZoom: number, anchorX: number, anchorY: number): CameraState {
  const clamped = clampCameraZoom(nextZoom);
  if (Math.abs(clamped - camera.zoom) < 1e-6) return camera;
  const worldX = camera.x + anchorX / camera.zoom;
  const worldY = camera.y + anchorY / camera.zoom;
  return {
    x: worldX - anchorX / clamped,
    y: worldY - anchorY / clamped,
    zoom: clamped,
  };
}

/** Pure pan by screen-pixel deltas `(dx, dy)` (positive `dx` moves content right, decreasing `camera.x`). */
export function panCameraBy(camera: CameraState, screenDx: number, screenDy: number): CameraState {
  return {
    x: camera.x - screenDx / camera.zoom,
    y: camera.y - screenDy / camera.zoom,
    zoom: camera.zoom,
  };
}

/** Computes a camera framing `bounds` centered inside `(viewportWidth, viewportHeight)` with breathing room. */
export function fitCameraToBounds(bounds: WorldBounds, viewportWidth: number, viewportHeight: number, padding = 64, maxZoom = 1.0): CameraState {
  const availW = Math.max(80, viewportWidth - padding * 2);
  const availH = Math.max(80, viewportHeight - padding * 2);
  const fitZoom = clampCameraZoom(Math.min(maxZoom, availW / bounds.width, availH / bounds.height));
  const cx = bounds.minX + bounds.width / 2;
  const cy = bounds.minY + bounds.height / 2;
  return {
    x: cx - viewportWidth / (2 * fitZoom),
    y: cy - viewportHeight / (2 * fitZoom),
    zoom: fitZoom,
  };
}

/**
 * Shared spatial camera hook with per-page camera memory (`Map<pageId, CameraState>`).
 * Switching pages saves the departing page's camera and restores the destination page's last camera.
 */
export function useCanvasCamera(initial: CameraState = { x: -48, y: -48, zoom: 0.72 }) {
  const [camera, setCamera] = useState<CameraState>(initial);
  const cameraRef = useRef<CameraState>(camera);
  cameraRef.current = camera;
  const memoryRef = useRef(new Map<string, CameraState>());

  const update = useCallback((next: CameraState | ((prev: CameraState) => CameraState)) => {
    setCamera(prev => {
      const resolved = typeof next === "function" ? next(prev) : next;
      cameraRef.current = resolved;
      return resolved;
    });
  }, []);

  const panBy = useCallback((dx: number, dy: number) => {
    update(prev => panCameraBy(prev, dx, dy));
  }, [update]);

  const zoomAt = useCallback((nextZoom: number, anchorX: number, anchorY: number) => {
    update(prev => zoomCameraAt(prev, nextZoom, anchorX, anchorY));
  }, [update]);

  const zoomByFactor = useCallback((factor: number, anchorX: number, anchorY: number) => {
    update(prev => zoomCameraAt(prev, prev.zoom * factor, anchorX, anchorY));
  }, [update]);

  const fitBounds = useCallback((bounds: WorldBounds, viewportWidth: number, viewportHeight: number, padding = 64, maxZoom = 1.0) => {
    update(fitCameraToBounds(bounds, viewportWidth, viewportHeight, padding, maxZoom));
  }, [update]);

  const resetZoom = useCallback((viewportWidth: number, viewportHeight: number) => {
    update(prev => zoomCameraAt(prev, 1.0, viewportWidth / 2, viewportHeight / 2));
  }, [update]);

  const rememberPage = useCallback((pageId: string) => {
    memoryRef.current.set(pageId, cameraRef.current);
  }, []);

  const restorePage = useCallback((pageId: string): boolean => {
    const saved = memoryRef.current.get(pageId);
    if (!saved) return false;
    update(saved);
    return true;
  }, [update]);

  return {
    camera,
    cameraRef,
    setCamera: update,
    panBy,
    zoomAt,
    zoomByFactor,
    fitBounds,
    resetZoom,
    rememberPage,
    restorePage,
  };
}
