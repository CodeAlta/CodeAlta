export type ComposerBounds = Readonly<{ min: number; max: number }>;

// Measure from the containing viewport, not current timeline/splitter coordinates:
// FlexLayout can reparent a pane and its outer scroller can retain a scroll offset.
export function composerAvailableHeight(viewportHeight: number, padding: number, chromeHeight: number): number {
  return Math.max(0, Math.floor(viewportHeight - padding - chromeHeight));
}

/** The least height of the editor of a prompt, two lines: it scrolls its text when it is given less than what it holds. */
export const promptEditorMinimum = 64;

// Available is the space below the timeline's top, excluding header, notices and handle.
// Minimum is the smallest layout of the composer (`composerMinimum`): the timeline keeps its reserve only after it,
// and the composer cannot be made smaller than it, so that the toolbar of the prompt never leaves the window.
export function composerBounds(available: number, minimum = 0): ComposerBounds {
  const space = Math.max(0, Math.floor(available));
  const least = Math.min(space, Math.max(0, Math.ceil(minimum)));
  const max = Math.max(least, space - Math.min(96, Math.max(28, Math.floor(space * .3))));
  return { min: Math.min(Math.max(Math.min(120, Math.max(60, Math.floor(space * .45))), least), max), max };
}

const subpixelEpsilon = 1e-3;
const ceilPixels = (value: number) => Math.max(0, Math.ceil(value - subpixelEpsilon));

/**
 * The smallest layout of a composer whose prompt editor alone gives room back.
 * Inputs may carry sub-pixel fractions (such as at 125%/150% DPI scaling); each bound is rounded up once from
 * unrounded differences so stretching the surface or editor via flex-grow produces the same integer fixed point.
 * @param content The unrounded height of all that the region holds, its padding and borders included.
 * @param surface The unrounded height of the prompt surface, the editor included.
 * @param editor The unrounded height of the editor.
 * @returns The least integer pixel height of the prompt surface, and of the whole region.
 */
export function composerMinimum(content: number, surface: number, editor: number): Readonly<{ surface: number; region: number }> {
  const least = ceilPixels(Math.max(0, surface - editor) + promptEditorMinimum);
  return { surface: least, region: ceilPixels(Math.max(0, content - surface) + least) };
}

export function resizeComposerHeight(base: number, delta: number, bounds: ComposerBounds): number {
  return Math.min(bounds.max, Math.max(bounds.min, Math.min(720, Math.round(base + delta))));
}

export function composerSizeKey(epoch: string | null, projectId: string | null, sessionId: string): string {
  return JSON.stringify([epoch, projectId, sessionId]);
}

/**
 * The sizes with the height of a composer remembered, or forgotten when `height` is undefined. A composer tells its height
 * each time it is shown: when the size is the one already kept, the same map comes back, so that the window is not
 * rendered again for it. A size told again is then no more recent for the bound of 64: the oldest written goes first.
 */
export function rememberComposerHeight(sizes: ReadonlyMap<string, number>, key: string, height: number | undefined): ReadonlyMap<string, number> {
  if (sizes.get(key) === height) return sizes;
  const next = new Map(sizes);
  next.delete(key);
  if (height !== undefined) next.set(key, height);
  if (next.size > 64) next.delete(next.keys().next().value!);
  return next;
}
