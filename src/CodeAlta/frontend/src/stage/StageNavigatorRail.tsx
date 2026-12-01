import { Button, SegmentedControl, Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { BoardManifest, StageViewMode } from "./boardModel";

export type StageNavigatorRailProps = Readonly<{
  board: BoardManifest;
  activePage: string;
  viewMode: StageViewMode;
  selectedBoardId: string | null;
  collapsed: boolean;
  onToggleCollapse: () => void;
  onSelectPage: (pageId: string) => void;
  onSelectArtboard: (artboardId: string, pageId: string) => void;
  onChangeViewMode: (mode: StageViewMode) => void;
}>;

/**
 * Shared Blueprint Left Navigation Rail for multi-page/multi-artboard artifacts (`design-system`, `slides`, `design`).
 * Displays view mode switcher (`Board | Focused | Grid`) and hierarchical Pages → Artboards navigation.
 */
export function StageNavigatorRail({
  board,
  activePage,
  viewMode,
  selectedBoardId,
  collapsed,
  onToggleCollapse,
  onSelectPage,
  onSelectArtboard,
  onChangeViewMode,
}: StageNavigatorRailProps) {
  if (collapsed) {
    return (
      <aside className="stage-rail stage-rail-collapsed" aria-label="Pages & Artboards">
        <Button variant="minimal" size="small" icon={<AppIcon name="sidebar" size={15} />} title="Expand Pages & Artboards" onClick={onToggleCollapse} />
      </aside>
    );
  }

  return (
    <aside className="stage-rail" aria-label="Pages & Artboards">
      <header className="stage-rail-head">
        <span className="stage-rail-title">Pages</span>
        <Button variant="minimal" size="small" icon={<AppIcon name="sidebar" size={14} />} title="Collapse rail" onClick={onToggleCollapse} />
      </header>
      <div className="stage-rail-mode">
        <SegmentedControl
          size="small"
          fill
          value={viewMode}
          onValueChange={val => onChangeViewMode(val as StageViewMode)}
          options={[
            { label: "Board", value: "board" },
            { label: "Focus", value: "focused" },
            { label: "Grid", value: "grid" },
          ]}
        />
      </div>
      <div className="stage-rail-list" role="tree" aria-label="Artifact pages and artboards">
        {board.pages.map(page => {
          const isCurrentPage = page.id === activePage;
          const boards = board.artboards.filter(b => b.page === page.id);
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
                      <span className="stage-rail-board-dot" data-mode={b.mode ?? undefined} />
                      <span className="stage-rail-board-title">{b.title}</span>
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
