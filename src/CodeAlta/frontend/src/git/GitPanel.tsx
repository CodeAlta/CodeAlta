import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { Button, HTMLSelect, NonIdealState, Switch } from "@blueprintjs/core";
import { projectGit, worktrees as worktreesApi, type WorkspaceSession } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { showToast } from "../appToaster";
import { AppIcon } from "../AppIcon";
import { useChangesPreferences } from "../changes/changesPreferences";
import { ProjectChangesPanel } from "../changes/ProjectChangesPanel";
import { changeKeysAttribute, type ChangesFocus } from "../changes/projectChanges";
import { openInFileManagerKey, useExternalOpener } from "../externalEditors/externalEditors";
import type { FileTab } from "../fileTabs";
import { modalDialogOpen } from "../modalDialogs";
import { SessionTabMenu, type SessionMenuEntry } from "../SessionTabMenu";
import { useShellLanguage } from "../shellLanguage";
import { BranchSwitcher } from "../worktrees/BranchSwitcher";
import { checkoutFolder, checkoutShown, sameFolder, shownCheckout, worktreeFailure, worktreesReply, type Worktree } from "../worktrees/worktrees";
import { heldBy, type GitContext, type GitDialog } from "./gitCommands";
import { GitDialogs } from "./GitDialogs";
import type { GitTrees } from "./GitForm";
import { gitStatusText, type GitAction, type GitMode } from "./gitModel";
import { GitBanner, GitModes, GitTools } from "./GitToolbar";
import { HistoryView, type OpenMenu, type ShownRef } from "./HistoryView";
import { useGitPreferences, useGitRepository, type GitApi, type GitOutcome } from "./useGit";

const never = () => true;
/** The width under which the sidebar of the history lies over it, only while it is asked for. */
const narrowWidth = 700;
const noWorktrees: readonly Worktree[] = Object.freeze([]);

/**
 * The repository of a project in a tab, in two views over one checkout: its changes (`ProjectChangesPanel`), and its history
 * with everything a git client does. The header has the same controls in both; the choice of the view, the checkout and
 * what git is doing are kept when the view changes.
 */
