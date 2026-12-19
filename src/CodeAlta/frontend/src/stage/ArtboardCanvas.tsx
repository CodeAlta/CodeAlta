import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type Ref } from "react";
import { Alert, Button, ButtonGroup, Card, Divider, Intent, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { ArtifactBridge, originOfView, pageOfPath, type ArtifactPick, type ArtifactPreviewPatch, type ArtifactThreadClick } from "../artifacts/artifactBridge";
import { threadMarks } from "../artifacts/ArtifactComments";
import type { ArtifactThread } from "../artifacts/artifactHost";
import type { MarkdownLinkScope } from "../markdownLinks";
import { MarkdownEditor, type MarkdownEditorHandle } from "../markdownEditor/MarkdownEditor";
import {
  alignArtboards,
  autoArrangeArtboards,
  computeSnapDrag,
  distributeArtboards,
  intersectingArtboards,
  type AlignKind,
  type ArtboardMove,
  type DistributeAxis,
  type SnapGuide,
} from "./boardLayout";
import {
  boundsOfArtboards,
  isArtboardVisible,
  MAX_SLIDES_BOARD_LIVE_IFRAMES,
  MAX_SLIDES_BOARD_PREVIEW_IFRAMES,
  resolveFocusedArtboard,
  selectSlidesBoardRenderTiers,
  type BoardArtboard,
  type BoardManifest,
  type StageTool,
  type StageViewMode,
} from "./boardModel";
import { buildSlideThumbnailSvgDataUri } from "./SlideThumbnailCache";
import type { BoardOrderPreview } from "./stageAdapter";

export { MAX_SLIDES_BOARD_LIVE_IFRAMES, MAX_SLIDES_BOARD_PREVIEW_IFRAMES };
import { screenToWorld, useCanvasCamera } from "./useCanvasCamera";

export type ArtboardCanvasProps = Readonly<{
  board: BoardManifest;
  viewPrefix: string;
  viewToken: string;
  viewUrl: string;
  title: string;
  sandbox: string;
  theme: "light" | "dark";
  activePage: string;
  viewMode: StageViewMode;
  tool: StageTool;
  selection: readonly string[];
  focusedBoardId?: string | null;
  onFocusedBoardHint?: (boardId: string) => void;
  onToolChange: (tool: StageTool) => void;
  onViewModeChange: (mode: StageViewMode) => void;
  onActivePageChange: (pageId: string) => void;
  onSelect: (ids: readonly string[]) => void;
  onArtboardResizeStart?: () => void;
  onArtboardResize?: (id: string, width: number, height: number) => void;
  onArtboardMoveStart?: () => void;
  onArtboardMove?: (moves: readonly ArtboardMove[]) => void;
  onPreviewApplyBoardOrder?: (orderedIds: readonly string[]) => Promise<BoardOrderPreview | null>;
  onConfirmApplyBoardOrder?: (orderedIds: readonly string[], expectedRevision: string) => Promise<boolean>;
  onRegisterPreviewForwarder?: (fn: ((patch: ArtifactPreviewPatch) => void) | null) => void;
  /** Inline commenting state wired from ArtifactTab so pointing & pin badges work on every artboard. */
  commenting?: boolean;
  pointing?: boolean;
  pickSeq?: number;
  threads?: readonly ArtifactThread[] | null;
  onCommentPick?: (pick: ArtifactPick | null, iframe: HTMLIFrameElement | null, artboard: BoardArtboard | null, headerRect?: DOMRect | null) => void;
  onThreadPinClick?: (hit: ArtifactThreadClick, iframe: HTMLIFrameElement | null, artboard: BoardArtboard | null, headerRect?: DOMRect | null) => void;
  /** Inline WYSIWYG Markdown editing state for Markdown-backed artboards. */
  editingBoardId?: string | null;
  editingMarkdown?: string;
  editingLoaded?: boolean;
  editingDirty?: boolean;
  editingSaving?: boolean;
  editingLoading?: boolean;
  editingError?: string | null;
  editingSourceLabel?: string | null;
  editingLinkScope?: MarkdownLinkScope | null;
  onOpenFullSource?: () => void;
  artboardEditorRef?: Ref<MarkdownEditorHandle>;
  onStartEditBoard?: (artboard: BoardArtboard) => void;
  onChangeEditMarkdown?: (next: string) => void;
  onSaveEditBoard?: () => void;
  onDiscardEditBoard?: () => void;
  onExitEditBoard?: () => void;
  /** Steps to the next (+1) or previous (-1) slide in Focus view on mousewheel navigation. */
  onStepSlide?: (delta: 1 | -1) => void;
  /** Fired once the focused artboard iframe finishes loading its document. */
  onFocusedLoad?: (frame: HTMLIFrameElement) => void;
}>;

/** Returns true when a keyboard event originated inside an editable or text-entry control (including prompt editors and buttons for Space). */
export function isEditableStageTarget(target: EventTarget | null, code?: string): boolean {
  if (!(target instanceof Element)) return false;
  if (target instanceof HTMLElement && target.isContentEditable) return true;
  if (target.closest("input, textarea, select, [contenteditable]:not([contenteditable='false']), [role='textbox'], .prompt-surface, .cm-editor")) {
    return true;
  }
  // Do not hijack Space when a toolbar/control button has keyboard focus.
  if (code === "Space" && target.closest("button, a, [role='button']")) return true;
  return false;
}

/**
 * Host-owned spatial Artboard Stage (`Board | Focused | Grid`):
 * - Continuous pan/zoom camera with per-page memory
 * - Hand tool (`H`), middle-mouse drag, temporary `Space+drag`, cursor-anchored `Ctrl+wheel` / pinch (`e.preventDefault()`)
 * - Standard shortcuts: `Shift+1` Fit All, `Shift+2` Fit Selection, `Ctrl/Cmd+0` 100%, `V` Select, `H` Hand
 * - Mode-aware transparent iframe pointer shield preventing iframe gesture trapping
 * - Off-screen viewport culling for smooth 60fps navigation across 12+ artboards
 */
export function ArtboardCanvas({
  board,
  viewPrefix,
  viewToken,
  viewUrl,
  title,
  sandbox,
  theme,
  activePage,
  viewMode,
  tool,
  selection,
  focusedBoardId = null,
  onFocusedBoardHint,
  onToolChange,
  onViewModeChange,
  onActivePageChange,
  onSelect,
  onArtboardResizeStart,
  onArtboardResize,
  onArtboardMoveStart,
  onArtboardMove,
  onPreviewApplyBoardOrder,
  onConfirmApplyBoardOrder,
  onRegisterPreviewForwarder,
  commenting = false,
  pointing = false,
  pickSeq = 0,
  threads = null,
  onCommentPick,
  onThreadPinClick,
  editingBoardId = null,
  editingMarkdown = "",
  editingLoaded = false,
  editingDirty = false,
  editingSaving = false,
  editingLoading = false,
  editingError = null,
  editingSourceLabel = null,
  editingLinkScope = null,
  onOpenFullSource,
  artboardEditorRef,
  onStartEditBoard,
  onChangeEditMarkdown,
  onSaveEditBoard,
  onDiscardEditBoard,
  onExitEditBoard,
  onStepSlide,
  onFocusedLoad,
}: ArtboardCanvasProps) {
  const stageRef = useRef<HTMLDivElement>(null);
  const [viewport, setViewport] = useState({ width: 0, height: 0 });
  const { camera, cameraRef, panBy, zoomByFactor, fitBounds, resetZoom, rememberPage, restorePage } = useCanvasCamera();
  const [spacePanning, setSpacePanning] = useState(false);
  const [boardOrderPreview, setBoardOrderPreview] = useState<BoardOrderPreview | null>(null);
  const [applyingOrder, setApplyingOrder] = useState(false);
  const [panning, setPanning] = useState(false);
  const panStart = useRef<{ x: number; y: number } | null>(null);
  const prevPageRef = useRef<string>(activePage);
  const [resizing, setResizing] = useState<{ id: string; width: number; height: number } | null>(null);
  const [dragging, setDragging] = useState<{ ids: ReadonlySet<string>; dx: number; dy: number; guides: readonly SnapGuide[] } | null>(null);
  const [marquee, setMarquee] = useState<{ startX: number; startY: number; curX: number; curY: number } | null>(null);
  const userInteractedRef = useRef(false);
  const suppressClickRef = useRef(false);

  // Per-artboard iframe refs & ArtifactBridge connections for live preview patching and element selection!
  // Ref callbacks are cached per key so ordinary React re-renders (selecting, zooming, panning) never detach/stop live bridges.
  const frameMapRef = useRef(new Map<string, HTMLIFrameElement>());
  const bridgeMapRef = useRef(new Map<string, ArtifactBridge>());
  const bridgePageMapRef = useRef(new Map<string, string>());
  const refCallbacksRef = useRef(new Map<string, (el: HTMLIFrameElement | null) => void>());
  const getFrameRef = useCallback((id: string) => {
    let cb = refCallbacksRef.current.get(id);
    if (!cb) {
      cb = (el: HTMLIFrameElement | null) => {
        if (el) {
          frameMapRef.current.set(id, el);
        } else {
          frameMapRef.current.delete(id);
          bridgeMapRef.current.get(id)?.stop();
          bridgeMapRef.current.delete(id);
          bridgePageMapRef.current.delete(id);
        }
      };
      refCallbacksRef.current.set(id, cb);
    }
    return cb;
  }, []);

  const pageBoards = useMemo(() => board.artboards.filter(b => b.page === activePage), [board.artboards, activePage]);
  const pageSections = useMemo(() => board.sections.filter(s => s.page === activePage), [board.sections, activePage]);

  const selectedBoardIds = useMemo(
    () => selection.filter(s => s.startsWith("board:")).map(s => s.slice("board:".length)),
    [selection],
  );
  const selectedNodeIds = useMemo(
    () => selection.filter(s => !s.startsWith("board:")),
    [selection],
  );
  const selectedNodeIdsRef = useRef(selectedNodeIds);
  selectedNodeIdsRef.current = selectedNodeIds;
  const onStepSlideRef = useRef(onStepSlide);
  onStepSlideRef.current = onStepSlide;
  const wheelStepRef = useRef({ lastAt: 0 });
  const stepByWheel = useCallback((deltaY: number) => {
    if (!onStepSlideRef.current || Math.abs(deltaY) < 4) return;
    const now = performance.now();
    if (now - wheelStepRef.current.lastAt < 240) return;
    wheelStepRef.current.lastAt = now;
    onStepSlideRef.current(deltaY > 0 ? 1 : -1);
  }, []);
  const selectedBoardIdSet = useMemo(() => new Set(selectedBoardIds), [selectedBoardIds]);
  const selectedBoardId = selectedBoardIds[0] ?? null;
  const selectedBoardIdRef = useRef(selectedBoardId);
  selectedBoardIdRef.current = selectedBoardId;
  const selectedPageBoards = useMemo(
    () => pageBoards.filter(b => selectedBoardIdSet.has(b.id)),
    [pageBoards, selectedBoardIdSet],
  );

  const selectArtboard = useCallback((id: string, additive: boolean) => {
    if (!additive) {
      onSelect([`board:${id}`]);
      return;
    }
    const next = selectedBoardIdSet.has(id)
      ? selectedBoardIds.filter(existing => existing !== id)
      : [...selectedBoardIds, id];
    onSelect(next.map(existing => `board:${existing}`));
  }, [onSelect, selectedBoardIdSet, selectedBoardIds]);

  const [lastFocusedBoardId, setLastFocusedBoardId] = useState<string | null>(selectedBoardId);
  useEffect(() => {
    if (selectedBoardId) setLastFocusedBoardId(selectedBoardId);
  }, [selectedBoardId]);
  const focusedBoard = useMemo(
    () => resolveFocusedArtboard(board, activePage, selectedBoardId, editingBoardId, focusedBoardId ?? lastFocusedBoardId),
    [board, activePage, selectedBoardId, editingBoardId, focusedBoardId, lastFocusedBoardId],
  );
  useEffect(() => {
    if (viewMode === "focused" && focusedBoard && focusedBoard.id !== lastFocusedBoardId) {
      setLastFocusedBoardId(focusedBoard.id);
    }
  }, [viewMode, focusedBoard, lastFocusedBoardId]);

  // Measure viewport box for fit-all & off-screen culling.
  useEffect(() => {
    const el = stageRef.current;
    if (!el) return;
    const measure = () => {
      const nextW = el.clientWidth;
      const nextH = el.clientHeight;
      setViewport(prev => (prev.width === nextW && prev.height === nextH ? prev : { width: nextW, height: nextH }));
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    return () => observer.disconnect();
  }, [viewMode]);

  const fitAll = useCallback(() => {
    const bounds = boundsOfArtboards(pageBoards);
    if (bounds && viewport.width > 0 && viewport.height > 0) fitBounds(bounds, viewport.width, viewport.height, 28, 1.0);
  }, [pageBoards, viewport.width, viewport.height, fitBounds]);

  const fitSelection = useCallback(() => {
    const target = selectedPageBoards.length > 0 ? selectedPageBoards : pageBoards;
    const bounds = boundsOfArtboards(target);
    if (bounds && viewport.width > 0 && viewport.height > 0) fitBounds(bounds, viewport.width, viewport.height, 36, 2.0);
  }, [selectedPageBoards, pageBoards, viewport.width, viewport.height, fitBounds]);

  const applyMoves = useCallback((moves: readonly ArtboardMove[]) => {
    if (!onArtboardMove || moves.length === 0) return;
    onArtboardMoveStart?.();
    onArtboardMove(moves);
  }, [onArtboardMove, onArtboardMoveStart]);

  const handleAlign = useCallback((kind: AlignKind) => {
    applyMoves(alignArtboards(selectedPageBoards, kind));
  }, [selectedPageBoards, applyMoves]);

  const handleDistribute = useCallback((axis: DistributeAxis) => {
    applyMoves(distributeArtboards(selectedPageBoards, axis));
  }, [selectedPageBoards, applyMoves]);

  const handleAutoArrange = useCallback((targetBoards?: readonly BoardArtboard[]) => {
    const targets = targetBoards ?? (selectedPageBoards.length >= 2 ? selectedPageBoards : pageBoards);
    if (targets.length === 0) return;
    const arrangingSubset = targets.length < pageBoards.length;
    const originX = arrangingSubset ? Math.min(...targets.map(b => b.x)) : 0;
    const originY = arrangingSubset ? Math.min(...targets.map(b => b.y)) : 0;
    const moves = autoArrangeArtboards(targets, { originX, originY });
    if (moves.length > 0) {
      applyMoves(moves);
      if (!arrangingSubset && viewport.width > 0 && viewport.height > 0) {
        const moveMap = new Map(moves.map(m => [m.id, m] as const));
        const nextBoards = pageBoards.map(b => {
          const moved = moveMap.get(b.id);
          return moved ? { ...b, x: moved.x, y: moved.y } : b;
        });
        const bounds = boundsOfArtboards(nextBoards);
        if (bounds) fitBounds(bounds, viewport.width, viewport.height, 28, 1.0);
      }
    }
  }, [selectedPageBoards, pageBoards, applyMoves, viewport.width, viewport.height, fitBounds]);

  // When entering inline Edit mode on a zoomed-out Board canvas, auto-zoom to frame that artboard legibly.
  const lastFittedEditIdRef = useRef<string | null>(null);
  useEffect(() => {
    if (!editingBoardId) {
      lastFittedEditIdRef.current = null;
      return;
    }
    if (viewMode !== "board" || lastFittedEditIdRef.current === editingBoardId) return;
    if (viewport.width <= 120 || viewport.height <= 120) return;
    const target = board.artboards.find(b => b.id === editingBoardId);
    if (!target) return;
    lastFittedEditIdRef.current = editingBoardId;
    if (cameraRef.current.zoom < 0.85) {
      const bounds = boundsOfArtboards([target]);
      if (bounds) {
        userInteractedRef.current = true;
        fitBounds(bounds, viewport.width, viewport.height, 24, 1.0);
      }
    }
  }, [editingBoardId, viewMode, board.artboards, viewport.width, viewport.height, fitBounds, cameraRef]);

  // Save/restore per-page camera when switching pages, or auto-fit once viewport measures (and keep refitting until user pans/zooms).
  const fittedPagesRef = useRef(new Set<string>());
  useEffect(() => {
    if (prevPageRef.current !== activePage) {
      rememberPage(prevPageRef.current);
      prevPageRef.current = activePage;
      userInteractedRef.current = false;
      if (restorePage(activePage)) return;
    }
    if (viewMode === "board" && viewport.width > 120 && viewport.height > 120 && pageBoards.length > 0) {
      if (!fittedPagesRef.current.has(activePage) || !userInteractedRef.current) {
        fittedPagesRef.current.add(activePage);
        fitAll();
      }
    }
  }, [activePage, viewMode, viewport.width, viewport.height, pageBoards.length, rememberPage, restorePage, fitAll]);

  // Connect ArtifactBridge message ports from artboard iframes so live preview patches & data-alta-id clicks work in Board View too!
  const themeRef = useRef(theme);
  themeRef.current = theme;
  const selectRef = useRef(onSelect);
  selectRef.current = onSelect;
  const focusHintRef = useRef(onFocusedBoardHint);
  focusHintRef.current = onFocusedBoardHint;
  const boardRef = useRef(board);
  boardRef.current = board;
  const focusedBoardRef = useRef(focusedBoard);
  focusedBoardRef.current = focusedBoard;
  const commentingRef = useRef(commenting);
  commentingRef.current = commenting;
  const pointingRef = useRef(pointing);
  pointingRef.current = pointing;
  const threadsRef = useRef(threads);
  threadsRef.current = threads;
  const commentPickRef = useRef(onCommentPick);
  commentPickRef.current = onCommentPick;
  const threadPinClickRef = useRef(onThreadPinClick);
  threadPinClickRef.current = onThreadPinClick;

  const pageForBridge = useCallback((id: string): string => {
    const known = bridgePageMapRef.current.get(id);
    if (known) return known;
    if (id === "__focused__") return focusedBoardRef.current?.file ?? "index.html";
    return boardRef.current.artboards.find(b => b.id === id)?.file ?? "index.html";
  }, []);

  const syncBridgeMarks = useCallback((id: string, bridge: ArtifactBridge) => {
    const list = commentingRef.current && threadsRef.current ? threadMarks(threadsRef.current, pageForBridge(id)) : [];
    bridge.markThreads(list);
  }, [pageForBridge]);

  const zoomAtStageRef = useRef<(deltaY: number, sx: number, sy: number) => void>(() => {});
  zoomAtStageRef.current = (deltaY, sx, sy) => {
    const factor = Math.exp(-deltaY * 0.0022);
    zoomByFactor(factor, sx, sy);
  };

  useLayoutEffect(() => {
    const origin = originOfView(viewPrefix);
    const onMessage = (event: MessageEvent) => {
      if (event.origin !== origin || !event.ports?.[0]) return;
      for (const [id, iframe] of frameMapRef.current) {
        if (iframe.contentWindow !== event.source) continue;
        bridgeMapRef.current.get(id)?.stop();
        const resolveArtboard = () => id === "__focused__"
          ? focusedBoardRef.current
          : (boardRef.current.artboards.find(b => b.id === id) ?? null);
        const bridge = new ArtifactBridge({
          theme: () => themeRef.current,
          proposeLink: () => false,
          onDocument: path => {
            bridgePageMapRef.current.set(id, pageOfPath(path));
            syncBridgeMarks(id, bridge);
          },
          onLoaded: () => {
            syncBridgeMarks(id, bridge);
            if (pointingRef.current) bridge.pickMode(true);
            const targetBoardId = id === "__focused__" ? focusedBoardRef.current?.id : id;
            const curNodes = selectedNodeIdsRef.current;
            if (curNodes.length > 0 && (!selectedBoardIdRef.current || targetBoardId === selectedBoardIdRef.current)) {
              bridge.select(curNodes);
            }
          },
          onError: () => undefined,
          onFocus: () => undefined,
          scrollOf: () => null,
          onScroll: () => undefined,
          onPick: pick => commentPickRef.current?.(pick, iframe, resolveArtboard()),
          onThreadClick: hit => threadPinClickRef.current?.(hit, iframe, resolveArtboard()),
          onSelection: ids => {
            // connect() clears the new document's selection before the bridge is registered.
            // Only a selection from a connected frame should change the chosen artboard.
            if (bridgeMapRef.current.get(id) !== bridge) return;
            const ownerBoardId = id === "__focused__" ? (focusedBoardRef.current?.id ?? null) : id;
            if (id !== "__focused__") {
              setLastFocusedBoardId(id);
              focusHintRef.current?.(id);
            }
            if (ids.length > 0) {
              const next = ownerBoardId && !ids.some(item => item.startsWith("board:"))
                ? [`board:${ownerBoardId}`, ...ids]
                : ids;
              selectRef.current(next);
            } else if (ownerBoardId) {
              selectRef.current([`board:${ownerBoardId}`]);
            }
          },
          onStageWheel: wheel => {
            if (wheel.ctrlKey || wheel.metaKey) {
              const stageBox = stageRef.current?.getBoundingClientRect();
              const frameBox = iframe.getBoundingClientRect();
              if (!stageBox) return;
              const sx = frameBox.left - stageBox.left + wheel.clientX * cameraRef.current.zoom;
              const sy = frameBox.top - stageBox.top + wheel.clientY * cameraRef.current.zoom;
              zoomAtStageRef.current(wheel.deltaY, sx, sy);
              return;
            }
            if (viewModeRef.current === "focused" && boardRef.current.railMode === "filmstrip") {
              stepByWheel(wheel.deltaY);
            }
          },
          onStageKey: key => { if (key.code === "Space") setSpacePanning(key.down); },
        });
        bridge.connect(event.data, event.ports[0]);
        bridgeMapRef.current.set(id, bridge);
        syncBridgeMarks(id, bridge);
        if (pointingRef.current) bridge.pickMode(true);
        break;
      }
    };
    window.addEventListener("message", onMessage);
    return () => {
      window.removeEventListener("message", onMessage);
      for (const b of bridgeMapRef.current.values()) b.stop();
      bridgeMapRef.current.clear();
      bridgePageMapRef.current.clear();
    };
  }, [viewPrefix, viewToken, cameraRef, syncBridgeMarks]);

  // Propagate point-to-comment mode across every mounted artboard iframe (both Board and Focus views).
  // `pickSeq` ensures re-arming after a comment submission/cancel always re-sends `pickMode(true)`.
  useEffect(() => {
    for (const bridge of bridgeMapRef.current.values()) bridge.pickMode(pointing);
  }, [pointing, pickSeq]);

  // Propagate open thread pin marks to every mounted artboard iframe whenever comments change.
  useEffect(() => {
    for (const [id, bridge] of bridgeMapRef.current) syncBridgeMarks(id, bridge);
  }, [commenting, threads, viewMode, activePage, focusedBoard?.id, syncBridgeMarks]);

  // Synchronize host-side element selection (e.g. picking a node in the right inspector) into the slide iframe overlay.
  useEffect(() => {
    for (const [id, bridge] of bridgeMapRef.current) {
      const targetBoardId = id === "__focused__" ? focusedBoard?.id : id;
      const matchesBoard = !selectedBoardId || targetBoardId === selectedBoardId;
      bridge.select(matchesBoard ? selectedNodeIds : []);
    }
  }, [selectedNodeIds, selectedBoardId, focusedBoard?.id, viewMode]);

  // Mousewheel over the focused slide area switches slides cleanly (PowerPoint behavior).
  useEffect(() => {
    const el = stageRef.current;
    if (!el || viewMode !== "focused" || board.railMode !== "filmstrip" || editingBoardId) return;
    const onWheel = (event: WheelEvent) => {
      if (event.ctrlKey || event.metaKey) return;
      if (event.target instanceof Element && event.target.closest(".stage-artboard-editor")) return;
      if (Math.abs(event.deltaY) < 4) return;
      event.preventDefault();
      stepByWheel(event.deltaY);
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [viewMode, board.railMode, editingBoardId, stepByWheel]);

  // Register live preview forwarder so Blueprint Inspector 60fps preview patches respect optional `targetBoardId` scoping!
  const focusedBoardIdRef = useRef<string | null>(null);
  focusedBoardIdRef.current = focusedBoard?.id ?? null;
  const viewModeRef = useRef(viewMode);
  viewModeRef.current = viewMode;
  useEffect(() => {
    onRegisterPreviewForwarder?.(patch => {
      if (patch.targetBoardId) {
        const targetBridge = viewModeRef.current === "focused"
          && (patch.targetBoardId === "__focused__" || patch.targetBoardId === focusedBoardIdRef.current)
          ? bridgeMapRef.current.get("__focused__")
          : bridgeMapRef.current.get(patch.targetBoardId);
        targetBridge?.previewPatch(patch);
        return;
      }
      for (const bridge of bridgeMapRef.current.values()) bridge.previewPatch(patch);
    });
    return () => onRegisterPreviewForwarder?.(null);
  }, [onRegisterPreviewForwarder]);

  // Propagate Desktop light/dark theme changes to mounted artboard iframes.
  useEffect(() => {
    for (const bridge of bridgeMapRef.current.values()) bridge.contextChanged();
  }, [theme]);

  // Reset Space-panning if the window loses focus while Space is held (never intercepts keys globally!).
  useEffect(() => {
    const resetSpace = () => setSpacePanning(false);
    window.addEventListener("blur", resetSpace);
    return () => window.removeEventListener("blur", resetSpace);
  }, []);

  // Scoped keyboard shortcuts handled strictly when focus is inside `.stage-board` (never steals Space/V/H/Ctrl+0 from chat prompt, terminal, or code editor).
  const onStageKeyDown = (event: React.KeyboardEvent<HTMLDivElement>) => {
    if (viewMode !== "board") return;
    if (isEditableStageTarget(event.target, event.code)) return;
    if (event.code === "Space" && !event.repeat) {
      event.preventDefault();
      setSpacePanning(true);
      return;
    }
    if (!event.ctrlKey && !event.metaKey && !event.altKey) {
      if (event.key === "v" || event.key === "V") { onToolChange("select"); return; }
      if (event.key === "h" || event.key === "H") { onToolChange("hand"); return; }
      if (event.key === "Escape" && selectedBoardIds.length > 0) { event.preventDefault(); onSelect([]); return; }
      if (event.shiftKey && (event.key === "!" || event.code === "Digit1")) { event.preventDefault(); fitAll(); return; }
      if (event.shiftKey && (event.key === "@" || event.code === "Digit2")) { event.preventDefault(); fitSelection(); return; }
      if (
        (event.key === "ArrowLeft" || event.key === "ArrowRight" || event.key === "ArrowUp" || event.key === "ArrowDown")
        && selectedPageBoards.length > 0
        && onArtboardMove
        && !editingBoardId
      ) {
        event.preventDefault();
        const step = event.shiftKey ? 16 : 4;
        const dx = event.key === "ArrowLeft" ? -step : event.key === "ArrowRight" ? step : 0;
        const dy = event.key === "ArrowUp" ? -step : event.key === "ArrowDown" ? step : 0;
        applyMoves(selectedPageBoards.map(b => ({ id: b.id, x: Math.round(b.x + dx), y: Math.round(b.y + dy) })));
        return;
      }
    }
    if (event.ctrlKey || event.metaKey) {
      if (event.key.toLowerCase() === "a" && !event.shiftKey && !event.altKey && pageBoards.length > 0) {
        event.preventDefault();
        onSelect(pageBoards.map(b => `board:${b.id}`));
        return;
      }
      if (event.key === "0") { event.preventDefault(); userInteractedRef.current = true; resetZoom(viewport.width, viewport.height); return; }
      if (event.key === "=" || event.key === "+") { event.preventDefault(); userInteractedRef.current = true; zoomByFactor(1.2, viewport.width / 2, viewport.height / 2); return; }
      if (event.key === "-") { event.preventDefault(); userInteractedRef.current = true; zoomByFactor(1 / 1.2, viewport.width / 2, viewport.height / 2); return; }
    }
  };

  const onStageKeyUp = (event: React.KeyboardEvent<HTMLDivElement>) => {
    if (event.code === "Space") setSpacePanning(false);
  };

  // Non-passive wheel listener so Ctrl+wheel / trackpad pinch calls e.preventDefault() and NEVER triggers browser page zoom!
  useEffect(() => {
    const el = stageRef.current;
    if (!el || viewMode !== "board") return;
    const onWheel = (event: WheelEvent) => {
      // Allow native scrolling inside an inline WYSIWYG Markdown editor without hijacking canvas pan/zoom.
      if (event.target instanceof Element && event.target.closest(".stage-artboard-editor")) {
        return;
      }
      const rect = el.getBoundingClientRect();
      userInteractedRef.current = true;
      if (event.ctrlKey || event.metaKey) {
        event.preventDefault();
        const factor = Math.exp(-event.deltaY * 0.0025);
        zoomByFactor(factor, event.clientX - rect.left, event.clientY - rect.top);
      } else {
        event.preventDefault();
        const dx = event.shiftKey ? -event.deltaY : -event.deltaX;
        const dy = event.shiftKey ? 0 : -event.deltaY;
        panBy(dx, dy);
      }
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [viewMode, zoomByFactor, panBy]);

  const effectiveHand = tool === "hand" || spacePanning;
  const shieldActive = effectiveHand || panning || resizing !== null || dragging !== null || marquee !== null || (tool === "select" && !pointing);

  const marqueeCleanupRef = useRef<(() => void) | null>(null);
  const dragCleanupRef = useRef<(() => void) | null>(null);
  const resizeCleanupRef = useRef<(() => void) | null>(null);
  // Changing views keeps the canvas mounted, but ends any gesture started in the old view.
  useLayoutEffect(() => () => {
    marqueeCleanupRef.current?.();
    dragCleanupRef.current?.();
    resizeCleanupRef.current?.();
    suppressClickRef.current = false;
    panStart.current = null;
    setPanning(false);
    setSpacePanning(false);
  }, [viewMode]);

  const startMarquee = (event: React.PointerEvent<HTMLDivElement>) => {
    const stageEl = stageRef.current;
    if (!stageEl) return;
    marqueeCleanupRef.current?.();
    const pointerId = event.pointerId;
    const rect = stageEl.getBoundingClientRect();
    const startClientX = event.clientX;
    const startClientY = event.clientY;
    const startWorld = screenToWorld(cameraRef.current, startClientX - rect.left, startClientY - rect.top);
    const additive = event.shiftKey;
    const baseSelection = additive ? [...selectedBoardIds] : [];
    const boardsSnapshot = pageBoards;
    let dragged = false;

    const cleanup = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
      window.removeEventListener("pointercancel", onCancel);
      marqueeCleanupRef.current = null;
      setMarquee(null);
    };
    const onMove = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      if (!dragged && Math.hypot(e.clientX - startClientX, e.clientY - startClientY) < 4) return;
      dragged = true;
      const curRect = stageEl.getBoundingClientRect();
      const curWorld = screenToWorld(cameraRef.current, e.clientX - curRect.left, e.clientY - curRect.top);
      setMarquee({ startX: startWorld.x, startY: startWorld.y, curX: curWorld.x, curY: curWorld.y });
      const hits = intersectingArtboards(boardsSnapshot, {
        minX: startWorld.x,
        minY: startWorld.y,
        maxX: curWorld.x,
        maxY: curWorld.y,
      });
      const merged = additive ? Array.from(new Set([...baseSelection, ...hits])) : hits;
      onSelect(merged.map(id => `board:${id}`));
    };
    const onUp = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      cleanup();
      if (!dragged && !additive) onSelect([]);
    };
    const onCancel = () => { cleanup(); };
    marqueeCleanupRef.current = cleanup;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    window.addEventListener("pointercancel", onCancel);
  };

  const startArtboardDrag = (artboard: BoardArtboard, event: React.PointerEvent) => {
    if (event.button !== 0 || effectiveHand || pointing || !onArtboardMove || editingBoardId === artboard.id) return;
    if (event.target instanceof Element && event.target.closest("button, input, textarea, select, a")) return;
    event.stopPropagation();
    stageRef.current?.focus({ preventScroll: true });
    dragCleanupRef.current?.();
    suppressClickRef.current = false;

    const pointerId = event.pointerId;
    const startX = event.clientX;
    const startY = event.clientY;
    const additive = event.shiftKey;
    const alreadySelected = selectedBoardIdSet.has(artboard.id);

    if (!additive && !alreadySelected) {
      onSelect([`board:${artboard.id}`]);
    }

    const movingBoards: readonly BoardArtboard[] =
      !additive && alreadySelected
        ? selectedPageBoards
        : additive && !alreadySelected
          ? [...selectedPageBoards, artboard]
          : [artboard];
    const movingIdSet = new Set(movingBoards.map(b => b.id));
    const staticBoards = pageBoards.filter(b => !movingIdSet.has(b.id));

    let moved = false;
    let latestDx = 0;
    let latestDy = 0;

    const cleanup = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
      window.removeEventListener("pointercancel", onCancel);
      dragCleanupRef.current = null;
      setDragging(null);
    };
    const onMove = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      if (!moved && Math.hypot(e.clientX - startX, e.clientY - startY) < 4) return;
      if (!moved) {
        moved = true;
        suppressClickRef.current = true;
        userInteractedRef.current = true;
        onArtboardMoveStart?.();
        if (additive && !alreadySelected) {
          onSelect(movingBoards.map(b => `board:${b.id}`));
        }
      }
      const z = cameraRef.current.zoom;
      const rawDx = (e.clientX - startX) / z;
      const rawDy = (e.clientY - startY) / z;
      const threshold = e.altKey ? 0 : 10 / Math.max(0.25, z);
      const snapped = computeSnapDrag(movingBoards, staticBoards, rawDx, rawDy, threshold);
      latestDx = snapped.dx;
      latestDy = snapped.dy;
      setDragging({ ids: movingIdSet, dx: snapped.dx, dy: snapped.dy, guides: snapped.guides });
    };
    const onUp = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      cleanup();
      if (moved) {
        if (latestDx !== 0 || latestDy !== 0) {
          onArtboardMove(movingBoards.map(b => ({ id: b.id, x: Math.round(b.x + latestDx), y: Math.round(b.y + latestDy) })));
        }
        window.setTimeout(() => { suppressClickRef.current = false; }, 0);
      }
    };
    const onCancel = () => {
      cleanup();
      suppressClickRef.current = false;
    };
    dragCleanupRef.current = cleanup;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    window.addEventListener("pointercancel", onCancel);
  };

  const onStagePointerDown = (event: React.PointerEvent<HTMLDivElement>) => {
    if (viewMode !== "board") return;
    // Focus the spatial stage when clicking/dragging on the canvas so Space/V/H/Shift+1 shortcuts activate locally.
    if (!(event.target instanceof Element && event.target.closest("button, input, textarea, select, a"))) {
      stageRef.current?.focus({ preventScroll: true });
    }
    if (event.target instanceof Element && event.target.closest(".stage-artboard-editor")) {
      return;
    }
    if (event.button === 1 || (event.button === 0 && effectiveHand)) {
      event.preventDefault();
      event.currentTarget.setPointerCapture(event.pointerId);
      userInteractedRef.current = true;
      setPanning(true);
      panStart.current = { x: event.clientX, y: event.clientY };
    } else if (
      event.button === 0
      && !pointing
      && (event.target === event.currentTarget || (event.target instanceof Element && event.target.classList.contains("stage-world")))
    ) {
      if (tool === "select") {
        event.preventDefault();
        startMarquee(event);
      } else {
        onSelect([]);
      }
    }
  };

  const onStagePointerMove = (event: React.PointerEvent<HTMLDivElement>) => {
    if (!panning || !panStart.current) return;
    const dx = event.clientX - panStart.current.x;
    const dy = event.clientY - panStart.current.y;
    panStart.current = { x: event.clientX, y: event.clientY };
    panBy(dx, dy);
  };

  const onStagePointerUp = (event: React.PointerEvent<HTMLDivElement>) => {
    if (!panning) return;
    try { event.currentTarget.releasePointerCapture(event.pointerId); } catch { /* ignore */ }
    setPanning(false);
    panStart.current = null;
  };

  const startResize = (artboard: BoardArtboard, event: React.PointerEvent) => {
    event.stopPropagation();
    event.preventDefault();
    resizeCleanupRef.current?.();
    const pointerId = event.pointerId;
    const target = event.currentTarget as HTMLElement;
    try { target.setPointerCapture(pointerId); } catch { /* ignore */ }
    onArtboardResizeStart?.();
    const startX = event.clientX;
    const startY = event.clientY;
    const startW = artboard.width;
    const startH = artboard.height;
    let latestW = startW;
    let latestH = startH;
    setResizing({ id: artboard.id, width: startW, height: startH });

    const cleanup = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
      window.removeEventListener("pointercancel", onCancel);
      target.removeEventListener("lostpointercapture", onCancel);
      try { if (target.hasPointerCapture(pointerId)) target.releasePointerCapture(pointerId); } catch { /* ignore */ }
      resizeCleanupRef.current = null;
      setResizing(null);
    };
    const onMove = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      const z = cameraRef.current.zoom;
      latestW = Math.max(320, Math.min(4096, Math.round(startW + (e.clientX - startX) / z)));
      latestH = Math.max(240, Math.min(16384, Math.round(startH + (e.clientY - startY) / z)));
      setResizing({ id: artboard.id, width: latestW, height: latestH });
    };
    const onUp = (e: PointerEvent) => {
      if (e.pointerId !== pointerId) return;
      cleanup();
      if (latestW !== startW || latestH !== startH) onArtboardResize?.(artboard.id, latestW, latestH);
    };
    const onCancel = () => { cleanup(); };
    resizeCleanupRef.current = cleanup;
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    window.addEventListener("pointercancel", onCancel);
    target.addEventListener("lostpointercapture", onCancel);
  };

  const requestApplyBoardOrder = useCallback(async () => {
    if (!onPreviewApplyBoardOrder) return;
    // Derive spatial reading order (top-to-bottom row buckets, then left-to-right) from selected boards (if >= 2) or all page boards.
    const source = selectedPageBoards.length >= 2 ? selectedPageBoards : pageBoards;
    const rowBucket = 540;
    const orderedIds = [...source]
      .sort((a, b) => {
        const ra = Math.round(a.y / rowBucket);
        const rb = Math.round(b.y / rowBucket);
        return ra !== rb ? ra - rb : a.x - b.x;
      })
      .map(b => b.id);
    const preview = await onPreviewApplyBoardOrder(orderedIds);
    if (preview) setBoardOrderPreview(preview);
  }, [onPreviewApplyBoardOrder, selectedPageBoards, pageBoards]);

  const confirmApplyBoardOrder = useCallback(async () => {
    if (!boardOrderPreview || !onConfirmApplyBoardOrder || applyingOrder) return;
    setApplyingOrder(true);
    try {
      await onConfirmApplyBoardOrder(boardOrderPreview.afterOrder, boardOrderPreview.revision);
      setBoardOrderPreview(null);
    } finally {
      setApplyingOrder(false);
    }
  }, [boardOrderPreview, onConfirmApplyBoardOrder, applyingOrder]);

  // Two-tier iframe budgeting in Slides Board mode:
  // - Live scripted iframes (capped at 12) for editing, dragging, selected, and zoomed-in/interactive slides.
  // - Lightweight script-less static frames (capped at 64) for all other visible slides so zoomed-out boards
  //   render every real slide instead of leaving cards on generic SVG skeletons, while 300-slide decks stay fast.
  const slidesBoardTiers = useMemo(() => {
    if (viewMode !== "board" || board.kind !== "slides") return null;
    return selectSlidesBoardRenderTiers({
      boards: pageBoards,
      camera,
      viewport,
      editingBoardId,
      draggingIds: dragging?.ids ?? null,
      selectedIds: selectedBoardIdSet,
      interactiveMode: pointing || tool === "interact",
    });
  }, [viewMode, board.kind, editingBoardId, dragging, selectedBoardIdSet, pageBoards, camera, viewport, pointing, tool]);

  // Grid View: scannable gallery cards of every artboard across pages (full-width thumbnails, no floating toolbar occlusion).
  if (viewMode === "grid") {
    return (
      <div className="stage-grid-view" ref={stageRef}>
        {board.pages.map(p => {
          const items = board.artboards.filter(b => b.page === p.id);
          return (
            <section key={p.id} className="stage-grid-section">
              <header className="stage-grid-section-head">
                <h3>{p.name}</h3>
                <span>{items.length} artboard{items.length === 1 ? "" : "s"}</span>
              </header>
              <div className="stage-grid-cards">
                {items.map(b => (
                  <button
                    key={b.id}
                    type="button"
                    className="stage-grid-card"
                    data-selected={selectedBoardId === b.id || undefined}
                    onClick={() => {
                      onActivePageChange(p.id);
                      onSelect([`board:${b.id}`]);
                      onViewModeChange("board");
                    }}
                  >
                    <GridCardThumb artboard={b} src={`${viewPrefix}${b.file}`} sandbox={sandbox} />
                    <div className="stage-grid-card-meta">
                      <strong>{b.title}</strong>
                      <span>{Math.round(b.width)} × {Math.round(b.height)}</span>
                    </div>
                  </button>
                ))}
              </div>
            </section>
          );
        })}
      </div>
    );
  }

  const renderInlineEditor = (artboard: BoardArtboard, fullBleed: boolean) => (
    <div
      className={fullBleed ? "stage-artboard-editor stage-artboard-editor-focused" : "stage-artboard-editor"}
      onPointerDown={e => e.stopPropagation()}
      onKeyDown={e => e.stopPropagation()}
    >
      {editingError && (
        <div className="stage-artboard-editor-error" role="alert">{editingError}</div>
      )}
      {editingLoading ? (
        <div className="stage-artboard-editor-loading">Loading Markdown…</div>
      ) : !editingLoaded ? (
        <div className="stage-artboard-editor-loading stage-artboard-editor-failed">
          <span>Could not load Markdown for this page.</span>
          <span className="stage-artboard-editor-actions">
            {onStartEditBoard && (
              <Button size="small" intent="primary" icon={<AppIcon name="refresh" size={12} />} text="Retry" onClick={() => onStartEditBoard(artboard)} />
            )}
            <Button size="small" minimal text="Close" onClick={() => onExitEditBoard?.()} />
          </span>
        </div>
      ) : (
        <MarkdownEditor
          key={`artboard-md:${artboard.id}`}
          handleRef={artboardEditorRef}
          value={editingMarkdown}
          scale={fullBleed ? 1 : camera.zoom}
          toc={board.kind === "slides" ? "hidden" : "auto"}
          linkScope={editingLinkScope}
          autoFocus
          ariaLabel={`Markdown editor for ${artboard.title}`}
          onChange={next => onChangeEditMarkdown?.(next)}
          onSave={() => onSaveEditBoard?.()}
          trailingToolbar={
            <span className="stage-artboard-editor-actions">
              {(editingSourceLabel || artboard.docPath) && <code className="stage-artboard-editor-path">{editingSourceLabel || artboard.docPath}</code>}
              {onOpenFullSource && (
                <Button
                  size="small"
                  minimal
                  disabled={editingSaving}
                  icon={<AppIcon name="fileCode" size={12} />}
                  text="Open full file"
                  title="Jump to this slide's exact line in the full Markdown editor"
                  onClick={onOpenFullSource}
                />
              )}
              {editingDirty && <Tag minimal intent="warning">Unsaved</Tag>}
              {editingDirty && onDiscardEditBoard && (
                <Button
                  size="small"
                  minimal
                  disabled={editingSaving}
                  text="Discard"
                  title="Discard unsaved changes and exit editor"
                  onClick={() => onDiscardEditBoard()}
                />
              )}
              <Button
                size="small"
                intent="primary"
                disabled={!editingDirty || editingSaving}
                loading={editingSaving}
                icon={<AppIcon name="save" size={12} />}
                text="Save"
                onClick={() => onSaveEditBoard?.()}
              />
              <Button
                size="small"
                minimal
                disabled={editingSaving}
                icon={<AppIcon name="check" size={12} />}
                text={editingDirty ? "Save & Done" : "Done"}
                title={editingDirty ? "Save changes and exit editor" : "Exit editor"}
                onClick={() => onExitEditBoard?.()}
              />
            </span>
          }
        />
      )}
    </div>
  );

  // Focused View: full-bleed standalone specimen (or active artboard) with zero overlay pill occlusion.
  if (viewMode === "focused") {
    const focusedUrl = focusedBoard ? `${viewPrefix}${focusedBoard.file}` : viewUrl;
    const isEditingFocused = !!focusedBoard && editingBoardId === focusedBoard.id;
    return (
      <div className="stage-focused-view" ref={stageRef}>
        {focusedBoard?.docId && !isEditingFocused && onStartEditBoard && (
          <div className="stage-focused-doc-bar">
            <span className="stage-focused-doc-meta">
              <strong>{focusedBoard.title}</strong>
              {focusedBoard.docPath && <code>{focusedBoard.docPath}</code>}
            </span>
            <Button
              size="small"
              intent="primary"
              icon={<AppIcon name="edit" size={13} />}
              text="Edit page"
              onClick={() => onStartEditBoard(focusedBoard)}
            />
          </div>
        )}
        {isEditingFocused && focusedBoard ? (
          renderInlineEditor(focusedBoard, true)
        ) : (
          <iframe
            key={`${viewToken}:${focusedUrl}`}
            ref={getFrameRef("__focused__")}
            className="stage-focused-frame"
            src={focusedUrl}
            title={focusedBoard ? `${title} — ${focusedBoard.title}` : title}
            sandbox={sandbox}
            allow=""
            referrerPolicy="no-referrer"
            onLoad={event => { if (focusedBoard) onFocusedLoad?.(event.currentTarget); }}
          />
        )}
      </div>
    );
  }

  // Board View: infinite spatial pan/zoom canvas with dot grid, sections, artboards & pointer shield.
  const dotStep = Math.max(12, Math.round(24 * camera.zoom));
  const dotOffsetX = ((-camera.x * camera.zoom) % dotStep + dotStep) % dotStep;
  const dotOffsetY = ((-camera.y * camera.zoom) % dotStep + dotStep) % dotStep;
  const invZoom = Math.min(2.4, Math.max(1, 1 / Math.max(camera.zoom, 0.3)));

  return (
    <div
      ref={stageRef}
      tabIndex={-1}
      className="stage-board"
      data-tool={effectiveHand ? "hand" : tool}
      data-panning={panning || undefined}
      style={{ backgroundSize: `${dotStep}px ${dotStep}px`, backgroundPosition: `${dotOffsetX}px ${dotOffsetY}px` }}
      onKeyDown={onStageKeyDown}
      onKeyUp={onStageKeyUp}
      onBlur={() => setSpacePanning(false)}
      onPointerDown={onStagePointerDown}
      onPointerMove={onStagePointerMove}
      onPointerUp={onStagePointerUp}
      onPointerCancel={onStagePointerUp}
    >
      <div
        className="stage-world"
        style={{
          transform: `translate3d(${-camera.x * camera.zoom}px, ${-camera.y * camera.zoom}px, 0) scale(${camera.zoom})`,
          ["--stage-inv-zoom" as string]: String(invZoom),
        }}
      >
        {pageSections.map(sec => (
          <div key={sec.id} className="stage-section-label" style={{ left: sec.x, top: sec.y }}>
            {sec.title}
          </div>
        ))}
        {pageBoards.map(b => {
          const isDraggingBoard = dragging?.ids.has(b.id) ?? false;
          const x = isDraggingBoard ? b.x + dragging!.dx : b.x;
          const y = isDraggingBoard ? b.y + dragging!.dy : b.y;
          const w = resizing?.id === b.id ? resizing.width : b.width;
          const h = resizing?.id === b.id ? resizing.height : b.height;
          const isSelected = selectedBoardIdSet.has(b.id);
          const isEditingBoard = editingBoardId === b.id;
          const inViewport = isEditingBoard || isDraggingBoard || isArtboardVisible(b, camera, viewport);
          const mountedLive = slidesBoardTiers ? slidesBoardTiers.liveIds.has(b.id) : inViewport;
          const mountedStaticPreview = slidesBoardTiers ? slidesBoardTiers.previewIds.has(b.id) : false;
          const boardCommentCount = commenting && threads
            ? threads.filter(th => th.status === "open" && th.page === b.file && !th.selector && th.kind !== "area").length
            : 0;
          return (
            <div
              key={b.id}
              className="stage-artboard"
              data-artboard-id={b.id}
              data-selected={isSelected || undefined}
              data-dragging={isDraggingBoard || undefined}
              data-editing={isEditingBoard || undefined}
              style={{ left: x, top: y, width: w }}
            >
              <div
                className="stage-artboard-head"
                data-commenting={pointing || undefined}
                data-movable={(Boolean(onArtboardMove) && !effectiveHand && !pointing && !isEditingBoard) || undefined}
                title={pointing ? `Click to comment on "${b.title}"` : onArtboardMove && !effectiveHand ? `${b.title} · Drag to move · Shift+click to multi-select · Double-click to focus` : undefined}
                onPointerDown={e => startArtboardDrag(b, e)}
                onClick={e => {
                  e.stopPropagation();
                  if (suppressClickRef.current) return;
                  if (pointing && onCommentPick) {
                    const rect = e.currentTarget.getBoundingClientRect();
                    onCommentPick({ page: b.file, selector: "", tag: "", text: b.title, rect: null, seen: null }, frameMapRef.current.get(b.id) ?? null, b, rect);
                    return;
                  }
                  selectArtboard(b.id, e.shiftKey);
                }}
                onDoubleClick={e => {
                  if (pointing) return;
                  e.stopPropagation();
                  onSelect([`board:${b.id}`]);
                  onViewModeChange("focused");
                }}
              >
                <span className="stage-artboard-title">{b.title}</span>
                <span className="stage-artboard-head-right">
                  {boardCommentCount > 0 && onThreadPinClick && (
                    <button
                      type="button"
                      className="stage-artboard-comment-pin"
                      aria-label={`${boardCommentCount} open artboard comment${boardCommentCount === 1 ? "" : "s"}`}
                      title="View artboard comments"
                      onPointerDown={e => e.stopPropagation()}
                      onClick={e => {
                        e.stopPropagation();
                        onThreadPinClick({ page: b.file, selector: "", rect: null, seen: null }, frameMapRef.current.get(b.id) ?? null, b, e.currentTarget.getBoundingClientRect());
                      }}
                    >
                      {boardCommentCount}
                    </button>
                  )}
                  {b.docId && onStartEditBoard && (
                    <button
                      type="button"
                      className="stage-artboard-edit-btn"
                      data-active={isEditingBoard || undefined}
                      aria-label={isEditingBoard ? `Finish editing ${b.title}` : `Edit ${b.title}`}
                      onPointerDown={e => e.stopPropagation()}
                      onClick={e => {
                        e.stopPropagation();
                        onSelect([`board:${b.id}`]);
                        if (isEditingBoard) onExitEditBoard?.();
                        else onStartEditBoard(b);
                      }}
                    >
                      <AppIcon name={isEditingBoard ? "check" : "edit"} size={11} />
                      <span>{isEditingBoard ? "Done" : "Edit"}</span>
                    </button>
                  )}
                  <span className="stage-artboard-dims">{Math.round(w)} × {Math.round(h)}</span>
                </span>
              </div>
              <div className="stage-artboard-body" style={{ width: w, height: h, borderRadius: b.radius }}>
                {isEditingBoard ? (
                  renderInlineEditor(b, false)
                ) : mountedLive ? (
                  <iframe
                    key={`${viewToken}:${b.id}:live`}
                    ref={getFrameRef(b.id)}
                    className="stage-artboard-frame"
                    src={`${viewPrefix}${b.file}`}
                    title={b.title}
                    sandbox={sandbox}
                    allow=""
                    referrerPolicy="no-referrer"
                    style={{ width: w, height: h }}
                  />
                ) : mountedStaticPreview ? (
                  <BoardStaticSlideFrame
                    artboard={b}
                    src={`${viewPrefix}${b.file}`}
                    frameKey={`${viewToken}:${b.id}:${b.thumbnailKey ?? ""}`}
                    width={w}
                    height={h}
                  />
                ) : board.kind === "slides" ? (
                  <img
                    src={buildSlideThumbnailSvgDataUri({
                      title: b.title,
                      layout: b.layout,
                      skipped: b.skipped,
                      mode: b.mode,
                    })}
                    alt={b.title}
                    draggable={false}
                    style={{ width: w, height: h, display: "block", objectFit: "cover" }}
                  />
                ) : (
                  <div className="stage-artboard-culled" style={{ width: w, height: h }}>
                    <span>{b.title}</span>
                  </div>
                )}
                {shieldActive && !isEditingBoard && (
                  <div
                    className="stage-iframe-shield"
                    data-movable={(Boolean(onArtboardMove) && tool === "select" && !effectiveHand && !pointing) || undefined}
                    onPointerDown={e => {
                      if (tool === "select" && !effectiveHand && !pointing) startArtboardDrag(b, e);
                    }}
                    onClick={e => {
                      if (effectiveHand) return;
                      e.stopPropagation();
                      if (suppressClickRef.current) return;
                      selectArtboard(b.id, e.shiftKey);
                    }}
                    onDoubleClick={e => {
                      e.stopPropagation();
                      onToolChange("interact");
                    }}
                  />
                )}
                {isSelected && selectedPageBoards.length === 1 && !effectiveHand && (
                  <div
                    className="stage-resize-handle"
                    title="Drag to resize artboard"
                    onPointerDown={e => startResize(b, e)}
                  />
                )}
              </div>
            </div>
          );
        })}
        {dragging?.guides.map((g, index) => (
          <div
            key={`guide-${g.axis}-${g.value}-${index}`}
            className="stage-snap-guide"
            data-axis={g.axis}
            style={
              g.axis === "x"
                ? { left: g.value, top: g.start, height: Math.max(1, g.end - g.start) }
                : { left: g.start, top: g.value, width: Math.max(1, g.end - g.start) }
            }
          />
        ))}
        {marquee && (
          <div
            className="stage-marquee"
            style={{
              left: Math.min(marquee.startX, marquee.curX),
              top: Math.min(marquee.startY, marquee.curY),
              width: Math.abs(marquee.curX - marquee.startX),
              height: Math.abs(marquee.curY - marquee.startY),
            }}
          />
        )}
      </div>

      {onArtboardMove && selectedPageBoards.length >= 2 && (
        <SelectionAlignBar
          count={selectedPageBoards.length}
          canDistribute={selectedPageBoards.length >= 3}
          onAlign={handleAlign}
          onDistribute={handleDistribute}
          onAutoArrange={() => handleAutoArrange(selectedPageBoards)}
        />
      )}

      {board.kind === "slides" && onPreviewApplyBoardOrder && onConfirmApplyBoardOrder && pageBoards.length > 1 && (
        <div style={{ position: "absolute", top: 12, right: 16, zIndex: 15 }}>
          <Button
            size="small"
            intent="primary"
            icon={<AppIcon name="list" size={13} />}
            onClick={() => { void requestApplyBoardOrder(); }}
          >
            {selectedPageBoards.length >= 2 ? `Apply selected order (${selectedPageBoards.length})…` : "Apply board order to deck…"}
          </Button>
        </div>
      )}

      <Alert
        isOpen={Boolean(boardOrderPreview)}
        intent={Intent.PRIMARY}
        confirmButtonText={boardOrderPreview && boardOrderPreview.changedCount > 0 ? "Apply order to deck.md" : "Close"}
        cancelButtonText={boardOrderPreview && boardOrderPreview.changedCount > 0 ? "Cancel" : undefined}
        loading={applyingOrder}
        onCancel={boardOrderPreview && boardOrderPreview.changedCount > 0 ? () => setBoardOrderPreview(null) : undefined}
        onConfirm={() => {
          if (boardOrderPreview && boardOrderPreview.changedCount > 0) {
            void confirmApplyBoardOrder();
          } else {
            setBoardOrderPreview(null);
          }
        }}
      >
        {boardOrderPreview && (
          <div>
            <p style={{ marginTop: 0 }}>
              {boardOrderPreview.changedCount > 0
                ? `Reorder ${boardOrderPreview.changedCount} slide(s) in deck.md to match the spatial board layout?`
                : "deck.md already matches the current spatial board order."}
            </p>
            {boardOrderPreview.changedCount > 0 && (
              <div style={{ fontSize: 12, opacity: 0.85, maxHeight: 200, overflowY: "auto" }}>
                <div><strong>Before:</strong> {boardOrderPreview.beforeOrder.join(" → ")}</div>
                <div style={{ marginTop: 6 }}><strong>After:</strong> {boardOrderPreview.afterOrder.join(" → ")}</div>
              </div>
            )}
          </div>
        )}
      </Alert>

      <FloatingStageToolbar
        tool={effectiveHand ? "hand" : tool}
        zoom={camera.zoom}
        onToolChange={onToolChange}
        onFitAll={() => { userInteractedRef.current = false; fitAll(); }}
        onZoomStep={dir => { userInteractedRef.current = true; zoomByFactor(dir > 0 ? 1.2 : 1 / 1.2, viewport.width / 2, viewport.height / 2); }}
        onResetZoom={() => { userInteractedRef.current = true; resetZoom(viewport.width, viewport.height); }}
        onAutoArrange={onArtboardMove && pageBoards.length > 1 ? () => handleAutoArrange() : undefined}
        autoArrangeTooltip={selectedPageBoards.length >= 2 ? `Auto-arrange ${selectedPageBoards.length} selected artboards` : "Auto-arrange artboards on this page"}
      />
    </div>
  );
}

