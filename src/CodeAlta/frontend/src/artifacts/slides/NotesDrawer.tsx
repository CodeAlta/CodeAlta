import { useEffect, useRef, useState } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { MarkdownEditor, type MarkdownEditorHandle } from "../../markdownEditor/MarkdownEditor";
import { beginPaneResize } from "../paneResize";
import {
  clampNotesDrawerHeight, estimateSpeakingDuration, notesDrawerDefaultHeight, notesDrawerKey, notesDrawerMaximumHeight, notesDrawerMinimumHeight,
  restoreNotesDrawer, storeNotesDrawer,
} from "./notesModel";

export type NotesDrawerProps = Readonly<{
  presenting?: boolean;
  slideId: string;
  slideTitle: string;
  slideNumber: number;
  hasNotes: boolean;
  revision: string;
  readOnly: boolean;
  onLoadNotes: (slideId: string) => Promise<string | null>;
  onSaveNotes: (slideId: string, markdown: string) => Promise<boolean>;
  /** Told while the drawer is dragged to another height, so that the slide stops taking the pointer meanwhile. */
  onResizing?: (active: boolean) => void;
  /** Imperative open/close request driven by live view actions (`slides.notes`). */
  openRequest?: Readonly<{ open: boolean; seq: number }> | null;
}>;

/**
 * The speaker notes of the focused slide, docked under it: a bar that opens and closes the drawer, a splitter on its
 * top edge that gives it another height (kept with the window, as is whether it is open), and the Markdown editor of
 * the application. Notes are the top-level `::: notes` of the slide, read and written with `inspect` and `set-notes`.
 * A draft is saved when the person leaves the editor, closes the drawer, goes to another slide or presses Ctrl+S; a
 * draft that a change from elsewhere would replace is kept, and the bar offers to load what the deck now says.
 */
