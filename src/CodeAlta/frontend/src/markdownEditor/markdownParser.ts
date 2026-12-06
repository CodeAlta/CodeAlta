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

/** Parsed display math block (`$$ ... $$`, `\[ ... \]`, or a LaTeX display environment). */
export type MathBlockRange = Readonly<{
  from: number;
  to: number;
  formula: string;
  open?: string;
  close?: string;
}>;

/** Parsed inline math span (`$...$`, `\(...\)`, or bare `\ce{...}` / `\pu{...}`). */
export type InlineMathRange = Readonly<{
  from: number;
  to: number;
  formula: string;
  openLen?: number;
  closeLen?: number;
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

const DISPLAY_MATH_ENVIRONMENTS: ReadonlySet<string> = new Set([
  "equation", "equation*", "align", "align*", "alignat", "alignat*",
  "gather", "gather*", "multline", "multline*", "flalign", "flalign*", "CD",
]);

/**
 * Scans the document for display math blocks (`$$ ... $$`, `\[ ... \]`, and standalone LaTeX display environments
 * such as `\begin{align}...\end{align}`), skipping any ranges inside `excluded` (fenced code blocks, front matter).
 */
export function findDisplayMathBlocks(doc: Text, excluded: readonly SourceRange[]): MathBlockRange[] {
  const results: MathBlockRange[] = [];
  let openState: { kind: "$$" | "\\[" | "env"; lineNo: number; from: number; indent: string; close: string } | null = null;

  for (let lineNo = 1; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    if (overlapsAny(line.from, line.to, excluded)) {
      openState = null;
      continue;
    }
    const text = line.text;
    const trimmed = text.trim();

    if (openState === null) {
      // Single-line display math: `$$...$$`
      if (trimmed.length >= 5 && trimmed.startsWith("$$") && trimmed.endsWith("$$")) {
        const inner = trimmed.slice(2, -2).trim();
        if (inner.length > 0 && !inner.includes("$$")) {
          results.push({ from: line.from, to: line.to, formula: inner, open: "$$", close: "$$" });
          continue;
        }
      }
      // Single-line bracket display math: `\[...\]`
      if (trimmed.length >= 5 && trimmed.startsWith("\\[") && trimmed.endsWith("\\]")) {
        const inner = trimmed.slice(2, -2).trim();
        if (inner.length > 0 && !inner.includes("\\]")) {
          results.push({ from: line.from, to: line.to, formula: inner, open: "\\[", close: "\\]" });
          continue;
        }
      }
      // Opening fence `$$` on its own line (optionally indented up to 3 spaces)
      const openDollar = /^([ ]{0,3})\$\$\s*$/.exec(text);
      if (openDollar) {
        openState = { kind: "$$", lineNo, from: line.from, indent: openDollar[1]!, close: "$$" };
        continue;
      }
      // Opening fence `\[` on its own line (optionally indented up to 3 spaces)
      const openBracket = /^([ ]{0,3})\\\[\s*$/.exec(text);
      if (openBracket) {
        openState = { kind: "\\[", lineNo, from: line.from, indent: openBracket[1]!, close: "\\]" };
        continue;
      }
      // Standalone LaTeX display environment (`\begin{align}...\end{align}`)
      const openEnv = /^([ ]{0,3})\\begin\{([a-zA-Z]+\*?)\}/.exec(text);
      if (openEnv && DISPLAY_MATH_ENVIRONMENTS.has(openEnv[2]!)) {
        const closeTag = `\\end{${openEnv[2]!}}`;
        const closeIdx = trimmed.indexOf(closeTag);
        if (closeIdx >= 0 && !trimmed.slice(closeIdx + closeTag.length).trim()) {
          results.push({ from: line.from, to: line.to, formula: trimmed, open: "", close: "" });
          continue;
        }
        openState = { kind: "env", lineNo, from: line.from, indent: openEnv[1]!, close: closeTag };
      }
    } else if (openState.kind === "$$") {
      const closeMatch = /^([ ]{0,3})\$\$\s*$/.exec(text);
      if (closeMatch && closeMatch[1]!.length <= openState.indent.length + 3) {
        const startOfBody = doc.line(openState.lineNo).to + 1;
        const formula = startOfBody <= line.from
          ? doc.sliceString(startOfBody, line.from).trim()
          : "";
        if (formula.length > 0) {
          results.push({ from: openState.from, to: line.to, formula, open: "$$", close: "$$" });
        }
        openState = null;
      }
    } else if (openState.kind === "\\[") {
      const closeMatch = /^([ ]{0,3})\\\]\s*$/.exec(text);
      if (closeMatch && closeMatch[1]!.length <= openState.indent.length + 3) {
        const startOfBody = doc.line(openState.lineNo).to + 1;
        const formula = startOfBody <= line.from
          ? doc.sliceString(startOfBody, line.from).trim()
          : "";
        if (formula.length > 0) {
          results.push({ from: openState.from, to: line.to, formula, open: "\\[", close: "\\]" });
        }
        openState = null;
      }
    } else {
      const closeIdx = trimmed.indexOf(openState.close);
      if (closeIdx >= 0 && !trimmed.slice(closeIdx + openState.close.length).trim()) {
        const formula = doc.sliceString(openState.from, line.to).trim();
        if (formula.length > 0) {
          results.push({ from: openState.from, to: line.to, formula, open: "", close: "" });
        }
        openState = null;
      }
    }
  }
  return results;
}

/**
 * Finds Pandoc/KaTeX-style inline math (`$...$`, `\(...\)`, and bare `\ce{...}` / `\pu{...}`) on a single line
 * while skipping escaped delimiters, currency amounts (`$5 and $10`), and any `excluded` ranges.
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
      // Inline LaTeX `\(...\)`
      if (lineText[i + 1] === "(") {
        const startAbs = lineFrom + i;
        if (!overlapsAny(startAbs, startAbs + 2, excluded)) {
          let j = i + 2;
          let foundClose = -1;
          while (j < len) {
            if (lineText[j] === "\\") {
              if (lineText[j + 1] === ")") {
                foundClose = j;
                break;
              }
              j += 2;
              continue;
            }
            j++;
          }
          if (foundClose > i + 2) {
            const endAbs = lineFrom + foundClose + 2;
            if (!overlapsAny(startAbs, endAbs, excluded)) {
              const formula = lineText.slice(i + 2, foundClose);
              if (formula.trim().length > 0) {
                results.push({ from: startAbs, to: endAbs, formula, openLen: 2, closeLen: 2 });
                i = foundClose + 2;
                continue;
              }
            }
          }
        }
      }
      // Bare chemistry `\ce{...}` or `\pu{...}`
      if ((lineText.startsWith("\\ce{", i) || lineText.startsWith("\\pu{", i))
        && (i === 0 || !/[A-Za-z\\]/.test(lineText[i - 1]!))) {
        const startAbs = lineFrom + i;
        if (!overlapsAny(startAbs, startAbs + 4, excluded)) {
          let depth = 0;
          let endIdx = -1;
          for (let j = i + 3; j < len; j++) {
            if (lineText[j] === "\\") {
              j++;
              continue;
            }
            if (lineText[j] === "{") depth++;
            else if (lineText[j] === "}" && --depth === 0) {
              endIdx = j + 1;
              break;
            }
          }
          if (endIdx > i + 4) {
            const endAbs = lineFrom + endIdx;
            if (!overlapsAny(startAbs, endAbs, excluded)) {
              results.push({ from: startAbs, to: endAbs, formula: lineText.slice(i, endIdx), openLen: 0, closeLen: 0 });
              i = endIdx;
              continue;
            }
          }
        }
      }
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
        results.push({ from: startAbs, to: endAbs, formula, openLen: 1, closeLen: 1 });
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

/** Parsed inline Markdown image (`![alt](url "title"){.attrs}`). */
export type ParsedInlineImage = Readonly<{
  alt: string;
  altFrom: number;
  altTo: number;
  url: string;
  title: string | null;
  /** End offset including any immediately following `{...}` Pandoc/Slides attribute block on the same line. */
  fullTo: number;
  /** Trimmed trailing `{...}` attribute text when present, otherwise null. */
  attrText: string | null;
}>;

/**
 * Parses an inline Markdown image `![alt](url "title")` at `[from, to)`, optionally extending across a
 * same-line trailing Pandoc/Slides attribute block (`{.shot .tall}` or ` {.shot}`).
 */
export function parseInlineImage(doc: Text, from: number, to: number): ParsedInlineImage | null {
  if (from < 0 || to > doc.length || to - from < 4) return null;
  if (doc.sliceString(from, from + 1) !== "!") return null;
  const link = parseInlineLink(doc, from + 1, to);
  if (!link || !link.url) return null;

  let fullTo = to;
  let attrText: string | null = null;
  const line = doc.lineAt(to);
  if (to < line.to) {
    const rest = doc.sliceString(to, line.to);
    const attrMatch = /^([ \t]?\{[^{}\r\n]+\})/.exec(rest);
    if (attrMatch) {
      fullTo = to + attrMatch[1]!.length;
      attrText = attrMatch[1]!.trim();
    }
  }

  return {
    alt: doc.sliceString(link.labelFrom, link.labelTo),
    altFrom: link.labelFrom,
    altTo: link.labelTo,
    url: link.url,
    title: link.title,
    fullTo,
    attrText,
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

/** One line of a fenced colon container (`::: kind {attrs} ... :::`). */
export type ColonContainerLine = Readonly<{
  role: "open" | "body" | "close";
  lineNo: number;
  from: number;
  to: number;
  depth: number;
  kind: string;
  colons: number;
  rawAttrs: string;
  label: string;
}>;

/** Parsed `<!-- slide ... -->` or `<!-- include: ... -->` directive comment line. */
export type SlideDirectiveLine = Readonly<{
  kind: "slide" | "include";
  lineNo: number;
  from: number;
  to: number;
  slideNumber?: number;
  slideId?: string;
  layout?: string;
  section?: string;
  mode?: string;
  tone?: string;
  skip?: boolean;
  includePath?: string;
}>;

/** One entry in the floating Table of Contents of the Markdown editor. */
export type MarkdownTocItem =
  | Readonly<{
      kind: "heading";
      line: number;
      level: number;
      title: string;
    }>
  | Readonly<{
      kind: "slide";
      line: number;
      slideNumber: number;
      slideId: string;
      title: string;
      layout?: string;
      section?: string;
      skipped?: boolean;
      hasNotes?: boolean;
    }>;

/** Extracted Table of Contents model for either a Slides deck or a regular Markdown document. */
export type MarkdownTocModel = Readonly<{
  isSlidesDeck: boolean;
  items: readonly MarkdownTocItem[];
}>;

/** Formats the concise badge subtitle of a `::: kind {attrs}` opening line. */
function formatContainerLabel(kind: string, rawAttrs: string): string {
  const trimmed = rawAttrs.trim();
  if (!trimmed) return "";
  const inner = trimmed.startsWith("{") && trimmed.endsWith("}") ? trimmed.slice(1, -1).trim() : trimmed;
  if (!inner) return "";
  const parts: string[] = [];
  const nameMatch = /\bname=(?:"([^"]+)"|'([^']+)'|([^\s}]+))/i.exec(inner);
  const typeMatch = /\btype=(?:"([^"]+)"|'([^']+)'|([^\s}]+))/i.exec(inner);
  const titleMatch = /\btitle=(?:"([^"]+)"|'([^']+)')/i.exec(inner);
  const presetMatch = /\bpreset=(?:"([^"]+)"|'([^']+)'|([^\s}]+))/i.exec(inner);
  const classMatches = [...inner.matchAll(/(?:^|\s)(\.[A-Za-z0-9_-]+)/g)].map(m => m[1]!);
  const idMatch = /(?:^|\s)(#[A-Za-z0-9_-]+)/.exec(inner);
  if (nameMatch) parts.push(nameMatch[1] ?? nameMatch[2] ?? nameMatch[3]!);
  if (typeMatch) parts.push(typeMatch[1] ?? typeMatch[2] ?? typeMatch[3]!);
  if (presetMatch) parts.push(presetMatch[1] ?? presetMatch[2] ?? presetMatch[3]!);
  if (titleMatch) parts.push(titleMatch[1] ?? titleMatch[2]!);
  if (parts.length === 0) {
    if (idMatch) parts.push(idMatch[1]!);
    if (classMatches.length > 0) parts.push(classMatches.slice(0, 3).join(" "));
  }
  if (parts.length === 0) {
    return inner.length > 48 ? `${inner.slice(0, 47)}…` : inner;
  }
  const summary = parts.join(" · ");
  return summary.length > 56 ? `${summary.slice(0, 55)}…` : summary;
}

