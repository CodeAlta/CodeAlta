import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { monaco } from "../monaco/monacoEnvironment";
import { useShellLanguage } from "../shellLanguage";
import { createReviewDrafts, draftLines, useReviewDrafts, type ReviewDraft, type ReviewDrafts } from "./reviewDrafts";
import { lastCommentableLine, neighbourThread, orderThreads, type ReviewSide, type ReviewThread } from "./reviewThreads";
import { ReviewCommentEditor, ReviewThreadCard, threadLabel, type ReviewThreadActions } from "./ReviewThreadCard";

type Lines = Readonly<{ startLine: number; endLine: number }>;

export type LineCommentLayerOptions = Readonly<{
  /** The editor the comments are drawn in: a plain editor, or one side of a diff. Null draws nothing. */
  editor: monaco.editor.ICodeEditor | null;
  /** The file of the model the editor shows, for the labels; null while it shows none. */
  path: string | null;
  /** The side of the diff the editor shows; a plain editor shows the `new` side. */
  side?: ReviewSide;
  /** The threads of that file and side to draw on their lines: not resolved, outdated ones included (see `threadsOnLines`). */
  threads: readonly ReviewThread[];
  /** What the cards can do; null shows the threads without their actions. */
  actions: ReviewThreadActions | null;
  /** Writes a new comment on lines of the model; null: no comment can be added here. */
  onAdd: ((lines: Lines, body: string, suggestion: string | null) => Promise<boolean>) | null;
  /** Why a comment cannot be added now ("Save the file to comment on it"); null when it can. */
  blocked?: string | null;
  /** The editor's own text keys are free (a read-only editor): `c` comments the line of the caret, `n` and `p` go to the next and previous thread. */
  keys?: boolean;
  /** A key changes when the editor is given another model: the zones of the old one are gone with it. */
  modelKey?: string | number | null;
  /** The comments being written, kept by a host that shows several files; the layer keeps its own otherwise. */
  drafts?: ReviewDrafts | null;
}>;

export type LineCommentLayer = Readonly<{
  /** The cards, drawn into the view zones of the editor: render them anywhere in the tree of the host. */
  portals: ReactNode;
  /** Opens the editor of a new comment on lines, or on the selection (the line of the caret) of the editor. */
  comment: (lines?: Lines) => void;
  /** Scrolls to a thread and gives its card the keyboard; false when it is not drawn here. */
  reveal: (id: string) => boolean;
  /** Goes to the next or previous thread of the file, from the caret or the thread that has the keyboard. */
  step: (direction: 1 | -1) => boolean;
  /** A new comment is being written. */
  composing: boolean;
}>;

type Zone = { id: string | null; zone: monaco.editor.IViewZone; view: number };
// The zone of the editor of a draft: no thread has such an id.
const composerKey = (draft: ReviewDraft) => `\u0000composer:${draft.id}`;
const noComposers: readonly ReviewDraft[] = [];
const lastLine = (model: monaco.editor.ITextModel | null, line: number) => Math.min(Math.max(line, 1), model?.getLineCount() ?? 1);
// The last line a new comment can take: not the empty line an editor shows after a final line break.
const lastCommentable = (model: monaco.editor.ITextModel) => lastCommentableLine(model.getLineCount(), model.getLineContent(model.getLineCount()) === "");

/**
 * Comments in one Monaco editor. A **+** shows in the glyph margin of the line under the pointer; a click there
 * comments that line, a drag or a click and then a Shift-click a range of lines, and `c` (with `keys`) the line of
 * the caret or the lines of the selection. Each thread is a card under its last line, in a view zone whose content
 * is a React portal; the lines it is about are marked. The zones are drawn again from the threads each time they,
 * the text or the model change: nothing is kept in Monaco between two readings of the store.
 *
 * A comment being written is a draft of `drafts`, drawn like a card under its lines: it stays when the editor is given
 * another file, and comes back with its text when its file shows again. In a text that got shorter it is drawn on the
 * last lines the text still has.
 */
