import { Fragment, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Button, ButtonGroup, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { markdownHrefKind, markdownLinkActivation } from "../markdownLinks";
import {
  deleteTableColumn,
  deleteTableRow,
  insertTableColumn,
  insertTableRow,
  parseGfmTable,
  serializeGfmTable,
  setTableColumnAlignment,
  updateTableCell,
  type GfmTableModel,
  type TableAlignment,
} from "./tableModel";

export type TableWidgetProps = Readonly<{
  raw: string;
  readOnly: boolean;
  onCommit: (nextMarkdown: string) => void;
  onDeleteTable: () => void;
  onSwitchToRaw: () => void;
  onExitAbove: () => void;
  onExitBelow: () => void;
  onOpenLink?: (url: string, event: React.MouseEvent) => void;
  registerFlusher?: (fn: () => void) => () => void;
}>;

type CellCoord = Readonly<{ row: number; col: number }>; // row === -1 is header

type TableActionIconKind = "rowAbove" | "rowBelow" | "deleteRow" | "colLeft" | "colRight" | "deleteCol";

/** Crisp Lucide-matched 24×24 SVG icons for table row and column insertion/deletion. */
function TableActionIcon({ kind, size = 15 }: Readonly<{ kind: TableActionIconKind; size?: number }>) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.85}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {kind === "rowAbove" && (
        <>
          <rect x="3" y="14" width="18" height="6" rx="1.5" />
          <path d="M9 14v6M15 14v6" opacity="0.65" />
          <path d="M12 4v6M9 7h6" />
        </>
      )}
      {kind === "rowBelow" && (
        <>
          <rect x="3" y="4" width="18" height="6" rx="1.5" />
          <path d="M9 4v6M15 4v6" opacity="0.65" />
          <path d="M12 14v6M9 17h6" />
        </>
      )}
      {kind === "deleteRow" && (
        <>
          <rect x="3" y="5" width="18" height="6" rx="1.5" />
          <path d="M9 5v6M15 5v6" opacity="0.65" />
          <path d="M9.5 15l5 5M14.5 15l-5 5" />
        </>
      )}
      {kind === "colLeft" && (
        <>
          <rect x="14" y="3" width="6" height="18" rx="1.5" />
          <path d="M14 9h6M14 15h6" opacity="0.65" />
          <path d="M4 12h6M7 9v6" />
        </>
      )}
      {kind === "colRight" && (
        <>
          <rect x="4" y="3" width="6" height="18" rx="1.5" />
          <path d="M4 9h6M4 15h6" opacity="0.65" />
          <path d="M14 12h6M17 9v6" />
        </>
      )}
      {kind === "deleteCol" && (
        <>
          <rect x="5" y="3" width="6" height="18" rx="1.5" />
          <path d="M5 9h6M5 15h6" opacity="0.65" />
          <path d="M15 9.5l5 5M20 9.5l-5 5" />
        </>
      )}
    </svg>
  );
}

/**
 * Lightweight, safe React renderer for common inline Markdown inside table cells
 * (`code`, **bold**, *italic*, ~~strike~~, [links](url)) so inactive cells match rendered HTML.
 */
