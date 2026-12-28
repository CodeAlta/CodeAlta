// Disposable page; the Git view of a project over a repository the test plays: what it asks the host for, and what it shows of the answers.
import { StrictMode, createElement } from "react";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { ProjectGitActionRequest, ProjectGitBranch, ProjectGitHistoryCommit, ProjectGitHistoryEvent, ProjectGitHistoryRequest, ProjectGitOverviewResponse } from "#neoastra";
import type { ChangesFocus } from "../changes/projectChanges";
import type { FileTab } from "../fileTabs";
import type { Worktree } from "../worktrees/worktrees";
import { GitPanel } from "./GitPanel";
import { GraphLayout } from "./graphLayout";

const root = createRoot(document.getElementById("root")!);
const id = (number: number, prefix = "a") => `${prefix}${number.toString(16).padStart(39, "0")}`;
const time = (minutes: number) => new Date(Date.UTC(2026, 10, 1) - minutes * 60_000).toISOString();
const commit = (value: string, subject: string, parents: string[], minutes: number, author = "Ada"): ProjectGitHistoryCommit => ({ id: value, shortId: value.slice(0, 9), subject, author, time: time(minutes), parents });

// A main line of 900 commits. The first one merges a branch of two, and `feature/search` leaves from the third.
const total = 900;
const history: ProjectGitHistoryCommit[] = [];
for (let index = 0; index < total; index++) {
  const parents = index === total - 1 ? [] : [id(index + 1)];
  if (index === 0) parents.push(id(1, "b"));
  history.push(commit(id(index), index === 0 ? "Merge the parser" : `Change ${index}`, parents, index * 10, index % 7 ? "Ada" : "Grace"));
  if (index === 0) history.push(commit(id(0, "c"), "Search by author", [id(2)], 1, "Grace"));
  if (index === 1) history.push(commit(id(1, "b"), "Parse the words", [id(2, "b")], 11), commit(id(2, "b"), "Start the parser", [id(3)], 12));
}
const branch = (name: string, value: string, change: Partial<ProjectGitBranch> = {}): ProjectGitBranch => ({ name, commit: value, current: false, upstream: null, ahead: null, behind: null, gone: false, worktree: null, time: time(0), ...change });
const overview = (): ProjectGitOverviewResponse => ({
  status: "ok", projectId: "p", revision: "r1", tipsRevision: "t1", root: "/code/app", branch: "main", head: id(0), detached: false, busy: false, defaultBranch: "origin/main",
  branches: [branch("main", id(0), { current: true, upstream: "origin/main", ahead: 2, behind: 1 }), branch("feature/search", id(0, "c")), branch("old", id(400), { upstream: "origin/old", gone: true })],
  remoteBranches: [{ name: "origin/main", commit: id(2), time: time(20) }, { name: "origin/fix/typo", commit: id(5), time: time(50) }],
  tags: [{ name: "v1.0", commit: id(4), annotated: true, time: time(40) }], remotes: [{ name: "origin", url: "https://example.com/app.git", pushUrl: null }],
  stashes: [{ index: 0, commit: id(0, "d"), message: "On main: half a thing", time: time(3) }], operation: null, conflicts: [], lastFetchedAt: time(5), truncated: false, repositories: null,
});
const worktree = (path: string, change: Partial<Worktree> = {}): Worktree => ({ path, name: path.split("/").pop()!, branch: null, head: "1234567", main: false, project: false, locked: false, missing: false, folder: path, busy: false, ...change });

