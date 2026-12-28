import { useEffect, useState, type ReactNode } from "react";
import { Button, PopoverNext } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useProjectGit, type ProjectGitRead } from "../ProjectContext";
import { useShellLanguage } from "../shellLanguage";
import { ExternalEditorIcon, openInFileManagerKey, useExternalOpener, type ExternalTarget } from "../externalEditors/externalEditors";
import { QuickGitActions, type QuickGitApi } from "../git/QuickGitActions";
import { BranchSwitcher, type BranchApi } from "../worktrees/BranchSwitcher";
import { WorkPlaceChoice, type WorkPlaceApi, type WorkPlaceOpenRequest, type WorkPlaceSession } from "../worktrees/WorkPlaceChoice";
import { SessionFolderChoice } from "../worktrees/SessionFolderChoice";
import type { FolderSwitchResult, FolderTarget } from "../worktrees/sessionFolder";
import type { WorkPlace, Worktree } from "../worktrees/worktrees";
import { worktrees as worktreesApi } from "#neoastra";
import { formatLocale } from "../localization";
import { commandDefinitions, commandKeys } from "../commandRegistry";

// The key of the View Changes command on this platform, as the help lists it: it presses the changes of the chip in front.
const changesKey = () => commandKeys(commandDefinitions.find(command => command.id === "viewChanges")!)[0];

/**
 * Where the session works, above its prompt: the project, the worktree or the branch, the lines changed against HEAD
 * (a button that opens the changes), and buttons that open the code editor and a terminal there. The project and the
 * branch open the Workspace popover: project, worktree, branch (which can be switched, fetched and pulled), changes, path with a copy
 * button and the ways to the external editor and the file manager, and the ways to the changes, the history, the code editor, a
 * terminal and a pull request. A session in a worktree shows it in the tone of worktrees. Before a session exists, a part of
 * the chip of its own says where it will work, the folder of the project or a new worktree, and changes it. A session
 * that exists can be sent to work elsewhere in the repository from the popover: another worktree, a new one, or the
 * folder of the project; and one that works in a worktree leads to the prompt of another session beside it, there.
 */