/**
 * Script-less static slide frame for Slides Board overview cards: renders the actual compiled slide HTML/CSS/SVG/images
 * with `sandbox=""` (zero JS, zero WebGL contexts, zero bridge overhead) over its SVG placeholder until loaded.
 */
function BoardStaticSlideFrame({
  artboard,
  src,
  frameKey,
  width,
  height,
}: Readonly<{
  artboard: BoardArtboard;
  src: string;
  frameKey: string;
  width: number;
  height: number;
}>) {
  const [loadedKey, setLoadedKey] = useState<string | null>(null);
  const placeholder = useMemo(
    () => buildSlideThumbnailSvgDataUri({
      title: artboard.title,
      layout: artboard.layout,
      skipped: artboard.skipped,
      mode: artboard.mode,
    }),
    [artboard.title, artboard.layout, artboard.skipped, artboard.mode],
  );
  return (
    <div
      className="stage-board-static-slide"
      data-loaded={loadedKey === frameKey || undefined}
      style={{ width, height, backgroundImage: `url("${placeholder}")` }}
    >
      <iframe
        key={frameKey}
        className="stage-board-static-frame"
        src={src}
        title={artboard.title}
        tabIndex={-1}
        sandbox=""
        allow=""
        referrerPolicy="no-referrer"
        style={{ width, height }}
        onLoad={() => setLoadedKey(frameKey)}
      />
    </div>
  );
}

