import { createContext, useContext, useEffect, useLayoutEffect, useRef, useState, type RefObject } from "react";
import type { PromptInput } from "./PromptEditor";
import { promptTypeEvent } from "./promptTyping";

/** Dispatched on a prompt editor host to open a shortcut-triggered picker (e.g. `detail: "model"` for Ctrl+M). */
export const promptPickerOpenEvent = "codealta-prompt-picker-open";

/** Bounds and default for the configurable prompt popup trigger delay, in milliseconds. */
export const minimumPromptTriggerDelay = 0;
export const defaultPromptTriggerDelay = 0;
export const maximumPromptTriggerDelay = 2000;

/** Clamps a numeric trigger delay to the supported `[0, 2000]` ms integer range; invalid values fall back to 0. */
export function normalizePromptTriggerDelay(value: unknown): number {
  if (typeof value !== "number" || !Number.isFinite(value)) return defaultPromptTriggerDelay;
  return Math.max(minimumPromptTriggerDelay, Math.min(maximumPromptTriggerDelay, Math.trunc(value)));
}

/** Parses a whole-number text input within `[0, 2000]` ms; returns null when blank, non-numeric, or out of range. */
export function parsePromptTriggerDelay(text: string): number | null {
  const trimmed = text.trim();
  if (!/^\d+$/u.test(trimmed)) return null;
  const value = Number(trimmed);
  return Number.isSafeInteger(value) && value >= minimumPromptTriggerDelay && value <= maximumPromptTriggerDelay ? value : null;
}

/** Parses a whole-number text input and clamps it into `[0, 2000]` ms on blur; returns null when not a valid integer. */
export function clampPromptTriggerDelayInput(text: string): number | null {
  const trimmed = text.trim();
  if (!/^\d+$/u.test(trimmed)) return null;
  const value = Number(trimmed);
  return Number.isFinite(value) ? Math.max(minimumPromptTriggerDelay, Math.min(maximumPromptTriggerDelay, Math.trunc(value))) : null;
}

/** Configured delay in milliseconds before typing a prompt trigger character (`/`, `#`, `@`, or plugin trigger) opens its popup. */
export const PromptTriggerDelayContext = createContext<number>(defaultPromptTriggerDelay);

/**
 * Whether Global Search opened from typing `/` at an empty prompt should immediately close and write the typed text
 * back to the prompt: a space or a second `/` right after `/` means the user is typing prose or a path, not a command.
 */
export function shouldDismissCommandSearchToPrompt(fromPrompt: boolean, previous: string, next: string): boolean {
  return fromPrompt && previous === "/" && /^\/[\s/]/u.test(next);
}

/** Whether a prompt holds an active leading `/token` eligible for delayed command search (started from an empty prompt). */
export function activeLeadingCommandSlash(text: string, caret: number): boolean {
  return caret === text.length && /^\/[^\s/]{0,128}$/u.test(text);
}

/** The token at the caret that opened a picker, with the prompt text it was found in. */
export type PromptTrigger = Readonly<{ text: string; start: number; end: number; query: string }>;
export type PromptTokenDetector = (text: string, caret: number) => { start: number; end: number; query: string } | null;
/** A trigger token closed without a choice: its start and the prompt text up to its trigger character. */
export type PromptTriggerDismissal = Readonly<{ start: number; prefix: string }>;

export function dismissPromptTrigger(trigger: PromptTrigger): PromptTriggerDismissal {
  return { start: trigger.start, prefix: trigger.text.slice(0, trigger.start + 1) };
}

/**
 * Whether a dismissal still holds for the prompt text: it lasts while the text up to the trigger character is
 * unchanged, so typing on after the token keeps the picker closed, and deleting the trigger character ends it.
 */
export function promptTriggerDismissalHolds(dismissal: PromptTriggerDismissal, text: string) {
  return text.startsWith(dismissal.prefix);
}

/**
 * Whether a token was just begun by typing its trigger character: the trigger was typed where the token starts
 * (`typedAt`, null after a click, a deletion or a move of the caret). A picker that opens only then (`typedOnly`) stays
 * closed when a deletion, a click or the arrows put the caret in a token; letters typed after the trigger before the
 * picker opens become its query.
 */
export function typedTrigger(typedAt: number | null, span: Readonly<{ start: number }>) {
  return typedAt === span.start;
}

/**
 * Whether a key types the trigger character of a picker. AltGr, which types `@` and `#` on many layouts, reaches the page as
 * Ctrl+Alt on Windows; Ctrl or the Command key alone is a shortcut.
 */
