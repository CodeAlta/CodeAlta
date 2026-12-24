import { StrictMode } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import { TimelineMessage } from "./TimelineMessage";
import { TimelineDetails } from "./TimelineDetails";
import { buildTimelineItems, type HistoryEntry, type TimelineItem } from "./timeline";
import { liveTextItem } from "./liveTimeline";

// Production presentation with literal records only: no host, model, real clipboard or profile.
const root = createRoot(document.getElementById("root")!);
const copies: string[] = [];
Object.defineProperty(navigator, "clipboard", { value: { writeText: async (text: string) => { copies.push(text); } } });

function entry(text: string): HistoryEntry {
  return { offset: "42", eventType: "contentCompleted", kind: "User", phase: null,
    sessionId: "one", providerId: "provider", runId: "run", contentId: "body", activityId: null,
    parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null, timestamp: "2026-12-24T00:00:00Z",
    tool: null, files: null, images: null, text, details: null, textTruncated: false, detailsTruncated: false, bodyOmitted: false };
}

function render(item: TimelineItem, details = false) {
  flushSync(() => root.render(<StrictMode>{details
    ? <TimelineDetails item={item} current={() => true} onClose={() => {}} />
    : <TimelineMessage item={item} />}</StrictMode>));
}

function show(source: string, phase: "live" | "complete" | "history" = "history", category: TimelineItem["category"] = "user") {
  const record = entry(source);
  const item = phase === "history" ? buildTimelineItems([record])[0] : liveTextItem({
    runId: "run", contentId: "body", kind: "User", text: source, timestamp: record.timestamp,
    isComplete: phase === "complete", isTruncated: false, startedWithDelta: phase === "live", sequence: null,
  });
  render({ ...item, category });
  return { text: document.querySelector(".markdown-content")?.textContent,
    source: record.text, markdown: item.markdown, copy: item.copyMarkdown };
}

Object.assign(window, { userMarkdown: { show, copies,
  stream(source: string) {
    return Array.from({ length: source.length }, (_, index) => {
      const prefix = source.slice(0, index + 1);
      return { prefix, ...show(prefix, "live") };
    });
  },
  details(source: string) {
    const item = buildTimelineItems([entry(source)])[0];
    render({ ...item, detailMarkdown: `**Detail**\n\n${source}` }, true);
  },
  delegated(source: string) {
    render({ ...buildTimelineItems([entry(source)])[0], delegated: true });
  },
} });
