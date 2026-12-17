import { Button, Callout, Checkbox, Tag } from "@blueprintjs/core";
import { useEffect, useRef, useState } from "react";
import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { ConfirmPopover } from "../ConfirmPopover";
import { MachineChip } from "../explorer/ExplorerSessions";
import { plainTitle } from "../sessionTitle";
import { useShellLanguage } from "../shellLanguage";
import { SpaceIcon } from "../spaces/SpaceViews";
import { sessionHome, type Space } from "../spaces/spaces";
import { stopSubAgentsFailureMessage, type StopSubAgentsResult } from "../stopSubAgents";
import { DeletedWorktreesChoice } from "../worktrees/DeletedWorktreesChoice";
import { deletedSessionsWorktrees, type DeletedWorktree } from "../worktrees/worktrees";
import { remoteChildren, sessionTreeFailureMessages, treeDeletable, treeSessions, type SessionChildren, type SessionChildrenRead, type SessionTreeDeletion } from "./sessionChildren";

/**
 * The sessions below a session, wherever they are: in other projects, in the chats, in other spaces. A row opens its
 * session. Delete removes one session and never a session that others come from: the window says so, and offers to
 * delete the session with all of them, asked about on its own. The worktrees they work in are kept, unless the question
 * is told to remove them too.
 */
