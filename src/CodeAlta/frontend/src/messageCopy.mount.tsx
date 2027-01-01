import { StrictMode } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { TimelineMessage } from "./TimelineMessage";
import { buildTimelineItems, type HistoryEntry } from "./timeline";
import { createMessageReader, MessageReaderContext } from "./wholeMessage";
import type { MessageTextResponse } from "#neoastra";

// No host, real clipboard or profile: delayed reads and permission refusals are controlled by the test.
const root = createRoot(document.getElementById("root")!);
const full = "# Whole message\n\n" + "A line of Markdown.\n".repeat(150) + "THE HIDDEN END";
const state = { copies: [] as string[], reports: [] as string[], reads: 0, mode: "ok", opened: 0 };
// What a failed copy writes to the console, which the window sends to its log.
console.warn = (message: string) => { state.reports.push(/^Message copy failed: (\w+)\.$/.exec(message)?.[1] ?? message); };
let release = () => {}, session = "one";
let entry: HistoryEntry = { offset: "42", eventType: "contentCompleted", kind: "Assistant", phase: null,
  sessionId: session, providerId: "provider", runId: "run", contentId: "body", activityId: null,
  parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null, timestamp: "2026-12-22T00:00:00Z",
  tool: null, files: null, images: null, text: full.slice(0, 100), details: null, textTruncated: true, detailsTruncated: false, bodyOmitted: false };
function reader() {
  const text = session === "one" ? full : "A different session at the same offset";
  return createMessageReader(async (): Promise<MessageTextResponse> => {
    state.reads++;
    if (state.mode === "held") await new Promise<void>(resolve => { release = resolve; });
    return state.mode === "missing" ? { status: "missing_record", text: null }
      : { status: "ok", text: { text, length: text.length, more: false } };
  }, session, session);
}
let read = reader();
class Item {
  data: Record<string, Promise<Blob>>;
  constructor(data: Record<string, Promise<Blob>>) { this.data = data; }
}
Object.defineProperty(window, "ClipboardItem", { configurable: true, value: Item });
Object.defineProperty(navigator, "clipboard", { configurable: true, value: {
  async write(items: Item[]) {
    state.opened++;
    if (state.mode === "denied") throw new DOMException("private exception text", "NotAllowedError");
    const text = await (await items[0].data["text/plain"]).text();
    state.copies.push(text);
  },
  async writeText(text: string) {
    state.opened++;
    if (state.mode === "denied") throw new DOMException("private exception text", "NotAllowedError");
    state.copies.push(text);
  },
} });
function render() {
  flushSync(() => root.render(<StrictMode>
    <MessageReaderContext.Provider value={read}><div className="ide-shell"><TimelineMessage item={buildTimelineItems([entry])[0]} /></div></MessageReaderContext.Provider>
  </StrictMode>));
}
Object.assign(window, { messageCopyFixture: {
  state, full, mode(value: string) { state.mode = value; }, release() { release(); },
  emptyPreview() { entry = { ...entry, text: "" }; render(); },
  changeSession() { session = "two"; read = reader(); render(); },
  unmount() { flushSync(() => root.unmount()); },
} });
render();
