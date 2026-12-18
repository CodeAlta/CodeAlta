import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type RefObject } from "react";
import { Button } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { modalDialogOpen } from "../modalDialogs";
import { wakeTimelineRows } from "../restingRows";
import { useShellLanguage } from "../shellLanguage";
import { flashTimelineTarget } from "../timelineReveal";
import {
  anchorOfRange,
  buildCommentRanges,
  findMessageContent,
  markSelectionComments,
  noSelectionHighlightMarks,
  rangeOfAnchor,
} from "./selectionAnchors";
import {
  maximumSelectionComments,
  selectionSnippet,
  type SelectionAnchor,
  type SelectionComment,
  type SelectionCommentsStore,
  type SelectionRole,
} from "./selectionComments";
import { SelectionCommentEditor } from "./SelectionCommentEditor";
import { commentableSelection, markdownOfRange } from "./selectionMarkdown";

/** Dispatched on `.session-workspace` (e.g. from EditMenu) to start commenting on the active selection. */
export const commentSelectionEvent = "codealta:comment-selection";

/** Dispatched on `.session-workspace` (e.g. from SelectionCommentStrip) to jump to a saved comment's passage. */
export const revealSelectionCommentEvent = "codealta:reveal-selection-comment";

type AnchorBox = Readonly<{ left: number; top: number; flipped: boolean }>;

type PillState = Readonly<{
  backward: boolean;
  quote: string;
  snippet: string;
  messageKey: string;
  messageRole: SelectionRole;
  messageTitle: string;
  anchor: SelectionAnchor | null;
}>;

type DraftState = PillState & Readonly<{
  returnFocus: HTMLElement | null;
}>;

const edgePadding = 8;
const pillGap = 6;
function onScrollbar(event: PointerEvent, scroller: HTMLElement): boolean {
  if (event.target !== scroller) return false;
  const bounds = scroller.getBoundingClientRect();
  return event.clientX >= bounds.left + scroller.clientWidth || event.clientY >= bounds.top + scroller.clientHeight;
}

function selectionIsBackward(selection: Selection): boolean {
  if (!selection.anchorNode || !selection.focusNode) return false;
  if (selection.anchorNode === selection.focusNode) return selection.anchorOffset > selection.focusOffset;
  const pos = selection.anchorNode.compareDocumentPosition(selection.focusNode);
  return (pos & Node.DOCUMENT_POSITION_PRECEDING) !== 0;
}

function selectedPassage(scroller: HTMLElement): PillState | null {
  const selection = scroller.ownerDocument.getSelection();
  const found = commentableSelection(selection, scroller);
  if (!found || !selection) return null;
  const quote = markdownOfRange(found.range, found.content);
  if (!quote) return null;
  return {
    backward: selectionIsBackward(selection),
    quote,
    snippet: selectionSnippet(selection.toString().trim() || quote),
    messageKey: found.messageKey,
    messageRole: found.messageRole,
    messageTitle: found.messageTitle,
    anchor: anchorOfRange(found.range, found.content),
  };
}

function edgeRectOfRange(range: Range, backward: boolean): DOMRect | null {
  const rects = Array.from(range.getClientRects()).filter(rect => rect.width > 0 || rect.height > 0);
  if (rects.length > 0) return backward ? rects[0] : rects[rects.length - 1];
  const fallback = range.getBoundingClientRect();
  return fallback.width > 0 || fallback.height > 0 ? fallback : null;
}

function positionForRect(
  rect: DOMRect,
  areaBox: DOMRect,
  scrollerBox: DOMRect,
  width: number,
  height: number,
  keepVisible: boolean,
): AnchorBox | null {
  // Hide when the anchor rect is scrolled completely outside the visible timeline viewport.
  if (!keepVisible && (rect.bottom < scrollerBox.top || rect.top > scrollerBox.bottom)) return null;
  const areaWidth = Math.max(width + edgePadding * 2, areaBox.width);
  const centerX = rect.left + rect.width / 2 - areaBox.left;
  const left = Math.round(Math.max(edgePadding, Math.min(areaWidth - width - edgePadding, centerX - width / 2)));
  const roomBelow = scrollerBox.bottom - rect.bottom;
  const roomAbove = rect.top - scrollerBox.top;
  const flipped = roomBelow < height + pillGap + edgePadding && roomAbove > roomBelow;
  const rawTop = flipped
    ? rect.top - areaBox.top - height - pillGap
    : rect.bottom - areaBox.top + pillGap;
  const maxTop = Math.max(edgePadding, areaBox.height - height - edgePadding);
  const top = Math.round(Math.max(edgePadding, Math.min(maxTop, rawTop)));
  return { left, top, flipped };
}

