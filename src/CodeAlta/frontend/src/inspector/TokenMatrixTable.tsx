import { Fragment, useMemo, useState } from "react";
import { Button, HTMLSelect, InputGroup, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";

export type TokenMatrixRow = Readonly<{
  path: string;
  type: string;
  group: string;
  cssVariable: string;
  valuesByMode: Readonly<Record<string, Readonly<{ authored: string; resolved: string; isAlias?: boolean }>>>;
}>;

const groupOrder: readonly string[] = ["color", "typography", "font", "space", "radius", "shadow", "motion", "border"];

function groupLabel(group: string): string {
  switch (group) {
    case "color": return "Color";
    case "typography": return "Typography";
    case "font": return "Font";
    case "space": return "Spacing";
    case "radius": return "Border Radius";
    case "shadow": return "Shadow";
    case "motion": return "Motion";
    case "border": return "Border";
    default: return group ? group[0]!.toUpperCase() + group.slice(1) : "Other";
  }
}

function shortTokenName(path: string, group: string): string {
  const prefix = `${group}.`;
  return path.startsWith(prefix) ? path.slice(prefix.length) : path;
}

function formatAlias(authored: string): string {
  const m = /^\{(.+)\}$/u.exec(authored.trim());
  if (!m) return authored;
  const target = m[1]!;
  return `→ ${target.replace(/^color\./u, "")}`;
}

/** Compact multi-mode token matrix table (`Token | Light | Dark | ...`) grouped by category with search, group filter, inline swatches, and click-to-edit. */
export function TokenMatrixTable({
  modes,
  rows,
  selectedPath,
  onSelect,
  onEditCell,
  onDelete,
  onAddToken,
}: Readonly<{
  modes: readonly string[];
  rows: readonly TokenMatrixRow[];
  selectedPath?: string | null;
  onSelect?: (path: string) => void;
  onEditCell?: (path: string, mode: string, nextValue: string) => void;
  onDelete?: (path: string) => void;
  onAddToken?: () => void;
}>) {
  const [query, setQuery] = useState("");
  const [groupFilter, setGroupFilter] = useState("all");
  const [editing, setEditing] = useState<Readonly<{ path: string; mode: string; draft: string }> | null>(null);
  const [confirmDeletePath, setConfirmDeletePath] = useState<string | null>(null);

  const groups = useMemo(() => {
    const set = new Set<string>();
    for (const r of rows) set.add(r.group);
    return [...set].sort((a, b) => {
      const ia = groupOrder.indexOf(a);
      const ib = groupOrder.indexOf(b);
      if (ia !== -1 || ib !== -1) return (ia === -1 ? 99 : ia) - (ib === -1 ? 99 : ib);
      return a.localeCompare(b);
    });
  }, [rows]);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    return rows.filter(r => {
      if (groupFilter !== "all" && r.group !== groupFilter) return false;
      if (!q) return true;
      if (r.path.toLowerCase().includes(q) || r.cssVariable.toLowerCase().includes(q)) return true;
      return Object.values(r.valuesByMode).some(v => v.resolved.toLowerCase().includes(q) || v.authored.toLowerCase().includes(q));
    });
  }, [rows, query, groupFilter]);

  const groupedSections = useMemo(() => {
    const byGroup = new Map<string, TokenMatrixRow[]>();
    for (const row of filtered) {
      const list = byGroup.get(row.group);
      if (list) list.push(row);
      else byGroup.set(row.group, [row]);
    }
    return groups
      .filter(g => byGroup.has(g))
      .map(g => ({ group: g, label: groupLabel(g), items: byGroup.get(g)! }));
  }, [filtered, groups]);

  const commitEdit = () => {
    if (!editing) return;
    const trimmed = editing.draft.trim();
    const { path, mode } = editing;
    setEditing(null);
    if (trimmed) onEditCell?.(path, mode, trimmed);
  };

  const colCount = modes.length + (onDelete ? 2 : 1);

  return (
    <div className="ca-token-matrix">
      <div className="ca-token-matrix-bar">
        <InputGroup size="small" leftIcon="search" placeholder="Filter tokens…" value={query} onValueChange={setQuery} fill />
        <HTMLSelect minimal className="ca-token-matrix-group-select" value={groupFilter} aria-label="Filter token group" onChange={e => setGroupFilter(e.currentTarget.value)}>
          <option value="all">All ({rows.length})</option>
          {groups.map(g => <option key={g} value={g}>{groupLabel(g)}</option>)}
        </HTMLSelect>
        {onAddToken && (
          <Tooltip content="Add new token">
            <Button size="small" icon={<AppIcon name="plus" size={13} />} aria-label="Add token" onClick={onAddToken} />
          </Tooltip>
        )}
      </div>

      <div className="ca-token-matrix-scroll">
        <table className="ca-token-matrix-table">
          <thead>
            <tr>
              <th>Token</th>
              {modes.map(m => <th key={m}>{m}</th>)}
              {onDelete && <th className="ca-token-matrix-actions-col" />}
            </tr>
          </thead>
          <tbody>
            {groupedSections.map(section => (
              <Fragment key={section.group}>
                <tr className="ca-token-group-header">
                  <td colSpan={colCount}>
                    <span>{section.label}</span>
                    <span className="ca-token-group-count">{section.items.length}</span>
                  </td>
                </tr>
                {section.items.map(row => {
                  const isSelected = selectedPath === row.path;
                  const isConfirming = confirmDeletePath === row.path;
                  const shortName = shortTokenName(row.path, row.group);
                  return (
                    <tr
                      key={row.path}
                      className={[isSelected ? "is-selected" : "", isConfirming ? "is-confirming-delete" : ""].filter(Boolean).join(" ") || undefined}
                      onClick={() => onSelect?.(row.path)}
                    >
                      <td className="ca-token-matrix-name" title={`${row.path} (${row.cssVariable}) · ${row.type}`}>
                        <span className="ca-token-path">{shortName}</span>
                      </td>
                      {modes.map(mode => {
                        const cell = row.valuesByMode[mode];
                        const isEdit = editing?.path === row.path && editing?.mode === mode;
                        return (
                          <td
                            key={mode}
                            className="ca-token-matrix-cell"
                            onDoubleClick={e => {
                              e.stopPropagation();
                              if (onEditCell && cell) setEditing({ path: row.path, mode, draft: cell.authored });
                            }}
                          >
                            {isEdit ? (
                              <InputGroup
                                size="small"
                                autoFocus
                                value={editing.draft}
                                onValueChange={v => setEditing(prev => prev ? { ...prev, draft: v } : null)}
                                onKeyDown={e => {
                                  if (e.key === "Enter") { e.preventDefault(); commitEdit(); }
                                  else if (e.key === "Escape") { e.preventDefault(); setEditing(null); }
                                }}
                                onBlur={commitEdit}
                              />
                            ) : cell ? (
                              <span
                                className="ca-token-cell-val"
                                title={cell.isAlias ? `${cell.authored} → ${cell.resolved}` : cell.resolved}
                              >
                                {row.type === "color" && <span className="ca-swatch-chip" style={{ background: cell.resolved }} />}
                                <code className={cell.isAlias ? "ca-token-cell-code is-alias" : "ca-token-cell-code"}>
                                  {cell.isAlias ? formatAlias(cell.authored) : cell.resolved}
                                </code>
                              </span>
                            ) : (
                              <span className="ca-token-cell-empty">—</span>
                            )}
                          </td>
                        );
                      })}
                      {onDelete && (
                        <td className="ca-token-matrix-actions-col" onClick={e => e.stopPropagation()}>
                          {isConfirming ? (
                            <span className="ca-token-confirm-group">
                              <Button
                                size="small"
                                intent="danger"
                                onClick={() => {
                                  setConfirmDeletePath(null);
                                  onDelete(row.path);
                                }}
                              >
                                Delete
                              </Button>
                              <Tooltip content="Cancel">
                                <Button
                                  size="small"
                                  minimal
                                  icon={<AppIcon name="close" size={11} />}
                                  aria-label="Cancel delete"
                                  onClick={() => setConfirmDeletePath(null)}
                                />
                              </Tooltip>
                            </span>
                          ) : (
                            <Tooltip content={`Delete ${row.path}`}>
                              <Button
                                size="small"
                                minimal
                                className="ca-token-delete-btn"
                                icon={<AppIcon name="trash" size={12} />}
                                aria-label={`Delete ${row.path}`}
                                onClick={() => setConfirmDeletePath(row.path)}
                              />
                            </Tooltip>
                          )}
                        </td>
                      )}
                    </tr>
                  );
                })}
              </Fragment>
            ))}
            {filtered.length === 0 && (
              <tr>
                <td colSpan={colCount} className="ca-token-matrix-empty">
                  No tokens match “{query}”.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </div>
  );
}
