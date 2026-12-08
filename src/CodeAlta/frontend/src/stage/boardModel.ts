/** Logical view modes supported by the shared artifact stage. */
export type StageViewMode = "board" | "focused" | "grid";

/** Active pointer tool on the spatial stage. */
export type StageTool = "select" | "hand" | "interact" | "comment";

/** Logical kind of board manifest (`artboards` for design systems, `slides` for presentations). */
export type BoardKind = "artboards" | "slides";

/** Left rail layout mode (`tree` for grouped pages/artboards, `filmstrip` for ordered slides). */
export type BoardRailMode = "tree" | "filmstrip";

/** Hard parsing bounds for untrusted `generated/board.json` payloads. */
export const MAX_BOARD_PAGES = 64;
export const MAX_BOARD_SECTIONS = 256;
export const MAX_BOARD_ARTBOARDS = 512;

/** One logical page inside a multi-page board manifest (`generated/board.json`). */
export type BoardPage = Readonly<{ id: string; name: string }>;

/** One spatial section label placed above a group of artboards on a page. */
export type BoardSection = Readonly<{ id: string; page: string; title: string; x: number; y: number }>;

/** One spatial artboard (or slide) placed on a page inside `generated/board.json`. */
export type BoardArtboard = Readonly<{
  id: string;
  page: string;
  title: string;
  file: string;
  x: number;
  y: number;
  width: number;
  height: number;
  sizing: "fixed" | "flow";
  background?: string | null;
  radius: number;
  mode?: string | null;
  docId?: string | null;
  docPath?: string | null;
  docKind?: "doc" | "notes" | null;
  /** Optional v2 slide metadata (populated when `BoardManifest.kind === "slides"`). */
  slideIndex?: number | null;
  section?: string | null;
  skipped?: boolean;
  hasNotes?: boolean;
  stepCount?: number;
  sourceFile?: string | null;
  layout?: string | null;
  thumbnailKey?: string | null;
}>;

/** Declarative multi-page artboard / slide layout manifest (`generated/board.json`). */
export type BoardManifest = Readonly<{
  schemaVersion: number;
  kind?: BoardKind;
  railMode?: BoardRailMode;
  defaultView: StageViewMode;
  coverArtboard: string;
  pages: readonly BoardPage[];
  sections: readonly BoardSection[];
  artboards: readonly BoardArtboard[];
}>;

/** World-space axis-aligned bounding rectangle. */
export type WorldBounds = Readonly<{ minX: number; minY: number; maxX: number; maxY: number; width: number; height: number }>;

const safeId = (value: unknown): value is string => typeof value === "string" && /^[A-Za-z0-9][A-Za-z0-9_.:-]{0,95}$/u.test(value);
const safeRelFile = (value: unknown): value is string =>
  typeof value === "string"
  && value.length > 0
  && value.length <= 260
  && !value.startsWith("/")
  && !value.includes("..")
  && !value.includes("\\")
  && !value.includes("%")
  && !value.includes("://")
  && /^[A-Za-z0-9_./-]+$/u.test(value);
const finite = (value: unknown, fallback: number): number => typeof value === "number" && Number.isFinite(value) ? value : fallback;
const shortText = (value: unknown, maxLen: number): string | null =>
  typeof value === "string" && value.trim().length > 0 ? value.trim().slice(0, maxLen) : null;

