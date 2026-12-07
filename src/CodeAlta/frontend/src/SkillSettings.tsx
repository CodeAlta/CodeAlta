import { Fragment, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Button, Card, CardList, FormGroup, HTMLSelect, InputGroup, NonIdealState, PopoverNext, SegmentedControl, Switch, Tag } from "@blueprintjs/core";
import { projectFiles, skills, type SkillsDetailResponse, type SkillsEntry, type SkillsFolder, type SkillsMcpContentResponse, type SkillsMcpEntry, type SkillsMcpListResponse,
  type SkillsMcpServer } from "#neoastra";
import { folderPickNotice, type FolderPick } from "./folderPicker";
import { showToast } from "./appToaster";
import { foldersOf, skillFolderNotice, skillFolderScopes, skillFolderStateLabel, type SkillFolderScope } from "./skillFolders";
import { AppIcon } from "./AppIcon";
import { formatFileSize } from "./editor/editorDocuments";
import { skillReadOnly } from "./fileTabs";
import { MarkdownContent } from "./MarkdownContent";
import { PluginProblems } from "./PluginSettings";
import { skillInstructions } from "./skillDetail";
import { SettingsFileLocation, SettingsFileLocations, type SettingsFiles } from "./SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "./settingsFiles";
import { RemoveButton, ScopeChoice, SettingsPage, SettingsUnavailable, useSettingsEditor, type SettingsProject } from "./SettingsPage";
import { settingsFailure, type SettingsScope } from "./settingsEditing";
import { useShellLanguage } from "./shellLanguage";
import type { MessageKey } from "./localization";
import { ResourceSpaceChip, type ResourceSpaces } from "./spaces/SpaceChips";
import { useRowWindow } from "./rowWindow";
import { skillSourceLabels } from "./skillSources";
import { McpServerIcon, SkillOriginIcon, skillOriginName, SkillProvenanceTag, skillScopeLabel, SkillSourceIcon, skillSourceTitle } from "./skillProvenance";
import { arrangeSkills, filterMcpServers, filterSkills, groupSkills, originSources, persistSkillArrangement, restoreSkillArrangement, skillArrangementKey, skillLayout, skillOrigins,
  skillStats, textWidensHostFilter, type LocalSkillOrigin, type SkillArrangement, type SkillFilter, type SkillOrigin, type SkillStats, type SkillStatus } from "./skillView";

/** Where a skill comes from, as its tag says it. */
export { skillSourceLabels };

/** Whether a skill comes from a project, which it follows into the spaces of the project: it has no spaces of its own. */
export const projectSkillSource = (source: string) => source.startsWith("Project");

/**
 * Whether a skill has no spaces of its own: a skill of a project follows its project into its spaces, and one of a
 * folder added for a space is read in that space alone.
 */
export const spacelessSkillSource = (source: string) => projectSkillSource(source) || source === "SpaceFolder";

/** Whether a skill is removed from here: one of a CodeAlta folder or of the common folder, of the user or of a project. */
export const skillRemovable = (source: string) => ["UserAlta", "ProjectAlta", "UserCommon", "ProjectCommon"].includes(source);

/** Enablement is still name-based: malformed metadata is inspectable/removable, but cannot write an invalid slug. */
export const skillToggleable = (name: string) => {
  const normalized = name.trim().toLowerCase();
  return normalized.length <= 64 && /^[\p{L}\p{Nd}]+(?:-[\p{L}\p{Nd}]+)*$/u.test(normalized);
};
const inheritedSkill = (skill: SkillsEntry) => skill.scope === "Inherited";
const canToggle = (skill: SkillsEntry, globalBulk = false) =>
  !inheritedSkill(skill) && (globalBulk || !skill.disabledByRepository) && skillToggleable(skill.name);

/** The folder of a skill, as the code editor opens on it: the id the host gave it, its path and the name of the skill. */
export type SkillFolder = Readonly<{ id: string; path: string; name: string }>;

/** The marks of a skill that say how it is called and how much: by the user alone, by the model alone, and its recent loads. */
function SkillInvocationTags({ skill }: { skill: SkillsEntry }) {
  const { t } = useShellLanguage();
  return <>
    {skill.disableModelInvocation && <Tag minimal round data-skill-mark="manual" icon={<AppIcon name="hand" size={12} />}
      title={t("The model does not load this skill by itself: call it with /{name}.", { name: skill.name })}>{t("Manual only")}</Tag>}
    {!skill.userInvocable && <Tag minimal round data-skill-mark="model" icon={<AppIcon name="assistant" size={12} />}
      title={t("Not offered in the / picker: the model loads it when a task matches.")}>{t("Model only")}</Tag>}
    {skill.recentUses > 0 && <Tag minimal round data-skill-mark="used" icon={<AppIcon name="history" size={12} />}
      title={t("Times loaded in the last 28 days in this space: {count}", { count: skill.recentUses })}>{t("Used {count}×", { count: skill.recentUses })}</Tag>}
  </>;
}

/**
 * What the selected skill is, where it comes from and what its SKILL.md tells the agent: its header names it with the
 * icon of its folder, its actions and its marks, and its facts are its folder, its file and the fields of its frontmatter.
 * Its folder opens in the code editor: to be edited when the skill is one of the user or of a project, to be read otherwise.
 */
