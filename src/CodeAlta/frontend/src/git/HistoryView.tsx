import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { Button, ButtonGroup, InputGroup, PopoverNext } from "@blueprintjs/core";
import type { ProjectGitHistoryCommit, ProjectGitStash } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { showToast } from "../appToaster";
import { AppIcon } from "../AppIcon";
import type { FileTab } from "../fileTabs";
import { modalDialogOpen } from "../modalDialogs";
import type { SessionMenuEntry } from "../SessionTabMenu";
import { formatLocale } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { Worktree } from "../worktrees/worktrees";
import { CommitInspector, type Inspected } from "./CommitInspector";
import { CommitList, type CommitListHandle } from "./CommitList";
import { commitMenu, currentName, type GitContext } from "./gitCommands";
import { badgesByCommit, emptyTrail, gitStatusText, headRef, inspectorHeight, parseSearch, pushTrail, refsWidth, remoteRef, searching, splitRemoteBranch, stepTrail, type CommitTrail, type GitPreferences, type HistoryQuery, type HistoryScope } from "./gitModel";
import { RefsSidebar } from "./RefsSidebar";
import { useGraph, useHistory, type GitApi, type GitRepositoryState } from "./useGit";

export type OpenMenu = (items: SessionMenuEntry[], title: string, at: Readonly<{ x: number; y: number }>, anchor: HTMLElement) => void;
/** A branch or a tag, by its full name, or a commit whose history alone is asked for; a new object for each request. */
export type ShownRef = Readonly<{ reference: string; label: string }>;

/** The most commits that are read to find the one a branch names, before the history of that branch alone is shown. */
const jumpLimit = 6000;
const searchDelay = 250;
/** What the graph is laid out for while none is shown: laying out what a search found would cost much for nothing. */
const noCommits: readonly ProjectGitHistoryCommit[] = Object.freeze([]);

/**
 * The history of the repository: its refs at the left, the commits with their graph, and the commit that is selected
 * under them. The commits are those of every branch, of the current one or of one that was picked, and those a search finds.
 */
