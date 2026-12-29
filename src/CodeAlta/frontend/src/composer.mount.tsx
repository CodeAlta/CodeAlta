// Test-owned mount of the production composer against a scripted backend: no host and no provider.
// The fixture plays the host's part: it takes or refuses a Send, starts and ends the run, and takes steering.
import { createElement, StrictMode, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type ComponentProps } from "react";
import { createSideQuestions } from "./sideQuestion/sideQuestions";
import { SideQuestionPanel } from "./sideQuestion/SideQuestionPanel";
import { createShellCommands } from "./shellCommands/shellCommands";
import { TimelineMessage } from "./TimelineMessage";
import { liveTextItem } from "./liveTimeline";
import { entryEmphasisProperties, emphasisProperties, restoreTimelineEmphasis } from "./timelineEmphasis/timelineEmphasis";
import { TimelineEmphasisProvider } from "./timelineEmphasis/useTimelineEmphasis";
import { createRoot } from "react-dom/client";
import { monaco } from "./monaco/monacoEnvironment";
import { OwnedSessionPanel } from "./OwnedSessionPanel";
import { ProjectReferenceContext } from "./ProjectReferencePicker";
import { PromptTriggerDelayContext } from "./promptPicker";
import { SkillChoicesContext, type SkillChoices } from "./skillMentions";
import { GlobalSearch, type SearchStart } from "./search/GlobalSearch";
import { typeIntoPrompt } from "./promptTyping";
import { createMutationCapability, createOwnedSubmissions } from "./sessionOperations";
import { createSteeringSubmissions } from "./sessionSteering";
import { createCompactionSubmissions } from "./sessionCompaction";
import { createAbortRunSubmissions } from "./sessionAbortRun";
import { createComposerQueue } from "./composerQueue";
import { createRuntimeStateReader } from "./runtimeState";
import { createDraftIndicators, createPromptAutoSend, draftStorageKey } from "./promptDraft";
import { createNextSendSelectionStore } from "./nextSendSelection";
import { askPluginComposer } from "./pluginUi";
import { deliverHostDrop } from "./hostDrops";
import type { SessionAbortRunRequest, SessionAdmission, SessionCompactRequest, SessionReceiptView, SessionRuntimeBackgroundTaskResponse, SessionRuntimeStateResponse,
  SessionSendRequest, SessionSteerRequest, SessionWithdrawSteerRequest } from "#neoastra";

const unavailable = async (): Promise<never> => { throw new Error("The composer fixture does not offer this operation"); };
const epoch = "fixture-epoch";
const sessionId = "fixture-session";
const runtime = "11111111-1111-4111-8111-111111111111";
let run: string | null = null;
let draining = false;
// A saved session that has not attached to the runtime yet: the host observes no attachment for it.
let attached = true;
let background: SessionRuntimeBackgroundTaskResponse[] = [];
let runs = 0;
let operations = 0;
let sendMode: "accept" | "busy" | "refuse" | "hold" | "lost" | "short" = "accept";
// The Send the host holds (`hold`) until the test lets it be accepted.
let heldSend: (() => void) | null = null;
// The command of the shell (`slow`) that ends when the test says.
let slowCommand: (() => void) | null = null;
let steerMode: "accept" | "pending" | "refuse" | "expired" = "accept";
let withdrawMode: "withdrawn" | "taken" = "withdrawn";
const operationId = () => `22222222-2222-4222-8222-${String(++operations).padStart(12, "0")}`;

