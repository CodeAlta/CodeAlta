// The review of the changes in real diffs, over a reviews hub whose host is in memory: one diff with its comments
// (`useDiffComments` under a `ChangesReviewContext`), the view of all files (`AllChanges`), or the whole Changes tab
// (`ProjectChangesPanel`) over a played git host. The page shows one of them at a time through `diffReviewFixture.show`.
import { StrictMode, useMemo, useRef, useState } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { ReviewViewedDto } from "#neoastra";
import { AllChanges } from "../changes/AllChanges";
import { ProjectChangesPanel } from "../changes/ProjectChangesPanel";
import type { ChangeContent, ChangedFile, ChangesFocus } from "../changes/projectChanges";
import type { FileTab } from "../fileTabs";
import { DiffEditor, type DiffEditorHandle, type DiffEditors, type DiffSide } from "../monaco/DiffEditor";
import { monaco } from "../monaco/monacoEnvironment";
import type { Worktree } from "../worktrees/worktrees";
import { createReviewDrafts } from "./reviewDrafts";
import { createReviewsHub, type ReviewsApi } from "./reviewsHub";
import { createReviewServer } from "./reviewServer.mount";
import type { ReviewThread } from "./reviewThreads";
import { ChangesReviewContext, useDiffComments, type ChangesReviewValue } from "./useDiffComments";
import { ReviewsHubContext, useReviewActions, useReviewList } from "./useReviews";

const lines = (count: number, name: (line: number) => string) => Array.from({ length: count }, (_, index) => name(index + 1)).join("\n") + "\n";
// Four hundred old lines. The new text changes 50-52, removes 100-104 and adds three lines after 300 (new 296-298).
const original = lines(400, line => `line ${line}`);
const modified = lines(400, line => line >= 50 && line <= 52 ? `line ${line} changed` : `line ${line}`)
  .replace(/line 10[0-4]\n/g, "").replace("line 300\n", "line 300\nadded 1\nadded 2\nadded 3\n");
const path = "src/file.txt";
const scope = { projectId: "p", checkout: null };
const changes = { kind: "changes" } as const;

// The host: the threads of the review in memory, and the files marked viewed, which it records.
const server = createReviewServer(modified);
const viewed: ReviewViewedDto[] = [];
const viewedAsked: { target: string; path: string; revision: string | null }[] = [];
// The page can make the host wait before it writes a comment, as a slow host does.
const adds = { held: false, waiting: [] as (() => void)[] };
const api: ReviewsApi = {
  ...server.api,
  async add(request, options) {
    state.calls.push(`add:${request.checkout}:${request.path}`);
    if (adds.held) await new Promise<void>(resolve => adds.waiting.push(resolve));
    return server.api.add(request, options);
  },
  async list(request, options) { const reply = await server.api.list(request, options); return { ...reply, viewed: [...viewed] }; },
  async viewed(request) {
    viewedAsked.push({ target: request.target, path: request.path, revision: request.revision });
    const index = viewed.findIndex(entry => entry.target === request.target && entry.path === request.path);
    if (index >= 0) viewed.splice(index, 1);
    if (request.revision !== null) viewed.push({ target: request.target, path: request.path, revision: request.revision });
    return { status: "ok", message: null };
  },
};
const hub = createReviewsHub(api);
hub.connect("epoch");

const state = {
  mode: null as "diff" | "all" | "panel" | null,
  editors: null as DiffEditors | null,
  handle: { current: null } as { current: DiffEditorHandle | null },
  inline: [] as boolean[],
  /** What the review value of the diff fixture was asked: `shown:<id>`, `sideBySide`, `register:<path>`. */
  calls: [] as string[],
  /** The threads the review value gives the diffs. */
  threads: [] as readonly ReviewThread[],
  set: (_: Partial<DiffLook>) => { },
  want: (_: ReviewThread) => { },
  review: (_: "changes" | "branch", _checkout?: string) => { },
};