export function typesPromptTrigger(event: Pick<KeyboardEvent, "key" | "ctrlKey" | "altKey" | "metaKey">, trigger: string | undefined) {
  return trigger !== undefined && event.key === trigger && !event.metaKey && (!event.ctrlKey || event.altKey);
}

// The keys that do not end a trigger just typed: they type nothing themselves, or change the next character.
const typingModifiers: ReadonlySet<string> = new Set(["Shift", "Control", "Alt", "Meta", "AltGraph", "CapsLock", "Dead", "Process"]);

/** Ctrl+Space in the prompt opens the picker again for the token at the caret, also one that was closed without a choice. */
export function isPromptPickerReopenKey(event: Pick<KeyboardEvent, "key" | "ctrlKey" | "altKey" | "metaKey" | "shiftKey" | "repeat" | "isComposing">) {
  return event.key === " " && event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey && !event.repeat && !event.isComposing;
}

/**
 * Shared behavior of the prompt pickers (`@` files, `#` issues and tasks, `/` skills): watches the prompt editor, opens a modal
 * dialog when the caret sits in a trigger token, and on close either applies the replacement text or
 * leaves the text as typed; the caret then returns to the editor. A token closed without a choice stays
 * closed while typing goes on, until Ctrl+Space opens it again with the text after the trigger as query. With
 * `typedOnly` (its trigger character), only typing that character opens it by itself: the text it inserts is a token
 * again (`/name`), which a deletion or a click must leave as text.
 */
