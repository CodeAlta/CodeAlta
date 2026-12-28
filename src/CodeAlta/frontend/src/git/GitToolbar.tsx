import { Button, ButtonGroup, Callout, Menu, MenuDivider, MenuItem, PopoverNext } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { changeFileName, changeFolder } from "../changes/projectChanges";
import type { MessageKey } from "../localization";
import { sessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { confirmForcePush, currentName, heldBy, pushBranch, type GitContext } from "./gitCommands";
import { gitStatusText, operationSteps, operationTitle, type GitMode, type GitPreferences } from "./gitModel";
import { leavesOperation } from "./GitForm";
import type { GitOutcome, GitRepositoryState, RunningAction } from "./useGit";

/** Chooses between the changes of the checkout and the history of its repository. */
export function GitModes({ mode, onMode }: { mode: GitMode; onMode: (mode: GitMode) => void }) {
  const { t } = useShellLanguage();
  const button = (value: GitMode, label: MessageKey, icon: "changes" | "history") => <button type="button" role="tab" aria-selected={mode === value} title={t(label)} onClick={() => onMode(value)}><AppIcon name={icon} size={14} /><span>{t(label)}</span></button>;
  return <div className="git-modes" role="tablist" aria-label={t("Git view")}>{button("changes", "Changes", "changes")}{button("history", "History", "history")}</div>;
}

const pulls = [["ff", "Fast-forward only"], ["merge", "Merge when they diverged"], ["rebase", "Rebase my commits on top"]] as const;

/**
 * The actions of the header, in both views: commit, fetch, pull and push the current branch, and what makes something new.
 * Pull does it the way that was chosen last; push publishes a branch that follows none.
 */
export function GitTools({ context, git, preferences, update }: { context: GitContext; git: GitRepositoryState; preferences: GitPreferences; update: (change: Partial<GitPreferences>) => void }) {
  const { t, locale } = useShellLanguage();
  const { overview, open, perform } = context;
  const running = git.running, branch = overview.branches.find(item => item.current) ?? null, held = heldBy(overview, t), remote = overview.remotes.length > 0;
  const busy = (action: string) => running?.action === action;
  const icon = (action: string, name: "fetch" | "pull" | "push" | "commit") => busy(action) ? <ActivitySpinner size={14} /> : <AppIcon name={name} size={14} />;
  const follows = !!branch?.upstream && !branch.gone;
  const pull = (mode: GitPreferences["pull"]) => { update({ pull: mode }); perform({ action: "pull", mode, autostash: mode === "rebase" }, t("Pulling {name}…", { name: currentName(overview) }), t("Pulled {name}", { name: currentName(overview) })); };
  const fetch = (prune: boolean) => perform({ action: "fetch", prune }, t("Fetching…"), t("Fetched"));
  const fetched = overview.lastFetchedAt ? t("Last fetched {time}", { time: sessionTime(overview.lastFetchedAt, locale).label }) : t("Never fetched");
  const pullLabel = t(pulls.find(([mode]) => mode === preferences.pull)![1]);
  const publish = () => { if (branch) open({ kind: "publish", branch: branch.name }); };
  return <span className="git-tools" role="group" aria-label={t("Git actions")}>
    <Button variant="minimal" size="small" className="git-tool" icon={icon("commit", "commit")} disabled={!git.uncommitted || !!held || !!running} title={held ?? t("Commit the changes")} aria-label={t("Commit…")} onClick={() => open({ kind: "commit", amend: false })}><span className="git-label">{t("Commit…")}</span></Button>
    <Button variant="minimal" size="small" className="git-tool" icon={icon("fetch", "fetch")} disabled={!remote || !!running} title={`${t("Fetch every remote")}\n${fetched}`} aria-label={t("Fetch")} onClick={() => fetch(false)}><span className="git-label">{t("Fetch")}</span></Button>
    <ButtonGroup className="git-split">
      <Button variant="minimal" size="small" className="git-tool" icon={icon("pull", "pull")} disabled={!follows || !!held || !!running} title={held ?? (follows ? `${t("Pull from {upstream}", { upstream: branch.upstream! })}\n${pullLabel}` : t("The branch follows no branch of a remote yet: publish it first."))} aria-label={t("Pull")} onClick={() => pull(preferences.pull)}>
        <span className="git-label">{t("Pull")}</span>{!!branch?.behind && <span className="git-badge">{branch.behind}</span>}</Button>
      <PopoverNext placement="bottom-end" content={<Menu aria-label={t("How to pull")}>
        <MenuDivider title={t("How to pull")} />
        {pulls.map(([mode, label]) => <MenuItem key={mode} roleStructure="listoption" selected={preferences.pull === mode} text={t(label)} onClick={() => pull(mode)} />)}
      </Menu>}><Button variant="minimal" size="small" className="git-caret" disabled={!follows || !!held || !!running} icon={<AppIcon name="chevronDown" size={12} />} aria-label={t("How to pull")} title={t("How to pull")} /></PopoverNext>
    </ButtonGroup>
    <ButtonGroup className="git-split">
      <Button variant="minimal" size="small" className="git-tool" icon={icon("push", "push")} disabled={!branch || !remote || !!running} title={follows ? t("Push to {upstream}", { upstream: branch.upstream! }) : t("Publish the branch on a remote")} aria-label={follows ? t("Push") : t("Publish…")}
        onClick={() => { if (follows) pushBranch(context, branch, false); else publish(); }}><span className="git-label">{follows || !branch ? t("Push") : t("Publish…")}</span>{!!branch?.ahead && follows && <span className="git-badge">{branch.ahead}</span>}</Button>
      <PopoverNext placement="bottom-end" content={<Menu aria-label={t("How to push")}>
        <MenuItem disabled={!follows} icon={<AppIcon name="push" size={14} />} text={t("Push")} onClick={() => { if (branch) pushBranch(context, branch, false); }} />
        <MenuItem disabled={!follows} intent="danger" icon={<AppIcon name="push" size={14} />} text={t("Force push with lease…")} onClick={() => { if (branch) confirmForcePush(context, branch); }} />
        <MenuItem icon={<AppIcon name="cloud" size={14} />} text={t("Publish…")} onClick={publish} />
      </Menu>}><Button variant="minimal" size="small" className="git-caret" disabled={!branch || !remote || !!running} icon={<AppIcon name="chevronDown" size={12} />} aria-label={t("How to push")} title={t("How to push")} /></PopoverNext>
    </ButtonGroup>
    <PopoverNext placement="bottom-end" content={<Menu aria-label={t("More git actions")}>
      <MenuItem disabled={!overview.head} icon={<AppIcon name="branchPlus" size={14} />} text={t("Create a branch…")} onClick={() => open({ kind: "branch", target: null, label: currentName(overview) })} />
      <MenuItem disabled={!overview.head} icon={<AppIcon name="worktree" size={14} />} text={t("Create a worktree…")} onClick={() => open({ kind: "worktree", branch: null, base: null, label: null })} />
      <MenuItem disabled={!overview.head} icon={<AppIcon name="tag" size={14} />} text={t("Create a tag…")} onClick={() => open({ kind: "tag", target: null, label: currentName(overview) })} />
      <MenuDivider />
      <MenuItem disabled={!git.uncommitted || !!held} icon={<AppIcon name="archive" size={14} />} text={t("Stash the changes…")} onClick={() => open({ kind: "stash" })} />
      <MenuItem disabled={!overview.head || !!held} icon={<AppIcon name="edit" size={14} />} text={t("Amend the last commit…")} onClick={() => open({ kind: "commit", amend: true })} />
      <MenuDivider />
      <MenuItem disabled={!remote || !!running} icon={<AppIcon name="fetch" size={14} />} text={t("Fetch and prune deleted branches")} onClick={() => fetch(true)} />
      <MenuItem icon={<AppIcon name="plus" size={14} />} text={t("Add a remote…")} onClick={() => open({ kind: "remote", name: null, url: "" })} />
      {overview.branch && <MenuItem icon={<AppIcon name="copy" size={14} />} text={t("Copy the name of the branch")} onClick={() => context.copy(overview.branch!, t("Copied {text}", { text: overview.branch! }))} />}
    </Menu>}><Button variant="minimal" size="small" icon={<AppIcon name="ellipsis" size={15} />} aria-label={t("More git actions")} title={t("More git actions")} /></PopoverNext>
  </span>;
}

/** What runs now, what git refused last, and the operation that waits to be continued: under the header, in both views. */
export function GitBanner({ context, git, notice, onDismiss, onOpenConflict }: {
  context: GitContext; git: GitRepositoryState; notice: GitOutcome | null; onDismiss: () => void;
  /** Shows a file with conflicts, to be edited. */
  onOpenConflict: (path: string) => void;
}) {
  const { t } = useShellLanguage();
  const { overview, perform, open } = context;
  const { operation, conflicts } = overview, running: RunningAction | null = git.running;
  const branch = overview.branches.find(item => item.current) ?? null;
  const steps = operation && operationSteps(operation);
  // Changes put back from a stash can conflict too, without anything to continue or abort.
  const title = operation ? t(operationTitle(operation), { branch: operation.branch ?? "" }) : t("Conflicts to resolve");
  const go = (action: string, label: MessageKey, done: MessageKey) => perform({ action }, t(label), t(done));
  // What a merge brings in is best known by its branch; the commit a rebase is at has a number.
  const at = !operation?.commit ? null : operation.kind === "merge" && (overview.branches.find(item => item.commit === operation.commit) ?? overview.remoteBranches.find(item => item.commit === operation.commit))?.name || operation.commit.slice(0, 9);
  return <>
    {running && <div className="git-running" role="status"><ActivitySpinner size={14} /><span>{running.label}</span>
      {running.stop && <Button size="small" variant="minimal" onClick={running.stop}>{t("Stop")}</Button>}</div>}
    {notice && !((operation || conflicts.length) && leavesOperation(notice.status) && notice.status !== "autostash_conflicts") && <Callout className="git-notice" compact intent={notice.status === "autostash_conflicts" || notice.status === "diverged" ? "warning" : "danger"} role="alert">
      <div><p>{t(gitStatusText(notice.status))}</p>{notice.message && notice.status !== "autostash_conflicts" && <details><summary>{t("What git said")}</summary><pre>{notice.message}</pre></details>}</div>
      <span className="git-notice-actions">
        {notice.status === "diverged" && <><Button size="small" onClick={() => perform({ action: "pull", mode: "merge" }, t("Pulling {name}…", { name: currentName(overview) }), t("Pulled {name}", { name: currentName(overview) }))}>{t("Pull with a merge")}</Button>
          <Button size="small" onClick={() => perform({ action: "pull", mode: "rebase", autostash: true }, t("Pulling {name}…", { name: currentName(overview) }), t("Pulled {name}", { name: currentName(overview) }))}>{t("Pull with a rebase")}</Button></>}
        {notice.status === "rejected" && branch?.current && <><Button size="small" onClick={() => perform({ action: "fetch" }, t("Fetching…"), t("Fetched"))}>{t("Fetch")}</Button><Button size="small" intent="danger" variant="minimal" onClick={() => confirmForcePush(context, branch)}>{t("Force push with lease…")}</Button></>}
        {notice.status === "no_upstream" && branch && <Button size="small" onClick={() => open({ kind: "publish", branch: branch.name })}>{t("Publish…")}</Button>}
        {notice.status === "dirty" && git.uncommitted && <Button size="small" onClick={() => open({ kind: "stash" })}>{t("Stash the changes…")}</Button>}
        <Button size="small" variant="minimal" icon={<AppIcon name="close" size={14} />} aria-label={t("Close")} title={t("Close")} onClick={onDismiss} />
      </span></Callout>}
    {(operation || conflicts.length > 0) && <section className="git-operation" aria-label={title}>
      <div className="git-operation-bar"><AppIcon name="warning" size={15} />
        <strong>{title}</strong>
        <span>{[operation?.step && operation.total ? t("commit {step} of {total}", { step: operation.step, total: operation.total }) : "", at ? operation!.kind === "merge" ? at : t("at {name}", { name: at }) : "",
          conflicts.length ? t(conflicts.length === 1 ? "{count} file with conflicts" : "{count} files with conflicts", { count: conflicts.length }) : operation?.kind === "bisect" ? "" : t("no conflict left")].filter(Boolean).join(" · ")}</span>
        <span className="changes-spacer" />
        {steps?.proceed && <Button size="small" intent="primary" disabled={!!running || conflicts.length > 0 || overview.busy} title={conflicts.length ? t("Resolve every conflict first") : undefined} onClick={() => go("continue", "Continuing…", "The operation is finished")}>{t("Continue")}</Button>}
        {steps?.skip && <Button size="small" disabled={!!running || overview.busy} title={t("Leave this commit out and go on")} onClick={() => go("skip", "Continuing…", "The operation is finished")}>{t("Skip")}</Button>}
        {operation && <Button size="small" intent="danger" variant="minimal" disabled={!!running || overview.busy} onClick={() => open({ kind: "confirm", title: t("Abort the operation?"), subject: title,
          detail: t("The checkout goes back to where it was before. What was resolved here is lost."), confirm: t("Abort"), danger: true, action: { action: "abort" }, running: t("Aborting…"), done: t("The operation was aborted") })}>{t("Abort")}</Button>}
      </div>
      {conflicts.length > 0 && <ul className="git-conflicts">{conflicts.map(file => <li key={file.path}>
        <span className="changes-status" data-status="conflicted">!</span>
        <button type="button" className="git-conflict-name" title={t("Edit {path}", { path: file.path })} disabled={!file.ours && !file.theirs} onClick={() => onOpenConflict(file.path)}><strong>{changeFileName(file.path)}</strong><small>{changeFolder(file.path)}</small></button>
        {(!file.ours || !file.theirs) && <span className="git-conflict-side">{t(file.ours ? "deleted by the incoming side" : file.theirs ? "deleted by HEAD" : "deleted by both")}</span>}
        <span className="changes-spacer" />
        <Button size="small" variant="minimal" disabled={!!running || overview.busy} title={t("Take the file as HEAD has it")} onClick={() => perform({ action: "resolve", name: file.path, mode: "ours" }, t("Resolving…"), "")}>{t("Use HEAD")}</Button>
        <Button size="small" variant="minimal" disabled={!!running || overview.busy} title={t("Take the file as the commit that comes in has it")} onClick={() => perform({ action: "resolve", name: file.path, mode: "theirs" }, t("Resolving…"), "")}>{t("Use incoming")}</Button>
        <Button size="small" disabled={!!running || overview.busy} title={t("Keep the file as it is now")} onClick={() => perform({ action: "resolve", name: file.path }, t("Resolving…"), "")}>{t("Mark resolved")}</Button>
      </li>)}</ul>}
    </section>}
  </>;
}
