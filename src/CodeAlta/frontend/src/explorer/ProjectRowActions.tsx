import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type ReactNode } from "react";
import type { CanvasItem, WorkspaceProject } from "#neoastra";
import { canvasRef } from "../canvases/canvasPages";
import { AppIcon } from "../AppIcon";
import { ProjectDetailsDialog } from "../ProjectDetailsEntry";
import { projectRowAccess, projectRowCurrent, type ProjectRowContext } from "./projectRowActionAccess";
import { subProjectWindows } from "./projectRail";
import { isSessionContextKey } from "../sessionRowActions";
import { SessionTabMenu } from "../SessionTabMenu";
import { usePluginMenuEntries } from "../pluginButtons/pluginMenu";
import { useShellLanguage } from "../shellLanguage";
import { modalDialogOpen } from "../modalDialogs";
import { ExternalEditorIcon, openInFileManagerKey, useExternalOpener, type ExternalTarget } from "../externalEditors/externalEditors";
import { ProjectSandboxPopover } from "../sandbox/ProjectSandboxPopover";
import type { SandboxScopeApi } from "../sandbox/SandboxScopeControls";

/** Session actions of one scope (a project, or the global "Global sessions" scope when the id is null). */
export type ScopeSessionActions = {
  /** Whether a session can be created in this scope right now. */
  canCreate: (projectId: string | null) => boolean;
  create: (projectId: string | null) => void;
  search: (projectId: string | null) => void;
  browse: (projectId: string | null) => void;
  /** A session of the project that runs in the cloud, and one brought here from it; absent where the space has no Claude Code. */
  cloud?: Readonly<{ create: (projectId: string) => void; bring: (projectId: string) => void }>;
  /** Whether the Explorer lists the sessions of the scope under their labels, and what changes it; absent where there are no labels. */
  labels?: Readonly<{ grouped: (projectId: string | null) => boolean; setGrouped: (projectId: string | null, grouped: boolean) => void }>;
};
export type ProjectRowAuthority = {
  current: () => ProjectRowContext;
  open: (id: string) => void;
  rename: () => void;
  archive: () => void;
  delete?: () => void;
  /** Whether archiving and unarchiving ask first, which the menu says; they do when this is absent. */
  archiveAsks?: boolean;
  sessions?: ScopeSessionActions;
  /** Opens the window of the git worktrees of a project. Absent where they cannot be managed. */
  worktrees?: (project: WorkspaceProject) => void;
  /**
   * Opens the window of the sub-projects of a repository: of the project itself (`own`), or of the repository of a
   * sub-project. Absent where they cannot be managed.
   */
  subProjects?: (project: WorkspaceProject, own: boolean) => void;
  /**
   * The canvases of plugins that are about a project: the first few are lines of the menu, and `more` says the page has others.
   * Absent where no canvas can be opened.
   */
  canvases?: Readonly<{ list: () => Readonly<{ items: readonly CanvasItem[]; more: boolean }>; open: (item: CanvasItem, project: WorkspaceProject) => void; all: () => void }>;
  /** Whether a project is kept out of the local search, and what changes it. Absent where the host has no index or search is off. */
  search?: Readonly<{ excluded: (project: WorkspaceProject) => boolean; set: (project: WorkspaceProject, excluded: boolean) => void }>;
  /** The host the sandbox of a project is chosen with, in a popover beside its row. Absent where the window owns no host. */
  sandbox?: Readonly<{ epoch: string; api: SandboxScopeApi }>;
  /**
   * The security of a project, in a popover beside its row: it is made secure there (the sessions of a secure project
   * pseudonymize what they send to their provider), or normal again. Absent where the window owns no host.
   */
  security?: (project: WorkspaceProject, close: () => void) => ReactNode;
  /** The labels of a project, chosen in a popover beside its row. Absent where the host keeps no labels. */
  labels?: (project: WorkspaceProject, close: () => void) => ReactNode;
  /** The appearance of a project (its scene, its theme), in a popover beside its row. Absent where the window shows no scenes. */
  appearance?: (project: WorkspaceProject, close: () => void) => ReactNode;
};
type Review = { project: WorkspaceProject; context: ProjectRowContext; origin: HTMLButtonElement;
  row: HTMLLIElement; details: boolean; opening: boolean };

