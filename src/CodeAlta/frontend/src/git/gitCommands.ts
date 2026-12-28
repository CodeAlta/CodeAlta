import type { ProjectGitBranch, ProjectGitHistoryCommit, ProjectGitRemote, ProjectGitRemoteBranch, ProjectGitStash, ProjectGitTag } from "#neoastra";
import type { MessageKey } from "../localization";
import type { SessionMenuEntry } from "../SessionTabMenu";
import type { Worktree } from "../worktrees/worktrees";
import { headRef, remoteRef, splitRemoteBranch, tagRef, type GitAction, type GitOverview } from "./gitModel";

/** What the Git view asks before it does something: a form or a question. A `target` is a full name or a commit, its `label` what is shown. */
export type GitDialog =
  | Readonly<{ kind: "branch"; target: string | null; label: string }>
  | Readonly<{ kind: "rename"; branch: string }>
  | Readonly<{ kind: "upstream"; branch: string; upstream: string | null }>
  | Readonly<{ kind: "publish"; branch: string }>
  | Readonly<{ kind: "tag"; target: string | null; label: string }>
  | Readonly<{ kind: "remote"; name: string | null; url: string }>
  | Readonly<{ kind: "stash" }>
  | Readonly<{ kind: "worktree"; branch: string | null; base: string | null; label: string | null }>
  | Readonly<{ kind: "removeWorktree"; worktree: Worktree }>
  | Readonly<{ kind: "commit"; amend: boolean }>
  | Readonly<{ kind: "merge"; target: string; label: string }>
  | Readonly<{ kind: "rebase"; target: string; label: string }>
  | Readonly<{ kind: "interactive"; from: string | null; onto: string | null; label: string }>
  | Readonly<{ kind: "reset"; commit: string; label: string }>
  | Readonly<{ kind: "confirm"; title: string; subject: string; detail: string; confirm: string; danger: boolean; action: GitAction; running: string; done: string;
    /** What git refused with this status is asked again, in these words, and then forced. */
    force?: Readonly<{ status: string; detail: string; confirm: string }> }>;

type Translate = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;

/** What the menus of the Git view act on, and with. */
export type GitContext = Readonly<{
  t: Translate; overview: GitOverview;
  open: (dialog: GitDialog) => void;
  /** Runs an action: `running` is said while it runs, `done` once it ended well. */
  perform: (action: GitAction, running: string, done: string) => void;
  /** Moves the checkout to a branch, a new one that follows it for one of a remote. */
  checkOut: (branch: string) => void;
  copy: (text: string, said: string) => void;
  /** Shows only the history of a branch or a tag, by its full name, or of a commit. */
  showOnly: (reference: string, label: string) => void;
  /** Shows a checkout of the repository: its folder, null for the folder of the project. */
  showWorktree: (worktree: Worktree) => void;
  worktrees: readonly Worktree[];
  /** Whether worktrees can be made: only of the repository of the project, not of one inside its folder. */
  canAddWorktree: boolean;
  /** Opens the folder of a worktree in the external editor or in the file manager. */
  external: Readonly<{ editor: string | null; explorer: string | null; open: (target: "editor" | "explorer", path: string) => void }> | null;
}>;

const icon = {
  open: "check", copy: "copy", only: "filter", add: "branchPlus", tag: "tag", worktree: "worktree", edit: "edit", trash: "trash", merge: "merge", rebase: "rebase", interactive: "plan",
  link: "globe", push: "push", pick: "cherryPick", revert: "rewind", reset: "reset", stash: "archive", download: "fetch",
} as const;

const divider = (key: string, label?: string): SessionMenuEntry => ({ key, divider: true, ...label ? { label } : {} });

/** The name of what is checked out, for the menus: the branch, or `HEAD` when there is none. */
export const currentName = (overview: GitOverview) => overview.detached ? "HEAD" : overview.branch ?? "HEAD";

/** Why the checkout cannot be changed now, as the title of a menu says it; null when it can. */
export function heldBy(overview: GitOverview, t: Translate): string | null {
  return overview.operation ? t("An operation is in progress") : overview.conflicts.length ? t("Resolve every conflict first") : overview.busy ? t("A session is working here") : null;
}

