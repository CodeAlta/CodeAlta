// Re-anchoring selection comments to live DOM ranges via text offsets and CSS Custom Highlights.
// Highlights touch no DOM, so React dangerouslySetInnerHTML re-renders and TimelineMessage memoization stay unaffected.
import type { SelectionAnchor, SelectionComment } from "./selectionComments";

/** CSS Custom Highlight name for saved pending comments. */
export const selectionCommentHighlight = "selection-comment";
/** CSS Custom Highlight name for the active passage being commented on in the inline editor. */
export const selectionCommentDraftHighlight = "selection-comment-draft";

/** Selector matching renderer-injected chrome whose text is skipped by anchoring and Markdown recovery. */
export const rendererChromeSelector = "button.markdown-copy, button.markdown-terminal, .markdown-block-tools, button.markdown-footnote-back, .katex-html, span.markdown-task, .markdown-diagram-refused, .markdown-container-header, .markdown-alert-title, [hidden]";

/** Whether a node belongs to renderer-injected UI chrome rather than message content. */
export function isRendererChrome(node: Node): boolean {
  const element = node instanceof Element ? node : node.parentElement;
  return !!element?.closest(rendererChromeSelector);
}

function visibleTextNodes(content: HTMLElement): Text[] {
  const doc = content.ownerDocument;
  const walker = doc.createTreeWalker(content, NodeFilter.SHOW_TEXT, {
    acceptNode(node) {
      if (!node.nodeValue || isRendererChrome(node)) return NodeFilter.FILTER_REJECT;
      return NodeFilter.FILTER_ACCEPT;
    },
  });
  const nodes: Text[] = [];
  for (let current = walker.nextNode(); current; current = walker.nextNode()) nodes.push(current as Text);
  return nodes;
}

/**
 * Resolves a DOM boundary `(container, offset)` to a UTF-16 character offset within `content`'s visible text nodes.
 */
function boundaryOffset(nodes: readonly Text[], content: HTMLElement, container: Node, offset: number): number | null {
  const point = content.ownerDocument.createRange();
  try {
    point.setStart(container, offset);
    point.collapse(true);
  } catch {
    return null;
  }
  let total = 0;
  for (const node of nodes) {
    if (node === container) return total + Math.max(0, Math.min(offset, node.data.length));
    // Check if the boundary sits before this text node in document order.
    const cmp = point.comparePoint(node, 0);
    // comparePoint(node, 0) === 1 means (node, 0) is AFTER `point`, so `point` is before or at start of `node`.
    if (cmp >= 0) return total;
    total += node.data.length;
  }
  return total;
}

/** Measures the start and end UTF-16 offsets of `range` within `content`, skipping renderer chrome. */
export function anchorOfRange(range: Range, content: HTMLElement): SelectionAnchor | null {
  if (range.collapsed) return null;
  const nodes = visibleTextNodes(content);
  if (nodes.length === 0) return null;
  const start = boundaryOffset(nodes, content, range.startContainer, range.startOffset);
  const end = boundaryOffset(nodes, content, range.endContainer, range.endOffset);
  if (start === null || end === null || end <= start) return null;
  return { start, end };
}

/** Rebuilds a live DOM `Range` from a saved `SelectionAnchor` within `content`. */
export function rangeOfAnchor(anchor: SelectionAnchor, content: HTMLElement): Range | null {
  if (anchor.start < 0 || anchor.end <= anchor.start) return null;
  const nodes = visibleTextNodes(content);
  if (nodes.length === 0) return null;
  let startNode: Text | null = null, startOffset = 0;
  let endNode: Text | null = null, endOffset = 0;
  let total = 0;
  for (const node of nodes) {
    const next = total + node.data.length;
    if (!startNode && anchor.start < next) {
      startNode = node;
      startOffset = Math.max(0, anchor.start - total);
    }
    if (startNode && anchor.end <= next) {
      endNode = node;
      endOffset = Math.max(0, anchor.end - total);
      break;
    }
    total = next;
  }
  if (!startNode || !endNode) return null;
  const range = content.ownerDocument.createRange();
  range.setStart(startNode, startOffset);
  range.setEnd(endNode, endOffset);
  return range.collapsed ? null : range;
}

/** Finds the message body `.markdown-content` for a persisted timeline row by its `data-row-offset`. */
export function findMessageContent(root: ParentNode, messageKey: string): HTMLElement | null {
  const article = root.querySelector<HTMLElement>(`article.timeline-message[data-row-offset="${CSS.escape(messageKey)}"]:not(.timeline-compact)`);
  if (!article) return null;
  return article.querySelector<HTMLElement>(":scope > .message-body > .markdown-content")
    ?? Array.from(article.querySelectorAll<HTMLElement>(".markdown-content"))
      .find(el => !el.closest(".review-prompt-card, .timeline-inline-preview, dialog, .timeline-details"))
    ?? null;
}

// Same safe CSS.highlights wrapper as findInPage.ts: each mounted pane manages only its own ranges.
function highlights(): Map<string, Highlight> | null {
  return typeof CSS !== "undefined" && "highlights" in CSS && typeof Highlight !== "undefined"
    ? CSS.highlights as unknown as Map<string, Highlight>
    : null;
}

type RangeSet = Highlight & { add(range: AbstractRange): unknown; delete(range: AbstractRange): boolean; readonly size: number };

function replaceIn(marks: Map<string, Highlight>, name: string, removed: readonly Range[], added: readonly Range[], priority: number): void {
  const existing = marks.get(name) as RangeSet | undefined;
  if (!existing && added.length === 0) return;
  const mark = existing ?? new Highlight() as RangeSet;
  for (const range of removed) mark.delete(range);
  for (const range of added) mark.add(range);
  mark.priority = priority;
  if (mark.size === 0) marks.delete(name);
  else if (!existing) marks.set(name, mark);
}

/** Tracks the ranges one pane has registered in `CSS.highlights`, so multiple tabs never overwrite each other. */
export type SelectionHighlightMarks = { saved: Range[]; draft: Range | null };

export function noSelectionHighlightMarks(): SelectionHighlightMarks {
  return { saved: [], draft: null };
}

/** Updates `CSS.highlights` for this pane's saved comments and optional active draft range. */
export function markSelectionComments(marks: SelectionHighlightMarks, savedRanges: readonly Range[], draftRange: Range | null): void {
  const registry = highlights();
  if (registry) {
    replaceIn(registry, selectionCommentHighlight, marks.saved, savedRanges, 0);
    replaceIn(registry, selectionCommentDraftHighlight, marks.draft ? [marks.draft] : [], draftRange ? [draftRange] : [], 1);
  }
  marks.saved = [...savedRanges];
  marks.draft = draftRange;
}

/** Rebuilds all live highlight ranges for `comments` inside `root`. */
export function buildCommentRanges(root: ParentNode, comments: readonly SelectionComment[]): Range[] {
  const ranges: Range[] = [];
  for (const comment of comments) {
    if (!comment.anchor) continue;
    const content = findMessageContent(root, comment.messageKey);
    if (!content) continue;
    const range = rangeOfAnchor(comment.anchor, content);
    if (range) ranges.push(range);
  }
  return ranges;
}