export function NotesDrawer({
  presenting,
  slideId,
  slideTitle,
  slideNumber,
  hasNotes,
  revision,
  readOnly,
  onLoadNotes,
  onSaveNotes,
  onResizing,
  openRequest,
}: NotesDrawerProps) {
  const [layout, setLayout] = useState(() => restoreNotesDrawer(() => localStorage.getItem(notesDrawerKey)));
  const [draft, setDraft] = useState("");
  const [saved, setSaved] = useState("");
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [staleOnDisk, setStaleOnDisk] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const sectionRef = useRef<HTMLElement>(null);
  const resizeCleanupRef = useRef<(() => void) | null>(null);
  const loadedSlideRef = useRef<string | null>(null);
  const editorRef = useRef<MarkdownEditorHandle | null>(null);
  // The slide and the text of the save that last started.
  const writing = useRef<Readonly<{ slideId: string; markdown: string }> | null>(null);
  const open = layout.open;
  const dirty = draft !== saved;
  // What the effects and the handlers that outlive a render read: the draft as it is now, and whether it is saved.
  const latest = useRef({ draft, saved, dirty, readOnly });
  latest.current = { draft, saved, dirty, readOnly };

  const keepLayout = (next: typeof layout) => {
    setLayout(next);
    storeNotesDrawer(next, stored => localStorage.setItem(notesDrawerKey, stored));
  };
  useEffect(() => {
    if (!openRequest) return;
    setLayout(prev => {
      if (prev.open === openRequest.open) return prev;
      const next = { ...prev, open: openRequest.open };
      storeNotesDrawer(next, stored => localStorage.setItem(notesDrawerKey, stored));
      return next;
    });
  }, [openRequest?.seq]);

  useEffect(() => () => resizeCleanupRef.current?.(), []);

  /** Writes a draft as the notes of a slide; false when the deck refused it. */
  const save = async (targetSlideId: string, markdown: string): Promise<boolean> => {
    if (writing.current?.slideId === targetSlideId && writing.current.markdown === markdown) return true;
    writing.current = { slideId: targetSlideId, markdown };
    setSaving(true);
    setError(null);
    try {
      const ok = await onSaveNotes(targetSlideId, markdown);
      if (!ok) {
        writing.current = null;
        setError("The notes could not be saved: the slide may have changed. Your text is kept here.");
        return false;
      }
      if (loadedSlideRef.current === targetSlideId) { setSaved(markdown); setStaleOnDisk(false); }
      return true;
    } finally {
      setSaving(false);
    }
  };

  const saveDraft = () => {
    const now = latest.current;
    editorRef.current?.flush();
    const text = editorRef.current?.getValue() ?? now.draft;
    if (now.readOnly || text === now.saved || saving || !loadedSlideRef.current) return;
    void save(loadedSlideRef.current, text);
  };

  // The notes follow the slide and the deck: another slide loads its notes (after the draft of the one before is
  // saved), a new revision loads what it says unless a draft is being written.
  useEffect(() => {
    if (!open) return;
    let cancelled = false;
    void (async () => {
      const before = loadedSlideRef.current;
      const now = latest.current;
      if (before && before !== slideId && now.dirty && !now.readOnly) await save(before, now.draft);
      if (cancelled) return;
      setLoading(true);
      try {
        const text = await onLoadNotes(slideId);
        if (cancelled || text === null) return;
        if (loadedSlideRef.current === slideId && latest.current.dirty) {
          if (text !== latest.current.saved) setStaleOnDisk(true);
          return;
        }
        loadedSlideRef.current = slideId;
        writing.current = null;
        setSaved(text);
        setDraft(text);
        setStaleOnDisk(false);
        setError(null);
      } catch {
        if (!cancelled) setError("The notes could not be read.");
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();
    return () => { cancelled = true; };
  }, [open, slideId, revision]);

  const reloadFromDeck = async () => {
    const text = await onLoadNotes(slideId).catch(() => null);
    if (text === null) return;
    loadedSlideRef.current = slideId;
    setSaved(text);
    setDraft(text);
    setStaleOnDisk(false);
  };

  const columnHeight = () => sectionRef.current?.parentElement?.clientHeight ?? 800;
  const startResize = (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    resizeCleanupRef.current?.();
    onResizing?.(true);
    let height = layout.height;
    resizeCleanupRef.current = beginPaneResize({
      event,
      startWidth: clampNotesDrawerHeight(layout.height, columnHeight()),
      edge: "top",
      minWidth: notesDrawerMinimumHeight,
      maxWidth: notesDrawerMaximumHeight(columnHeight()),
      onWidth: next => { height = next; setLayout(current => ({ ...current, height: next })); },
      onEnd: () => {
        resizeCleanupRef.current = null;
        onResizing?.(false);
        keepLayout({ open: true, height });
      },
    });
  };

  // Keep the draft in state, but no private editor text in the DOM behind the presentation.
  if (presenting) return null;
  const speaking = estimateSpeakingDuration(draft);
  const shownHeight = clampNotesDrawerHeight(layout.height, columnHeight());

  return (
    <section ref={sectionRef} className="slides-notes-drawer" data-open={open || undefined} aria-label="Speaker notes">
      {open && (
        <div
          className="slides-notes-resizer"
          role="separator"
          aria-orientation="horizontal"
          aria-label="Resize speaker notes"
          aria-valuenow={shownHeight}
          aria-valuemin={notesDrawerMinimumHeight}
          aria-valuemax={notesDrawerMaximumHeight(columnHeight())}
          tabIndex={0}
          title="Drag to resize the notes; double-click for the default height"
          onPointerDown={startResize}
          onDoubleClick={() => keepLayout({ open: true, height: notesDrawerDefaultHeight })}
          onKeyDown={e => {
            if (e.key !== "ArrowUp" && e.key !== "ArrowDown") return;
            e.preventDefault();
            keepLayout({ open: true, height: clampNotesDrawerHeight(shownHeight + (e.key === "ArrowUp" ? 24 : -24), columnHeight()) });
          }}
        />
      )}
      <div className="slides-notes-bar">
        <button
          type="button"
          className="slides-notes-toggle"
          aria-expanded={open}
          onClick={() => {
            if (open) saveDraft();
            keepLayout({ ...layout, open: !open });
          }}
        >
          <AppIcon name={open ? "chevronDown" : "chevronRight"} size={13} />
          <AppIcon name="notes" size={13} />
          <span>Speaker notes</span>
          <span className="slides-notes-slide-ref">{slideNumber} · {slideTitle}</span>
          {!open && hasNotes && <Tag minimal round className="slides-notes-tag">Has notes</Tag>}
          {dirty && <Tag minimal round intent="warning" className="slides-notes-tag">Unsaved</Tag>}
        </button>
        {open && (
          <div className="slides-notes-actions">
            {error && <span className="slides-notes-error" role="alert">{error}</span>}
            {speaking.words > 0 && (
              <span className="slides-notes-stats" title="Time to say these notes at about 130 words a minute">{speaking.words} words · {speaking.label}</span>
            )}
            {staleOnDisk && (
              <Button size="small" variant="minimal" intent="warning" title="The deck now holds other notes for this slide: load them in the place of your text"
                onClick={() => { void reloadFromDeck(); }}>
                Load the deck's notes
              </Button>
            )}
            {!readOnly && (
              <Button
                size="small"
                intent={dirty ? "primary" : "none"}
                variant={dirty ? "solid" : "minimal"}
                disabled={!dirty || saving}
                loading={saving}
                icon={<AppIcon name="save" size={12} />}
                title="Save the notes (Ctrl+S)"
                onClick={saveDraft}
              >
                Save
              </Button>
            )}
          </div>
        )}
      </div>
      {open && (
        <div
          className="slides-notes-body"
          style={{ height: shownHeight }}
          data-loading={loading || undefined}
          onBlur={e => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) saveDraft(); }}
        >
          <MarkdownEditor
            className="slides-notes-editor"
            value={draft}
            readOnly={readOnly}
            mode={readOnly ? "read" : "edit"}
            placeholder={readOnly ? "No notes for this slide." : "Notes for this slide: only you see them when presenting…"}
            ariaLabel={`Speaker notes of slide ${slideNumber}`}
            handleRef={editorRef}
            onChange={setDraft}
            onSave={saveDraft}
          />
        </div>
      )}
    </section>
  );
}