const queue = createComposerQueue();
const quoteRef = { current: null as { insertQuote: (quote: string) => boolean } | null };
const submissions = createOwnedSubmissions(async (request): Promise<SessionAdmission> => {
  fixture.sendCalls.push(request);
  if (sendMode === "hold") await new Promise<void>(resolve => { heldSend = resolve; });
  else if (sendMode === "lost") throw new Error("Send reply lost");
  else if (sendMode !== "accept" && sendMode !== "short") return { status: sendMode === "busy" ? "busy" : "invalid_request", epoch: request.expectedEpoch, receipt: null };
  // A short run and its settled receipt have both left the first page before the next observation.
  if (sendMode !== "short") run = `run-${++runs}`;
  return { status: "accepted", epoch: request.expectedEpoch, receipt: { kind: "Send", clientRequestId: request.clientRequestId,
    sessionId: request.sessionId, operationId: operationId(), targetOperationId: null, state: "pending", outcome: null, code: null,
    runId: null } };
}, unavailable);
const steering = createSteeringSubmissions(async (request): Promise<SessionAdmission> => {
  fixture.steerCalls.push(request);
  if (steerMode === "pending") {
    const receipt: SessionReceiptView = { kind: "Steer", clientRequestId: request.clientRequestId, sessionId: request.sessionId,
      operationId: operationId(), targetOperationId: null, state: "pending", outcome: null, code: null, runId: null };
    (window as Window & { fixtureReceiptRows?: SessionReceiptView[] }).fixtureReceiptRows = [receipt];
    return { status: "accepted", epoch: request.expectedEpoch, receipt };
  }
  if (steerMode !== "accept") return { status: steerMode === "refuse" ? "conflict" : "expired", epoch: request.expectedEpoch, receipt: null };
  return { status: "accepted", epoch: request.expectedEpoch, receipt: { kind: "Steer", clientRequestId: request.clientRequestId,
    sessionId: request.sessionId, operationId: operationId(), targetOperationId: null, state: "terminal", outcome: "Completed", code: null,
    runId: request.expectedRunId } };
}, async request => {
  // The run gives a steering prompt to the agent at its next step: until then, the host takes it back.
  fixture.withdrawCalls.push(request);
  return { status: withdrawMode, epoch: request.expectedEpoch, sessionId: request.sessionId };
});
const abortRuns = createAbortRunSubmissions(async (request): Promise<SessionAdmission> => {
  fixture.abortRunCalls.push(request);
  return { status: "accepted", epoch: request.expectedEpoch, receipt: { kind: "AbortRun", clientRequestId: request.clientRequestId,
    sessionId: request.sessionId, operationId: operationId(), targetOperationId: null, state: "terminal", outcome: "Completed",
    code: "cancellation_signalled", runId: null } };
});

// The host takes a compaction and lists its receipt, pending until the test settles it.
const compaction = createCompactionSubmissions(async (request): Promise<SessionAdmission> => {
  fixture.compactCalls.push(request);
  const receipt: SessionReceiptView = { kind: "Compact", clientRequestId: request.clientRequestId, sessionId: request.sessionId, operationId: operationId(),
    targetOperationId: null, state: "pending", outcome: null, code: null, runId: null };
  (window as Window & { fixtureReceiptRows?: unknown[] }).fixtureReceiptRows = [receipt];
  return { status: "accepted", epoch: request.expectedEpoch, receipt };
});

