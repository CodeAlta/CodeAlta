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

/** What waits during a dead key or a Compose key: nothing yet, or a single sign. A letter is of an input method. */
const waitingSign = /^[^\p{Lu}\p{Ll}\p{Lo}]?$/u;

/** How long an end is held when nothing at all follows it (ms): the letter comes with the key that ended the dead key. */
const heldEnd = 250;

/** Follows the dead keys of the editors created from now on. */
export function installDeadKeys(monaco: typeof Monaco): void {
  monaco.editor.onDidCreateEditor(editor => {
    const host = editor.getContainerDomNode();
    let sign = "", held: { input: EventTarget; timer: number } | undefined;
    const release = () => {
      if (!held) return;
      const { input, timer } = held;
      held = undefined; sign = "";
      clearTimeout(timer);
      input.dispatchEvent(new CompositionEvent("compositionend", { data: "", bubbles: true }));
    };
    // Each one hears the event before the editor does.
    const on = <K extends keyof HTMLElementEventMap>(type: K, listener: (event: HTMLElementEventMap[K]) => void) => host.addEventListener(type, listener, true);
    const follow = (event: CompositionEvent) => {
      const waits = waitingSign.test(event.data);
      sign = waits ? event.data : "";
      host.toggleAttribute("data-dead-key", waits);
    };
    on("compositionstart", event => { release(); follow(event); });
    on("compositionupdate", follow);
    on("compositionend", event => {
      if (sign && !event.data && event.target) {
        event.stopImmediatePropagation();
        held = { input: event.target, timer: window.setTimeout(release, heldEnd) };
        return;
      }
      if (held) clearTimeout(held.timer);
      held = undefined; sign = "";
      host.removeAttribute("data-dead-key");
    });
    // The key that an input method took has no name: the letter follows it.
    on("keydown", event => { if (event.key !== "Unidentified") release(); });
    on("beforeinput", event => { if (event.inputType !== "insertFromComposition") release(); });
    for (const type of ["keyup", "pointerdown", "blur"] as const) on(type, release);
  });
}