/** The menu of what the branches have in common: `target` is a branch, a branch of a remote or a commit. */
function onto({ t, overview, open }: GitContext, target: string, label: string): SessionMenuEntry[] {
  const current = currentName(overview), held = heldBy(overview, t) !== null;
  return [
    { key: "merge", label: t("Merge into {branch}…", { branch: current }), icon: icon.merge, disabled: held, onSelect: () => open({ kind: "merge", target, label }) },
    { key: "rebase", label: t("Rebase {branch} onto this…", { branch: current }), icon: icon.rebase, disabled: held, onSelect: () => open({ kind: "rebase", target, label }) },
    { key: "interactive", label: t("Interactive rebase of {branch} onto this…", { branch: current }), icon: icon.interactive, disabled: held,
      onSelect: () => open({ kind: "interactive", from: null, onto: target, label }) },
  ];
}

function held(context: GitContext): SessionMenuEntry[] {
  const why = heldBy(context.overview, context.t);
  return why ? [divider("held", why)] : [];
}

/** The menu of a local branch. */
export function branchMenu(context: GitContext, branch: ProjectGitBranch): SessionMenuEntry[] {
  const { t, overview, open, perform, copy } = context;
  const elsewhere = branch.worktree && !branch.current ? context.worktrees.find(worktree => worktree.path === branch.worktree) ?? null : null;
  const stays = heldBy(overview, t) !== null, remotes = overview.remotes;
  return [
    ...held(context),
    ...elsewhere ? [{ key: "elsewhere", label: t("Show its worktree {name}", { name: elsewhere.name }), icon: icon.worktree, onSelect: () => context.showWorktree(elsewhere) }]
      : [{ key: "checkout", label: t("Check out"), icon: icon.open, disabled: branch.current || stays || !!branch.worktree && !branch.current, onSelect: () => context.checkOut(branch.name) }],
    { key: "only", label: t("Show only this branch"), icon: icon.only, onSelect: () => context.showOnly(headRef(branch.name), branch.name) },
    { key: "copy", label: t("Copy the name"), icon: icon.copy, onSelect: () => copy(branch.name, t("Copied {text}", { text: branch.name })) },
    ...branch.current ? [] : [divider("d1"), ...onto(context, headRef(branch.name), branch.name)],
    divider("d2"),
    { key: "branch", label: t("Create a branch here…"), icon: icon.add, onSelect: () => open({ kind: "branch", target: headRef(branch.name), label: branch.name }) },
    ...branch.worktree || !context.canAddWorktree ? [] : [{ key: "worktree", label: t("Check out in a new worktree…"), icon: icon.worktree, onSelect: () => open({ kind: "worktree", branch: branch.name, base: null, label: branch.name }) }],
    ...remotes.length ? [
      ...branch.upstream && !branch.gone
        ? [{ key: "push", label: t("Push to {upstream}", { upstream: branch.upstream }), icon: icon.push, disabled: !pushAction(overview, branch, false), onSelect: () => pushBranch(context, branch, false) },
          { key: "force", label: t("Force push with lease…"), icon: icon.push, danger: true, disabled: !pushAction(overview, branch, true), onSelect: () => confirmForcePush(context, branch) }]
        : [{ key: "publish", label: t("Publish…"), icon: icon.push, onSelect: () => open({ kind: "publish", branch: branch.name }) }],
      { key: "upstream", label: t("Set the upstream…"), icon: icon.link, onSelect: () => open({ kind: "upstream", branch: branch.name, upstream: branch.upstream }) },
    ] : [],
    divider("d3"),
    { key: "rename", label: t("Rename…"), icon: icon.edit, onSelect: () => open({ kind: "rename", branch: branch.name }) },
    { key: "delete", label: t("Delete…"), icon: icon.trash, danger: true, disabled: branch.current || !!branch.worktree, onSelect: () => open({ kind: "confirm", title: t("Delete this branch?"), subject: branch.name,
      detail: t("Its commits stay on the other branches that have them. A branch with commits of its own is asked about again."), confirm: t("Delete"), danger: true,
      action: { action: "branchDelete", name: branch.name }, running: t("Deleting {name}…", { name: branch.name }), done: t("Deleted {name}", { name: branch.name }),
      force: { status: "not_merged", detail: t("This branch has commits that are merged nowhere. Deleting it loses them."), confirm: t("Delete with its commits") } }) },
  ];
}

/** Pushes a branch to the one it follows. */
export function pushBranch({ t, overview, perform }: Pick<GitContext, "t" | "overview" | "perform">, branch: ProjectGitBranch, force: boolean) {
  const action = pushAction(overview, branch, force);
  if (action) perform(action, t("Pushing {name}…", { name: branch.name }), t("Pushed {name}", { name: branch.name }));
}