const sideQuestions = createSideQuestions(async (_session, question, thread, signal) => (async function* () {
  // A provider that runs an agent of its own answers no side question: the host says so by its status.
  if (question === "unsupported?") { yield { kind: "error", status: "unsupported", value: "The provider 'fixture' runs an agent of its own." }; return; }
  // A follow-up says how many earlier answered turns it was asked with.
  if (thread.length) { yield { kind: "done", value: `Follow-up to ${question} with ${thread.length} earlier turns` }; return; }
  yield { kind: "text", value: "Answer to " + question + "\n\n### Details\n\n- one\n- two\n\n```ts\nconst n = 1;\n```" };
  // The first question runs until it is stopped; the others are answered, so that they take a follow-up.
  if (question === "why?") await new Promise<void>(resolve => signal.addEventListener("abort", () => resolve(), { once: true }));
  else yield { kind: "done", value: "" };
})());
// The host runs a command in the folder of the session: it says where, what it wrote, and its exit code.
const shellCommands = createShellCommands(async (_session, command) => (async function* () {
  yield { kind: "started", value: "C:\\fixture" };
  yield { kind: "output", value: `ran ${command}\n` };
  if (command === "slow") await new Promise<void>(resolve => { slowCommand = resolve; });
  yield { kind: "exit", exitCode: 0, omitted: 0 };
})());
const forkCalls: string[] = [];
const fixture = {
  canQuote: () => !!quoteRef.current,
  quote: (markdown: string) => quoteRef.current?.insertQuote(markdown) ?? false,
  promptModel: () => monaco.editor.getModels()[0],
  clearDraft: () => localStorage.removeItem(draftStorageKey(sessionId)),
  sideQuestions,
  shellCommands,
  forkCalls,
  // The actual timeline message, beside the panel, for comparing its rendered content and styles.
  showTimelineReference() {
    const host = document.createElement("div"); host.id = "timeline-reference";
    host.className = "timeline-scroll";
    host.style.cssText = "position:fixed;left:-2000px;top:0;width:500px";
    document.querySelector(".ide-shell")!.append(host);
    const emphasis = restoreTimelineEmphasis(() => localStorage.getItem("codealta.desktop.timeline.emphasis.v1"));
    const row = (kind: "User" | "Assistant", text: string, type: "prompt" | "answer") => {
      const item = liveTextItem({ runId: "reference", contentId: kind, kind, text, timestamp: null, sequence: null,
        isComplete: kind === "User", isTruncated: false, startedWithDelta: kind !== "User" });
      return createElement("div", { className: "timeline-single-row", "data-entry-type": type, style: entryEmphasisProperties(type) },
        createElement(TimelineMessage, { item }));
    };
    createRoot(host).render(createElement("div", { className: `messages${emphasis.enabled ? " timeline-appearance-enabled" : ""}`, style: emphasisProperties(emphasis) },
      row("User", "why?", "prompt"), row("Assistant", "Answer to why?\n\n### Details\n\n- one\n- two\n\n```ts\nconst n = 1;\n```", "answer")));
  },
  sendCalls: [] as SessionSendRequest[],
  compactCalls: [] as SessionCompactRequest[],
  attach(value: boolean) { attached = value; },
  /** The host ends the compaction it listed. */
  settleCompaction(outcome: string, code: string | null) {
    const page = window as Window & { fixtureReceiptRows?: SessionReceiptView[] };
    page.fixtureReceiptRows = (page.fixtureReceiptRows ?? []).map(row => row.kind === "Compact" ? { ...row, state: "terminal", outcome, code } : row);
  },
  steerCalls: [] as SessionSteerRequest[],
  withdrawCalls: [] as SessionWithdrawSteerRequest[],
  withdrawMode(value: typeof withdrawMode) { withdrawMode = value; },
  abortRunCalls: [] as SessionAbortRunRequest[],
  sendMode(value: typeof sendMode) { sendMode = value; },
  /** Accepts the Send the host holds. */
  releaseSend() { heldSend?.(); heldSend = null; },
  /** Ends the command `slow`. */
  endSlowCommand() { slowCommand?.(); slowCommand = null; },
  steerMode(value: typeof steerMode) { steerMode = value; },
  /** The run a session already has when the composer opens on it. */
  startRun() { run = `run-${++runs}`; return run; },
  /** The run the host starts from its own queue (the answer of a child session): it drains for as long as it runs. */
  startDrainedRun() { draining = true; return fixture.startRun(); },
  finishRun() { run = null; draining = false; },
  run: () => run,
  background(states: string[]) {
    background = states.map((state, index) => ({ taskId: `job-${index}`, kind: "command", description: `Background command ${index}`,
      toolCallId: null, startedAt: new Date(Date.now() - 5_000).toISOString(), state, isJob: true,
      exitCode: state === "completed" ? 0 : state === "failed" ? 1 : null, endedAt: state === "running" ? null : new Date().toISOString() }));
  },
  /** What the timeline would echo for the prompts sent from this window. */
  echoes: () => submissions.outgoing(epoch, sessionId).map(echo => `${echo.state}:${echo.text}`),
  rows: () => queue.list(epoch, sessionId).map(item => `${item.kind}:${item.state}:${item.count}:${item.text}`),
  enqueueWithImage(text: string) {
    queue.add("Queue", epoch, sessionId, text, [{ title: "Image 1", mediaType: "image/png", base64: "AAAA" }]);
  },
  /** What the shell asks of the composer (a work item started in this session): its answer, and how its prompt ended once it did. */
  ask(kind: "send" | "enqueue" | "text" | "insert" | "draft", text: string) {
    const request = askPluginComposer(kind, sessionId, text);
    const asked = { handled: request.handled, result: request.result, outcome: undefined as boolean | null | undefined };
    void request.completion?.then(value => { asked.outcome = value; }, () => { asked.outcome = null; });
    return asked;
  },
  /**
   * Unmount the workspace as on a space switch. mount(true) starts only the queue handler.
   */
  unmount() { app.render(null); },
  /**
   * The host took a drop of the file manager at a point of the page (Linux, Windows): a folder, and a file whose content
   * it gives once. The answer says whether a composer was there.
   */
  hostDrop(x: number, y: number) {
    const id = "0123456789abcdef0123456789abcdef";
    return deliverHostDrop({ x, y, folders: ["/home/me/docs"], files: [{ id, name: "notes.txt", size: 5 }] },
      async request => request.id === id ? { status: "ok", name: "notes.txt", mediaType: "text/plain", base64: btoa("hello") } : { status: "not_found" });
  },
  mount(hidden = false) { app.render(shell(hidden)); },
  mountFork(text: string) {
    localStorage.setItem(draftStorageKey(sessionId), text);
    const sends = createPromptAutoSend();
    sends.prepare(epoch, sessionId, text, 0, true);
    const autoSend = sends.forSession(epoch, sessionId);
    app.render(createElement(StrictMode, null, createElement(Composer, { ...props, autoSend })));
  },
};
Object.assign(window, { fixture });

