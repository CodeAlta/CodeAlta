/** Column alignment in a GitHub Flavored Markdown table. */
export type TableAlignment = "left" | "center" | "right" | null;

/** Parsed, normalized GFM table model. */
export type GfmTableModel = Readonly<{
  headers: readonly string[];
  alignments: readonly TableAlignment[];
  rows: readonly (readonly string[])[];
}>;

/**
 * Splits a single GFM table row into cell strings, respecting GFM backslash-escaped pipes (`\|`)
 * with accurate backslash parity (odd backslashes escape `|`, even backslashes are literal `\` before separator).
 */
export function splitGfmTableRow(line: string): string[] {
  let trimmed = line.trim();
  if (trimmed.startsWith("|")) trimmed = trimmed.slice(1);
  if (trimmed.endsWith("|") && !isEscapedAt(trimmed, trimmed.length - 1)) {
    trimmed = trimmed.slice(0, -1);
  }

  const cells: string[] = [];
  let current = "";

  for (let i = 0; i < trimmed.length; i++) {
    const ch = trimmed[i]!;
    if (ch === "\\") {
      // Count consecutive backslashes; if followed by `|`, unescape only the pipe escape per GFM rules
      let bs = 1;
      while (trimmed[i + bs] === "\\") bs++;
      if (trimmed[i + bs] === "|") {
        if (bs % 2 === 1) {
          // Odd count: `bs - 1` backslashes stay literal (paired) + literal `|`
          current += "\\".repeat(bs - 1) + "|";
          i += bs;
          continue;
        }
        // Even count: all backslashes stay literal and the following `|` splits the cell
        current += "\\".repeat(bs);
        i += bs - 1;
        continue;
      }
      current += "\\".repeat(bs);
      i += bs - 1;
      continue;
    }
    if (ch === "|") {
      cells.push(current.trim());
      current = "";
      continue;
    }
    current += ch;
  }
  cells.push(current.trim());
  return cells;
}

function isEscapedAt(str: string, index: number): boolean {
  let backslashes = 0;
  for (let i = index - 1; i >= 0 && str[i] === "\\"; i--) backslashes++;
  return backslashes % 2 === 1;
}

function parseDelimiterCell(cell: string): TableAlignment | "invalid" {
  const trimmed = cell.trim();
  if (!/^:?-{1,}:?$/.test(trimmed)) return "invalid";
  const left = trimmed.startsWith(":");
  const right = trimmed.endsWith(":");
  if (left && right) return "center";
  if (left) return "left";
  if (right) return "right";
  return null;
}

/**
 * Parses a raw GFM Markdown table string into a structured `GfmTableModel`.
 * Returns null if the text is not a valid GFM table (must have header + delimiter row).
 */
export function parseGfmTable(raw: string): GfmTableModel | null {
  const lines = raw.replace(/\r\n/g, "\n").split("\n").filter(l => l.trim().length > 0);
  if (lines.length < 2) return null;

  const headerCells = splitGfmTableRow(lines[0]!);
  const delimiterCells = splitGfmTableRow(lines[1]!);
  if (headerCells.length === 0 || headerCells.length !== delimiterCells.length) return null;

  const alignments: TableAlignment[] = [];
  for (const d of delimiterCells) {
    const parsed = parseDelimiterCell(d);
    if (parsed === "invalid") return null;
    alignments.push(parsed);
  }

  const colCount = headerCells.length;
  const rows: string[][] = [];
  for (let i = 2; i < lines.length; i++) {
    const parsed = splitGfmTableRow(lines[i]!);
    const normalized = Array.from({ length: colCount }, (_, col) => parsed[col] ?? "");
    rows.push(normalized);
  }

  return {
    headers: headerCells,
    alignments,
    rows,
  };
}

/** Escapes literal pipes per GFM (even inside code spans) while preserving backslash parity. */
function escapeTableCell(value: string): string {
  const singleLine = value.replace(/\r?\n/g, "<br>");
  let out = "";
  for (let i = 0; i < singleLine.length; i++) {
    const ch = singleLine[i]!;
    if (ch === "\\") {
      let bs = 1;
      while (singleLine[i + bs] === "\\") bs++;
      if (singleLine[i + bs] === "|") {
        // Ensure odd backslashes before `|` so the literal backslashes + literal `|` round-trip cleanly
        out += "\\".repeat(bs + (bs % 2 === 0 ? 1 : 0)) + "|";
        i += bs;
        continue;
      }
      out += "\\".repeat(bs);
      i += bs - 1;
      continue;
    }
    if (ch === "|") {
      out += "\\|";
      continue;
    }
    out += ch;
  }
  return out.trim();
}