/** Safely parses an untrusted `generated/board.json` payload into a bounded `BoardManifest`, or null when invalid. */
export function parseBoardManifest(raw: unknown): BoardManifest | null {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return null;
  const obj = raw as Record<string, unknown>;
  const pages: BoardPage[] = [];
  if (Array.isArray(obj.pages)) {
    for (const p of obj.pages.slice(0, MAX_BOARD_PAGES)) {
      if (!p || typeof p !== "object") continue;
      const rec = p as Record<string, unknown>;
      if (safeId(rec.id) && typeof rec.name === "string" && rec.name.trim()) {
        pages.push({ id: rec.id, name: rec.name.trim().slice(0, 80) });
      }
    }
  }

  const sections: BoardSection[] = [];
  if (Array.isArray(obj.sections)) {
    for (const s of obj.sections.slice(0, MAX_BOARD_SECTIONS)) {
      if (!s || typeof s !== "object") continue;
      const rec = s as Record<string, unknown>;
      if (safeId(rec.id) && safeId(rec.page) && typeof rec.title === "string") {
        sections.push({ id: rec.id, page: rec.page, title: rec.title.trim().slice(0, 120), x: finite(rec.x, 0), y: finite(rec.y, 0) });
      }
    }
  }

  const artboards: BoardArtboard[] = [];
  if (Array.isArray(obj.artboards)) {
    for (const a of obj.artboards.slice(0, MAX_BOARD_ARTBOARDS)) {
      if (!a || typeof a !== "object") continue;
      const rec = a as Record<string, unknown>;
      if (!safeId(rec.id) || !safeId(rec.page) || !safeRelFile(rec.file)) continue;
      let docId: string | null = null;
      let docPath: string | null = null;
      let docKind: "doc" | "notes" | null = null;
      if (rec.docId !== undefined || rec.docKind !== undefined) {
        // Explicit metadata: require both valid docId and valid docKind so corrupted metadata never misroutes saves.
        if (safeId(rec.docId) && (rec.docKind === "doc" || rec.docKind === "notes")) {
          docId = rec.docId;
          docKind = rec.docKind;
          docPath = typeof rec.docPath === "string" && rec.docPath.length > 0 && rec.docPath.length <= 260 ? rec.docPath : null;
        }
      } else if (rec.id === "guidelines") {
        // Backwards-compatible fallback for pre-existing board.json manifests before explicit doc metadata.
        docId = "overview";
        docPath = "DESIGN.md";
        docKind = "doc";
      } else if (rec.id.startsWith("doc-") && safeId(rec.id.slice(4))) {
        const inferred = rec.id.slice(4);
        docId = inferred;
        docPath = `docs/${inferred}.md`;
        docKind = "doc";
      }

      const slideIndex = typeof rec.slideIndex === "number" && Number.isInteger(rec.slideIndex) && rec.slideIndex >= 0 ? rec.slideIndex : null;
      const section = shortText(rec.section, 80);
      const skipped = rec.skipped === true ? true : undefined;
      const hasNotes = rec.hasNotes === true ? true : undefined;
      const stepCount = typeof rec.stepCount === "number" && Number.isInteger(rec.stepCount) && rec.stepCount >= 0 ? rec.stepCount : undefined;
      const sourceFile = safeRelFile(rec.sourceFile) ? rec.sourceFile : null;
      const layout = shortText(rec.layout, 64);
      const thumbnailKey = typeof rec.thumbnailKey === "string" && /^[A-Za-z0-9_-]{4,64}$/u.test(rec.thumbnailKey) ? rec.thumbnailKey : null;

      artboards.push({
        id: rec.id,
        page: rec.page,
        title: typeof rec.title === "string" && rec.title.trim() ? rec.title.trim().slice(0, 120) : rec.id,
        file: rec.file,
        x: finite(rec.x, 0),
        y: finite(rec.y, 0),
        width: Math.max(200, Math.min(4096, finite(rec.width, 960))),
        height: Math.max(160, Math.min(16384, finite(rec.height, 680))),
        sizing: rec.sizing === "flow" ? "flow" : "fixed",
        background: typeof rec.background === "string" && rec.background.length <= 80 ? rec.background : null,
        radius: Math.max(0, Math.min(64, finite(rec.radius, 12))),
        mode: typeof rec.mode === "string" && /^[a-z0-9-]{1,32}$/u.test(rec.mode) ? rec.mode : null,
        docId,
        docPath,
        docKind,
        ...(slideIndex !== null ? { slideIndex } : {}),
        ...(section !== null ? { section } : {}),
        ...(skipped !== undefined ? { skipped } : {}),
        ...(hasNotes !== undefined ? { hasNotes } : {}),
        ...(stepCount !== undefined ? { stepCount } : {}),
        ...(sourceFile !== null ? { sourceFile } : {}),
        ...(layout !== null ? { layout } : {}),
        ...(thumbnailKey !== null ? { thumbnailKey } : {}),
      });
    }
  }

  if (artboards.length === 0) return null;
  if (pages.length === 0) {
    const firstPage = artboards[0]!.page;
    pages.push({ id: firstPage, name: firstPage });
  }

  const kind: BoardKind = obj.kind === "slides" ? "slides" : "artboards";
  const railMode: BoardRailMode = obj.railMode === "filmstrip" ? "filmstrip" : "tree";
  const defaultView: StageViewMode = obj.defaultView === "focused" || obj.defaultView === "grid" ? obj.defaultView : "board";
  const coverArtboard = safeId(obj.coverArtboard) && artboards.some(b => b.id === obj.coverArtboard) ? obj.coverArtboard : artboards[0]!.id;
  return {
    schemaVersion: finite(obj.schemaVersion, 1),
    kind,
    railMode,
    defaultView,
    coverArtboard,
    pages,
    sections,
    artboards,
  };
}