function GridCardThumb({ artboard, src, sandbox }: Readonly<{ artboard: BoardArtboard; src: string; sandbox: string }>) {
  const boxRef = useRef<HTMLDivElement>(null);
  const [boxWidth, setBoxWidth] = useState(280);
  useEffect(() => {
    const el = boxRef.current;
    if (!el) return;
    const measure = () => { if (el.clientWidth > 0) setBoxWidth(el.clientWidth); };
    measure();
    const obs = new ResizeObserver(measure);
    obs.observe(el);
    return () => obs.disconnect();
  }, []);
  const scale = boxWidth / Math.max(1, artboard.width);
  return (
    <div ref={boxRef} className="stage-grid-card-thumb">
      <iframe
        src={src}
        title={artboard.title}
        sandbox={sandbox}
        allow=""
        referrerPolicy="no-referrer"
        style={{ width: artboard.width, height: artboard.height, transform: `scale(${scale})` }}
      />
    </div>
  );
}

function AlignGlyph({ kind }: Readonly<{ kind: AlignKind | DistributeAxis }>) {
  switch (kind) {
    case "left":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M2 1.5v11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="4" y="3" width="8" height="3" rx="0.8" fill="currentColor" />
          <rect x="4" y="8" width="5" height="3" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "center-h":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M7 1.5v11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="2.5" y="3" width="9" height="3" rx="0.8" fill="currentColor" />
          <rect x="4" y="8" width="6" height="3" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "right":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M12 1.5v11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="2" y="3" width="8" height="3" rx="0.8" fill="currentColor" />
          <rect x="5" y="8" width="5" height="3" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "top":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M1.5 2h11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="3" y="4" width="3" height="8" rx="0.8" fill="currentColor" />
          <rect x="8" y="4" width="3" height="5" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "center-v":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M1.5 7h11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="3" y="2.5" width="3" height="9" rx="0.8" fill="currentColor" />
          <rect x="8" y="4" width="3" height="6" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "bottom":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M1.5 12h11" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
          <rect x="3" y="2" width="3" height="8" rx="0.8" fill="currentColor" />
          <rect x="8" y="5" width="3" height="5" rx="0.8" fill="currentColor" opacity="0.7" />
        </svg>
      );
    case "horizontal":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M1.8 2v10M12.2 2v10" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" />
          <rect x="5" y="3.5" width="4" height="7" rx="0.9" fill="currentColor" />
        </svg>
      );
    case "vertical":
      return (
        <svg width="14" height="14" viewBox="0 0 14 14" fill="none" aria-hidden="true">
          <path d="M2 1.8h10M2 12.2h10" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" />
          <rect x="3.5" y="5" width="7" height="4" rx="0.9" fill="currentColor" />
        </svg>
      );
  }
}