/** How the row of a project shows that a session dragged over it would be dropped there. */
export type ProjectRowDrop = Readonly<{ "data-over"?: string }>;

export function ProjectRowActions({ project, authority, favorite, drop, drag, children }: {
  project: WorkspaceProject; authority?: ProjectRowAuthority;
  drop?: ProjectRowDrop;
  /** What starts a drag of the row onto a label. */
  drag?: Readonly<{ onPointerDown?: (event: ReactPointerEvent<HTMLElement>) => void }>;
  /** Whether the project is a favorite, and how that is changed. */
  favorite?: Readonly<{ value: boolean; set: (value: boolean) => void }>;
  children: ReactNode;
}) {
  const { t } = useShellLanguage();
  const row = useRef<HTMLLIElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const latest = useRef(authority); latest.current = authority;
  const review = useRef<Review | null>(null);
  const [shown, setShown] = useState<Review | null>(null);
  // The form shown beside the row once the menu is closed, and its project: its labels, its pseudonymization or its sandbox.
  const [beside, setBeside] = useState<Readonly<{ form: "labels" | "security" | "sandbox" | "appearance"; project: WorkspaceProject }> | null>(null);
  // The form goes with what offers it (a plugin turned off, a host that left): it does not come back by itself when
  // that is offered again. The sandbox and the pseudonymization are not offered for an archived project.
  const offered = !!beside && !!authority?.[beside.form] && (beside.form === "labels" || !project.archived);
  const besideNow = useRef(beside); besideNow.current = beside;
  useEffect(() => { if (beside && !offered) setBeside(null); }, [beside, offered]);
  function current(value: Review) {
    const context = latest.current?.current();
    return review.current === value && !!context && value.row === row.current && value.row.isConnected
      && value.origin === trigger.current && value.origin.isConnected && !value.row.closest("[hidden]")
      && projectRowCurrent(value.project, value.context, context);
  }
  function dismiss(restore = false) {
    const value = review.current;
    const focus = restore && value && current(value);
    review.current = null; setShown(null);
    if (focus) requestAnimationFrame(() => {
      const context = latest.current?.current();
      if (value.origin.isConnected && context && projectRowCurrent(value.project, value.context, context)
        && !modalDialogOpen()) value.origin.focus();
    });
  }
  function open() {
    if (!latest.current || !row.current || !trigger.current || !row.current.isConnected
      || row.current.closest("[hidden]") || modalDialogOpen()) return;
    const context = latest.current.current();
    if (!projectRowAccess(project, context).open) return;
    const value: Review = { project: { ...project }, context, origin: trigger.current, row: row.current, details: false, opening: false };
    review.current = value; setShown(value);
  }
  const visible = shown && current(shown) ? shown : null;
  // The editor is asked for when a menu opens: the rows of the projects do not ask at start.
  const external = useExternalOpener(!!visible);
  useEffect(() => { if (shown && !visible) dismiss(); }, [shown, visible]);
  useEffect(() => {
    const modal = (event: Event) => {
      const value = review.current;
      if (!value || !(event.target instanceof HTMLDialogElement)) return;
      if (value.details && value.opening && (event as ToggleEvent).newState === "open"
        && event.target === value.row.querySelector(".project-details-dialog")) {
        // App publishes this exact opening's generation before the row observer.
        // Accept only that transition, never mask subsequent generation changes.
        value.context = { ...value.context, modalGeneration: latest.current!.current().modalGeneration };
        value.opening = false; return;
      }
      dismiss();
    };
    // The floating menu renders in a portal outside the row; its own overlay handles outside clicks.
    const pointer = (event: PointerEvent) => {
      if (review.current && !review.current.row.contains(event.target as Node)
        && !(event.target instanceof Element && event.target.closest(".session-tab-popup"))) dismiss();
    };
    document.addEventListener("beforetoggle", modal, true);
    document.addEventListener("pointerdown", pointer);
    return () => { review.current = null; document.removeEventListener("beforetoggle", modal, true); document.removeEventListener("pointerdown", pointer); };
  }, []);
  function sessionAction(kind: "create" | "search" | "browse" | "cloud" | "bring", original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.sessions || !current(value)
      || modalDialogOpen()
      || !projectRowAccess(value.project, owner.current()).open || kind !== "search" && kind !== "browse" && !owner.sessions.canCreate(value.project.id)) return;
    dismiss();
    if (kind === "cloud") owner.sessions.cloud?.create(value.project.id);
    else if (kind === "bring") owner.sessions.cloud?.bring(value.project.id);
    else owner.sessions[kind](value.project.id);
  }
  // A canvas of a plugin about this project, or the page that lists them all (item null).
  function canvasAction(item: CanvasItem | null, original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.canvases || !current(value) || modalDialogOpen() || !projectRowAccess(value.project, owner.current()).open) return;
    dismiss();
    if (item) owner.canvases.open(item, value.project); else owner.canvases.all();
  }
  // The window of the worktrees of this project: it lists, and asks before it removes anything.
  function searchAction(original: Review, excluded: boolean) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.search || !current(value)) return;
    dismiss();
    owner.search.set(value.project, excluded);
  }

  function subProjectsAction(original: Review, own: boolean) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.subProjects || !current(value) || modalDialogOpen()) return;
    dismiss();
    owner.subProjects(value.project, own);
  }

  function worktreesAction(original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.worktrees || !current(value) || modalDialogOpen() || !projectRowAccess(value.project, owner.current()).open) return;
    dismiss();
    owner.worktrees(value.project);
  }
  function sandboxAction(original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.sandbox || !current(value) || modalDialogOpen() || !projectRowAccess(value.project, owner.current()).open) return;
    dismiss();
    setBeside({ form: "sandbox", project: value.project });
  }
  function securityAction(original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner?.security || !current(value) || modalDialogOpen() || !projectRowAccess(value.project, owner.current()).open) return;
    dismiss();
    setBeside({ form: "security", project: value.project });
  }
  function labelsAction(original: Review) {
    const value = review.current;
    if (!value || value !== original || value.details || !latest.current?.labels || !current(value) || modalDialogOpen()) return;
    dismiss();
    setBeside({ form: "labels", project: value.project });
  }
  function appearanceAction(original: Review) {
    const value = review.current;
    if (!value || value !== original || value.details || !latest.current?.appearance || !current(value) || modalDialogOpen()) return;
    dismiss();
    setBeside({ form: "appearance", project: value.project });
  }
  // A form closes itself only: one that ends a save after another took its place leaves that one open.
  function closeBeside(form: typeof beside) {
    if (besideNow.current !== form) return;
    setBeside(null);
    // The focus goes back to the row, as after its rename.
    if (!modalDialogOpen()) row.current?.querySelector<HTMLElement>(":scope > button")?.focus();
  }
  function externalAction(target: ExternalTarget, original: Review) {
    const value = review.current;
    if (!value || value !== original || value.details || !latest.current || !current(value) || modalDialogOpen() || !projectRowAccess(value.project, latest.current.current()).open) return;
    dismiss();
    void external.opener?.openFolder(target, value.project.id);
  }
  function action(kind: "open" | "details" | "rename" | "archive" | "delete", original: Review) {
    const value = review.current;
    const owner = latest.current;
    if (!value || value !== original || value.details || !owner || !current(value)
      || modalDialogOpen()
      || !projectRowAccess(value.project, value.context)[kind] || !projectRowAccess(value.project, owner.current())[kind]) return;
    if (kind === "details") {
      const details = { ...value, details: true, opening: true };
      review.current = details; setShown(details); return;
    }
    dismiss();
    if (kind === "open") owner.open(value.project.id);
    else if (kind === "rename") owner.rename();
    else if (kind === "delete") owner.delete?.();
    else owner.archive();
  }
  // A favorite is a preference of this window: it changes nothing of the project, so it asks for no access to it.
  function setFavorite(original: Review, value: boolean) {
    if (review.current !== original || original.details || !current(original)) return;
    dismiss();
    favorite?.set(value);
  }
  const access = visible && authority ? projectRowAccess(visible.project, authority.current()) : null;
  // What plugins add to the menu of this row: read for this project, not for the selected one.
  const pluginEntries = usePluginMenuEntries("ProjectMenu", visible && !visible.details ? { projectId: visible.project.id, sessionId: null } : null);
  // Beside the actions of the project, what the plugins offer for it: a few lines, then the page of the canvases.
  const canvases = visible && authority?.canvases && !visible.project.archived ? authority.canvases.list() : null;
  return <li ref={row} className="project-action-row" {...drop} data-movable={drag?.onPointerDown ? "true" : undefined} onPointerDown={drag?.onPointerDown} onContextMenu={event => {
    if ((event.target as HTMLElement).closest('input, textarea, select, [contenteditable="true"], [role="menu"], dialog')) return;
    event.preventDefault(); open();
  }} onKeyDown={event => {
    if (event.repeat || !isSessionContextKey(event.key, event.shiftKey, event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229,
      !!(event.target as HTMLElement).closest('input, textarea, select, [contenteditable="true"], dialog'))) return;
    event.preventDefault(); event.stopPropagation(); open();
  }}>{children}{authority && <button ref={trigger} type="button" className="icon-button project-actions-trigger"
    aria-label={t("Actions for {title} (ID: {id})", { title: project.name, id: project.id })}
    aria-haspopup="menu" aria-expanded={!!visible && !visible.details}
    onClick={open}><AppIcon name="ellipsis" size={16} /></button>}
    {visible && !visible.details && <SessionTabMenu anchor={visible.origin} title={t("Project actions")} container={document.body}
      current={() => review.current === visible && current(visible)}
      // The menu closes before it runs the chosen entry; dismiss afterwards so the entry still sees its review.
      onClose={() => queueMicrotask(() => { if (review.current === visible) dismiss(); })}
      items={[
        ...(authority?.sessions ? [
          { key: "create", label: t("New session…"), icon: "newSession" as const, disabled: !authority.sessions.canCreate(project.id), onSelect: () => sessionAction("create", visible) },
          ...(authority.sessions.cloud && !project.archived ? [
            { key: "cloud", label: t("New cloud session…"), icon: "cloud" as const, disabled: !authority.sessions.canCreate(project.id), onSelect: () => sessionAction("cloud", visible) },
            { key: "bring", label: t("Bring a cloud session here…"), icon: "download" as const, disabled: !authority.sessions.canCreate(project.id), onSelect: () => sessionAction("bring", visible) },
          ] : []),
          { key: "search", label: `${t("Search sessions")}…`, icon: "search" as const, onSelect: () => sessionAction("search", visible) },
          { key: "browse", label: t("Browse saved sessions"), icon: "browse" as const, onSelect: () => sessionAction("browse", visible) },
          ...(authority.sessions.labels ? [authority.sessions.labels.grouped(project.id)
            ? { key: "sessions-one-list", label: t("Sessions in one list"), icon: "list" as const, onSelect: () => { dismiss(); authority.sessions?.labels?.setGrouped(project.id, false); } }
            : { key: "sessions-by-labels", label: t("Group sessions by labels"), icon: "tag" as const, onSelect: () => { dismiss(); authority.sessions?.labels?.setGrouped(project.id, true); } }] : []),
          { key: "project", divider: true as const },
        ] : []),
        { key: "open", label: t("Open"), icon: "open", onSelect: () => action("open", visible) },
        ...(favorite ? [{ key: "favorite", label: t(favorite.value ? "Remove from favorites" : "Add to favorites"), icon: "star" as const,
          onSelect: () => setFavorite(visible, !favorite.value) }] : []),
        { key: "details", label: t("Details"), icon: "info", onSelect: () => action("details", visible) },
        ...(authority?.labels ? [{ key: "labels", label: `${t("Labels")}…`, icon: "tag" as const, onSelect: () => labelsAction(visible) }] : []),
        ...(authority?.appearance && !project.archived ? [{ key: "appearance", label: `${t("Appearance")}…`, icon: "images" as const, onSelect: () => appearanceAction(visible) }] : []),
        ...(authority?.worktrees && !project.archived && !project.noRepository ? [{ key: "worktrees", label: `${t("Worktrees")}…`, icon: "worktree" as const, onSelect: () => worktreesAction(visible) }] : []),
        ...(authority?.subProjects && !project.archived ? subProjectWindows(project).map(window => ({
          key: window === "own" ? "subprojects" : "subprojects-repository", label: t(window === "own" ? "Sub-projects…" : "Sub-projects of the repository…"),
          icon: "files" as const, onSelect: () => subProjectsAction(visible, window === "own") })) : []),
        ...(authority?.sandbox && !project.archived ? [{ key: "sandbox", label: `${t("Sandbox")}…`, icon: "sandbox" as const, onSelect: () => sandboxAction(visible) }] : []),
        ...(authority?.security && !project.archived ? [{ key: "security", label: t(project.secure ? "Pseudonymization…" : "Pseudonymize the project…"),
          icon: "lock" as const, onSelect: () => securityAction(visible) }] : []),
        // The folder of the project outside CodeAlta: in the editor the user chose, and in the file manager of the system.
        ...(external.opener && !project.archived && external.editor ? [{ key: "external-editor", label: t("Open in {editor}", { editor: external.editor.name }),
          iconNode: <ExternalEditorIcon id={external.editor.id} size={15} />, onSelect: () => externalAction("editor", visible) }] : []),
        ...(external.opener && !project.archived && external.platform ? [{ key: "file-manager", label: t(openInFileManagerKey(external.platform)), icon: "folder" as const,
          onSelect: () => externalAction("explorer", visible) }] : []),
        ...(authority?.search && !project.archived ? [authority.search.excluded(project)
          ? { key: "search-include", label: t("Include in search"), icon: "search" as const, onSelect: () => searchAction(visible, false) }
          : { key: "search-exclude", label: t("Exclude from search"), icon: "search" as const, onSelect: () => searchAction(visible, true) }] : []),
        { key: "rename", label: t("Rename project…"), icon: "edit", disabled: !access?.rename, onSelect: () => action("rename", visible) },
        { key: "archive", label: t(authority?.archiveAsks === false ? project.archived ? "Unarchive project" : "Archive project" : project.archived ? "Unarchive project…" : "Archive project…"),
          icon: "archive", disabled: !access?.archive, onSelect: () => action("archive", visible) },
        ...(authority?.delete ? [{ key: "delete", label: t("Delete project…"), icon: "trash" as const, danger: true,
          disabled: !access?.delete, onSelect: () => action("delete", visible) }] : []),
        ...(canvases && canvases.items.length > 0 ? [{ key: "canvases", divider: true as const },
          ...canvases.items.map(item => ({ key: `canvas:${canvasRef(item)}`, label: t("Open {title}", { title: item.title }), icon: "canvases" as const, onSelect: () => canvasAction(item, visible) })),
          ...(canvases.more ? [{ key: "canvases-more", label: t("More…"), icon: "canvases" as const, onSelect: () => canvasAction(null, visible) }] : [])] : []),
        ...pluginEntries,
      ]} />}
    {beside?.form === "labels" && authority?.labels?.(beside.project, () => closeBeside(beside))}
    {beside?.form === "security" && authority?.security?.(beside.project, () => closeBeside(beside))}
    {beside?.form === "appearance" && authority?.appearance?.(beside.project, () => closeBeside(beside))}
    {beside?.form === "sandbox" && authority?.sandbox && <ProjectSandboxPopover epoch={authority.sandbox.epoch} api={authority.sandbox.api} projectId={beside.project.id}
      projectName={beside.project.name} onClose={() => closeBeside(beside)} />}
    {visible?.details && visible.context.snapshot && <ProjectDetailsDialog project={visible.project} snapshot={visible.context.snapshot}
      isCurrent={() => current(visible)} onClose={() => dismiss(true)} />}
  </li>;
}