export function useLineCommentLayer({ editor, path, side = "new", threads, actions, onAdd, blocked = null, keys = false, modelKey = null, drafts: given = null }: LineCommentLayerOptions): LineCommentLayer {
  const { t } = useShellLanguage();
  const [own] = useState(createReviewDrafts);
  const drafts = given ?? own;
  const written = useReviewDrafts(drafts);
  // The new comments being written on lines of this file and side. None shows while no comment can be added.
  const able = !!onAdd && !blocked;
  const composers = useMemo(() => path === null || !able ? noComposers
    : written.filter(draft => draft.kind === "new" && draft.path === path && draft.side === side && draft.startLine > 0), [written, path, side, able]);
  // The model the zones were drawn for, bumped when Monaco replaces the view (another model) or the text (a flush).
  const [view, setView] = useState(0);
  const nodes = useRef(new Map<string, HTMLDivElement>());
  const zones = useRef(new Map<string, Zone>());
  const heights = useRef(new Map<string, number>());
  const cards = useRef(new Map<string, HTMLElement>());
  const boxes = useRef(new Map<string, HTMLTextAreaElement>());
  // The draft whose editor takes the keyboard once it is drawn, and what Shift extends: the draft whose editor had the
  // keyboard last, or the last line clicked. Both are of the text the editor shows: another text starts without them.
  const wantFocus = useRef<string | null>(null);
  const extended = useRef<string | null>(null);
  const anchor = useRef<number | null>(null);
  const placed = useMemo(() => path === null ? [] : orderThreads(threads.filter(thread => thread.path === path && thread.side === side)), [threads, path, side]);
  const latest = useRef({ placed, composers, onAdd, blocked, keys, path, drafts });
  latest.current = { placed, composers, onAdd, blocked, keys, path, drafts };

  function nodeFor(key: string): HTMLDivElement {
    let node = nodes.current.get(key);
    if (!node) {
      node = document.createElement("div");
      node.className = "review-zone";
      // Above the text layer, so that the card takes the pointer; the editor leaves a zone's own events alone.
      node.style.zIndex = "10";
      nodes.current.set(key, node);
    }
    return node;
  }

  const ordered = (from: number, to: number, model: monaco.editor.ITextModel) => draftLines({ startLine: Math.min(from, to), endLine: Math.max(from, to) }, lastCommentable(model));
  // Opens the editor of a comment on lines, or gives the keyboard to the one already written there.
  function open(lines: Lines) {
    const current = latest.current, model = editor?.getModel();
    if (!current.onAdd || current.blocked || current.path === null || !model) return;
    const next = ordered(lines.startLine, lines.endLine, model);
    anchor.current = next.startLine;
    show(current.drafts.start({ path: current.path, side, ...next }).id, next.endLine);
  }
  // Shift extends the comment written last, or the last line clicked, to a line; false when there is neither.
  function extend(line: number): boolean {
    const current = latest.current, model = editor?.getModel();
    const draft = current.composers.find(value => value.id === extended.current) ?? null;
    const from = draft?.startLine ?? anchor.current;
    if (from === null || !model) return false;
    if (!draft) { open({ startLine: from, endLine: line }); return true; }
    const next = ordered(from, line, model);
    anchor.current = next.startLine;
    current.drafts.move(draft.id, next);
    show(draft.id, next.endLine);
    return true;
  }
  function show(id: string, line: number) {
    extended.current = id;
    // An editor that is not drawn yet takes the keyboard once it is; one that is takes it now.
    wantFocus.current = boxes.current.has(id) ? null : id;
    focusSoon(() => boxes.current.get(id) ?? null, line);
  }
  // A new card is in the page once the editor has laid out its zone, a frame or two later.
  function focusSoon(find: () => HTMLElement | null, line: number, attempts = 12, reveal = true) {
    const element = find();
    if (element && element.offsetParent !== null) {
      if (reveal) editor?.revealLineInCenterIfOutsideViewport(line);
      element.focus({ preventScroll: true });
    } else if (attempts > 0) requestAnimationFrame(() => focusSoon(find, line, attempts - 1, reveal));
  }
  function backToLine(line: number) {
    if (!editor?.getModel()) return;
    editor.setPosition({ lineNumber: lastLine(editor.getModel(), line), column: 1 });
    editor.focus();
  }
  function selectionLines(): Lines | null {
    const selection = editor?.getSelection();
    if (!selection) return null;
    // A selection that ends at the start of a line is about the lines above it.
    const end = selection.endColumn === 1 && selection.endLineNumber > selection.startLineNumber ? selection.endLineNumber - 1 : selection.endLineNumber;
    return { startLine: selection.startLineNumber, endLine: end };
  }
  function reveal(id: string): boolean {
    const thread = latest.current.placed.find(item => item.id === id);
    if (!thread || !editor) return false;
    editor.revealLineInCenterIfOutsideViewport(thread.endLine);
    // A card in a region a diff unfolds for it shows once the diff compared its texts again: up to a second.
    focusSoon(() => cards.current.get(id) ?? null, thread.endLine, 60);
    return true;
  }
  function step(direction: 1 | -1): boolean {
    const focused = [...cards.current].find(([, card]) => card.contains(document.activeElement))?.[0] ?? null;
    const line = editor?.getPosition()?.lineNumber ?? 0;
    const next = neighbourThread(latest.current.placed, focused ? { id: focused } : { path: latest.current.path ?? "", line }, direction);
    return next ? reveal(next.id) : false;
  }
  const commands = useRef({ open, extend, step, selectionLines });
  commands.current = { open, extend, step, selectionLines };

  // The pointer and the keys of the editor.
  useEffect(() => {
    if (!editor) return;
    let hover: string[] = [];
    let range: string[] = [];
    let drag: { from: number; to: number } | null = null;
    const able = () => !!latest.current.onAdd && !latest.current.blocked && !!editor.getModel();
    const mark = (lines: Lines | null) => {
      const model = editor.getModel();
      if (!model) return;
      range = model.deltaDecorations(range, lines ? [{ range: new monaco.Range(lines.startLine, 1, lines.endLine, 1),
        options: { isWholeLine: true, className: "review-line-range", glyphMarginClassName: "review-glyph-range" } }] : []);
    };
    const glyphLine = (event: monaco.editor.IEditorMouseEvent) => event.target.type === monaco.editor.MouseTargetType.GUTTER_GLYPH_MARGIN
      || event.target.type === monaco.editor.MouseTargetType.GUTTER_LINE_DECORATIONS ? event.target.position?.lineNumber ?? null : null;
    const finish = () => {
      window.removeEventListener("pointerup", finish, true);
      if (!drag) return;
      const lines = { startLine: Math.min(drag.from, drag.to), endLine: Math.max(drag.from, drag.to) };
      drag = null;
      mark(null);
      commands.current.open(lines);
    };
    const down = editor.onMouseDown(event => {
      const line = glyphLine(event);
      if (line === null || !event.event.leftButton || !able()) return;
      event.event.preventDefault();
      if (event.event.shiftKey && commands.current.extend(line)) return;
      drag = { from: line, to: line };
      mark({ startLine: line, endLine: line });
      window.addEventListener("pointerup", finish, true);
    });
    const moved = editor.onMouseMove(event => {
      const model = editor.getModel();
      if (!model) return;
      const line = event.target.position?.lineNumber ?? null;
      if (drag && line !== null) {
        drag.to = line;
        mark({ startLine: Math.min(drag.from, line), endLine: Math.max(drag.from, line) });
        return;
      }
      const over = glyphLine(event);
      hover = model.deltaDecorations(hover, over !== null && over <= lastCommentable(model) && able()
        ? [{ range: new monaco.Range(over, 1, over, 1), options: { glyphMarginClassName: "review-glyph-add", glyphMarginHoverMessage: { value: t("Comment on this line · drag or Shift-click for a range") } } }]
        : []);
    });
    const up = editor.onMouseUp(() => { if (drag) finish(); });
    const left = editor.onMouseLeave(() => { const model = editor.getModel(); if (model) hover = model.deltaDecorations(hover, []); });
    const typed = editor.onKeyDown(event => {
      if (!latest.current.keys || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
      if (event.keyCode === monaco.KeyCode.KeyC && able()) { const lines = commands.current.selectionLines(); if (lines) commands.current.open(lines); }
      else if (event.keyCode === monaco.KeyCode.KeyN || event.keyCode === monaco.KeyCode.KeyP) { if (!commands.current.step(event.keyCode === monaco.KeyCode.KeyN ? 1 : -1)) return; }
      else return;
      event.preventDefault(); event.stopPropagation();
    });
    // Another model is another view: its zones are gone. A text read again leaves the zones where they were drawn.
    const modelChanged = editor.onDidChangeModel(() => { zones.current.clear(); hover = []; range = []; drag = null; extended.current = null; anchor.current = null; setView(value => value + 1); });
    const flushed = editor.onDidChangeModelContent(event => { if (event.isFlush) setView(value => value + 1); });
    // A card is as wide as the text area, and stays in it when the text scrolls sideways.
    const fit = () => {
      const layout = editor.getLayoutInfo(), left = editor.getScrollLeft();
      const width = `${Math.max(160, layout.contentWidth - layout.verticalScrollbarWidth - 12)}px`, shift = `translateX(${left}px)`;
      for (const node of nodes.current.values()) { if (node.style.width !== width) node.style.width = width; if (node.style.transform !== shift) node.style.transform = shift; }
    };
    const laid = editor.onDidLayoutChange(fit);
    const scrolled = editor.onDidScrollChange(event => { if (event.scrollLeftChanged) fit(); });
    fitZones.current = fit;
    return () => {
      window.removeEventListener("pointerup", finish, true);
      const model = editor.getModel();
      if (model) { model.deltaDecorations(hover, []); model.deltaDecorations(range, []); }
      down.dispose(); moved.dispose(); up.dispose(); left.dispose(); typed.dispose(); modelChanged.dispose(); flushed.dispose(); laid.dispose(); scrolled.dispose();
      fitZones.current = () => { };
    };
  }, [editor, t]);
  const fitZones = useRef(() => { });

  // A model given by the host (a key) is another view as well.
  const lastModel = useRef(modelKey);
  useLayoutEffect(() => {
    if (lastModel.current === modelKey) return;
    lastModel.current = modelKey;
    zones.current.clear(); extended.current = null; anchor.current = null;
    setView(value => value + 1);
  }, [modelKey]);
  // An editor opened and left empty goes with the view of its file.
  useEffect(() => { if (path !== null) return () => drafts.prune(path); }, [drafts, path]);

  // The zones and the marks of the threads, drawn from the threads. An editor that goes takes its zones and marks with it.
  const marks = useRef<monaco.editor.IEditorDecorationsCollection | null>(null);
  useLayoutEffect(() => () => {
    // An editor the layer leaves (the old side of a diff in one column) keeps no zone and no mark of it; one that is
    // disposed has none left anyway.
    try {
      if (editor && editor.getModel()) editor.changeViewZones(accessor => { for (const zone of zones.current.values()) if (zone.id) accessor.removeZone(zone.id); });
      marks.current?.clear();
    } catch { /* The editor is disposed. */ }
    zones.current.clear(); marks.current = null;
  }, [editor]);
  useLayoutEffect(() => {
    if (!editor) return;
    const model = editor.getModel();
    const wanted = new Map<string, number>();
    if (model) {
      for (const thread of placed) wanted.set(thread.id, lastLine(model, thread.endLine));
      for (const draft of composers) wanted.set(composerKey(draft), draftLines(draft, lastCommentable(model)).endLine);
    }
    let refocus: HTMLElement | null = null;
    editor.changeViewZones(accessor => {
      for (const [key, zone] of zones.current) {
        if (wanted.has(key)) continue;
        if (zone.id) accessor.removeZone(zone.id);
        zones.current.delete(key);
      }
      let ordinal = 0;
      for (const [key, line] of wanted) {
        const known = zones.current.get(key);
        if (known?.id && known.zone.afterLineNumber === line && known.view === view) { ordinal++; continue; }
        // A zone that moves is added again under its new line: its node leaves the page for a moment, and what had the
        // keyboard in it gets it back below.
        if (known?.id) {
          if (known.zone.domNode.contains(document.activeElement)) refocus = document.activeElement as HTMLElement;
          accessor.removeZone(known.id);
        }
        const zone: monaco.editor.IViewZone = { afterLineNumber: line, heightInPx: heights.current.get(key) ?? 96, domNode: nodeFor(key), ordinal: ordinal++,
          suppressMouseDown: false };
        zones.current.set(key, { id: accessor.addZone(zone), zone, view });
      }
    });
    for (const key of [...nodes.current.keys()]) if (!wanted.has(key)) { nodes.current.delete(key); heights.current.delete(key); }
    // The editor of a comment that was just opened or moved takes the keyboard, once Monaco shows its zone, a frame later.
    const opened = wantFocus.current === null ? null : boxes.current.get(wantFocus.current) ?? null;
    if (opened) { wantFocus.current = null; refocus = opened; }
    if (refocus) { const target = refocus; focusSoon(() => target.isConnected ? target : null, 1, 12, false); }
    // The cards are read by screen readers: Monaco hides its zones from them.
    const layer = editor.getDomNode()?.querySelector(".view-zones");
    if (layer?.getAttribute("aria-hidden")) { layer.removeAttribute("aria-hidden"); layer.removeAttribute("role"); }
    fitZones.current();
    if (!marks.current) marks.current = editor.createDecorationsCollection();
    marks.current.set(model ? [
      ...placed.map(thread => ({ range: new monaco.Range(lastLine(model, thread.startLine), 1, lastLine(model, thread.endLine), 1),
        options: { isWholeLine: true, className: `review-line-commented${thread.state === "draft" ? " review-line-draft" : ""}`, glyphMarginClassName: "review-glyph-thread",
          stickiness: monaco.editor.TrackedRangeStickiness.NeverGrowsWhenTypingAtEdges } })),
      ...composers.map(draft => { const lines = draftLines(draft, lastCommentable(model)); return { range: new monaco.Range(lines.startLine, 1, lines.endLine, 1),
        options: { isWholeLine: true, className: "review-line-range", glyphMarginClassName: "review-glyph-range" } }; }),
    ] : []);
  }, [editor, placed, composers, view]);

  function sized(key: string, height: number) {
    heights.current.set(key, height);
    const zone = zones.current.get(key);
    if (!editor || !zone?.id || zone.zone.heightInPx === height) return;
    zone.zone.heightInPx = height;
    editor.changeViewZones(accessor => accessor.layoutZone(zone.id!));
  }

  const model = editor?.getModel() ?? null;
  // The node of each zone exists before its zone: the card is drawn into it as the zone is added.
  const portals = path === null || !editor ? null : <>
    {placed.map(thread => {
      const node = nodeFor(thread.id);
      return createPortal(<Measured onHeight={height => sized(thread.id, height)}>
        <ReviewThreadCard thread={thread} actions={actions} drafts={drafts} cardRef={card => { if (card) cards.current.set(thread.id, card); else cards.current.delete(thread.id); }}
          original={model ? lineText(model, thread) : undefined} onLeave={() => backToLine(thread.endLine)} />
      </Measured>, node, thread.id);
    })}
    {onAdd && composers.map(draft => {
      const key = composerKey(draft), lines = model ? draftLines(draft, lastCommentable(model)) : draft, kept = drafts.text(draft.id);
      return createPortal(<Measured onHeight={height => sized(key, height)} onFocus={() => { extended.current = draft.id; }}>
        <ReviewCommentEditor label={threadLabel(t, lines, path)} lines={lines} autoFocus={false} busy={draft.saving} original={model ? lineText(model, lines) : ""}
          editorRef={box => { if (box) boxes.current.set(draft.id, box); else boxes.current.delete(draft.id); }}
          initialBody={kept.body} initialSuggestion={kept.suggestion} onDraft={(body, suggestion) => drafts.write(draft.id, { body, suggestion })}
          onCancel={() => { drafts.remove(draft.id); backToLine(lines.startLine); }}
          onSave={async (body, suggestion) => {
            const done = await drafts.save(draft.id, () => onAdd(lines, body, suggestion));
            if (done) backToLine(lines.endLine + 1);
            return done;
          }} />
      </Measured>, nodeFor(key), key);
    })}
  </>;
  return { portals, comment: lines => { const chosen = lines ?? selectionLines(); if (chosen) open(chosen); }, reveal, step, composing: composers.length > 0 };
}

const lineText = (model: monaco.editor.ITextModel, lines: Lines) => {
  const start = lastLine(model, lines.startLine), end = lastLine(model, lines.endLine);
  return model.getValueInRange(new monaco.Range(start, 1, end, model.getLineMaxColumn(end))).replace(/\r\n?/gu, "\n");
};

/** Reports the height of what it holds as it changes, for the zone around it to follow. */
function Measured({ onHeight, onFocus, children }: { onHeight: (height: number) => void; onFocus?: () => void; children: ReactNode }) {
  const box = useRef<HTMLDivElement>(null);
  const report = useRef(onHeight); report.current = onHeight;
  useLayoutEffect(() => {
    const node = box.current;
    if (!node) return;
    // A zone out of the view is not displayed: its card has no height then, and keeps the one it had.
    const measure = () => { const height = node.getBoundingClientRect().height; if (height > 0) report.current(Math.ceil(height) + 10); };
    const observer = new ResizeObserver(measure);
    observer.observe(node);
    measure();
    return () => observer.disconnect();
  }, []);
  return <div className="review-zone-content" ref={box} onFocus={onFocus}>{children}</div>;
}