/** Computes the world-space bounding box containing all given artboards (including title chrome headroom). */
export function boundsOfArtboards(artboards: readonly BoardArtboard[]): WorldBounds | null {
  if (artboards.length === 0) return null;
  let minX = Number.POSITIVE_INFINITY;
  let minY = Number.POSITIVE_INFINITY;
  let maxX = Number.NEGATIVE_INFINITY;
  let maxY = Number.NEGATIVE_INFINITY;
  for (const b of artboards) {
    minX = Math.min(minX, b.x);
    minY = Math.min(minY, b.y - 36);
    maxX = Math.max(maxX, b.x + b.width);
    maxY = Math.max(maxY, b.y + b.height);
  }
  return { minX, minY, maxX, maxY, width: Math.max(1, maxX - minX), height: Math.max(1, maxY - minY) };
}

/** Tests whether an artboard intersects the visible viewport world bounds (plus a prefetch margin). */
export function isArtboardVisible(
  artboard: BoardArtboard,
  camera: Readonly<{ x: number; y: number; zoom: number }>,
  viewport: Readonly<{ width: number; height: number }>,
  marginScreenPx = 360,
): boolean {
  if (viewport.width <= 0 || viewport.height <= 0) return true;
  const marginWorld = marginScreenPx / Math.max(0.1, camera.zoom);
  const viewMinX = camera.x - marginWorld;
  const viewMinY = camera.y - marginWorld;
  const viewMaxX = camera.x + viewport.width / camera.zoom + marginWorld;
  const viewMaxY = camera.y + viewport.height / camera.zoom + marginWorld;
  return artboard.x + artboard.width >= viewMinX
    && artboard.x <= viewMaxX
    && artboard.y + artboard.height >= viewMinY
    && artboard.y <= viewMaxY;
}

/**
 * Resolves the artboard shown in Focus mode so clicking an inner element (which replaces `board:<id>` with an
 * element selection) or switching pages never drops the user back to the standalone overview `index.html`.
 */
export function resolveFocusedArtboard(
  board: BoardManifest,
  activePage: string,
  selectedBoardId: string | null,
  editingBoardId: string | null,
  lastFocusedBoardId: string | null,
): BoardArtboard | null {
  if (editingBoardId) {
    const editing = board.artboards.find(b => b.id === editingBoardId);
    if (editing) return editing;
  }
  const pageBoards = board.artboards.filter(b => b.page === activePage);
  if (selectedBoardId) {
    const onPage = pageBoards.find(b => b.id === selectedBoardId);
    if (onPage) return onPage;
  }
  if (lastFocusedBoardId) {
    const onPage = pageBoards.find(b => b.id === lastFocusedBoardId);
    if (onPage) return onPage;
  }
  if (pageBoards.length > 0) return pageBoards[0]!;
  if (selectedBoardId) {
    const anySelected = board.artboards.find(b => b.id === selectedBoardId);
    if (anySelected) return anySelected;
  }
  if (lastFocusedBoardId) {
    const anyLast = board.artboards.find(b => b.id === lastFocusedBoardId);
    if (anyLast) return anyLast;
  }
  return board.artboards.find(b => b.id === board.coverArtboard) ?? board.artboards[0] ?? null;
}

