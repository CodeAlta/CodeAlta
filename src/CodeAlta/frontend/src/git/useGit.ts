import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { projectGit, ProjectGitActionResponse, ProjectGitHistoryCommit, ProjectGitHistoryRequest, ProjectGitRepository } from "#neoastra";
import { GraphLayout, type GraphRow } from "./graphLayout";
import { actionRequest, gitPreferencesKey, restoreGitPreferences, stoppable, type GitAction, type GitOverview, type GitPreferences, type HistoryQuery } from "./gitModel";

export type GitApi = Pick<typeof projectGit, "overview" | "history" | "commit" | "act" | "commitChanges" | "rebaseCommits" | "rebaseInteractive" | "status" | "changes" | "file" | "commits">;

/** Sent on the window, with the preferences, when a Git view changed them. */
const preferencesEvent = "codealta:git-preferences";

/** The preferences of the Git views and what changes them: one set for the window, kept for the next start. */
export function useGitPreferences(): readonly [GitPreferences, (change: Partial<GitPreferences>) => void] {
  const [preferences, setPreferences] = useState(() => restoreGitPreferences(() => localStorage.getItem(gitPreferencesKey)));
  const latest = useRef(preferences);
  useEffect(() => {
    const changed = (event: Event) => {
      const next = (event as CustomEvent<GitPreferences>).detail;
      if (!next || next === latest.current) return;
      latest.current = next; setPreferences(next);
    };
    window.addEventListener(preferencesEvent, changed);
    return () => window.removeEventListener(preferencesEvent, changed);
  }, []);
  const [update] = useState(() => (change: Partial<GitPreferences>) => {
    const next = { ...latest.current, ...change };
    latest.current = next; setPreferences(next);
    try { localStorage.setItem(gitPreferencesKey, JSON.stringify(next)); } catch { /* They last as long as the window. */ }
    window.dispatchEvent(new CustomEvent(preferencesEvent, { detail: next }));
  });
  return [preferences, update];
}

const refreshMilliseconds = 5000;

export type UncommittedChanges = Readonly<{ files: number; insertions: number; deletions: number }>;
/** An action that runs, and what stops it when it can be stopped. */
export type RunningAction = Readonly<{ action: string; label: string; stop: (() => void) | null }>;
/** How an action ended; `status` is `stopped_here` when the user stopped it. */
export type GitOutcome = Pick<ProjectGitActionResponse, "status" | "message">;

/**
 * The repository of a checkout: its branches, remotes, tags, stashes and state, read when the view is shown, when the
 * window gets the focus back, after each action and every few seconds. An answer that did not change draws nothing.
 */
