import type { AltaRpc } from "../pluginScript/alta";

/** Category filter supported by the Fontsource catalog and FontPicker UI. */
export type FontCategoryFilter = "all" | "sans-serif" | "serif" | "display" | "monospace" | "handwriting";

/** One entry in the remote/cached open-source font catalog (Fontsource / Google Fonts). */
export type FontCatalogItem = Readonly<{
  id: string;
  family: string;
  category: string;
  weights: readonly number[];
  styles: readonly string[];
  subsets: readonly string[];
  defSubset: string;
  variable: boolean;
  license: string;
  curated: boolean;
}>;

/** Result of querying the font catalog. */
export type FontCatalogPage = Readonly<{
  status: string;
  fonts: readonly FontCatalogItem[];
  totalCount: number;
  source: string;
  offline: boolean;
  localFonts: readonly string[];
}>;

/** Cached/downloaded single-weight WOFF2 preview payload. */
export type FontPreviewPayload = Readonly<{
  fontId: string;
  family: string;
  format: string;
  dataBase64: string;
  fromCache: boolean;
}>;

/** Information returned when a remote or imported font is bundled into an artifact. */
export type FontInstallInfo = Readonly<{
  status: string;
  fontId?: string | null;
  family?: string | null;
  category?: string | null;
  stack?: string | null;
  license?: string | null;
  rights?: string | null;
  files?: readonly string[] | null;
  path?: string | null;
  revision?: string | null;
  localFonts?: readonly string[] | null;
  synced?: boolean;
  syncWarning?: string | null;
  error?: string | null;
}>;

/**
 * Reusable host contract for `FontPicker`: implemented automatically from `alta.rpc` inside any artifact editor,
 * or injectable directly for tests and standalone surfaces.
 */
export type FontPickerHost = Readonly<{
  catalog(request?: Readonly<{ query?: string; category?: string; limit?: number; curatedOnly?: boolean }>): Promise<FontCatalogPage>;
  preview(fontId: string): Promise<FontPreviewPayload | null>;
  install(fontId: string, options?: Readonly<{ weights?: readonly number[]; styles?: readonly string[]; subsets?: readonly string[] }>): Promise<FontInstallInfo>;
  importFile?(): Promise<FontInstallInfo>;
}>;

