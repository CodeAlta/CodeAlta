export type AlignKind = "left" | "center-h" | "right" | "top" | "center-v" | "bottom";
export type DistributeAxis = "horizontal" | "vertical";

export type ArtboardRect = Readonly<{
  id: string;
  x: number;
  y: number;
  width: number;
  height: number;
}>;

export type ArtboardMove = Readonly<{
  id: string;
  x: number;
  y: number;
}>;

export type SnapGuide = Readonly<{
  axis: "x" | "y";
  value: number;
  start: number;
  end: number;
}>;

export type WorldBox = Readonly<{
  minX: number;
  minY: number;
  maxX: number;
  maxY: number;
}>;

function groupBounds(boards: readonly ArtboardRect[]): WorldBox {
  let minX = Infinity;
  let minY = Infinity;
  let maxX = -Infinity;
  let maxY = -Infinity;
  for (const b of boards) {
    if (b.x < minX) minX = b.x;
    if (b.y < minY) minY = b.y;
    if (b.x + b.width > maxX) maxX = b.x + b.width;
    if (b.y + b.height > maxY) maxY = b.y + b.height;
  }
  return { minX, minY, maxX, maxY };
}

/** Aligns 2+ artboards along a horizontal or vertical edge/center of their combined bounding box. */
export function alignArtboards(boards: readonly ArtboardRect[], kind: AlignKind): ArtboardMove[] {
  if (boards.length < 2) return [];
  const { minX, minY, maxX, maxY } = groupBounds(boards);
  const midX = (minX + maxX) / 2;
  const midY = (minY + maxY) / 2;
  const moves: ArtboardMove[] = [];
  for (const b of boards) {
    let nextX = Math.round(b.x);
    let nextY = Math.round(b.y);
    switch (kind) {
      case "left":
        nextX = Math.round(minX);
        break;
      case "center-h":
        nextX = Math.round(midX - b.width / 2);
        break;
      case "right":
        nextX = Math.round(maxX - b.width);
        break;
      case "top":
        nextY = Math.round(minY);
        break;
      case "center-v":
        nextY = Math.round(midY - b.height / 2);
        break;
      case "bottom":
        nextY = Math.round(maxY - b.height);
        break;
    }
    if (nextX !== Math.round(b.x) || nextY !== Math.round(b.y)) {
      moves.push({ id: b.id, x: nextX, y: nextY });
    }
  }
  return moves;
}

/** Evenly distributes 3+ artboards between the outermost artboards along the chosen axis. */
export function distributeArtboards(boards: readonly ArtboardRect[], axis: DistributeAxis): ArtboardMove[] {
  if (boards.length < 3) return [];
  const sorted = [...boards].sort((a, b) =>
    axis === "horizontal"
      ? (a.x - b.x) || (a.y - b.y) || a.id.localeCompare(b.id)
      : (a.y - b.y) || (a.x - b.x) || a.id.localeCompare(b.id),
  );
  const first = sorted[0]!;
  const last = sorted[sorted.length - 1]!;
  const moves: ArtboardMove[] = [];

  if (axis === "horizontal") {
    const start = first.x;
    const end = last.x + last.width;
    const totalWidth = sorted.reduce((acc, b) => acc + b.width, 0);
    const gap = (end - start - totalWidth) / (sorted.length - 1);
    let cursor = start;
    for (const b of sorted) {
      const nextX = Math.round(cursor);
      const nextY = Math.round(b.y);
      if (nextX !== Math.round(b.x)) moves.push({ id: b.id, x: nextX, y: nextY });
      cursor += b.width + gap;
    }
  } else {
    const start = first.y;
    const end = last.y + last.height;
    const totalHeight = sorted.reduce((acc, b) => acc + b.height, 0);
    const gap = (end - start - totalHeight) / (sorted.length - 1);
    let cursor = start;
    for (const b of sorted) {
      const nextX = Math.round(b.x);
      const nextY = Math.round(cursor);
      if (nextY !== Math.round(b.y)) moves.push({ id: b.id, x: nextX, y: nextY });
      cursor += b.height + gap;
    }
  }
  return moves;
}

/** Arranges artboards into a neat, non-overlapping row-aligned grid preserving their current list order. */
export function autoArrangeArtboards(
  boards: readonly ArtboardRect[],
  options?: Readonly<{
    gapX?: number;
    gapY?: number;
    originX?: number;
    originY?: number;
    maxCols?: number;
  }>,
): ArtboardMove[] {
  if (boards.length === 0) return [];
  const gapX = options?.gapX ?? 64;
  const gapY = options?.gapY ?? 96;
  const originX = Math.round(options?.originX ?? 0);
  const originY = Math.round(options?.originY ?? 0);
  const cols = options?.maxCols && options.maxCols > 0
    ? options.maxCols
    : boards.length <= 2
      ? boards.length
      : boards.length <= 4
        ? 2
        : boards.length <= 9
          ? 3
          : 4;

  const moves: ArtboardMove[] = [];
  let rowY = originY;
  for (let i = 0; i < boards.length; i += cols) {
    const row = boards.slice(i, i + cols);
    let cursorX = originX;
    let maxRowHeight = 0;
    for (const b of row) {
      const nextX = Math.round(cursorX);
      const nextY = Math.round(rowY);
      if (nextX !== Math.round(b.x) || nextY !== Math.round(b.y)) {
        moves.push({ id: b.id, x: nextX, y: nextY });
      }
      cursorX += Math.round(b.width) + gapX;
      if (b.height > maxRowHeight) maxRowHeight = b.height;
    }
    rowY += Math.round(maxRowHeight) + gapY;
  }
  return moves;
}

