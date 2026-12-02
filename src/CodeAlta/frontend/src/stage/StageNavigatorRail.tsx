import { useState } from "react";
import { Button, InputGroup, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { BoardArtboard, BoardManifest } from "./boardModel";

export type StageNavigatorRailProps = Readonly<{
  board: BoardManifest;
  activePage: string;
  selectedBoardId: string | null;
  editingBoardId?: string | null;
  collapsed: boolean;
  /** Optional width in pixels when resized by the user (`150`–`360`). */
  width?: number;
  onToggleCollapse: () => void;
  onSelectPage: (pageId: string) => void;
  onSelectArtboard: (boardId: string, pageId: string) => void;
  onEditArtboard?: (board: BoardArtboard) => void;
  onAddPage?: (name: string) => void | Promise<void>;
  onRenamePage?: (pageId: string, nextName: string) => void | Promise<void>;
  onDeletePage?: (pageId: string) => void | Promise<void>;
  canDeletePage?: (pageId: string) => boolean;
  onAddArtboard?: (pageId: string, title: string) => void | Promise<void>;
  onRenameArtboard?: (boardId: string, nextTitle: string) => void | Promise<void>;
  onDeleteArtboard?: (boardId: string) => void | Promise<void>;
}>;

/**
 * Collapsible Blueprint v6 left navigation rail listing the logical Pages & Artboards of a multi-page board manifest.
 * Supports adding, renaming, editing Markdown docs inline, and removing pages/artboards when the active artifact exposes board operations.
 */
export function StageNavigatorRail({
  board,
  activePage,
  selectedBoardId,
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
}: StageNavigatorRailProps) {
  const [addingPage, setAddingPage] = useState(false);
  const [newPageName, setNewPageName] = useState("");
  const [addingBoardForPage, setAddingBoardForPage] = useState<string | null>(null);
  const [newBoardTitle, setNewBoardTitle] = useState("");
  const [renamingPage, setRenamingPage] = useState<Readonly<{ id: string; draft: string }> | null>(null);
  const [renamingBoard, setRenamingBoard] = useState<Readonly<{ id: string; draft: string }> | null>(null);

  if (collapsed) {
    return (
      <aside className="stage-rail stage-rail-collapsed" aria-label="Pages navigation">
        <Tooltip content="Show pages rail" placement="right">
          <Button size="small" minimal icon={<AppIcon name="sidebar" size={14} />} aria-label="Expand pages rail" onClick={onToggleCollapse} />
        </Tooltip>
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
        {board.pages.map(page => {
          const boards = board.artboards.filter(b => b.page === page.id);
          const isCurrentPage = page.id === activePage;
          const isRenamingThisPage = renamingPage?.id === page.id;
          const deletablePage = Boolean(onDeletePage && canDeletePage?.(page.id));
          return (
            <div key={page.id} className="stage-rail-page" data-active={isCurrentPage || undefined}>
              <div className="stage-rail-page-row">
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
                      title={onRenamePage ? `${page.name} (double-click to rename)` : page.name}
                    >
                      <AppIcon name="folder" size={13} />
                      <span className="stage-rail-page-name">{page.name}</span>
                      <Tag minimal round>{boards.length}</Tag>
                    </button>
                    {(onAddArtboard || deletablePage) && (
                      <div className="stage-rail-row-actions">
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
                        {deletablePage && (
                          <Tooltip content={`Delete page ${page.name}`}>
                            <Button
                              size="small"
                              minimal
                              icon={<AppIcon name="trash" size={11} />}
                              aria-label={`Delete page ${page.name}`}
                              onClick={e => {
                                e.stopPropagation();
                                void onDeletePage?.(page.id);
                              }}
                            />
                          </Tooltip>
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
                {boards.map(b => {
                  const selected = selectedBoardId === b.id;
                  const isDoc = Boolean(b.docId && b.docKind);
                  const isEditing = editingBoardId === b.id;
                  const isRenamingThisBoard = renamingBoard?.id === b.id;
                  const canDelete = Boolean(onDeleteArtboard && board.artboards.length > 1);
                  const tooltipParts = [b.title];
                  if (isDoc && b.docPath) tooltipParts.push(b.docPath);
                  if (onRenameArtboard) tooltipParts.push("double-click to rename");
                  return (
                    <div
                      key={b.id}
                      className="stage-rail-board-row"
                      data-doc={isDoc || undefined}
                      data-editing={isEditing || undefined}
                      data-selected={selected || undefined}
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
                            onClick={() => onSelectArtboard(b.id, page.id)}
                            onDoubleClick={() => { if (onRenameArtboard) setRenamingBoard({ id: b.id, draft: b.title }); }}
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
                          {((isDoc && onEditArtboard) || canDelete) && (
                            <div className="stage-rail-row-actions">
                              {isDoc && onEditArtboard && (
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
                              )}
                              {canDelete && (
                                <Tooltip content={isDoc && b.docId !== "overview" && b.docPath ? `Delete ${b.docPath}` : `Remove ${b.title}`}>
                                  <Button
                                    size="small"
                                    minimal
                                    icon={<AppIcon name="close" size={10} />}
                                    aria-label={`Remove ${b.title}`}
                                    onClick={e => {
                                      e.stopPropagation();
                                      void onDeleteArtboard!(b.id);
                                    }}
                                  />
                                </Tooltip>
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