/**
 * How a branch is pushed to the one it follows, whatever that one is called: the host refuses when it follows another one
 * by then. With `force`, only the commit that is shown for it can be replaced. Null when there is none to push to.
 */
export function pushAction(overview: GitOverview, branch: ProjectGitBranch, force: boolean): GitAction | null {
  const there = branch.gone ? undefined : overview.remoteBranches.find(item => item.name === branch.upstream);
  // An upstream that is not listed can still be pushed to; what it is at is not known, so it is not replaced.
  if (!branch.upstream || branch.gone || force && !there) return null;
  return { action: "push", name: branch.name, target: remoteRef(branch.upstream), force, expected: force ? there!.commit : null };
}

export function confirmForcePush({ t, overview, open }: Pick<GitContext, "t" | "overview" | "open">, branch: ProjectGitBranch) {
  const action = pushAction(overview, branch, true);
  if (action) open({ kind: "confirm", title: t("Force push this branch?"), subject: `${branch.name} → ${branch.upstream}`,
    detail: t("The remote branch is replaced by yours. Git refuses when somebody pushed commits you have not fetched."), confirm: t("Force push"), danger: true, action,
    running: t("Pushing {name}…", { name: branch.name }), done: t("Pushed {name}", { name: branch.name }) });
}

/** The menu of a branch of a remote. */
export function remoteBranchMenu(context: GitContext, branch: ProjectGitRemoteBranch): SessionMenuEntry[] {
  const { t, overview, open, copy } = context;
  const { remote, branch: name } = splitRemoteBranch(branch.name, overview.remotes.map(item => item.name));
  const local = overview.branches.some(item => item.name === name);
  return [
    ...held(context),
    { key: "checkout", label: local ? t("Check out {branch}", { branch: name }) : t("Check out as {branch}", { branch: name }), icon: icon.open,
      disabled: heldBy(overview, t) !== null || overview.branches.some(item => item.name === name && (item.current || item.worktree)), onSelect: () => context.checkOut(local ? name : branch.name) },
    { key: "only", label: t("Show only this branch"), icon: icon.only, onSelect: () => context.showOnly(remoteRef(branch.name), branch.name) },
    { key: "copy", label: t("Copy the name"), icon: icon.copy, onSelect: () => copy(branch.name, t("Copied {text}", { text: branch.name })) },
    divider("d1"), ...onto(context, remoteRef(branch.name), branch.name), divider("d2"),
    { key: "branch", label: t("Create a branch here…"), icon: icon.add, onSelect: () => open({ kind: "branch", target: remoteRef(branch.name), label: branch.name }) },
    divider("d3"),
    { key: "delete", label: t("Delete on {remote}…", { remote }), icon: icon.trash, danger: true, onSelect: () => open({ kind: "confirm", title: t("Delete this branch on the remote?"), subject: branch.name,
      detail: t("The branch is deleted on {remote}, for everybody. Your local branches stay.", { remote }), confirm: t("Delete on {remote}", { remote }), danger: true,
      action: { action: "remoteBranchDelete", name, remote }, running: t("Deleting {name}…", { name: branch.name }), done: t("Deleted {name}", { name: branch.name }) }) },
  ];
}

/** The menu of a tag. */
export function tagMenu(context: GitContext, tag: ProjectGitTag): SessionMenuEntry[] {
  const { t, overview, open, perform, copy } = context;
  return [
    { key: "only", label: t("Show only its history"), icon: icon.only, onSelect: () => context.showOnly(tagRef(tag.name), tag.name) },
    { key: "copy", label: t("Copy the name"), icon: icon.copy, onSelect: () => copy(tag.name, t("Copied {text}", { text: tag.name })) },
    divider("d1"),
    { key: "branch", label: t("Create a branch here…"), icon: icon.add, onSelect: () => open({ kind: "branch", target: tag.commit, label: tag.name }) },
    ...overview.remotes.map(remote => ({ key: `push:${remote.name}`, label: t("Push to {remote}", { remote: remote.name }), icon: icon.push,
      onSelect: () => perform({ action: "tagPush", name: tag.name, remote: remote.name }, t("Pushing {name}…", { name: tag.name }), t("Pushed {name}", { name: tag.name })) })),
    divider("d2"),
    { key: "delete", label: t("Delete…"), icon: icon.trash, danger: true, onSelect: () => open({ kind: "confirm", title: t("Delete this tag?"), subject: tag.name,
      detail: t("The tag is deleted here. One that was pushed stays on its remote."), confirm: t("Delete"), danger: true, action: { action: "tagDelete", name: tag.name },
      running: t("Deleting {name}…", { name: tag.name }), done: t("Deleted {name}", { name: tag.name }) }) },
    ...overview.remotes.map(remote => ({ key: `delete:${remote.name}`, label: t("Delete on {remote}…", { remote: remote.name }), icon: icon.trash, danger: true,
      onSelect: () => open({ kind: "confirm", title: t("Delete this tag on the remote?"), subject: tag.name, detail: t("The tag is deleted on {remote}, for everybody.", { remote: remote.name }),
        confirm: t("Delete on {remote}", { remote: remote.name }), danger: true, action: { action: "remoteTagDelete", name: tag.name, remote: remote.name },
        running: t("Deleting {name}…", { name: tag.name }), done: t("Deleted {name}", { name: tag.name }) }) })),
  ];
}