/** Snaps a dragged artboard (or multi-selection group) to static artboard edges and centers, returning adjusted deltas and guide lines. */
export function computeSnapDrag(
  moving: readonly ArtboardRect[],
  statics: readonly ArtboardRect[],
  rawDx: number,
  rawDy: number,
  threshold: number,
): Readonly<{ dx: number; dy: number; guides: readonly SnapGuide[] }> {
  const roundedDx = Math.round(rawDx);
  const roundedDy = Math.round(rawDy);
  if (moving.length === 0 || statics.length === 0 || threshold <= 0) {
    return { dx: roundedDx, dy: roundedDy, guides: [] };
  }

  const base = groupBounds(moving);
  const mLeft = base.minX + rawDx;
  const mRight = base.maxX + rawDx;
  const mCenterX = (mLeft + mRight) / 2;
  const mTop = base.minY + rawDy;
  const mBottom = base.maxY + rawDy;
  const mCenterY = (mTop + mBottom) / 2;

  const movingXs = [mLeft, mCenterX, mRight];
  const movingYs = [mTop, mCenterY, mBottom];

  let bestDeltaX: number | null = null;
  let bestSnapX = 0;
  let bestAbsX = threshold + 1e-6;
  for (const s of statics) {
    const sXs = [s.x, s.x + s.width / 2, s.x + s.width];
    for (const mx of movingXs) {
      for (const sx of sXs) {
        const delta = sx - mx;
        const abs = Math.abs(delta);
        if (abs < bestAbsX) {
          bestAbsX = abs;
          bestDeltaX = delta;
          bestSnapX = sx;
        }
      }
    }
  }

  let bestDeltaY: number | null = null;
  let bestSnapY = 0;
  let bestAbsY = threshold + 1e-6;
  for (const s of statics) {
    const sYs = [s.y, s.y + s.height / 2, s.y + s.height];
    for (const my of movingYs) {
      for (const sy of sYs) {
        const delta = sy - my;
        const abs = Math.abs(delta);
        if (abs < bestAbsY) {
          bestAbsY = abs;
          bestDeltaY = delta;
          bestSnapY = sy;
        }
      }
    }
  }

  const finalDx = Math.round(rawDx + (bestDeltaX ?? 0));
  const finalDy = Math.round(rawDy + (bestDeltaY ?? 0));
  const guides: SnapGuide[] = [];
  const finalTop = base.minY + finalDy;
  const finalBottom = base.maxY + finalDy;
  const finalLeft = base.minX + finalDx;
  const finalRight = base.maxX + finalDx;

  if (bestDeltaX !== null) {
    let start = finalTop;
    let end = finalBottom;
    for (const s of statics) {
      const sXs = [s.x, s.x + s.width / 2, s.x + s.width];
      if (sXs.some(sx => Math.abs(sx - bestSnapX) <= 1)) {
        if (s.y < start) start = s.y;
        if (s.y + s.height > end) end = s.y + s.height;
      }
    }
    guides.push({ axis: "x", value: Math.round(bestSnapX), start: start - 24, end: end + 24 });
  }

  if (bestDeltaY !== null) {
    let start = finalLeft;
    let end = finalRight;
    for (const s of statics) {
      const sYs = [s.y, s.y + s.height / 2, s.y + s.height];
      if (sYs.some(sy => Math.abs(sy - bestSnapY) <= 1)) {
        if (s.x < start) start = s.x;
        if (s.x + s.width > end) end = s.x + s.width;
      }
    }
    guides.push({ axis: "y", value: Math.round(bestSnapY), start: start - 24, end: end + 24 });
  }

  return { dx: finalDx, dy: finalDy, guides };
}

/** Returns artboard IDs intersecting a world-space marquee selection box. */
export function intersectingArtboards(boards: readonly ArtboardRect[], box: WorldBox): string[] {
  const minX = Math.min(box.minX, box.maxX);
  const maxX = Math.max(box.minX, box.maxX);
  const minY = Math.min(box.minY, box.maxY);
  const maxY = Math.max(box.minY, box.maxY);
  const hits: string[] = [];
  for (const b of boards) {
    if (b.x + b.width >= minX && b.x <= maxX && b.y + b.height >= minY && b.y <= maxY) {
      hits.push(b.id);
    }
  }
  return hits;
}
