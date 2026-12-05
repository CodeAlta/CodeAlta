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

/** Where the window keeps how the notes drawer was left. */
export const notesDrawerKey = "codealta.slides.notesDrawer";
/** The smallest and the default height of the open drawer, in pixels. */
export const notesDrawerMinimumHeight = 120;
export const notesDrawerDefaultHeight = 240;

/** How the notes drawer was left: open or not, and the height of its editor. */
export type NotesDrawerLayout = Readonly<{ open: boolean; height: number }>;

/** The most the drawer takes of the column it shares with the slide: the slide keeps at least 45 % of it. */
export function notesDrawerMaximumHeight(columnHeight: number): number {
  return Math.max(notesDrawerMinimumHeight, Math.floor(columnHeight * 0.55));
}

/** A height the drawer can have in a column of that height. */
export function clampNotesDrawerHeight(height: number, columnHeight: number): number {
  return Math.max(notesDrawerMinimumHeight, Math.min(notesDrawerMaximumHeight(columnHeight), Math.round(height)));
}

/** Reads how the drawer was left; anything unreadable gives the drawer closed at its default height. */
export function restoreNotesDrawer(read: () => string | null): NotesDrawerLayout {
  try {
    const stored = JSON.parse(read() ?? "null") as Partial<NotesDrawerLayout> | null;
    const height = typeof stored?.height === "number" && Number.isFinite(stored.height) ? Math.max(notesDrawerMinimumHeight, Math.min(2000, Math.round(stored.height))) : notesDrawerDefaultHeight;
    return { open: stored?.open === true, height };
  } catch {
    return { open: false, height: notesDrawerDefaultHeight };
  }
}

/** Keeps how the drawer is left; a window that cannot keep it goes on without. */
export function storeNotesDrawer(layout: NotesDrawerLayout, write: (stored: string) => void): void {
  try { write(JSON.stringify({ open: layout.open, height: layout.height })); } catch { /* storage refused: the drawer still works */ }
}