export function SkillDetail({ skill, detail, failed, onEdit, onDelete, disabled, platform, onReveal, spaceScope = null }: {
  skill: SkillsEntry; detail: SkillsDetailResponse | undefined; failed: boolean; onEdit?: (folder: SkillFolder) => void;
  /** The spaces of the skills of the user, which the header shows and changes; null with the default space alone. */
  spaceScope?: ResourceSpaces;
  /** Removes the skill: its folder goes to the trash. Without it, and for a skill that is not the user's to remove, there is no red button. */
  onDelete?: (skill: SkillsEntry) => void;
  disabled?: boolean;
  /** The system, which names its file manager; null where a file cannot be shown. */
  platform?: string | null;
  /** Shows the folder of the skill, or a file of it, in the file manager. */
  onReveal?: (folder: SkillFolder, path: string) => void;
}) {
  const { t } = useShellLanguage();
  const inherited = inheritedSkill(skill), readOnly = inherited || skillReadOnly(skill.source), name = skill.title || skill.name;
  const facts: [MessageKey, string | null | undefined][] = !detail ? [] : [
    ["Overridden by", detail.shadowedBy], ["License", detail.license],
    ["Compatibility", detail.compatibility], ["Allowed tools", detail.allowedTools]];
  const folder = detail?.folder && detail.skillRootPath ? { id: detail.folder, path: detail.skillRootPath, name: skill.name } : null;
  // The folder of the skill and its SKILL.md: both open the code editor on that folder.
  const places: [MessageKey, string | null | undefined, string][] = !detail ? [] : [["Folder", detail.skillRootPath, ""], ["Skill file", detail.skillFilePath, "SKILL.md"]];
  // How the skill runs, in the words of its frontmatter.
  const execution = !detail ? [] : ([["context", detail.context], ["agent", detail.agent], ["model", detail.model], ["effort", detail.effort]] as const).filter(([, value]) => !!value);
  const paths = detail?.paths ?? [];
  const instructions = detail?.content ? skillInstructions(detail.content) : "";
  const sourceTitle = skillSourceTitle(t, skill);
  return <section className="skill-detail" aria-label={t("Details for {name}", { name })}>
    <header>
      <span className="skill-detail-title"><span className="skill-detail-logo" role="img" aria-label={sourceTitle} title={sourceTitle}><SkillSourceIcon source={skill.source} size={20} /></span>
        <h2>{name}</h2></span>
      <span className="skill-detail-actions">
        {!spacelessSkillSource(skill.source) && skillToggleable(skill.name)
          && <ResourceSpaceChip scope={spaceScope} kind="skill" resourceKey={skill.name} name={name} disabled={disabled} />}
        {detail?.folder && detail.skillRootPath && onEdit && <Button size="small" icon={<AppIcon name="code" size={15} />}
          aria-label={t(readOnly ? "View the files of {name}" : "Edit {name}", { name })}
          title={t(readOnly ? "Open in the code editor" : "Edit in the code editor")}
          onClick={() => onEdit({ id: detail.folder!, path: detail.skillRootPath!, name: skill.name })}>{t(readOnly ? "View files" : "Edit")}</Button>}
        {!inherited && onDelete && skillRemovable(skill.source) && !detail?.linked && <RemoveButton text name={name} disabled={disabled} onRemove={() => onDelete(skill)} />}</span>
      <span className="skill-detail-badges"><SkillProvenanceTag skill={skill} />
        <Tag minimal round intent={skill.enabled ? "success" : "none"}>{t(skill.disabledByRepository ? "Disabled by repository" : skill.enabled ? "Enabled" : "Disabled")}</Tag>
        <SkillInvocationTags skill={skill} />
        {/* A skill that is called by hand is kept from the model on purpose: nothing to warn about. */}
        {detail && !detail.modelVisible && skill.enabled && !skill.disableModelInvocation && <Tag minimal round intent="warning">{t("Not offered to the model")}</Tag>}
        {skill.shadowed && <Tag minimal round intent="warning">{t("Overridden")}</Tag>}
        {!skill.valid && <Tag minimal round intent="danger">{t("Invalid")}</Tag>}
        {detail?.linked && <Tag minimal round title={t("This skill is reached through a symbolic link: edit or remove it in the folder the link leads to.")}>{t("Linked")}</Tag>}</span></header>
    <p className="skill-detail-description">{skill.description}</p>
    {failed && <p role="alert" className="error-text">{t("The skill details could not be read.")}</p>}
    {detail && <>
      <dl className="skill-detail-facts">
        {places.filter(([, value]) => !!value).map(([label, value, path]) => <div key={label}><dt>{t(label)}</dt><dd>
          <SettingsFileLocation path={value!} readOnly={readOnly} platform={platform} onOpen={folder && onEdit ? () => onEdit(folder) : undefined}
            onReveal={folder && onReveal ? () => onReveal(folder, path) : undefined} /></dd></div>)}
        {detail.argumentHint && <div data-skill-fact="argument-hint"><dt>{t("Argument hint")}</dt><dd><code>{detail.argumentHint}</code></dd></div>}
        {detail.whenToUse && <div data-skill-fact="when-to-use"><dt>{t("When to use")}</dt><dd>{detail.whenToUse}</dd></div>}
        {paths.length > 0 && <div data-skill-fact="paths"><dt>{t("Applies to")}</dt><dd>{paths.map(path => <code key={path}>{path}</code>)}</dd></div>}
        {execution.length > 0 && <div data-skill-fact="execution"><dt>{t("Execution")}</dt><dd>{execution.map(([key, value]) =>
          <span key={key} className="skill-detail-pair"><span className="bp6-text-muted">{key}</span> <code>{value}</code></span>)}</dd></div>}
        {facts.filter(([, value]) => !!value).map(([label, value]) => <div key={label}><dt>{t(label)}</dt><dd><code>{value}</code></dd></div>)}
        {detail.relatedFiles.length > 0 && <div><dt>{t("Related files")}</dt><dd>{detail.relatedFiles.map(file => <code key={file.path}>{file.path}</code>)}
          {detail.relatedFilesOmitted > 0 && <span className="bp6-text-muted">+{detail.relatedFilesOmitted}</span>}</dd></div>}
      </dl>
      {detail.diagnostics.length > 0 && <ul className="skill-detail-diagnostics" aria-label={t("Diagnostics")}>
        {detail.diagnostics.map((item, index) => <li key={index} data-severity={item.severity.toLowerCase()}><strong>{item.code}</strong> {item.message}</li>)}</ul>}
      {instructions ? <article className="skill-detail-instructions" aria-label="SKILL.md"><MarkdownContent source={instructions} document /></article>
        : <p className="bp6-text-muted">{t(detail.contentTruncated ? "The skill file is too large to show." : "The skill file has no instructions.")}</p>}
      {instructions && detail.contentTruncated && <p className="bp6-text-muted">{t("Only the beginning of the skill file is shown.")}</p>}
    </>}
  </section>;
}

/**
 * The heading of a group of the list: the icon of where its skills come from, its name and how many of them are enabled.
 * With `onCollapse` it folds its rows away, by a click anywhere on it or by its button.
 */
function SkillGroupHeading({ group, icon, title, enabled, total, collapsed = false, onCollapse, measure }: {
  /** The key of the group, which is also the key of its row in a list that draws a window of its rows. */
  group: string; icon: ReactNode; title: string; enabled: number; total: number; collapsed?: boolean;
  onCollapse?: (collapsed: boolean) => void; measure?: (element: HTMLElement | null) => void;
}) {
  const { t } = useShellLanguage();
  return <div ref={measure} data-row-key={group} data-skill-group={group} className="skill-group-heading" data-collapsed={collapsed ? "true" : undefined}
    data-collapsible={onCollapse ? "true" : undefined} onClick={onCollapse && (() => onCollapse(!collapsed))}>
    {onCollapse && <button type="button" className="skill-group-toggle settings-own-button" aria-expanded={!collapsed} aria-label={t(collapsed ? "Expand {name}" : "Collapse {name}", { name: title })}>
      <AppIcon name={collapsed ? "chevronRight" : "chevronDown"} size={14} /></button>}
    <span className="skill-group-icon">{icon}</span>
    <h3 className="settings-editor-group">{title}</h3>
    <span className="skill-group-count" title={t("{enabled} of {total} enabled", { enabled, total })}>{enabled}/{total}</span>
  </div>;
}

/** The key of the group of an origin among the rows of the list: no skill has an id that starts so. */
const groupKey = (origin: LocalSkillOrigin) => `#group:${origin}`;

/**
 * Whether the heading of the group of a skill already says whose the skill is: its row then leaves it out. A skill of a
 * space, an inherited one and the plugin of a skill are never said by a heading.
 */
function saidByGroup(skill: SkillsEntry, origin: LocalSkillOrigin): boolean {
  if (inheritedSkill(skill)) return false;
  const scope = skillScopeLabel(skill);
  return origin === "builtin" || origin === "plugin" && !skill.origin || origin === "project" && scope === "Project" || origin === "user" && scope === "User";
}

