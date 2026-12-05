import type { ArtboardMove } from "./boardLayout";
import type { BoardArtboard, BoardManifest } from "./boardModel";

/** Host bridge passed to a `StageHostAdapter` so artifact-type stage actions stay decoupled from `ArtifactTab`. */
export type StageAdapterContext = Readonly<{
  board: BoardManifest;
  invokeOperation: (operation: string, input: Record<string, unknown>, expectedRevision?: string) => Promise<unknown>;
  getRevision: () => string;
  setActivePage: (pageId: string) => void;
  setSelection: (ids: readonly string[]) => void;
  startEditArtboard: (artboard: BoardArtboard) => void;
  discardEditArtboard: () => void;
  editingBoardId: string | null;
  setPendingEditBoardId: (boardId: string | null) => void;
  optimisticMoveArtboards: (moves: readonly ArtboardMove[]) => void;
  reloadBoard?: () => Promise<void>;
  reportError?: (message: string) => void;
  /** Opens a file picker and imports the chosen media file into `assets/`, or returns canceled/failed. */
  pickAndImportAsset?: (kind: "image" | "video") => Promise<Readonly<{ status: "ok"; path: string } | { status: "canceled" | "failed" }>>;
}>;

/** Dry-run preview of applying spatial storyboard coordinates to canonical deck slide order. */
export type BoardOrderPreview = Readonly<{
  changedCount: number;
  beforeOrder: readonly string[];
  afterOrder: readonly string[];
  revision: string;
}>;

/** Concrete bound actions exposed to `StageNavigatorRail` and `ArtboardCanvas` by an artifact type's stage adapter. */
export type StageAdapterActions = Readonly<{
  // Tree-mode (design-system) actions
  onEditArtboard?: (board: BoardArtboard) => void;
  onAddPage?: (name: string) => Promise<void>;
  onRenamePage?: (pageId: string, nextName: string) => Promise<void>;
  canDeletePage?: (pageId: string) => boolean;
  onDeletePage?: (pageId: string) => Promise<void>;
  onAddArtboard?: (pageId: string, title: string) => Promise<void>;
  onRenameArtboard?: (boardId: string, nextTitle: string) => Promise<void>;
  onDeleteArtboard?: (boardId: string) => Promise<void>;
  onReorderPages?: (pageIds: readonly string[]) => Promise<void>;
  onOrganizeArtboard?: (boardId: string, targetPageId: string, beforeBoardId?: string | null) => Promise<void>;
  onArtboardMove?: (moves: readonly ArtboardMove[], baseRevision?: string | null) => void;
  onArtboardResize?: (id: string, width: number, height: number, baseRevision?: string | null) => void;
  onStartEditBoard?: (board: BoardArtboard) => void;

  // Filmstrip-mode (slides) actions
  onAddSlide?: (afterSlideId?: string | null) => Promise<void>;
  onDuplicateSlide?: (slideId: string) => Promise<void>;
  onDuplicateSlides?: (slideIds: readonly string[]) => Promise<void>;
  onToggleSkipSlide?: (slide: BoardArtboard) => Promise<void>;
  onToggleExtractSlide?: (slide: BoardArtboard) => Promise<void>;
  onDeleteSlide?: (slideId: string) => Promise<void>;
  onDeleteSlides?: (slideIds: readonly string[]) => Promise<void>;
  onReorderSlide?: (slideId: string, beforeSlideId: string | null) => Promise<void>;
  onInsertBlock?: (slideId: string, kind: string) => Promise<void>;
  onPreviewApplyBoardOrder?: (orderedIds: readonly string[]) => Promise<BoardOrderPreview | null>;
  onConfirmApplyBoardOrder?: (orderedIds: readonly string[], expectedRevision: string) => Promise<boolean>;
}>;

/**
 * Per-artifact-type stage adapter separating `ArtifactTab` from type-specific operation names and capabilities.
 * Both `design-system` and `slides` register an adapter here so `ArtifactTab` contains zero `typeId === "..."` branches.
 */
export type StageHostAdapter = Readonly<{
  typeId: string;
  /** Whether this type loads `generated/board.json` even when its editor panel is closed or absent. */
  loadsBoardManifest: boolean;
  /** Whether the tab header shows the isolated fullscreen Present button. */
  supportsPresent: boolean;
  /** Whether the focused stage docks a collapsible private speaker notes drawer below the canvas. */
  supportsSpeakerNotes: boolean;
  /** Whether Focus mode shows the floating quick-insert pill bar (`SlideInsertBar`). */
  supportsSlideInsertBar: boolean;
  /** Whether Grid mode renders the sectioned `SlideSorter` instead of the default canvas grid. */
  supportsSlideSorter: boolean;
  /** Whether artboards support inline WYSIWYG Markdown document editing inside the canvas. */
  supportsInlineDocEdit: boolean;
  /** Binds rail & canvas callbacks to the current host operation runner. */
  bindActions: (ctx: StageAdapterContext, editable: boolean) => StageAdapterActions;
}>;

const adapters = new Map<string, StageHostAdapter>();

/** Registers a stage host adapter for an artifact type ID. */
export function registerStageAdapter(adapter: StageHostAdapter): void {
  adapters.set(adapter.typeId, adapter);
}

/** Resolves the registered stage host adapter for an artifact type ID, or null when none is registered. */
export function resolveStageAdapter(typeId: string | null | undefined): StageHostAdapter | null {
  if (!typeId) return null;
  return adapters.get(typeId) ?? null;
}