/**
 * Finds all `:::` / `::::` fenced containers (supporting nesting, e.g. `:::: slot` wrapping `::: chart`),
 * skipping any lines overlapping `excluded` (front matter, fenced code blocks).
 */
export function findColonContainers(doc: Text, excluded: readonly SourceRange[]): ColonContainerLine[] {
  const results: ColonContainerLine[] = [];
  const stack: { kind: string; colons: number; rawAttrs: string; label: string }[] = [];

  for (let lineNo = 1; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    if (overlapsAny(line.from, line.to, excluded)) {
      if (stack.length > 0) {
        const top = stack[stack.length - 1]!;
        results.push({
          role: "body",
          lineNo,
          from: line.from,
          to: line.to,
          depth: stack.length,
          kind: top.kind,
          colons: top.colons,
          rawAttrs: top.rawAttrs,
          label: top.label,
        });
      }
      continue;
    }

    const text = line.text;
    const closeMatch = /^[ ]{0,3}(:{3,})\s*$/.exec(text);
    if (closeMatch && stack.length > 0) {
      const colons = closeMatch[1]!.length;
      const top = stack.pop()!;
      results.push({
        role: "close",
        lineNo,
        from: line.from,
        to: line.to,
        depth: stack.length + 1,
        kind: top.kind,
        colons,
        rawAttrs: top.rawAttrs,
        label: top.label,
      });
      continue;
    }

    const openMatch = /^[ ]{0,3}(:{3,})\s*([A-Za-z][A-Za-z0-9_-]*)(?:\s+(.*?))?\s*$/.exec(text);
    if (openMatch) {
      const colons = openMatch[1]!.length;
      const kind = openMatch[2]!.toLowerCase();
      const rawAttrs = (openMatch[3] ?? "").trim();
      const label = formatContainerLabel(kind, rawAttrs);
      stack.push({ kind, colons, rawAttrs, label });
      results.push({
        role: "open",
        lineNo,
        from: line.from,
        to: line.to,
        depth: stack.length,
        kind,
        colons,
        rawAttrs,
        label,
      });
      continue;
    }

    if (stack.length > 0) {
      const top = stack[stack.length - 1]!;
      results.push({
        role: "body",
        lineNo,
        from: line.from,
        to: line.to,
        depth: stack.length,
        kind: top.kind,
        colons: top.colons,
        rawAttrs: top.rawAttrs,
        label: top.label,
      });
    }
  }

  return results;
}