/** Hard cap on simultaneous full scripted/interactive iframes in Slides Board mode. */
export const MAX_SLIDES_BOARD_LIVE_IFRAMES = 12;

/** Hard cap on simultaneous script-less static slide preview iframes in Slides Board mode. */
export const MAX_SLIDES_BOARD_PREVIEW_IFRAMES = 64;

/** Zoom level at or above which visible slides promote to full interactive iframes even without explicit selection. */
export const SLIDES_BOARD_INTERACTIVE_ZOOM = 0.22;

export type SlidesBoardRenderTiers = Readonly<{
  /** Slides mounted with full scripted iframes (`sandbox={sandbox}`, ArtifactBridge, WebGL shaders). */
  liveIds: ReadonlySet<string>;
  /** Visible slides mounted with lightweight script-less static iframes (`sandbox=""`, zero JS/WebGL/bridge). */
  previewIds: ReadonlySet<string>;
}>;

/**
 * Partitions visible Slides Board artboards into two bounded rendering tiers so normal and large decks
 * (e.g. 38–64 slides zoomed out to overview) render every visible slide cleanly as its real compiled HTML/CSS
 * instead of stalling on generic SVG skeleton cards, while 100–300+ slide decks remain strictly bounded.
 */
export function selectSlidesBoardRenderTiers(params: Readonly<{
  boards: readonly BoardArtboard[];
  camera: Readonly<{ x: number; y: number; zoom: number }>;
  viewport: Readonly<{ width: number; height: number }>;
  editingBoardId?: string | null;
  draggingIds?: ReadonlySet<string> | null;
  selectedIds?: ReadonlySet<string> | null;
  interactiveMode?: boolean;
  maxLive?: number;
  maxPreview?: number;
}>): SlidesBoardRenderTiers {
  const maxLive = Math.max(1, params.maxLive ?? MAX_SLIDES_BOARD_LIVE_IFRAMES);
  const maxPreview = Math.max(0, params.maxPreview ?? MAX_SLIDES_BOARD_PREVIEW_IFRAMES);
  const live = new Set<string>();
  const addLive = (id: string | null | undefined) => {
    if (id && live.size < maxLive) live.add(id);
  };

  addLive(params.editingBoardId);
  if (params.draggingIds) {
    for (const id of params.draggingIds) addLive(id);
  }
  if (params.selectedIds) {
    for (const id of params.selectedIds) addLive(id);
  }

  const centerX = params.camera.x + (params.viewport.width / Math.max(0.05, params.camera.zoom)) / 2;
  const centerY = params.camera.y + (params.viewport.height / Math.max(0.05, params.camera.zoom)) / 2;
  const visible = params.boards
    .filter(b => !live.has(b.id) && isArtboardVisible(b, params.camera, params.viewport))
    .sort((a, b) => {
      const da = Math.hypot((a.x + a.width / 2) - centerX, (a.y + a.height / 2) - centerY);
      const db = Math.hypot((b.x + b.width / 2) - centerX, (b.y + b.height / 2) - centerY);
      return da - db;
    });

  const promoteVisibleToLive = Boolean(params.interactiveMode) || params.camera.zoom >= SLIDES_BOARD_INTERACTIVE_ZOOM;
  const preview = new Set<string>();
  for (const b of visible) {
    if (promoteVisibleToLive && live.size < maxLive) {
      live.add(b.id);
    } else if (preview.size < maxPreview) {
      preview.add(b.id);
    } else {
      break;
    }
  }

  return { liveIds: live, previewIds: preview };
}
