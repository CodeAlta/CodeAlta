import type { SnippetItem } from "#neoastra";

export type SnippetScope = "project" | "space" | "global";

export type SnippetGesture = Readonly<{ kind: "recall" | "quickCreate"; slot: number }>;

export type SnippetKeyEvent = Readonly<{
  key: string;
  code?: string;
  ctrlKey?: boolean;
  altKey?: boolean;
  shiftKey?: boolean;
  metaKey?: boolean;
  repeat?: boolean;
  isComposing?: boolean;
  keyCode?: number;
  defaultPrevented?: boolean;
  getModifierState?: (keyArg: string) => boolean;
}>;

/**
 * Extracts shortcut slot 1..9 from a keyboard event. Matches physical `event.code` (`Digit1..Digit9`,
 * `Numpad1..Numpad9`) first so AZERTY and other non-US layouts work consistently, falling back to `event.key`.
 */
export function parseSnippetDigit(code?: string, key?: string): number | null {
  if (code) {
    const match = /^(?:Digit|Numpad)([1-9])$/u.exec(code);
    if (match) return Number(match[1]);
  }
  if (key && /^[1-9]$/u.test(key)) return Number(key);
  return null;
}

/**
 * Recognizes prompt-local snippet shortcuts:
 * - `Ctrl+1..9`: instant recall at cursor
 * - `Ctrl+Shift+1..9`: quick-create from selection (always safe across keyboard layouts)
 * - `Ctrl+Alt+1..9`: quick-create from selection when AltGr is not active (safe on US QWERTY while never stealing
 *   AltGr characters such as `#`, `{`, `[`, `|`, `\` on European layouts)
 */
export function matchSnippetGesture(event: SnippetKeyEvent): SnippetGesture | null {
  if (event.defaultPrevented || event.repeat || event.isComposing || event.keyCode === 229 || event.metaKey || !event.ctrlKey) {
    return null;
  }
  const slot = parseSnippetDigit(event.code, event.key);
  if (slot === null) return null;
  if (!event.shiftKey && !event.altKey) return { kind: "recall", slot };
  if (event.shiftKey && !event.altKey) return { kind: "quickCreate", slot };
  // Windows can report AltGr as Ctrl+Alt alone. Only take an actual digit, never a layout symbol or dead key.
  if (event.altKey && !event.shiftKey && event.key === String(slot) && !event.getModifierState?.("AltGraph")) {
    return { kind: "quickCreate", slot };
  }
  return null;
}