/**
 * Lezer's GFM Table parser keeps consuming non-blank lines immediately after a pipe table, which swallows
 * closing `:::` / `::::` container fences as bogus table rows. Trims any trailing colon-fence lines cleanly.
 */
export function trimTrailingColonFenceFromTable(
  doc: Text,
  from: number,
  to: number,
): Readonly<{ from: number; to: number; raw: string }> {
  const firstLineNo = doc.lineAt(from).number;
  let lastLineNo = doc.lineAt(Math.max(from, to)).number;
  while (lastLineNo > firstLineNo) {
    const line = doc.line(lastLineNo);
    if (/^[ ]{0,3}:{3,}\s*$/.test(line.text)) {
      lastLineNo--;
    } else {
      break;
    }
  }
  const trimmedTo = Math.min(to, doc.line(lastLineNo).to);
  return {
    from,
    to: Math.max(from, trimmedTo),
    raw: doc.sliceString(from, Math.max(from, trimmedTo)),
  };
}

function parseSlideAttrs(attrStr: string): Record<string, string> {
  const attrs: Record<string, string> = {};
  const regex = /([A-Za-z][A-Za-z0-9_-]*)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+))/g;
  let m: RegExpExecArray | null;
  while ((m = regex.exec(attrStr)) !== null) {
    attrs[m[1]!.toLowerCase()] = m[2] ?? m[3] ?? m[4] ?? "";
  }
  return attrs;
}