// One diff and its comments, as the Changes tab shows the selected file.
type DiffLook = { sideBySide: boolean };
function DiffFixture() {
  const [look, setLook] = useState<DiffLook>({ sideBySide: true });
  const [wanted, setWanted] = useState<Readonly<{ thread: ReviewThread }> | null>(null);
  state.set = values => setLook(current => ({ ...current, ...values }));
  state.want = thread => setWanted({ thread });
  const list = useReviewList(hub, scope, changes);
  const actions = useReviewActions(hub, scope);
  state.threads = list.threads;
  const [register] = useState(() => (registered: string) => { state.calls.push(`register:${registered}`); return () => { }; });
  const [drafts] = useState(createReviewDrafts);
  const value = useMemo<ChangesReviewValue>(() => ({
    threads: list.threads, actions, blocked: null, drafts, viewed: new Set(), setViewed: null, wanted, register, commentFile: () => { },
    // Written as the Changes tab writes it: through the hub, on the file of the diff.
    add: async (written, side, lines, body, suggestion) =>
      (await hub.add(scope, changes, { path: written, side, startLine: lines.startLine, endLine: lines.endLine, body, suggestion })).ok,
    shown: done => { state.calls.push(`shown:${done.thread.id}`); setWanted(current => current === done ? null : current); },
    sideBySide: () => { state.calls.push("sideBySide"); setLook(current => ({ ...current, sideBySide: true })); },
  }), [list.threads, actions, drafts, wanted, register]);
  return <ChangesReviewContext.Provider value={value}><DiffWithComments sideBySide={look.sideBySide} /></ChangesReviewContext.Provider>;
}

function DiffWithComments({ sideBySide }: { sideBySide: boolean }) {
  const [editors, setEditors] = useState<DiffEditors | null>(null);
  const [inline, setInline] = useState(false);
  const handle = useRef<DiffEditorHandle | null>(null);
  state.editors = editors; state.handle = handle;
  const comments = useDiffComments({ editors, inline: inline || !sideBySide, path, unfold: (side, line) => handle.current?.reveal(side, line) });
  return <div style={{ width: 1100 }}>
    <div id="notes">{comments.notes}</div>
    <div id="diff" style={{ width: 1100, height: 800 }}>
      <DiffEditor documentKey="document" original={original} modified={modified} language="plaintext" label={path} sideBySide={sideBySide} wrap={false}
        ignoreWhitespace={false} collapseUnchanged comments onEditors={setEditors} onInline={value => { state.inline.push(value); setInline(value); }} handle={handle} />
    </div>
    {comments.portals}
  </div>;
}

// The view of all files: two files changed alike, whose reads wait until the page lets them go.
const allText = (name: string) => lines(400, line => `${name} line ${line}`);
const allFiles: readonly ChangedFile[] = ["a.txt", "b.txt"].map(name => ({ path: name, originalPath: null, status: "modified", insertions: 3, deletions: 3, binary: false, revision: `r-${name}` }));
const reads = { open: false, waiting: [] as (() => void)[], count: 0 };
const readAll = (file: ChangedFile, signal: AbortSignal) => new Promise<ChangeContent | string>((resolve, reject) => {
  const go = () => {
    if (signal.aborted) { reject(new DOMException("Aborted", "AbortError")); return; }
    reads.count++;
    const before = allText(file.path);
    resolve({ path: file.path, revision: file.revision, original: before, originalState: "text",
      modified: before.replace(/ line 20[123]\n/g, match => match.replace(" line ", " changed ")), modifiedState: "text" });
  };
  if (reads.open) setTimeout(go, 10); else reads.waiting.push(go);
});
const allLook = { sideBySide: true, wrap: false, ignoreWhitespace: false, collapseUnchanged: true };
const nothing = () => { };
const noFolds: ReadonlySet<string> = new Set();
function AllFixture() {
  const list = useReviewList(hub, scope, changes);
  const actions = useReviewActions(hub, scope);
  state.threads = list.threads;
  const [register] = useState(() => () => () => { });
  const [drafts] = useState(createReviewDrafts);
  const [wanted, setWanted] = useState<Readonly<{ thread: ReviewThread }> | null>(null);
  state.want = thread => setWanted({ thread });
  const value = useMemo<ChangesReviewValue>(() => ({ threads: list.threads, actions, blocked: null, drafts, viewed: new Set(), setViewed: null, wanted, register,
    commentFile: nothing, add: null, sideBySide: null,
    shown: done => { state.calls.push(`shown:${done.thread.id}`); setWanted(current => current === done ? null : current); } }), [list.threads, actions, drafts, wanted, register]);
  return <ChangesReviewContext.Provider value={value}>
    <div className="changes-diff-surface" style={{ width: 1100, height: 1000 }}>
      <AllChanges files={allFiles} scope="all" visible look={allLook} current="a.txt" reveal={null} collapsed={noFolds} truncated={false} read={readAll}
        openable={() => null} onCurrent={nothing} onToggle={nothing} onOpenFile={nothing} onStale={nothing} />
    </div>
  </ChangesReviewContext.Provider>;
}