/** The menu of a stash. */
export function stashMenu(context: GitContext, stash: ProjectGitStash): SessionMenuEntry[] {
  const { t, overview, open, perform } = context;
  const stays = heldBy(overview, t) !== null;
  return [
    ...held(context),
    { key: "apply", label: t("Apply, and keep the stash"), icon: icon.stash, disabled: stays, onSelect: () => perform({ action: "stashApply", target: stash.commit }, t("Applying the stash…"), t("The stash was applied")) },
    { key: "pop", label: t("Pop: apply and drop"), icon: icon.stash, disabled: stays, onSelect: () => perform({ action: "stashPop", target: stash.commit }, t("Applying the stash…"), t("The stash was applied and dropped")) },
    { key: "branch", label: t("Create a branch here…"), icon: icon.add, onSelect: () => open({ kind: "branch", target: stash.commit, label: stash.message }) },
    divider("d1"),
    { key: "drop", label: t("Drop…"), icon: icon.trash, danger: true, onSelect: () => open({ kind: "confirm", title: t("Drop this stash?"), subject: stash.message, detail: t("The changes it holds are lost."),
      confirm: t("Drop"), danger: true, action: { action: "stashDrop", target: stash.commit }, running: t("Dropping the stash…"), done: t("The stash was dropped") }) },
  ];
}

/** The menu of a remote. */
export function remoteMenu(context: GitContext, remote: ProjectGitRemote): SessionMenuEntry[] {
  const { t, open, perform, copy } = context;
  const fetching = t("Fetching {remote}…", { remote: remote.name }), fetched = t("Fetched {remote}", { remote: remote.name });
  return [
    { key: "fetch", label: t("Fetch"), icon: icon.download, onSelect: () => perform({ action: "fetch", remote: remote.name }, fetching, fetched) },
    { key: "prune", label: t("Fetch and prune deleted branches"), icon: icon.download, onSelect: () => perform({ action: "fetch", remote: remote.name, prune: true }, fetching, fetched) },
    { key: "copy", label: t("Copy the address"), icon: icon.copy, onSelect: () => copy(remote.url, t("Copied {text}", { text: remote.url })) },
    { key: "edit", label: t("Change the address…"), icon: icon.edit, onSelect: () => open({ kind: "remote", name: remote.name, url: remote.url }) },
    divider("d1"),
    { key: "remove", label: t("Remove…"), icon: icon.trash, danger: true, onSelect: () => open({ kind: "confirm", title: t("Remove this remote?"), subject: `${remote.name} · ${remote.url}`,
      detail: t("Its branches are forgotten here. Nothing changes on the remote itself."), confirm: t("Remove"), danger: true, action: { action: "remoteRemove", name: remote.name },
      running: t("Removing {name}…", { name: remote.name }), done: t("Removed {name}", { name: remote.name }) }) },
  ];
}