/** Contextual floating bar shown when 2+ artboards are selected for quick alignment, distribution, and grid arrangement. */
function SelectionAlignBar({
  count,
  canDistribute,
  onAlign,
  onDistribute,
  onAutoArrange,
}: Readonly<{
  count: number;
  canDistribute: boolean;
  onAlign: (kind: AlignKind) => void;
  onDistribute: (axis: DistributeAxis) => void;
  onAutoArrange: () => void;
}>) {
  return (
    <Card elevation={2} compact className="stage-align-bar" role="toolbar" aria-label="Align selected artboards" onPointerDown={e => e.stopPropagation()}>
      <span className="stage-align-count">{count} selected</span>
      <Divider />
      <ButtonGroup minimal>
        <Tooltip content="Align left edges" placement="top">
          <Button size="small" icon={<AlignGlyph kind="left" />} aria-label="Align left" onClick={() => onAlign("left")} />
        </Tooltip>
        <Tooltip content="Align horizontal centers" placement="top">
          <Button size="small" icon={<AlignGlyph kind="center-h" />} aria-label="Align horizontal center" onClick={() => onAlign("center-h")} />
        </Tooltip>
        <Tooltip content="Align right edges" placement="top">
          <Button size="small" icon={<AlignGlyph kind="right" />} aria-label="Align right" onClick={() => onAlign("right")} />
        </Tooltip>
        <Divider />
        <Tooltip content="Align top edges" placement="top">
          <Button size="small" icon={<AlignGlyph kind="top" />} aria-label="Align top" onClick={() => onAlign("top")} />
        </Tooltip>
        <Tooltip content="Align vertical centers" placement="top">
          <Button size="small" icon={<AlignGlyph kind="center-v" />} aria-label="Align vertical center" onClick={() => onAlign("center-v")} />
        </Tooltip>
        <Tooltip content="Align bottom edges" placement="top">
          <Button size="small" icon={<AlignGlyph kind="bottom" />} aria-label="Align bottom" onClick={() => onAlign("bottom")} />
        </Tooltip>
        <Divider />
        <Tooltip content={canDistribute ? "Distribute horizontally" : "Select 3+ artboards to distribute horizontally"} placement="top">
          <Button size="small" disabled={!canDistribute} icon={<AlignGlyph kind="horizontal" />} aria-label="Distribute horizontally" onClick={() => onDistribute("horizontal")} />
        </Tooltip>
        <Tooltip content={canDistribute ? "Distribute vertically" : "Select 3+ artboards to distribute vertically"} placement="top">
          <Button size="small" disabled={!canDistribute} icon={<AlignGlyph kind="vertical" />} aria-label="Distribute vertically" onClick={() => onDistribute("vertical")} />
        </Tooltip>
        <Divider />
        <Tooltip content="Auto-arrange selected artboards" placement="top">
          <Button size="small" icon={<AppIcon name="grid" size={13} />} aria-label="Auto-arrange selected artboards" onClick={onAutoArrange} />
        </Tooltip>
      </ButtonGroup>
    </Card>
  );
}

