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