function renderCellInlineMarkdown(
  text: string,
  onOpenLink?: (url: string, event: React.MouseEvent) => void,
): ReactNode {
  if (!text) return "\u00a0";
  const nodes: ReactNode[] = [];
  const tokenRegex = /(`[^`]+`|\*\*[^*]+\*\*|__[^_]+__|~~[^~]+~~|\*[^*]+\*|_[^_]+_|\[[^\]]+\]\([^)]+\))/g;
  let lastIndex = 0;
  let key = 0;
  let match: RegExpExecArray | null;

  while ((match = tokenRegex.exec(text)) !== null) {
    if (match.index > lastIndex) {
      nodes.push(<Fragment key={key++}>{text.slice(lastIndex, match.index)}</Fragment>);
    }
    const token = match[0]!;
    if (token.startsWith("`") && token.endsWith("`")) {
      nodes.push(<code key={key++} className="cm-md-inline-code">{token.slice(1, -1)}</code>);
    } else if ((token.startsWith("**") && token.endsWith("**")) || (token.startsWith("__") && token.endsWith("__"))) {
      nodes.push(<strong key={key++}>{token.slice(2, -2)}</strong>);
    } else if (token.startsWith("~~") && token.endsWith("~~")) {
      nodes.push(<del key={key++}>{token.slice(2, -2)}</del>);
    } else if ((token.startsWith("*") && token.endsWith("*")) || (token.startsWith("_") && token.endsWith("_"))) {
      nodes.push(<em key={key++}>{token.slice(1, -1)}</em>);
    } else if (token.startsWith("[")) {
      const mid = token.indexOf("](");
      if (mid > 0) {
        const label = token.slice(1, mid);
        const href = token.slice(mid + 2, -1).trim();
        if (markdownHrefKind(href)) {
          nodes.push(
            <a
              key={key++}
              className="cm-md-link"
              href={href}
              title={href}
              onClick={e => {
                e.preventDefault();
                e.stopPropagation();
                if (onOpenLink && markdownLinkActivation(e.nativeEvent)) {
                  onOpenLink(href, e);
                }
              }}
              onAuxClick={e => {
                e.preventDefault();
                e.stopPropagation();
                if (onOpenLink && markdownLinkActivation(e.nativeEvent)) {
                  onOpenLink(href, e);
                }
              }}
            >
              {label}
            </a>,
          );
        } else {
          nodes.push(<Fragment key={key++}>{label}</Fragment>);
        }
      } else {
        nodes.push(<Fragment key={key++}>{token}</Fragment>);
      }
    }
    lastIndex = match.index + token.length;
  }

  if (lastIndex < text.length) {
    nodes.push(<Fragment key={key++}>{text.slice(lastIndex)}</Fragment>);
  }
  return nodes;
}

/**
 * Full interactive React GFM Table Editor mounted inside a CodeMirror 6 block widget.
 * Supports inline cell editing, Tab/Shift+Tab/Enter navigation, auto-append row on Tab,
 * adding/deleting rows & columns, column alignment, and toggling to raw Markdown.
 */
export function TableWidget({
  raw,
  readOnly,
  onCommit,
  onDeleteTable,
  onSwitchToRaw,
  onExitAbove,
  onExitBelow,
  onOpenLink,
  registerFlusher,
}: TableWidgetProps) {
  const parsed = useMemo(() => parseGfmTable(raw), [raw]);
  const [selected, setSelected] = useState<CellCoord | null>(null);
  const [editing, setEditing] = useState<CellCoord | null>(null);
  const [draft, setDraft] = useState("");
  const inputRef = useRef<HTMLInputElement>(null);
  const pendingFocusRef = useRef<CellCoord | null>(null);

  const latestEditRef = useRef({ parsed, editing, draft, raw, onCommit });
  latestEditRef.current = { parsed, editing, draft, raw, onCommit };

  useEffect(() => {
    if (readOnly) {
      setEditing(null);
      setSelected(null);
    }
  }, [readOnly]);

  useEffect(() => {
    if (!registerFlusher || !editing || readOnly) return;
    return registerFlusher(() => {
      const cur = latestEditRef.current;
      if (!cur.parsed || !cur.editing) return;
      const prevCell = cur.editing.row === -1
        ? (cur.parsed.headers[cur.editing.col] ?? "")
        : (cur.parsed.rows[cur.editing.row]?.[cur.editing.col] ?? "");
      if (cur.draft === prevCell) return;
      const updated = updateTableCell(cur.parsed, cur.editing.row, cur.editing.col, cur.draft);
      const serialized = serializeGfmTable(updated);
      if (serialized !== cur.raw) {
        cur.onCommit(serialized);
      }
    });
  }, [registerFlusher, editing, readOnly]);

  useEffect(() => {
    if (editing && inputRef.current) {
      inputRef.current.focus();
      inputRef.current.select();
    }
  }, [editing?.row, editing?.col]);

  useEffect(() => {
    if (pendingFocusRef.current && parsed) {
      const target = pendingFocusRef.current;
      pendingFocusRef.current = null;
      const clampedRow = Math.min(target.row, parsed.rows.length - 1);
      const clampedCol = Math.min(target.col, parsed.headers.length - 1);
      const val = clampedRow === -1
        ? parsed.headers[clampedCol] ?? ""
        : parsed.rows[clampedRow]?.[clampedCol] ?? "";
      setSelected({ row: clampedRow, col: clampedCol });
      setEditing({ row: clampedRow, col: clampedCol });
      setDraft(val);
    }
  }, [parsed]);

  if (!parsed) {
    return (
      <div className="ca-md-table-widget" onClick={onSwitchToRaw}>
        <pre style={{ margin: 0, padding: "10px 12px" }}>{raw}</pre>
      </div>
    );
  }

  const commitModel = (next: GfmTableModel) => {
    const serialized = serializeGfmTable(next);
    if (serialized !== raw) {
      onCommit(serialized);
    }
  };

  const getCellValue = (model: GfmTableModel, coord: CellCoord): string =>
    coord.row === -1 ? (model.headers[coord.col] ?? "") : (model.rows[coord.row]?.[coord.col] ?? "");

  const startEdit = (coord: CellCoord) => {
    if (readOnly) return;
    let baseModel = parsed;
    if (editing && (editing.row !== coord.row || editing.col !== coord.col)) {
      const updated = updateTableCell(baseModel, editing.row, editing.col, draft);
      commitModel(updated);
      baseModel = updated;
    }
    setSelected(coord);
    setEditing(coord);
    setDraft(getCellValue(baseModel, coord));
  };

  const commitActiveEdit = (): GfmTableModel => {
    if (!editing) return parsed;
    if (draft === getCellValue(parsed, editing)) {
      setEditing(null);
      return parsed;
    }
    const updated = updateTableCell(parsed, editing.row, editing.col, draft);
    commitModel(updated);
    setEditing(null);
    return updated;
  };

  const handleCellKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (!editing) return;
    // Allow Ctrl/Cmd+S to bubble to the host after flushing the active cell edit!
    if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === "s") {
      commitActiveEdit();
      return;
    }
    e.stopPropagation();

    if (e.key === "Escape") {
      e.preventDefault();
      commitActiveEdit();
      setSelected(null);
      onExitBelow();
      return;
    }

    if (e.key === "Tab") {
      e.preventDefault();
      const updated = updateTableCell(parsed, editing.row, editing.col, draft);
      const colCount = updated.headers.length;
      const rowCount = updated.rows.length;

      let nextRow = editing.row;
      let nextCol = editing.col + (e.shiftKey ? -1 : 1);

      if (nextCol >= colCount) {
        nextCol = 0;
        nextRow++;
      } else if (nextCol < 0) {
        nextCol = colCount - 1;
        nextRow--;
      }

      if (nextRow < -1) {
        if (draft !== getCellValue(parsed, editing)) commitModel(updated);
        setEditing(null);
        setSelected(null);
        onExitAbove();
        return;
      }

      if (nextRow >= rowCount) {
        // Tab from the very last cell appends a new row automatically!
        const withRow = insertTableRow(updated, rowCount);
        pendingFocusRef.current = { row: rowCount, col: 0 };
        setEditing(null);
        commitModel(withRow);
        return;
      }

      commitModel(updated);
      const nextCoord = { row: nextRow, col: nextCol };
      setSelected(nextCoord);
      setEditing(nextCoord);
      setDraft(getCellValue(updated, nextCoord));
      return;
    }

    if (e.key === "Enter") {
      e.preventDefault();
      const updated = updateTableCell(parsed, editing.row, editing.col, draft);
      const nextRow = editing.row + 1;
      if (nextRow >= updated.rows.length) {
        const withRow = insertTableRow(updated, updated.rows.length);
        pendingFocusRef.current = { row: updated.rows.length, col: editing.col };
        setEditing(null);
        commitModel(withRow);
        return;
      }
      commitModel(updated);
      const nextCoord = { row: nextRow, col: editing.col };
      setSelected(nextCoord);
      setEditing(nextCoord);
      setDraft(getCellValue(updated, nextCoord));
    }
  };

  const applyMutation = (mutate: (m: GfmTableModel) => GfmTableModel, nextFocus?: CellCoord | null) => {
    const base = editing ? updateTableCell(parsed, editing.row, editing.col, draft) : parsed;
    const next = mutate(base);
    if (nextFocus) {
      pendingFocusRef.current = nextFocus;
      setEditing(null);
    } else if (nextFocus === null) {
      setEditing(null);
      setSelected(null);
    }
    commitModel(next);
  };

  const activeCol = selected?.col ?? 0;
  const activeRow = selected?.row ?? (parsed.rows.length > 0 ? 0 : -1);
  const activeAlign: TableAlignment = parsed.alignments[activeCol] ?? null;
  const showToolbar = !readOnly && (selected !== null || editing !== null);

  return (
    <div
      className="ca-md-block-widget ca-md-table-widget"
      role="region"
      aria-label="Markdown table editor"
      tabIndex={-1}
      onMouseDown={e => e.stopPropagation()}
      onBlur={e => {
        if (!e.currentTarget.contains(e.relatedTarget as Node | null)) {
          setSelected(null);
        }
      }}
      onKeyDown={e => {
        if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey && e.key.toLowerCase() === "s") {
          return;
        }
        e.stopPropagation();
      }}
    >
      {showToolbar && (
        <div
          className="ca-md-table-toolbar"
          role="toolbar"
          aria-label="Table controls"
          onMouseDown={e => {
            e.stopPropagation();
            e.preventDefault();
          }}
        >
          <ButtonGroup minimal>
            <Tooltip content="Insert row above">
              <Button
                size="small"
                icon={<TableActionIcon kind="rowAbove" />}
                aria-label="Insert row above"
                disabled={activeRow < 0}
                onClick={() => applyMutation(m => insertTableRow(m, Math.max(0, activeRow)), { row: Math.max(0, activeRow), col: activeCol })}
              />
            </Tooltip>
            <Tooltip content="Insert row below">
              <Button
                size="small"
                icon={<TableActionIcon kind="rowBelow" />}
                aria-label="Insert row below"
                onClick={() => {
                  const target = activeRow < 0 ? 0 : activeRow + 1;
                  applyMutation(m => insertTableRow(m, target), { row: target, col: activeCol });
                }}
              />
            </Tooltip>
            <Tooltip content="Delete selected row">
              <Button
                size="small"
                className="ca-md-table-danger-btn"
                icon={<TableActionIcon kind="deleteRow" />}
                aria-label="Delete selected row"
                disabled={activeRow < 0 || parsed.rows.length === 0}
                onClick={() => applyMutation(m => deleteTableRow(m, activeRow), null)}
              />
            </Tooltip>
          </ButtonGroup>

          <span className="ca-md-toolbar-sep" />

          <ButtonGroup minimal>
            <Tooltip content="Insert column left">
              <Button
                size="small"
                icon={<TableActionIcon kind="colLeft" />}
                aria-label="Insert column left"
                onClick={() => applyMutation(m => insertTableColumn(m, activeCol), { row: -1, col: activeCol })}
              />
            </Tooltip>
            <Tooltip content="Insert column right">
              <Button
                size="small"
                icon={<TableActionIcon kind="colRight" />}
                aria-label="Insert column right"
                onClick={() => applyMutation(m => insertTableColumn(m, activeCol + 1), { row: -1, col: activeCol + 1 })}
              />
            </Tooltip>
            <Tooltip content="Delete selected column">
              <Button
                size="small"
                className="ca-md-table-danger-btn"
                icon={<TableActionIcon kind="deleteCol" />}
                aria-label="Delete selected column"
                disabled={parsed.headers.length <= 1}
                onClick={() => applyMutation(m => deleteTableColumn(m, activeCol), null)}
              />
            </Tooltip>
          </ButtonGroup>

          <span className="ca-md-toolbar-sep" />

          <ButtonGroup minimal>
            <Tooltip content="Align column left">
              <Button
                size="small"
                icon={<AppIcon name="alignLeft" size={14} />}
                aria-label="Align column left"
                aria-pressed={activeAlign === "left" || activeAlign === null}
                active={activeAlign === "left" || activeAlign === null}
                onClick={() => applyMutation(m => setTableColumnAlignment(m, activeCol, "left"))}
              />
            </Tooltip>
            <Tooltip content="Align column center">
              <Button
                size="small"
                icon={<AppIcon name="alignCenter" size={14} />}
                aria-label="Align column center"
                aria-pressed={activeAlign === "center"}
                active={activeAlign === "center"}
                onClick={() => applyMutation(m => setTableColumnAlignment(m, activeCol, "center"))}
              />
            </Tooltip>
            <Tooltip content="Align column right">
              <Button
                size="small"
                icon={<AppIcon name="alignRight" size={14} />}
                aria-label="Align column right"
                aria-pressed={activeAlign === "right"}
                active={activeAlign === "right"}
                onClick={() => applyMutation(m => setTableColumnAlignment(m, activeCol, "right"))}
              />
            </Tooltip>
          </ButtonGroup>

          <span className="ca-md-toolbar-spacer" />

          <ButtonGroup minimal>
            <Tooltip content="Edit raw Markdown">
              <Button
                size="small"
                icon={<AppIcon name="code" size={14} />}
                aria-label="Edit raw Markdown pipes"
                onClick={() => {
                  commitActiveEdit();
                  onSwitchToRaw();
                }}
              />
            </Tooltip>
            <Tooltip content="Delete table">
              <Button
                size="small"
                intent="danger"
                icon={<AppIcon name="trash" size={14} />}
                aria-label="Delete table"
                onClick={onDeleteTable}
              />
            </Tooltip>
          </ButtonGroup>
        </div>
      )}

      <div className="ca-md-table-scroll">
        <table className="ca-md-table">
          <thead>
            <tr>
              {parsed.headers.map((header, colIdx) => {
                const isEditingCell = editing?.row === -1 && editing.col === colIdx;
                const isSelectedCell = selected?.row === -1 && selected.col === colIdx;
                const align = parsed.alignments[colIdx] ?? "left";
                return (
                  <th key={colIdx} style={{ textAlign: align }}>
                    {isEditingCell ? (
                      <input
                        ref={inputRef}
                        type="text"
                        className="ca-md-table-cell-input"
                        aria-label={`Header column ${colIdx + 1}`}
                        value={draft}
                        onChange={e => setDraft(e.currentTarget.value)}
                        onBlur={() => commitActiveEdit()}
                        onKeyDown={handleCellKeyDown}
                      />
                    ) : (
                      <div
                        className="ca-md-table-cell-view"
                        data-selected={isSelectedCell || undefined}
                        onClick={() => startEdit({ row: -1, col: colIdx })}
                      >
                        {renderCellInlineMarkdown(header, onOpenLink)}
                      </div>
                    )}
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody>
            {parsed.rows.map((row, rowIdx) => (
              <tr key={rowIdx}>
                {row.map((cell, colIdx) => {
                  const isEditingCell = editing?.row === rowIdx && editing.col === colIdx;
                  const isSelectedCell = selected?.row === rowIdx && selected.col === colIdx;
                  const align = parsed.alignments[colIdx] ?? "left";
                  return (
                    <td key={colIdx} style={{ textAlign: align }}>
                      {isEditingCell ? (
                        <input
                          ref={inputRef}
                          type="text"
                          className="ca-md-table-cell-input"
                          aria-label={`Row ${rowIdx + 1}, column ${colIdx + 1}`}
                          value={draft}
                          onChange={e => setDraft(e.currentTarget.value)}
                          onBlur={() => commitActiveEdit()}
                          onKeyDown={handleCellKeyDown}
                        />
                      ) : (
                        <div
                          className="ca-md-table-cell-view"
                          data-selected={isSelectedCell || undefined}
                          onClick={() => startEdit({ row: rowIdx, col: colIdx })}
                        >
                          {renderCellInlineMarkdown(cell, onOpenLink)}
                        </div>
                      )}
                    </td>
                  );
                })}
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {showToolbar && (
        <div
          className="ca-md-table-add-row"
          onMouseDown={e => {
            e.stopPropagation();
            e.preventDefault();
          }}
        >
          <Button
            size="small"
            minimal
            icon={<AppIcon name="plus" size={11} />}
            text="Add row"
            aria-label="Add row at bottom"
            onClick={() => applyMutation(m => insertTableRow(m, m.rows.length), { row: parsed.rows.length, col: 0 })}
          />
        </div>
      )}
    </div>
  );
}