// The Changes tab over a played git host: two changed files, a.txt and b.txt, with the texts of the single diff but
// for their first line, which names them. The page can take a file out of the changes, cut it to its first lines (its
// third line is then the one that changed), make it a new file, with no old side, or a file whose new side is binary: the
// host says so the next time it is asked.
type Played = { nested: boolean; files: string[]; cut: Record<string, number>; added: string[]; binary: string[] };
const played = { nested: false, files: ["a.txt", "b.txt"], cut: {}, added: [], binary: [], version: 1 } as Played & { version: number };
const revisionOf = (file: string) => played.binary.includes(file) ? `rev-${file}-binary` : played.cut[file] ? `rev-${file}-${played.cut[file]}` : `rev-${file}`;
const panelText = (text: string, file: { path: string; worktree?: string }, changed = false) => {
  // Two nested checkouts can show the same path. Give their models distinct text.
  const name = played.nested ? `${file.worktree ?? "/repo/api"}/${file.path}` : file.path;
  const named = text.replace("line 1\n", `${name} line 1\n`), cut = played.cut[file.path];
  return cut ? named.split("\n").slice(0, cut).join("\n").replace("line 3", changed ? "line 3 changed" : "line 3") + "\n" : named;
};
const gitApi = {
  changes: async (request: { comparison?: string; worktree?: string }) => ({ status: "ok", projectId: "p", revision: `r${played.version}`,
    root: request.worktree ?? (played.nested ? "/repo/api" : "/repo"), prefix: "", branch: "main", detached: false,
    repositories: played.nested ? ["api", "ui"].map(path => ({ path, root: "/repo/" + path, changedFiles: 2 })) : null,
    comparison: request.comparison ?? "head", baseReference: null, baseAhead: null, insertions: 8, deletions: 16, truncated: false,
    files: played.files.map((name): ChangedFile => ({ path: name, originalPath: null, status: "modified", insertions: 4, deletions: 8, binary: false, revision: revisionOf(name) })) }),
  commits: async () => ({ status: "ok", projectId: "p", revision: "c", commits: [], more: false }),
  file: async (request: { path: string; worktree?: string }) => {
    state.calls.push(`file:${request.worktree}:${request.path}`);
    return played.binary.includes(request.path)
      ? { status: "ok", projectId: "p", path: request.path, revision: revisionOf(request.path), originalState: "text", modifiedState: "binary", original: panelText(original, request), modified: null }
      : played.added.includes(request.path) ? { status: "ok", projectId: "p", path: request.path, revision: revisionOf(request.path), originalState: "absent", modifiedState: "text", original: null, modified: panelText(modified, request, true) }
      : { status: "ok", projectId: "p", path: request.path, revision: revisionOf(request.path), originalState: "text", modifiedState: "text",
        original: panelText(original, request), modified: panelText(modified, request, true) };
  },
};
const checkout: Worktree = { path: "/repo", name: "repo", branch: "main", head: "1234567", main: true, project: true, locked: false, missing: false, folder: "/repo", busy: false };
const trees = {
  list: async () => played.nested ? { status: "not_repository" } : ({ status: "ok", projectId: "p", worktrees: [checkout], newFolder: null }),
  remove: async () => ({ status: "failed" }), branches: async () => ({ status: "failed", branches: [], busy: false }), switch: async () => ({ status: "failed" }),
};
const tab: FileTab = { projectId: "p", projectPath: "/repo", view: "changes" };
function PanelFixture() {
  // What an agent or a session asks of the tab: the review of the uncommitted changes, or of the branch.
  const [request, setRequest] = useState<ChangesFocus | null>(null);
  state.review = (kind, worktree) => setRequest({ path: null, review: kind, worktree });
  return <ReviewsHubContext.Provider value={hub}>
    <div style={{ width: 1180, height: 1000 }}>
      <ProjectChangesPanel tab={tab} projectName="App" epoch="epoch" visible active onActivate={nothing} onOpenFile={(path, tree) => state.calls.push(`open:${tree}:${path}`)} sessions={[]} request={request}
        api={gitApi as never} trees={trees as never} />
    </div>
  </ReviewsHubContext.Provider>;
}

