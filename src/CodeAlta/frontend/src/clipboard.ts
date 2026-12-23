/**
 * Puts a text on the clipboard. A text still being read comes as a promise: Safari allows a write only during the tap, so
 * the write starts at once and waits for its text, where the browser can. A text that could not be read rejects with its own error.
 */
export async function copyText(window: Window & typeof globalThis, text: string | Promise<string>): Promise<void> {
  // The text can fail even when the clipboard is absent or constructing its item throws synchronously.
  // Observe both promises in those paths too; never let a rejected read become an unhandled rejection.
  if (typeof text !== "string") void text.catch(() => {});
  const clipboard = window.navigator.clipboard;
  if (!clipboard) throw Object.assign(new Error("This page cannot use the clipboard."), { name: "ClipboardUnavailableError" });
  if (typeof text === "string") await clipboard.writeText(text);
  else if (typeof window.ClipboardItem === "function" && typeof clipboard.write === "function") {
    const blob = text.then(value => new window.Blob([value], { type: "text/plain" }));
    void blob.catch(() => {});
    await Promise.all([text, clipboard.write([new window.ClipboardItem({ "text/plain": blob })])]);
  } else await clipboard.writeText(await text);
}
