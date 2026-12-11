/** A size the page of an artifact is shown at: the width of the tab, or the width of a kind of screen. */
export type ArtifactViewport = Readonly<{ id: "fit" | "desktop" | "tablet" | "phone"; label: "Width of the tab" | "Desktop (1280)" | "Tablet (768)" | "Phone (390)"; width: number | null }>;

/** The sizes the bar of the tab offers. */
export const artifactViewports: readonly ArtifactViewport[] = [
  { id: "fit", label: "Width of the tab", width: null },
  { id: "desktop", label: "Desktop (1280)", width: 1280 },
  { id: "tablet", label: "Tablet (768)", width: 768 },
  { id: "phone", label: "Phone (390)", width: 390 },
];

/** The zooms the bar of the tab steps through. */
export const artifactZooms: readonly number[] = [0.5, 0.67, 0.75, 0.9, 1, 1.1, 1.25, 1.5, 2];

/** The zoom after a step in or out: the next one of the list, and the same at its ends. */
export function nextArtifactZoom(zoom: number, direction: 1 | -1): number {
  const next = direction > 0 ? artifactZooms.find(value => value > zoom + 0.001) : [...artifactZooms].reverse().find(value => value < zoom - 0.001);
  return next ?? zoom;
}

/**
 * Where the frame of a page goes for a width and a zoom. The page is laid out at its width and drawn smaller or larger:
 * the frame has the size of the page, and the box around it the size that is seen.
 */
export function artifactFrameBox(width: number | null, zoom: number): Readonly<{ box: { width: string }; frame: { width: string; height: string; transform?: string } }> {
  const share = `${Math.round(1000000 / zoom) / 10000}%`;
  return {
    box: { width: width === null ? "100%" : `${Math.round(width * zoom)}px` },
    frame: { width: width === null ? share : `${width}px`, height: share, ...zoom === 1 ? {} : { transform: `scale(${zoom})` } },
  };
}

/** A rectangular CSS-pixel region suitable for cropping a catalog card banner. */
export type BannerRect = Readonly<{ x: number; y: number; width: number; height: number }>;

/**
 * Computes the letterbox-free slide rectangle rendered inside a focused Slides iframe (`SlidesCompiler` fit formula)
 * so catalog thumbnails capture the 16:9 slide itself without its dark surround bars.
 */
export function computeFocusedSlideBannerRect(
  frameRect: Readonly<{ left: number; top: number; width: number; height: number }>,
  slideWidth: number,
  slideHeight: number,
): BannerRect | null {
  const vw = frameRect.width, vh = frameRect.height;
  const w = slideWidth > 0 ? slideWidth : 1920;
  const h = slideHeight > 0 ? slideHeight : 1080;
  if (vw < 64 || vh < 64) return null;
  const exact = Math.abs(vw - w) < 2 && Math.abs(vh - h) < 2;
  const pad = vw < 800 ? 12 : 24;
  const scale = exact ? 1 : Math.max(0.05, Math.min(Math.max(40, vw - pad) / w, Math.max(40, vh - pad) / h));
  const sw = w * scale;
  const sh = h * scale;
  if (sw < 64 || sh < 64) return null;
  return {
    x: frameRect.left + (vw - sw) / 2,
    y: frameRect.top + (vh - sh) / 2,
    width: sw,
    height: sh,
  };
}

/**
 * Clips a candidate capture rectangle against an optional container clip and the window viewport, and optionally
 * caps tall aspect ratios from the top so card thumbnails stay readable.
 */
export function clipBannerCaptureRect(
  target: Readonly<{ left: number; top: number; right: number; bottom: number }>,
  clip: Readonly<{ left: number; top: number; right: number; bottom: number }> | null,
  viewport: Readonly<{ width: number; height: number }>,
  clampTallRatio = true,
): BannerRect | null {
  const left = Math.max(0, target.left, clip ? clip.left : 0);
  const top = Math.max(0, target.top, clip ? clip.top : 0);
  const right = Math.min(viewport.width, target.right, clip ? clip.right : viewport.width);
  const bottom = Math.min(viewport.height, target.bottom, clip ? clip.bottom : viewport.height);
  const width = right - left;
  const rawHeight = bottom - top;
  if (width < 64 || rawHeight < 64) return null;
  const height = clampTallRatio ? Math.min(rawHeight, Math.max(240, Math.round(width * 0.75))) : rawHeight;
  return { x: left, y: top, width, height };
}