/** Host-owned bottom pill toolbar (`FloatingCanvasToolbar`) styled in trusted Desktop Blueprint chrome. */
export function FloatingStageToolbar({
  tool,
  zoom,
  onToolChange,
  onFitAll,
  onZoomStep,
  onResetZoom,
  onAutoArrange,
  autoArrangeTooltip,
}: Readonly<{
  tool: StageTool;
  zoom: number;
  onToolChange: (tool: StageTool) => void;
  onFitAll: () => void;
  onZoomStep: (dir: 1 | -1) => void;
  onResetZoom: () => void;
  onAutoArrange?: () => void;
  autoArrangeTooltip?: string;
}>) {
  return (
    <Card elevation={2} compact className="stage-floating-toolbar" onPointerDown={e => e.stopPropagation()}>
      <ButtonGroup minimal>
        <Tooltip content="Select & move artboards (V · Shift+click or drag canvas to multi-select)" placement="top">
          <Button size="small" active={tool === "select"} icon={<AppIcon name="arrowRight" size={13} />} aria-label="Select tool" onClick={() => onToolChange("select")} />
        </Tooltip>
        <Tooltip content="Hand pan tool (H · or hold Space)" placement="top">
          <Button size="small" active={tool === "hand"} icon={<AppIcon name="move" size={13} />} aria-label="Hand tool" onClick={() => onToolChange("hand")} />
        </Tooltip>
        <Tooltip content="Interact / pick elements inside artboards" placement="top">
          <Button size="small" active={tool === "interact"} icon={<AppIcon name="edit" size={13} />} aria-label="Interact mode" onClick={() => onToolChange("interact")} />
        </Tooltip>
        <Divider />
        <Tooltip content="Zoom out (Ctrl+-)" placement="top">
          <Button size="small" icon={<AppIcon name="zoomOut" size={13} />} aria-label="Zoom out" onClick={() => onZoomStep(-1)} />
        </Tooltip>
        <Tooltip content="Reset to 100% (Ctrl+0)" placement="top">
          <Button size="small" className="stage-zoom-readout" aria-label={`Zoom ${Math.round(zoom * 100)}%: reset to 100%`} onClick={onResetZoom}>{Math.round(zoom * 100)}%</Button>
        </Tooltip>
        <Tooltip content="Zoom in (Ctrl+=)" placement="top">
          <Button size="small" icon={<AppIcon name="zoomIn" size={13} />} aria-label="Zoom in" onClick={() => onZoomStep(1)} />
        </Tooltip>
        <Tooltip content="Fit all artboards (Shift+1)" placement="top">
          <Button size="small" icon={<AppIcon name="fit" size={13} />} aria-label="Fit all artboards" onClick={onFitAll} />
        </Tooltip>
        {onAutoArrange && (
          <>
            <Divider />
            <Tooltip content={autoArrangeTooltip ?? "Auto-arrange artboards"} placement="top">
              <Button size="small" icon={<AppIcon name="grid" size={13} />} aria-label="Auto-arrange artboards" onClick={onAutoArrange} />
            </Tooltip>
          </>
        )}
      </ButtonGroup>
    </Card>
  );
}