/**
 * Floating selection pill, inline comment editor popover, jump-to-passage handler, and CSS Custom Highlight layer
 * for a session's timeline. Mounted inside `.session-timeline-area` alongside `BookmarkRail`.
 */
export function SelectionCommentLayer({
  sessionId,
  store,
  scroll,
  active,
  blocked = false,
}: {
  sessionId: string;
  /** Null when the session is read-only or cannot send prompts. */
  store: SelectionCommentsStore | null;
  scroll: RefObject<HTMLDivElement | null>;
  active: boolean;
  /** True when another overlay occupies the timeline (e.g. askMode !== "none"). */
  blocked?: boolean;
}) {
  const { t } = useShellLanguage();
  const emptySubscribe = useCallback(() => () => {}, []);
  const emptySnapshot = useCallback(() => 0, []);
  useSyncExternalStore(store ? store.subscribe : emptySubscribe, store ? store.getSnapshot : emptySnapshot);
  const comments = store ? store.list(sessionId) : [];

  const layerRef = useRef<HTMLDivElement>(null);
  const [pill, setPill] = useState<PillState | null>(null);
  const [copied, setCopied] = useState(false);
  const [draft, setDraft] = useState<DraftState | null>(null);
  const [capNotice, setCapNotice] = useState<string | null>(null);

  const dragging = useRef(false);
  const copyTimer = useRef<number | undefined>(undefined);
  const draftBodyRef = useRef("");
  const draftRef = useRef<DraftState | null>(null);
  draftRef.current = draft;
  const pillRef = useRef<PillState | null>(null);
  pillRef.current = pill;
  const marksRef = useRef(noSelectionHighlightMarks());

  const enabled = !!store && active && !blocked;
  const enabledRef = useRef(enabled);
  enabledRef.current = enabled;

  const restoreFocus = useCallback((target: HTMLElement | null) => {
    const scroller = scroll.current;
    requestAnimationFrame(() => {
      if (!enabledRef.current || modalDialogOpen() || !scroller?.isConnected || scroller.closest("[inert], [hidden]")) return;
      if (scroller.ownerDocument.activeElement !== scroller.ownerDocument.body) return;
      if (target && target.isConnected && !target.closest("[inert], [hidden]")) {
        target.focus({ preventScroll: true });
      } else {
        scroller.focus({ preventScroll: true });
      }
    });
  }, [scroll]);

  const closeDraft = useCallback((saveIfNonEmpty: boolean, returnFocus = true) => {
    const current = draftRef.current;
    if (!current) return;
    const body = draftBodyRef.current.trim();
    if (saveIfNonEmpty && body && store) {
      const added = store.add(sessionId, {
        messageKey: current.messageKey,
        messageRole: current.messageRole,
        messageTitle: current.messageTitle,
        quote: current.quote,
        snippet: current.snippet,
        anchor: current.anchor,
        body,
      });
      if (!added) {
        setCapNotice(t("Maximum {count} comments per message reached.", { count: maximumSelectionComments }));
        return;
      }
    }
    draftBodyRef.current = "";
    setCapNotice(null);
    draftRef.current = null;
    setDraft(null);
    if (returnFocus) restoreFocus(current.returnFocus);
  }, [restoreFocus, sessionId, store, t]);

  const inspectSelection = useCallback(() => {
    if (!enabledRef.current || dragging.current || draftRef.current || modalDialogOpen()) {
      setPill(null);
      return;
    }
    const scroller = scroll.current;
    setCopied(false);
    setPill(scroller && !scroller.closest("[inert], [hidden]") ? selectedPassage(scroller) : null);
  }, [scroll]);

  const openEditorFromSelection = useCallback((existing?: PillState | null) => {
    if (!enabledRef.current || !store || draftRef.current || modalDialogOpen()) return;
    const scroller = scroll.current;
    if (!scroller || scroller.closest("[inert], [hidden]")) return;

    const doc = scroller.ownerDocument;
    const returnFocus = doc.activeElement instanceof HTMLElement && doc.activeElement !== doc.body
      ? doc.activeElement
      : scroller;

    const target = existing ?? selectedPassage(scroller);
    if (!target) return;

    doc.getSelection()?.removeAllRanges();
    draftBodyRef.current = "";
    setCapNotice(null);
    setPill(null);
    setDraft({ ...target, returnFocus });
  }, [scroll, store]);

  // A reused pane must never submit a draft to a different session.
  useLayoutEffect(() => {
    if (!enabled) dragging.current = false;
    draftBodyRef.current = "";
    setCapNotice(null);
    setDraft(null);
    setPill(null);
  }, [enabled, sessionId]);

  // Measure the actual translated toolbar and auto-growing editor, including after a split resize.
  // Position changes need not serialize Markdown or rebuild highlights on every scroll.
  useLayoutEffect(() => {
    const layer = layerRef.current;
    const box = layer?.firstElementChild;
    const scroller = scroll.current;
    const current = draft ?? pill;
    if (!enabled || !layer || !(box instanceof HTMLElement) || !scroller || !current) return;
    let frame = 0;
    const place = () => {
      frame = 0;
      const area = layer.getBoundingClientRect();
      let range: Range | null = null;
      if (draft && draft.anchor) {
        const content = findMessageContent(scroller, draft.messageKey);
        if (content) range = rangeOfAnchor(draft.anchor, content);
      } else if (!draft) {
        range = commentableSelection(scroller.ownerDocument.getSelection(), scroller)?.range ?? null;
      }
      const rect = range && edgeRectOfRange(range, current.backward);
      if (!rect && !draft) { setPill(null); return; }
      // A resting row can temporarily lose its anchor. Keep the editor usable in this pane.
      const pos = positionForRect(rect ?? area, area, scroller.getBoundingClientRect(), box.offsetWidth, box.offsetHeight, !!draft);
      if (!pos) { setPill(null); return; }
      box.style.left = `${pos.left}px`;
      box.style.top = `${pos.top}px`;
      box.dataset.flipped = String(pos.flipped);
    };
    const schedule = () => { if (!frame) frame = requestAnimationFrame(place); };
    place();
    const observer = new ResizeObserver(schedule);
    observer.observe(layer);
    observer.observe(box);
    scroller.addEventListener("scroll", schedule, true);
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
      scroller.removeEventListener("scroll", schedule, true);
    };
  }, [draft, pill, enabled, scroll]);

  useEffect(() => () => {
    window.clearTimeout(copyTimer.current);
  }, []);

  // The press that activates an unfocused split happens before that pane starts listening
  // on the document. Track the start locally even while this pane is not the active one.
  useEffect(() => {
    const scroller = scroll.current;
    if (!scroller || !store || blocked) return;
    const start = (event: PointerEvent) => {
      dragging.current = event.button === 0 && !onScrollbar(event, scroller);
    };
    scroller.addEventListener("pointerdown", start, true);
    return () => {
      dragging.current = false;
      scroller.removeEventListener("pointerdown", start, true);
    };
  }, [scroll, store, blocked, sessionId]);

  // Selection, pointer and keyboard tracking.
  useEffect(() => {
    const scroller = scroll.current;
    if (!scroller || !enabled) return;
    const doc = scroller.ownerDocument;
    let checkFrame = 0;

    const scheduleInspect = () => {
      cancelAnimationFrame(checkFrame);
      checkFrame = requestAnimationFrame(() => inspectSelection());
    };

    const onPointerDown = (event: PointerEvent) => {
      const target = event.target instanceof Element ? event.target : null;
      if (target && layerRef.current?.contains(target)) return;
      if (modalDialogOpen() || scroller.closest("[inert], [hidden]")) return;
      cancelAnimationFrame(checkFrame);
      dragging.current = false;
      if (onScrollbar(event, scroller)) return;
      // A click outside owns its own focus and may itself start another text selection.
      if (draftRef.current) closeDraft(true, false);
      setPill(null);
    };

    const onPointerUp = () => {
      if (!dragging.current) return;
      dragging.current = false;
      scheduleInspect();
    };

    const cancelDrag = () => {
      dragging.current = false;
      cancelAnimationFrame(checkFrame);
    };

    const onKeyUp = (event: KeyboardEvent) => {
      if (event.shiftKey || event.key === "Shift" || event.key.startsWith("Arrow") || event.key === "Home" || event.key === "End") {
        scheduleInspect();
      }
    };

    const onSelectionChange = () => {
      if (dragging.current || draftRef.current) return;
      const selection = doc.getSelection();
      if (!selection || selection.isCollapsed) {
        if (pillRef.current) setPill(null);
      } else if (pillRef.current) scheduleInspect();
    };

    const onWindowKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !draftRef.current) {
        cancelAnimationFrame(checkFrame);
        // Hide the pill without preventing default so Escape still performs its normal action.
        setPill(null);
      }
    };

    doc.addEventListener("pointerdown", onPointerDown, true);
    window.addEventListener("pointerup", onPointerUp, true);
    scroller.addEventListener("keyup", onKeyUp);
    doc.addEventListener("selectionchange", onSelectionChange);
    window.addEventListener("keydown", onWindowKeyDown);
    window.addEventListener("pointercancel", cancelDrag, true);
    window.addEventListener("blur", cancelDrag);

    return () => {
      cancelAnimationFrame(checkFrame);
      dragging.current = false;
      doc.removeEventListener("pointerdown", onPointerDown, true);
      window.removeEventListener("pointerup", onPointerUp, true);
      scroller.removeEventListener("keyup", onKeyUp);
      doc.removeEventListener("selectionchange", onSelectionChange);
      window.removeEventListener("keydown", onWindowKeyDown);
      window.removeEventListener("pointercancel", cancelDrag, true);
      window.removeEventListener("blur", cancelDrag);
    };
  }, [closeDraft, enabled, inspectSelection, scroll]);

  // Listen for EditMenu's "Comment on selection" and SelectionCommentStrip's "Jump to the text".
  useEffect(() => {
    const scroller = scroll.current;
    const workspace = scroller?.closest<HTMLElement>(".session-workspace") ?? scroller?.parentElement ?? null;
    if (!scroller || !workspace || !store) return;

    const onCommentCommand = () => {
      if (enabledRef.current) openEditorFromSelection();
    };

    const onRevealComment = (event: Event) => {
      const comment = (event as CustomEvent<SelectionComment>).detail;
      if (!comment || comment.sessionId !== sessionId || !enabledRef.current || modalDialogOpen() || scroller.closest("[inert], [hidden]")) return;
      const selector = `[data-row-offset="${CSS.escape(comment.messageKey)}"]`;
      wakeTimelineRows(workspace, selector);
      const content = findMessageContent(scroller, comment.messageKey);
      const article = scroller.querySelector<HTMLElement>(`article.timeline-message${selector}`);
      const range = content && comment.anchor ? rangeOfAnchor(comment.anchor, content) : null;
      const rect = range?.getBoundingClientRect();
      if (!range || !rect || !rect.height && !rect.width) {
        if (article) flashTimelineTarget(article);
        return;
      }
      const targetTop = scroller.scrollTop + rect.top - scroller.getBoundingClientRect().top - scroller.clientHeight * 0.35;
      scroller.scrollTo({ top: Math.max(0, targetTop), behavior: "smooth" });
      const el = range.startContainer.parentElement;
      const block = el?.closest<HTMLElement>("p, li, pre, blockquote, tr, h1, h2, h3, h4, h5, h6, .markdown-rendered") ?? article;
      block?.animate?.([{ boxShadow: "0 0 0 2px var(--accent)" }, { boxShadow: "0 0 0 2px transparent" }], { duration: 900, easing: "ease-out" });
    };

    workspace.addEventListener(commentSelectionEvent, onCommentCommand);
    workspace.addEventListener(revealSelectionCommentEvent, onRevealComment);
    return () => {
      workspace.removeEventListener(commentSelectionEvent, onCommentCommand);
      workspace.removeEventListener(revealSelectionCommentEvent, onRevealComment);
    };
  }, [openEditorFromSelection, scroll, sessionId, store]);

  // Maintain CSS Custom Highlights for saved comments and the active draft passage, surviving DOM re-renders.
  const commentsRef = useRef(comments);
  commentsRef.current = comments;

  const refreshHighlights = useCallback(() => {
    const scroller = scroll.current;
    if (!scroller || !enabledRef.current) {
      markSelectionComments(marksRef.current, [], null);
      return;
    }
    const saved = buildCommentRanges(scroller, commentsRef.current);
    const activeDraft = draftRef.current;
    let draftRange: Range | null = null;
    if (activeDraft?.anchor) {
      const content = findMessageContent(scroller, activeDraft.messageKey);
      if (content) draftRange = rangeOfAnchor(activeDraft.anchor, content);
    }
    markSelectionComments(marksRef.current, saved, draftRange);
  }, [scroll]);

  useLayoutEffect(() => {
    refreshHighlights();
  }, [refreshHighlights, comments, draft, enabled, sessionId]);

  useEffect(() => {
    const scroller = scroll.current;
    if (!scroller || !enabled || !comments.length && !draft) return;
    let frame = 0;
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(() => { frame = 0; refreshHighlights(); });
    };
    const observer = new MutationObserver(schedule);
    observer.observe(scroller, { childList: true, subtree: true, characterData: true, attributeFilter: ["hidden"] });
    return () => {
      cancelAnimationFrame(frame);
      observer.disconnect();
    };
  }, [enabled, refreshHighlights, scroll, comments.length, draft]);

  useEffect(() => () => {
    markSelectionComments(marksRef.current, [], null);
  }, []);

  async function copySelectedMarkdown() {
    if (!pill) return;
    try {
      await navigator.clipboard.writeText(pill.quote);
      if (pillRef.current !== pill || !layerRef.current) return;
      setCopied(true);
      window.clearTimeout(copyTimer.current);
      copyTimer.current = window.setTimeout(() => setCopied(false), 1200);
    } catch {
      /* Clipboard unavailable: leave state unchanged. */
    }
  }

  if (!store) return null;

  return (
    <div ref={layerRef} className="selection-comment-layer">
      {enabled && pill && !draft && (
        <div
          className="selection-comment-pill"
          role="toolbar"
          aria-label={t("Selection actions")}
          onPointerDown={event => event.preventDefault()}
        >
          <Button
            size="small"
            variant="minimal"
            className="selection-comment-pill-primary"
            icon={<AppIcon name="comment" size={14} />}
            onClick={() => openEditorFromSelection(pill)}
          >
            {t("Comment")}
          </Button>
          <span className="selection-comment-pill-divider" aria-hidden="true" />
          <Button
            size="small"
            variant="minimal"
            className="selection-comment-pill-copy"
            icon={<AppIcon name={copied ? "check" : "copy"} size={14} />}
            aria-label={t(copied ? "Copied" : "Copy Markdown")}
            title={t(copied ? "Copied" : "Copy Markdown")}
            onClick={() => void copySelectedMarkdown()}
          />
        </div>
      )}
      {enabled && draft && (
        <div className="selection-comment-popover">
          <SelectionCommentEditor
            messageTitle={draft.messageTitle}
            quotePreview={draft.snippet}
            notice={capNotice}
            onDraftChange={value => {
              draftBodyRef.current = value;
              if (capNotice) setCapNotice(null);
            }}
            onSave={body => {
              draftBodyRef.current = body;
              closeDraft(true);
            }}
            onCancel={() => closeDraft(false)}
          />
        </div>
      )}
    </div>
  );
}
