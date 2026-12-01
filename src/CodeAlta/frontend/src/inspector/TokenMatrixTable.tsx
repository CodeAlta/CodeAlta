import { useMemo, useState } from "react";
import { Button, HTMLSelect, InputGroup, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";

export type TokenMatrixRow = Readonly<{
  path: string;
  type: string;
  group: string;
  cssVariable: string;
  valuesByMode: Readonly<Record<string, Readonly<{ authored: string; resolved: string; isAlias?: boolean }>>>;
}>;

/** Compact multi-mode token matrix table (`Token | Light | Dark | ...`) with search, group filter, inline swatches, and click-to-edit. */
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

  const groups = useMemo(() => {
    const set = new Set<string>();
    for (const r of rows) set.add(r.group);
    return [...set].sort();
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

  const commitEdit = () => {
    if (!editing) return;
    const trimmed = editing.draft.trim();
    const { path, mode } = editing;
    setEditing(null);
    if (trimmed) onEditCell?.(path, mode, trimmed);
  };

  return (
    <div className="ca-token-matrix">
      <div className="ca-token-matrix-bar">
        <InputGroup size="small" leftIcon="search" placeholder="Filter tokens…" value={query} onValueChange={setQuery} fill />
        <HTMLSelect minimal value={groupFilter} aria-label="Filter token group" onChange={e => setGroupFilter(e.currentTarget.value)}>
          <option value="all">All ({rows.length})</option>
          {groups.map(g => <option key={g} value={g}>{g}</option>)}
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
            {filtered.map(row => {
              const isSelected = selectedPath === row.path;
              return (
                <tr key={row.path} className={isSelected ? "is-selected" : undefined} onClick={() => onSelect?.(row.path)}>
                  <td className="ca-token-matrix-name" title={`${row.path} (${row.cssVariable})`}>
                    <span className="ca-token-path">{row.path}</span>
                    <Tag minimal className="ca-token-type-pill">{row.type}</Tag>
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
                          <span className="ca-token-cell-val" title={cell.isAlias ? `${cell.authored} → ${cell.resolved}` : cell.resolved}>
                            {row.type === "color" && <span className="ca-swatch-chip" style={{ background: cell.resolved }} />}
                            <code className="ca-token-cell-code">{cell.isAlias ? cell.authored : cell.resolved}</code>
                          </span>
                        ) : (
                          <span className="ca-token-cell-empty">—</span>
                        )}
                      </td>
                    );
                  })}
                  {onDelete && (
                    <td className="ca-token-matrix-actions-col">
                      <Button
                        size="small"
                        minimal
                        icon={<AppIcon name="trash" size={12} />}
                        aria-label={`Delete ${row.path}`}
                        onClick={e => { e.stopPropagation(); onDelete(row.path); }}
                      />
                    </td>
                  )}
                </tr>
              );
            })}
            {filtered.length === 0 && (
              <tr>
                <td colSpan={modes.length + (onDelete ? 2 : 1)} className="ca-token-matrix-empty">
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