export function WorkspaceChip({ epoch, project, sessionId = null, read, refreshKey, worktree = null, place, folderSwitch, onNewSession, onWorktreeGone, onShowChanges, onShowHistory, onOpenEditor, onOpenTerminal, onOpenArtifact, branches, git, pullRequest }: {
  epoch: string | null; project: Readonly<{ id: string; name: string; path: string; repositoryName?: string | null; subPath?: string | null }>; read: ProjectGitRead; refreshKey?: unknown;
  /** The session the chip is about; null before it exists. The external editor and the file manager open the folder it works in. */
  sessionId?: string | null;
  /** The git worktree the session works in, as the session records it; null for the folder of the project. */
  worktree?: Readonly<{ path: string; name: string; missing: boolean }> | null;
  /** Before a session exists: where it will work, and how that is changed. */
  place?: Readonly<{ value: WorkPlace; onChange: (place: WorkPlace) => void; onOpenSettings?: () => void; api?: WorkPlaceApi;
    /** Whether the session can run in the cloud. */
    cloud?: boolean;
    /** Opens the choice, as a press on it does. */
    openRequest?: WorkPlaceOpenRequest | null;
    /** The branch of the worktree git makes ahead for the session: not one to join. */
    madeAhead?: string | null;
    /** The session a worktree is known by, and what shows it. */
    sessionOf?: (worktree: Worktree) => WorkPlaceSession | null; onOpenSession?: (sessionId: string) => void }>;
  /** Shows the prompt of another session that works in the worktree of this one, beside it. */
  onNewSession?: () => void;
  /** Once a session exists: how it is sent to work elsewhere in the repository; without it, it stays where it is. */
  folderSwitch?: Readonly<{ running: boolean; onSwitch: (target: FolderTarget) => Promise<FolderSwitchResult>; api?: WorkPlaceApi }>;
  onWorktreeGone?: () => void;
  /** Opens the changes of the folder; without it the counts are only shown. */
  onShowChanges?: () => void;
  /** Opens the history, the branches and the remotes of the repository. */
  onShowHistory?: () => void;
  /** Opens the code editor on the folder: the worktree of the session, or the project. */
  onOpenEditor?: () => void;
  /** Opens a terminal in the folder. */
  onOpenTerminal?: () => void;
  /** Opens or restores the linked artifact tab beside this artifact session; absent for regular coding sessions. */
  onOpenArtifact?: () => void;
  /** Lets the branch be changed; false where the window cannot change it. */
  branches?: boolean | BranchApi;
  /** What fetches and pulls beside the branch, where the branch can be changed; the host when it is not given. */
  git?: QuickGitApi;
  /** What asks the session for a pull request; shown where there is a repository. */
  pullRequest?: ReactNode;
}) {
  const { t, locale } = useShellLanguage();
  // Before a session exists, the branch and the changes are those of the worktree it joins, when one that exists was chosen.
  // The external editor and the file manager open the folder of a project or of a session: they are not offered for it.
  const joined = place?.value.existing?.folder ?? null;
  const { folder, view, element, switched } = useProjectGit(epoch, project.id, worktree ?? (joined ? { path: joined, missing: false } : null), read, refreshKey, onWorktreeGone);
  // The popover opens below the part that was pressed: the project, or the worktree or the branch.
  const [open, setOpen] = useState<"project" | "place" | null>(null);
  const [copied, setCopied] = useState<boolean | null>(null);
  // The popover shows the choice of another folder for the session, instead of its ways out.
  const [changing, setChanging] = useState(false);
  useEffect(() => { if (open === null) setChanging(false); }, [open]);
  // The editor the user chose and the file manager, beside the path: asked for when the popover opens.
  const external = useExternalOpener(open !== null);
  const openExternal = (target: ExternalTarget) => { setOpen(null); void external.opener?.openFolder(target, project.id, sessionId); };
  useEffect(() => { if (copied === null) return; const timer = setTimeout(() => setCopied(null), 1600); return () => clearTimeout(timer); }, [copied]);
  const changes = view?.changes && (view.changes.insertions > 0 || view.changes.deletions > 0 || view.changes.files > 0) ? view.changes : null;
  const counts = changes && <span className="workspace-chip-counts"><span data-change="added">+{changes.insertions.toLocaleString(formatLocale(locale))}</span>
    <span data-change="removed">−{changes.deletions.toLocaleString(formatLocale(locale))}</span></span>;
  const path = folder ?? project.path;
  const branchTitle = view?.branch ? t(view.detached ? "Detached at {branch}" : "Branch {branch}", { branch: view.branch }) : null;
  // A session in a worktree says so in words: the worktree, the project it belongs to, and its branch.
  const about = worktree && (worktree.missing ? t("The folder of this worktree is gone: the session continues in the folder of the project.")
    : t("Works in the worktree {name} of {project}", { name: worktree.name, project: project.name }));
  const place2 = worktree
    ? { icon: "worktree" as const, name: worktree.name, label: about!, title: [about, branchTitle].filter(Boolean).join("\n") }
    : view?.branch ? { icon: "branch" as const, name: view.branch, label: view.branch, title: branchTitle! }
    : null;
  // Before a session exists, where it will work is a part of its own: a worktree needs a repository, and one that was chosen stays shown.
  const workPlace = place && epoch && (view?.branch || place.value.worktree || place.value.cloud) && <WorkPlaceChoice chip epoch={epoch} projectId={project.id} branch={view?.branch ?? null}
    place={place.value} onPlace={place.onChange} onOpenSettings={place.onOpenSettings} api={place.api} cloud={place.cloud} openRequest={place.openRequest} madeAhead={place.madeAhead} sessionOf={place.sessionOf} onOpenSession={place.onOpenSession} />;
  const branchLabel = view && <><AppIcon name="branch" size={14} /><span>{view.branch}</span><AppIcon name="chevronDown" size={13} /></>;
  const popover = <div className="workspace-popover" role="group" aria-label={t("Workspace")}>
    <header><AppIcon name="folder" size={16} /><strong>{t("Workspace")}</strong></header>
    <dl>
      {project.repositoryName && <><dt>{t("Repository")}</dt><dd><strong>{project.repositoryName}</strong>{project.subPath && <code>{project.subPath}</code>}</dd></>}
      <dt>{t("Project")}</dt><dd><strong>{project.name}</strong></dd>
      {worktree && <><dt>{t("Worktree")}</dt><dd data-missing={worktree.missing || undefined}><AppIcon name="worktree" size={14} /><span>{worktree.name}</span>
        {worktree.missing && <small>{t("removed")}</small>}</dd></>}
      {view?.branch && <><dt>{t("Branch")}</dt><dd>{branches && epoch
        ? <BranchSwitcher epoch={epoch} projectId={project.id} worktree={folder} className="workspace-branch" placement="bottom-start"
          title={t("Switch branch")} api={branches === true ? undefined : branches} onSwitched={switched}>{branchLabel}</BranchSwitcher>
        : <span className="workspace-branch"><AppIcon name="branch" size={14} /><span>{view.branch}</span></span>}
        {branches && epoch && !view.detached && <QuickGitActions epoch={epoch} projectId={project.id} checkout={folder} branch={view.branch} onChanged={switched} api={git} />}</dd></>}
      {view && <><dt>{t("Changes")}</dt><dd>{changes ? <>{counts}<small>{t("{files} changed file(s) against HEAD", { files: changes.files })}</small></> : <small>{t("No changes")}</small>}</dd></>}
      <dt>{t("Path")}</dt><dd className="workspace-path"><code title={path}>{path}</code>
        <Button variant="minimal" size="small" icon={<AppIcon name={copied ? "check" : "copy"} size={14} />} aria-label={t("Copy the path")} title={t("Copy the path")}
          onClick={() => void navigator.clipboard.writeText(path).then(() => setCopied(true), () => setCopied(false))} />
        {external.opener && external.editor && !joined && <Button variant="minimal" size="small" icon={<ExternalEditorIcon id={external.editor.id} size={14} />}
          aria-label={t("Open in {editor}", { editor: external.editor.name })} title={t("Open in {editor}", { editor: external.editor.name })} onClick={() => openExternal("editor")} />}
        {external.opener && external.platform && !joined && <Button variant="minimal" size="small" icon={<AppIcon name="folder" size={14} />}
          aria-label={t(openInFileManagerKey(external.platform))} title={t(openInFileManagerKey(external.platform))} onClick={() => openExternal("explorer")} />}</dd>
    </dl>
    {changing && folderSwitch && epoch && <SessionFolderChoice epoch={epoch} projectId={project.id} current={worktree?.path ?? null}
      branch={view?.branch ?? null} running={folderSwitch.running} api={folderSwitch.api ?? worktreesApi} onSwitch={folderSwitch.onSwitch} onClose={() => setChanging(false)}
      // Once the session works elsewhere the popover closes: what is typed next goes to the prompt.
      onSwitched={() => { setChanging(false); setOpen(null); }} />}
    {/* The ways out of the popover, the work first (changes, pull request), then the folder (code editor, terminal). */}
    {!changing && (onShowChanges || onOpenEditor || onOpenTerminal || onNewSession || (view?.branch && pullRequest) || (view?.branch && folderSwitch && epoch)) && <footer>
      {onShowChanges && <Button size="small" icon={<AppIcon name="changes" size={14} />} onClick={() => { setOpen(null); onShowChanges(); }}>{t("View changes")}</Button>}
      {onShowHistory && view?.branch && <Button size="small" icon={<AppIcon name="history" size={14} />} onClick={() => { setOpen(null); onShowHistory(); }}>{t("View history")}</Button>}
      {view?.branch && pullRequest}
      {onOpenEditor && <Button size="small" icon={<AppIcon name="code" size={14} />} onClick={() => { setOpen(null); onOpenEditor(); }}>{t("Open editor")}</Button>}
      {onOpenTerminal && <Button size="small" icon={<AppIcon name="terminal" size={14} />} onClick={() => { setOpen(null); onOpenTerminal(); }}>{t("Open terminal")}</Button>}
      {/* Elsewhere in the repository: a session sent to another worktree, a new one, or the folder of the project. */}
      {view?.branch && folderSwitch && epoch && <Button size="small" icon={<AppIcon name="worktree" size={14} />} onClick={() => setChanging(true)}>{t("Change worktree…")}</Button>}
      {onNewSession && <Button size="small" icon={<AppIcon name="newSession" size={14} />} onClick={() => { setOpen(null); onNewSession(); }}>{t("New session in this worktree")}</Button>}
    </footer>}
  </div>;
  const opens = (part: "project" | "place") => (next: boolean) => setOpen(current => next ? part : current === part ? null : current);
  return <div ref={element} className="workspace-chip" role="group" aria-label={t("Workspace")} data-worktree={worktree ? worktree.missing ? "missing" : "yes" : undefined}>
    <PopoverNext content={popover} placement="bottom-end" isOpen={open === "project"} onInteraction={opens("project")} popoverClassName="workspace-chip-popover">
      <button type="button" className="workspace-chip-part workspace-chip-project" aria-haspopup="dialog" aria-expanded={open === "project"}
        aria-label={`${t("Workspace")}: ${project.repositoryName ? `${project.repositoryName} › ` : ""}${project.name}`}
        title={`${project.repositoryName ? `${project.repositoryName} › ` : ""}${project.name}\n${project.path}`}>
        <AppIcon name="folder" size={14} />{project.repositoryName && <span className="workspace-chip-repository">{project.repositoryName} ›</span>}
        <strong className="workspace-chip-name">{project.name}</strong><AppIcon name="chevronDown" size={13} className="workspace-chip-caret" />
      </button>
    </PopoverNext>
    {workPlace}
    {place2 && <PopoverNext content={popover} placement="bottom-end" isOpen={open === "place"} onInteraction={opens("place")} popoverClassName="workspace-chip-popover">
      <button type="button" className="workspace-chip-part workspace-chip-place" data-worktree={worktree ? worktree.missing ? "missing" : "yes" : undefined}
        aria-haspopup="dialog" aria-expanded={open === "place"}
        aria-label={place2.label} title={`${place2.title}\n${path}`}>
        <AppIcon name={place2.icon} size={14} />{worktree && <span className="workspace-chip-kind">{t("Worktree")}</span>}
        <span className="workspace-chip-name">{place2.name}</span>
        <AppIcon name="chevronDown" size={13} className="workspace-chip-caret" />
      </button>
    </PopoverNext>}
    {/* The changes are one press away: their counts open them, where the window can show them. */}
    {view && (onShowChanges
      ? <button type="button" className="workspace-chip-part workspace-chip-changes" onClick={onShowChanges}
        aria-label={changes ? `${t("View changes")}: +${changes.insertions} −${changes.deletions}` : t("View changes")}
        title={changes ? `${t("View changes")} (${changesKey()})\n${t("{files} changed file(s) against HEAD", { files: changes.files })}` : `${t("View changes")} (${changesKey()})`}>
        <AppIcon name="changes" size={14} />{counts}</button>
      : counts && <span className="workspace-chip-part workspace-chip-changes">{counts}</span>)}
    {onOpenArtifact && <button type="button" className="workspace-chip-part workspace-chip-artifact" title={t("Show the artifact")}
      aria-label={t("Show the artifact {name}", { name: project.name })} onClick={onOpenArtifact}>
      <AppIcon name="artifact" size={14} /></button>}
    {onOpenEditor && <button type="button" className="workspace-chip-part workspace-chip-editor" title={t("Open the code editor")} aria-label={t("Open the code editor")} onClick={onOpenEditor}>
      <AppIcon name="code" size={14} /></button>}
    {onOpenTerminal && <button type="button" className="workspace-chip-part workspace-chip-terminal" title={t("New terminal")} aria-label={t("New terminal")} onClick={onOpenTerminal}>
      <AppIcon name="terminal" size={14} /></button>}
  </div>;
}