export function GitPanel({ tab, projectName, epoch, visible, active, onActivate, onOpenFile, request, sessions, onWorktreesChanged, onOpenSession, api = projectGit, trees = worktreesApi }: {
  tab: FileTab; projectName: string | undefined; epoch: string | null | undefined; visible: boolean; active: boolean; onActivate: () => void;
  onOpenFile: (path: string, worktree: string | null) => void;
  /** What another part of the window asks to show: the changes, or with `mode`, the history. */
  request?: ChangesFocus | null;
  sessions?: readonly WorkspaceSession[]; onWorktreesChanged?: () => void; onOpenSession?: (sessionId: string) => void;
  api?: GitApi; trees?: GitTrees;
}) {
  const { t } = useShellLanguage();
  const [preferences, update] = useGitPreferences();
  const [changesPreferences, updateChanges] = useChangesPreferences();
  const [mode, setMode] = useState<GitMode>(request ? request.mode ?? "changes" : preferences.mode);
  const [focus, setFocus] = useState<ChangesFocus | null>(request ?? null);
  const [checkout, setCheckout] = useState<string | null>(request?.worktree ?? null);
  const [shownRef, setShownRef] = useState<ShownRef | null>(null);
  const [dialog, setDialog] = useState<GitDialog | null>(null);
  const [notice, setNotice] = useState<GitOutcome | null>(null);
  const [menu, setMenu] = useState<Readonly<{ items: SessionMenuEntry[]; title: string; at: Readonly<{ x: number; y: number }>; anchor: HTMLElement }> | null>(null);
  // Each view is made the first time it is shown, and kept after: nothing of it is lost by a look at the other one.
  const [made, setMade] = useState<Readonly<Record<GitMode, boolean>>>({ changes: mode === "changes", history: mode === "history" });
  if (!made[mode]) setMade({ ...made, [mode]: true });
  const root = useRef<HTMLDivElement>(null);
  const history = mode === "history";
  const [narrow, setNarrow] = useState(false), [refsOver, setRefsOver] = useState(false);
  useLayoutEffect(() => {
    const measure = () => { const width = root.current?.clientWidth ?? 0; if (width) setNarrow(width <= narrowWidth); };
    measure();
    const observer = new ResizeObserver(measure);
    if (root.current) observer.observe(root.current);
    return () => observer.disconnect();
  }, []);
  const refsShown = narrow ? refsOver : preferences.refsVisible;
  const choose = useCallback((next: GitMode) => { setMode(next); update({ mode: next }); }, [update]);

  // What was asked for is shown in the view it is for.
  const [asked, setAsked] = useState(request);
  if (asked !== request) {
    setAsked(request);
    if (request) {
      setMode(request.mode ?? "changes"); setFocus(request);
      if (request.worktree !== undefined) setCheckout(request.worktree);
    }
  }
  // The checkout is one for both views: the one a view moves to is asked of the other.
  const showCheckout = useCallback((folder: string | null) => { setCheckout(folder); setFocus({ path: null, worktree: folder }); setShownRef(null); setNotice(null); }, []);

  const git = useGitRepository({ api, epoch, projectId: tab.projectId, checkout, visible, autoRefresh: changesPreferences.autoRefresh });
  const { overview, repositories } = git;
  // A folder that is no repository holds some: the one the host chose is asked for by name from here on.
  useEffect(() => { if (history && repositories && overview?.root && checkout === null) showCheckout(overview.root); }, [history, repositories, overview?.root, checkout, showCheckout]);
  const place = `${tab.projectId}\n${checkout ?? ""}`;
  const [listed, setListed] = useState<Readonly<{ projectId: string; worktrees: readonly Worktree[] }> | null>(null);
  const worktrees = listed?.projectId === tab.projectId ? listed.worktrees : noWorktrees;
  // The worktrees are read again with what an action may have changed, and when a branch or a commit did.
  useEffect(() => {
    if (!epoch || !visible) return;
    const abort = new AbortController();
    void trees.list({ expectedEpoch: epoch, projectId: tab.projectId }, { signal: abort.signal, timeoutMilliseconds: 30_000 }).then(reply => worktreesReply(reply, tab.projectId), () => "read_failed").then(value => {
      if (abort.signal.aborted || typeof value === "string") return;
      setListed(current => current?.projectId === tab.projectId && JSON.stringify(current.worktrees) === JSON.stringify(value.worktrees) ? current : { projectId: tab.projectId, worktrees: value.worktrees });
    });
    return () => abort.abort();
  }, [trees, epoch, visible, tab.projectId, overview?.revision, git.done]);
  const worktree = shownCheckout(worktrees, checkout);
  const repository = repositories?.find(item => item.root === checkout) ?? null;

  const said = useCallback((text: string) => { if (text) showToast({ message: text, intent: "success", icon: "tick", timeout: 3500 }, "git:done"); }, []);
  const act = git.act;
  const perform = useCallback(async (action: GitAction, running: string, done: string): Promise<GitOutcome> => {
    setNotice(null);
    const outcome = await act(action, running);
    if (outcome.status === "ok") said(done);
    else if (outcome.status !== "stopped_here") setNotice(outcome);
    return outcome;
  }, [act, said]);
  const checkOut = (branch: string) => {
    if (!epoch) return;
    setNotice(null);
    void git.run("checkout", t("Checking out {name}…", { name: branch }), async () => {
      const reply = await trees.switch({ expectedEpoch: epoch, projectId: tab.projectId, worktree: checkout, branch, create: false }, { timeoutMilliseconds: 600_000 });
      return reply.status === "ok" ? { status: "ok", message: null } : { status: "worktree", message: worktreeFailure(reply.status, reply.message, t) };
    }).then(outcome => {
      if (outcome.status === "ok") said(t("Checked out {name}", { name: branch }));
      else showToast({ message: outcome.message ?? t(gitStatusText(outcome.status)), intent: "warning", icon: "warning-sign", timeout: 8000 }, "git:done");
    });
  };
  const external = useExternalOpener(visible && history);
  const context: GitContext | null = useMemo(() => overview && {
    t, overview, worktrees, canAddWorktree: !repositories, open: setDialog, checkOut,
    perform: (action, running, done) => void perform(action, running, done),
    copy: (text, message) => void navigator.clipboard.writeText(text).then(() => showToast({ message, icon: "duplicate", timeout: 2000 }, "git:copied"), () => { }),
    showOnly: (reference, label) => { setRefsOver(false); setShownRef({ reference, label }); choose("history"); },
    showWorktree: shown => showCheckout(checkoutFolder(shown)),
    external: external.opener ? { editor: external.editor?.name ?? null, explorer: external.platform ? t(openInFileManagerKey(external.platform)) : null, open: (target, path) => void external.opener!.openWorktree(target, tab.projectId, path) } : null,
  }, [t, overview, worktrees, repositories, perform, git.run, checkout, epoch, trees, external.opener, external.editor, external.platform, tab.projectId, choose, showCheckout]);
  const openMenu: OpenMenu = (items, title, at, anchor) => setMenu({ items, title, at, anchor });
  const openRoot = worktree?.path ?? null;
  // A path from the root of the repository, as the editors take it: from the folder of the project, or in another checkout from its root.
  const openConflict = (path: string) => {
    const project = tab.projectPath.replace(/\\/gu, "/").replace(/\/+$/u, ""), base = overview?.root?.replace(/\\/gu, "/").replace(/\/+$/u, "") ?? project;
    if (openRoot !== null || project === base) { onOpenFile(path, openRoot); return; }
    const inside = project.startsWith(`${base}/`) ? `${project.slice(base.length + 1)}/` : null;
    if (repository) onOpenFile(`${repository.path}/${path}`, null);
    else if (inside && path.startsWith(inside)) onOpenFile(path.slice(inside.length), null);
  };

  // The view that comes to the front takes the keyboard, unless it is in a dialog or already there.
  useEffect(() => {
    if (!active || !history || modalDialogOpen() || root.current?.querySelector(".git-view[data-view=history]")?.contains(document.activeElement)) return;
    const timer = window.setTimeout(() => root.current?.querySelector<HTMLElement>(".git-list")?.focus({ preventScroll: true }), 0);
    return () => window.clearTimeout(timer);
  }, [active, history, !!overview]);

  const lead = <GitModes mode={mode} onMode={choose} />;
  const tools = context && <GitTools context={context} git={git} />;
  const banner = context && <GitBanner context={context} git={git} notice={notice} onDismiss={() => setNotice(null)} onOpenConflict={openConflict} />;
  const branchTitle = overview ? t(overview.detached ? "Detached at {branch}" : "Branch {branch}", { branch: overview.branch ?? "" }) : "";
  const refreshLabel = t("Refresh");
  const toggleRefs = useCallback(() => { if (narrow) setRefsOver(shown => !shown); else update({ refsVisible: !preferences.refsVisible }); }, [narrow, preferences.refsVisible, update]);
  function panelKeyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (event.defaultPrevented || event.nativeEvent.isComposing || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey || modalDialogOpen()) return;
    if (event.key !== "1" && event.key !== "2") return;
    const target = event.target instanceof HTMLElement ? event.target : null;
    if (target?.closest('input, textarea, select, [contenteditable=true], .monaco-editor, [role="menu"]')) return;
    event.preventDefault(); event.stopPropagation();
    const next = event.key === "1" ? "changes" : "history";
    choose(next);
    if (next === "changes") requestAnimationFrame(() => root.current?.querySelector<HTMLElement>('.git-view[data-view="changes"] .changes-rows[tabindex], .git-view[data-view="changes"] button')?.focus({ preventScroll: true }));
  }
  return <div ref={root} className="git-panel" data-mode={mode} onKeyDown={panelKeyDown}>
    {made.changes && <div className="git-view" data-view="changes" hidden={history}>
      <ProjectChangesPanel tab={tab} projectName={projectName} epoch={epoch} visible={visible && !history} active={active && !history} onActivate={onActivate} onOpenFile={onOpenFile} request={focus} sessions={sessions}
        onWorktreesChanged={() => { void git.refresh(); onWorktreesChanged?.(); }} onOpenSession={onOpenSession} api={api} trees={trees} lead={lead} tools={history ? null : tools} banner={banner} refreshKey={git.done} onRefresh={() => void git.refresh()}
        onCheckout={folder => { if (!sameFolder(folder, checkout) && folder !== checkout) { setCheckout(folder); setShownRef(null); setNotice(null); } }} /></div>}
    {made.history && <section className="git-view changes-panel" data-view="history" hidden={!history} data-active={active} aria-label={`${t("History")} · ${projectName ?? tab.projectPath}`} {...{ [changeKeysAttribute]: "" }}
      onFocusCapture={onActivate} onPointerDownCapture={onActivate}>
      <header className="changes-header">
        {lead}
        <Button variant="minimal" size="small" className="changes-side-toggle" icon={<AppIcon name="sidebar" size={15} />} active={refsShown} aria-expanded={refsShown}
          aria-label={t(refsShown ? "Hide the branches" : "Show the branches")} title={`${t(refsShown ? "Hide the branches" : "Show the branches")} (b)`} onClick={toggleRefs} />
        <span className="changes-project" title={overview?.root ?? tab.projectPath}>
          <span className="changes-project-icon"><AppIcon name="changes" size={15} /></span><strong>{projectName ?? t("Unavailable project")}</strong>
          {worktree && <span className="changes-worktree" title={worktree.path}><AppIcon name="worktree" size={13} />{worktree.name}</span>}
          <span className="changes-project-path">{overview?.root ?? tab.projectPath}</span></span>
        {overview?.branch && epoch && <BranchSwitcher epoch={epoch} projectId={tab.projectId} worktree={checkout} className="changes-branch" placement="bottom-start" api={trees} title={`${branchTitle}\n${t("Switch branch")}`} onSwitched={() => void git.refresh(true)}>
          <AppIcon name="branch" size={13} /><span>{overview.branch}</span></BranchSwitcher>}
        <span className="changes-spacer" />
        {history ? tools : null}
        <Switch className="changes-auto" checked={changesPreferences.autoRefresh} label={t("Auto-refresh")} title={t("Auto-refresh")} onChange={event => updateChanges({ autoRefresh: event.currentTarget.checked })} />
        <Button variant="minimal" size="small" className="changes-refresh" icon={git.busy ? <ActivitySpinner size={14} /> : <AppIcon name="refresh" size={14} />} aria-label={refreshLabel} title={`${refreshLabel} (r)`} disabled={!epoch} onClick={() => void git.refresh(true)} />
      </header>
      {banner}
      {repositories && <label className="changes-repository"><span>{t("Repository")}</span><HTMLSelect value={repository?.root ?? ""} onChange={event => showCheckout(event.target.value)}>
        {!repository && <option disabled value="">{t("Repository")}</option>}
        {repositories.map(item => <option key={item.root} value={item.root}>{item.path} · {item.changedFiles ?? "?"}</option>)}</HTMLSelect></label>}
      {context ? <HistoryView key={place} api={api} epoch={epoch} tab={tab} projectName={projectName} checkout={checkout} git={git} context={context} preferences={preferences} update={update} visible={visible && history} refsShown={refsShown} onRefsClose={narrow ? () => setRefsOver(false) : null} onToggleRefs={toggleRefs} shownRef={shownRef} onShownRef={setShownRef}
        isShown={item => checkoutShown(item, checkout)} onMenu={openMenu} onOpenFile={onOpenFile}
        uncommittedActions={<><Button size="small" disabled={!!heldBy(context.overview, t) || !git.uncommitted} onClick={() => setDialog({ kind: "stash" })}>{t("Stash…")}</Button>
          <Button size="small" intent="primary" disabled={!!heldBy(context.overview, t) || !git.uncommitted} onClick={() => setDialog({ kind: "commit", amend: false })}>{t("Commit…")}</Button></>} />
        : <NonIdealState className="changes-empty" icon={git.failure ? <AppIcon name="history" size={36} /> : <ActivitySpinner size={28} />} title={t(git.failure ? "No history to show" : "Loading…")}
          description={git.failure ? t(gitStatusText(git.failure)) : undefined} action={!git.failure ? undefined
            : git.failure === "worktree_missing" ? <Button icon={<AppIcon name="folder" size={15} />} onClick={() => showCheckout(null)}>{t("Show the folder of the project")}</Button>
              : <Button icon={<AppIcon name="refresh" size={15} />} disabled={!epoch} onClick={() => void git.refresh(true)}>{refreshLabel}</Button>} />}
    </section>}
    {menu && <SessionTabMenu key={`${menu.at.x}:${menu.at.y}:${menu.title}`} anchor={menu.anchor} at={menu.at} container={document.body} items={menu.items} title={menu.title} current={never} onClose={() => setMenu(null)} className="git-menu" />}
    {dialog && context && epoch && <GitDialogs key={JSON.stringify(dialog)} dialog={dialog} host={{ api, trees, epoch, projectId: tab.projectId, checkout, git, overview: context.overview, said, stopped: setNotice, onWorktreesChanged,
      onWorktreeRemoved: path => { if (worktree && sameFolder(worktree.path, path)) showCheckout(null); }, onWorktreeCreated: folder => showCheckout(folder), perform, onClose: () => setDialog(null) }} />}
  </div>;
}