/**
 * The list of the page: a row per skill with the icon of the folder it is read from, whose it is, its marks, its
 * switch, and the button that opens its folder in the code editor, to be edited when the skill is one of the user or of
 * a project, to be read otherwise. With `grouped` the rows are under a heading per origin, in the order of the page;
 * the headings fold with `onCollapse`. A long list draws only the rows in view (`useRowWindow`), headings included.
 */
export function SkillRows({ skills, empty, selected, disabled, onSelect, onToggle, onEdit, onDelete, spaceScope = null, grouped = false, collapsed, onCollapse }: {
  skills: readonly SkillsEntry[];
  /** The spaces of the skills of the user, which each row shows and changes; null with the default space alone. */
  spaceScope?: ResourceSpaces;
  /** What the list says when it has no skill. */
  empty: MessageKey;
  selected: SkillsEntry | undefined; disabled: boolean;
  onSelect: (skill: SkillsEntry) => void; onToggle: (skill: SkillsEntry, enabled: boolean) => void; onEdit?: (folder: SkillFolder) => void;
  /** Removes a skill of the user or of a project: its folder goes to the trash. Without it the rows have no red button. */
  onDelete?: (skill: SkillsEntry) => void;
  /** Lists the skills under a heading per origin (`groupSkills`). */
  grouped?: boolean;
  /** The origins whose rows are folded away. */
  collapsed?: ReadonlySet<string>;
  /** Folds or unfolds the rows of an origin; without it the headings do not fold. */
  onCollapse?: (origin: string, collapsed: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const items = useMemo(() => grouped
    ? groupSkills(skills).flatMap(group => [{ key: groupKey(group.origin), group, skill: null },
      ...(collapsed?.has(group.origin) ? [] : group.skills.map(skill => ({ key: skill.id, group, skill })))])
    : skills.map(skill => ({ key: skill.id, group: null, skill })), [skills, grouped, collapsed]);
  const keys = useMemo(() => items.map(item => item.key), [items]);
  const rows = useRowWindow(keys);
  const { start, end, before, after } = rows.slice;
  return <CardList compact className="settings-editor-rows settings-editor-list" aria-label={t("Skills")}>
    {rows.windowed && <div ref={rows.anchor} className="row-window-spacer" style={{ height: before }} aria-hidden="true" />}
    {items.slice(start, end + 1).map(({ key, group, skill }) => {
      if (!skill) return <SkillGroupHeading key={key} group={key} measure={rows.measure} icon={<SkillOriginIcon origin={group!.origin} />} title={skillOriginName(t, group!.origin)}
        enabled={group!.enabled} total={group!.skills.length} collapsed={collapsed?.has(group!.origin)} onCollapse={onCollapse && (value => onCollapse(group!.origin, value))} />;
      const inherited = inheritedSkill(skill), readOnly = inherited || skillReadOnly(skill.source), name = skill.title || skill.name;
      const sourceTitle = skillSourceTitle(t, skill), layout = skillLayout(skill.source).layout;
      // A plugin is named, when the host says which: every other skill says whose it is.
      const cue = group && saidByGroup(skill, group.origin) ? null : layout === "plugin" && !inherited && skill.origin ? skill.origin : t(skillScopeLabel(skill));
      return <Card key={key} ref={rows.measure} data-row-key={key} interactive selected={skill === selected} aria-current={skill === selected ? "true" : undefined}
        onClick={event => { if (!(event.target as HTMLElement).closest(".bp6-switch, .bp6-button")) onSelect(skill); }}>
        <span className="settings-editor-logo skill-row-logo" role="img" aria-label={sourceTitle} title={sourceTitle} data-skill-layout={layout}><SkillSourceIcon source={skill.source} size={18} /></span>
        <span className="settings-editor-name"><strong>{name}</strong><small>{skill.description}</small></span>
        <span className="settings-editor-tags">{cue !== null && <span className="skill-row-cue" title={sourceTitle}>{cue}</span>}
          {skill.recentUses > 0 && <span className="skill-row-uses" title={t("Times loaded in the last 28 days in this space: {count}", { count: skill.recentUses })}>{skill.recentUses}×</span>}
          {skill.disableModelInvocation && <Tag minimal round data-skill-mark="manual"
            title={t("The model does not load this skill by itself: call it with /{name}.", { name: skill.name })}>{t("Manual only")}</Tag>}
          {skill.shadowed && <Tag minimal round intent="warning">{t("Overridden")}</Tag>}
          {!skill.valid && <Tag minimal round intent="danger">{t("Invalid")}</Tag>}
          {skill.folder && skill.path && onEdit && <Button variant="minimal" size="small" icon={<AppIcon name="code" size={15} />}
            aria-label={t(readOnly ? "View the files of {name}" : "Edit {name}", { name })} title={t(readOnly ? "Open in the code editor" : "Edit in the code editor")}
            onClick={() => onEdit({ id: skill.folder!, path: skill.path!, name: skill.name })} />}
          {!inherited && onDelete && skillRemovable(skill.source) && <RemoveButton name={name} disabled={disabled} onRemove={() => onDelete(skill)} />}
          {!spacelessSkillSource(skill.source) && skillToggleable(skill.name)
            && <ResourceSpaceChip scope={spaceScope} kind="skill" resourceKey={skill.name} name={name} disabled={disabled} />}
          {skill.disabledByRepository && <Tag minimal round>{t("Disabled by repository")}</Tag>}
          <Switch checked={skill.enabled} disabled={disabled || !canToggle(skill)} aria-label={t("Enable {name}", { name })} onChange={event => onToggle(skill, event.currentTarget.checked)} /></span>
      </Card>; })}
    {rows.windowed && <div className="row-window-spacer" style={{ height: after }} aria-hidden="true" />}
    {skills.length === 0 && <Card><span className="bp6-text-muted">{t(empty)}</span></Card>}
  </CardList>;
}

/**
 * The overview of the page, above its list: how many skills come from each origin, and how many are in each state. Every
 * count is a filter of the list: a click on one lists its skills alone, another click lists them all again. The count of
 * the skills used recently lists the most used first.
 */
export function SkillOverview({ stats, origin, status, arrangement, onOrigin, onStatus, onArrangement }: {
  stats: SkillStats; origin: SkillOrigin | "all"; status: SkillStatus | "all"; arrangement: SkillArrangement;
  onOrigin: (origin: SkillOrigin | "all") => void; onStatus: (status: SkillStatus | "all") => void; onArrangement: (arrangement: SkillArrangement) => void;
}) {
  const { t } = useShellLanguage();
  // An origin without a skill is left out, unless the list is filtered by it.
  const origins = skillOrigins.filter(value => stats.origins[value] > 0 || value === origin);
  const state = (value: SkillStatus, label: MessageKey, count: number, icon: ReactNode, title?: MessageKey) => (count > 0 || value === status || value === "enabled" || value === "disabled")
    && <button key={value} type="button" className="skill-chip" data-skill-status={value} aria-pressed={status === value} title={title && t(title)}
      onClick={() => onStatus(status === value ? "all" : value)}>{icon}<span>{t(label)}</span><span className="skill-chip-count">{count}</span></button>;
  return <div className="skill-overview">
    <div className="skill-chips" role="group" aria-label={t("Where skills come from")}>
      <button type="button" className="skill-chip" data-skill-origin="all" aria-pressed={origin === "all"} onClick={() => onOrigin("all")}>
        <span>{t("All")}</span><span className="skill-chip-count">{stats.total}</span></button>
      {origins.map(value => <button key={value} type="button" className="skill-chip" data-skill-origin={value} aria-pressed={origin === value}
        onClick={() => onOrigin(origin === value ? "all" : value)}><SkillOriginIcon origin={value} size={13} /><span>{skillOriginName(t, value)}</span>
        <span className="skill-chip-count">{stats.origins[value]}</span></button>)}
    </div>
    <div className="skill-chips skill-chips-state" role="group" aria-label={t("State of the skills")}>
      {state("enabled", "Enabled", stats.enabled, <span className="skill-chip-dot" data-state="enabled" />)}
      {state("disabled", "Disabled", stats.disabled, <span className="skill-chip-dot" />)}
      {state("manual", "Manual only", stats.manual, <AppIcon name="hand" size={13} />, "Skills the model does not load by itself: they are called with /name.")}
      {state("issues", "Needs attention", stats.issues, <AppIcon name="warning" size={13} />, "Skills that are overridden or invalid.")}
      {(stats.used > 0 || arrangement === "used") && <button type="button" className="skill-chip" data-skill-arrangement="used" aria-pressed={arrangement === "used"}
        title={t("Skills loaded in the last 28 days in this space. Lists the most used first.")} onClick={() => onArrangement(arrangement === "used" ? "grouped" : "used")}>
        <AppIcon name="history" size={13} /><span>{t("Used recently")}</span><span className="skill-chip-count">{stats.used}</span></button>}
    </div>
  </div>;
}

/** The space the window shows, whose added folders of skills the page lists and changes. */
export type SkillsSpace = Readonly<{ id: string; name: string }> | null;

/** Where the window keeps whether the folders of skills are shown. */
const foldersShownKey = "codealta.desktop.skills.folders.v1";

/** Whether the folders were shown the last time; the first time, they are when the user added some. */
function restoreFoldersShown(byDefault: boolean): boolean {
  try {
    const value = localStorage.getItem(foldersShownKey);
    return value === "shown" ? true : value === "hidden" ? false : byDefault;
  } catch { return byDefault; }
}

/**
 * The folders skills are read from, in one panel that folds to its heading: the folders CodeAlta reads by itself
 * (`files`, each with the icon of the tool whose folder it is), then the folders the user added, for every space, for
 * the space the window shows and for the selected project: a row each with where it is read, its path, how many skills
 * it brings or why none, and the button that takes it out of the list (its files stay where they are). The heading
 * counts both, and its button adds a folder, typed or chosen in the folder dialog of the system.
 */
export function SkillFolderList({ folders, space, project, showSpace, disabled, onAdd, onRemove, pickFolder, files }: {
  folders: readonly SkillsFolder[]; space: SkillsSpace; project: SettingsProject;
  /** Whether the window has more than one space: only then is a folder added for a space. */
  showSpace: boolean;
  disabled: boolean;
  /** Adds a folder; resolves to whether it was added. */
  onAdd: (scope: SkillFolderScope, path: string) => Promise<boolean>;
  onRemove: (folder: SkillsFolder) => void;
  /** Shows the folder dialog of the system; without it, the path is typed. */
  pickFolder?: (initialDirectory: string | null) => Promise<FolderPick>;
  /** The folders CodeAlta reads by itself, as the host lists them; without it the panel lists the added folders alone. */
  files?: SettingsFiles;
}) {
  const { t } = useShellLanguage();
  const scopes = skillFolderScopes(showSpace && !!space, !!project);
  const [draft, setDraft] = useState<{ scope: SkillFolderScope; path: string } | null>(null);
  const scopeLabel = (scope: string) => scope === "Project" ? t("Project: {name}", { name: project?.name ?? "" })
    : scope === "Inherited" ? t("Inherited") : scope === "Space" ? t("Space: {name}", { name: space?.name ?? "" }) : t("Every space");
  const shown = [...foldersOf(folders, "Project"), ...foldersOf(folders, "Inherited"), ...foldersOf(folders, "Space"), ...foldersOf(folders, "Global")];
  const [open, setOpen] = useState(() => restoreFoldersShown(shown.length > 0));
  const show = (next: boolean) => {
    setOpen(next);
    try { localStorage.setItem(foldersShownKey, next ? "shown" : "hidden"); } catch { /* Storage unavailable. */ }
  };
  const standard = files?.locations.length ?? 0;
  // The example is code in the middle of a sentence, wherever a language puts it.
  const [beforeExample, afterExample] = t("For a project, a path relative to its folder works too, such as {example}.", { example: "\u0000" }).split("\u0000");
  async function browse() {
    if (!pickFolder || !draft) return;
    const picked = await pickFolder(draft.path.trim() || null);
    if (picked.status === "ok") { setDraft(current => current && { ...current, path: picked.path }); return; }
    // A desktop without a folder dialog, or a dialog that failed, is never silent: the path can still be typed.
    const notice = folderPickNotice(picked, "type");
    if (notice) showToast({ message: t(notice), intent: "warning", icon: "warning-sign", timeout: 8000 });
  }
  async function add() {
    if (!draft || !draft.path.trim() || disabled) return;
    // The folder that was added is shown, in a panel that was folded too.
    if (await onAdd(draft.scope, draft.path.trim())) { setDraft(null); setOpen(true); }
  }
  return <section className="skill-folders" aria-labelledby="skill-folders-title" data-setting="skills.folders" data-open={open ? "true" : undefined}>
    <header className="skill-folders-heading">
      <button type="button" className="skill-folders-toggle settings-own-button" aria-expanded={open} aria-controls="skill-folders-body"
        aria-label={t(open ? "Hide the skill folders" : "Show the skill folders")} onClick={() => show(!open)}><AppIcon name={open ? "chevronDown" : "chevronRight"} size={14} /></button>
      <h2 id="skill-folders-title" onClick={() => show(!open)}>{t("Skill folders")}</h2>
      <span className="skill-folders-summary bp6-text-muted">{standard > 0 && <span>{t("Read by CodeAlta: {count}", { count: standard })}</span>}
        <span>{shown.length > 0 ? t("Added: {count}", { count: shown.length }) : t("No folder added.")}</span></span>
      {/* A library shared by every space is the usual case: the popover starts there. */}
      <PopoverNext placement="bottom-end" isOpen={!!draft} onInteraction={open => setDraft(open ? draft ?? { scope: "Global", path: "" } : null)}
        content={<div className="settings-editor-popover skill-folders-popover">
          <FormGroup label={t("Folder")} labelFor="skill-folder-path" helperText={<>{t("A folder that holds skill folders, each with its SKILL.md.")}
            {draft?.scope === "Project" && <span className="skill-folders-relative" data-skill-folder-hint="relative">{beforeExample}<code>tools/skills</code>{afterExample}</span>}</>}>
            <InputGroup id="skill-folder-path" autoFocus value={draft?.path ?? ""} spellCheck={false}
              placeholder={t(draft?.scope === "Project" ? "Full path, or relative to the project folder" : "Full path of a folder of skills")}
              onChange={event => setDraft(current => current && { ...current, path: event.target.value })}
              onKeyDown={event => { if (event.key === "Enter") { event.preventDefault(); void add(); } }}
              rightElement={pickFolder && <Button variant="minimal" size="small" disabled={disabled} onClick={() => void browse()}>{t("Browse…")}</Button>} />
          </FormGroup>
          {scopes.length > 1 && <FormGroup label={t("Read for")}>
            <SegmentedControl className="skill-folders-scope" size="small" disabled={disabled} value={draft?.scope ?? "Global"}
              onValueChange={value => setDraft(current => current && { ...current, scope: value as SkillFolderScope })}
              options={scopes.map(scope => ({ value: scope, label: scopeLabel(scope) }))} /></FormGroup>}
          <Button intent="primary" disabled={disabled || !draft?.path.trim()} onClick={() => void add()}>{t("Add folder")}</Button>
        </div>}>
        <Button size="small" icon={<AppIcon name="plus" size={15} />} disabled={disabled} aria-label={t("Add a folder of skills")}>{t("Add folder")}</Button>
      </PopoverNext>
    </header>
    {open && <div id="skill-folders-body" className="skill-folders-body">
      <p className="bp6-text-muted">{t("Skills are read where they are, from the folders added here, besides the folders CodeAlta reads by itself. Sandboxed sessions read them and never write them.")}</p>
      {files && <SettingsFileLocations files={files} disabled={disabled} icon={location => location.id ? <SkillSourceIcon source={location.id} size={12} /> : undefined} />}
      {shown.length > 0 && <div className="settings-file-locations skill-folders-list" role="list" aria-label={t("Skill folders")}>
        {shown.map(folder => { const state = skillFolderStateLabel(folder.state);
          return <div key={`${folder.scope}:${folder.path}`} role="listitem" className="skill-folder" data-state={folder.state}>
            <SettingsFileLocation path={folder.fullPath ?? folder.path} label={<Tag minimal round icon={<AppIcon name="folderInput" size={12} />}>{scopeLabel(folder.scope)}</Tag>} />
            <span className="skill-folder-state">{state ? <Tag minimal round intent="warning" title={t(state.title)}>{t(state.label)}</Tag>
              : <span className="bp6-text-muted">{folder.skills === 1 ? t("1 skill") : t("{count} skills", { count: folder.skills })}</span>}</span>
            {folder.scope !== "Inherited" && <PopoverNext placement="top-end" content={<div className="provider-settings-confirm"><p>{t("Remove {path} from the list? Its files stay where they are.", { path: folder.path })}</p>
              <Button className="bp6-popover-dismiss" intent="danger" disabled={disabled} onClick={() => onRemove(folder)}>{t("Remove from the list")}</Button></div>}>
              <Button variant="minimal" size="small" icon={<AppIcon name="close" size={14} />} disabled={disabled}
                aria-label={`${t("Remove from the list")}: ${folder.path}`} title={t("Remove from the list")} />
            </PopoverNext>}
          </div>; })}
      </div>}
    </div>}
  </section>;
}

/** The key of a skill of an MCP server in the selection of the page: its server and its address. */
export const mcpSkillKey = (skill: Pick<SkillsMcpEntry, "server" | "uri">) => `mcp:${skill.server}:${skill.uri}`;

/** What the user decided about the files of a skill of an MCP server, as its details say it. */
export const mcpApprovalLabels: Readonly<Record<string, MessageKey>> = Object.freeze({
  approved: "Approved", not_approved: "Not approved", changed: "Changed since it was approved", once_only: "Allowed once only" });

/** The key of the group of an MCP server among the groups the page folds. */
export const mcpGroupKey = (server: string) => `mcp:${server}`;

/**
 * The skills the MCP servers publish, below the local ones: a group per server under a heading that names the server,
 * with its logo and how many of its skills are enabled, a row per skill with that logo and its switch. They are read
 * from their server: nothing here edits or removes them. The headings fold with `onCollapse`.
 */
export function McpSkillRows({ servers, selected, disabled, onSelect, onToggle, collapsed, onCollapse }: {
  servers: readonly SkillsMcpServer[];
  /** The key of the selected skill (`mcpSkillKey`), null when a local skill is selected. */
  selected: string | null; disabled: boolean;
  onSelect: (skill: SkillsMcpEntry) => void; onToggle: (skill: SkillsMcpEntry, enabled: boolean) => void;
  /** The servers (`mcpGroupKey`) whose rows are folded away. */
  collapsed?: ReadonlySet<string>;
  /** Folds or unfolds the rows of a server; without it the headings do not fold. */
  onCollapse?: (group: string, collapsed: boolean) => void;
}) {
  const { t } = useShellLanguage();
  if (!servers.length) return null;
  return <CardList compact className="settings-editor-rows settings-editor-list skill-settings-mcp" aria-label={t("Skills from MCP servers")} data-setting="skills.mcp">
    {servers.map(server => { const group = mcpGroupKey(server.server), folded = !!collapsed?.has(group);
      return <Fragment key={server.server}>
        <SkillGroupHeading group={group} icon={<McpServerIcon server={server.server} size={14} />} title={t("From the MCP server {server}", { server: server.server })}
          enabled={server.skills.filter(skill => skill.enabled).length} total={server.skills.length} collapsed={folded} onCollapse={onCollapse && (value => onCollapse(group, value))} />
        {!folded && server.problems.map((problem, index) => <Card key={`problem:${index}`} className="skill-settings-mcp-problem"><span className="error-text">{problem}</span></Card>)}
        {!folded && server.skills.map(skill => { const key = mcpSkillKey(skill), sourceTitle = t("Skill published by the MCP server {server}", { server: skill.server });
          return <Card key={key} data-mcp-skill={key} interactive selected={key === selected} aria-current={key === selected ? "true" : undefined}
            onClick={event => { if (!(event.target as HTMLElement).closest(".bp6-switch, .bp6-button")) onSelect(skill); }}>
            <span className="settings-editor-logo skill-row-logo" role="img" aria-label={sourceTitle} title={sourceTitle} data-skill-layout="mcp"><McpServerIcon server={skill.server} size={18} /></span>
            <span className="settings-editor-name"><strong>{skill.name}</strong><small>{skill.description}</small></span>
            <span className="settings-editor-tags">{skill.namedLikeLocal && <Tag minimal round intent="warning">{t("Named like a local skill")}</Tag>}
              {skill.disabledByRepository && <Tag minimal round>{t("Disabled by {repo}", { repo: skill.disabledByRepository })}</Tag>}
              <Switch checked={skill.enabled} disabled={disabled || !!skill.disabledByRepository} aria-label={t("Enable {name} from {server}", { name: skill.name, server: skill.server })}
                onChange={event => onToggle(skill, event.currentTarget.checked)} /></span>
          </Card>; })}
      </Fragment>; })}
  </CardList>;
}

/** Forgets that the user allowed a skill of an MCP server: its next load asks again. Asks first, beside the button. */
function ForgetApprovalButton({ name, disabled, onForget }: { name: string; disabled?: boolean; onForget: () => void }) {
  const { t } = useShellLanguage();
  return <PopoverNext placement="top-end" content={<div className="provider-settings-confirm"><p>{t("Forget the approval of {name}?", { name })}</p>
    <Button className="bp6-popover-dismiss" intent="danger" disabled={disabled} onClick={onForget}>{t("Forget approval")}</Button></div>}>
    <Button size="small" variant="minimal" disabled={disabled} data-mcp-forget>{t("Forget approval")}</Button>
  </PopoverNext>;
}

/**
 * What a skill of an MCP server is: its description, the fields of its `SKILL.md` (`allowed-tools`, which CodeAlta never
 * acts on, marked ignored), its files and whether the user allowed them. Its `SKILL.md` is read from the server on demand.
 */
export function McpSkillDetail({ skill, disabled, onForget, readContent }: {
  skill: SkillsMcpEntry; disabled?: boolean;
  /** Forgets the approval of the skill; without it, the details offer no such button. */
  onForget?: (skill: SkillsMcpEntry) => void;
  /** Reads the `SKILL.md` of the skill from its server; without it, the details offer no reading. */
  readContent?: (skill: SkillsMcpEntry, signal: AbortSignal) => Promise<SkillsMcpContentResponse>;
}) {
  const { t, locale } = useShellLanguage();
  const [content, setContent] = useState<{ value: SkillsMcpContentResponse | null } | "reading" | null>(null);
  const reading = useRef<AbortController | null>(null);
  useEffect(() => () => reading.current?.abort(), []);
  function toggleContent() {
    reading.current?.abort();
    if (content || !readContent) { reading.current = null; setContent(null); return; }
    const abort = reading.current = new AbortController();
    setContent("reading");
    readContent(skill, abort.signal).then(value => { if (!abort.signal.aborted) setContent({ value }); },
      () => { if (!abort.signal.aborted) setContent({ value: null }); });
  }
  const read = typeof content === "object" && content !== null ? content.value : undefined;
  const instructions = read?.status === "ok" && read.content !== null ? skillInstructions(read.content) : null;
  const fields = skill.frontmatter.filter(field => field.name !== "name" && field.name !== "description");
  const sourceTitle = t("Skill published by the MCP server {server}", { server: skill.server });
  return <section className="skill-detail skill-mcp-detail" aria-label={t("Details for {name}", { name: skill.name })}>
    <header>
      <span className="skill-detail-title"><span className="skill-detail-logo" role="img" aria-label={sourceTitle} title={sourceTitle}><McpServerIcon server={skill.server} size={20} /></span>
        <h2>{skill.name}</h2></span>
      <span className="skill-detail-actions">
        {readContent && <Button size="small" icon={<AppIcon name="eye" size={15} />} data-mcp-show-content onClick={toggleContent}>{t(content ? "Hide content" : "Show content")}</Button>}</span>
      <span className="skill-detail-badges"><Tag minimal round className="skill-provenance-tag" data-skill-layout="mcp" icon={<AppIcon name="server" size={12} />} title={sourceTitle}>{t("MCP · {server}", { server: skill.server })}</Tag>
        <Tag minimal round intent={skill.enabled ? "success" : "none"}>{t(skill.enabled ? "Enabled" : "Disabled")}</Tag>
        {skill.namedLikeLocal && <Tag minimal round intent="warning">{t("Named like a local skill")}</Tag>}
        {skill.dynamic && <Tag minimal round>{t("Generated by its server")}</Tag>}</span></header>
    <p className="skill-detail-description">{skill.description}</p>
    <dl className="skill-detail-facts">
      <div><dt>{t("Address")}</dt><dd><code>{skill.uri}</code></dd></div>
      <div><dt>{t("Approval")}</dt><dd><span data-mcp-approval={skill.approval}>{t(mcpApprovalLabels[skill.approval] ?? "Not approved")}</span>
        {onForget && (skill.approval === "approved" || skill.approval === "changed")
          && <ForgetApprovalButton name={skill.name} disabled={disabled} onForget={() => onForget(skill)} />}</dd></div>
      {fields.map(field => <div key={`field:${field.name}`} data-mcp-field={field.name}><dt>{field.name}</dt><dd><code>{field.value}</code>
        {field.ignored && <Tag minimal round>{t("Ignored")}</Tag>}</dd></div>)}
      {!skill.dynamic && <div><dt>{t("Files")}</dt><dd className="skill-mcp-files">
        <span>{t(skill.fileCount === 1 ? "1 file, {size}" : "{count} files, {size}", { count: skill.fileCount, size: formatFileSize(skill.totalBytes, locale) })}</span>
        {skill.files.map(file => <span key={file.path} data-mcp-file={file.path}><code>{file.path}</code> <span className="bp6-text-muted">{formatFileSize(file.size, locale)}</span></span>)}</dd></div>}
    </dl>
    {content === "reading" && <p role="status" className="bp6-text-muted">{t("Reading the skill…")}</p>}
    {read !== undefined && (instructions === null
      ? <p role="alert" className="error-text">{read?.message || t("The skill could not be read.")}</p>
      : <>
        {!read!.verified && <p className="bp6-text-muted" data-mcp-unverified><Tag minimal round intent="warning">{t("Not verified")}</Tag></p>}
        {instructions ? <article className="skill-detail-instructions" aria-label="SKILL.md"><MarkdownContent source={instructions} document /></article>
          : <p className="bp6-text-muted">{t("The skill file has no instructions.")}</p>}
        {read!.truncated && <p className="bp6-text-muted">{t("Only the beginning of the skill file is shown.")}</p>}
      </>)}
  </section>;
}

const noServers: readonly SkillsMcpServer[] = [];

/**
 * Settings page for skills: the folders they are read from, an overview whose counts filter the list, one list with an
 * enable switch per skill, in groups by origin or sorted, the selected skill's details, bulk actions and skill creation.
 * The folder of a skill is opened in the code editor, and so is the one of a skill that was created. The skills of the
 * MCP servers are listed below the local ones, read from their servers.
 */
export function SkillSettings({ epoch, project, space = null, onEdit, onOpenFile, api = skills, reveal = projectFiles.reveal, filesApi, spaceScope = null, pickFolder }: {
  epoch: string | null; project: SettingsProject;
  /** The space the window shows: the folders added for it are listed and changed here; null for the default space. */
  space?: SkillsSpace;
  /** Shows the folder dialog of the system to add a folder of skills; without it, the path is typed. */
  pickFolder?: (initialDirectory: string | null) => Promise<FolderPick>;
  /** The spaces of the skills of the user, which each row shows and changes; null with the default space alone. */
  spaceScope?: ResourceSpaces;
  /** Opens the folder of a skill in the code editor. */
  onEdit?: (folder: SkillFolder) => void;
  /** Called once the code editor was asked to show a folder of skills: the window leaves Settings. */
  onOpenFile?: () => void;
  api?: typeof skills;
  /** Says where the files of the page are and opens them; the host by default. */
  filesApi?: SettingsFilesApi;
  /** Shows a file of a folder the host names in the file manager. */
  reveal?: typeof projectFiles.reveal;
}) {
  const { t } = useShellLanguage();
  const projectId = project?.id ?? null;
  const spaceId = space?.id ?? null;
  const { listing, loading, busy, notice, setNotice, reload, mutate } = useSettingsEditor(
    options => api.list({ expectedEpoch: epoch, projectId, spaceId }, options), `${epoch}:${projectId}:${spaceId}`);
  const [scope, setScope] = useState<SettingsScope>("Global");
  const [filter, setFilter] = useState("");
  const [origin, setOrigin] = useState<SkillOrigin | "all">("all");
  const [status, setStatus] = useState<SkillStatus | "all">("all");
  const [arrangement, setArrangement] = useState<SkillArrangement>(() => restoreSkillArrangement(() => localStorage.getItem(skillArrangementKey)));
  const arrange = (next: SkillArrangement) => { setArrangement(next); persistSkillArrangement(value => localStorage.setItem(skillArrangementKey, value), next); };
  // The groups whose rows are folded away: the origins of the local skills, and the MCP servers (`mcpGroupKey`).
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set());
  const collapse = (group: string, folded: boolean) => setCollapsed(current => {
    const next = new Set(current);
    if (folded) next.add(group); else next.delete(group);
    return next;
  });
  const [draft, setDraft] = useState<{ name: string; description: string } | null>(null);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [detail, setDetail] = useState<{ id: string; epoch: string | null; projectId: string | null; listing: typeof listing; value: SkillsDetailResponse | null }>();
  const writeScope: SettingsScope = project ? scope : "Global";
  const files = useSettingsFiles({ page: "skills", epoch, projectId, revision: listing, onOpened: onOpenFile, setNotice, api: filesApi });
  const revealSkill = (folder: SkillFolder, path: string) => void reveal({ expectedEpoch: epoch, projectId: folder.id, path }, { timeoutMilliseconds: 15000 })
    .then(result => { if (result.status !== "ok") setNotice({ key: "The file manager could not be opened.", intent: "warning" }); },
      () => setNotice({ key: "The file manager could not be opened.", intent: "warning" }));
  const all = listing?.skills ?? [];
  const skillFilter = useMemo<SkillFilter>(() => ({ text: filter, origin, status }), [filter, origin, status]);
  // The local skills the filter keeps, in the order the list shows them: the first one is selected first.
  const shown = useMemo(() => arrangeSkills(filterSkills(all, skillFilter), arrangement), [all, skillFilter, arrangement]);
  const selected = shown.find(skill => skill.id === selectedId) ?? shown[0];
  const id = selected?.id, source = selected?.source;
  useEffect(() => {
    if (!id || !source) return;
    const abort = new AbortController();
    void api.detail({ expectedEpoch: epoch, projectId, id, name: null, source, spaceId }, { signal: abort.signal, timeoutMilliseconds: 15000 })
      .then(value => { if (!abort.signal.aborted) setDetail({ id, epoch, projectId, listing, value: value.status === "ok" ? value : null }); },
        () => { if (!abort.signal.aborted) setDetail({ id, epoch, projectId, listing, value: null }); });
    return () => abort.abort();
  }, [api, epoch, projectId, spaceId, id, source, listing]);
  const shownDetail = selected && detail?.id === selected.id && detail.epoch === epoch && detail.projectId === projectId && detail.listing === listing ? detail : undefined;
  // The skills of the MCP servers are read beside the local listing, and again with it: a failure here leaves the local
  // list as it is.
  const [mcp, setMcp] = useState<{ key: string; value: SkillsMcpListResponse | null }>();
  const mcpKey = `${epoch}:${projectId}`;
  useEffect(() => {
    if (!listing) return;
    const abort = new AbortController();
    void api.listMcp({ expectedEpoch: epoch, projectId, spaceId: null }, { signal: abort.signal, timeoutMilliseconds: 20000 })
      .then(value => { if (!abort.signal.aborted) setMcp({ key: mcpKey, value }); }, () => { if (!abort.signal.aborted) setMcp({ key: mcpKey, value: null }); });
    return () => abort.abort();
  }, [api, epoch, projectId, listing]);
  const mcpListing = mcp?.key === mcpKey ? mcp.value : undefined;
  const mcpListed = mcpListing?.status === "ok" ? mcpListing.servers : noServers;
  const mcpServers = useMemo(() => filterMcpServers(mcpListed, skillFilter), [mcpListed, skillFilter]);
  // The overview counts every skill listed, whatever the list is filtered by.
  const stats = useMemo(() => skillStats(all, mcpListed.flatMap(server => server.skills)), [all, mcpListed]);
  const [selectedMcpKey, setSelectedMcpKey] = useState<string | null>(null);
  // A skill of a server is shown when it was chosen, or when no local skill is listed.
  const mcpSkills = mcpServers.flatMap(server => server.skills);
  const selectedMcp = (selectedMcpKey === null ? undefined : mcpSkills.find(skill => mcpSkillKey(skill) === selectedMcpKey)) ?? (shown.length ? undefined : mcpSkills[0]);
  const toggleMcp = (skill: SkillsMcpEntry, enabled: boolean) => void mutate(() => api.setMcpEnabled(
    { expectedEpoch: epoch, projectId, scope: skill.inheritedServer ? "Project" : writeScope, server: skill.server, uri: skill.uri, name: skill.name, enabled }, { timeoutMilliseconds: 30000 }));
  const forgetMcp = (skill: SkillsMcpEntry) => void mutate(() => api.forgetMcpApproval({ expectedEpoch: epoch, projectId, server: skill.server, uri: skill.uri }, { timeoutMilliseconds: 30000 }));
  // Reading the `SKILL.md` may start its server.
  const readMcp = (skill: SkillsMcpEntry, signal: AbortSignal) => api.mcpContent({ expectedEpoch: epoch, projectId, server: skill.server, uri: skill.uri }, { signal, timeoutMilliseconds: 120000 });
  // The switch shows the effective state; a change is written to the chosen scope. Invalid names have no switch
  // action and are left out of bulk writes, without losing their detail or remove actions. The bulk switches name the
  // filter (its text, its origin and its state), not the skills: the host switches every skill it matches, those
  // beyond the listing limit included. They switch local skills only: none when the list is filtered to the MCP servers.
  const omitted = listing?.omitted ?? 0;
  const hasToggle = shown.some(skill => canToggle(skill, writeScope === "Global"));
  const noBulk = origin === "mcp" || (!hasToggle && omitted === 0);
  const toggle = (skill: SkillsEntry, enabled: boolean) => {
    if (canToggle(skill)) void mutate(() => api.setEnabled({ expectedEpoch: epoch, projectId, scope: writeScope, name: skill.name, enabled }, { timeoutMilliseconds: 30000 }));
  };
  const toggleAll = (enabled: boolean) => {
    if (noBulk) return;
    // A text that finds skills by where they come from is not one the host reads so: the skills shown are named instead.
    if (textWidensHostFilter(shown, filter.trim().toLowerCase())) {
      const names = [...new Set(shown.filter(skill => canToggle(skill, writeScope === "Global")).map(skill => skill.name))];
      if (names.length) void mutate(() => api.setAllEnabled({ expectedEpoch: epoch, projectId, scope: writeScope, names, enabled }, { timeoutMilliseconds: 30000 }));
      return;
    }
    void mutate(() => api.setMatchingEnabled({ expectedEpoch: epoch, projectId, scope: writeScope, query: filter.trim(), enabled, spaceId,
      sources: origin === "all" ? null : [...originSources(origin)], state: status === "all" ? null : status }, { timeoutMilliseconds: 30000 }));
  };
  const remove = (skill: SkillsEntry) => void mutate(() => api.delete({ expectedEpoch: epoch, projectId, id: skill.id, name: null, source: skill.source, spaceId }, { timeoutMilliseconds: 120000 }), "Removed.");
  // A folder of skills is added to or taken out of the list of its scope; nothing of it is changed on the disk.
  const addFolder = (scope: SkillFolderScope, path: string) => mutate(() => api.addFolder({ expectedEpoch: epoch, projectId, spaceId, scope, path }, { timeoutMilliseconds: 30000 }),
    "Folder added.", skillFolderNotice);
  const removeFolder = (folder: SkillsFolder) => void mutate(() => api.removeFolder({ expectedEpoch: epoch, projectId, spaceId, scope: folder.scope, path: folder.path },
    { timeoutMilliseconds: 30000 }), "Folder removed from the list.", skillFolderNotice);
  const draftProblem: MessageKey | null = !draft ? null : !/^[a-z0-9][a-z0-9-]{0,63}$/.test(draft.name.trim()) ? "Use lowercase letters, digits and dashes for the skill name."
    : all.some(skill => !inheritedSkill(skill) && skill.name === draft.name.trim()) ? "A skill with this name already exists." : !draft.description.trim() ? "Describe when the skill should be used." : null;
  async function create() {
    if (!draft || draftProblem || busy) return;
    setNotice(null);
    try {
      const result = await api.create({ expectedEpoch: epoch, projectId, scope: writeScope, name: draft.name.trim(), description: draft.description.trim() }, { timeoutMilliseconds: 30000 });
      const failure = settingsFailure(result.status, result.message);
      setNotice(failure ?? { key: "Skill created. Edit its SKILL.md to add instructions.", intent: "success" });
      if (!failure) { setDraft(null); reload(); }
      if (!failure && result.folder && result.path) onEdit?.({ id: result.folder, path: result.path, name: result.name ?? draft.name.trim() });
    } catch { setNotice(settingsFailure("write_failed")); }
  }

  return <SettingsPage className="skill-settings" label={t("Skills")} group="Agent & models" title="Skills" description="Reusable instructions an agent loads when a task matches."
    notice={notice} loading={loading} busy={busy} onReload={() => { reload(); spaceScope?.refresh?.(); }}
    actions={<PopoverNext placement="bottom-end" isOpen={!!draft} onInteraction={open => setDraft(open ? draft ?? { name: "", description: "" } : null)}
      content={<div className="settings-editor-popover">
        <FormGroup label={t("Name")} labelFor="skill-name"><InputGroup id="skill-name" autoFocus value={draft?.name ?? ""} spellCheck={false} placeholder="release-notes"
          onChange={event => setDraft(current => current && { ...current, name: event.target.value })} /></FormGroup>
        <FormGroup label={t("Description")} labelFor="skill-description"><InputGroup id="skill-description" value={draft?.description ?? ""}
          onChange={event => setDraft(current => current && { ...current, description: event.target.value })} /></FormGroup>
        {draftProblem && (draft?.name || draft?.description) && <span className="settings-editor-problem" role="alert">{t(draftProblem)}</span>}
        <Button intent="primary" disabled={!!draftProblem || busy} onClick={() => void create()}>{t(writeScope === "Project" ? "Create in project" : "Create")}</Button>
      </div>}>
      <Button intent="primary" icon={<AppIcon name="plus" size={15} />} disabled={!listing || busy}>{t("New skill")}</Button></PopoverNext>}>
    {!listing ? <SettingsUnavailable loading={loading} icon="skill" title="Skills unavailable" /> : <>
      {/* A configuration file that could not be read: the skills are listed as if it disabled none. */}
      <PluginProblems problems={listing.problems ?? []} omitted={0} files={files} />
      <SkillFolderList folders={listing.folders ?? []} space={space} project={project} showSpace={!!spaceScope} disabled={busy}
        onAdd={addFolder} onRemove={removeFolder} pickFolder={pickFolder} files={files} />
      <SkillOverview stats={stats} origin={origin} status={status} arrangement={arrangement} onOrigin={setOrigin} onStatus={setStatus} onArrangement={arrange} />
      <div className="settings-editor-toolbar">
        <InputGroup className="settings-editor-filter" type="search" size="small" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} value={filter}
          placeholder={t("Filter skills")} aria-label={t("Filter skills")} onChange={event => setFilter(event.target.value)} />
        <HTMLSelect minimal className="skill-arrangement" aria-label={t("Arrange the list")} value={arrangement} onChange={event => arrange(event.target.value as SkillArrangement)}>
          <option value="grouped">{t("Grouped by origin")}</option><option value="name">{t("By name")}</option><option value="used">{t("Most used first")}</option>
        </HTMLSelect>
        <ScopeChoice value={scope} project={project} disabled={busy} onChange={setScope} />
        <span className="settings-editor-spacer" />
        <span className="skill-settings-bulk" title={origin === "mcp" ? t("Enable all and Disable all switch local skills: a skill of an MCP server is switched in its row.") : undefined}>
          <Button size="small" disabled={busy || noBulk} onClick={() => toggleAll(true)}>{t("Enable all")}</Button>
          <Button size="small" disabled={busy || noBulk} onClick={() => toggleAll(false)}>{t("Disable all")}</Button></span>
      </div>
      {omitted > 0 && <p className="bp6-text-muted skill-settings-omitted" role="status">
        {t("{count} more skills are not listed here. Enable all and Disable all act on them too when they match the filter.", { count: omitted })}</p>}
      <div className="settings-editor-layout skill-settings-layout">
        <div className="skill-settings-lists" data-setting="skills.list">
          {/* A list filtered to the MCP servers has no local rows, unless it has nothing to show at all. */}
          {(origin !== "mcp" || mcpServers.length === 0) && <SkillRows spaceScope={spaceScope} skills={shown} empty={stats.total ? "No skill matches the filter." : "No skills were found."}
            selected={selectedMcp ? undefined : selected} disabled={busy} grouped={arrangement === "grouped"} collapsed={collapsed} onCollapse={collapse}
            onSelect={skill => { setSelectedId(skill.id); setSelectedMcpKey(null); }} onToggle={toggle} onEdit={onEdit} onDelete={remove} />}
          <McpSkillRows servers={mcpServers} selected={selectedMcp ? mcpSkillKey(selectedMcp) : null} disabled={busy} collapsed={collapsed} onCollapse={collapse}
            onSelect={skill => setSelectedMcpKey(mcpSkillKey(skill))} onToggle={toggleMcp} />
          {mcpListing !== undefined && (mcpListing === null || !["ok", "unavailable"].includes(mcpListing.status))
            && <p className="bp6-text-muted skill-settings-mcp-failed" role="status">{t("The skills of the MCP servers could not be read.")}</p>}
        </div>
        {selectedMcp ? <McpSkillDetail key={`${epoch}:${projectId}:${mcpSkillKey(selectedMcp)}`} skill={selectedMcp} disabled={busy} onForget={forgetMcp} readContent={readMcp} />
          : selected ? <SkillDetail key={`${epoch}:${projectId}:${selected.id}`} spaceScope={spaceScope} skill={selected} detail={shownDetail?.value ?? undefined} failed={shownDetail?.value === null} onEdit={onEdit} onDelete={remove} disabled={busy} platform={files.platform} onReveal={revealSkill} />
          : <NonIdealState icon={<AppIcon name="skill" size={32} />} title={t("No skills were found.")} />}
      </div>
    </>}
  </SettingsPage>;
}