export function SessionChildrenDialog({ title, deleting, read, activityKey, projects, sessions, spaces, canDelete, checkWorktrees, onOpen, onDelete, onStopSubAgents, onClose }: {
  /** The title of the session, shown until the host has read it. */
  title: string;
  /** The window comes from Delete: the session was not deleted because of its children. */
  deleting: boolean;
  read: () => Promise<SessionChildrenRead>;
  /** Reread this tree when its live activity changes, including while confirming a stop. */
  activityKey?: string;
  projects: readonly WorkspaceProject[];
  /** The sessions the window knows: a worktree one of them works in, outside the tree, is not removed with it. */
  sessions: readonly WorkspaceSession[];
  spaces: readonly Space[];
  /** The host can delete sessions now. */
  canDelete: boolean;
  /**
   * Asks the host who works in the worktrees of the tree, `deleted` the sessions the deletion deletes: it knows of
   * sessions the window does not list. Without it, or when it fails, the question says what the window found.
   */
  checkWorktrees?: (worktrees: readonly DeletedWorktree[], deleted: readonly string[]) => Promise<readonly DeletedWorktree[]>;
  onOpen: (session: WorkspaceSession) => void;
  /** Deletes the tree, then removes the worktrees given, those the sessions that were deleted leave. */
  onDelete: (tree: SessionChildren, worktrees: readonly DeletedWorktree[]) => Promise<SessionTreeDeletion>;
  /** Stops all active child sessions (and optionally the root session when `includeRoot` is true). */
  onStopSubAgents?: (includeRoot: boolean) => Promise<StopSubAgentsResult>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [tree, setTree] = useState<SessionChildren | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [confirming, setConfirming] = useState(false);
  const [stoppingConfirm, setStoppingConfirm] = useState(false);
  const [stopRootToo, setStopRootToo] = useState(false);
  const [stoppingBusy, setStoppingBusy] = useState(false);
  const [stopError, setStopError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [removingWorktrees, setRemovingWorktrees] = useState(false);
  // The worktrees as the host checked them for the question that is open; null while it checks, or without a check.
  const [checked, setChecked] = useState<readonly DeletedWorktree[] | null>(null);
  const [checking, setChecking] = useState(false);
  const checks = useRef(0);
  const [message, setMessage] = useState<string | null>(null);
  const reads = useRef(0);
  const alive = useRef(true);
  const readLatest = useRef(read); readLatest.current = read;
  async function load() {
    const sequence = ++reads.current;
    setLoading(true);
    const result = await readLatest.current();
    if (!alive.current || sequence !== reads.current) return;
    setLoading(false);
    if (result.kind === "read") {
      setTree(result.value);
      setError(null);
      if (!result.value.rootAtWork) setStopRootToo(false);
      if (!result.value.activeChildCount) setStoppingConfirm(false);
    } else {
      setStoppingConfirm(false);
      setError(t(result.code === "session_missing" ? "This session no longer exists." : "The child sessions could not be read."));
    }
  }
  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);
  // Never replace the tree the user is about to delete underneath the deletion confirmation.
  useEffect(() => {
    if (!confirming && !busy && !stoppingBusy) void load();
  }, [activityKey]);

  async function ask() {
    if (!tree) return;
    setRemovingWorktrees(false);
    setChecked(null);
    setConfirming(true);
    if (!checkWorktrees || found.length === 0) return;
    const sequence = ++checks.current;
    setChecking(true);
    const result = await checkWorktrees(found, [tree.root.id, ...tree.descendantIds]).catch(() => null);
    if (!alive.current || sequence !== checks.current) return;
    setChecking(false);
    if (result) setChecked(result);
  }

  async function remove() {
    if (!tree || busy) return;
    setBusy(true);
    setMessage(null);
    const result = await onDelete(tree, removingWorktrees ? worktrees.filter(worktree => !worktree.shared) : []);
    if (!alive.current) return;
    setBusy(false);
    setConfirming(false);
    if (result.kind === "deleted") { onClose(); return; }
    const name = result.remote ? titles.get(result.blocking ?? "") : undefined;
    setMessage(sessionTreeFailureMessages(result).map((key, index, messages) =>
      name && index === messages.length - 1 ? `${name}: ${t(key)}` : t(key)).join(" "));
    if (result.code !== "stale_epoch" && (result.code !== "busy" || result.deleted.length > 0)) void load();
  }

  // A reread of the tree in flight does not hold the stop: the host stops what is active when it is asked.
  async function stopAll() {
    if (!tree || !onStopSubAgents || stoppingBusy || !stopCount) return;
    setStoppingBusy(true);
    setStopError(null);
    setMessage(null);
    const result = await onStopSubAgents(tree.rootAtWork && stopRootToo);
    if (!alive.current) return;
    setStoppingBusy(false);
    if (result.kind === "stopped") {
      setStoppingConfirm(false);
      void load();
      return;
    }
    setStopError(t(stopSubAgentsFailureMessage(result.code)));
  }

  const root = tree?.root;
  const stopCount = tree?.activeChildCount ?? 0;
  const deletable = !!tree && canDelete && treeDeletable(tree) && !busy && !stoppingBusy && !loading;
  const found = tree ? deletedSessionsWorktrees(sessions, treeSessions(tree, sessions)) : [];
  const worktrees = checked ?? found;
  const projectName = (id: string) => projects.find(project => project.id === id)?.name ?? t("Project");
  function where(session: WorkspaceSession) {
    const project = session.scopeKind === "project" ? projects.find(value => value.id === session.projectId) : undefined;
    const home = spaces.length > 1 ? sessionHome(spaces, { spaceId: session.spaceId, projectId: session.scopeKind === "project" ? session.projectId : null }) : null;
    return <span className="session-children-where">
      <span className="session-children-scope">{session.scopeKind === "project" ? project?.name ?? t("Project") : t("Chat")}</span>
      {home && <span className="session-children-space" title={home.name}><SpaceIcon space={home} size={12} />{home.name}</span>}
    </span>;
  }
  function row(session: WorkspaceSession, depth: number, working: boolean, parent: string | null) {
    const name = plainTitle(session.title);
    return <li key={session.id} className={depth === 0 ? "session-children-root" : undefined}>
      <button type="button" className="session-children-row" style={{ paddingInlineStart: 10 + depth * 18 }} title={name}
        aria-label={parent ? t("{title}, child of {parent}", { title: name, parent }) : name} onClick={() => onOpen(session)}>
        <span className="reference-icon"><AppIcon name={session.scopeKind === "project" ? "folder" : "chat"} size={14} /></span>
        <span className="session-children-title">{name}</span>
        {session.machineId && <MachineChip session={session} />}
        {working && <Tag minimal round intent="primary" className="session-children-work">{t("At work")}</Tag>}
        {where(session)}
      </button>
    </li>;
  }
  const titles = new Map(tree ? [[tree.root.id, plainTitle(tree.root.title)], ...tree.children.map(child => [child.session.id, plainTitle(child.session.title)] as const)] : []);

  return <AppWindow storageKey="codealta.desktop.window.session-children.v1" className="session-children-dialog" titleId="session-children-title"
    title={<><AppIcon name="tree" size={14} /> {t("Child sessions of {title}", { title: root ? plainTitle(root.title) : title })}</>}
    preferredSize={viewport => ({ width: Math.min(640, viewport.width - 40), height: Math.min(480, viewport.height - 40) })} minimumSize={{ width: 380, height: 260 }}
    keepOnOutsidePress={confirming || stoppingConfirm || busy || stoppingBusy}
    onClose={onClose} closeLabel={t("Close")} onCancel={event => { event.preventDefault(); if (!confirming && !stoppingConfirm) onClose(); }}
    onKeyDown={event => event.stopPropagation()}
    onOpened={() => document.getElementById("session-children-list")?.querySelector<HTMLButtonElement>("button")?.focus()}
    headerActions={<span className="reference-status" role="status">{(loading || busy || stoppingBusy) && <ActivitySpinner size={12} />}
      {tree && <span>{t("{direct} direct · {total} in all", { direct: tree.direct, total: tree.total })}</span>}</span>}>
    {deleting
      ? <Callout className="session-children-note" intent="warning" compact icon={null}>{t("Delete removes this session only, and not while it has child sessions: they would lose their parent. Delete it with all of them, or delete them first.")}</Callout>
      : <p className="session-children-note bp6-text-muted">{t("Delete removes one session only, and not while it has child sessions.")}</p>}
    {error && <p className="reference-empty" role="alert">{error}</p>}
    {tree && <ul id="session-children-list" className="reference-list session-children-list" aria-label={t("Child sessions")}>
      {row(tree.root, 0, tree.rootAtWork, null)}
      {tree.children.map(child => row(child.session, child.depth, child.atWork, titles.get(child.parentSessionId) ?? null))}
      {tree.total === 0 && <li className="reference-empty" role="status">{t("No child sessions.")}</li>}
    </ul>}
    <footer className="session-children-footer">
      <span className="session-children-status" role="status">
        {message ?? (tree?.rootAtWork || stopCount > 0 ? t("Wait for the sessions at work to finish.")
          : tree?.truncated ? t("Only the first {count} are shown.", { count: tree.children.length }) : "")}
      </span>
      <span className="session-children-actions">
        {tree && stopCount > 0 && onStopSubAgents && !error && !tree.root.machineId && <span className="session-children-stop">
          <Button intent="danger" variant="outlined" size="small" icon={<AppIcon name="stop" size={12} fill="currentColor" />}
            text={stopCount === 1 ? t("Stop sub-agent…") : t("Stop all sub-agents…")}
            disabled={busy || stoppingBusy} onClick={() => { setStopRootToo(tree.rootAtWork); setStopError(null); setStoppingConfirm(true); }} />
          {stoppingConfirm && <ConfirmPopover always intent="danger" placement="top-end" busy={stoppingBusy} error={stopError}
            title={stopCount === 1 ? t("Stop 1 sub-agent?") : t("Stop {count} sub-agents?", { count: stopCount })}
            subject={plainTitle(tree.root.title)}
            confirmLabel={stopCount === 1 && !(tree.rootAtWork && stopRootToo) ? t("Stop") : t("Stop all")}
            detail={stopCount === 1 ? t("Stops this active sub-agent and clears its queued prompts.") : t("Stops all active sub-agents and clears their queued prompts.")}
            onConfirm={() => void stopAll()} onCancel={() => { setStopError(null); setStoppingConfirm(false); }}>
            {tree.rootAtWork && <Checkbox checked={stopRootToo} disabled={stoppingBusy} label={t("Also stop this session")} onChange={event => setStopRootToo(event.currentTarget.checked)} />}
          </ConfirmPopover>}
        </span>}
        {tree && tree.total > 0 && <span className="session-children-delete">
          <Button intent="danger" variant="outlined" size="small" icon={<AppIcon name="trash" size={14} />} text={t("Delete with all child sessions…")}
            disabled={!deletable} onClick={() => void ask()} />
          {confirming && <ConfirmPopover always intent="danger" busy={busy} title={t("Delete {count} sessions?", { count: tree.total + 1 })}
            subject={plainTitle(tree.root.title)} confirmLabel={t("Delete all")}
            detail={(tree.total === 1 ? t("This session and the session below it are deleted with their history. Projects and their files are kept.")
              : t("This session and the {count} sessions below it are deleted with their history. Projects and their files are kept.", { count: tree.total }))
              + (remoteChildren(tree).length > 0 ? " " + t("Other machines are asked first. Older versions keep their sessions. A refusal does not restore sessions already deleted.") : "")}
            onConfirm={() => void remove()} onCancel={() => { checks.current++; setChecking(false); setConfirming(false); }}>
            <DeletedWorktreesChoice worktrees={worktrees} checking={checking} removing={removingWorktrees} setRemoving={setRemovingWorktrees}
              busy={busy} projectName={projectName} />
          </ConfirmPopover>}
        </span>}
      </span>
    </footer>
  </AppWindow>;
}
