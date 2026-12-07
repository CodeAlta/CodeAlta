import { createContext, useContext } from "react";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import { modeName } from "./memoryModel";
import type { MemoryNote } from "./memoryNote";

/** Opens Settings > Memory; null where the window has no settings to open (a fixture of the timeline, the demo). */
export const OpenMemorySettingsContext = createContext<(() => void) | null>(null);

/** The space the window shows, whose memories its sessions read: what a session forgets is looked for there. */
export const MemorySpaceContext = createContext<string | null>(null);

/**
 * A quiet link to Settings > Memory, where what an agent saved or read can be seen and changed. It draws nothing where
 * the window opens no settings.
 */
export function MemorySettingsLink({ label, title, className }: { label: string; title?: string; className?: string }) {
  const open = useContext(OpenMemorySettingsContext);
  if (!open) return null;
  return <button type="button" className={`memory-link${className ? ` ${className}` : ""}`} title={title ?? label}
    // The row of a tool call opens its window on a click: this one goes to Settings instead.
    onClick={event => { event.preventDefault(); event.stopPropagation(); open(); }}><AppIcon name="memory" size={12} /><span>{label}</span></button>;
}

/**
 * What the host told the model about memory with a prompt, under the prompt: the mode the session changed to, and the
 * number of memories recalled for the turn. The content of a recalled memory is not shown here; the note is a link to
 * Settings > Memory.
 */
export function MemoryNoteLine({ note }: { note: MemoryNote }) {
  const { t } = useShellLanguage();
  const open = useContext(OpenMemorySettingsContext);
  const parts = [note.mode && t("Memory: {mode}", { mode: modeName(note.mode, t) }),
    note.recalled === 1 ? t("1 memory recalled") : note.recalled > 1 ? t("{count} memories recalled", { count: note.recalled }) : null].filter(Boolean) as string[];
  if (!parts.length) return null;
  const content = <><AppIcon name="memory" size={12} />{parts.map(part => <span key={part}>{part}</span>)}</>;
  return open ? <button type="button" className="memory-note" data-memory-mode={note.mode ?? undefined} data-memory-recalled={note.recalled || undefined}
    title={t("Open Memory in Settings")} onClick={event => { event.stopPropagation(); open(); }}>{content}</button>
    : <span className="memory-note" data-memory-mode={note.mode ?? undefined} data-memory-recalled={note.recalled || undefined}>{content}</span>;
}