/** Parses both `<!-- include src="slides/intro.md" -->` (compiler syntax) and `<!-- include: slides/intro.md -->`. */
function parseSlideIncludePath(trimmedLine: string): string | null {
  const srcMatch = /^<!--\s*include\b[^>]*\bsrc\s*=\s*(?:"([^"]+)"|'([^']+)'|([^\s"'>]+))[^>]*-->$/i.exec(trimmedLine);
  if (srcMatch) return (srcMatch[1] ?? srcMatch[2] ?? srcMatch[3] ?? "").trim() || null;
  const colonMatch = /^<!--\s*include\s*:\s*([^\s>]+)\s*-->$/i.exec(trimmedLine);
  return colonMatch ? colonMatch[1]!.trim() : null;
}

/**
 * Scans the entire CodeMirror document in O(N) to return byte ranges of all fenced code blocks (`` ``` `` / `~~~`),
 * so whole-document scanners (`findColonContainers`, `findSlideDirectiveLines`) never get confused by offscreen code examples.
 */
export function findCodeFenceRanges(doc: Text): SourceRange[] {
  const ranges: SourceRange[] = [];
  let open: { char: string; len: number; from: number } | null = null;
  for (let lineNo = 1; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    const fence = /^[ ]{0,3}(`{3,}|~{3,})/.exec(line.text);
    if (!open) {
      if (fence) {
        const ch = fence[1]![0]!;
        // Backtick info strings cannot contain backticks per CommonMark.
        if (ch === "`" && line.text.slice(fence[0].length).includes("`")) continue;
        open = { char: ch, len: fence[1]!.length, from: line.from };
      }
    } else if (fence && fence[1]![0] === open.char && fence[1]!.length >= open.len && /^[ ]{0,3}[`~]{3,}[ \t]*$/.test(line.text)) {
      ranges.push({ from: open.from, to: line.to });
      open = null;
    }
  }
  if (open) {
    ranges.push({ from: open.from, to: doc.length });
  }
  return ranges;
}

