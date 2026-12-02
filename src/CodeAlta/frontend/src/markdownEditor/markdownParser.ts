import { markdown, markdownLanguage } from "@codemirror/lang-markdown";
import { GFM } from "@lezer/markdown";
import type { EditorSelection, Text } from "@codemirror/state";

/** Creates the CommonMark + GFM CodeMirror 6 language extension used by the Markdown editor. */
export function createMarkdownLanguage() {
  return markdown({
    base: markdownLanguage,
    extensions: [GFM],
  });
}

/** Source character range `[from, to)` in a CodeMirror document. */
export type SourceRange = Readonly<{ from: number; to: number }>;

/** Parsed leading YAML front matter block (`--- ... ---`). */
export type FrontMatterBlock = Readonly<{
  from: number;
  to: number;
  raw: string;
  body: string;
  fieldCount: number;
  summary: string;
}>;

/** Parsed display math block (`$$ ... $$`). */
export type MathBlockRange = Readonly<{
  from: number;
  to: number;
  formula: string;
}>;

/** Parsed inline math span (`$...$`). */
export type InlineMathRange = Readonly<{
  from: number;
  to: number;
  formula: string;
}>;

/** Parsed footnote reference (`[^id]`). */
export type FootnoteRefRange = Readonly<{
  from: number;
  to: number;
  id: string;
}>;

/** Supported GitHub Flavored Markdown alert kinds. */
export type GfmAlertKind = "note" | "tip" | "important" | "warning" | "caution";

/** Parsed GFM alert blockquote (`> [!NOTE]\n> ...`). */
export type GfmAlertInfo = Readonly<{
  kind: GfmAlertKind;
  label: string;
  bodyMarkdown: string;
}>;

/** Parsed fenced code block metadata. */
export type FencedCodeInfo = Readonly<{
  language: string;
  info: string;
  code: string;
  closed: boolean;
  openFenceEnd: number;
  closeFenceStart: number;
}>;

/** Parsed Markdown inline link `[label](url "title")`. */
export type ParsedInlineLink = Readonly<{
  labelFrom: number;
  labelTo: number;
  url: string;
  title: string | null;
}>;

/** Returns true if any selection range overlaps `[from, to]` (inclusive of endpoints for natural cursor editing). */
export function isRangeActive(selection: EditorSelection, from: number, to: number): boolean {
  for (const range of selection.ranges) {
    if (range.from <= to && range.to >= from) return true;
  }
  return false;
}

/** Returns true if any selection range touches any position on the line `[lineFrom, lineTo]`. */
export function isLineActive(selection: EditorSelection, lineFrom: number, lineTo: number): boolean {
  return isRangeActive(selection, lineFrom, lineTo);
}

/** Returns true if `[from, to)` overlaps any range in a sorted or unsorted exclusion list. */
export function overlapsAny(from: number, to: number, excluded: readonly SourceRange[]): boolean {
  for (const r of excluded) {
    if (from < r.to && to > r.from) return true;
  }
  return false;
}

/**
 * Finds leading YAML front matter (`---` on line 1, closing `---` or `...` on a subsequent line).
 * Returns null if the document does not start with valid front matter.
 */
export function findFrontMatter(doc: Text): FrontMatterBlock | null {
  if (doc.lines < 3) return null;
  const first = doc.line(1);
  if (first.text.trim() !== "---") return null;
  for (let lineNo = 2; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    const trimmed = line.text.trim();
    if (trimmed === "---" || trimmed === "...") {
      const from = 0;
      const to = line.to;
      const raw = doc.sliceString(from, to);
      const body = doc.sliceString(first.to + 1, Math.max(first.to + 1, line.from)).replace(/\n$/, "");
      const topKeys: string[] = [];
      for (const bodyLine of body.split("\n")) {
        const match = /^([A-Za-z0-9_-]+)\s*:/.exec(bodyLine);
        if (match) topKeys.push(match[1]!);
      }
      const previewKeys = topKeys.slice(0, 4).join(", ");
      const summary = topKeys.length === 0
        ? "Front matter"
        : topKeys.length > 4
          ? `${previewKeys} +${topKeys.length - 4}`
          : previewKeys;
      return { from, to, raw, body, fieldCount: topKeys.length, summary };
    }
    // Guard against accidentally scanning huge documents with an unclosed `---` horizontal rule.
    if (lineNo > 200) return null;
  }
  return null;
}

/**
 * Scans the document for `$$ ... $$` display math blocks (multi-line or single-line `$$formula$$`),
 * skipping any ranges inside `excluded` (such as fenced code blocks and front matter).
 */