export function useGitRepository({ api, epoch, projectId, checkout, visible, autoRefresh }: {
  api: GitApi; epoch: string | null | undefined; projectId: string; checkout: string | null; visible: boolean; autoRefresh: boolean;
}) {
  const key = JSON.stringify([epoch, projectId, checkout]);
  const [read, setRead] = useState<Readonly<{ key: string; overview: GitOverview | null; failure: string | null; repositories: readonly ProjectGitRepository[] | null }> | null>(null);
  const [uncommitted, setUncommitted] = useState<Readonly<{ key: string; value: UncommittedChanges | null }> | null>(null);
  const [busy, setBusy] = useState(false);
  const [running, setRunning] = useState<RunningAction | null>(null);
  // Counts the actions that ended: what else shows the repository reads it again.
  const [done, setDone] = useState(0);
  const latest = useRef(read); latest.current = read;
  const refresh = useRef<(manual?: boolean) => Promise<void>>(async () => { });

  useEffect(() => {
    if (!epoch) { if (epoch === null) setRead({ key, overview: null, failure: "unavailable", repositories: null }); return; }
    const abort = new AbortController();
    let reading: Promise<void> | null = null, again = false;
    const once = async (manual: boolean) => {
      if (manual) setBusy(true);
      const options = { signal: abort.signal, timeoutMilliseconds: 60_000 };
      const known = latest.current?.key === key ? latest.current.overview?.revision ?? null : null;
      const [overview, status] = await Promise.all([
        api.overview({ expectedEpoch: epoch, projectId, worktree: checkout, knownRevision: known }, options).catch(() => null),
        api.status({ expectedEpoch: epoch, projectId, worktree: checkout }, options).catch(() => null),
      ]);
      if (abort.signal.aborted) return;
      setBusy(false);
      if (overview?.status === "ok") setRead({ key, overview, failure: null, repositories: overview.repositories });
      else if (overview?.status !== "unchanged") {
        // A read that failed once leaves what is shown; there is nothing to keep of a repository that is gone.
        const failure = overview?.status ?? "read_failed";
        setRead(current => current?.key === key && current.overview && (failure === "read_failed" || failure === "git_failed") ? current
          : { key, overview: null, failure, repositories: overview?.repositories ?? null });
      }
      if (status) {
        const value = status.status === "ok" && status.changedFiles ? { files: status.changedFiles, insertions: status.insertions ?? 0, deletions: status.deletions ?? 0 } : null;
        setUncommitted(current => current?.key === key && JSON.stringify(current.value) === JSON.stringify(value) ? current : { key, value });
      }
    };
    refresh.current = (manual = false) => {
      // What is asked during a read is read right after it: it may have started before what the caller did.
      if (reading) { again = true; return reading; }
      return reading = (async () => {
        do { again = false; await once(manual); } while (again && !abort.signal.aborted);
      })().finally(() => { reading = null; });
    };
    return () => { abort.abort(); refresh.current = async () => { }; };
  }, [api, epoch, projectId, checkout, key]);

  useEffect(() => {
    if (!visible || !epoch) return;
    void refresh.current();
    const focused = () => void refresh.current();
    window.addEventListener("focus", focused);
    const timer = autoRefresh ? window.setInterval(() => { if (document.visibilityState !== "hidden") void refresh.current(); }, refreshMilliseconds) : undefined;
    return () => { window.removeEventListener("focus", focused); window.clearInterval(timer); };
  }, [visible, epoch, autoRefresh, key]);

  const active = useRef(false);
  /** Runs something that changes the repository: one at a time, and what is shown is read again when it ended. */
  const run = useCallback(async (action: string, label: string, work: (signal: AbortSignal) => Promise<GitOutcome | null | undefined>, canStop = false): Promise<GitOutcome> => {
    if (active.current) return { status: "action_running", message: null };
    active.current = true;
    const abort = new AbortController();
    setRunning({ action, label, stop: canStop ? () => abort.abort() : null });
    try {
      return await work(abort.signal) ?? { status: "failed", message: null };
    } catch {
      return { status: abort.signal.aborted ? "stopped_here" : "failed", message: null };
    } finally {
      await refresh.current(true);
      active.current = false;
      setRunning(null); setDone(value => value + 1);
    }
  }, []);
  const act = useCallback((action: GitAction, label: string) => run(action.action, label,
    signal => api.act(actionRequest(epoch ?? "", projectId, checkout, action), { signal, timeoutMilliseconds: 600_000 }), stoppable(action)), [run, api, epoch, projectId, checkout]);

  const shown = read?.key === key ? read : null;
  return { overview: shown?.overview ?? null, failure: shown?.failure ?? null, repositories: shown?.repositories ?? null, uncommitted: uncommitted?.key === key ? uncommitted.value : null,
    busy, running, done, run, act, refresh: useCallback((manual?: boolean) => refresh.current(manual), []) };
}
export type GitRepositoryState = ReturnType<typeof useGitRepository>;

const firstPage = 200, nextPage = 500, largestPage = 1000;

export type HistoryState = Readonly<{ commits: readonly ProjectGitHistoryCommit[]; status: "loading" | "ok" | (string & {}); more: boolean }>;
const nothingYet: HistoryState = Object.freeze({ commits: Object.freeze([]), status: "loading", more: false });

/**
 * The history that a query walks, a page at a time: the first commits as git finds them, the next pages when `loadMore`
 * asks for them. Another query stops the walk of the one before. When the branches moved, the commits that are shown stay
 * until as many of the new history were read.
 */
