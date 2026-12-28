import type { ProjectGitActionRequest, ProjectGitOperation, ProjectGitOverviewResponse } from "#neoastra";
import type { MessageKey } from "../localization";

export type GitOverview = ProjectGitOverviewResponse;
export type GitMode = "changes" | "history";

/** Which part of the history is shown: of every branch, of the current one, or of one that was picked. */
export type HistoryScope = Readonly<{ kind: "all" | "head" }> | Readonly<{ kind: "ref"; reference: string; label: string }>;

/** What a search asks for: the words of the message, the author and the path. */
export type HistorySearch = Readonly<{ words: readonly string[]; author: string | null; path: string | null }>;

/** What identifies a walk of the history: another one starts over. */
export type HistoryQuery = Readonly<{ scope: HistoryScope; firstParent: boolean;
  /** The branch whose history is left out: what the picked branch has of its own. */
  exclude: string | null; search: HistorySearch }>;

export const noSearch: HistorySearch = Object.freeze({ words: Object.freeze([]), author: null, path: null });
export const searching = (search: HistorySearch) => search.words.length > 0 || search.author !== null || search.path !== null;

/** Commits visited in the history, for stepping back and forward as in a browser. */
export type CommitTrail = Readonly<{ items: readonly string[]; index: number }>;
export const emptyTrail: CommitTrail = Object.freeze({ items: Object.freeze([]), index: -1 });
const trailLimit = 100;

/** Adds `id` after the current place in `trail`, dropping any forward commits ahead of it. */
export function pushTrail(trail: CommitTrail, id: string): CommitTrail {
  if (trail.index >= 0 && trail.items[trail.index] === id) return trail;
  const next = [...trail.items.slice(0, trail.index + 1), id];
  const trimmed = next.length > trailLimit ? next.slice(next.length - trailLimit) : next;
  return { items: trimmed, index: trimmed.length - 1 };
}

/** Moves one commit back (`-1`) or forward (`1`) along `trail`. */
export function stepTrail(trail: CommitTrail, delta: -1 | 1): Readonly<{ trail: CommitTrail; id: string | null }> {
  const next = trail.index + delta;
  if (next < 0 || next >= trail.items.length) return { trail, id: null };
  return { trail: { items: trail.items, index: next }, id: trail.items[next] };
}

const searchTextLimit = 200, searchWordLimit = 12;

/**
 * Reads what is typed in the search: words, all of which the message holds; `author:` and `path:` with their value.
 * Quotes keep spaces together, in a word and in a value.
 */
export function parseSearch(text: string): HistorySearch {
  const words: string[] = [];
  let author: string | null = null, path: string | null = null;
  for (const match of text.matchAll(/(?:(author|path):)?(?:"([^"]*)"?|(\S+))|(author|path):(?=\s|$)/giu)) {
    const value = (match[2] ?? match[3] ?? "").trim().slice(0, searchTextLimit);
    if (!value) continue;
    const field = match[1]?.toLowerCase();
    if (field === "author") author = value;
    else if (field === "path") path = value;
    // A field that has no value yet is not a word: it is being typed.
    else if (match[2] === undefined && /^(?:author|path):$/iu.test(value)) continue;
    else if (words.length < searchWordLimit) words.push(value);
  }
  return { words, author, path };
}