/** Derives a compact human-readable title (at most 60 characters) from the first non-empty line of snippet text. */
export function deriveSnippetTitle(text: string): string {
  const firstLine = text.replace(/\r\n?/gu, "\n").split("\n").map(line => line.trim()).find(line => line.length > 0) ?? "";
  const cleaned = firstLine.replace(/^[#>*\-\s]+/u, "").replace(/\s+/gu, " ").trim();
  if (!cleaned) return "Snippet";
  return cleaned.length <= 60 ? cleaned : `${cleaned.slice(0, 59).replace(/[\uD800-\uDBFF]$/u, "").trimEnd()}…`;
}

/** Finds the active snippet bound to shortcut slot 1..9 after `project > space > global` precedence. */
export function findEffectiveSnippet(items: readonly SnippetItem[], slot: number): SnippetItem | null {
  return items.find(item => item.effectiveShortcut === slot) ?? null;
}

/**
 * Formats snippet text for insertion at the cursor. Inserts verbatim unless inserting directly after a word character
 * with no selection and the snippet starts with a word character, in which case a single space separates them.
 */
export function snippetInsertionText(beforeChar: string, body: string, replacingSelection: boolean): string {
  if (!body) return "";
  if (!replacingSelection && /[\p{L}\p{N}]/u.test(beforeChar) && /^[\p{L}\p{N}]/u.test(body)) {
    return ` ${body}`;
  }
  return body;
}

/** Single-line collapsed preview of a snippet body for list rows. */
export function snippetBodyPreview(body: string, maxLength = 96): string {
  const collapsed = body.replace(/\s+/gu, " ").trim();
  return collapsed.length <= maxLength ? collapsed : `${collapsed.slice(0, maxLength - 1).trimEnd()}…`;
}

const scopeOrder: Readonly<Record<string, number>> = { project: 0, space: 1, global: 2 };

/**
 * Filters and ranks snippets for the session popup dialog:
 * - Every whitespace-separated query term must match title, body, scope, or `ctrl+N`
 * - Effective shortcut-bound snippets rank first in slot order (1..9), followed by title matches, then body matches
 */
export function rankSnippets(items: readonly SnippetItem[], query: string): SnippetItem[] {
  const terms = query.trim().toLowerCase().split(/\s+/u).filter(Boolean);
  if (terms.length === 0) {
    return [...items].sort((a, b) => {
      const aGroup = a.effectiveShortcut !== null ? 0 : a.shortcut !== null ? 1 : 2;
      const bGroup = b.effectiveShortcut !== null ? 0 : b.shortcut !== null ? 1 : 2;
      if (aGroup !== bGroup) return aGroup - bGroup;
      const aSlot = a.effectiveShortcut ?? a.shortcut ?? 99;
      const bSlot = b.effectiveShortcut ?? b.shortcut ?? 99;
      if (aSlot !== bSlot) return aSlot - bSlot;
      const scopeDiff = (scopeOrder[a.scope] ?? 9) - (scopeOrder[b.scope] ?? 9);
      if (scopeDiff !== 0) return scopeDiff;
      return a.title.localeCompare(b.title);
    });
  }

  const scored: { item: SnippetItem; score: number }[] = [];
  for (const item of items) {
    const title = item.title.toLowerCase();
    const body = item.body.toLowerCase();
    const shortcutTag = item.shortcut ? `ctrl+${item.shortcut}` : "";
    const scopeText = item.scope.toLowerCase();
    let total = 0;
    let matched = true;
    for (const term of terms) {
      let best: number | null = null;
      if (shortcutTag && (shortcutTag === term || shortcutTag.includes(term))) best = 0;
      if (title === term) best = Math.min(best ?? 9999, 10);
      else if (title.startsWith(term)) best = Math.min(best ?? 9999, 50);
      else if (title.includes(term)) best = Math.min(best ?? 9999, 100);
      if (scopeText === term) best = Math.min(best ?? 9999, 120);
      if (body.includes(term)) best = Math.min(best ?? 9999, 200);
      if (best === null) { matched = false; break; }
      total += best;
    }
    if (!matched) continue;
    // Slight preference for effective shortcut holders on tied text scores.
    if (item.effectiveShortcut !== null) total -= 5;
    scored.push({ item, score: total });
  }

  scored.sort((a, b) => {
    if (a.score !== b.score) return a.score - b.score;
    const aSlot = a.item.effectiveShortcut ?? 99;
    const bSlot = b.item.effectiveShortcut ?? 99;
    if (aSlot !== bSlot) return aSlot - bSlot;
    return a.item.title.localeCompare(b.item.title);
  });
  return scored.map(entry => entry.item);
}

export type ShortcutSlotStatus = Readonly<{
  sameScopeHolder: SnippetItem | null;
  higherScopeHolder: SnippetItem | null;
}>;

/** Reports whether a shortcut slot is held by another snippet in the same scope or overridden by a higher-precedence scope. */
export function shortcutSlotStatus(
  items: readonly SnippetItem[],
  scope: SnippetScope,
  slot: number,
  editingId: string | null,
): ShortcutSlotStatus {
  const rank = (s: string) => s === "project" ? 3 : s === "space" ? 2 : 1;
  const targetRank = rank(scope);
  let sameScopeHolder: SnippetItem | null = null;
  let higherScopeHolder: SnippetItem | null = null;
  for (const item of items) {
    if (item.shortcut !== slot) continue;
    if (item.scope === scope) {
      if (!item.inherited && (editingId === null || item.id !== editingId)) sameScopeHolder = item;
    } else if (rank(item.scope) > targetRank) {
      if (!higherScopeHolder || rank(item.scope) > rank(higherScopeHolder.scope)) {
        higherScopeHolder = item;
      }
    }
  }
  return { sameScopeHolder, higherScopeHolder };
}

export function scopeLabelKey(scope: string): "Project" | "Space" | "Global" {
  return scope === "project" ? "Project" : scope === "space" ? "Space" : "Global";
}
