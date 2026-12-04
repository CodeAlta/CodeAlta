import { useEffect, useMemo, useRef, useState } from "react";
import { Button, InputGroup, Menu, MenuDivider, MenuItem, PopoverNext, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { BoardArtboard, BoardManifest } from "./boardModel";
import { SlideThumb } from "./SlideThumb";

export type StageNavigatorRailProps = Readonly<{
  board: BoardManifest;
  activePage: string;
  selectedBoardId: string | null;
  selectedBoardIds?: readonly string[];
  editingBoardId?: string | null;
  collapsed: boolean;
  /** Optional width in pixels when resized by the user (`150`–`360`). */
  width?: number;
  onToggleCollapse: () => void;
  onSelectPage: (pageId: string) => void;
  onSelectArtboard: (boardId: string, pageId: string, additive?: boolean) => void;
  onEditArtboard?: (board: BoardArtboard) => void;
  onAddPage?: (name: string) => void | Promise<void>;
  onRenamePage?: (pageId: string, nextName: string) => void | Promise<void>;
  onDeletePage?: (pageId: string) => void | Promise<void>;
  canDeletePage?: (pageId: string) => boolean;
  onAddArtboard?: (pageId: string, title: string) => void | Promise<void>;
  onRenameArtboard?: (boardId: string, nextTitle: string) => void | Promise<void>;
  onDeleteArtboard?: (boardId: string) => void | Promise<void>;
  onReorderPages?: (pageIds: readonly string[]) => void | Promise<void>;
  onOrganizeArtboard?: (boardId: string, targetPageId: string, beforeBoardId?: string | null) => void | Promise<void>;
  /** Address prefix of the compiled documents of the view: the filmstrip shows each slide itself as its thumbnail. */
  previewPrefix?: string;
  /** Filmstrip-mode (slides) actions. */
  onAddSlide?: (afterSlideId?: string | null) => void | Promise<void>;
  onDuplicateSlide?: (slideId: string) => void | Promise<void>;
  onToggleSkipSlide?: (slide: BoardArtboard) => void | Promise<void>;
  onToggleExtractSlide?: (slide: BoardArtboard) => void | Promise<void>;
  onDeleteSlide?: (slideId: string) => void | Promise<void>;
  onReorderSlide?: (slideId: string, beforeSlideId: string | null) => void | Promise<void>;
}>;

type DragItem =
  | Readonly<{ kind: "page"; id: string }>
  | Readonly<{ kind: "board"; id: string; pageId: string }>;

type DropTarget =
  | Readonly<{ kind: "page-order"; pageId: string; position: "before" | "after" }>
  | Readonly<{ kind: "board-into-page"; pageId: string }>
  | Readonly<{ kind: "board-order"; boardId: string; pageId: string; position: "before" | "after" }>;

/**
 * Collapsible Blueprint v6 left navigation rail listing the logical Pages & Artboards of a multi-page board manifest.
 * Supports adding, renaming (inline button, menu, double-click, or F2), editing Markdown docs inline,
 * drag-and-drop page/artboard reordering, cross-page artboard moves, and removing pages/artboards.
 */
export function StageNavigatorRail({
  board,
  activePage,
  selectedBoardId,
  selectedBoardIds,
  editingBoardId = null,
  collapsed,
  width,
  onToggleCollapse,
  onSelectPage,
  onSelectArtboard,
  onEditArtboard,
  onAddPage,
  onRenamePage,
  onDeletePage,
  canDeletePage,
  onAddArtboard,
  onRenameArtboard,
  onDeleteArtboard,
  onReorderPages,
  onOrganizeArtboard,
  previewPrefix,
  onAddSlide,
  onDuplicateSlide,
  onToggleSkipSlide,
  onToggleExtractSlide,
  onDeleteSlide,
  onReorderSlide,
}: StageNavigatorRailProps) {
  const [addingPage, setAddingPage] = useState(false);
  const [newPageName, setNewPageName] = useState("");
  const [addingBoardForPage, setAddingBoardForPage] = useState<string | null>(null);
  const [newBoardTitle, setNewBoardTitle] = useState("");
  const [renamingPage, setRenamingPage] = useState<Readonly<{ id: string; draft: string }> | null>(null);
  const [renamingBoard, setRenamingBoard] = useState<Readonly<{ id: string; draft: string }> | null>(null);
  const [openMenuKey, setOpenMenuKey] = useState<string | null>(null);
  const [dragItem, setDragItem] = useState<DragItem | null>(null);
  const [dropTarget, setDropTarget] = useState<DropTarget | null>(null);

  const selectedSet = useMemo(() => {
    const ids = new Set<string>(selectedBoardIds ?? []);
    if (selectedBoardId) ids.add(selectedBoardId);
    return ids;
  }, [selectedBoardId, selectedBoardIds]);

  // The slide that shows stays in view in the filmstrip, also when it was chosen elsewhere (the sorter, a key, an agent).
  const filmstripRef = useRef<HTMLDivElement>(null);
  const filmstripShown = !collapsed && board.railMode === "filmstrip";
  useEffect(() => {
    if (!filmstripShown || !selectedBoardId) return;
    filmstripRef.current?.querySelector<HTMLElement>(`[data-slide-id="${CSS.escape(selectedBoardId)}"]`)?.scrollIntoView({ block: "nearest" });
  }, [filmstripShown, selectedBoardId]);

  if (collapsed) {
    const label = board.railMode === "filmstrip" ? "slides" : "pages";
    return (
      <aside className="stage-rail stage-rail-collapsed" aria-label={board.railMode === "filmstrip" ? "Slides navigation" : "Pages navigation"}>
        <Tooltip content={`Show ${label} rail`} placement="right">
          <Button size="small" minimal icon={<AppIcon name="sidebar" size={14} />} aria-label={`Expand ${label} rail`} onClick={onToggleCollapse} />
        </Tooltip>
      </aside>
    );
  }

  const clearDrag = () => {
    setDragItem(null);
    setDropTarget(null);
  };

  if (board.railMode === "filmstrip") {
    const slides = board.artboards;
    const activeSlideId = selectedBoardId ?? slides[0]?.id ?? null;

    const moveSlideRelative = (slideId: string, targetSlideId: string, position: "before" | "after") => {
      if (!onReorderSlide || slideId === targetSlideId) return;
      const without = slides.filter(s => s.id !== slideId);
      const targetIdx = without.findIndex(s => s.id === targetSlideId);
      if (targetIdx < 0) return;
      const insertAt = position === "before" ? targetIdx : targetIdx + 1;
      const beforeId = insertAt < without.length ? without[insertAt]!.id : null;
      const currentIdx = slides.findIndex(s => s.id === slideId);
      if (currentIdx >= 0 && currentIdx === insertAt) return;
      void onReorderSlide(slideId, beforeId);
    };

    const moveSlideByDelta = (slideIndex: number, delta: -1 | 1) => {
      if (!onReorderSlide) return;
      const targetIdx = slideIndex + delta;
      if (targetIdx < 0 || targetIdx >= slides.length) return;
      const moving = slides[slideIndex]!;
      if (delta < 0) {
        void onReorderSlide(moving.id, slides[targetIdx]!.id);
      } else {
        const afterTarget = slides[targetIdx + 1]?.id ?? null;
        void onReorderSlide(moving.id, afterTarget);
      }
    };

    // Keys of the filmstrip: arrows and Page Up/Down walk the deck, Alt+arrows move the slide, Ctrl+D duplicates, Delete removes.
    const onFilmstripKeyDown = (e: React.KeyboardEvent<HTMLDivElement>) => {
      // A menu of a slide is drawn elsewhere in the document: its keys are its own.
      if (!(e.target instanceof Node) || !e.currentTarget.contains(e.target)) return;
      const idx = slides.findIndex(s => s.id === activeSlideId);
      if (idx < 0) return;
      const down = e.key === "ArrowDown" || e.key === "PageDown";
      const up = e.key === "ArrowUp" || e.key === "PageUp";
      if (e.altKey && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
        e.preventDefault();
        moveSlideByDelta(idx, e.key === "ArrowDown" ? 1 : -1);
        return;
      }
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "d" && onDuplicateSlide) {
        e.preventDefault();
        void onDuplicateSlide(slides[idx]!.id);
        return;
      }
      if (e.key === "Delete" && onDeleteSlide && slides.length > 1) {
        e.preventDefault();
        void onDeleteSlide(slides[idx]!.id);
        return;
      }
      if (e.ctrlKey || e.metaKey || e.altKey) return;
      const next = down ? Math.min(slides.length - 1, idx + 1) : up ? Math.max(0, idx - 1) : e.key === "Home" ? 0 : e.key === "End" ? slides.length - 1 : -1;
      if (next < 0) return;
      e.preventDefault();
      if (next === idx) return;
      const target = slides[next]!;
      onSelectArtboard(target.id, target.page);
      requestAnimationFrame(() => filmstripRef.current?.querySelector<HTMLElement>(`[data-slide-id="${CSS.escape(target.id)}"]`)?.focus());
    };

    let lastSection: string | null = null;

    return (
      <aside className="stage-rail stage-rail-filmstrip" aria-label="Slides navigation" style={width ? { width, maxWidth: "40%" } : undefined}>
        <div className="stage-rail-head">
          <span className="stage-rail-title">
            Slides <Tag minimal round className="stage-rail-page-count">{slides.length}</Tag>
          </span>
          <div className="stage-rail-head-actions">
            {onAddSlide && (
              <Tooltip content="Add slide">
                <Button
                  size="small"
                  minimal
                  icon={<AppIcon name="plus" size={13} />}
                  aria-label="Add slide"
                  onClick={() => { void onAddSlide(activeSlideId); }}
                />
              </Tooltip>
            )}
            <Tooltip content="Hide slides rail">
              <Button size="small" minimal icon={<AppIcon name="sidebar" size={13} />} aria-label="Collapse slides rail" onClick={onToggleCollapse} />
            </Tooltip>
          </div>
        </div>

        <div ref={filmstripRef} className="stage-rail-list stage-filmstrip-list" role="listbox" aria-label="Deck slides" onKeyDown={onFilmstripKeyDown}>
          {slides.map((slide, idx) => {
            const selected = selectedSet.has(slide.id);
            const showSectionHeader = Boolean(slide.section && slide.section !== lastSection);
            if (slide.section) lastSection = slide.section;
            const slideMenuKey = `slide:${slide.id}`;
            const isMenuOpen = openMenuKey === slideMenuKey;
            const canDragSlide = Boolean(onReorderSlide && slides.length > 1);
            const canDelete = Boolean(onDeleteSlide && slides.length > 1);
            const isIncluded = Boolean(slide.sourceFile && slide.sourceFile !== "deck.md");
            const dropPos = dropTarget?.kind === "board-order" && dropTarget.boardId === slide.id ? dropTarget.position : undefined;
            const hasMenu = Boolean(onAddSlide || onDuplicateSlide || onToggleSkipSlide || onToggleExtractSlide || (onReorderSlide && slides.length > 1) || canDelete);

            return (
              <div key={slide.id} className="stage-filmstrip-item-wrap">
                {showSectionHeader && (
                  <div className="stage-filmstrip-section">{slide.section}</div>
                )}
                <div
                  className="stage-rail-board-row stage-filmstrip-row"
                  data-selected={selected || undefined}
                  data-skipped={slide.skipped || undefined}
                  data-menu-open={isMenuOpen || undefined}
                  data-dragging={(dragItem?.kind === "board" && dragItem.id === slide.id) || undefined}
                  data-drop-position={dropPos}
                  draggable={canDragSlide}
                  onDragStart={e => {
                    if (!canDragSlide) return;
                    e.stopPropagation();
                    e.dataTransfer.effectAllowed = "move";
                    e.dataTransfer.setData("text/plain", `slide:${slide.id}`);
                    setDragItem({ kind: "board", id: slide.id, pageId: slide.page });
                  }}
                  onDragEnd={clearDrag}
                  onDragOver={e => {
                    if (!dragItem || dragItem.kind !== "board" || !onReorderSlide || dragItem.id === slide.id) return;
                    e.preventDefault();
                    e.stopPropagation();
                    e.dataTransfer.dropEffect = "move";
                    const rect = e.currentTarget.getBoundingClientRect();
                    const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                    setDropTarget({ kind: "board-order", boardId: slide.id, pageId: slide.page, position });
                  }}
                  onDragLeave={e => {
                    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                      setDropTarget(prev => prev?.kind === "board-order" && prev.boardId === slide.id ? null : prev);
                    }
                  }}
                  onDrop={e => {
                    if (!dragItem || dragItem.kind !== "board" || dragItem.id === slide.id) return;
                    e.preventDefault();
                    e.stopPropagation();
                    const rect = e.currentTarget.getBoundingClientRect();
                    const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                    moveSlideRelative(dragItem.id, slide.id, position);
                    clearDrag();
                  }}
                >
                  <button
                    type="button"
                    role="option"
                    aria-selected={selected}
                    className="stage-rail-board-btn stage-filmstrip-card"
                    data-slide-id={slide.id}
                    data-selected={selected || undefined}
                    data-skipped={slide.skipped || undefined}
                    onClick={e => onSelectArtboard(slide.id, slide.page, e.shiftKey)}
                    title={[
                      `${idx + 1}. ${slide.title}`,
                      slide.layout ? `layout: ${slide.layout}` : null,
                      slide.skipped ? "skipped in presentation" : null,
                      slide.hasNotes ? "has speaker notes" : null,
                      canDragSlide ? "drag to reorder" : null,
                    ].filter(Boolean).join(" · ")}
                  >
                    <span className="stage-filmstrip-num">{idx + 1}</span>
                    <SlideThumb slide={slide} src={previewPrefix ? `${previewPrefix}${slide.file}` : null} className="stage-filmstrip-thumb" />
                    <span className="stage-filmstrip-meta">
                      <span className="stage-rail-board-title">{slide.title}</span>
                      <span className="stage-filmstrip-badges">
                        {slide.skipped && <span className="stage-filmstrip-pill" data-kind="skipped">Skip</span>}
                        {slide.hasNotes && (
                          <span className="stage-filmstrip-notes" aria-label="Has speaker notes" title="Has speaker notes">
                            <AppIcon name="notes" size={10} />
                          </span>
                        )}
                      </span>
                    </span>
                  </button>
                  {hasMenu && (
                    <div className="stage-rail-row-actions">
                      <PopoverNext
                        isOpen={isMenuOpen}
                        onInteraction={nextOpen => setOpenMenuKey(nextOpen ? slideMenuKey : null)}
                        placement="bottom-end"
                        arrow={false}
                        content={
                          <Menu>
                            {onAddSlide && (
                              <MenuItem
                                icon={<AppIcon name="plus" size={13} />}
                                text="Add slide after"
                                onClick={() => { setOpenMenuKey(null); void onAddSlide(slide.id); }}
                              />
                            )}
                            {onDuplicateSlide && (
                              <MenuItem
                                icon={<AppIcon name="duplicate" size={13} />}
                                text="Duplicate slide"
                                onClick={() => { setOpenMenuKey(null); void onDuplicateSlide(slide.id); }}
                              />
                            )}
                            {onToggleSkipSlide && (
                              <MenuItem
                                icon={<AppIcon name={slide.skipped ? "eye" : "hide"} size={13} />}
                                text={slide.skipped ? "Include in show" : "Skip in show"}
                                onClick={() => { setOpenMenuKey(null); void onToggleSkipSlide(slide); }}
                              />
                            )}
                            {onToggleExtractSlide && (
                              <MenuItem
                                icon={<AppIcon name={isIncluded ? "folderInput" : "fileText"} size={13} />}
                                text={isIncluded ? "Inline into deck.md" : "Extract to slides/"}
                                onClick={() => { setOpenMenuKey(null); void onToggleExtractSlide(slide); }}
                              />
                            )}
                            {onReorderSlide && slides.length > 1 && (
                              <>
                                <MenuDivider />
                                <MenuItem
                                  icon={<AppIcon name="arrowUp" size={13} />}
                                  text="Move up"
                                  disabled={idx === 0}
                                  onClick={() => { setOpenMenuKey(null); moveSlideByDelta(idx, -1); }}
                                />
                                <MenuItem
                                  icon={<AppIcon name="arrowDown" size={13} />}
                                  text="Move down"
                                  disabled={idx === slides.length - 1}
                                  onClick={() => { setOpenMenuKey(null); moveSlideByDelta(idx, 1); }}
                                />
                              </>
                            )}
                            {canDelete && (
                              <>
                                <MenuDivider />
                                <MenuItem
                                  icon={<AppIcon name="trash" size={13} />}
                                  intent="danger"
                                  text="Delete slide"
                                  onClick={() => { setOpenMenuKey(null); void onDeleteSlide!(slide.id); }}
                                />
                              </>
                            )}
                          </Menu>
                        }
                      >
                        <Button
                          size="small"
                          minimal
                          icon={<AppIcon name="ellipsis" size={11} />}
                          aria-label={`More actions for slide ${idx + 1}`}
                        />
                      </PopoverNext>
                    </div>
                  )}
                </div>
              </div>
            );
          })}
        </div>
      </aside>
    );
  }

  const submitNewPage = () => {
    const trimmed = newPageName.trim();
    setAddingPage(false);
    setNewPageName("");
    if (trimmed) void onAddPage?.(trimmed);
  };

  const submitNewBoard = (pageId: string) => {
    const trimmed = newBoardTitle.trim();
    setAddingBoardForPage(null);
    setNewBoardTitle("");
    if (trimmed) void onAddArtboard?.(pageId, trimmed);
  };

  const submitRenamePage = () => {
    if (!renamingPage) return;
    const { id, draft } = renamingPage;
    setRenamingPage(null);
    const trimmed = draft.trim();
    if (trimmed) void onRenamePage?.(id, trimmed);
  };

  const submitRenameBoard = () => {
    if (!renamingBoard) return;
    const { id, draft } = renamingBoard;
    setRenamingBoard(null);
    const trimmed = draft.trim();
    if (trimmed) void onRenameArtboard?.(id, trimmed);
  };

  const reorderPageIds = (sourcePageId: string, targetPageId: string, position: "before" | "after") => {
    if (!onReorderPages || sourcePageId === targetPageId) return;
    const ids = board.pages.map(p => p.id);
    const without = ids.filter(id => id !== sourcePageId);
    const targetIdx = without.indexOf(targetPageId);
    if (targetIdx < 0) return;
    const insertAt = position === "before" ? targetIdx : targetIdx + 1;
    without.splice(insertAt, 0, sourcePageId);
    if (without.every((id, i) => id === ids[i])) return;
    void onReorderPages(without);
  };

  const movePageByDelta = (pageIndex: number, delta: -1 | 1) => {
    if (!onReorderPages) return;
    const nextIdx = pageIndex + delta;
    if (nextIdx < 0 || nextIdx >= board.pages.length) return;
    const ids = board.pages.map(p => p.id);
    const [moved] = ids.splice(pageIndex, 1);
    ids.splice(nextIdx, 0, moved!);
    void onReorderPages(ids);
  };

  const moveBoardRelative = (boardId: string, targetPageId: string, targetBoardId: string | null, position: "before" | "after") => {
    if (!onOrganizeArtboard) return;
    const currentBoardsOnTarget = board.artboards.filter(b => b.page === targetPageId);
    if (targetBoardId === null) {
      const alreadyLastOnTarget = currentBoardsOnTarget.at(-1)?.id === boardId;
      if (alreadyLastOnTarget) return;
      void onOrganizeArtboard(boardId, targetPageId, null);
      return;
    }
    if (boardId === targetBoardId) return;
    const without = currentBoardsOnTarget.filter(b => b.id !== boardId);
    const targetIdx = without.findIndex(b => b.id === targetBoardId);
    if (targetIdx < 0) return;
    const insertAt = position === "before" ? targetIdx : targetIdx + 1;
    const beforeId = insertAt < without.length ? without[insertAt]!.id : null;
    const currentIdx = currentBoardsOnTarget.findIndex(b => b.id === boardId);
    if (currentIdx >= 0 && currentIdx === insertAt) return;
    void onOrganizeArtboard(boardId, targetPageId, beforeId);
  };

  const moveBoardByDelta = (boardsOnPage: readonly BoardArtboard[], pageId: string, boardIndex: number, delta: -1 | 1) => {
    if (!onOrganizeArtboard) return;
    const targetIdx = boardIndex + delta;
    if (targetIdx < 0 || targetIdx >= boardsOnPage.length) return;
    const moving = boardsOnPage[boardIndex]!;
    if (delta < 0) {
      void onOrganizeArtboard(moving.id, pageId, boardsOnPage[targetIdx]!.id);
    } else {
      const afterTarget = boardsOnPage[targetIdx + 1]?.id ?? null;
      void onOrganizeArtboard(moving.id, pageId, afterTarget);
    }
  };

  return (
    <aside className="stage-rail" aria-label="Pages navigation" style={width ? { width, maxWidth: "40%" } : undefined}>
      <div className="stage-rail-head">
        <span className="stage-rail-title">Pages</span>
        <div className="stage-rail-head-actions">
          {onAddPage && (
            <Tooltip content="Add page">
              <Button
                size="small"
                minimal
                icon={<AppIcon name="plus" size={13} />}
                aria-label="Add page"
                onClick={() => { setAddingPage(v => !v); setNewPageName(""); }}
              />
            </Tooltip>
          )}
          <Tooltip content="Hide pages rail">
            <Button size="small" minimal icon={<AppIcon name="sidebar" size={13} />} aria-label="Collapse pages rail" onClick={onToggleCollapse} />
          </Tooltip>
        </div>
      </div>

      {addingPage && onAddPage && (
        <div className="stage-rail-inline-form">
          <InputGroup
            size="small"
            autoFocus
            placeholder="Page name (e.g. Brand)…"
            value={newPageName}
            onValueChange={setNewPageName}
            onKeyDown={e => {
              if (e.key === "Enter") { e.preventDefault(); submitNewPage(); }
              else if (e.key === "Escape") { e.preventDefault(); setAddingPage(false); }
            }}
            onBlur={submitNewPage}
          />
        </div>
      )}

      <div className="stage-rail-list" role="tree" aria-label="Board pages and artboards">
        {board.pages.map((page, pageIndex) => {
          const boards = board.artboards.filter(b => b.page === page.id);
          const isCurrentPage = page.id === activePage;
          const isRenamingThisPage = renamingPage?.id === page.id;
          const deletablePage = Boolean(onDeletePage && canDeletePage?.(page.id));
          const pageMenuKey = `page:${page.id}`;
          const isPageMenuOpen = openMenuKey === pageMenuKey;
          const canDragPage = Boolean(onReorderPages && board.pages.length > 1 && !isRenamingThisPage);
          const pageDropPos = dropTarget?.kind === "page-order" && dropTarget.pageId === page.id ? dropTarget.position : undefined;
          const pageDropInto = dropTarget?.kind === "board-into-page" && dropTarget.pageId === page.id ? true : undefined;
          const hasPageMenu = Boolean(onRenamePage || onAddArtboard || (onReorderPages && board.pages.length > 1) || deletablePage);

          return (
            <div
              key={page.id}
              className="stage-rail-page"
              data-active={isCurrentPage || undefined}
              data-dragging={(dragItem?.kind === "page" && dragItem.id === page.id) || undefined}
              data-drop-position={pageDropPos}
              data-drop-into={pageDropInto}
            >
              <div
                className="stage-rail-page-row"
                data-menu-open={isPageMenuOpen || undefined}
                draggable={canDragPage}
                onDragStart={e => {
                  if (!canDragPage) return;
                  e.stopPropagation();
                  e.dataTransfer.effectAllowed = "move";
                  e.dataTransfer.setData("text/plain", `page:${page.id}`);
                  setDragItem({ kind: "page", id: page.id });
                }}
                onDragEnd={clearDrag}
                onDragOver={e => {
                  if (!dragItem) return;
                  if (dragItem.kind === "page" && onReorderPages && dragItem.id !== page.id) {
                    e.preventDefault();
                    e.dataTransfer.dropEffect = "move";
                    const rect = e.currentTarget.getBoundingClientRect();
                    const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                    setDropTarget({ kind: "page-order", pageId: page.id, position });
                  } else if (dragItem.kind === "board" && onOrganizeArtboard) {
                    e.preventDefault();
                    e.dataTransfer.dropEffect = "move";
                    setDropTarget({ kind: "board-into-page", pageId: page.id });
                  }
                }}
                onDragLeave={e => {
                  if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                    setDropTarget(prev =>
                      (prev?.kind === "page-order" && prev.pageId === page.id)
                      || (prev?.kind === "board-into-page" && prev.pageId === page.id)
                        ? null
                        : prev,
                    );
                  }
                }}
                onDrop={e => {
                  if (!dragItem) return;
                  e.preventDefault();
                  e.stopPropagation();
                  if (dragItem.kind === "page" && dragItem.id !== page.id) {
                    const rect = e.currentTarget.getBoundingClientRect();
                    const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                    reorderPageIds(dragItem.id, page.id, position);
                  } else if (dragItem.kind === "board") {
                    moveBoardRelative(dragItem.id, page.id, null, "after");
                  }
                  clearDrag();
                }}
              >
                {isRenamingThisPage ? (
                  <InputGroup
                    size="small"
                    autoFocus
                    fill
                    value={renamingPage.draft}
                    onValueChange={v => setRenamingPage(prev => prev ? { ...prev, draft: v } : null)}
                    onKeyDown={e => {
                      if (e.key === "Enter") { e.preventDefault(); submitRenamePage(); }
                      else if (e.key === "Escape") { e.preventDefault(); setRenamingPage(null); }
                    }}
                    onBlur={submitRenamePage}
                  />
                ) : (
                  <>
                    <button
                      type="button"
                      className="stage-rail-page-btn"
                      aria-current={isCurrentPage ? "page" : undefined}
                      onClick={() => onSelectPage(page.id)}
                      onDoubleClick={() => { if (onRenamePage) setRenamingPage({ id: page.id, draft: page.name }); }}
                      onKeyDown={e => {
                        if (e.key === "F2" && onRenamePage) {
                          e.preventDefault();
                          setRenamingPage({ id: page.id, draft: page.name });
                        }
                      }}
                      title={
                        [
                          page.name,
                          onRenamePage ? "double-click or F2 to rename" : null,
                          canDragPage ? "drag to reorder" : null,
                        ].filter(Boolean).join(" · ")
                      }
                    >
                      <AppIcon name="folder" size={13} />
                      <span className="stage-rail-page-name">{page.name}</span>
                      <Tag minimal round className="stage-rail-page-count">{boards.length}</Tag>
                    </button>
                    {(onRenamePage || onAddArtboard || hasPageMenu) && (
                      <div className="stage-rail-row-actions">
                        {onRenamePage && (
                          <Tooltip content={`Rename ${page.name} (F2)`}>
                            <Button
                              size="small"
                              minimal
                              icon={<AppIcon name="edit" size={10} />}
                              aria-label={`Rename page ${page.name}`}
                              onClick={e => {
                                e.stopPropagation();
                                setRenamingPage({ id: page.id, draft: page.name });
                              }}
                            />
                          </Tooltip>
                        )}
                        {onAddArtboard && (
                          <Tooltip content={`Add Markdown doc to ${page.name}`}>
                            <Button
                              size="small"
                              minimal
                              icon={<AppIcon name="plus" size={11} />}
                              aria-label={`Add artboard to ${page.name}`}
                              onClick={e => {
                                e.stopPropagation();
                                setAddingBoardForPage(prev => prev === page.id ? null : page.id);
                                setNewBoardTitle("");
                              }}
                            />
                          </Tooltip>
                        )}
                        {hasPageMenu && (
                          <PopoverNext
                            isOpen={isPageMenuOpen}
                            onInteraction={nextOpen => setOpenMenuKey(nextOpen ? pageMenuKey : null)}
                            placement="bottom-end"
                            arrow={false}
                            content={
                              <Menu>
                                {onRenamePage && (
                                  <MenuItem
                                    icon={<AppIcon name="edit" size={13} />}
                                    text="Rename page"
                                    label="F2"
                                    onClick={() => { setOpenMenuKey(null); setRenamingPage({ id: page.id, draft: page.name }); }}
                                  />
                                )}
                                {onAddArtboard && (
                                  <MenuItem
                                    icon={<AppIcon name="plus" size={13} />}
                                    text="Add Markdown doc"
                                    onClick={() => { setOpenMenuKey(null); setAddingBoardForPage(page.id); setNewBoardTitle(""); }}
                                  />
                                )}
                                {onReorderPages && board.pages.length > 1 && (
                                  <>
                                    <MenuDivider />
                                    <MenuItem
                                      icon={<AppIcon name="arrowUp" size={13} />}
                                      text="Move page up"
                                      disabled={pageIndex === 0}
                                      onClick={() => { setOpenMenuKey(null); movePageByDelta(pageIndex, -1); }}
                                    />
                                    <MenuItem
                                      icon={<AppIcon name="arrowDown" size={13} />}
                                      text="Move page down"
                                      disabled={pageIndex === board.pages.length - 1}
                                      onClick={() => { setOpenMenuKey(null); movePageByDelta(pageIndex, 1); }}
                                    />
                                  </>
                                )}
                                {deletablePage && (
                                  <>
                                    <MenuDivider />
                                    <MenuItem
                                      icon={<AppIcon name="trash" size={13} />}
                                      intent="danger"
                                      text="Delete page"
                                      onClick={() => { setOpenMenuKey(null); void onDeletePage?.(page.id); }}
                                    />
                                  </>
                                )}
                              </Menu>
                            }
                          >
                            <Button
                              size="small"
                              minimal
                              icon={<AppIcon name="ellipsis" size={11} />}
                              aria-label={`More actions for page ${page.name}`}
                            />
                          </PopoverNext>
                        )}
                      </div>
                    )}
                  </>
                )}
              </div>

              {addingBoardForPage === page.id && onAddArtboard && (
                <div className="stage-rail-inline-form stage-rail-inline-form-nested">
                  <InputGroup
                    size="small"
                    autoFocus
                    placeholder="New Markdown doc title…"
                    value={newBoardTitle}
                    onValueChange={setNewBoardTitle}
                    onKeyDown={e => {
                      if (e.key === "Enter") { e.preventDefault(); submitNewBoard(page.id); }
                      else if (e.key === "Escape") { e.preventDefault(); setAddingBoardForPage(null); }
                    }}
                    onBlur={() => submitNewBoard(page.id)}
                  />
                </div>
              )}

              <div className="stage-rail-boards" role="group">
                {boards.map((b, boardIndex) => {
                  const selected = selectedSet.has(b.id);
                  const isDoc = Boolean(b.docId && b.docKind);
                  const isEditing = editingBoardId === b.id;
                  const isRenamingThisBoard = renamingBoard?.id === b.id;
                  const canDelete = Boolean(onDeleteArtboard && board.artboards.length > 1);
                  const canDragBoard = Boolean(onOrganizeArtboard && !isRenamingThisBoard);
                  const otherPages = board.pages.filter(p => p.id !== page.id);
                  const boardMenuKey = `board:${b.id}`;
                  const isBoardMenuOpen = openMenuKey === boardMenuKey;
                  const boardDropPos = dropTarget?.kind === "board-order" && dropTarget.boardId === b.id ? dropTarget.position : undefined;
                  const hasBoardMenu = Boolean(
                    (isDoc && onEditArtboard)
                    || onRenameArtboard
                    || (onOrganizeArtboard && (boards.length > 1 || otherPages.length > 0))
                    || canDelete,
                  );

                  const tooltipParts = [b.title];
                  if (isDoc && b.docPath) tooltipParts.push(b.docPath);
                  if (onRenameArtboard) tooltipParts.push("double-click or F2 to rename");
                  if (canDragBoard) tooltipParts.push("drag to reorder or move to another page");

                  return (
                    <div
                      key={b.id}
                      className="stage-rail-board-row"
                      data-doc={isDoc || undefined}
                      data-editing={isEditing || undefined}
                      data-selected={selected || undefined}
                      data-menu-open={isBoardMenuOpen || undefined}
                      data-dragging={(dragItem?.kind === "board" && dragItem.id === b.id) || undefined}
                      data-drop-position={boardDropPos}
                      draggable={canDragBoard}
                      onDragStart={e => {
                        if (!canDragBoard) return;
                        e.stopPropagation();
                        e.dataTransfer.effectAllowed = "move";
                        e.dataTransfer.setData("text/plain", `board:${b.id}`);
                        setDragItem({ kind: "board", id: b.id, pageId: page.id });
                      }}
                      onDragEnd={clearDrag}
                      onDragOver={e => {
                        if (!dragItem || dragItem.kind !== "board" || !onOrganizeArtboard || dragItem.id === b.id) return;
                        e.preventDefault();
                        e.stopPropagation();
                        e.dataTransfer.dropEffect = "move";
                        const rect = e.currentTarget.getBoundingClientRect();
                        const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                        setDropTarget({ kind: "board-order", boardId: b.id, pageId: page.id, position });
                      }}
                      onDragLeave={e => {
                        if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
                          setDropTarget(prev => prev?.kind === "board-order" && prev.boardId === b.id ? null : prev);
                        }
                      }}
                      onDrop={e => {
                        if (!dragItem || dragItem.kind !== "board" || dragItem.id === b.id) return;
                        e.preventDefault();
                        e.stopPropagation();
                        const rect = e.currentTarget.getBoundingClientRect();
                        const position = (e.clientY - rect.top) < rect.height / 2 ? "before" : "after";
                        moveBoardRelative(dragItem.id, page.id, b.id, position);
                        clearDrag();
                      }}
                    >
                      {isRenamingThisBoard ? (
                        <InputGroup
                          size="small"
                          autoFocus
                          fill
                          value={renamingBoard.draft}
                          onValueChange={v => setRenamingBoard(prev => prev ? { ...prev, draft: v } : null)}
                          onKeyDown={e => {
                            if (e.key === "Enter") { e.preventDefault(); submitRenameBoard(); }
                            else if (e.key === "Escape") { e.preventDefault(); setRenamingBoard(null); }
                          }}
                          onBlur={submitRenameBoard}
                        />
                      ) : (
                        <>
                          <button
                            type="button"
                            className="stage-rail-board-btn"
                            data-selected={selected || undefined}
                            data-doc={isDoc || undefined}
                            data-editing={isEditing || undefined}
                            onClick={e => onSelectArtboard(b.id, page.id, e.shiftKey)}
                            onDoubleClick={() => { if (onRenameArtboard) setRenamingBoard({ id: b.id, draft: b.title }); }}
                            onKeyDown={e => {
                              if (e.key === "F2" && onRenameArtboard) {
                                e.preventDefault();
                                setRenamingBoard({ id: b.id, draft: b.title });
                              }
                            }}
                            title={tooltipParts.join(" · ")}
                          >
                            <AppIcon
                              name={isDoc ? "notes" : "file"}
                              size={isDoc ? 12 : 11}
                              className={isDoc ? "stage-rail-board-doc-icon" : undefined}
                            />
                            <span className="stage-rail-board-title">{b.title}</span>
                            {b.mode ? (
                              <span className="stage-rail-board-mode">{b.mode}</span>
                            ) : isDoc ? (
                              <span className="stage-rail-board-doc-badge" aria-label="Editable Markdown document">
                                {isEditing ? "Editing" : "MD"}
                              </span>
                            ) : null}
                          </button>
                          {((isDoc && onEditArtboard) || onRenameArtboard || hasBoardMenu) && (
                            <div className="stage-rail-row-actions">
                              {isDoc && onEditArtboard ? (
                                <Tooltip content={b.docPath ? `Edit ${b.docPath}` : `Edit ${b.title}`}>
                                  <Button
                                    size="small"
                                    minimal
                                    icon={<AppIcon name="edit" size={10} />}
                                    aria-label={`Edit ${b.title}`}
                                    onClick={e => {
                                      e.stopPropagation();
                                      onEditArtboard(b);
                                    }}
                                  />
                                </Tooltip>
                              ) : onRenameArtboard ? (
                                <Tooltip content={`Rename ${b.title} (F2)`}>
                                  <Button
                                    size="small"
                                    minimal
                                    icon={<AppIcon name="edit" size={10} />}
                                    aria-label={`Rename ${b.title}`}
                                    onClick={e => {
                                      e.stopPropagation();
                                      setRenamingBoard({ id: b.id, draft: b.title });
                                    }}
                                  />
                                </Tooltip>
                              ) : null}
                              {hasBoardMenu && (
                                <PopoverNext
                                  isOpen={isBoardMenuOpen}
                                  onInteraction={nextOpen => setOpenMenuKey(nextOpen ? boardMenuKey : null)}
                                  placement="bottom-end"
                                  arrow={false}
                                  content={
                                    <Menu>
                                      {isDoc && onEditArtboard && (
                                        <MenuItem
                                          icon={<AppIcon name="notes" size={13} />}
                                          text="Edit Markdown"
                                          onClick={() => { setOpenMenuKey(null); onEditArtboard(b); }}
                                        />
                                      )}
                                      {onRenameArtboard && (
                                        <MenuItem
                                          icon={<AppIcon name="edit" size={13} />}
                                          text="Rename"
                                          label="F2"
                                          onClick={() => { setOpenMenuKey(null); setRenamingBoard({ id: b.id, draft: b.title }); }}
                                        />
                                      )}
                                      {onOrganizeArtboard && otherPages.length > 0 && (
                                        <MenuItem icon={<AppIcon name="folderInput" size={13} />} text="Move to page">
                                          {otherPages.map(targetPage => (
                                            <MenuItem
                                              key={targetPage.id}
                                              icon={<AppIcon name="folder" size={13} />}
                                              text={targetPage.name}
                                              onClick={() => {
                                                setOpenMenuKey(null);
                                                void onOrganizeArtboard(b.id, targetPage.id, null);
                                              }}
                                            />
                                          ))}
                                        </MenuItem>
                                      )}
                                      {onOrganizeArtboard && boards.length > 1 && (
                                        <>
                                          <MenuDivider />
                                          <MenuItem
                                            icon={<AppIcon name="arrowUp" size={13} />}
                                            text="Move up"
                                            disabled={boardIndex === 0}
                                            onClick={() => { setOpenMenuKey(null); moveBoardByDelta(boards, page.id, boardIndex, -1); }}
                                          />
                                          <MenuItem
                                            icon={<AppIcon name="arrowDown" size={13} />}
                                            text="Move down"
                                            disabled={boardIndex === boards.length - 1}
                                            onClick={() => { setOpenMenuKey(null); moveBoardByDelta(boards, page.id, boardIndex, 1); }}
                                          />
                                        </>
                                      )}
                                      {canDelete && (
                                        <>
                                          <MenuDivider />
                                          <MenuItem
                                            icon={<AppIcon name="trash" size={13} />}
                                            intent="danger"
                                            text={isDoc && b.docId !== "overview" && b.docPath ? "Delete doc" : "Remove artboard"}
                                            onClick={() => { setOpenMenuKey(null); void onDeleteArtboard!(b.id); }}
                                          />
                                        </>
                                      )}
                                    </Menu>
                                  }
                                >
                                  <Button
                                    size="small"
                                    minimal
                                    icon={<AppIcon name="ellipsis" size={11} />}
                                    aria-label={`More actions for ${b.title}`}
                                  />
                                </PopoverNext>
                              )}
                            </div>
                          )}
                        </>
                      )}
                    </div>
                  );
                })}
              </div>
            </div>
          );
        })}
      </div>
    </aside>
  );
}