/** The search with a field set, for the text of the search box: `author:"Ada Example"`. */
export function searchField(field: "author" | "path", value: string): string {
  const text = value.replace(/"/gu, "").trim();
  return `${field}:${/\s/u.test(text) ? `"${text}"` : text}`;
}

/** What is drawn on the row of a commit for the branches and tags that name it. */
export type RefBadge = Readonly<{ kind: "head" | "branch" | "remote" | "tag"; name: string; current?: boolean;
  /** The remotes whose branch of the same name is at the same commit: one badge says both. */
  remotes?: readonly string[];
  /** The other checkout that is on the branch. */
  worktree?: string }>;

/** The full names git has for a branch, a branch of a remote and a tag: a short one can be the name of two of them. */
export const headRef = (name: string) => `refs/heads/${name}`;
export const remoteRef = (name: string) => `refs/remotes/${name}`;
export const tagRef = (name: string) => `refs/tags/${name}`;

const remoteName = (name: string, remotes: readonly string[]) => remotes.find(remote => name.startsWith(`${remote}/`)) ?? name.slice(0, Math.max(0, name.indexOf("/")));

/** The remote and the branch of `origin/feature/a`, with the remotes the repository has: their names can hold slashes too. */
export function splitRemoteBranch(name: string, remotes: readonly string[]): Readonly<{ remote: string; branch: string }> {
  const remote = remoteName(name, [...remotes].sort((a, b) => b.length - a.length));
  return { remote, branch: name.slice(remote.length + 1) };
}

/** The badges of every commit that has one: the current branch first, then the branches, those of remotes and the tags. */
export function badgesByCommit(overview: GitOverview): ReadonlyMap<string, readonly RefBadge[]> {
  const badges = new Map<string, RefBadge[]>();
  const add = (commit: string, badge: RefBadge) => { const list = badges.get(commit); if (list) list.push(badge); else badges.set(commit, [badge]); };
  const remotes = overview.remotes.map(remote => remote.name);
  const joined = new Set<string>();
  const onRemotes = new Map<string, { name: string; remote: string }[]>();
  for (const branch of overview.remoteBranches) {
    const { remote, branch: name } = splitRemoteBranch(branch.name, remotes);
    const key = `${branch.commit}\n${name}`;
    const list = onRemotes.get(key);
    if (list) list.push({ name: branch.name, remote }); else onRemotes.set(key, [{ name: branch.name, remote }]);
  }
  if (overview.detached && overview.head) add(overview.head, { kind: "head", name: "HEAD", current: true });
  for (const branch of [...overview.branches].sort((a, b) => Number(b.current) - Number(a.current))) {
    const same = onRemotes.get(`${branch.commit}\n${branch.name}`) ?? [];
    for (const item of same) joined.add(item.name);
    add(branch.commit, { kind: "branch", name: branch.name, ...branch.current ? { current: true } : {}, ...same.length ? { remotes: same.map(item => item.remote) } : {},
      ...branch.worktree && !branch.current ? { worktree: branch.worktree } : {} });
  }
  for (const branch of overview.remoteBranches) if (!joined.has(branch.name)) add(branch.commit, { kind: "remote", name: branch.name });
  for (const tag of overview.tags) add(tag.commit, { kind: "tag", name: tag.name });
  return badges;
}

/** A row of a list of names shown as a tree by their slashes. */
export type NameRow<T> = Readonly<{ kind: "folder"; key: string; name: string; depth: number; count: number; closed: boolean }>
  | Readonly<{ kind: "item"; key: string; name: string; depth: number; item: T }>;

/**
 * The rows of names as a tree: `feature/a` and `feature/b` under `feature`. A folder of one item is no folder: its item
 * keeps the whole name. Folders come before the names beside them, each in the order of the names.
 */
export function nameTree<T extends { readonly name: string }>(items: readonly T[], closed: ReadonlySet<string>, prefix: string): readonly NameRow<T>[] {
  const rows: NameRow<T>[] = [];
  const compare = new Intl.Collator("en", { numeric: true, sensitivity: "base" }).compare;
  const visit = (list: readonly { item: T; rest: string }[], path: string, depth: number) => {
    const folders = new Map<string, { item: T; rest: string }[]>();
    const names: { item: T; rest: string }[] = [];
    for (const entry of list) {
      const slash = entry.rest.indexOf("/");
      const folder = slash > 0 ? entry.rest.slice(0, slash) : null;
      if (folder === null) { names.push(entry); continue; }
      const inside = { item: entry.item, rest: entry.rest.slice(slash + 1) };
      const known = folders.get(folder);
      if (known) known.push(inside); else folders.set(folder, [inside]);
    }
    for (const [folder, inside] of folders) if (inside.length === 1) { names.push({ item: inside[0].item, rest: `${folder}/${inside[0].rest}` }); folders.delete(folder); }
    for (const entry of names.sort((a, b) => compare(a.rest, b.rest))) rows.push({ kind: "item", key: `${path}${entry.rest}`, name: entry.rest, depth, item: entry.item });
    for (const [folder, inside] of [...folders].sort(([a], [b]) => compare(a, b))) {
      const key = `${path}${folder}/`, shut = closed.has(key);
      rows.push({ kind: "folder", key, name: folder, depth, count: inside.length, closed: shut });
      if (!shut) visit(inside, key, depth + 1);
    }
  };
  visit(items.map(item => ({ item, rest: item.name })), prefix, 0);
  return rows;
}

/** The items whose name holds every word of a filter. */
export function filterNames<T extends { readonly name: string }>(items: readonly T[], filter: string): readonly T[] {
  const words = filter.trim().toLowerCase().split(/\s+/u).filter(Boolean);
  return words.length ? items.filter(item => words.every(word => item.name.toLowerCase().includes(word))) : items;
}

/** An action as the page asks for it: only what it needs, the rest is unset. */
export type GitAction = Readonly<{ action: string } & Partial<Omit<ProjectGitActionRequest, "action" | "expectedEpoch" | "projectId" | "worktree">>>;

const unset = { name: null, newName: null, target: null, expected: null, remote: null, url: null, message: null, mode: null, force: false, prune: false, setUpstream: false, checkout: false,
  autostash: false, untracked: false, mainline: false } as const;

/** The whole request of an action. */
export const actionRequest = (epoch: string, projectId: string, worktree: string | null, action: GitAction): ProjectGitActionRequest =>
  ({ ...unset, ...action, expectedEpoch: epoch, projectId, worktree });

/** The actions that talk to a remote: they can take long, and be stopped. */
export const stoppable = (action: GitAction) => ["fetch", "push", "remoteBranchDelete", "tagPush", "remoteTagDelete", "remotePrune"].includes(action.action);

const statusTexts: Readonly<Record<string, MessageKey>> = {
  in_use: "A session is working there. Wait for it to finish, or stop it.",
  action_running: "Another git action is still running in this repository.",
  conflicts: "Git stopped on conflicts. Resolve them below, then continue.",
  stopped: "Git stopped before the end. Continue, skip the commit or abort.",
  autostash_conflicts: "It is done, but the changes set aside conflict with it: they are kept in the stashes.",
  operation: "An operation is already in progress: continue or abort it first.",
  no_operation: "There is no operation in progress any more.",
  changed: "The repository changed meanwhile. Look again, then retry.",
  markers: "The file still has conflict marks.",
  unchecked: "Git could not say whether files have conflicts, so nothing was done.",
  message_too_long: "The message is too long: git takes 16,384 characters here.",
  diverged: "The branch and its upstream both have commits of their own: pull with a merge or a rebase.",
  rejected: "The remote has commits this branch does not have: pull first, then push again.",
  no_upstream: "The branch follows no branch of a remote yet: publish it first.",
  not_merged: "The branch has commits that are merged nowhere.",
  dirty: "Changes that are not committed are in the way: commit them or stash them first.",
  nothing: "There is nothing to commit.",
  no_identity: "Git does not know who commits: set user.name and user.email first.",
  exists: "The name is already taken.",
  authentication: "The remote refused the sign-in. Git asks nothing here: sign in with your credential helper or your SSH agent.",
  unreachable: "The remote could not be reached.",
  timeout: "Git took too long and was stopped.",
  git_unavailable: "Git is not installed, or is not on the path.",
  git_too_old: "This needs git 2.32 or newer.",
  invalid: "Git cannot take that name or value.",
  not_ancestor: "The current branch does not have this commit.",
  too_many: "There are too many commits to change at once.",
  not_found: "The branch or the commit is no longer there.",
  no_commit: "The repository has no commit yet.",
  not_repository: "This folder is not in a git repository.",
  worktree_missing: "The worktree is no longer there.",
  unknown_project: "The project is no longer available.",
  project_unavailable: "The project is no longer available.",
  unavailable: "Git cannot be used in this window.",
};
/** What a status means, in the words of the page. */
export const gitStatusText = (status: string): MessageKey => Object.hasOwn(statusTexts, status) ? statusTexts[status] : "Git could not do it.";

/** What a stopped operation is, in the words of the page. */
export function operationTitle(operation: ProjectGitOperation): MessageKey {
  switch (operation.kind) {
    case "rebase": return operation.branch ? "Rebasing {branch}" : "Rebase in progress";
    case "merge": return "Merge in progress";
    case "cherryPick": return "Cherry-pick in progress";
    case "revert": return "Revert in progress";
    case "am": return "Patches being applied";
    default: return "Bisect in progress";
  }
}
/** Whether an operation can go on, and leave the commit it is at. */
export const operationSteps = (operation: ProjectGitOperation) => ({ proceed: operation.kind !== "bisect", skip: operation.kind !== "bisect" && operation.kind !== "merge" });

/** How the Git view is laid out; kept for the next tab and the next start. */
export type GitPreferences = Readonly<{ mode: GitMode; scope: "all" | "head"; refsVisible: boolean; refsWidth: number; inspectorHeight: number;
  /** The sections and folders of the sidebar that are closed. */
  closed: readonly string[] }>;
export const gitPreferencesKey = "codealta.desktop.git.v1";
export const defaultGitPreferences: GitPreferences = Object.freeze({ mode: "changes", scope: "all", refsVisible: true, refsWidth: 240, inspectorHeight: 340, closed: Object.freeze(["tags", "branches:alta/"]) });
export const refsWidth = (value: number) => Math.min(520, Math.max(170, Math.round(value)));
export const inspectorHeight = (value: number) => Math.min(1200, Math.max(120, Math.round(value)));

export function restoreGitPreferences(read: () => string | null): GitPreferences {
  const base = defaultGitPreferences;
  try {
    const raw = read();
    if (!raw || raw.length > 65536) return base;
    const value = JSON.parse(raw) as Record<string, unknown> | null;
    if (!value || typeof value !== "object") return base;
    return { mode: value.mode === "history" ? "history" : "changes", scope: value.scope === "head" ? "head" : "all", refsVisible: value.refsVisible !== false,
      refsWidth: Number.isFinite(value.refsWidth) ? refsWidth(value.refsWidth as number) : base.refsWidth,
      inspectorHeight: Number.isFinite(value.inspectorHeight) ? inspectorHeight(value.inspectorHeight as number) : base.inspectorHeight,
      closed: Array.isArray(value.closed) ? value.closed.filter((item): item is string => typeof item === "string" && item.length <= 300).slice(0, 300) : base.closed };
  } catch { return base; }
}