const props = {
  epoch, sessionId, submissions, steering, queue, quoteRef,
  onSideQuestion: (question: string) => question ? sideQuestions.ask(sessionId, question) : sideQuestions.list(sessionId),
  onFork: (prompt: string) => { forkCalls.push(prompt); },
  compaction, abortRuns,
  capability: createMutationCapability(epoch), draftIndicators: createDraftIndicators(), permissionReviewer: null,
  selections: createNextSendSelectionStore(key => localStorage.getItem(key), (key, value) => localStorage.setItem(key, value)),
  runtimeReader: createRuntimeStateReader(async request => !attached
    ? { status: "ok", hostEpoch: request.expectedHostEpoch, sessionId: request.sessionId, entry: null, runtimeInstanceId: runtime, coordinatorTransitionInProgress: false }
    : ({ status: "ok", hostEpoch: request.expectedHostEpoch, sessionId: request.sessionId,
    entry: { attachmentGeneration: "12", activeRunId: run, isRetiring: false, isTerminated: false, backgroundTasks: background, queueDrainInProgress: draining,
      providerId: "fixture-provider", providerKey: "fixture-provider", modelId: null, reasoningEffort: null, agentPromptId: null,
      // An idle attachment can have a next-turn prompt selection: normal Send consumes it.
      pendingAgentPromptId: "default", activity: null,
      reportedFastMode: (window as Window & { fixtureReportedFastMode?: boolean | null }).fixtureReportedFastMode ?? null },
    runtimeInstanceId: runtime, coordinatorTransitionInProgress: false } satisfies SessionRuntimeStateResponse)),
};
// The composer with the side questions of its session, as the shell gives them: their count on its button, which shows them.
function Composer(composer: ComponentProps<typeof OwnedSessionPanel>) {
  const view = useSyncExternalStore(sideQuestions.subscribe, () => sideQuestions.view(sessionId));
  return createElement(OwnedSessionPanel, { ...composer, sideQuestionCount: view.threads.length,
    onSideQuestions: () => { if (sideQuestions.isOpen(sessionId)) sideQuestions.close(sessionId); else sideQuestions.list(sessionId); } });
}
// The workspace of the session: the panels over its timeline, among them the slot where the composer shows its shell commands.
function Workspace() {
  const [shellSlot, setShellSlot] = useState<HTMLDivElement | null>(null);
  const popupsEnabled = !!(window as Window & { fixturePopups?: boolean }).fixturePopups;
  const [triggerDelay, setTriggerDelay] = useState(() => (window as Window & { fixtureTriggerDelay?: number }).fixtureTriggerDelay ?? 0);
  const [searchStart, setSearchStart] = useState<SearchStart | null>(null);
  const pendingPromptText = useRef<string | null>(null);
  Object.assign(window, { setTriggerDelay });
  const skills = useMemo<SkillChoices | null>(() => popupsEnabled ? {
    skills: [{ name: "tdd", title: "TDD", description: "Test-driven development.", source: "Builtin" }],
    refresh: () => {},
    mentions: async () => [],
    canBegin: async () => true,
  } : null, [popupsEnabled]);
  useLayoutEffect(() => {
    if (searchStart || !pendingPromptText.current) return;
    const text = pendingPromptText.current;
    pendingPromptText.current = null;
    const prompt = document.querySelector<HTMLElement>("#session-prompt");
    if (prompt) typeIntoPrompt(prompt, text);
  }, [searchStart]);
  const openCommands = popupsEnabled ? (initialText = "/", options?: Readonly<{ restoreOnEscape?: string }>) => {
    if (searchStart) return false;
    setSearchStart({ text: initialText, fromPrompt: true, restoreOnEscape: options?.restoreOnEscape });
    return true;
  } : undefined;
  const content = createElement("div", { className: "session-workspace" },
    createElement("div", { className: "session-timeline-area" }, createElement(StrictMode, null, createElement(SideQuestionPanel, { store: sideQuestions, sessionId, active: true })),
      createElement("div", { className: "shell-command-slot", ref: setShellSlot })),
    createElement("div", { className: "composer-region" }, createElement(ProjectReferenceContext.Provider, { value: references },
      createElement(Composer, { ...props, onOpenCommands: openCommands,
        shellCommands, shellSlot, onShellPanel: () => sideQuestions.close(sessionId) } as ComponentProps<typeof OwnedSessionPanel>))),
    searchStart && createElement(GlobalSearch, {
      snapshot: null, favorites: [], start: searchStart, files: null, available: () => true,
      onCommand: () => setSearchStart(null), onProject: () => {}, onSession: () => {}, onFile: () => {},
      onKeepInPrompt: value => { pendingPromptText.current = value; setSearchStart(null); },
      onClose: () => { if (searchStart.restoreOnEscape) pendingPromptText.current = searchStart.restoreOnEscape; setSearchStart(null); },
    }));
  return createElement(PromptTriggerDelayContext.Provider, { value: triggerDelay },
    createElement(SkillChoicesContext.Provider, { value: skills }, content));
}
// The project of the session, for the `@` picker, in the scenarios that ask for it.
const references = (window as Window & { fixtureReferences?: boolean }).fixtureReferences
  ? { expectedEpoch: epoch, sessionId, projectId: "fixture-project", projectPath: "C:\\fixture" } : null;
const shell = (hidden = false) => createElement(TimelineEmphasisProvider, null, createElement("div", { id: "workspace-shell", className: "ide-shell" },
  hidden ? createElement(ProjectReferenceContext.Provider, { value: references }, createElement(OwnedSessionPanel, { ...props, headless: true, active: false, observing: false }))
    : createElement(Workspace)));
const app = createRoot(document.getElementById("app")!);
app.render(shell());