/** The menu of a checkout of the repository. */
export function worktreeMenu(context: GitContext, worktree: Worktree, shown: boolean): SessionMenuEntry[] {
  const { t, open, copy, external } = context;
  return [
    { key: "show", label: t("Show this worktree"), icon: icon.open, disabled: shown || worktree.missing, onSelect: () => context.showWorktree(worktree) },
    ...external && !worktree.missing ? [
      ...external.editor ? [{ key: "editor", label: t("Open in {editor}", { editor: external.editor }), icon: "openExternal" as const, onSelect: () => external.open("editor", worktree.path) }] : [],
      ...external.explorer ? [{ key: "explorer", label: external.explorer, icon: "folder" as const, onSelect: () => external.open("explorer", worktree.path) }] : [],
    ] : [],
    { key: "copy", label: t("Copy the path"), icon: icon.copy, onSelect: () => copy(worktree.path, t("Copied {text}", { text: worktree.path })) },
    ...worktree.main ? [] : [divider("d1", worktree.busy ? t("A session is working here") : undefined),
      { key: "remove", label: worktree.missing ? t("Forget this worktree…") : t("Remove…"), icon: icon.trash, danger: true, disabled: worktree.busy || worktree.locked || worktree.holdsWorktree,
        onSelect: () => open({ kind: "removeWorktree", worktree }) }],
  ];
}

/** The menu of a commit of the history. `inBranch` says whether the current branch is known to have it. */
export function commitMenu(context: GitContext, commit: Pick<ProjectGitHistoryCommit, "id" | "shortId" | "subject" | "parents">, inBranch: boolean): SessionMenuEntry[] {
  const { t, overview, open, perform, copy } = context;
  const stays = heldBy(overview, t) !== null, current = currentName(overview), here = overview.head === commit.id, merge = commit.parents.length > 1;
  const label = commit.shortId;
  return [
    ...held(context),
    { key: "branch", label: t("Create a branch here…"), icon: icon.add, onSelect: () => open({ kind: "branch", target: commit.id, label }) },
    { key: "tag", label: t("Create a tag here…"), icon: icon.tag, onSelect: () => open({ kind: "tag", target: commit.id, label }) },
    ...context.canAddWorktree ? [{ key: "worktree", label: t("Create a worktree here…"), icon: icon.worktree, onSelect: () => open({ kind: "worktree", branch: null, base: commit.id, label }) }] : [],
    { key: "checkout", label: t("Check out this commit"), icon: icon.open, disabled: stays || here && overview.detached,
      onSelect: () => perform({ action: "checkoutCommit", target: commit.id }, t("Checking out {name}…", { name: label }), t("Checked out {name}", { name: label })) },
    { key: "only", label: t("Show only its history"), icon: icon.only, onSelect: () => context.showOnly(commit.id, label) },
    divider("d1"),
    ...inBranch ? [
      { key: "interactive", label: t("Interactive rebase from here…"), icon: icon.interactive, disabled: stays || merge, onSelect: () => open({ kind: "interactive", from: commit.id, onto: null, label }) },
      ...here ? [{ key: "amend", label: t("Amend…"), icon: icon.edit, disabled: stays, onSelect: () => open({ kind: "commit", amend: true }) }] : [],
    ] : [
      { key: "pick", label: t("Cherry-pick onto {branch}…", { branch: current }), icon: icon.pick, disabled: stays,
        onSelect: () => open({ kind: "confirm", title: t("Cherry-pick this commit?"), subject: `${label} · ${commit.subject}`, detail: t("Its changes are made again in a new commit on {branch}.", { branch: current }), confirm: t("Cherry-pick"), danger: false,
          action: { action: "cherryPick", target: commit.id, mainline: merge }, running: t("Cherry-picking {name}…", { name: label }), done: t("Cherry-picked {name}", { name: label }) }) },
      ...onto(context, commit.id, label),
    ],
    { key: "revert", label: t("Revert…"), icon: icon.revert, disabled: stays,
      onSelect: () => open({ kind: "confirm", title: t("Revert this commit?"), subject: `${label} · ${commit.subject}`, detail: t("A new commit on {branch} undoes its changes. The commit itself stays in the history.", { branch: current }), confirm: t("Revert"), danger: false,
        action: { action: "revert", target: commit.id, mainline: merge }, running: t("Reverting {name}…", { name: label }), done: t("Reverted {name}", { name: label }) }) },
    { key: "reset", label: t("Reset {branch} to here…", { branch: current }), icon: icon.reset, danger: true, disabled: stays, onSelect: () => open({ kind: "reset", commit: commit.id, label }) },
    divider("d2"),
    { key: "hash", label: t("Copy the hash"), icon: icon.copy, onSelect: () => copy(commit.id, t("Copied {text}", { text: label })) },
    { key: "message", label: t("Copy the subject"), icon: icon.copy, onSelect: () => copy(commit.subject, t("Copied {text}", { text: commit.subject })) },
  ];
}