export function usePromptPicker({ input, edit, enabled, detect, onOpen, focus, typedOnly, allowed, openOn, delay: delayOverride, suppressAutoOpen }: {
  input: RefObject<PromptInput | null>; edit: (text: string, trigger: PromptTrigger) => void; enabled: boolean; detect?: PromptTokenDetector;
  onOpen: (trigger: PromptTrigger) => void; focus: RefObject<HTMLElement | null>; typedOnly?: string;
  /** Event detail matching {@link promptPickerOpenEvent} that opens the picker at the current caret/selection. */
  openOn?: string;
  /** Optional delay override in milliseconds (defaults to {@link PromptTriggerDelayContext}). */
  delay?: number;
  /** Optional predicate suppressing automatic opening for a token (Ctrl+Space reopen still opens it). */
  suppressAutoOpen?: (text: string, span: { start: number; end: number; query: string }) => boolean;
  /**
   * Whether the token that starts at `at` of `text` may open the picker by itself (not in code, for the skills). While
   * it is being answered the picker stays closed, and what is typed meanwhile becomes its query; a token refused stays
   * closed as one closed without a choice, until Ctrl+Space.
   */
  allowed?: (text: string, at: number) => boolean | Promise<boolean>;
}) {
  const contextDelay = useContext(PromptTriggerDelayContext);
  const delay = normalizePromptTriggerDelay(delayOverride ?? contextDelay);
  const latest = useRef({ edit, enabled, detect, onOpen, typedOnly, allowed, openOn, delay, suppressAutoOpen });
  latest.current = { edit, enabled, detect, onOpen, typedOnly, allowed, openOn, delay, suppressAutoOpen };
  const dialog = useRef<HTMLDialogElement>(null);
  // The token for which the picker was closed without a choice: it stays closed for that token.
  const dismissed = useRef<PromptTriggerDismissal | null>(null);
  const composing = useRef(false);
  // Text was just pasted or dropped into the prompt.
  const pasting = useRef(false);
  const [trigger, setTrigger] = useState<PromptTrigger | null>(null);
  const triggerRef = useRef<PromptTrigger | null>(null);
  triggerRef.current = trigger;
  // True when `trigger` came from typing/reopening a detected token (not `openAt`/`openOn`).
  const openedByToken = useRef(false);
  const cancelPendingRef = useRef<(() => void) | null>(null);
  const open = !!trigger;

  const prevDelay = useRef(delay);
  useEffect(() => {
    if (!enabled || prevDelay.current !== delay) {
      prevDelay.current = delay;
      cancelPendingRef.current?.();
    }
  }, [enabled, delay]);

  useLayoutEffect(() => {
    const element = input.current;
    if (!element) return;
    // Where the trigger was just typed (`typedTrigger`).
    let typedAt: number | null = null;
    // The token `allowed` said may open the picker, and the one it is asked about: tracked by generation so a stale
    // response from an earlier deleted-and-retyped token at the same offset can never affect the new one.
    let admitted: string | null = null, askedPrefix: string | null = null, askedGeneration = 0, gone = false;
    // Pending delay timer before opening a newly typed trigger token.
    let delayTimer: ReturnType<typeof setTimeout> | undefined;
    let delayPrefix: string | null = null;
    let delayElapsedPrefix: string | null = null;
    const cancelDelay = () => {
      if (delayTimer !== undefined) { clearTimeout(delayTimer); delayTimer = undefined; }
      delayPrefix = null;
      delayElapsedPrefix = null;
    };
    const cancelPending = () => {
      cancelDelay();
      askedGeneration++;
      askedPrefix = null;
      admitted = null;
    };
    cancelPendingRef.current = () => {
      typedAt = null;
      cancelPending();
    };
    // Opens the picker for the token at the caret; `reopen` also opens it for a token closed without a choice.
    const show = (reopen: boolean, bypassDelay = false) => {
      if (triggerRef.current || dialog.current?.open) return false;
      const detector = latest.current.detect;
      if (!detector) return false;
      const value = element.value;
      if (composing.current || !latest.current.enabled || element.disabled || !element.contains(document.activeElement)) {
        cancelPending();
        return false;
      }
      if (dismissed.current && !promptTriggerDismissalHolds(dismissed.current, value)) dismissed.current = null;
      if (element.selectionStart !== element.selectionEnd) { cancelPending(); return false; }
      const span = detector(value, element.selectionStart);
      if (!span) {
        cancelPending();
        typedAt = null;
        return false;
      }
      // A token that ends up at the caret by pasting (or dropping) text is not one being typed: it stays closed, also at the key-up
      // that ends the paste.
      if (!reopen && pasting.current) { cancelPending(); dismissed.current = dismissPromptTrigger({ text: value, ...span }); return false; }
      if (!reopen && span.start === dismissed.current?.start) { cancelPending(); return false; }
      if (!reopen && latest.current.typedOnly && !typedTrigger(typedAt, span)) { cancelPending(); return false; }
      if (!reopen && latest.current.suppressAutoOpen?.(value, span)) { cancelPending(); return false; }
      const parent = element.closest("dialog");
      if (Array.from(document.querySelectorAll('dialog[open], [role="dialog"][aria-modal="true"]')).some(node => node !== parent)) { cancelPending(); return false; }
      const prefix = value.slice(0, span.start + 1);
      if (delayPrefix !== null && delayPrefix !== prefix) cancelDelay();
      if (askedPrefix !== null && askedPrefix !== prefix) { askedGeneration++; askedPrefix = null; }
      const wait = latest.current.delay;
      if (!reopen && !bypassDelay && wait > 0 && delayElapsedPrefix !== prefix) {
        if (delayPrefix === prefix && delayTimer !== undefined) return false;
        delayPrefix = prefix;
        delayTimer = setTimeout(() => {
          delayTimer = undefined;
          if (gone || delayPrefix !== prefix) return;
          delayPrefix = null;
          delayElapsedPrefix = prefix;
          show(false, true);
        }, wait);
        return false;
      }
      if (!reopen && latest.current.allowed && admitted !== prefix) {
        if (askedPrefix === prefix) return false;
        const answer = latest.current.allowed(value, span.start);
        if (answer === false) { cancelPending(); dismissed.current = { start: span.start, prefix }; return false; }
        if (answer !== true) {
          const generation = ++askedGeneration;
          askedPrefix = prefix;
          // No answer leaves the token closed, as a refusal does: Ctrl+Space still opens it.
          void answer.catch(() => false).then(may => {
            if (gone || askedGeneration !== generation) return;
            askedPrefix = null;
            if (may) { admitted = prefix; show(false, true); } else if (element.value.startsWith(prefix)) dismissed.current = { start: span.start, prefix };
          });
          return false;
        }
      }
      cancelPending();
      const next = { text: value, ...span };
      typedAt = null;
      openedByToken.current = true;
      triggerRef.current = next;
      setTrigger(next);
      latest.current.onOpen(next);
      return true;
    };
    const inspect = () => { show(false); };
    // Cancel pending delay/async checks if caret leaves the pending token without typing.
    const moved = () => {
      if (delayTimer === undefined && askedPrefix === null) return;
      const detector = latest.current.detect;
      const value = element.value;
      const span = detector && element.selectionStart === element.selectionEnd ? detector(value, element.selectionStart) : null;
      const prefix = span ? value.slice(0, span.start + 1) : null;
      if (!prefix || (delayPrefix !== null && prefix !== delayPrefix) || (askedPrefix !== null && prefix !== askedPrefix)) {
        cancelPending();
        typedAt = null;
      }
    };
    const blurred = () => { typedAt = null; cancelPending(); };
    // A key or a click in the prompt: before the editor, so that the caret is still where the key types.
    const pressed = (event: Event) => {
      if (!(event instanceof KeyboardEvent)) { typedAt = null; cancelPending(); }
      else if (typesPromptTrigger(event, latest.current.typedOnly)) {
        cancelPending();
        typedAt = Math.min(element.selectionStart, element.selectionEnd);
      }
      else if (event.key.length > 1 && !typingModifiers.has(event.key)) { typedAt = null; cancelPending(); }
    };
    // A key pressed outside the prompt and given to it (the timeline had the focus) types as one pressed in it: the prompt
    // sees no key then, only this request, before the editor types the character at the caret.
    const redirected = (event: Event) => {
      if ((event as CustomEvent<unknown>).detail === latest.current.typedOnly) {
        cancelPending();
        typedAt = Math.min(element.selectionStart, element.selectionEnd);
      }
    };
    // Captured before the editor, which would otherwise show its own suggestions for Ctrl+Space.
    const reopen = (event: Event) => {
      if (event instanceof KeyboardEvent && isPromptPickerReopenKey(event) && show(true)) { event.preventDefault(); event.stopPropagation(); }
    };
    // The editor applies the pasted text while the event runs: its change, and the caret, are seen by `inspect` within this window.
    let pasteTimer: ReturnType<typeof setTimeout> | undefined;
    const paste = () => { pasting.current = true; typedAt = null; cancelPending(); clearTimeout(pasteTimer); pasteTimer = setTimeout(() => { pasting.current = false; }, 250); };
    const openRequested = (event: Event) => {
      const kind = latest.current.openOn;
      if (!kind || (event as CustomEvent<unknown>).detail !== kind) return;
      if (openAt()) event.preventDefault();
    };
    const begin = () => { composing.current = true; typedAt = null; cancelPending(); };
    const end = () => { composing.current = false; inspect(); };
    element.addEventListener("paste", paste, true); element.addEventListener("drop", paste, true);
    element.addEventListener("input", inspect); element.addEventListener("keyup", inspect); element.addEventListener("click", inspect);
    element.addEventListener("select", moved); element.addEventListener("blur", blurred, true);
    element.addEventListener("keydown", pressed, true); element.addEventListener("pointerdown", pressed, true); element.addEventListener("keydown", reopen, true);
    element.addEventListener(promptTypeEvent, redirected, true);
    element.addEventListener(promptPickerOpenEvent, openRequested);
    element.addEventListener("compositionstart", begin); element.addEventListener("compositionend", end);
    return () => {
      gone = true;
      cancelPendingRef.current = null;
      cancelPending();
      clearTimeout(pasteTimer); pasting.current = false;
      element.removeEventListener("paste", paste, true); element.removeEventListener("drop", paste, true);
      element.removeEventListener("input", inspect); element.removeEventListener("keyup", inspect); element.removeEventListener("click", inspect);
      element.removeEventListener("select", moved); element.removeEventListener("blur", blurred, true);
      element.removeEventListener("keydown", pressed, true); element.removeEventListener("pointerdown", pressed, true); element.removeEventListener("keydown", reopen, true);
      element.removeEventListener(promptTypeEvent, redirected, true);
      element.removeEventListener(promptPickerOpenEvent, openRequested);
      element.removeEventListener("compositionstart", begin); element.removeEventListener("compositionend", end);
    };
  }, [input]);

  useLayoutEffect(() => {
    const element = dialog.current;
    if (!open || !element) return;
    const activeTrigger = triggerRef.current;
    if (openedByToken.current && activeTrigger && latest.current.detect) {
      const inputEl = input.current;
      // If fast typing already moved past or ended the trigger token before React committed the modal, do not steal focus.
      if (!inputEl || inputEl.disabled || composing.current || !latest.current.enabled || !inputEl.contains(document.activeElement)) {
        openedByToken.current = false;
        triggerRef.current = null;
        setTrigger(null);
        return;
      }
      // Always re-detect immediately before showModal so both text edits and pure caret moves cancel a stale open.
      const span = inputEl.selectionStart === inputEl.selectionEnd ? latest.current.detect(inputEl.value, inputEl.selectionStart) : null;
      if (!span || span.start !== activeTrigger.start) {
        openedByToken.current = false;
        triggerRef.current = null;
        setTrigger(null);
        return;
      }
      if (inputEl.value !== activeTrigger.text || span.end !== activeTrigger.end || span.query !== activeTrigger.query) {
        const updated = { text: inputEl.value, ...span };
        triggerRef.current = updated;
        setTrigger(updated);
        latest.current.onOpen(updated);
      }
    }
    element.showModal();
    focus.current?.focus();
    return () => { if (element.open) element.close(); };
  }, [open]);

  /**
   * Opens the picker at the current caret or selection without a trigger token, from a command or shortcut: what is
   * chosen replaces the selection (or inserts at the caret), and closing without a choice changes nothing.
   */
  function openAt() {
    const element = input.current;
    if (!element || composing.current || element.disabled || !latest.current.enabled || triggerRef.current || dialog.current?.open) return false;
    const parent = element.closest("dialog");
    if (Array.from(document.querySelectorAll('dialog[open], [role="dialog"][aria-modal="true"]')).some(node => node !== parent)) return false;
    cancelPendingRef.current?.();
    const rawStart = Math.min(element.selectionStart ?? element.value.length, element.value.length);
    const rawEnd = Math.min(element.selectionEnd ?? rawStart, element.value.length);
    const start = Math.min(rawStart, rawEnd);
    const end = Math.max(rawStart, rawEnd);
    const next = { text: element.value, start, end, query: "" };
    openedByToken.current = false;
    triggerRef.current = next;
    setTrigger(next);
    latest.current.onOpen(next);
    return true;
  }

  /**
   * Closes the picker; with `next` the prompt takes the replacement text, otherwise it stays as typed. `keepClosed` keeps the
   * token closed in the replacement text too, when that still reads as one (`#12.`).
   */
  function close(next?: { text: string; caret: number; keepClosed?: boolean }) {
    const value = triggerRef.current;
    if (!value) return;
    openedByToken.current = false;
    triggerRef.current = null;
    cancelPendingRef.current?.();
    setTrigger(null);
    // The window closes now, not at the next render: what the choice is given to may refuse to change under a modal window.
    if (dialog.current?.open) dialog.current.close();
    // A picker opened at the caret (`openAt`) has no token to keep closed.
    if (next) { latest.current.edit(next.text, value); if (next.keepClosed) dismissed.current = dismissPromptTrigger(value); }
    if (latest.current.openOn) {
      // The shortcut edits Monaco synchronously. A later frame would overwrite a new selection or steal focus.
      const element = input.current;
      if (element?.isConnected && !element.disabled) {
        element.focus();
        if (next && element.value === next.text) element.setSelectionRange(next.caret, next.caret);
        else if (!next && element.value === value.text && (element.selectionStart !== value.start || element.selectionEnd !== value.end))
          element.setSelectionRange(value.start, value.end);
      }
      return;
    }
    if (!next && value.end > value.start) dismissed.current = dismissPromptTrigger(value);
    const caret = next?.caret ?? value.end;
    const written = next?.text ?? input.current?.value;
    // Focus returns as soon as the editor has taken the new text; falling back to the next animation frame when
    // controlled state updates asynchronously.
    const restore = () => {
      const element = input.current;
      if (!element?.isConnected || element.disabled) return false;
      element.focus();
      if (element.value === written) { element.setSelectionRange(caret, caret); return true; }
      return false;
    };
    if (!next) {
      restore();
      return;
    }
    queueMicrotask(() => {
      if (!restore()) requestAnimationFrame(() => { restore(); });
    });
  }
  return { trigger, dialog, close, openAt };
}