export function findDisplayMathBlocks(doc: Text, excluded: readonly SourceRange[]): MathBlockRange[] {
  const results: MathBlockRange[] = [];
  let openLineNo = -1;
  let openFrom = -1;
  let openIndent = "";

  for (let lineNo = 1; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    if (overlapsAny(line.from, line.to, excluded)) {
      openLineNo = -1;
      continue;
    }
    const text = line.text;
    const trimmed = text.trim();

    if (openLineNo === -1) {
      // Single-line display math: `$$...$$`
      if (trimmed.length >= 5 && trimmed.startsWith("$$") && trimmed.endsWith("$$")) {
        const inner = trimmed.slice(2, -2).trim();
        if (inner.length > 0 && !inner.includes("$$")) {
          results.push({ from: line.from, to: line.to, formula: inner });
          continue;
        }
      }
      // Opening fence `$$` on its own line (optionally indented up to 3 spaces)
      const openMatch = /^([ ]{0,3})\$\$\s*$/.exec(text);
      if (openMatch) {
        openLineNo = lineNo;
        openFrom = line.from;
        openIndent = openMatch[1]!;
      }
    } else {
      const closeMatch = /^([ ]{0,3})\$\$\s*$/.exec(text);
      if (closeMatch && closeMatch[1]!.length <= openIndent.length + 3) {
        const startOfBody = doc.line(openLineNo).to + 1;
        const formula = startOfBody <= line.from
          ? doc.sliceString(startOfBody, line.from).trim()
          : "";
        if (formula.length > 0) {
          results.push({ from: openFrom, to: line.to, formula });
        }
        openLineNo = -1;
        openFrom = -1;
      }
    }
  }
  return results;
}

/**
 * Finds Pandoc/KaTeX-style inline math `$...$` on a single line while skipping escaped `\$`,
 * currency amounts (`$5 and $10`), and any `excluded` ranges (inline code, links, etc.).
 */
export function findInlineMathInLine(
  lineText: string,
  lineFrom: number,
  excluded: readonly SourceRange[],
): InlineMathRange[] {
  const results: InlineMathRange[] = [];
  const len = lineText.length;
  let i = 0;

  while (i < len) {
    if (lineText[i] === "\\") {
      i += 2;
      continue;
    }
    if (lineText[i] !== "$") {
      i++;
      continue;
    }
    // Skip `$$` (display math or double dollar)
    if (lineText[i + 1] === "$") {
      i += 2;
      continue;
    }
    // Opening `$` cannot be preceded by an alphanumeric character (avoids `foo$bar`)
    if (i > 0 && /[A-Za-z0-9]/.test(lineText[i - 1]!)) {
      i++;
      continue;
    }
    // Opening `$` must not be followed by whitespace or end of line
    if (i + 1 >= len || /\s/.test(lineText[i + 1]!)) {
      i++;
      continue;
    }
    const startAbs = lineFrom + i;
    if (overlapsAny(startAbs, startAbs + 1, excluded)) {
      i++;
      continue;
    }

    // Search for matching closing `$` (following Pandoc/markdownMath.ts rules:
    // an unescaped `$` that cannot close ends the search so currency like `$5 or $10` stays plain text).
    let j = i + 1;
    let foundClose = -1;
    while (j < len) {
      if (lineText[j] === "\\") {
        j += 2;
        continue;
      }
      if (lineText[j] === "$") {
        const prevChar = lineText[j - 1]!;
        const nextChar = lineText[j + 1];
        if (!/\s/.test(prevChar) && (nextChar === undefined || !/[0-9]/.test(nextChar)) && nextChar !== "$") {
          foundClose = j;
          break;
        }
        // Standalone `$` between spaces continues search; otherwise abort this candidate opening `$`
        if (/\s/.test(prevChar) && (nextChar === undefined || /\s/.test(nextChar))) {
          j++;
          continue;
        }
        break;
      }
      j++;
    }

    if (foundClose > i + 1) {
      const endAbs = lineFrom + foundClose + 1;
      if (!overlapsAny(startAbs, endAbs, excluded)) {
        const formula = lineText.slice(i + 1, foundClose);
        results.push({ from: startAbs, to: endAbs, formula });
        i = foundClose + 1;
        continue;
      }
    }
    i++;
  }

  return results;
}

/**
 * Finds footnote references `[^id]` on a single line, skipping definitions (`[^id]:`),
 * links (`[^id](...)`), and excluded ranges (inline code, etc.).
 */
export function findFootnoteRefsInLine(
  lineText: string,
  lineFrom: number,
  excluded: readonly SourceRange[],
): FootnoteRefRange[] {
  const results: FootnoteRefRange[] = [];
  const regex = /\[\^([^\s\]]+)\]/g;
  let match: RegExpExecArray | null;
  while ((match = regex.exec(lineText)) !== null) {
    const start = match.index;
    const end = start + match[0].length;
    // Skip footnote definitions `[^id]:` at start of line or link syntax `[^id](`
    const nextChar = lineText[end];
    if (nextChar === ":" || nextChar === "(") continue;
    if (start > 0 && lineText[start - 1] === "\\") continue;
    const from = lineFrom + start;
    const to = lineFrom + end;
    if (overlapsAny(from, to, excluded)) continue;
    results.push({ from, to, id: match[1]! });
  }
  return results;
}

