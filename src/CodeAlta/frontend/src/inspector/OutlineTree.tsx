import { useMemo, useState } from "react";
import { Tree, type TreeNodeInfo } from "@blueprintjs/core";

export type OutlineItem = Readonly<{
  id: string;
  label: string;
  secondaryLabel?: string;
  swatch?: string | null;
  children?: readonly OutlineItem[];
}>;

/** Hierarchical Blueprint `Tree` outline for navigating token groups, components, pages, or layers. */
export function OutlineTree({
  items,
  selectedId,
  onSelect,
}: Readonly<{
  items: readonly OutlineItem[];
  selectedId?: string | null;
  onSelect: (id: string) => void;
}>) {
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set());

  const contents = useMemo<TreeNodeInfo[]>(() => {
    const build = (list: readonly OutlineItem[]): TreeNodeInfo[] =>
      list.map(item => ({
        id: item.id,
        label: (
          <span className="ca-outline-label">
            {item.swatch && <span className="ca-swatch-chip" style={{ background: item.swatch }} />}
            <span>{item.label}</span>
          </span>
        ),
        secondaryLabel: item.secondaryLabel ? <span className="ca-outline-secondary">{item.secondaryLabel}</span> : undefined,
        isSelected: selectedId === item.id,
        hasCaret: !!item.children && item.children.length > 0,
        isExpanded: !collapsed.has(item.id),
        childNodes: item.children ? build(item.children) : undefined,
      }));
    return build(items);
  }, [items, selectedId, collapsed]);

  return (
    <Tree
      compact
      className="ca-outline-tree"
      contents={contents}
      onNodeClick={node => onSelect(String(node.id))}
      onNodeExpand={node => setCollapsed(prev => { const n = new Set(prev); n.delete(String(node.id)); return n; })}
      onNodeCollapse={node => setCollapsed(prev => { const n = new Set(prev); n.add(String(node.id)); return n; })}
    />
  );
}