export type OpenCommandSearch = (initialText?: string, options?: Readonly<{ restoreOnEscape?: string }>) => boolean | void;

/**
 * Delays opening the empty-prompt `/` command search when a non-zero prompt trigger delay is configured.
 * Typing `/` in an empty prompt writes `/` into the editor and waits `delay` ms; typing a space, a second `/`,
 * deleting, moving the caret, blurring, submitting, pasting, or starting IME composition cancels it immediately.
 * Returns `active` (whether delayed mode handles empty-prompt `/`) and `isOwning` (true only while a delayed
 * empty-prompt `/` is currently armed, so `SkillPromptPicker` suppresses auto-open only for that owned trigger).
 */
export function useDelayedCommandSlash({ input, edit, enabled, onOpenCommands, delay: delayOverride }: {
  input: RefObject<PromptInput | null>;
  edit: (text: string) => void;
  enabled: boolean;
  onOpenCommands?: OpenCommandSearch;
  delay?: number;
}): Readonly<{ active: boolean; isOwning: () => boolean }> {
  const contextDelay = useContext(PromptTriggerDelayContext);
  const delay = normalizePromptTriggerDelay(delayOverride ?? contextDelay);
  const active = enabled && delay > 0 && !!onOpenCommands;
  const latest = useRef({ edit, enabled, onOpenCommands, delay });
  latest.current = { edit, enabled, onOpenCommands, delay };
  const armedRef = useRef(false);
  const isOwning = useRef(() => armedRef.current).current;

  useLayoutEffect(() => {
    const element = input.current;
    if (!element || !active) {
      armedRef.current = false;
      return;
    }
    let timer: ReturnType<typeof setTimeout> | undefined;
    let composing = false;
    let pasting = false;
    let pasteTimer: ReturnType<typeof setTimeout> | undefined;
    const cancel = () => {
      if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
      armedRef.current = false;
    };
    const fire = () => {
      timer = undefined;
      if (!armedRef.current) return;
      armedRef.current = false;
      const { enabled: nowEnabled, onOpenCommands: openCommands, edit: applyEdit } = latest.current;
      if (!nowEnabled || !openCommands || composing || pasting || element.disabled || !element.contains(document.activeElement)) return;
      if (element.selectionStart !== element.selectionEnd) return;
      const value = element.value;
      if (!activeLeadingCommandSlash(value, element.selectionStart)) return;
      const parent = element.closest("dialog");
      if (Array.from(document.querySelectorAll('dialog[open], [role="dialog"][aria-modal="true"]')).some(node => node !== parent)) return;
      // Clear the draft only when Global Search actually admitted the request; preserve the typed text on Escape.
      if (openCommands(value, { restoreOnEscape: value }) !== false) applyEdit("");
    };
    const arm = () => {
      cancel();
      if (composing || pasting || element.disabled || !latest.current.enabled) return;
      if (element.value.length !== 0 || element.selectionStart !== 0 || element.selectionEnd !== 0) return;
      armedRef.current = true;
      timer = setTimeout(fire, latest.current.delay);
    };
    const check = () => {
      if (!armedRef.current) return;
      if (composing || pasting || element.disabled || !latest.current.enabled || !element.contains(document.activeElement)
        || element.selectionStart !== element.selectionEnd || !activeLeadingCommandSlash(element.value, element.selectionStart)) {
        cancel();
      }
    };
    const pressed = (event: Event) => {
      if (!(event instanceof KeyboardEvent)) { cancel(); return; }
      if (event.repeat || event.isComposing || event.keyCode === 229) return;
      if (typesPromptTrigger(event, "/") && element.value.length === 0 && element.selectionStart === 0 && element.selectionEnd === 0) {
        arm();
      } else if (event.key.length > 1 && !typingModifiers.has(event.key)) {
        cancel();
      }
    };
    const redirected = (event: Event) => {
      if ((event as CustomEvent<unknown>).detail === "/" && element.value.length === 0 && element.selectionStart === 0 && element.selectionEnd === 0) arm();
    };
    const paste = () => { pasting = true; cancel(); clearTimeout(pasteTimer); pasteTimer = setTimeout(() => { pasting = false; }, 250); };
    const begin = () => { composing = true; cancel(); };
    const end = () => { composing = false; };
    element.addEventListener("keydown", pressed, true);
    element.addEventListener("pointerdown", cancel, true);
    element.addEventListener("blur", cancel, true);
    element.addEventListener("input", check);
    element.addEventListener("select", check);
    element.addEventListener("paste", paste, true);
    element.addEventListener("drop", paste, true);
    element.addEventListener("compositionstart", begin);
    element.addEventListener("compositionend", end);
    element.addEventListener(promptTypeEvent, redirected, true);
    return () => {
      cancel();
      clearTimeout(pasteTimer);
      element.removeEventListener("keydown", pressed, true);
      element.removeEventListener("pointerdown", cancel, true);
      element.removeEventListener("blur", cancel, true);
      element.removeEventListener("input", check);
      element.removeEventListener("select", check);
      element.removeEventListener("paste", paste, true);
      element.removeEventListener("drop", paste, true);
      element.removeEventListener("compositionstart", begin);
      element.removeEventListener("compositionend", end);
      element.removeEventListener(promptTypeEvent, redirected, true);
    };
  }, [input, active, delay]);

  return { active, isOwning };
}
