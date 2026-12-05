/**
 * Bounded LRU thumbnail cache for Slide Filmstrip, Slide Sorter, and Slide Board cards.
 * Keyed by `(thumbnailKey, width, height, motionPhase)` with strict concurrency capping and stale-request
 * cancellation so large decks (100–300+ slides) never mount one live iframe per card.
 */
export type SlideThumbnailRequest = Readonly<{
  key: string;
  render: (signal: AbortSignal) => Promise<string | null>;
}>;

export class SlideThumbnailCache {
  private readonly maxEntries: number;
  private readonly maxConcurrent: number;
  private readonly cache = new Map<string, string>();
  private readonly inflight = new Map<string, { controller: AbortController; promise: Promise<string | null>; waiters: number }>();
  private readonly queue: Array<{ key: string; render: (signal: AbortSignal) => Promise<string | null>; resolve: (url: string | null) => void; controller: AbortController }> = [];
  private activeCount = 0;

  constructor(options?: Readonly<{ maxEntries?: number; maxConcurrent?: number }>) {
    this.maxEntries = Math.max(16, options?.maxEntries ?? 256);
    this.maxConcurrent = Math.max(1, options?.maxConcurrent ?? 2);
  }

  /** Returns a cached thumbnail URL/data-URI synchronously when warm, promoting its LRU recency. */
  get(key: string): string | null {
    const hit = this.cache.get(key);
    if (hit === undefined) return null;
    this.cache.delete(key);
    this.cache.set(key, hit);
    return hit;
  }

  /** Stores a rendered thumbnail URL/data-URI directly, evicting oldest entries beyond `maxEntries`. */
  set(key: string, value: string): void {
    if (this.cache.has(key)) this.cache.delete(key);
    this.cache.set(key, value);
    while (this.cache.size > this.maxEntries) {
      const oldest = this.cache.keys().next().value;
      if (oldest === undefined) break;
      this.cache.delete(oldest);
    }
  }

  /** Requests a thumbnail render, deduplicating concurrent calls for the same key and supporting cancellation. */
  acquire(request: SlideThumbnailRequest): Readonly<{ promise: Promise<string | null>; cancel: () => void }> {
    const cached = this.get(request.key);
    if (cached !== null) {
      return { promise: Promise.resolve(cached), cancel: () => undefined };
    }

    const existing = this.inflight.get(request.key);
    if (existing) {
      existing.waiters += 1;
      let cancelled = false;
      return {
        promise: existing.promise,
        cancel: () => {
          if (cancelled) return;
          cancelled = true;
          existing.waiters -= 1;
          if (existing.waiters <= 0) {
            existing.controller.abort();
            this.inflight.delete(request.key);
          }
        },
      };
    }

    const controller = new AbortController();
    let resolveFn!: (url: string | null) => void;
    const promise = new Promise<string | null>(resolve => { resolveFn = resolve; });
    const entry = { controller, promise, waiters: 1 };
    this.inflight.set(request.key, entry);
    this.queue.push({ key: request.key, render: request.render, resolve: resolveFn, controller });
    this.pump();

    let cancelled = false;
    return {
      promise,
      cancel: () => {
        if (cancelled) return;
        cancelled = true;
        entry.waiters -= 1;
        if (entry.waiters <= 0) {
          controller.abort();
          this.inflight.delete(request.key);
          const idx = this.queue.findIndex(q => q.key === request.key);
          if (idx >= 0) {
            this.queue.splice(idx, 1);
            resolveFn(null);
          }
        }
      },
    };
  }

  /** Invalidates all entries whose keys are not in the active set (e.g. after deck recompile). */
  pruneExcept(validKeys: ReadonlySet<string>): void {
    for (const key of this.cache.keys()) {
      if (!validKeys.has(key)) this.cache.delete(key);
    }
  }

  /** Clears all cached thumbnails and cancels pending work. */
  clear(): void {
    this.cache.clear();
    for (const entry of this.inflight.values()) entry.controller.abort();
    this.inflight.clear();
    while (this.queue.length > 0) {
      this.queue.shift()!.resolve(null);
    }
  }

  get size(): number {
    return this.cache.size;
  }

  private pump(): void {
    while (this.activeCount < this.maxConcurrent && this.queue.length > 0) {
      const next = this.queue.shift()!;
      if (next.controller.signal.aborted) {
        next.resolve(null);
        continue;
      }
      this.activeCount += 1;
      void next.render(next.controller.signal)
        .then(result => {
          if (!next.controller.signal.aborted && typeof result === "string" && result.length > 0) {
            this.set(next.key, result);
            next.resolve(result);
          } else {
            next.resolve(null);
          }
        })
        .catch(() => {
          next.resolve(null);
        })
        .finally(() => {
          this.inflight.delete(next.key);
          this.activeCount -= 1;
          this.pump();
        });
    }
  }
}

/** Builds a crisp deterministic SVG placeholder preview URI for a slide card (zero iframe flood). */
export function buildSlideThumbnailSvgDataUri(slide: Readonly<{
  title: string;
  layout?: string | null;
  section?: string | null;
  skipped?: boolean;
  mode?: string | null;
}>): string {
  const dark = slide.mode !== "light";
  const bg = dark ? "#141820" : "#f8fafc";
  const fg = dark ? "#f1f5f9" : "#0f172a";
  const muted = dark ? "#94a3b8" : "#64748b";
  const accent = "#38bdf8";
  const esc = (s: string) => s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
  const title = esc(slide.title.slice(0, 36));
  const layout = esc((slide.layout ?? "content").slice(0, 18));
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 320 180"><rect width="320" height="180" rx="8" fill="${bg}"/><rect x="16" y="18" width="44" height="4" rx="2" fill="${accent}" opacity="0.85"/><text x="16" y="54" fill="${fg}" font-family="system-ui,sans-serif" font-size="16" font-weight="600">${title}</text><rect x="16" y="72" width="190" height="6" rx="3" fill="${muted}" opacity="0.32"/><rect x="16" y="86" width="150" height="6" rx="3" fill="${muted}" opacity="0.22"/><text x="16" y="162" fill="${muted}" font-family="system-ui,sans-serif" font-size="11">${layout}</text>${slide.skipped ? '<line x1="8" y1="172" x2="312" y2="8" stroke="#f43f5e" stroke-width="3" opacity="0.5"/>' : ""}</svg>`;
  return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
}
