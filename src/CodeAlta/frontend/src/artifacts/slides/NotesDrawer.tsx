import { useEffect, useRef, useState } from "react";
import { Button, Tag, TextArea } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";

/** Estimates speaking time in seconds at a typical presentation cadence (~130 words/min). */
export function estimateSpeakingDuration(markdown: string): Readonly<{ words: number; label: string }> {
  const trimmed = markdown.trim();
  if (!trimmed) return { words: 0, label: "0s" };
  const words = trimmed.split(/\s+/u).filter(Boolean).length;
  const seconds = Math.max(1, Math.round((words / 130) * 60));
  if (seconds < 60) return { words, label: `~${seconds}s` };
  const mins = Math.floor(seconds / 60);
  const rem = seconds % 60;
  return { words, label: rem > 0 ? `~${mins}m ${rem}s` : `~${mins}m` };
}

/** Extracts `notesMarkdown` safely from an `inspect` operation response envelope. */
export function extractNotesFromInspect(raw: unknown): string | null {
  if (!raw || typeof raw !== "object") return null;
  const candidate = "output" in raw ? (raw as { output?: unknown }).output : raw;
  if (!candidate || typeof candidate !== "object") return null;
  const slide = (candidate as { slide?: unknown }).slide;
  if (!slide || typeof slide !== "object") return null;
  const notes = (slide as { notesMarkdown?: unknown }).notesMarkdown;
  return typeof notes === "string" ? notes : "";
}

export type NotesDrawerProps = Readonly<{
  slideId: string;
  slideTitle: string;
  slideNumber: number;
  hasNotes: boolean;
  revision: string;
  readOnly: boolean;
  onLoadNotes: (slideId: string) => Promise<string | null>;
  onSaveNotes: (slideId: string, markdown: string) => Promise<boolean>;
}>;

/**
 * Collapsible speaker notes drawer docked below the focused 16:9 slide canvas.
 * Reads and writes top-level `::: notes` via guarded `inspect` / `set-notes` operations while preserving unsaved
 * local drafts across background revisions.
 */
export function NotesDrawer({
  slideId,
  slideTitle,
  slideNumber,
  hasNotes,
  revision,
  readOnly,
  onLoadNotes,
  onSaveNotes,
}: NotesDrawerProps) {
  const [open, setOpen] = useState(false);
  const [draft, setDraft] = useState("");
  const [saved, setSaved] = useState("");
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [staleOnDisk, setStaleOnDisk] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const loadedSlideRef = useRef<string | null>(null);
  const dirty = draft !== saved;
  const dirtyRef = useRef(false);
  dirtyRef.current = dirty;

  const loadFromHost = async (targetSlideId: string, force: boolean) => {
    setLoading(true);
    setError(null);
    try {
      const text = await onLoadNotes(targetSlideId);
      if (text === null) return;
      if (!force && dirtyRef.current && loadedSlideRef.current === targetSlideId) {
        if (text !== saved) setStaleOnDisk(true);
        return;
      }
      loadedSlideRef.current = targetSlideId;
      setSaved(text);
      setDraft(text);
      setStaleOnDisk(false);
    } catch {
      setError("Could not load speaker notes.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    if (!open) return;
    const slideChanged = loadedSlideRef.current !== slideId;
    void loadFromHost(slideId, slideChanged);
  }, [open, slideId, revision]);

  const handleSave = async () => {
    if (readOnly || saving || !dirty) return;
    setSaving(true);
    setError(null);
    try {
      const ok = await onSaveNotes(slideId, draft);
      if (ok) {
        setSaved(draft);
        setStaleOnDisk(false);
      } else {
        setError("Could not save speaker notes (slide may have changed on disk).");
      }
    } finally {
      setSaving(false);
    }
  };

  const speaking = estimateSpeakingDuration(draft);

  return (
    <section className="slides-notes-drawer" data-open={open || undefined} aria-label="Speaker notes">
      <div className="slides-notes-bar">
        <button
          type="button"
          className="slides-notes-toggle"
          aria-expanded={open}
          onClick={() => setOpen(v => !v)}
        >
          <AppIcon name={open ? "chevronDown" : "chevronRight"} size={13} />
          <AppIcon name="notes" size={13} />
          <span>Speaker notes</span>
          <span className="slides-notes-slide-ref">#{slideNumber} {slideTitle}</span>
          {(hasNotes || saved.trim().length > 0) && !dirty && <Tag minimal round className="slides-notes-tag">Has notes</Tag>}
          {dirty && <Tag minimal round intent="warning" className="slides-notes-tag">Unsaved</Tag>}
        </button>
        {open && (
          <div className="slides-notes-actions">
            {speaking.words > 0 && (
              <span className="slides-notes-stats">{speaking.words} words · {speaking.label}</span>
            )}
            {staleOnDisk && (
              <Button size="small" minimal intent="warning" onClick={() => { void loadFromHost(slideId, true); }}>
                Reload disk
              </Button>
            )}
            {!readOnly && (
              <Button
                size="small"
                intent={dirty ? "primary" : "none"}
                minimal={!dirty}
                disabled={!dirty || saving}
                loading={saving}
                icon={<AppIcon name="save" size={12} />}
                onClick={() => { void handleSave(); }}
              >
                Save notes
              </Button>
            )}
          </div>
        )}
      </div>
      {open && (
        <div className="slides-notes-body">
          {error && <p className="slides-notes-error" role="alert">{error}</p>}
          <TextArea
            fill
            className="slides-notes-input"
            value={draft}
            disabled={loading || readOnly}
            placeholder={readOnly ? "Speaker notes (read-only)" : "Write private speaker notes for this slide (Ctrl+S to save; excluded from audience Present & default exports)…"}
            onChange={e => setDraft(e.currentTarget.value)}
            onKeyDown={e => {
              if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") {
                e.preventDefault();
                void handleSave();
              }
            }}
          />
        </div>
      )}
    </section>
  );
}