const root = createRoot(document.getElementById("root")!);
// The diff the page drives: the one of the diff fixture, or the one the Changes tab shows; for a file of the tab that
// has one side only, the editor that shows it whole.
const panelDiff = () => monaco.editor.getDiffEditors().find(editor => !!document.querySelector(".changes-diff")?.contains(editor.getContainerDomNode()));
const panelSingle = () => monaco.editor.getEditors().find(editor => !!document.querySelector(".changes-one-sided")?.contains(editor.getDomNode()));
const editorOf = (side: DiffSide): monaco.editor.ICodeEditor => {
  const diff = state.mode === "panel" ? panelDiff() : state.editors!.diff;
  return !diff ? panelSingle()! : side === "old" ? diff.getOriginalEditor() : diff.getModifiedEditor();
};
Object.assign(window, { diffReviewFixture: {
  state, server, hub, viewed, viewedAsked, reads, monaco, original, modified,
  /**
   * Shows one fixture, with no thread and nothing viewed; under StrictMode, as the application, unless `strict` is false.
   * `play` is what the git host of the Changes tab says from the start.
   */
  async show(mode: "diff" | "all" | "panel", strict = true, play: Partial<Played> = {}) {
    flushSync(() => root.render(null));
    state.mode = null; state.editors = null; state.calls.splice(0); state.inline.splice(0); state.threads = [];
    server.threads.splice(0); server.asked.splice(0); viewed.splice(0); viewedAsked.splice(0);
    reads.open = false; reads.waiting.splice(0); reads.count = 0;
    Object.assign(played, { nested: false, files: ["a.txt", "b.txt"], cut: {}, added: [], binary: [], version: 1 }, play);
    adds.held = false; adds.waiting.splice(0);
    localStorage.clear();
    await hub.refresh();
    const shown = mode === "diff" ? <DiffFixture /> : mode === "all" ? <AllFixture /> : <PanelFixture />;
    flushSync(() => root.render(strict ? <StrictMode>{shown}</StrictMode> : shown));
    state.mode = mode;
  },
  /** A thread written elsewhere (an agent, another window), on lines of a side of a file of the changes; its id. */
  put(thread: { path?: string; side: DiffSide; startLine: number; endLine: number; body?: string; state?: string }) {
    server.put({ target: "changes", path: thread.path ?? path, side: thread.side, startLine: thread.startLine, endLine: thread.endLine, body: thread.body ?? "", state: thread.state ?? "draft" });
    return server.threads.at(-1)!.id;
  },
  /** Asks the diff to show a thread, as a click in the list of comments does. */
  want(id: string) { state.want(state.threads.find(thread => thread.id === id)!); },
  /** Lets the reads of the view of all files go. */
  release() { reads.open = true; for (const go of reads.waiting.splice(0)) go(); },
  /** What the played git host says the next time it is asked: the changed files, and a file cut to its first lines. */
  play(change: Partial<Played>) { Object.assign(played, change, { version: played.version + 1 }); },
  /** Asks the Changes tab for the review of the uncommitted changes or of the branch, as an agent does. */
  review(kind: "changes" | "branch", worktree?: string) { state.review(kind, worktree); },
  /** Makes the host wait before it writes the comments it is asked from now on, or lets it write them. */
  holdAdds(held: boolean) { adds.held = held; if (!held) for (const go of adds.waiting.splice(0)) go(); },
  /** The first line of the text a side shows and how many lines it has, or null while no editor shows one. */
  shownText(side: DiffSide) {
    const model = (state.mode === "panel" && !panelDiff() && !panelSingle() ? null : editorOf(side))?.getModel();
    return model ? { first: model.getLineContent(1), lines: model.getLineCount() } : null;
  },
  /** Whether the diff of the Changes tab shows a file and has compared its texts: a file switched before would log a comparison it lost. */
  compared(file: string) {
    const diff = panelDiff();
    const model = diff?.getModel();
    return !!model && model.modified.getLineContent(1) === `${file} line 1` && diff!.getLineChanges() !== null;
  },
  /** The modified start lines of the diff changes of the Changes tab, or null while no comparison is ready. */
  lineChanges() {
    return panelDiff()?.getLineChanges()?.map(change => change.modifiedStartLineNumber) ?? null;
  },
  /** The top of a line of a side in the page, or null when the line is not drawn (hidden, or out of the view). */
  lineTop(side: DiffSide, line: number) {
    const editor = editorOf(side), position = editor.getScrolledVisiblePosition({ lineNumber: line, column: 1 });
    const visible = editor.getVisibleRanges().some(range => range.startLineNumber <= line && line <= range.endLineNumber);
    return position && visible ? Math.round(editor.getDomNode()!.getBoundingClientRect().top + position.top) : null;
  },
  /** Page coordinates of the middle of the glyph margin of a line of a side. */
  glyph(side: DiffSide, line: number) {
    const editor = editorOf(side), position = editor.getScrolledVisiblePosition({ lineNumber: line, column: 1 })!;
    const layout = editor.getLayoutInfo(), box = editor.getDomNode()!.getBoundingClientRect();
    return { x: Math.round(box.left + layout.glyphMarginLeft + layout.glyphMarginWidth / 2), y: Math.round(box.top + position.top + position.height / 2) };
  },
  /** The zone of a thread's card (or of the composer, for null) in a side: its top and height in the page, or null. */
  zone(side: DiffSide, id: string | null) {
    const host = editorOf(side).getDomNode()!;
    const inner = host.querySelector(id === null ? ".review-zone .review-editor" : `.review-zone [data-thread-id="${id}"]`);
    const zone = inner?.closest<HTMLElement>(".review-zone");
    if (!zone || !zone.offsetParent) return null;
    const box = zone.getBoundingClientRect();
    return { top: Math.round(box.top), height: Math.round(box.height) };
  },
  /** The view zones of a side whose node is a comment's: Monaco keeps a zone until it is removed, whatever React shows. */
  commentZones(side: DiffSide) {
    const host = editorOf(side).getDomNode()!;
    return Array.from(host.querySelectorAll<HTMLElement>(".view-zones > .review-zone")).map(node => ({ height: Math.round(node.getBoundingClientRect().height), filled: node.childElementCount > 0 }));
  },
  /** How far apart two lines of a side are, in the content (zones between them included), whether drawn or not. */
  span(side: DiffSide, from: number, to: number) { const editor = editorOf(side); return editor.getTopForLineNumber(to) - editor.getTopForLineNumber(from); },
} });
document.documentElement.classList.add("bp6-dark");