/**
 * Scans the document for `<!-- slide ... -->` and `<!-- include src="..." -->` directive comment lines.
 */
export function findSlideDirectiveLines(doc: Text, excluded: readonly SourceRange[]): SlideDirectiveLine[] {
  const results: SlideDirectiveLine[] = [];
  let slideCount = 0;

  for (let lineNo = 1; lineNo <= doc.lines; lineNo++) {
    const line = doc.line(lineNo);
    if (overlapsAny(line.from, line.to, excluded)) continue;
    const trimmed = line.text.trim();
    if (!trimmed.startsWith("<!--") || !trimmed.endsWith("-->")) continue;

    const slideMatch = /^<!--\s*slide(?:\s+([\s\S]*?))?\s*-->$/i.exec(trimmed);
    if (slideMatch) {
      slideCount++;
      const attrs = parseSlideAttrs(slideMatch[1] ?? "");
      results.push({
        kind: "slide",
        lineNo,
        from: line.from,
        to: line.to,
        slideNumber: slideCount,
        slideId: attrs.id || undefined,
        layout: attrs.layout || undefined,
        section: attrs.section || undefined,
        mode: attrs.mode || undefined,
        tone: attrs.tone || undefined,
        skip: attrs.skip === "true" || attrs.skip === "1" ? true : undefined,
      });
      continue;
    }

    const incPath = parseSlideIncludePath(trimmed);
    if (incPath) {
      slideCount++;
      results.push({
        kind: "include",
        lineNo,
        from: line.from,
        to: line.to,
        slideNumber: slideCount,
        includePath: incPath,
      });
    }
  }

  return results;
}

