// Recovers the Markdown equivalent of a DOM text selection inside a rendered MarkdownContent block.
// Pure DOM-in, string-out: knows every tag and dressed widget emitted by `markdownBoundary.ts`.
import { footnoteAttribute, containerAttribute } from "../markdown";
import { localImageAltClass, localImageClass } from "../markdownBoundary";
import { isRendererChrome, rendererChromeSelector } from "./selectionAnchors";
import type { SelectionRole } from "./selectionComments";

/** Selector for journal-held conversation messages that accept selection comments. */
export const commentableMessageSelector = "article.timeline-message[data-row-offset]:not(.timeline-compact)";

const excludedContentSelector = ".review-prompt-card, .timeline-inline-preview, dialog, .timeline-details, .selection-comment-popover, .selection-comment-pill";

/** A validated, clamped selection inside one commentable timeline message. */
export type CommentableSelection = Readonly<{
  article: HTMLElement;
  content: HTMLElement;
  range: Range;
  messageKey: string;
  messageRole: SelectionRole;
  messageTitle: string;
}>;

function elementOf(node: Node | null): Element | null {
  return node instanceof Element ? node : node?.parentElement ?? null;
}

function mainMessageContent(article: HTMLElement): HTMLElement | null {
  return article.querySelector<HTMLElement>(":scope > .message-body > .markdown-content")
    ?? Array.from(article.querySelectorAll<HTMLElement>(".markdown-content"))
      .find(el => !el.closest(excludedContentSelector))
    ?? null;
}

/**
 * Checks whether `selection` lies within a single commentable timeline message inside `root`
 * and returns the clamped range (within the message's `.markdown-content`) plus message metadata.
 */
export function commentableSelection(selection: Selection | null, root: ParentNode): CommentableSelection | null {
  if (!selection || selection.isCollapsed || selection.rangeCount === 0) return null;
  const raw = selection.getRangeAt(0);
  if (raw.collapsed) return null;
  const startEl = elementOf(raw.startContainer);
  const endEl = elementOf(raw.endContainer);
  if (!startEl || !endEl) return null;
  if (startEl.closest("input, textarea, select, [contenteditable=''], [contenteditable='true']")) return null;
  if (startEl.closest(excludedContentSelector) || endEl.closest(excludedContentSelector)) return null;
  const startArticle = startEl.closest<HTMLElement>(commentableMessageSelector);
  const endArticle = endEl.closest<HTMLElement>(commentableMessageSelector);
  if (!startArticle || startArticle !== endArticle || !root.contains(startArticle)) return null;
  const content = mainMessageContent(startArticle);
  if (!content) return null;
  // At least one endpoint must be inside the message body, or the range must intersect it.
  if (!raw.intersectsNode(content)) return null;
  const clamped = clampRangeToElement(raw, content);
  if (!clamped || clamped.collapsed) return null;
  const messageKey = startArticle.getAttribute("data-row-offset");
  if (!messageKey) return null;
  const messageRole: SelectionRole = startArticle.classList.contains("message-user") ? "user" : "assistant";
  const messageTitle = startArticle.querySelector(".message-heading strong")?.textContent?.trim()
    || (messageRole === "user" ? "You" : "Assistant");
  return { article: startArticle, content, range: clamped, messageKey, messageRole, messageTitle };
}

/** Clamps `range` so both endpoints lie inside `element`. */
export function clampRangeToElement(range: Range, element: HTMLElement): Range | null {
  const doc = element.ownerDocument;
  const bounds = doc.createRange();
  bounds.selectNodeContents(element);
  const clamped = range.cloneRange();
  if (clamped.compareBoundaryPoints(Range.START_TO_END, bounds) <= 0) return null;
  if (clamped.compareBoundaryPoints(Range.END_TO_START, bounds) >= 0) return null;
  if (clamped.compareBoundaryPoints(Range.START_TO_START, bounds) < 0) {
    clamped.setStart(bounds.startContainer, bounds.startOffset);
  }
  if (clamped.compareBoundaryPoints(Range.END_TO_END, bounds) > 0) {
    clamped.setEnd(bounds.endContainer, bounds.endOffset);
  }
  return clamped.collapsed ? null : clamped;
}