export function HistoryView({ api, epoch, tab, projectName, checkout, git, context, preferences, update, visible, refsShown, onRefsClose, onToggleRefs, shownRef, onShownRef, isShown, onMenu, onOpenFile, uncommittedActions }: {
  api: GitApi; epoch: string | null | undefined; tab: FileTab; projectName: string | undefined; checkout: string | null; git: GitRepositoryState; context: GitContext;
  preferences: GitPreferences; update: (change: Partial<GitPreferences>) => void; visible: boolean;
  /** Whether the sidebar of the refs is there; `onRefsClose` when it lies over the history, which a press on a ref or beside it gives back. */
  refsShown: boolean; onRefsClose: (() => void) | null; onToggleRefs: () => void;
  /** The branch the history is narrowed to, and what narrows it: null shows the others again. */
  shownRef: ShownRef | null; onShownRef: (reference: ShownRef | null) => void;
  isShown: (worktree: Worktree) => boolean; onMenu: OpenMenu; onOpenFile: (path: string, worktree: string | null) => void;
  /** The buttons beside the changes that are not committed. */
  uncommittedActions: ReactNode;
}) {
  const { t, locale } = useShellLanguage();
  const { overview } = context;
  const [typed, setTyped] = useState(""), [text, setText] = useState("");
  useEffect(() => { const timer = window.setTimeout(() => setText(typed), typed.trim() ? searchDelay : 0); return () => window.clearTimeout(timer); }, [typed]);
  const [firstParent, setFirstParent] = useState(false), [own, setOwn] = useState(false);
  const [inspected, setInspected] = useState<Inspected | null>(null);
  const [trail, setTrail] = useState<CommitTrail>(emptyTrail);
  const [maximized, setMaximized] = useState(false);
  const [seeking, setSeeking] = useState<Readonly<{ commit: string; reference: string; label: string }> | null>(null);
  const [hints, setHints] = useState(false);
  const [shortcutsOpen, setShortcutsOpen] = useState(false);
  const list = useRef<CommitListHandle>(null), root = useRef<HTMLDivElement>(null), searchBox = useRef<HTMLInputElement>(null);
  const detailMeta = useRef<Readonly<{ id: string; parents: readonly string[]; subject: string }> | null>(null);
  const onParents = useCallback((id: string, parents: readonly string[], subject: string) => { detailMeta.current = { id, parents, subject }; }, []);

  const search = useMemo(() => parseSearch(text), [text]);
  const scope = useMemo<HistoryScope>(() => shownRef ? { kind: "ref", ...shownRef } : { kind: preferences.scope }, [shownRef, preferences.scope]);
  // What a branch has of its own: without the commits of the main branch, or for the main branch itself, nothing to leave out.
  const local = overview.branches.find(branch => branch.name === "main" || branch.name === "master")?.name ?? null;
  const main = overview.defaultBranch ?? local, mainRef = overview.defaultBranch ? remoteRef(overview.defaultBranch) : local ? headRef(local) : null;
  const isMain = !!main && (shownRef?.reference === mainRef || !!overview.defaultBranch && shownRef?.reference === headRef(splitRemoteBranch(main, overview.remotes.map(remote => remote.name)).branch));
  const base = shownRef && !isMain ? main : null;
  const query = useMemo<HistoryQuery>(() => ({ scope, firstParent, exclude: own && base ? mainRef : null, search }), [scope, firstParent, own, base, mainRef, search]);
  const history = useHistory({ api, epoch, projectId: tab.projectId, checkout, query, tips: overview.tipsRevision, visible });
  const { commits } = history;
  // What a search found is not joined by lines, and the changes that are not committed are on top of the checkout alone.
  const flat = searching(search);
  const onHead = !shownRef || shownRef.reference === headRef(overview.branch ?? "") && !overview.detached;
  const uncommitted = !flat && onHead ? git.uncommitted : null;
  const graph = useGraph(flat ? noCommits : commits, flat || !onHead ? null : overview.head, !!uncommitted, firstParent);
  const badges = useMemo(() => badgesByCommit(overview), [overview]);
  // The commits the current branch is known to have: from its last one down, as far as the history was read.
  const mine = useMemo(() => {
    const found = new Set<string>(overview.head ? [overview.head] : []);
    for (const commit of commits) if (found.has(commit.id)) for (const parent of commit.parents) found.add(parent);
    return found;
  }, [commits, overview.head]);

  const selected = !inspected ? null : inspected.kind === "commit" ? inspected.id : inspected.kind === "stash" ? inspected.stash.commit : "uncommitted";
  const shownCommit = useMemo(() => inspected?.kind === "commit" ? commits.find(commit => commit.id === inspected.id) ?? null : null, [commits, inspected]);
  const indexOf = (id: string) => { const at = commits.findIndex(commit => commit.id === id); return at < 0 ? -1 : at + (uncommitted ? 1 : 0); };
  const pick = (id: string) => {
    if (id === "uncommitted") { setInspected({ kind: "uncommitted" }); return; }
    setInspected({ kind: "commit", id });
    setTrail(current => pushTrail(current, id));
  };
  // Another checkout or project has other commits.
  const place = JSON.stringify([tab.projectId, checkout]);
  useEffect(() => { setSeeking(null); setTrail(emptyTrail); setInspected(current => current?.kind === "uncommitted" ? null : current); }, [place]);

  // The commit of a branch, brought into sight: more of the history is read until it is there, within a limit.
  function jump(commit: string, reference: string, label: string, record = true) {
    setInspected({ kind: "commit", id: commit });
    if (record) setTrail(current => pushTrail(current, commit));
    setSeeking({ commit, reference, label });
  }
  const canBack = trail.index > 0, canForward = trail.index >= 0 && trail.index < trail.items.length - 1;
  const stepHistory = (delta: -1 | 1) => {
    const moved = stepTrail(trail, delta);
    if (!moved.id) return;
    setTrail(moved.trail);
    jump(moved.id, moved.id, moved.id.slice(0, 9), false);
  };
  useEffect(() => {
    if (!seeking) return;
    const at = indexOf(seeking.commit);
    if (at >= 0) { list.current?.reveal(at, true); setSeeking(null); return; }
    if (history.status === "loading") return;
    if (history.more && commits.length < jumpLimit && !flat) { void history.loadMore(1000); return; }
    // Out of what is shown: the search, the picked branch or the limit leaves it out. Its own history starts with it.
    const { reference, label } = seeking;
    setSeeking(null);
    showToast({ message: t("{name} is not in the commits shown.", { name: label }), icon: "info-sign", timeout: 8000,
      action: { text: t("Show its history"), onClick: () => { setTyped(""); setText(""); onShownRef({ reference, label }); } } }, "git:seek");
  }, [seeking, commits, history.status, history.more]);

  const loadMore = history.loadMore;
  const nearEnd = useCallback(() => { void loadMore(); }, [loadMore]);
  const openInspector = () => { if (selected === null) return; requestAnimationFrame(() => root.current?.querySelector<HTMLElement>(".git-inspector .changes-rows[tabindex]")?.focus()); };
  const commitItems = (commit: ProjectGitHistoryCommit) => commitMenu(context, commit, mine.has(commit.id));

  function resize(event: PointerEvent<HTMLDivElement>, side: "refs" | "inspector") {
    if (event.button !== 0) return;
    event.preventDefault();
    const handle = event.currentTarget, start = side === "refs" ? event.clientX : event.clientY;
    const shown = side === "refs" ? handle.previousElementSibling : handle.nextElementSibling;
    const size = shown ? side === "refs" ? shown.getBoundingClientRect().width : shown.getBoundingClientRect().height : side === "refs" ? preferences.refsWidth : preferences.inspectorHeight;
    handle.setPointerCapture(event.pointerId);
    const moved = (value: globalThis.PointerEvent) => update(side === "refs" ? { refsWidth: refsWidth(size + value.clientX - start) } : { inspectorHeight: inspectorHeight(size - (value.clientY - start)) });
    const done = () => { handle.removeEventListener("pointermove", moved); handle.removeEventListener("pointerup", done); handle.removeEventListener("pointercancel", done); };
    handle.addEventListener("pointermove", moved); handle.addEventListener("pointerup", done); handle.addEventListener("pointercancel", done);
  }
  function close() { setInspected(null); setMaximized(false); requestAnimationFrame(() => list.current?.focus()); }
  // Maximizing hides the commit list (`display: none`), which drops focus to `document.body` on some browsers unless focus moves into the inspector.
  const toggleMaximize = useCallback(() => {
    setMaximized(value => {
      const next = !value;
      requestAnimationFrame(() => {
        if (next) root.current?.querySelector<HTMLElement>(".git-inspector .changes-rows[tabindex], .git-inspector-bar button")?.focus({ preventScroll: true });
        else list.current?.focus();
      });
      return next;
    });
  }, []);
  function keyDown(event: KeyboardEvent<HTMLElement>) {
    if (event.defaultPrevented || event.nativeEvent.isComposing || modalDialogOpen()) return;
    const target = event.target instanceof HTMLElement ? event.target : null;
    const typing = !!target?.closest("input, textarea, select, [contenteditable=true], .monaco-editor");
    const inMenu = !!target?.closest('[role="menu"]');
    const inFind = !!target?.closest("input, select, [contenteditable=true], .find-widget");
    if (event.key === "/" && !event.shiftKey && !typing && !inMenu && !event.ctrlKey && !event.metaKey && !event.altKey
      || event.key.toLowerCase() === "f" && (event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && !target?.closest(".monaco-editor")) {
      event.preventDefault(); event.stopPropagation();
      searchBox.current?.focus(); searchBox.current?.select();
      return;
    }
    if (event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey && !inFind && !inMenu && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
      event.preventDefault(); event.stopPropagation();
      stepHistory(event.key === "ArrowLeft" ? -1 : 1);
      return;
    }
    if (event.key === "Escape") {
      if (shortcutsOpen) { event.preventDefault(); event.stopPropagation(); setShortcutsOpen(false); return; }
      if (!typing && inspected) { event.preventDefault(); event.stopPropagation(); if (maximized) toggleMaximize(); else close(); return; }
    }
    if (typing || inMenu || event.ctrlKey || event.metaKey || event.altKey) return;
    if (event.key === "?" || event.key === "/" && event.shiftKey) { event.preventDefault(); event.stopPropagation(); setShortcutsOpen(open => !open); return; }
    if (event.key === "[") { event.preventDefault(); event.stopPropagation(); stepHistory(-1); return; }
    if (event.key === "]") { event.preventDefault(); event.stopPropagation(); stepHistory(1); return; }
    if (event.key.toLowerCase() === "p" && inspected?.kind === "commit") {
      const parents = shownCommit?.parents ?? (detailMeta.current?.id === inspected.id ? detailMeta.current.parents : []);
      const parent = parents[event.shiftKey ? 1 : 0];
      if (parent) { event.preventDefault(); event.stopPropagation(); jump(parent, parent, parent.slice(0, 9)); }
      return;
    }
    if (event.key === "h" && !event.shiftKey && overview.head) {
      event.preventDefault(); event.stopPropagation();
      const reference = overview.branch && !overview.detached ? headRef(overview.branch) : overview.head;
      jump(overview.head, reference, currentName(overview));
      return;
    }
    if (event.key === "u" && !event.shiftKey && uncommitted) {
      event.preventDefault(); event.stopPropagation();
      pick("uncommitted"); list.current?.reveal(0);
      return;
    }
    if ((event.key === "j" || event.key === "k") && !event.shiftKey && !target?.closest(".git-refs-tree")) {
      const first = uncommitted ? 1 : 0, count = commits.length + first;
      if (!count) return;
      event.preventDefault(); event.stopPropagation();
      const current = selected === null ? -1 : selected === "uncommitted" ? uncommitted ? 0 : -1 : indexOf(selected);
      const next = event.key === "j" ? current + 1 : current < 0 ? 0 : current - 1;
      const at = Math.min(count - 1, Math.max(0, next));
      pick(at < first ? "uncommitted" : commits[at - first].id);
      list.current?.reveal(at);
      return;
    }
    if (event.key.toLowerCase() === "c" && inspected?.kind === "commit") {
      event.preventDefault(); event.stopPropagation();
      if (event.shiftKey) {
        const subject = shownCommit?.subject ?? (detailMeta.current?.id === inspected.id ? detailMeta.current.subject : "");
        if (subject) context.copy(subject, t("Copied {text}", { text: subject }));
      } else {
        context.copy(inspected.id, t("Copied {text}", { text: shownCommit?.shortId ?? inspected.id.slice(0, 9) }));
      }
      return;
    }
    if (event.key === "b" && !event.shiftKey) { event.preventDefault(); event.stopPropagation(); onToggleRefs(); return; }
    if (event.key === "m" && !event.shiftKey && inspected) { event.preventDefault(); event.stopPropagation(); toggleMaximize(); return; }
    if (event.key === "r" && !event.shiftKey && epoch) { event.preventDefault(); event.stopPropagation(); void git.refresh(true); return; }
    if (event.key === "f" && !event.shiftKey && overview.remotes.length > 0 && !git.running) {
      event.preventDefault(); event.stopPropagation();
      context.perform({ action: "fetch", prune: false }, t("Fetching…"), t("Fetched"));
    }
  }

  const number = commits.length.toLocaleString(formatLocale(locale));
  const loading = history.status === "loading", failed = !loading && history.status !== "ok";
  const footer = <div className="git-list-footer" role="status">
    {loading ? <><ActivitySpinner size={14} /><span>{t(flat ? "Searching…" : "Loading…")}</span></>
      : failed ? <><AppIcon name="error" size={14} /><span>{t(gitStatusText(history.status))}</span><Button size="small" variant="minimal" onClick={history.retry}>{t("Retry")}</Button></>
      : !commits.length ? <span>{t(flat ? "No commit matches the search." : own && base ? "The branch has no commit of its own." : "The repository has no commit yet.")}</span>
      : history.more ? <Button size="small" variant="minimal" onClick={() => void history.loadMore()}>{t("Load more")}</Button>
      : <span>{t(flat ? commits.length === 1 ? "{count} commit found" : "{count} commits found" : commits.length === 1 ? "{count} commit" : "{count} commits", { count: number })}</span>}
  </div>;
  const insert = (field: string) => { setTyped(value => `${value.trim() ? `${value.trim()} ` : ""}${field}:`); searchBox.current?.focus(); };
  const shortcuts = <div className="git-shortcuts" role="dialog" aria-label={t("Keyboard shortcuts")}>
    <h4>{t("Keyboard shortcuts")}</h4>
    <dl>
      <dt><kbd>↑</kbd> <kbd>↓</kbd> / <kbd>j</kbd> <kbd>k</kbd></dt><dd>{t("Move through the commits")}</dd>
      <dt><kbd>p</kbd></dt><dd>{t("Go to parent commit")}</dd>
      <dt><kbd>Shift+P</kbd></dt><dd>{t("Second parent of a merge")}</dd>
      <dt><kbd>[</kbd> <kbd>]</kbd></dt><dd>{t("Back or forward")}</dd>
      <dt><kbd>h</kbd></dt><dd>{t("Jump to HEAD")}</dd>
      <dt><kbd>u</kbd></dt><dd>{t("Show uncommitted changes")}</dd>
      <dt><kbd>/</kbd></dt><dd>{t("Search the commits")}</dd>
      <dt><kbd>c</kbd> / <kbd>Shift+C</kbd></dt><dd>{t("Copy hash or subject")}</dd>
      <dt><kbd>b</kbd></dt><dd>{t("Toggle the sidebar")}</dd>
      <dt><kbd>m</kbd></dt><dd>{t("Expand or restore the commit")}</dd>
      <dt><kbd>r</kbd> / <kbd>f</kbd></dt><dd>{`${t("Refresh")} / ${t("Fetch")}`}</dd>
      <dt><kbd>1</kbd> <kbd>2</kbd></dt><dd>{t("Switch Changes and History")}</dd>
      <dt><kbd>Esc</kbd></dt><dd>{t("Close")}</dd>
    </dl>
  </div>;

  return <div ref={root} className="git-history" data-maximized={maximized && inspected ? true : undefined} onKeyDown={keyDown}>
    {refsShown && onRefsClose && <div className="git-side-backdrop" onClick={onRefsClose} />}
    {refsShown && <><aside className="git-side" data-over={!!onRefsClose || undefined} onKeyDown={event => { if (event.key === "Escape" && onRefsClose) { event.preventDefault(); event.stopPropagation(); onRefsClose(); list.current?.focus(); } }} style={{ width: preferences.refsWidth }} aria-label={t("Repository")}>
      <RefsSidebar context={context} preferences={preferences} update={update} checkout={isShown} selected={selected} shownRef={shownRef?.reference ?? null} onJump={(commit, reference, label) => { onRefsClose?.(); jump(commit, reference, label); }}
        onStash={(stash: ProjectGitStash) => { onRefsClose?.(); setInspected({ kind: "stash", stash }); }} onMenu={onMenu} /></aside>
      <div className="changes-splitter git-side-splitter" role="separator" aria-orientation="vertical" aria-label={t("Resize the sidebar")} onPointerDown={event => resize(event, "refs")} onDoubleClick={() => update({ refsWidth: 240 })} /></>}
    <div className="git-main">
      <div className="git-bar">
        <ButtonGroup className="git-scope">
          <Button size="small" variant="minimal" active={!shownRef && preferences.scope === "all"} aria-pressed={!shownRef && preferences.scope === "all"} onClick={() => { onShownRef(null); update({ scope: "all" }); }}>{t("All branches")}</Button>
          <Button size="small" variant="minimal" active={!shownRef && preferences.scope === "head"} aria-pressed={!shownRef && preferences.scope === "head"} title={t("Only {branch}", { branch: currentName(overview) })} onClick={() => { onShownRef(null); update({ scope: "head" }); }}>{t("Current branch")}</Button>
        </ButtonGroup>
        {shownRef && <span className="git-only" title={t("Only the history of {name}", { name: shownRef.label })}><AppIcon name="filter" size={12} /><span>{shownRef.label}</span>
          <button type="button" aria-label={t("Show all branches again")} title={t("Show all branches again")} onClick={() => onShownRef(null)}><AppIcon name="close" size={12} /></button></span>}
        {base && <Button size="small" variant="minimal" className="git-toggle" active={own} aria-pressed={own} title={t("Only the commits that {branch} does not have", { branch: base })} onClick={() => setOwn(!own)}>{t("Not in {branch}", { branch: base })}</Button>}
        <Button size="small" variant="minimal" className="git-toggle" active={firstParent} aria-pressed={firstParent} title={t("Follow only the first parent of merges: what happened on the branch itself")} icon={<AppIcon name="commit" size={14} />} onClick={() => setFirstParent(!firstParent)}><span className="git-label">{t("First parent")}</span></Button>
        <div className="git-search" onFocus={() => setHints(true)} onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) setHints(false); }}>
          <InputGroup inputRef={searchBox} size="small" type="search" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} placeholder={t("Search the commits")} aria-label={t("Search the commits")} title={`${t("Search the commits")} (/)`} spellCheck={false}
            value={typed} onValueChange={setTyped} rightElement={typed ? <Button variant="minimal" size="small" icon={<AppIcon name="close" size={13} />} aria-label={t("Clear the search")} title={t("Clear the search")} onClick={() => { setTyped(""); searchBox.current?.focus(); }} /> : undefined}
            onKeyDown={event => {
              if (event.key === "Escape") { event.preventDefault(); event.stopPropagation(); if (typed) setTyped(""); else list.current?.focus(); }
              else if (event.key === "ArrowDown" || event.key === "Enter") { event.preventDefault(); setText(typed); list.current?.focus(); if (commits.length && !inspected) pick(commits[0].id); }
            }} />
          {hints && !typed.trim() && <div className="git-search-hints"><p>{t("Words of the message, or the first digits of a hash. Add:")}</p>
            <button type="button" onClick={() => insert("author")}><code>author:</code><span>{t("who wrote it")}</span></button><button type="button" onClick={() => insert("path")}><code>path:</code><span>{t("a file or folder it changed")}</span></button></div>}
        </div>
        <PopoverNext isOpen={shortcutsOpen} onInteraction={setShortcutsOpen} placement="bottom-end" content={shortcuts}>
          <Button size="small" variant="minimal" className="git-help-btn" icon={<AppIcon name="help" size={14} />} aria-label={t("Keyboard shortcuts")} title={`${t("Keyboard shortcuts")} (?)`} />
        </PopoverNext>
      </div>
      <CommitList commits={commits} rows={flat ? null : graph} uncommitted={uncommitted} badges={badges} head={overview.head} selected={selected} onSelect={pick} onOpen={openInspector} onNearEnd={nearEnd} footer={footer} handle={list}
        onMenu={(commit, at, anchor) => onMenu(commitItems(commit), commit.shortId, at, anchor)} />
      {inspected && <>
        <div className="changes-history-splitter git-inspector-splitter" role="separator" aria-orientation="horizontal" aria-label={t("Resize the commit")} onPointerDown={event => resize(event, "inspector")} onDoubleClick={() => update({ inspectorHeight: 340 })} />
        <div className="git-inspector-place" style={{ height: preferences.inspectorHeight }}>
          <CommitInspector inspected={inspected} api={api} epoch={epoch} tab={tab} projectName={projectName} checkout={checkout} commit={shownCommit} badges={inspected.kind === "commit" ? badges.get(inspected.id) ?? [] : []} visible={visible} maximized={maximized} refreshKey={git.done}
            actions={inspected.kind === "uncommitted" ? uncommittedActions : undefined} canBack={canBack} canForward={canForward} onBack={() => stepHistory(-1)} onForward={() => stepHistory(1)} onParents={onParents}
            onMaximize={toggleMaximize} onClose={close} onParent={id => inspected.kind === "stash" ? setInspected({ kind: "commit", id }) : jump(id, id, id.slice(0, 9))}
            onMenu={inspected.kind === "commit" ? (commit, at, anchor) => onMenu(commitItems(commit), commit.shortId, at, anchor)
              : null} onOpenFile={onOpenFile} />
        </div></>}
    </div>
  </div>;
}
