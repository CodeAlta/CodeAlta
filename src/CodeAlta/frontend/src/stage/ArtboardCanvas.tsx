import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type Ref } from "react";
import { Button, ButtonGroup, Card, Divider, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { ArtifactBridge, originOfView, pageOfPath, type ArtifactPick, type ArtifactPreviewPatch, type ArtifactThreadClick } from "../artifacts/artifactBridge";
import { threadMarks } from "../artifacts/ArtifactComments";
import type { ArtifactThread } from "../artifacts/artifactHost";
import { MarkdownEditor, type MarkdownEditorHandle } from "../markdownEditor/MarkdownEditor";
import { boundsOfArtboards, isArtboardVisible, resolveFocusedArtboard, type BoardArtboard, type BoardManifest, type StageTool, type StageViewMode } from "./boardModel";
import { useCanvasCamera } from "./useCanvasCamera";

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
  artboardEditorRef?: Ref<MarkdownEditorHandle>;
  onStartEditBoard?: (artboard: BoardArtboard) => void;
  onChangeEditMarkdown?: (next: string) => void;
  onSaveEditBoard?: () => void;
  onDiscardEditBoard?: () => void;
  onExitEditBoard?: () => void;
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
  artboardEditorRef,
  onStartEditBoard,
  onChangeEditMarkdown,
  onSaveEditBoard,
  onDiscardEditBoard,
  onExitEditBoard,
}: ArtboardCanvasProps) {
  const stageRef = useRef<HTMLDivElement>(null);
  const [viewport, setViewport] = useState({ width: 0, height: 0 });
  const { camera, cameraRef, panBy, zoomByFactor, fitBounds, resetZoom, rememberPage, restorePage } = useCanvasCamera();
  const [spacePanning, setSpacePanning] = useState(false);
  const [panning, setPanning] = useState(false);
  const panStart = useRef<{ x: number; y: number } | null>(null);
  const prevPageRef = useRef<string>(activePage);
  const [resizing, setResizing] = useState<{ id: string; width: number; height: number } | null>(null);
  const userInteractedRef = useRef(false);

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

  const selectedBoardId = useMemo(() => {
    const hit = selection.find(s => s.startsWith("board:"));
    return hit ? hit.slice("board:".length) : null;
  }, [selection]);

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
    const target = selectedBoardId ? pageBoards.filter(b => b.id === selectedBoardId) : pageBoards;
    const bounds = boundsOfArtboards(target.length > 0 ? target : pageBoards);
    if (bounds && viewport.width > 0 && viewport.height > 0) fitBounds(bounds, viewport.width, viewport.height, 36, 2.0);
  }, [selectedBoardId, pageBoards, viewport.width, viewport.height, fitBounds]);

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
          },
          onError: () => undefined,
          onFocus: () => undefined,
          scrollOf: () => null,
          onScroll: () => undefined,
          onPick: pick => commentPickRef.current?.(pick, iframe, resolveArtboard()),
          onThreadClick: hit => threadPinClickRef.current?.(hit, iframe, resolveArtboard()),
          onSelection: ids => {
            if (id !== "__focused__") {
              setLastFocusedBoardId(id);
              focusHintRef.current?.(id);
            }
            if (ids.length > 0) selectRef.current(ids);
          },
          onStageWheel: wheel => {
            const stageBox = stageRef.current?.getBoundingClientRect();
            const frameBox = iframe.getBoundingClientRect();
            if (!stageBox) return;
            const sx = frameBox.left - stageBox.left + wheel.clientX * cameraRef.current.zoom;
            const sy = frameBox.top - stageBox.top + wheel.clientY * cameraRef.current.zoom;
            zoomAtStageRef.current(wheel.deltaY, sx, sy);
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

  // Register live preview forwarder so Blueprint Inspector 60fps preview patches broadcast to EVERY mounted artboard iframe!
  useEffect(() => {
    onRegisterPreviewForwarder?.(patch => {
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
      if (event.shiftKey && (event.key === "!" || event.code === "Digit1")) { event.preventDefault(); fitAll(); return; }
      if (event.shiftKey && (event.key === "@" || event.code === "Digit2")) { event.preventDefault(); fitSelection(); return; }
    }
    if (event.ctrlKey || event.metaKey) {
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
  const shieldActive = effectiveHand || panning || resizing !== null || (tool === "select" && !pointing);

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
    } else if (event.button === 0 && event.target === event.currentTarget) {
      onSelect([]);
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

  const resizeCleanupRef = useRef<(() => void) | null>(null);
  useEffect(() => () => { resizeCleanupRef.current?.(); }, []);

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
      latestW = Math.max(320, Math.min(3840, Math.round(startW + (e.clientX - startX) / z)));
      latestH = Math.max(240, Math.min(3840, Math.round(startH + (e.clientY - startY) / z)));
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
          autoFocus
          ariaLabel={`Markdown editor for ${artboard.title}`}
          onChange={next => onChangeEditMarkdown?.(next)}
          onSave={() => onSaveEditBoard?.()}
          trailingToolbar={
            <span className="stage-artboard-editor-actions">
              {artboard.docPath && <code className="stage-artboard-editor-path">{artboard.docPath}</code>}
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
          const w = resizing?.id === b.id ? resizing.width : b.width;
          const h = resizing?.id === b.id ? resizing.height : b.height;
          const isSelected = selectedBoardId === b.id;
          const isEditingBoard = editingBoardId === b.id;
          const mounted = isEditingBoard || isArtboardVisible(b, camera, viewport);
          const boardCommentCount = commenting && threads
            ? threads.filter(th => th.status === "open" && th.page === b.file && !th.selector && th.kind !== "area").length
            : 0;
          return (
            <div
              key={b.id}
              className="stage-artboard"
              data-artboard-id={b.id}
              data-selected={isSelected || undefined}
              data-editing={isEditingBoard || undefined}
              style={{ left: b.x, top: b.y, width: w }}
            >
              <div
                className="stage-artboard-head"
                data-commenting={pointing || undefined}
                title={pointing ? `Click to comment on "${b.title}"` : undefined}
                onClick={e => {
                  e.stopPropagation();
                  if (pointing && onCommentPick) {
                    const rect = e.currentTarget.getBoundingClientRect();
                    onCommentPick({ page: b.file, selector: "", tag: "", text: b.title, rect: null, seen: null }, frameMapRef.current.get(b.id) ?? null, b, rect);
                    return;
                  }
                  onSelect([`board:${b.id}`]);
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
                ) : mounted ? (
                  <iframe
                    key={`${viewToken}:${b.id}`}
                    ref={getFrameRef(b.id)}
                    className="stage-artboard-frame"
                    src={`${viewPrefix}${b.file}`}
                    title={b.title}
                    sandbox={sandbox}
                    allow=""
                    referrerPolicy="no-referrer"
                    style={{ width: w, height: h }}
                  />
                ) : (
                  <div className="stage-artboard-culled" style={{ width: w, height: h }}>
                    <span>{b.title}</span>
                  </div>
                )}
                {shieldActive && !isEditingBoard && (
                  <div
                    className="stage-iframe-shield"
                    onClick={e => {
                      if (effectiveHand) return;
                      e.stopPropagation();
                      onSelect([`board:${b.id}`]);
                    }}
                    onDoubleClick={e => {
                      e.stopPropagation();
                      onToolChange("interact");
                    }}
                  />
                )}
                {isSelected && !effectiveHand && (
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
      </div>

      <FloatingStageToolbar
        tool={effectiveHand ? "hand" : tool}
        zoom={camera.zoom}
        onToolChange={onToolChange}
        onFitAll={() => { userInteractedRef.current = false; fitAll(); }}
        onZoomStep={dir => { userInteractedRef.current = true; zoomByFactor(dir > 0 ? 1.2 : 1 / 1.2, viewport.width / 2, viewport.height / 2); }}
        onResetZoom={() => { userInteractedRef.current = true; resetZoom(viewport.width, viewport.height); }}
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

/** Host-owned bottom pill toolbar (`FloatingCanvasToolbar`) styled in trusted Desktop Blueprint chrome. */
export function FloatingStageToolbar({
  tool,
  zoom,
  onToolChange,
  onFitAll,
  onZoomStep,
  onResetZoom,
}: Readonly<{
  tool: StageTool;
  zoom: number;
  onToolChange: (tool: StageTool) => void;
  onFitAll: () => void;
  onZoomStep: (dir: 1 | -1) => void;
  onResetZoom: () => void;
}>) {
  return (
    <Card elevation={2} compact className="stage-floating-toolbar" onPointerDown={e => e.stopPropagation()}>
      <ButtonGroup minimal>
        <Tooltip content="Select artboards (V)" placement="top">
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
          <Button size="small" className="stage-zoom-readout" onClick={onResetZoom}>{Math.round(zoom * 100)}%</Button>
        </Tooltip>
        <Tooltip content="Zoom in (Ctrl+=)" placement="top">
          <Button size="small" icon={<AppIcon name="zoomIn" size={13} />} aria-label="Zoom in" onClick={() => onZoomStep(1)} />
        </Tooltip>
        <Tooltip content="Fit all artboards (Shift+1)" placement="top">
          <Button size="small" text="Fit" onClick={onFitAll} />
        </Tooltip>
      </ButtonGroup>
    </Card>
  );
}
