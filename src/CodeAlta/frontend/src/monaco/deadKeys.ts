import type * as Monaco from "monaco-editor/editor/editor.api.js";

/**
 * Keeps an editor still while a dead key waits for its letter (`´`, then `é`).
 *
 * In a web view without EditContext (WebKit, the one of Linux and macOS) an editor shows the text area that takes its
 * keys over the line for as long as a composition runs: the text before the caret took another background and lost its
 * colors, and the caret of the browser, which is smaller, stood for the one of the editor. An input method needs that
 * text area, to show what it converts and where in it the caret is. A dead key does not: the editor writes the sign
 * that waits in the line too, so the line and its caret stay as they are (`data-dead-key` in style.css).
 *
 * WebKitGTK ends a dead key in two steps: it ends the composition with no text, then gives the letter as the end of
 * another one. The editor drew the line between the two, and its caret went back and forth. The first end is held, so
 * that the letter takes the place of the sign at once, until something else than that letter comes: the dead key was
 * given up.
 */

// GTK shows the dead key's Compose mapping for Space, or a spacing accent or combining mark (append_dead_key).
// Matching every Unicode modifier symbol would also hide Japanese IME text such as ゛ and full-width ＾.
const waitingSign = /^(?:['"`^~_,/¤¨¯°´µ¸\u02b0-\u02ff\u037a\u0384\u0385\u0621]|[\u00a0\u25cc]?[\u0300-\u036f\u1dea]|\u00a0[\u02bd\u3099\u309a])$/u;

/** How long an end is held when nothing at all follows it (ms): the letter comes with the key that ended the dead key. */
const heldEnd = 250;

/** Follows the dead keys of the editors created from now on. */
export function installDeadKeys(monaco: typeof Monaco): void {
  monaco.editor.onDidCreateEditor(editor => {
    const host = editor.getContainerDomNode();
    const stop = new AbortController();
    let kind: "compose" | "dead" | "ime" | undefined;
    let held: { input: HTMLTextAreaElement; timer: number } | undefined;
    // Only the editor's own textarea (when EditContext is absent), not widgets inside host such as Find/Replace.
    const isInput = (target: EventTarget | null): target is HTMLTextAreaElement =>
      target instanceof HTMLTextAreaElement && target.classList.contains("inputarea") && target.closest(".monaco-editor") === editor.getDomNode();
    const clear = () => {
      if (held) clearTimeout(held.timer);
      held = undefined;
      kind = undefined;
      host.removeAttribute("data-dead-key");
    };
    const finish = () => {
      const input = held?.input;
      clear();
      input?.dispatchEvent(new CompositionEvent("compositionend", { data: "", bubbles: true }));
    };
    const release = () => { if (held) finish(); };
    // Each one hears the event before the editor does.
    const on = <K extends keyof HTMLElementEventMap>(type: K, listener: (event: HTMLElementEventMap[K]) => void) =>
      host.addEventListener(type, listener, { capture: true, signal: stop.signal });
    const follow = (event: CompositionEvent) => {
      if (!isInput(event.target)) return;
      // GTK shows a middle dot for Compose, then the keys of the sequence, which can include letters.
      // An empty start says nothing yet; a conversion that began as IME text stays one even on punctuation.
      const sign = waitingSign.test(event.data);
      if (event.data && !kind) kind = event.data === "·" ? "compose" : sign ? "dead" : "ime";
      host.toggleAttribute("data-dead-key", !!event.data && (kind === "compose" || (kind === "dead" && sign)));
    };
    on("compositionstart", event => { if (!isInput(event.target)) return; finish(); follow(event); });
    on("compositionupdate", follow);
    on("compositionend", event => {
      if (!isInput(event.target)) return;
      if (!event.data && host.hasAttribute("data-dead-key")) {
        event.stopImmediatePropagation();
        held ??= { input: event.target, timer: window.setTimeout(release, heldEnd) };
        return;
      }
      clear();
    });
    // The key that an input method took has no name: the letter follows it.
    on("keydown", event => { if (isInput(event.target) && event.key !== "Unidentified") release(); });
    on("beforeinput", event => { if (isInput(event.target) && event.inputType !== "insertFromComposition") release(); });
    on("keyup", event => { if (isInput(event.target)) release(); });
    on("blur", event => { if (isInput(event.target)) finish(); });
    on("pointerdown", release);
    // Switching files disposes the view before removing its textarea. Finish a held cancellation on the old model.
    editor.onWillChangeModel(finish);
    editor.onDidDispose(() => { clear(); stop.abort(); });
  });
}