const ALERT_LABELS: Readonly<Record<GfmAlertKind, string>> = {
  note: "Note",
  tip: "Tip",
  important: "Important",
  warning: "Warning",
  caution: "Caution",
};

/**
 * Parses a GitHub Flavored Markdown alert blockquote (`> [!NOTE]\n> body`).
 * Returns null if the blockquote does not start with a recognized alert marker.
 */
export function parseGfmAlertBlockquote(rawBlockquote: string): GfmAlertInfo | null {
  const lines = rawBlockquote.split("\n");
  if (lines.length === 0) return null;
  const firstLine = lines[0]!.replace(/^\s*>\s?/, "").trim();
  const match = /^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]$/i.exec(firstLine);
  if (!match) return null;
  const kind = match[1]!.toLowerCase() as GfmAlertKind;
  const bodyLines = lines.slice(1).map(l => l.replace(/^\s*>\s?/, ""));
  const bodyMarkdown = bodyLines.join("\n").trim();
  return {
    kind,
    label: ALERT_LABELS[kind],
    bodyMarkdown,
  };
}

/**
 * Extracts language, info string, and raw code body from a Lezer `FencedCode` block.
 */
export function parseFencedCodeInfo(doc: Text, from: number, to: number): FencedCodeInfo {
  const firstLine = doc.lineAt(from);
  const lastLine = doc.lineAt(to);
  const openText = firstLine.text.trimStart();
  const fenceMatch = /^(`{3,}|~{3,})(.*)$/.exec(openText);
  const fenceChar = fenceMatch ? fenceMatch[1]![0]! : "`";
  const fenceLen = fenceMatch ? fenceMatch[1]!.length : 3;
  const info = fenceMatch ? fenceMatch[2]!.trim() : "";
  const language = info.split(/\s+/)[0]?.toLowerCase() ?? "";

  const closeTrimmed = lastLine.text.trim();
  const isClosed = lastLine.number > firstLine.number
    && closeTrimmed.length >= fenceLen
    && [...closeTrimmed].every(ch => ch === fenceChar);

  const bodyStart = Math.min(to, firstLine.to + 1);
  const bodyEnd = isClosed ? Math.max(bodyStart, lastLine.from - 1) : to;
  const code = bodyEnd >= bodyStart && firstLine.number < lastLine.number
    ? doc.sliceString(bodyStart, bodyEnd)
    : "";

  return {
    language,
    info,
    code,
    closed: isClosed,
    openFenceEnd: firstLine.to,
    closeFenceStart: isClosed ? lastLine.from : to,
  };
}

/**
 * Parses an inline Markdown link `[label](url "title")` at `[from, to)`.
 * Returns null for reference-style links `[label][ref]` or malformed links.
 */
export function parseInlineLink(doc: Text, from: number, to: number): ParsedInlineLink | null {
  const raw = doc.sliceString(from, to);
  if (!raw.startsWith("[")) return null;
  // Find matching `]` respecting nested brackets and backslash escapes
  let depth = 0;
  let closeBracket = -1;
  for (let i = 0; i < raw.length; i++) {
    const ch = raw[i];
    if (ch === "\\") {
      i++;
      continue;
    }
    if (ch === "[") depth++;
    else if (ch === "]") {
      depth--;
      if (depth === 0) {
        closeBracket = i;
        break;
      }
    }
  }
  if (closeBracket < 1 || raw[closeBracket + 1] !== "(" || !raw.endsWith(")")) return null;
  const destRaw = raw.slice(closeBracket + 2, -1).trim();
  if (!destRaw) {
    return { labelFrom: from + 1, labelTo: from + closeBracket, url: "", title: null };
  }

  let url = destRaw;
  let title: string | null = null;
  if (destRaw.startsWith("<")) {
    const closeAngle = destRaw.indexOf(">");
    if (closeAngle > 0) {
      url = destRaw.slice(1, closeAngle);
      const rest = destRaw.slice(closeAngle + 1).trim();
      title = unquoteTitle(rest);
    }
  } else {
    const wsIdx = destRaw.search(/\s/);
    if (wsIdx > 0) {
      url = destRaw.slice(0, wsIdx);
      title = unquoteTitle(destRaw.slice(wsIdx).trim());
    }
  }

  return {
    labelFrom: from + 1,
    labelTo: from + closeBracket,
    url,
    title,
  };
}

function unquoteTitle(raw: string): string | null {
  if (raw.length < 2) return null;
  const first = raw[0];
  const last = raw[raw.length - 1];
  if ((first === "\"" && last === "\"") || (first === "'" && last === "'") || (first === "(" && last === ")")) {
    return raw.slice(1, -1);
  }
  return null;
}

/** Returns true if a string looks like an HTTP(S) URL suitable for smart paste-to-link wrapping. */
export function isHttpUrl(text: string): boolean {
  const trimmed = text.trim();
  if (!trimmed || /\s/.test(trimmed)) return false;
  return /^https?:\/\/[^\s<>]+$/i.test(trimmed);
}