function formatDelimiter(align: TableAlignment, width: number): string {
  const minW = Math.max(3, width);
  if (align === "center") return `:${"-".repeat(Math.max(1, minW - 2))}:`;
  if (align === "left") return `:${"-".repeat(Math.max(2, minW - 1))}`;
  if (align === "right") return `${"-".repeat(Math.max(2, minW - 1))}:`;
  return "-".repeat(minW);
}

/** Serializes a `GfmTableModel` back to cleanly padded GFM Markdown. */
export function serializeGfmTable(model: GfmTableModel): string {
  const colCount = model.headers.length;
  const escapedHeaders = model.headers.map(escapeTableCell);
  const escapedRows = model.rows.map(row =>
    Array.from({ length: colCount }, (_, c) => escapeTableCell(row[c] ?? "")),
  );

  const widths = Array.from({ length: colCount }, (_, c) => {
    let w = Math.max(3, escapedHeaders[c]!.length);
    for (const r of escapedRows) {
      w = Math.max(w, r[c]!.length);
    }
    return Math.min(48, w);
  });

  const padRow = (cells: readonly string[]) =>
    `| ${cells.map((cell, c) => cell.padEnd(widths[c]!, " ")).join(" | ")} |`;

  const headerLine = padRow(escapedHeaders);
  const delimLine = `| ${widths.map((w, c) => formatDelimiter(model.alignments[c] ?? null, w)).join(" | ")} |`;
  const bodyLines = escapedRows.map(padRow);

  return [headerLine, delimLine, ...bodyLines].join("\n");
}

/** Updates a single cell (`rowIndex === -1` updates a header cell). */
export function updateTableCell(
  model: GfmTableModel,
  rowIndex: number,
  colIndex: number,
  value: string,
): GfmTableModel {
  if (colIndex < 0 || colIndex >= model.headers.length) return model;
  if (rowIndex === -1) {
    const headers = model.headers.map((h, i) => (i === colIndex ? value : h));
    return { ...model, headers };
  }
  if (rowIndex < 0 || rowIndex >= model.rows.length) return model;
  const rows = model.rows.map((r, ri) =>
    ri === rowIndex ? r.map((cell, ci) => (ci === colIndex ? value : cell)) : r,
  );
  return { ...model, rows };
}

/** Inserts an empty data row at `atIndex` (`0..rows.length`). */
export function insertTableRow(model: GfmTableModel, atIndex: number): GfmTableModel {
  const clamped = Math.max(0, Math.min(model.rows.length, atIndex));
  const emptyRow = Array.from({ length: model.headers.length }, () => "");
  const rows = [...model.rows.slice(0, clamped), emptyRow, ...model.rows.slice(clamped)];
  return { ...model, rows };
}

/** Deletes the data row at `rowIndex` (leaves at least 0 data rows, keeping header intact). */
export function deleteTableRow(model: GfmTableModel, rowIndex: number): GfmTableModel {
  if (rowIndex < 0 || rowIndex >= model.rows.length) return model;
  return { ...model, rows: model.rows.filter((_, i) => i !== rowIndex) };
}

/** Inserts a new column at `atIndex` (`0..headers.length`). */
export function insertTableColumn(model: GfmTableModel, atIndex: number): GfmTableModel {
  const clamped = Math.max(0, Math.min(model.headers.length, atIndex));
  const label = `Column ${model.headers.length + 1}`;
  const headers = [...model.headers.slice(0, clamped), label, ...model.headers.slice(clamped)];
  const alignments = [...model.alignments.slice(0, clamped), null, ...model.alignments.slice(clamped)];
  const rows = model.rows.map(r => [...r.slice(0, clamped), "", ...r.slice(clamped)]);
  return { headers, alignments, rows };
}

/** Deletes the column at `colIndex` (will not delete the last remaining column). */
export function deleteTableColumn(model: GfmTableModel, colIndex: number): GfmTableModel {
  if (model.headers.length <= 1 || colIndex < 0 || colIndex >= model.headers.length) return model;
  return {
    headers: model.headers.filter((_, i) => i !== colIndex),
    alignments: model.alignments.filter((_, i) => i !== colIndex),
    rows: model.rows.map(r => r.filter((_, i) => i !== colIndex)),
  };
}

/** Sets alignment for a column. */
export function setTableColumnAlignment(
  model: GfmTableModel,
  colIndex: number,
  alignment: TableAlignment,
): GfmTableModel {
  if (colIndex < 0 || colIndex >= model.alignments.length) return model;
  return {
    ...model,
    alignments: model.alignments.map((a, i) => (i === colIndex ? alignment : a)),
  };
}