export function useHistory({ api, epoch, projectId, checkout, query, tips, visible }: {
  api: Pick<GitApi, "history">; epoch: string | null | undefined; projectId: string; checkout: string | null; query: HistoryQuery;
  /** What identifies the commits the branches are at; null while it is not known. */
  tips: string | null; visible: boolean;
}) {
  const key = JSON.stringify([epoch, projectId, checkout, query]);
  const [state, setState] = useState<Readonly<{ key: string; value: HistoryState }>>({ key, value: nothingYet });
  const latest = useRef(state); latest.current = state;
  const walk = useRef<Readonly<{ key: string; tips: string; next: ((limit: number) => Promise<void>) }> | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!epoch || tips === null || !visible) return;
    if (walk.current?.key === key && walk.current.tips === `${tips}:${attempt}`) return;
    const abort = new AbortController();
    const shown = latest.current.key === key ? latest.current.value : null;
    // As many as were shown, in as many pages as that takes: the view does not lose its place because a commit was made.
    const quiet = !!shown?.commits.length, wanted = Math.max(firstPage, shown?.commits.length ?? 0);
    let commits: ProjectGitHistoryCommit[] = [], snapshot: string | null = null, walked = 0;
    const known = new Set<string>();
    const show = (value: HistoryState) => { const next = { key, value }; latest.current = next; setState(next); };
    // Reads a page, and shows it unless it is `quiet`; says whether there are more.
    const page = async (limit: number, quiet: boolean): Promise<boolean> => {
      const { scope, search } = query;
      const request: ProjectGitHistoryRequest = { expectedEpoch: epoch, projectId, worktree: checkout, scope: scope.kind, reference: scope.kind === "ref" ? scope.reference : null,
        exclude: scope.kind === "ref" ? query.exclude : null, firstParent: query.firstParent, words: search.words, author: search.author, path: search.path, snapshot, skip: walked, limit };
      if (!quiet) show({ commits, status: "loading", more: false });
      let status = "read_failed", more = false, ended = false;
      // The commits of a group are shown together, at most once per frame: a fast walk draws its page in a few steps.
      let frame = 0;
      const draw = () => { frame ||= requestAnimationFrame(() => { frame = 0; if (!ended && !abort.signal.aborted && !quiet) show({ commits, status: "loading", more: false }); }); };
      try {
        for await (const event of await api.history(request, { signal: abort.signal })) {
          if (abort.signal.aborted) return false;
          if (event.kind === "end") { status = event.status ?? "read_failed"; more = status === "ok" && event.more; snapshot = event.snapshot ?? snapshot; walked = event.next || walked; continue; }
          // The commit that an id names comes first, and once more where the walk meets it.
          const added = (event.commits ?? []).filter(commit => !known.has(commit.id));
          for (const commit of added) known.add(commit.id);
          commits = commits.concat(added);
          draw();
        }
      } catch { /* What was read is shown, with what asks for the rest again. */ }
      ended = true;
      cancelAnimationFrame(frame);
      if (abort.signal.aborted) return false;
      // A page that failed can be asked again, and leaves what was read before it.
      if (!quiet || !more || commits.length >= wanted) show({ commits: quiet && status !== "ok" ? shown!.commits : commits, status, more });
      return more;
    };
    const start = async () => { while (await page(Math.min(largestPage, Math.max(1, wanted - commits.length)), quiet) && quiet && commits.length < wanted) { /* The next page. */ } };
    let reading = true;
    if (!shown) show(nothingYet);
    void start().finally(() => { reading = false; });
    walk.current = { key, tips: `${tips}:${attempt}`, next: async limit => {
      if (reading || abort.signal.aborted || latest.current.key !== key || !latest.current.value.more) return;
      reading = true;
      try { await page(limit, false); } finally { reading = false; }
    } };
    return () => { abort.abort(); walk.current = null; };
  }, [api, epoch, projectId, checkout, key, tips, visible, attempt]);

  const loadMore = useCallback((limit = nextPage) => walk.current?.next(Math.min(largestPage, limit)) ?? Promise.resolve(), []);
  const retry = useCallback(() => { setAttempt(value => value + 1); }, []);
  const value = state.key === key ? state.value : nothingYet;
  return { ...value, loadMore, retry, latest: useCallback(() => latest.current.value, []) };
}

/** The rows of the graph of a history that grows: what was laid out stays when more commits come. */
export function useGraph(commits: readonly ProjectGitHistoryCommit[], head: string | null, uncommitted: boolean, firstParent: boolean): readonly GraphRow[] {
  const kept = useRef<{ layout: GraphLayout; commits: readonly ProjectGitHistoryCommit[]; key: string } | null>(null);
  return useMemo(() => {
    const key = `${head}:${uncommitted}:${firstParent}`;
    let current = kept.current;
    // The commits of the pages before are the same objects: only the new ones are added.
    const grown = current && current.key === key && current.commits.length <= commits.length && current.commits[0] === commits[0]
      && current.commits[current.commits.length - 1] === commits[current.commits.length - 1];
    if (!current || !grown) current = { layout: new GraphLayout(head, uncommitted, firstParent), commits: [], key };
    const rows = current.layout.add(commits.slice(current.commits.length));
    kept.current = { ...current, commits };
    return [...rows];
  }, [commits, head, uncommitted, firstParent]);
}
