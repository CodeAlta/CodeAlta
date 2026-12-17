import type { WorkspaceProject } from "#neoastra";
import { Fragment, useEffect, useRef, useState, type CSSProperties, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { AppIcon, artifactIconName } from "../AppIcon";
import type { ArtifactTypeCard } from "../artifacts/ArtifactTypeChoice";
import { machineRowState, machineStateLabel } from "../machines/machines";
import { PluginIcon } from "../pluginButtons/PluginIcon";
import { useShellLanguage } from "../shellLanguage";
import { ProjectRowActions, type ProjectRowAuthority, type ProjectRowDrop } from "./ProjectRowActions";
import { SessionTabMenu } from "../SessionTabMenu";
import { isNestedArtifact, type RailGroup, type RailLabelGroup } from "./projectRail";

/** What the Explorer remembers and shows of its scopes: which are open, which projects are favorites. */
export type ProjectTreeView = Readonly<{
  expanded: (id: string | null) => boolean;
  toggle: (id: string | null) => void;
  favorite: (id: string) => boolean;
  setFavorite: (project: WorkspaceProject, favorite: boolean) => void;
  /** The sessions of an open scope other than the selected one. */
  sessions: (id: string | null) => ReactNode;
  /** What follows the sessions of an open scope: its terminals. */
  after?: (id: string | null) => ReactNode;
}>;

/** A tab of a project that its row opens: the code editor, the changes. */
type ProjectTabs = Readonly<{ open: (id: string) => boolean; show: (project: WorkspaceProject) => void }>;

const rowSelector = ".project-action-row > button:first-child, .session-row > button:first-child, .project-label-row > button:first-child";

/**
 * Arrow keys in the rows of the Explorer: up and down go from row to row, right opens a scope, left closes it
 * or goes from a session to its scope.
 */
function rowKey(event: KeyboardEvent<HTMLElement>, toggle: (id: string | null) => void) {
  const row = event.target instanceof HTMLElement && event.target.matches(rowSelector) ? event.target : null;
  if (!row || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.nativeEvent.isComposing) return;
  const rows = () => Array.from((row.closest(".project-rail") ?? event.currentTarget).querySelectorAll<HTMLElement>(rowSelector)).filter(value => value.offsetParent !== null);
  const scope = row.dataset.scope;
  const open = row.getAttribute("aria-expanded");
  // The title of a label folds and unfolds its projects as a scope opens and closes.
  const label = row.dataset.label !== undefined;
  let target: HTMLElement | null | undefined;
  if (event.key === "ArrowDown" || event.key === "ArrowUp") {
    const all = rows();
    target = all[all.indexOf(row) + (event.key === "ArrowDown" ? 1 : -1)] ?? row;
  } else if (event.key === "Home") target = rows()[0];
  else if (event.key === "End") target = rows().at(-1);
  else if (label && (event.key === "ArrowRight" && open === "false" || event.key === "ArrowLeft" && open === "true")) row.click();
  else if (label && event.key === "ArrowRight") { /* Already open. */ }
  else if (event.key === "ArrowRight" && scope !== undefined && open === "false") toggle(scope || null);
  else if (event.key === "ArrowLeft" && scope !== undefined && open === "true") toggle(scope || null);
  else if (event.key === "ArrowLeft") {
    // Left from a closed row goes up the tree: from a session to its scope, from a project or a label to its label.
    const branch = row.closest(label || scope !== undefined ? ".project-label-branch" : ".project-session-branch");
    target = branch?.previousElementSibling?.querySelector<HTMLElement>(":scope > button:first-child");
    if (!target && !label) return;
  } else return;
  event.preventDefault();
  target?.focus();
}

/** What the Explorer shows of the labels: the parts of the list grouped under them, or their badges in the plain list. */
export type ProjectRailLabels = Readonly<{
  /** The parts of the list when it is grouped under labels; empty for the plain list. */
  groups: readonly RailGroup[];
  /** The title of a label, above its projects. */
  row: (group: RailLabelGroup) => ReactNode;
  /** Whether the projects of a label are folded. */
  folded: (id: string) => boolean;
  /** The labels of a project, as badges after its name, in the plain list. */
  badges?: (project: WorkspaceProject) => ReactNode;
  /** What makes the row of a project draggable onto a label, with the label it is dragged out of (null from elsewhere). */
  drag?: (project: WorkspaceProject, from: string | null) => Readonly<{ onPointerDown?: (event: PointerEvent<HTMLElement>) => void }> | undefined;
  /** Where a project dragged onto the title of the projects of no label would drop: it then loses the label it was dragged out of. */
  otherDrop?: "into";
  /** The name of the repository of a sub-project, shown dimmed before its name away from the group of its repository; null for none. */
  repository?: (project: WorkspaceProject) => string | null;
}>;

export function ProjectRailRows({ projects, favorites = 0, selectedId, onSelect, onKeep, actions, children, activity, renaming, asking, creating, editor, changes, terminals, artifacts, tree, head, drop, footer, filter, labels, unfoldable }: {
  activity?: (projectId: string | null) => ReactNode;
  /** Whether a closed project has something to show when it is opened; its chevron is hidden when it has not. Absent: every project has. */
  unfoldable?: (projectId: string) => boolean;
  /** The projects listed, the favorite ones first. */
  projects: WorkspaceProject[];
  /** How many of the projects, from the first, are favorites: they are listed under a title of their own. */
  favorites?: number;
  selectedId: string | null;
  /** A row was pressed: its scope is selected, and the prompt of a new session of it is shown. The row is not opened or closed: its chevron does that. */
  /** Pointer activation hands the keyboard to the prompt; keyboard activation keeps it in the tree. */
  onSelect: (id: string | null, focusPrompt: boolean) => void;
  /** A row was double-clicked: the prompt of a new session of its scope is given a tab of its own. */
  onKeep?: (id: string | null) => void;
  canRename: boolean;
  renameBusy: boolean;
  onRename: () => void;
  /** The rename form of the project being renamed, shown beside its row. */
  renaming?: { id: string; form: ReactNode };
  /** The question asked about a project before it is archived or unarchived, shown beside its row. */
  asking?: { id: string; form: ReactNode };
  /** The form of a new session of a project, or of a new chat (no id), shown beside its row. */
  creating?: { id: string | null; form: ReactNode };
  actions?: ProjectRowAuthority;
  /** The code editors of the projects: which are open, which hold unsaved edits, and how one is opened. */
  editor?: ProjectTabs & Readonly<{ unsaved: (project: WorkspaceProject) => boolean }>;
  /** The Changes tabs of the projects: which are open, and how one is opened. */
  changes?: ProjectTabs;
  /** The projects whose folder is an artifact: which are shown in a tab, how one is shown, and how new artifacts are started from a project's `+` button. */
  artifacts?: ProjectTabs & Readonly<{
    types?: readonly ArtifactTypeCard[];
    create?: (project: WorkspaceProject, typeId: string) => void;
    browse?: (project: WorkspaceProject) => void;
  }>;
  /** The terminals of the projects: how many a project has, and how a new one is opened in its folder. */
  terminals?: Readonly<{ count: (id: string) => number; create: (project: WorkspaceProject) => void }>;
  /** What is open and what is a favorite. Without it only the selected scope is open, until its row closes it. */
  tree?: ProjectTreeView;
  /** The sessions of the selected scope. */
  children?: ReactNode;
  /** What stands between the chats and the projects: the title of the projects and their filter. */
  head?: ReactNode;
  /** What makes the row of a project a place a dragged session is dropped on. */
  drop?: (project: WorkspaceProject) => ProjectRowDrop | undefined;
  /** What follows the projects, at the end of their list: the Claude Code sessions of no project. */
  footer?: ReactNode;
  /** What comes first, above the chats: the filter of the sidebar. */
  filter?: ReactNode;
  /** The labels of the projects; absent where the host keeps none. */
  labels?: ProjectRailLabels;
}) {
  const { t } = useShellLanguage();
  const [folded, setFolded] = useState<{ id: string | null } | null>(null);
  const otherTrigger = useRef<HTMLButtonElement>(null);
  const [otherMenu, setOtherMenu] = useState(false);
  // The `+` menu of a project row: offers `New session` and `New artifact` (one entry per registered artifact type).
  const [plusMenu, setPlusMenu] = useState<{ project: WorkspaceProject; anchor: HTMLButtonElement } | null>(null);
  const projectIds = new Set(projects.map(project => project.id));
  const projectById = new Map(projects.map(project => [project.id, project]));
  const artifactsByParent = new Map<string, WorkspaceProject[]>();
  for (const project of projects) {
    if (!isNestedArtifact(project, projectIds)) continue;
    const parentId = project.parentId!;
    artifactsByParent.set(parentId, [...artifactsByParent.get(parentId) ?? [], project]);
  }
  const selectedArtifactParent = selectedId ? projects.find(p => p.id === selectedId && isNestedArtifact(p, projectIds))?.parentId ?? null : null;
  // Collapsible per-project Artifacts groups, keyed by parent project id. Auto-expands once when selecting a nested artifact,
  // while still allowing the user to collapse it freely even while that artifact stays selected.
  const [openArtifacts, setOpenArtifacts] = useState<ReadonlySet<string>>(() => selectedArtifactParent ? new Set([selectedArtifactParent]) : new Set());
  useEffect(() => {
    if (!selectedArtifactParent) return;
    setOpenArtifacts(current => {
      if (current.has(selectedArtifactParent)) return current;
      const next = new Set(current);
      next.add(selectedArtifactParent);
      return next;
    });
  }, [selectedArtifactParent]);
  const artifactsOpen = (parentId: string) => openArtifacts.has(parentId);
  const toggleArtifacts = (parentId: string) => setOpenArtifacts(current => {
    const next = new Set(current);
    if (next.has(parentId)) next.delete(parentId);
    else next.add(parentId);
    return next;
  });
  const sessions = actions?.sessions;
  const open = (id: string | null) => tree ? tree.expanded(id) : id === selectedId && folded?.id !== selectedId;
  function toggle(id: string | null) {
    if (tree) tree.toggle(id);
    else if (id === selectedId) setFolded(open(id) ? { id } : null);
  }
  // A row selects its scope, as the row of a session with sub-agents selects the session: only the chevron and the
  // arrow keys open and close it. Without a tree the selected scope is the one open, so another one starts open.
  function select(id: string | null, focusPrompt: boolean) {
    if (id !== selectedId) setFolded(null);
    onSelect(id, focusPrompt);
  }
  const twist = (id: string | null) => <span className="tree-twist" data-empty={id !== null && !open(id) && unfoldable && !unfoldable(id) && !artifactsByParent.has(id) ? "true" : undefined} onClick={event => { event.stopPropagation(); toggle(id); }} onDoubleClick={event => event.stopPropagation()}>
    <AppIcon name="chevronDown" size={12} className={open(id) ? "tree-chevron expanded" : "tree-chevron"} /></span>;
  const artifactGroup = (id: string | null): ReactNode => {
    if (!id) return null;
    const items = artifactsByParent.get(id);
    if (!items?.length) return null;
    const expanded = artifactsOpen(id);
    const parentProject = projectById.get(id) ?? null;
    return <div className="project-artifacts-group">
      <div className="project-artifacts-row">
        <button type="button" className="tree-twist project-artifacts-twist" aria-expanded={expanded}
          aria-label={t(expanded ? "Collapse artifacts" : "Expand artifacts")}
          onClick={event => { event.stopPropagation(); toggleArtifacts(id); }}>
          <AppIcon name="chevronDown" size={12} className={expanded ? "tree-chevron expanded" : "tree-chevron"} />
        </button>
        <button type="button" className="project-artifacts-open"
          title={parentProject && artifacts?.browse ? t("Open Artifacts filtered to {name}", { name: parentProject.name }) : t("Artifacts")}
          onClick={() => { if (parentProject && artifacts?.browse) artifacts.browse(parentProject); else toggleArtifacts(id); }}>
          <span className="project-icon" data-file-tone="blue"><AppIcon name="artifact" size={14} /></span>
          <span className="project-artifacts-label">{t("Artifacts")}</span>
          <span className="project-artifacts-count">{items.length}</span>
        </button>
      </div>
      {expanded && <ul className="nav-list project-artifacts-list">{items.map(artifact => row(artifact, `artifact:${id}`, null, true))}</ul>}
    </div>;
  };
  // The sessions of the selected scope stay in the page while it is closed: what is being typed there is kept.
  // Project artifacts appear right below the project row, before its sessions.
  const branch = (id: string | null) => id === selectedId ? <li className="project-session-branch" hidden={!open(id)}>{artifactGroup(id)}{children}{tree?.after?.(id)}</li>
    : tree && open(id) ? <li className="project-session-branch">{artifactGroup(id)}{tree.sessions(id)}{tree.after?.(id)}</li> : null;
  // The form of a new session closes on a press outside it, also on the button that opened it: the click of that
  // press must not open it again.
  const closing = useRef(false);
  const newSession = (id: string | null, label: string, title: string, project?: WorkspaceProject) => {
    if (!sessions) return null;
    const artifactTypes = project && !project.artifact && !project.machineId && artifacts?.create ? (artifacts.types ?? []) : [];
    const hasMenu = artifactTypes.length > 0;
    const isOpen = hasMenu ? plusMenu?.project.id === project!.id : creating?.id === id;
    return <button type="button"
      className="icon-button project-row-action project-session-trigger" data-open={isOpen} aria-label={hasMenu && project ? t("New in {name}", { name: project.name }) : label} title={hasMenu ? t("New session or artifact") : title}
      aria-haspopup={hasMenu ? "menu" : "dialog"} aria-expanded={isOpen} disabled={!sessions.canCreate(id)}
      onPointerDown={() => { closing.current = isOpen; }}
      onClick={event => {
        const closed = closing.current && event.detail > 0;
        closing.current = false;
        if (closed) { if (hasMenu) setPlusMenu(null); return; }
        if (hasMenu && project) setPlusMenu({ project, anchor: event.currentTarget });
        else sessions.create(id);
      }}>
      <AppIcon name="plus" size={15} /></button>;
  };
  // A project listed under several labels: its first row is its own (its forms, the sessions of the selected scope),
  // the others show the same project.
  const listed = new Set<string>();
  // The row of a paired machine groups its sessions of no project of this catalog: it opens and closes, starts a new
  // session on that machine, and offers nothing that works on a folder of this computer (code editor, changes,
  // terminals, project actions). It is listed while the machine is paired, with no session too: a machine that is not
  // online is dimmed, and its tooltip says its state.
  const machineRow = (project: WorkspaceProject, place: string) => {
    const primary = !listed.has(project.id);
    listed.add(project.id);
    const state = machineRowState(project);
    return <Fragment key={`${place}:${project.id}`}><li className="project-action-row project-machine-row" data-machine={project.machineId ?? undefined} data-state={state}>
      <button type="button" title={`${project.name}\n${t(machineStateLabel(state))}`} aria-pressed={selectedId === project.id} aria-expanded={open(project.id)}
        data-scope={project.id} onClick={event => select(project.id, event.detail > 0)}>
        {twist(project.id)}
        <span className="project-icon" data-file-tone="teal"><AppIcon name="remote" size={15} /></span>
        <strong>{project.name}</strong>{activity?.(project.id)}
      </button>
      {newSession(project.id, t("New session on {name}", { name: project.name }), t("New session"))}
    </li>{primary ? branch(project.id) : null}</Fragment>;
  };
  // Inside: listed in the group of its repository, where the name of the repository is the title above it.
  const row = (project: WorkspaceProject, place = "", from: string | null = null, inside = false) => {
    if (project.machineId) return machineRow(project, place);
    const repository = inside ? null : labels?.repository?.(project) ?? null;
    const primary = !listed.has(project.id);
    listed.add(project.id);
    const favorite = !!tree?.favorite(project.id);
    const editing = !!editor?.open(project.id);
    const changing = !!changes?.open(project.id);
    const running = terminals?.count(project.id) ?? 0;
    return <Fragment key={`${place}:${project.id}`}><ProjectRowActions project={project} authority={actions} drop={drop?.(project)} drag={labels?.drag?.(project, from)}
      favorite={tree ? { value: favorite, set: value => tree.setFavorite(project, value) } : undefined}>
      <button type="button" title={`${repository ? `${repository} › ` : ""}${project.name}\n${project.path}`} aria-pressed={selectedId === project.id} aria-expanded={open(project.id)}
        data-scope={project.id} data-sub-project={project.subPath ? "true" : undefined} onClick={event => select(project.id, event.detail > 0)} onDoubleClick={() => onKeep?.(project.id)}>
        {twist(project.id)}
        {project.secure && !project.archived
          ? <span className="project-icon" data-file-tone="teal" data-secure="true"
            title={t("Pseudonymized project: its sessions send pseudonyms in place of personal data")}><AppIcon name="lock" size={15} /></span>
          : project.artifact && !project.archived
            ? <span className="project-icon" data-file-tone={project.artifactColor ? undefined : "blue"} data-artifact={project.artifact}
              style={project.artifactColor ? { color: project.artifactColor } : undefined}
              title={t(project.artifact === "installed" ? "Artifact that came from outside" : "Artifact")}>
              {project.artifactIcon ? <PluginIcon icon={project.artifactIcon} size={15} /> : <AppIcon name="artifact" size={15} />}</span>
            : <span className="project-icon" data-file-tone={project.archived ? "muted" : "gold"}><AppIcon name={project.archived ? "archive" : open(project.id) ? "open" : "folder"} size={15} /></span>}
        {repository && <span className="project-repository-prefix">{repository} ›</span>}<strong>{project.name}</strong>{!labels?.groups.length && labels?.badges?.(project)}{activity?.(project.id)}{project.archived && <small>{t("Archived")}</small>}
      </button>
      {tree && <button type="button" className="icon-button project-row-action project-favorite-trigger" data-on={favorite}
        aria-label={t(favorite ? "Remove {name} from favorites" : "Add {name} to favorites", { name: project.name })}
        title={t(favorite ? "Remove from favorites" : "Add to favorites")} onClick={() => tree.setFavorite(project, !favorite)}>
        <AppIcon name="star" size={14} /></button>}
      {artifacts && project.artifact && !project.archived && <button type="button" className="icon-button project-row-action project-artifact-trigger" data-open={artifacts.open(project.id)}
        aria-label={t("Show the artifact {name}", { name: project.name })} title={t("Show the artifact")} onClick={() => artifacts.show(project)}>
        <AppIcon name="artifact" size={15} /></button>}
      {/* A copy that came from outside is none of the files git follows: it has no changes to show. */}
      {changes && !project.archived && !project.noRepository && project.artifact !== "installed" && <button type="button" className="icon-button project-row-action project-changes-trigger" data-open={changing}
        aria-label={t("Changes of {name}", { name: project.name })} title={t(changing ? "Show the changes" : "Open the changes")} onClick={() => changes.show(project)}>
        <AppIcon name="changes" size={15} /></button>}
      {editor && !project.archived && <button type="button" className="icon-button project-row-action project-editor-trigger" data-open={editing}
        data-unsaved={editor.unsaved(project)} aria-label={t("Code editor of {name}", { name: project.name })}
        title={t(editing ? "Show the code editor" : "Open the code editor")} onClick={() => editor.show(project)}>
        <AppIcon name="code" size={15} /></button>}
      {terminals && !project.archived && <button type="button" className="icon-button project-row-action project-terminal-trigger" data-open={running > 0}
        aria-label={t("New terminal in {name}", { name: project.name })}
        title={running > 0 ? `${t("New terminal")} (${t(running === 1 ? "{count} terminal" : "{count} terminals", { count: running })})` : t("New terminal")}
        onClick={() => terminals.create(project)}>
        <AppIcon name="terminal" size={15} /></button>}
      {!project.archived && newSession(project.id, t("New session in {name}", { name: project.name }), t("New session"), project)}
      {primary && plusMenu?.project.id === project.id && artifacts?.create && (artifacts.types?.length ?? 0) > 0 && <SessionTabMenu
        anchor={plusMenu.anchor} title={t("New in {name}", { name: project.name })} container={document.body}
        current={() => plusMenu?.project.id === project.id && plusMenu.anchor.isConnected}
        onClose={() => queueMicrotask(() => setPlusMenu(current => current?.project.id === project.id ? null : current))}
        items={[
          { key: "new-session", label: t("New session"), icon: "newSession" as const, disabled: !sessions?.canCreate(project.id),
            onSelect: () => { setPlusMenu(null); sessions?.create(project.id); } },
          { key: "artifact-divider", divider: true as const },
          ...(artifacts.types ?? []).map(type => ({
            key: `artifact:${type.id}`,
            label: t("New {type}", { type: type.name }),
            iconNode: <span style={type.color ? { color: type.color } : undefined}><PluginIcon icon={type.icon ?? artifactIconName} size={15} /></span>,
            onSelect: () => { setPlusMenu(null); artifacts.create?.(project, type.id); },
          })),
        ]} />}
      {primary && renaming?.id === project.id && renaming.form}
      {primary && asking?.id === project.id && asking.form}
      {primary && creating?.id === project.id && creating.form}
    </ProjectRowActions>{primary ? branch(project.id) : tree && open(project.id) ? <li className="project-session-branch">{artifactGroup(project.id)}{tree.sessions(project.id)}{tree.after?.(project.id)}</li> : null}</Fragment>;
  };
  const title = (key: "Favorites" | "Other projects", icon: boolean, dropTarget = false) => <li key={key} className="project-section" role="presentation"
    {...dropTarget ? { "data-label-drop": "", "data-drop": labels?.otherDrop } : {}}>
    {icon && <AppIcon name="star" size={11} />}<span>{t(key)}</span></li>;
  // Grouped under labels: the favorite projects, the labels with their projects, and the projects of no label. A
  // label is a branch, as a project is for its sessions: its projects and the labels under it are listed in it, after
  // its title. A folded label hides them; the sessions of the selected scope stay in the page.
  const grouped = (shown: ProjectRailLabels) => {
    const below = new Map<string, RailLabelGroup[]>();
    for (const group of shown.groups) if (group.kind === "label" && group.ancestors.length) {
      const parent = group.ancestors[group.ancestors.length - 1];
      below.set(parent, [...below.get(parent) ?? [], group]);
    }
    const label = (group: RailLabelGroup, home?: RailLabelGroup): ReactNode => {
      const inner = below.get(group.label.id) ?? [];
      // A repository or map label is not a drag source. Only projects explicitly tagged with its user label can leave it.
      const owner = group.label.repository ? home : group;
      const from = (project: WorkspaceProject) => !group.label.repository ? group.label.id
        : owner?.nestedProjectIds?.has(project.id) ? owner.label.id : null;
      return <Fragment key={`label:${group.label.id}`}>{shown.row(group)}{!shown.folded(group.label.id) && (group.projects.length > 0 || inner.length > 0)
        && <li className="project-label-branch" style={group.label.color ? { "--label-color": group.label.color } as CSSProperties : undefined}>
          <ul className="project-label-children">
            {group.projects.map(project => row(project, `label:${group.label.id}`, from(project), !!group.label.repository))}
            {inner.map(child => label(child, owner))}
          </ul>
        </li>}</Fragment>;
    };
    const parts = shown.groups.map(group => group.kind === "favorites"
      ? <Fragment key="favorites">{title("Favorites", true)}{group.projects.map(project => row(project, "favorites"))}</Fragment>
      : group.kind === "other" ? <Fragment key="other">{title("Other projects", false, true)}{group.projects.map(project => row(project, "other"))}</Fragment>
      : group.ancestors.length ? null : label(group));
    const kept = selectedId !== null && !listed.has(selectedId) ? <li className="project-session-branch" hidden>{children}</li> : null;
    return <>{parts}{kept}</>;
  };
  // The chats, the sessions of no project, come first: one row, closed until it is opened.
  return <>
    {filter}
    <ul className="nav-list project-root-list" aria-label={t("Chats")} onKeyDown={event => rowKey(event, toggle)}>
      <li className="project-action-row" onContextMenu={event => { if (sessions) { event.preventDefault(); setOtherMenu(true); } }}>
        <button type="button" aria-pressed={selectedId === null} aria-expanded={open(null)} data-scope="" onClick={event => select(null, event.detail > 0)} onDoubleClick={() => onKeep?.(null)}>
          {twist(null)}<span className="project-icon" data-file-tone="teal"><AppIcon name="chat" size={15} /></span><strong>{t("Chats")}</strong>{activity?.(null)}
        </button>
        {newSession(null, t("New chat"), t("New chat"))}
        {sessions && <button ref={otherTrigger} type="button" className="icon-button project-actions-trigger" aria-label={t("Actions for {title}", { title: t("Chats") })}
          aria-haspopup="menu" aria-expanded={otherMenu} onClick={() => setOtherMenu(value => !value)}><AppIcon name="ellipsis" size={16} /></button>}
        {sessions && otherMenu && otherTrigger.current && <SessionTabMenu anchor={otherTrigger.current} title={t("Chats")} container={document.body}
          current={() => true} onClose={() => queueMicrotask(() => setOtherMenu(false))}
          items={[
            { key: "create", label: t("New chat…"), icon: "newSession", disabled: !sessions.canCreate(null), onSelect: () => sessions.create(null) },
            { key: "search", label: `${t("Search sessions")}…`, icon: "search", onSelect: () => sessions.search(null) },
            { key: "browse", label: t("Browse saved sessions"), icon: "browse", onSelect: () => sessions.browse(null) },
            ...(sessions.labels ? [sessions.labels.grouped(null)
              ? { key: "sessions-one-list", label: t("Sessions in one list"), icon: "list" as const, onSelect: () => sessions.labels?.setGrouped(null, false) }
              : { key: "sessions-by-labels", label: t("Group sessions by labels"), icon: "tag" as const, onSelect: () => sessions.labels?.setGrouped(null, true) }] : []),
          ]} />}
        {creating?.id === null && creating.form}
      </li>
      {branch(null)}
    </ul>
    {head}
    <ul id="project-list" className="nav-list project-list" aria-label={t("Projects")} onKeyDown={event => rowKey(event, toggle)}>
      {labels?.groups.length ? grouped(labels) : <>
        {favorites > 0 && title("Favorites", true)}
        {projects.slice(0, favorites).filter(project => !isNestedArtifact(project, projectIds)).map(project => row(project))}
        {favorites > 0 && favorites < projects.length && title("Other projects", false)}
        {projects.slice(favorites).filter(project => !isNestedArtifact(project, projectIds)).map(project => row(project))}
      </>}
      {footer && <li className="project-list-footer">{footer}</li>}
    </ul>
  </>;
}