/** Shortest backtick fence strictly longer than any backtick run in `text`, at least 3. */
function backtickFence(text: string): string {
  let longest = 0;
  for (const match of text.matchAll(/`+/gu)) {
    if (match[0].length > longest) longest = match[0].length;
  }
  return "`".repeat(Math.max(3, longest + 1));
}

/** Wraps inline code with a fence longer than any internal backtick run, padding spaces when needed. */
function inlineCode(text: string): string {
  if (!text) return "";
  let longest = 0;
  for (const match of text.matchAll(/`+/gu)) {
    if (match[0].length > longest) longest = match[0].length;
  }
  const fence = "`".repeat(longest + 1);
  const needsPad = text.startsWith("`") || text.endsWith("`") || (text.startsWith(" ") && text.endsWith(" ") && text.trim().length > 0);
  return needsPad ? `${fence} ${text} ${fence}` : `${fence}${text}${fence}`;
}

/** Wraps inline text with delimiters (e.g., `**`, `*`, `~~`), keeping leading/trailing spaces outside the markers. */
function wrapInline(text: string, open: string, close = open): string {
  const match = /^(\s*)([\s\S]*?)(\s*)$/u.exec(text);
  if (!match || !match[2]) return text;
  return `${match[1]}${open}${match[2]}${close}${match[3]}`;
}

function formatFencedCode(codeText: string, language: string): string {
  const cleaned = codeText.replace(/\r\n?/gu, "\n").replace(/\n$/, "");
  const fence = backtickFence(cleaned);
  return cleaned.length > 0 ? `${fence}${language}\n${cleaned}\n${fence}` : `${fence}${language}\n${fence}`;
}

function readTexAnnotation(element: Element): string | null {
  const tex = element.querySelector('annotation[encoding="application/x-tex"]')?.textContent;
  return tex !== null && tex !== undefined && tex.trim() ? tex.trim() : null;
}

function extractCodeText(node: Node): string {
  if (node.nodeType === Node.TEXT_NODE) return node.nodeValue ?? "";
  if (node.nodeType !== Node.ELEMENT_NODE && node.nodeType !== Node.DOCUMENT_FRAGMENT_NODE) return "";
  if (node instanceof Element) {
    if (node.matches("button.markdown-copy, button.markdown-terminal, .markdown-block-tools, [hidden]")) return "";
    if (node.tagName === "BR") return "\n";
  }
  let out = "";
  for (const child of Array.from(node.childNodes)) out += extractCodeText(child);
  return out;
}

function collapseInlineSpaces(text: string): string {
  return text.replace(/[ \t\r\n]+/gu, " ");
}

function hasVisibleTextBefore(range: Range, container: Element): boolean {
  const doc = container.ownerDocument;
  const before = doc.createRange();
  before.selectNodeContents(container);
  try {
    before.setEnd(range.startContainer, range.startOffset);
  } catch {
    return false;
  }
  const frag = before.cloneContents();
  const text = extractVisiblePlainText(frag).trim();
  return text.length > 0;
}

function hasVisibleTextAfter(range: Range, container: Element): boolean {
  const doc = container.ownerDocument;
  const after = doc.createRange();
  after.selectNodeContents(container);
  try {
    after.setStart(range.endContainer, range.endOffset);
  } catch {
    return false;
  }
  const frag = after.cloneContents();
  const text = extractVisiblePlainText(frag).trim();
  return text.length > 0;
}

function extractVisiblePlainText(node: Node): string {
  if (node.nodeType === Node.TEXT_NODE) return node.nodeValue ?? "";
  if (node instanceof Element && node.matches(rendererChromeSelector)) return "";
  let out = "";
  for (const child of Array.from(node.childNodes)) out += extractVisiblePlainText(child);
  return out;
}

/** Computes the 1-based display number for an `<li>` inside an `<ol>`, respecting `start` and `value`. */
function orderedItemNumber(ol: Element, li: Element): number {
  const startAttr = ol.getAttribute("start");
  let current = startAttr !== null && /^-?\d+$/.test(startAttr) ? Number(startAttr) : 1;
  const reversed = ol.hasAttribute("reversed");
  const items = Array.from(ol.children).filter(child => child.tagName === "LI");
  if (reversed && startAttr === null) current = items.length;
  for (const item of items) {
    const valAttr = item.getAttribute("value");
    if (valAttr !== null && /^-?\d+$/.test(valAttr)) current = Number(valAttr);
    if (item === li) return current;
    current += reversed ? -1 : 1;
  }
  return current;
}

function serializeInlineChildren(parent: Node, inTableCell = false): string {
  let out = "";
  for (const child of Array.from(parent.childNodes)) {
    out += serializeInlineNode(child, inTableCell);
  }
  return out;
}

function serializeInlineNode(node: Node, inTableCell = false): string {
  if (node.nodeType === Node.TEXT_NODE) {
    const raw = collapseInlineSpaces(node.nodeValue ?? "");
    return inTableCell ? raw.replace(/\|/gu, "\\|") : raw;
  }
  if (node.nodeType !== Node.ELEMENT_NODE) return "";
  const el = node as Element;
  if (isRendererChrome(el)) {
    return "";
  }
  if (el.classList.contains("markdown-math")) {
    const tex = readTexAnnotation(el);
    if (tex !== null) return `$${tex}$`;
    return collapseInlineSpaces(el.textContent ?? "");
  }
  if (el.classList.contains("markdown-footnote")) {
    const button = el.querySelector<Element>("button.markdown-footnote-ref");
    const num = button?.getAttribute(footnoteAttribute) ?? el.textContent?.trim();
    return num ? `[^${num}]` : "";
  }
  const tag = el.tagName;
  switch (tag) {
    case "BR":
      return inTableCell ? " " : "\n";
    case "STRONG":
    case "B":
      return wrapInline(serializeInlineChildren(el, inTableCell), "**");
    case "EM":
    case "I":
      return wrapInline(serializeInlineChildren(el, inTableCell), "*");
    case "S":
    case "DEL":
      return wrapInline(serializeInlineChildren(el, inTableCell), "~~");
    case "CODE": {
      const code = el.textContent ?? "";
      if (!code) return "";
      const rendered = inlineCode(code);
      return inTableCell ? rendered.replace(/\|/gu, "\\|") : rendered;
    }
    case "A": {
      const href = el.getAttribute("href");
      const altSpan = el.querySelector<Element>(`:scope > span.${localImageAltClass}`);
      const localImg = el.querySelector<Element>(`:scope > img.${localImageClass}`);
      if (href && (altSpan || localImg)) {
        const alt = (altSpan?.textContent ?? localImg?.getAttribute("alt") ?? "").trim();
        const escapedAlt = alt.replace(/\]/gu, "\\]");
        const imageMd = `![${escapedAlt}](${href})`;
        return inTableCell ? imageMd.replace(/\|/gu, "\\|") : imageMd;
      }
      const inner = serializeInlineChildren(el, inTableCell);
      if (!href) return inner;
      const match = /^(\s*)([\s\S]*?)(\s*)$/u.exec(inner);
      if (!match || !match[2]) return inner;
      return `${match[1]}[${match[2]}](${href})${match[3]}`;
    }
    case "IMG": {
      const alt = el.getAttribute("alt") ?? "";
      return inTableCell ? alt.replace(/\|/gu, "\\|") : alt;
    }
    case "SUB":
      return wrapInline(serializeInlineChildren(el, inTableCell), "<sub>", "</sub>");
    case "SUP":
      return wrapInline(serializeInlineChildren(el, inTableCell), "<sup>", "</sup>");
    case "KBD":
      return wrapInline(serializeInlineChildren(el, inTableCell), "<kbd>", "</kbd>");
    case "U":
      return wrapInline(serializeInlineChildren(el, inTableCell), "<u>", "</u>");
    default:
      return serializeInlineChildren(el, inTableCell);
  }
}

function cleanInline(text: string): string {
  return text
    .split("\n")
    .map(line => line.trim())
    .join("\n")
    .trim();
}

function serializeRenderedBlock(el: Element): string {
  if (el.classList.contains("markdown-math-block")) {
    const tex = readTexAnnotation(el);
    if (tex !== null) return `$$\n${tex}\n$$`;
  }
  const pre = el.querySelector<Element>(":scope > pre");
  if (pre && el.classList.contains("markdown-math-block")) {
    return `$$\n${extractCodeText(pre.querySelector("code") ?? pre).trim()}\n$$`;
  }
  return pre ? serializePre(pre) : cleanInline(serializeInlineChildren(el));
}

function serializePre(pre: Element, selection?: Node): string {
  const code = pre.querySelector<Element>(":scope > code");
  const lang = pre.getAttribute("data-language") ?? code?.className.match(/\blanguage-([^\s]+)/u)?.[1] ?? "";
  const text = extractCodeText(selection ?? code ?? pre);
  return selection && !text.trim() ? "" : formatFencedCode(text, lang);
}

// A DOM range crossing rows can omit the leading columns of the first row and
// the trailing ones of the last. Keep the cells under their original headings.
function restoreTableColumns(table: HTMLTableElement, original: HTMLTableElement, range: Range) {
  const first = table.rows[0];
  if (!first || table.rows.length === 1 && first.cells.length === 1) return;
  const start = Array.from(original.rows).find(row => range.intersectsNode(row));
  if (!start) return;
  const offset = Math.max(0, Array.from(start.cells).findIndex(cell => range.intersectsNode(cell)));
  const header = original.tHead?.rows[0];
  const width = table.rows.length === 1 ? first.cells.length : header?.cells.length ?? start.cells.length;
  if (table.rows.length > 1) {
    for (let i = 0; i < offset; i++) first.insertCell(0);
    const last = table.rows[table.rows.length - 1];
    while (last.cells.length < width) last.insertCell();
  }
  if (!header || start === header || table.tHead) return;
  const from = table.rows.length === 1 ? offset : 0;
  const row = table.createTHead().insertRow();
  for (const cell of Array.from(header.cells).slice(from, from + width)) row.append(cell.cloneNode(true));
}

function serializeTable(table: Element): string {
  const rows: { cells: string[]; aligns: string[] }[] = [];
  const trElements: Element[] = [];
  for (const child of Array.from(table.children)) {
    if (child.tagName === "THEAD" || child.tagName === "TBODY" || child.tagName === "TFOOT") {
      for (const tr of Array.from(child.children)) {
        if (tr.tagName === "TR") trElements.push(tr);
      }
    } else if (child.tagName === "TR") {
      trElements.push(child);
    }
  }
  for (const tr of trElements) {
    const cellEls = Array.from(tr.children).filter(c => c.tagName === "TH" || c.tagName === "TD");
    if (cellEls.length === 0) continue;
    const cells = cellEls.map(cell => cleanInline(serializeInlineChildren(cell, true)).replace(/\n+/gu, " "));
    const aligns = cellEls.map(cell => cell.getAttribute("align") ?? "");
    rows.push({ cells, aligns });
  }
  if (rows.length === 0) return "";
  // A single cell selection inside a table unwraps to its inline content.
  if (rows.length === 1 && rows[0].cells.length === 1) {
    return rows[0].cells[0].replace(/\\\|/gu, "|");
  }
  const cols = Math.max(...rows.map(r => r.cells.length));
  const formatRow = (cells: readonly string[]) => {
    const padded = Array.from({ length: cols }, (_, i) => cells[i] ?? "");
    return `| ${padded.join(" | ")} |`;
  };
  const alignments = rows[0].aligns;
  const separator = `| ${Array.from({ length: cols }, (_, i) => {
    const align = alignments[i];
    return align === "center" ? ":---:" : align === "right" ? "---:" : align === "left" ? ":---" : "---";
  }).join(" | ")} |`;
  const lines = [formatRow(rows[0].cells), separator];
  for (let i = 1; i < rows.length; i++) lines.push(formatRow(rows[i].cells));
  return lines.join("\n");
}

const taskSelector = ":scope > span.markdown-task, :scope > p:first-child > span.markdown-task";

function serializeListItem(li: Element, marker: string): string {
  let taskPrefix = "";
  const taskBox = li.querySelector(taskSelector);
  if (taskBox) {
    taskPrefix = taskBox.getAttribute("aria-checked") === "true" ? "[x] " : "[ ] ";
  }
  // Join direct children of a list item tightly when a nested list follows inline text.
  const parts: { text: string; isList: boolean }[] = [];
  let inlineBuffer = "";
  const flushInline = () => {
    const cleaned = cleanInline(inlineBuffer);
    if (cleaned) parts.push({ text: cleaned, isList: false });
    inlineBuffer = "";
  };
  for (const child of Array.from(li.childNodes)) {
    if (child instanceof Element && isBlockElement(child)) {
      flushInline();
      const text = serializeBlockNode(child);
      if (text) parts.push({ text, isList: child.tagName === "UL" || child.tagName === "OL" });
    } else {
      inlineBuffer += serializeInlineNode(child, false);
    }
  }
  flushInline();
  if (parts.length === 0) return "";
  let body = parts[0].text;
  for (let i = 1; i < parts.length; i++) {
    body += (parts[i].isList ? "\n" : "\n\n") + parts[i].text;
  }
  const indent = " ".repeat(marker.length);
  const lines = body.split("\n");
  return lines
    .map((line, index) => (index === 0 ? `${marker}${taskPrefix}${line}` : line.length === 0 ? "" : `${indent}${line}`))
    .join("\n");
}

function serializeList(list: Element): string {
  const items = Array.from(list.children).filter(child => child.tagName === "LI");
  // Footnote notes live in an <ol> whose <li> items carry `data-footnote="note-N"`.
  if (items.length > 0 && items.every(li => li.getAttribute(footnoteAttribute)?.startsWith("note-"))) {
    return serializeFootnoteItems(items);
  }
  const ordered = list.tagName === "OL";
  const startAttr = ordered ? list.getAttribute("start") : null;
  let num = startAttr !== null && /^-?\d+$/.test(startAttr) ? Number(startAttr) : (ordered && list.hasAttribute("reversed") ? items.length : 1);
  const reversed = ordered && list.hasAttribute("reversed");
  const rendered: string[] = [];
  for (const li of items) {
    if (ordered) {
      const valAttr = li.getAttribute("value");
      if (valAttr !== null && /^-?\d+$/.test(valAttr)) num = Number(valAttr);
    }
    const marker = ordered ? `${num}. ` : "- ";
    const text = serializeListItem(li, marker);
    if (text) rendered.push(text);
    if (ordered) num += reversed ? -1 : 1;
  }
  return rendered.join("\n");
}

function serializeBlockquote(quote: Element, includeAlertHeader = true): string {
  const alertKind = quote.classList.contains("markdown-alert") ? quote.getAttribute("data-alert") : null;
  const innerBlocks: string[] = [];
  if (alertKind && includeAlertHeader) innerBlocks.push(`[!${alertKind.toUpperCase()}]`);
  const inner = serializeBlockChildren(quote);
  if (inner) innerBlocks.push(inner);
  const joined = innerBlocks.join("\n");
  if (!joined) return "";
  return joined
    .split("\n")
    .map(line => (line.length === 0 ? ">" : `> ${line}`))
    .join("\n");
}

function serializeFootnoteItems(notes: readonly Element[]): string {
  const out: string[] = [];
  for (const note of notes) {
    const number = note.getAttribute(footnoteAttribute)!.slice("note-".length);
    const body = serializeBlockChildren(note);
    if (!body) continue;
    const lines = body.split("\n");
    out.push(lines.map((line, i) => (i === 0 ? `[^${number}]: ${line}` : line ? `    ${line}` : "")).join("\n"));
  }
  return out.join("\n\n");
}

function serializeFootnotes(container: Element): string {
  return serializeFootnoteItems(Array.from(container.querySelectorAll<Element>(`li[${footnoteAttribute}^="note-"]`)));
}

function serializeContainer(el: Element): string {
  const kind = el.getAttribute(containerAttribute) ?? "container";
  const headerInfo = el.querySelector(":scope > .markdown-container-header > .markdown-container-info")?.textContent?.trim() ?? "";
  const bodyBlocks: string[] = [];
  for (const child of Array.from(el.childNodes)) {
    const text = serializeBlockNode(child);
    if (text) bodyBlocks.push(text);
  }
  const inner = bodyBlocks.join("\n\n");
  const header = headerInfo ? `::: ${kind} ${headerInfo}` : `::: ${kind}`;
  return inner ? `${header}\n${inner}\n:::` : `${header}\n:::`;
}

function isBlockElement(node: Element): boolean {
  if (node.classList.contains("markdown-rendered") || node.classList.contains("markdown-math-block")
    || node.classList.contains("markdown-footnotes") || node.classList.contains("markdown-container")) return true;
  return /^(?:P|H[1-6]|PRE|BLOCKQUOTE|UL|OL|LI|TABLE|THEAD|TBODY|TFOOT|TR|HR|DIV|DETAILS|SUMMARY|DL|DT|DD)$/u.test(node.tagName);
}

function serializeBlockChildren(parent: Node): string {
  const blocks: string[] = [];
  let inlineBuffer = "";
  const flushInline = () => {
    const cleaned = cleanInline(inlineBuffer);
    if (cleaned) blocks.push(cleaned);
    inlineBuffer = "";
  };
  for (const child of Array.from(parent.childNodes)) {
    if (child instanceof Element && isBlockElement(child)) {
      flushInline();
      const text = serializeBlockNode(child);
      if (text) blocks.push(text);
    } else {
      inlineBuffer += serializeInlineNode(child, false);
    }
  }
  flushInline();
  return blocks.join("\n\n");
}

function serializeBlockNode(node: Node): string {
  if (node.nodeType === Node.TEXT_NODE) return cleanInline(collapseInlineSpaces(node.nodeValue ?? ""));
  if (!(node instanceof Element)) return "";
  if (node.matches(rendererChromeSelector)) return "";
  if (node.classList.contains("markdown-rendered") || node.classList.contains("markdown-math-block")) {
    return serializeRenderedBlock(node);
  }
  if (node.classList.contains("markdown-footnotes")) {
    return serializeFootnotes(node);
  }
  if (node.classList.contains("markdown-container")) {
    return serializeContainer(node);
  }
  const tag = node.tagName;
  if (/^H([1-6])$/u.test(tag)) {
    const level = Number(tag[1]);
    const text = cleanInline(serializeInlineChildren(node));
    return text ? `${"#".repeat(level)} ${text}` : "";
  }
  switch (tag) {
    case "P":
      return cleanInline(serializeInlineChildren(node));
    case "HR":
      return "---";
    case "PRE":
      return serializePre(node);
    case "BLOCKQUOTE":
      return serializeBlockquote(node);
    case "UL":
    case "OL":
      return serializeList(node);
    case "LI":
      if (node.getAttribute(footnoteAttribute)?.startsWith("note-")) return serializeFootnoteItems([node]);
      return serializeListItem(node, "- ");
    case "TABLE":
      return serializeTable(node);
    case "THEAD":
    case "TBODY":
    case "TFOOT":
    case "TR": {
      const wrapper = node.ownerDocument.createElement("table");
      wrapper.append(node.cloneNode(true));
      return serializeTable(wrapper);
    }
    case "DETAILS":
      return serializeBlockChildren(node);
    case "SUMMARY":
      return cleanInline(serializeInlineChildren(node));
    case "DIV":
      return serializeBlockChildren(node);
    default:
      return cleanInline(serializeInlineChildren(node));
  }
}

/**
 * Recovers the Markdown representation of `range` within `content` (`.markdown-content`),
 * preserving inline styles, links, lists, tables, fenced code blocks, math, diagrams, alerts, and footnotes.
 */
export function markdownOfRange(range: Range, content: HTMLElement): string {
  const clamped = clampRangeToElement(range, content);
  if (!clamped) return "";
  const doc = content.ownerDocument;
  const inside = elementOf(clamped.commonAncestorContainer);
  if (!inside || !content.contains(inside)) return "";
  // cloneContents loses the enclosing control when both endpoints are inside it.
  if (isRendererChrome(inside) && !inside.closest(".katex-html")) return "";

  // A drawing is atomic: a selection ending in its SVG or KaTeX HTML would otherwise
  // lose the sibling containing its Markdown source. Visible Source text stays sliceable.
  function widget(node: Node) {
    const element = elementOf(node);
    if (!element || element.closest("pre:not([hidden])")) return null;
    return element.closest(".markdown-rendered, .markdown-math, .markdown-footnote")
      ?? element.closest(`span.${localImageAltClass}`)?.closest("a");
  }
  const start = widget(clamped.startContainer);
  const end = widget(clamped.endContainer);
  if (start && content.contains(start)) clamped.setStartBefore(start);
  if (end && content.contains(end)) clamped.setEndAfter(end);
  const common = elementOf(clamped.commonAncestorContainer);
  if (!common || !content.contains(common)) return "";

  // A drag from the first character of a task through another item leaves the first
  // checkbox just outside the range, even though its list item is cloned.
  const taskItem = elementOf(clamped.startContainer)?.closest("li.markdown-task-item");
  if (taskItem && common !== taskItem && common.contains(taskItem) && !hasVisibleTextBefore(clamped, taskItem)) {
    const checkbox = taskItem.querySelector(taskSelector);
    if (checkbox) clamped.setStartBefore(checkbox);
  }

  const fragment = clamped.cloneContents();
  // Partial lists/tables cloned along with adjacent blocks lose the preceding items/cells.
  for (const tag of ["ol", "table"]) {
    const copies = fragment.querySelectorAll(tag);
    if (!copies.length) continue;
    const originals = Array.from(common.querySelectorAll(tag)).filter(el => clamped.intersectsNode(el));
    copies.forEach((copy, i) => {
      const original = originals[i];
      if (original instanceof HTMLTableElement && copy instanceof HTMLTableElement) {
        restoreTableColumns(copy, original, clamped);
      } else if (original instanceof HTMLOListElement) {
        const first = Array.from(original.children).find(el => el.tagName === "LI" && clamped.intersectsNode(el));
        if (first) copy.setAttribute("start", String(orderedItemNumber(original, first)));
      }
    });
  }

  // Re-wrap with inline ancestors between `common` and the nearest block element (stopping at `content`).
  let wrapped: Node = fragment;
  let cursor: Element | null = common;
  const blockAncestors: Element[] = [];
  let passedBlock = false;
  while (cursor && cursor !== content) {
    if (!passedBlock && !cursor.matches("td, th") && !isBlockElement(cursor)) {
      const shell = cursor.cloneNode(false) as Element;
      shell.append(wrapped);
      wrapped = shell;
    } else {
      passedBlock = true;
      blockAncestors.push(cursor);
    }
    cursor = cursor.parentElement;
  }

  const root = doc.createDocumentFragment();
  root.append(wrapped);

  // Check if the selection is inside a table (without the <table> itself being cloned).
  const tableAncestor = blockAncestors.find((el): el is HTMLTableElement => el instanceof HTMLTableElement);
  const cellAncestor = blockAncestors.find(el => el.tagName === "TD" || el.tagName === "TH");
  if (tableAncestor && !cellAncestor) {
    // Fragment spans multiple cells or rows inside `tableAncestor`.
    const virtualTable = doc.createElement("table");
    const hasRows = !!root.querySelector("tr");
    if (hasRows) {
      virtualTable.append(root);
    } else {
      const row = doc.createElement("tr");
      row.append(root);
      virtualTable.append(row);
    }
    restoreTableColumns(virtualTable, tableAncestor, clamped);
    root.append(virtualTable);
  }

  // If `common` is an `<ol>` or `<ul>` directly (multiple selected `<li>`s cloned without the list wrapper), wrap it.
  if (blockAncestors[0] && (blockAncestors[0].tagName === "OL" || blockAncestors[0].tagName === "UL")) {
    const listEl = blockAncestors[0];
    const virtualList = listEl.cloneNode(false) as Element;
    if (listEl.tagName === "OL") {
      // Find the first original <li> intersecting the range to keep accurate numbering.
      const originalFirst = Array.from(listEl.children).find(child => child.tagName === "LI" && clamped.intersectsNode(child));
      if (originalFirst) {
        virtualList.setAttribute("start", String(orderedItemNumber(listEl, originalFirst)));
      }
    }
    virtualList.append(root);
    root.append(virtualList);
  }

  const pre = common.closest("pre");
  let output = pre ? serializePre(pre, root) : serializeBlockChildren(root);
  if (!output) return "";

  // Apply block context from inner to outer for partial selections inside headings, list items, or blockquotes.
  const headingAncestor = blockAncestors.find(el => /^H[1-6]$/u.test(el.tagName));
  if (headingAncestor && !hasVisibleTextBefore(clamped, headingAncestor) && !hasVisibleTextAfter(clamped, headingAncestor)) {
    const level = Number(headingAncestor.tagName[1]);
    output = `${"#".repeat(level)} ${output}`;
  }

  // If selection is inside a single <li> (not spanning a nested list directly) and starts at its beginning, preserve its marker.
  const wrappedListDirectly = blockAncestors[0] && (blockAncestors[0].tagName === "OL" || blockAncestors[0].tagName === "UL");
  const liIndex = blockAncestors.findIndex(el => el.tagName === "LI" && !el.hasAttribute(footnoteAttribute));
  const blockedBeforeLi = liIndex > 0 && blockAncestors.slice(0, liIndex).some(el => el.tagName === "UL" || el.tagName === "OL" || el.tagName === "TABLE");
  const liAncestor = !wrappedListDirectly && liIndex >= 0 && !blockedBeforeLi ? blockAncestors[liIndex] : undefined;
  if (liAncestor && !hasVisibleTextBefore(clamped, liAncestor)) {
    const listParent = liAncestor.parentElement;
    const marker = listParent?.tagName === "OL" ? `${orderedItemNumber(listParent, liAncestor)}. ` : "- ";
    // Use the list serializer for the item itself so that nested lists stay tight.
    const item = liAncestor.cloneNode(false) as Element;
    const task = liAncestor.querySelector(taskSelector);
    if (task) item.append(task.cloneNode(false));
    if (pre) {
      const codeBlock = pre.cloneNode(false) as Element;
      codeBlock.append(root);
      item.append(codeBlock);
    } else item.append(root);
    output = serializeListItem(item, marker);
  }
  const note = blockAncestors.find(el => el.classList.contains("markdown-footnote-note"));
  if (note && !hasVisibleTextBefore(clamped, note)) {
    const number = note.getAttribute(footnoteAttribute)?.slice("note-".length);
    if (number) output = `[^${number}]: ${output.replace(/\n(?=.)/gu, "\n    ")}`;
  }

  // Apply enclosing blockquotes / alerts / containers (inner to outer).
  for (const ancestor of blockAncestors) {
    if (ancestor.tagName === "BLOCKQUOTE") {
      output = prefixBlockquote(output, ancestor, clamped);
    } else if (ancestor.classList.contains("markdown-container") && !hasVisibleTextBefore(clamped, ancestor) && !hasVisibleTextAfter(clamped, ancestor)) {
      const kind = ancestor.getAttribute(containerAttribute) ?? "container";
      const info = ancestor.querySelector(":scope > .markdown-container-header > .markdown-container-info")?.textContent?.trim() ?? "";
      const header = info ? `::: ${kind} ${info}` : `::: ${kind}`;
      output = `${header}\n${output}\n:::`;
    }
  }

  return output.replace(/\r\n?/gu, "\n").trim();
}

function prefixBlockquote(content: string, quote: Element, range: Range): string {
  const alertKind = quote.classList.contains("markdown-alert") ? quote.getAttribute("data-alert") : null;
  const includeAlert = !!alertKind && !hasVisibleTextBefore(range, quote);
  const full = includeAlert ? `[!${alertKind!.toUpperCase()}]\n${content}` : content;
  return full
    .split("\n")
    .map(line => (line.length === 0 ? ">" : `> ${line}`))
    .join("\n");
}