const state = {
  overview: overview(),
  status: { status: "ok", changedFiles: 2, insertions: 5, deletions: 1 } as Record<string, unknown>,
  /** More files changed than the list holds. */
  truncated: false,
  files: [{ path: "src/app.ts", originalPath: null, status: "modified", insertions: 4, deletions: 1, binary: false, revision: "1" }, { path: "notes.md", originalPath: null, status: "untracked", insertions: 1, deletions: 0, binary: false, revision: "2" }],
  worktrees: [worktree("/code/app", { branch: "main", main: true, project: true }), worktree("/trees/app/docs", { branch: "docs" })],
  /** What the view asked: the pages of the history, how many of them were stopped, the actions and what the other calls were given. */
  pages: [] as ProjectGitHistoryRequest[], stopped: 0, laidOut: 0, actions: [] as Partial<ProjectGitActionRequest>[], calls: [] as unknown[], checkouts: [] as (string | null)[],
  /** The answers of the next actions, by name; `ok` for the others. */
  answers: {} as Record<string, { status: string; message: string | null }>,
  /** Holds the history before its first commit, or the next action, until the test lets it go on. */
  holdHistory: false, holdAction: false, release: () => { },
};
// How many commits the graph was laid out for.
const add = GraphLayout.prototype.add;
GraphLayout.prototype.add = function (commits) { state.laidOut += commits.length; return add.call(this, commits); };
const held = (signal?: AbortSignal) => new Promise<void>((resolve, reject) => { state.release = resolve; signal?.addEventListener("abort", () => reject(new DOMException("Stopped", "AbortError"))); });
const matches = (request: ProjectGitHistoryRequest) => {
  const words = request.words ?? [];
  const from = request.scope === "ref" ? request.reference === "refs/heads/feature/search" ? id(0, "c") : request.reference === "refs/heads/old" ? id(400) : id(0) : null;
  const reached = new Set<string>(from ? [from] : request.scope === "head" ? [id(0)] : []);
  return history.filter(item => {
    if (reached.size) { if (!reached.has(item.id)) return false; for (const parent of request.firstParent ? item.parents.slice(0, 1) : item.parents) reached.add(parent); }
    if (request.exclude && item.id.startsWith("a")) return false;
    return words.every(word => item.subject.toLowerCase().includes(word.toLowerCase())) && (!request.author || item.author.toLowerCase().includes(request.author.toLowerCase())) && (!request.path || item.id === id(3));
  });
};
const api = {
  overview: async (request: { knownRevision: string | null; worktree: string | null }) => { state.checkouts.push(request.worktree);
    return state.overview.status === "ok" && request.knownRevision === state.overview.revision ? { ...state.overview, status: "unchanged", branches: [], remoteBranches: [], tags: [], remotes: [], stashes: [] } : state.overview; },
  status: async () => state.status,
  history: async (request: ProjectGitHistoryRequest, options: { signal: AbortSignal }) => {
    state.pages.push(request);
    options.signal.addEventListener("abort", () => { state.stopped++; });
    return (async function* (): AsyncGenerator<ProjectGitHistoryEvent> {
      if (state.holdHistory) await held(options.signal);
      const found = matches(request), page = found.slice(request.skip, request.skip + request.limit);
      for (let at = 0; at < page.length; at += 100) yield { kind: "commits", commits: page.slice(at, at + 100), status: null, more: false, snapshot: null, next: 0 };
      yield { kind: "end", commits: null, status: "ok", more: found.length > request.skip + request.limit, snapshot: "s", next: request.skip + page.length };
    })();
  },
  commit: async (request: { commit: string }) => { const found = history.find(item => item.id === request.commit) ?? commit(request.commit, "WIP on main", [id(0)], 3);
    return { status: "ok", projectId: "p", ...found, message: `${found.subject}\n\nWhy it was done.`, authorEmail: "ada@example.com", committer: found.author, committerEmail: "ada@example.com", committedAt: found.time, authoredAt: found.time }; },
  act: async (request: ProjectGitActionRequest, options: { signal?: AbortSignal }) => {
    state.actions.push(Object.fromEntries(Object.entries(request).filter(([key, value]) => value !== null && value !== false && key !== "expectedEpoch" && key !== "projectId")));
    if (state.holdAction) await held(options.signal);
    return state.answers[request.action!] ?? { status: "ok", message: null };
  },
  commitChanges: async (request: unknown) => { state.calls.push(request); return { status: "ok", message: null }; },
  rebaseCommits: async (request: unknown) => { state.calls.push(request); return { status: "ok", head: id(0), onto: id(3), merges: 0,
    commits: [0, 1, 2].map(index => ({ id: id(index), shortId: id(index).slice(0, 9), author: "Ada", time: time(index), message: `Step ${index}\n\nThe body ${index}`, published: index === 2 })) }; },
  rebaseInteractive: async (request: unknown) => { state.calls.push(request); return { status: "ok", message: null }; },
  changes: async (request: { comparison?: string; commit?: string }) => ({ status: "ok", projectId: "p", revision: `c:${request.comparison}:${request.commit ?? ""}`, root: "/code/app", prefix: "", branch: "main", detached: false,
    comparison: request.comparison ?? "head", baseReference: null, baseAhead: null, files: state.files, insertions: 5, deletions: 1, truncated: state.truncated }),
  commits: async () => ({ status: "ok", projectId: "p", revision: "c", commits: [], more: false }),
  file: async (request: { path: string }) => ({ status: "ok", projectId: "p", path: request.path, revision: "f", originalState: "text", modifiedState: "text", original: "before\n", modified: "after\n" }),
};
const trees = {
  list: async () => ({ status: "ok", projectId: "p", worktrees: state.worktrees, newFolder: null }),
  create: async (request: unknown) => { state.calls.push(request); return { status: "ok", path: "/trees/app/new", folder: "/trees/app/new", branch: "new" }; },
  remove: async (request: unknown) => { state.calls.push(request); return { status: "ok" }; },
  branches: async () => ({ status: "ok", branches: [], busy: false }),
  switch: async (request: unknown) => { state.calls.push(request); return { status: "ok" }; },
};

let host = { width: 1240, height: 720 };
const fixture = {
  state, id, history, commit, overviewOf: overview,
  show(request: ChangesFocus | null = null, size = host) {
    host = size;
    const tab: FileTab = { projectId: "p", projectPath: "/code/app", view: "changes" };
    flushSync(() => root.render(createElement(StrictMode, null, createElement("div", { style: size }, createElement(GitPanel, {
      tab, projectName: "App", epoch: "epoch", visible: true, active: true, onActivate: () => { }, onOpenFile: (path: string, folder: string | null) => { state.calls.push({ opened: path, folder }); }, request, sessions: [],
      api: api as never, trees: trees as never,
    })))));
  },
};
Object.assign(window, { gitFixture: fixture });
