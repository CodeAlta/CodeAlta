import { Button, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { BoardManifest } from "./boardModel";

export type StageNavigatorRailProps = Readonly<{
  board: BoardManifest;
  activePage: string;
  selectedBoardId: string | null;
  collapsed: boolean;
  onToggleCollapse: () => void;
  onSelectPage: (pageId: string) => void;
  onSelectArtboard: (boardId: string, pageId: string) => void;
}>;

/**
 * Collapsible Blueprint v6 left navigation rail listing the logical Pages & Artboards of a multi-page board manifest.
 * The `Board | Focus | Grid` view switch lives once in the artifact header bar (zero duplication).
 */
export function StageNavigatorRail({
  board,
  activePage,
  selectedBoardId,
  collapsed,
  onToggleCollapse,
  onSelectPage,
  onSelectArtboard,
}: StageNavigatorRailProps) {
  if (collapsed) {
    return (
      <aside className="stage-rail stage-rail-collapsed" aria-label="Pages navigation">
        <Tooltip content="Show pages rail" placement="right">
          <Button size="small" minimal icon={<AppIcon name="sidebar" size={14} />} aria-label="Expand pages rail" onClick={onToggleCollapse} />
        </Tooltip>
      </aside>
    );
  }

  return (
    <aside className="stage-rail" aria-label="Pages navigation">
      <div className="stage-rail-head">
        <span className="stage-rail-title">Pages</span>
        <Tooltip content="Hide pages rail">
          <Button size="small" minimal icon={<AppIcon name="sidebar" size={13} />} aria-label="Collapse pages rail" onClick={onToggleCollapse} />
        </Tooltip>
      </div>

      <div className="stage-rail-list" role="tree" aria-label="Board pages and artboards">
        {board.pages.map(page => {
          const boards = board.artboards.filter(b => b.page === page.id);
          const isCurrentPage = page.id === activePage;
          return (
            <div key={page.id} className="stage-rail-page" data-active={isCurrentPage || undefined}>
              <button
                type="button"
                className="stage-rail-page-btn"
                aria-current={isCurrentPage ? "page" : undefined}
                onClick={() => onSelectPage(page.id)}
              >
                <AppIcon name="folder" size={13} />
                <span className="stage-rail-page-name">{page.name}</span>
                <Tag minimal round>{boards.length}</Tag>
              </button>
              <div className="stage-rail-boards" role="group">
                {boards.map(b => {
                  const selected = selectedBoardId === b.id;
                  return (
                    <button
                      key={b.id}
                      type="button"
                      className="stage-rail-board-btn"
                      data-selected={selected || undefined}
                      onClick={() => onSelectArtboard(b.id, page.id)}
                    >
                      <AppIcon name="file" size={11} />
                      <span className="stage-rail-board-title">{b.title}</span>
                      {b.mode && <span className="stage-rail-board-mode">{b.mode}</span>}
                    </button>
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