function stripInlineHeadingMarkup(raw: string): string {
  return raw
    .replace(/\s*\{[^{}]*\}\s*$/u, "")
    .replace(/<br\s*\/?>/gi, " ")
    .replace(/<[^>]+>/g, "")
    .replace(/!\[([^\]]*)\]\([^)]*\)/g, "$1")
    .replace(/\[([^\]]+)\]\([^)]*\)/g, "$1")
    .replace(/[*_`~]/g, "")
    .replace(/&amp;/g, "&")
    .replace(/&lt;/g, "<")
    .replace(/&gt;/g, ">")
    .replace(/&quot;/g, "\"")
    .replace(/\s+/g, " ")
    .trim();
}

/**
 * Extracts a structured Table of Contents from raw Markdown text:
 * - For Slides decks (`slides:` front matter or `<!-- slide ... -->` markers), extracts every slide with its
 *   number, ID, section, layout, skipped status, notes badge, and heading/summary title.
 * - For regular Markdown documents, extracts all ATX headings (`#`–`######`) outside code fences and front matter.
 */
export function extractMarkdownToc(text: string): MarkdownTocModel {
  const normalized = text.includes("\r") ? text.replace(/\r\n?/g, "\n") : text;
  const lines = normalized.split("\n");
  let startLineIdx = 0;
  let hasSlidesFrontMatter = false;

  // Skip leading YAML front matter
  if (lines.length >= 3 && lines[0]!.trim() === "---") {
    for (let i = 1; i < Math.min(lines.length, 200); i++) {
      const t = lines[i]!.trim();
      if (/^slides\s*:/i.test(t)) hasSlidesFrontMatter = true;
      if (t === "---" || t === "...") {
        startLineIdx = i + 1;
        break;
      }
    }
  }

  // Detect whether this document contains slide directives
  let hasSlideComments = false;
  let inCodeFence: { char: string; len: number } | null = null;
  for (let i = startLineIdx; i < lines.length; i++) {
    const line = lines[i]!;
    const fence = /^[ ]{0,3}(`{3,}|~{3,})/.exec(line);
    if (fence) {
      const ch = fence[1]![0]!;
      const len = fence[1]!.length;
      if (!inCodeFence) inCodeFence = { char: ch, len };
      else if (ch === inCodeFence.char && len >= inCodeFence.len && /^[ ]{0,3}[`~]{3,}\s*$/.test(line)) inCodeFence = null;
      continue;
    }
    if (inCodeFence) continue;
    const trimmed = line.trim();
    if ((/^<!--\s*slide(?:\s|$)/i.test(trimmed) && trimmed.endsWith("-->")) || parseSlideIncludePath(trimmed) !== null) {
      hasSlideComments = true;
      break;
    }
  }

  const isSlidesDeck = hasSlidesFrontMatter || hasSlideComments;
  if (!isSlidesDeck) {
    const items: MarkdownTocItem[] = [];
    let fenceState: { char: string; len: number } | null = null;
    for (let i = startLineIdx; i < lines.length; i++) {
      const line = lines[i]!;
      const fence = /^[ ]{0,3}(`{3,}|~{3,})/.exec(line);
      if (fence) {
        const ch = fence[1]![0]!;
        const len = fence[1]!.length;
        if (!fenceState) fenceState = { char: ch, len };
        else if (ch === fenceState.char && len >= fenceState.len && /^[ ]{0,3}[`~]{3,}\s*$/.test(line)) fenceState = null;
        continue;
      }
      if (fenceState) continue;
      const heading = /^[ ]{0,3}(#{1,6})\s+(.+?)\s*#*$/.exec(line);
      if (heading) {
        const title = stripInlineHeadingMarkup(heading[2]!);
        if (title) {
          items.push({ kind: "heading", line: i + 1, level: heading[1]!.length, title });
        }
      }
    }
    return { isSlidesDeck: false, items };
  }

  // Slides deck TOC extraction
  type MutableSlide = {
    line: number;
    slideNumber: number;
    slideId: string;
    title: string;
    fallbackTitle: string;
    layout?: string;
    section?: string;
    skipped?: boolean;
    hasNotes: boolean;
  };

  const slides: MutableSlide[] = [];
  let current: MutableSlide | null = null;
  let fenceState: { char: string; len: number } | null = null;
  let colonDepth = 0;
  let inNonContentContainer = false;

  const startSlide = (lineNo: number, attrs?: Record<string, string>, includePath?: string) => {
    const num = slides.length + 1;
    const id = attrs?.id || (includePath ? includePath.replace(/^.*\//, "").replace(/\.md$/i, "") : `slide-${num}`);
    current = {
      line: lineNo,
      slideNumber: num,
      slideId: id,
      title: includePath ? includePath : "",
      fallbackTitle: "",
      layout: attrs?.layout || undefined,
      section: attrs?.section || undefined,
      skipped: attrs?.skip === "true" || attrs?.skip === "1" ? true : undefined,
      hasNotes: false,
    };
    slides.push(current);
    colonDepth = 0;
    inNonContentContainer = false;
  };

  for (let i = startLineIdx; i < lines.length; i++) {
    const line = lines[i]!;
    const trimmed = line.trim();
    const fence = /^[ ]{0,3}(`{3,}|~{3,})/.exec(line);
    if (fence) {
      const ch = fence[1]![0]!;
      const len = fence[1]!.length;
      if (!fenceState) fenceState = { char: ch, len };
      else if (ch === fenceState.char && len >= fenceState.len && /^[ ]{0,3}[`~]{3,}\s*$/.test(line)) fenceState = null;
      continue;
    }
    if (fenceState) continue;

    // Explicit `---` slide separator
    if (colonDepth === 0 && /^---+\s*$/.test(trimmed)) {
      current = null;
      continue;
    }

    const slideComment = /^<!--\s*slide(?:\s+([\s\S]*?))?\s*-->$/i.exec(trimmed);
    if (slideComment) {
      startSlide(i + 1, parseSlideAttrs(slideComment[1] ?? ""));
      continue;
    }

    const incPath = parseSlideIncludePath(trimmed);
    if (incPath) {
      startSlide(i + 1, undefined, incPath);
      current = null;
      continue;
    }

    if (!trimmed) continue;
    if (!current) startSlide(i + 1);
    const active = current!;

    // Track `:::` containers so shader/notes lines aren't mistaken for the slide title
    if (/^[ ]{0,3}:{3,}\s*$/.test(line) && colonDepth > 0) {
      colonDepth--;
      if (colonDepth === 0) inNonContentContainer = false;
      continue;
    }
    const openColon = /^[ ]{0,3}:{3,}\s*([A-Za-z][A-Za-z0-9_-]*)/.exec(line);
    if (openColon) {
      colonDepth++;
      const kind = openColon[1]!.toLowerCase();
      if (kind === "notes") active.hasNotes = true;
      if (kind === "notes" || kind === "shader") inNonContentContainer = true;
      continue;
    }
    if (inNonContentContainer) continue;

    if (!active.title) {
      const h = /^[ ]{0,3}#{1,3}\s+(.+?)\s*#*$/.exec(line);
      if (h) {
        const clean = stripInlineHeadingMarkup(h[1]!);
        if (clean) {
          active.title = clean;
          continue;
        }
      }
      if (!active.fallbackTitle) {
        const q = /^[ ]{0,3}>\s*(.+)$/.exec(line);
        const candidate = stripInlineHeadingMarkup(q ? q[1]! : trimmed);
        if (candidate && !candidate.startsWith("<!--")) {
          active.fallbackTitle = candidate.length > 64 ? `${candidate.slice(0, 63)}…` : candidate;
        }
      }
    }
  }

  return {
    isSlidesDeck: true,
    items: slides.map(s => ({
      kind: "slide" as const,
      line: s.line,
      slideNumber: s.slideNumber,
      slideId: s.slideId,
      title: s.title || s.fallbackTitle || s.slideId,
      layout: s.layout,
      section: s.section,
      skipped: s.skipped,
      hasNotes: s.hasNotes || undefined,
    })),
  };
}
