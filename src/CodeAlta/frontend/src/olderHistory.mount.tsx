import { StrictMode, useCallback, useRef, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { HistoryCursor, HistoryEntry, HistoryRequest, SessionDisplayView } from "#neoastra";
import { History } from "./HistoryPanel";
import type { TimelinePage } from "./history";
import { createTimelineScrollMemory, useExplicitNewestHistory, useTimelinePosition, type MessageNavigation } from "./timelineScroll";

// The timeline of a session wired as its pane wires it: the history over a journal read a page at a time, in the
// element that scrolls it. Three journals: one whose latest turn is longer than the view, one whose latest turn
// is two messages, one whose latest turn is a little longer than the view. The test holds a read back, makes one fail and puts the timeline behind another tab.
const pageSize = 100;
function journalOf(sessionId: string, sizes: readonly number[]): HistoryEntry[] {
  const journal: HistoryEntry[] = [];
  sizes.forEach((size, at) => {
    const turn = at + 1;
    for (let index = 0; index < size; index++) {
      const user = index === 0;
      journal.push({ offset: String(1000 + journal.length * 100), eventType: "contentCompleted", providerId: "provider", sessionId, runId: `run-${turn}`,
        timestamp: new Date(Date.UTC(2026, 9, 1, 8, turn, index % 60)).toISOString(), kind: user ? "User" : "Assistant", phase: null,
        contentId: user ? `user:${turn}` : `msg:${turn}:${index}`, activityId: null, parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null,
        text: user ? `Prompt of turn ${turn}` : `**Answer ${index}** of turn ${turn}.\n\nIt says something about step ${index}.`, details: null, textTruncated: false,
        tool: null, files: null, images: null, detailsTruncated: false, bodyOmitted: false });
    }
  });
  return journal;
}
const journals: Record<string, HistoryEntry[]> = {
  long: journalOf("long", Array.from({ length: 9 }, () => 120)),
  short: journalOf("short", [...Array.from({ length: 6 }, () => 120), 2]),
  medium: journalOf("medium", [...Array.from({ length: 6 }, () => 120), 14]),
  // A session whose latest turn begins with a folded background-job prompt (no standalone prompt in the turn).
  job: [
    ...journalOf("job", [20]),
    { offset: "9000", eventType: "contentCompleted", providerId: "provider", sessionId: "job", runId: "run-2",
      timestamp: new Date(Date.UTC(2026, 9, 1, 8, 2, 0)).toISOString(), kind: "User", phase: null,
      contentId: "user:job-2", activityId: null, parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null,
      provenance: "background-job",
      text: "[CodeAlta background job]\nJob: job-verify\nTitle: Full verification\nResult: succeeded (exit code 0) after 5 s\n\nAll green.",
      details: null, textTruncated: false, tool: null, files: null, images: null, detailsTruncated: false, bodyOmitted: false },
    ...Array.from({ length: 40 }, (_, index) => ({
      offset: String(9100 + index * 100), eventType: "contentCompleted", providerId: "provider", sessionId: "job", runId: "run-2",
      timestamp: new Date(Date.UTC(2026, 9, 1, 8, 2, 1 + index)).toISOString(), kind: "Assistant", phase: null,
      contentId: `msg:2:${index}`, activityId: null, parentActivityId: null, interactionId: null, sourceSessionId: null, prompt: null, name: null,
      text: `**Answer ${index}** of job turn 2.\n\nComprehensive verification details for step ${index}.`,
      details: null, textTruncated: false, tool: null, files: null, images: null, detailsTruncated: false, bodyOmitted: false,
    })),
  ],
};
const state = { failTail: false, tailFailures: [] as string[], live: false, liveRevision: 1, running: undefined as boolean | undefined,
  reads: [] as (string | null)[], failures: [] as string[], held: null as { wait: Promise<void>; release: () => void } | null };

/** Reverse pages of a journal: the newest records first, then those before the cursor. A read of older records can be held back or made to fail. */
async function read(request: HistoryRequest): Promise<TimelinePage> {
  const journal = journals[request.sessionId];
  const revision = { sessionId: request.sessionId, length: String(1000 + journal.length * 100), lastWriteUtcTicks: "7" };
  const stamp = `stamp:${request.sessionId}:${journal.length}`;
  state.reads.push(request.cursor?.offset ?? null);
  if (!request.cursor && state.failTail) return { status: "read_failed", entries: [], next: null, tailOmitted: false };
  if (!request.cursor && state.tailFailures.length) return { status: state.tailFailures.shift()!, entries: [], next: null, tailOmitted: false };
  if (!request.cursor && request.known && request.known === stamp) return { status: "unchanged", entries: [], next: null, tailOmitted: false, stamp };
  if (request.cursor) {
    await state.held?.wait;
    const code = state.failures.shift();
    if (code) return { status: code, entries: [], next: null, tailOmitted: false };
  }
  const end = request.cursor ? journal.findIndex(entry => entry.offset === request.cursor!.offset) : journal.length;
  const start = Math.max(0, end - pageSize);
  const next: HistoryCursor | null = start > 0 ? { version: 2, ...revision, offset: journal[start].offset } : null;
  return { status: "ok", entries: journal.slice(start, end), next, tailOmitted: false, revision, sources: [], stamp: request.cursor ? null : stamp };
}

const memory = createTimelineScrollMemory();
const fixture = {
  state,
  // Grow the latest turn, or start a new one, while its transcript is unmounted.
  append(newTurn: boolean, sessionId = "long") {
    const journal = journals[sessionId], last = journal.at(-1)!;
    const turn = Number(last.runId!.slice(4)) + (newTurn ? 1 : 0);
    const nextOffset = String(Number(last.offset) + 100);
    journal.push({ ...last, offset: nextOffset, runId: `run-${turn}`, kind: newTurn ? "User" : "Assistant",
      provenance: undefined,
      contentId: newTurn ? `user:${turn}` : `extra:${journal.length}`, text: newTurn ? `Prompt of turn ${turn}` : `New answer in turn ${turn}` });
  },
  send: () => { },
  /** Holds the reads of older records back until `release`. */
  hold() { let release = () => { }; const wait = new Promise<void>(resolve => { release = resolve; }); state.held = { wait, release }; },
  release() { state.held?.release(); state.held = null; },
  show: (_view: { sessionId?: string; observing?: boolean; live?: boolean; liveRevision?: number; running?: boolean | undefined }) => { },
  navigate: (_action: MessageNavigation): unknown => null,
  /** Shows the first message of a turn at the top of the view, as going to a bookmark does. */
  showTurn: (_turn: number): boolean => false,
  /** Adds a line at the end of the timeline every 40 ms, as an answer that streams in does, until `stopStream`. */
  stream() {
    fixture.stopStream();
    streamTimer = window.setInterval(() => {
      const line = document.createElement("p");
      line.textContent = "A line of the answer that streams in.";
      document.getElementById("fixture-stream")?.append(line);
    }, 40);
  },
  stopStream() { window.clearInterval(streamTimer); },
};
let streamTimer = 0;
Object.assign(window, { olderFixture: fixture });

const noop = () => { };
function Pane({ sessionId, observing, liveEnabled, liveRevision, running }: { sessionId: string; observing: boolean; liveEnabled: boolean; liveRevision: number; running?: boolean }) {
  const timeline = useTimelinePosition(sessionId, memory);
  const settled = useRef(() => { }); settled.current = () => timeline.settled();
  const onSettled = useCallback(() => settled.current(), []);
  const [sent, setSent] = useState(0);
  const newest = useExplicitNewestHistory(sessionId, null, null, timeline, noop, sent);
  fixture.send = () => { fixture.append(true); setSent(value => value + 1); };
  const live: SessionDisplayView | null = liveEnabled || state.live ? { sessionId, revision: String(liveRevision + sent), statusKind: null, statusMessage: null,
    configuration: null, conversationWait: null, lifecycle: null, queuedPromptCount: null, generationRate: null, metadataTruncated: false,
    transportTruncated: false, evictedTextItems: "0", evictedToolActivities: "0", unsupportedEvents: "0", text: [], toolActivities: [] } : null;
  fixture.navigate = timeline.navigateMessage;
  fixture.showTurn = turn => timeline.showRow(journals[sessionId].find(entry => entry.contentId === `user:${turn}`)!.offset);
  // As in the window: the panel of the tab that holds the pane is focusable, and so is the timeline, which takes
  // the keyboard of a press in it.
  return <div className="ide-shell" role="tabpanel" tabIndex={-1} style={{ height: "100%" }}><div className="session-workspace" style={{ height: "100%", display: "flex", flexDirection: "column" }}>
    <div className="session-timeline-area" style={{ position: "relative", flex: "1 1 auto", minHeight: 0 }}>
      <div className="timeline-scroll" tabIndex={-1} data-following={timeline.following} ref={timeline.elementRef} style={{ height: "100%", overflowY: "auto" }}
        onScroll={event => timeline.scroll(event.currentTarget)} onWheel={timeline.wheel} onKeyDown={timeline.keyDown} onPointerDown={timeline.pointerDown}
        onPointerMove={timeline.pointerMove} onPointerUp={timeline.pointerEnd} onPointerCancel={timeline.pointerEnd}>
        <History sessionId={sessionId} initialPage={timeline.initialPage} observing={observing} read={read as never} live={live} running={running} newestRequest={newest.requestRef} onNewestResult={newest.onResult} onNotesChange={noop} onSettled={onSettled}
          onBeforeOlder={timeline.beforeOlderPage} onAfterOlder={timeline.afterOlderPage} olderRequest={timeline.olderRequestRef} whenAtRest={timeline.whenAtRest} />
        <div id="fixture-stream" />
      </div>
      {!timeline.following && <button type="button" className="timeline-bottom-button" onClick={() => { newest.cancel(); timeline.jump(); }}>Jump to latest visible</button>}
    </div>
  </div></div>;
}

function Fixture() {
  const [view, setView] = useState<{ sessionId: string; observing: boolean; live: boolean; liveRevision: number; running: boolean | undefined }>({
    sessionId: "long", observing: true, live: false, liveRevision: 1, running: undefined,
  });
  fixture.show = next => flushSync(() => setView(current => {
    const updated = { ...current, ...next };
    if ("live" in next) state.live = updated.live;
    if ("liveRevision" in next) state.liveRevision = updated.liveRevision;
    if ("running" in next) state.running = updated.running;
    return updated;
  }));
  return <Pane key={view.sessionId} sessionId={view.sessionId} observing={view.observing} liveEnabled={view.live} liveRevision={view.liveRevision} running={view.running} />;
}

createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