/** Safe zero-download fallback stacks always available offline. */
export const SYSTEM_SAFE_FONTS: readonly Readonly<{ name: string; stack: string; category: FontCategoryFilter }>[] = [
  { name: "System Sans (Inter / Segoe UI)", stack: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif", category: "sans-serif" },
  { name: "Helvetica / Arial", stack: "'Helvetica Neue', Helvetica, Arial, sans-serif", category: "sans-serif" },
  { name: "Georgia", stack: "Georgia, 'Times New Roman', serif", category: "serif" },
  { name: "Iowan / Editorial Serif", stack: "'Iowan Old Style', 'Palatino Linotype', Georgia, serif", category: "serif" },
  { name: "System Monospace", stack: "'JetBrains Mono', 'Cascadia Code', ui-monospace, SFMono-Regular, Menlo, monospace", category: "monospace" },
];

export const FONT_CATEGORY_OPTIONS: readonly Readonly<{ id: FontCategoryFilter; label: string }>[] = [
  { id: "all", label: "All" },
  { id: "sans-serif", label: "Sans" },
  { id: "serif", label: "Serif" },
  { id: "display", label: "Display" },
  { id: "monospace", label: "Mono" },
  { id: "handwriting", label: "Script" },
];

/** Extracts the unquoted primary font family name from a CSS `font-family` stack. */
export function primaryFontFamily(stack: string): string {
  const first = stack.split(",")[0]?.trim() ?? "";
  return first.replace(/^['"]|['"]$/gu, "").trim();
}

/** Short display badge label for a Fontsource/CSS category. */
export function categoryBadgeLabel(category: string): string {
  switch (category.trim().toLowerCase()) {
    case "sans-serif": return "Sans";
    case "serif": return "Serif";
    case "monospace": return "Mono";
    case "display": return "Display";
    case "handwriting": return "Script";
    default: return "Sans";
  }
}

/** Formats a clean, portable CSS `font-family` stack for a chosen family and category. */
export function buildCssFontStack(family: string, category?: string | null): string {
  const clean = family.replace(/[\r\n;{}<>\\"']/gu, "").trim();
  if (!clean) return "system-ui, sans-serif";
  const needsQuotes = !/^[A-Za-z][A-Za-z0-9-]*$/u.test(clean);
  const quoted = needsQuotes ? `'${clean}'` : clean;
  switch ((category ?? "").trim().toLowerCase()) {
    case "serif":
      return `${quoted}, Georgia, 'Times New Roman', serif`;
    case "monospace":
    case "mono":
      return `${quoted}, 'Cascadia Code', ui-monospace, monospace`;
    case "handwriting":
      return `${quoted}, cursive, sans-serif`;
    case "display":
      return `${quoted}, -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif`;
    default:
      return `${quoted}, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif`;
  }
}

/** Wraps an artifact editor's `alta.rpc` bridge into a `FontPickerHost` reusable by any artifact type. */
export function createAltaFontPickerHost(rpc: Pick<AltaRpc, "invoke">): FontPickerHost {
  return {
    async catalog(request) {
      const raw = await rpc.invoke("artifact.fonts.catalog", request ?? {}) as Partial<FontCatalogPage> | null;
      if (!raw || typeof raw !== "object") {
        return { status: "failed", fonts: [], totalCount: 0, source: "none", offline: true, localFonts: [] };
      }
      return {
        status: typeof raw.status === "string" ? raw.status : "ok",
        fonts: Array.isArray(raw.fonts) ? raw.fonts : [],
        totalCount: typeof raw.totalCount === "number" ? raw.totalCount : (Array.isArray(raw.fonts) ? raw.fonts.length : 0),
        source: typeof raw.source === "string" ? raw.source : "none",
        offline: raw.offline === true,
        localFonts: Array.isArray(raw.localFonts) ? raw.localFonts : [],
      };
    },
    async preview(fontId) {
      const raw = await rpc.invoke("artifact.fonts.preview", { fontId }) as FontPreviewPayload | null;
      return raw && typeof raw === "object" && typeof raw.dataBase64 === "string" ? raw : null;
    },
    async install(fontId, options) {
      const raw = await rpc.invoke("artifact.fonts.install", { fontId, ...(options ?? {}) }) as FontInstallInfo | null;
      return raw && typeof raw === "object" ? raw : { status: "failed", error: "Could not install font." };
    },
    async importFile() {
      const raw = await rpc.invoke("artifact.fonts.importFile", {}) as FontInstallInfo | null;
      return raw && typeof raw === "object" ? raw : { status: "failed", error: "Could not import font file." };
    },
  };
}

// Session-wide font preview registry + bounded concurrency queue so scrolling 2,100 fonts stays smooth and never re-fetches.
const previewState = new Map<string, "loading" | "loaded" | "failed">();
const previewListeners = new Set<() => void>();
const previewQueue: Array<() => Promise<void>> = [];
let activePreviews = 0;
const maxConcurrentPreviews = 4;

function notifyPreviewListeners() {
  for (const fn of previewListeners) {
    try { fn(); } catch { /* ignore */ }
  }
}

function pumpPreviewQueue() {
  while (activePreviews < maxConcurrentPreviews && previewQueue.length > 0) {
    const task = previewQueue.shift()!;
    activePreviews++;
    void task().finally(() => {
      activePreviews--;
      pumpPreviewQueue();
    });
  }
}

/** Returns whether a font preview has finished loading into `document.fonts`. */
export function isFontPreviewLoaded(fontId: string): boolean {
  return previewState.get(fontId) === "loaded";
}

/** Subscribes to font preview load notifications (used by `FontPicker` rows). */
export function subscribeFontPreviews(listener: () => void): () => void {
  previewListeners.add(listener);
  return () => { previewListeners.delete(listener); };
}

/** Loads a Fontsource WOFF2 preview into `document.fonts` via the host RPC (CSP-safe, deduplicated per session). */
export function requestFontPreview(fontId: string, host: FontPickerHost): void {
  if (!fontId || typeof FontFace === "undefined" || typeof document === "undefined" || !document.fonts) return;
  if (previewState.has(fontId)) return;
  previewState.set(fontId, "loading");

  previewQueue.push(async () => {
    try {
      const payload = await host.preview(fontId);
      if (!payload?.dataBase64) {
        previewState.set(fontId, "failed");
        return;
      }
      const bin = atob(payload.dataBase64);
      const bytes = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
      const face = new FontFace(payload.family, bytes, { weight: "400", style: "normal", display: "swap" });
      await face.load();
      document.fonts.add(face);
      previewState.set(fontId, "loaded");
      notifyPreviewListeners();
    } catch {
      previewState.set(fontId, "failed");
    }
  });
  pumpPreviewQueue();
}

/** Clears failed preview entries so transient network errors retry when the picker reopens. */
export function clearFailedFontPreviews(): void {
  for (const [id, state] of previewState) {
    if (state === "failed") previewState.delete(id);
  }
}

/** Resets preview state (for tests). */
export function resetFontPreviewCacheForTest(): void {
  previewState.clear();
  previewQueue.length = 0;
  activePreviews = 0;
}
