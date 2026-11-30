import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { Button, HTMLSelect, InputGroup, Tag, TextArea } from "@blueprintjs/core";
import type { WorkspaceProject } from "#neoastra";
import { artifacts as artifactsApi, sessionOperations } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { PluginIcon } from "../pluginButtons/PluginIcon";
import { defaultSessionSettings, startRequest, type SessionSettings, type SessionStartRequest } from "../sessionSettings/sessionSettings";
import type { SessionSettingsApi } from "../sessionSettings/sessionSettingsApi";
import { SessionSettingsChip, useSessionSettingsChoices } from "../sessionSettings/SessionSettingsChip";
import { useShellLanguage } from "../shellLanguage";
import type { RunProvider } from "../workItems/runsWith";
import type { ArtifactTypeCard } from "./ArtifactTypeChoice";
import { artifactNameOf, isArtifactName } from "./catalog/catalogModel";

const favoriteFoldersKey = "codealta.desktop.artifactFavoriteFolders.v1";

type FavoriteFolderMap = Record<string, string[]>;

function readFavoriteFolders(): FavoriteFolderMap {
  try {
    const raw = localStorage.getItem(favoriteFoldersKey);
    if (!raw) return {};
    const parsed = JSON.parse(raw) as unknown;
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) return {};
    const out: FavoriteFolderMap = {};
    for (const [key, list] of Object.entries(parsed as Record<string, unknown>)) {
      if (Array.isArray(list)) out[key] = list.filter((item): item is string => typeof item === "string" && item.length > 0).slice(0, 12);
    }
    return out;
  } catch {
    return {};
  }
}

function writeFavoriteFolders(map: FavoriteFolderMap) {
  try {
    localStorage.setItem(favoriteFoldersKey, JSON.stringify(map));
  } catch { /* Private storage or quota. */ }
}

/** Normalizes a project-relative parent folder path (`""` for root, `"artifacts"`, `"docs/designs"`, etc.). */
export function normalizeRelativeFolder(value: string): string {
  return value.trim().replace(/\\/gu, "/").replace(/^\/+|\/+$/gu, "").replace(/\/{2,}/gu, "/");
}

/** Validates a project-relative parent folder path (empty string = project root, or safe relative segments). */
export function isValidRelativeFolder(value: string): boolean {
  const normalized = normalizeRelativeFolder(value);
  if (!normalized) return true;
  if (normalized.length > 240 || /[\u0000-\u001f\u007f:]/u.test(normalized)) return false;
  return normalized.split("/").every(segment => segment.length > 0 && segment !== "." && segment !== ".." && !segment.startsWith("."));
}

/** Derives a clean short artifact title from a prompt string (first meaningful clause, <= 60 chars). */
export function titleFromPrompt(prompt: string): string {
  const line = prompt.split(/\r?\n/u).map(s => s.trim()).find(Boolean) ?? "";
  const cleaned = line
    .replace(/^(?:please\s+|can you\s+|could you\s+)?(?:create|build|make|design|generate|write|draft)\s+(?:a|an|the|me\s+a|me\s+an)?\s*/iu, "")
    .replace(/[.!?:;]+$/u, "")
    .trim();
  const chosen = cleaned || line;
  if (!chosen) return "";
  const capitalized = chosen.charAt(0).toUpperCase() + chosen.slice(1);
  return capitalized.length <= 60 ? capitalized : `${capitalized.slice(0, 59).trimEnd()}…`;
}

/** Result emitted when the user submits the New Artifact dialog and the artifact is created on disk. */
export type NewArtifactCreated = Readonly<{
  folder: string;
  id: string | null;
  title: string;
  projectId: string;
  subProjectId: string | null;
  type: ArtifactTypeCard;
  sessionKind: string;
  prompt: string;
  sessionSettings: SessionStartRequest | null;
}>;

/**
 * Custom modal dialog for creating a new artifact and launching Artifact Mode (side-by-side dedicated session + live
 * artifact viewer). Lets the user start directly from a prompt (like Claude's "Start with a prompt"), pick the artifact
 * type, choose the target project (favorites and recent projects first), select or create a folder inside the project
 * with favorite folder shortcuts and instant folder search, and configure provider/model/reasoning/agent prompt with
 * the exact same Agent chip and popup used across CodeAlta.
 */
export function NewArtifactDialog({ epoch, spaceId, projects, favoriteProjectIds, recentProjectIds = [], initialProjectId = null, initialTypeId = null, blank = false, providers = [], sessionSettings = null, typesSource, onCreated, onClose }: {
  epoch: string;
  spaceId: string | null;
  /** Repository projects that can hold artifacts (non-archived, non-sub-project, non-machine). */
  projects: readonly WorkspaceProject[];
  favoriteProjectIds: ReadonlySet<string>;
  /** Project IDs ordered by most recent activity, used to pick a smart default project when none is explicit. */
  recentProjectIds?: readonly string[];
  initialProjectId?: string | null;
  initialTypeId?: string | null;
  blank?: boolean;
  /** Enabled providers for the shared Agent chip (provider/model/reasoning/prompt selector). */
  providers?: readonly RunProvider[];
  /** Catalogs for the shared Agent chip for a given project id. */
  sessionSettings?: ((projectId: string, sessionKind: string) => SessionSettingsApi | null) | null;
  typesSource: (projectPath: string | null) => Promise<readonly ArtifactTypeCard[]>;
  onCreated: (created: NewArtifactCreated) => void | Promise<void>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const id = useId();
  const promptRef = useRef<HTMLTextAreaElement>(null);
  const titleRef = useRef<HTMLInputElement>(null);
  const folderSearchRef = useRef<HTMLInputElement>(null);
  const chooseFolderRef = useRef<HTMLButtonElement>(null);
  const returnFocusRef = useRef<HTMLElement | null>(typeof document !== "undefined" && document.activeElement instanceof HTMLElement ? document.activeElement : null);

  // Restore focus to the triggering element when the dialog closes (if still connected).
  useEffect(() => () => {
    const previous = returnFocusRef.current;
    if (previous && previous.isConnected) queueMicrotask(() => previous.focus());
  }, []);

  const orderedProjects = useMemo(() => {
    const recency = new Map(recentProjectIds.map((pid, idx) => [pid, idx]));
    return [...projects].sort((a, b) => {
      const favA = favoriteProjectIds.has(a.id) ? 0 : 1;
      const favB = favoriteProjectIds.has(b.id) ? 0 : 1;
      if (favA !== favB) return favA - favB;
      const recA = recency.get(a.id) ?? Number.MAX_SAFE_INTEGER;
      const recB = recency.get(b.id) ?? Number.MAX_SAFE_INTEGER;
      if (recA !== recB) return recA - recB;
      return a.name.localeCompare(b.name);
    });
  }, [projects, favoriteProjectIds, recentProjectIds]);

  const [projectId, setProjectId] = useState<string>(() => {
    if (initialProjectId && projects.some(p => p.id === initialProjectId)) return initialProjectId;
    return orderedProjects[0]?.id ?? "";
  });
  const selectedProject = useMemo(() => orderedProjects.find(p => p.id === projectId) ?? null, [orderedProjects, projectId]);

  const [types, setTypes] = useState<readonly ArtifactTypeCard[]>([]);
  const [typesLoading, setTypesLoading] = useState(true);
  const [typeId, setTypeId] = useState<string>(initialTypeId ?? "");

  const [prompt, setPrompt] = useState("");
  const [customTitle, setCustomTitle] = useState("");
  const [customSlug, setCustomSlug] = useState<string | null>(null);
  const [parentFolder, setParentFolder] = useState("artifacts");
  const [folderPickerOpen, setFolderPickerOpen] = useState(false);
  const [folderQuery, setFolderQuery] = useState("");

  // Project folder suggestions (existing artifact folders + top-level folders + live folder search).
  const [existingFolders, setExistingFolders] = useState<readonly string[]>([]);
  const [topFolders, setTopFolders] = useState<readonly string[]>([]);
  const [searchedFolders, setSearchedFolders] = useState<readonly string[]>([]);
  const [searchingFolders, setSearchingFolders] = useState(false);
  const [favoritesByProject, setFavoritesByProject] = useState<FavoriteFolderMap>(() => readFavoriteFolders());

  const [creating, setCreating] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [sessionChoice, setSessionChoice] = useState<SessionSettings>(defaultSessionSettings);
  const [agentPromptTouched, setAgentPromptTouched] = useState(false);

  // Focus prompt (default) or title (when "Create blank").
  useEffect(() => {
    const timer = setTimeout(() => {
      if (blank) titleRef.current?.focus();
      else promptRef.current?.focus();
    }, 30);
    return () => clearTimeout(timer);
  }, [blank]);

  // Load artifact types available for the selected project.
  useEffect(() => {
    let alive = true;
    setTypesLoading(true);
    void typesSource(selectedProject?.path ?? null).then(list => {
      if (!alive) return;
      setTypes(list);
      setTypesLoading(false);
      setTypeId(current => {
        if (current && list.some(item => item.id === current)) return current;
        if (initialTypeId && list.some(item => item.id === initialTypeId)) return initialTypeId;
        return list[0]?.id ?? "";
      });
    }, () => { if (alive) { setTypes([]); setTypesLoading(false); } });
    return () => { alive = false; };
  }, [typesSource, selectedProject?.path, initialTypeId]);

  // Load existing artifact parent folders and top folders for the selected project.
  useEffect(() => {
    if (!projectId) { setExistingFolders([]); setTopFolders([]); return; }
    let alive = true;
    void artifactsApi.projectFolders({ expectedEpoch: epoch, projectId }).then(reply => {
      if (!alive || reply.status !== "ok") return;
      setExistingFolders(reply.existingArtifactFolders);
      setTopFolders(reply.topFolders);
    }, () => { /* Fall back to default "artifacts". */ });
    return () => { alive = false; };
  }, [epoch, projectId]);

  // Search project folders via the same fast index used by the `@` reference picker when folder picker is open.
  useEffect(() => {
    if (!folderPickerOpen || !selectedProject) { setSearchedFolders([]); setSearchingFolders(false); return; }
    const controller = new AbortController();
    setSearchingFolders(true);
    const timer = setTimeout(() => {
      void sessionOperations.searchReferences({
        expectedEpoch: epoch,
        sessionId: null,
        projectId: selectedProject.id,
        projectPath: selectedProject.path,
        query: folderQuery.trim(),
      }, { signal: controller.signal, timeoutMilliseconds: 6000 }).then(reply => {
        if (controller.signal.aborted) return;
        setSearchingFolders(false);
        if (reply.status === "ok" || reply.status === "indexing" || reply.status === "incomplete") {
          const dirs = reply.items
            .filter(item => item.directory)
            .map(item => normalizeRelativeFolder(item.path))
            .filter(path => path.length > 0 && isValidRelativeFolder(path));
          setSearchedFolders(dirs);
        }
      }).catch(() => { if (!controller.signal.aborted) setSearchingFolders(false); });
    }, 90);
    return () => { clearTimeout(timer); controller.abort(); };
  }, [folderPickerOpen, selectedProject, epoch, folderQuery]);

  useEffect(() => {
    if (folderPickerOpen) {
      const timer = setTimeout(() => folderSearchRef.current?.focus(), 20);
      return () => clearTimeout(timer);
    }
  }, [folderPickerOpen]);

  const activeType = useMemo(() => types.find(candidate => candidate.id === typeId) ?? types[0] ?? null, [types, typeId]);
  const projectFavorites = useMemo(() => favoritesByProject[projectId] ?? [], [favoritesByProject, projectId]);

  // Shared Agent chip (prompt / provider / model / reasoning / permissions / review / sandbox / options),
  // defaulting the Agent prompt to the active artifact type's dedicated prompt unless the user chose another.
  const settingsApi = useMemo(() => selectedProject && activeType && sessionSettings
    ? sessionSettings(selectedProject.id, `artifact/${activeType.id}`) : null, [selectedProject, activeType, sessionSettings]);
  const settingsChoices = useSessionSettingsChoices(settingsApi, providers, null, sessionChoice);
  const preferredPrompt = agentPromptTouched ? sessionChoice.agentPromptId : activeType?.agentPrompt;
  const effectiveSession: SessionSettings = { ...sessionChoice, agentPromptId: settingsChoices.prompts.some(prompt => prompt.id === preferredPrompt)
    ? preferredPrompt ?? null : settingsChoices.defaultPromptId };

  const toggleFavoriteFolder = (folder: string) => {
    const normalized = normalizeRelativeFolder(folder);
    if (!projectId || !normalized) return;
    setFavoritesByProject(current => {
      const existing = current[projectId] ?? [];
      const next = existing.includes(normalized) ? existing.filter(item => item !== normalized) : [normalized, ...existing].slice(0, 12);
      const updated = { ...current, [projectId]: next };
      writeFavoriteFolders(updated);
      return updated;
    });
  };

  // Suggested quick-pick folder chips: favorites first, then default `artifacts`, then existing artifact folders.
  const quickFolders = useMemo(() => {
    const seen = new Set<string>();
    const list: { path: string; favorite: boolean; existing: boolean }[] = [];
    const add = (raw: string, favorite: boolean, existing: boolean) => {
      const path = normalizeRelativeFolder(raw);
      if (!path || seen.has(path.toLowerCase())) return;
      seen.add(path.toLowerCase());
      list.push({ path, favorite, existing });
    };
    for (const fav of projectFavorites) add(fav, true, existingFolders.some(f => f.toLowerCase() === fav.toLowerCase()));
    add("artifacts", projectFavorites.includes("artifacts"), existingFolders.some(f => f.toLowerCase() === "artifacts"));
    for (const folder of existingFolders) add(folder, projectFavorites.includes(folder), true);
    return list.slice(0, 8);
  }, [projectFavorites, existingFolders]);

  // Combined folder list inside the expandable folder picker.
  const browseFolders = useMemo(() => {
    const seen = new Set<string>();
    const all: string[] = [];
    const push = (raw: string) => {
      const normalized = normalizeRelativeFolder(raw);
      if (!normalized || seen.has(normalized.toLowerCase())) return;
      seen.add(normalized.toLowerCase());
      all.push(normalized);
    };
    for (const fav of projectFavorites) push(fav);
    push("artifacts");
    for (const f of existingFolders) push(f);
    for (const f of searchedFolders) push(f);
    for (const f of topFolders) push(f);
    const needle = normalizeRelativeFolder(folderQuery).toLowerCase();
    return needle ? all.filter(folder => folder.toLowerCase().includes(needle)) : all.slice(0, 40);
  }, [projectFavorites, existingFolders, searchedFolders, topFolders, folderQuery]);

  const typedNewFolder = normalizeRelativeFolder(folderQuery);
  const canCreateTypedFolder = typedNewFolder.length > 0 && isValidRelativeFolder(typedNewFolder)
    && !browseFolders.some(folder => folder.toLowerCase() === typedNewFolder.toLowerCase());

  // Derive title & folder slug cleanly so the user can just type a prompt and press Start!
  const derivedTitle = customTitle.trim() || titleFromPrompt(prompt) || (activeType ? `Untitled ${activeType.name}` : "Untitled Artifact");
  const slugBase = useMemo(() => {
    if (customSlug !== null) return customSlug.trim();
    const fromTitle = customTitle.trim() || titleFromPrompt(prompt);
    if (fromTitle) return artifactNameOf(fromTitle);
    const shortId = Math.random().toString(36).slice(2, 6);
    const prefix = activeType ? artifactNameOf(activeType.id) : "artifact";
    return `${prefix}-${shortId}`;
  }, [customSlug, customTitle, prompt, activeType?.id]);

  const normalizedParent = normalizeRelativeFolder(parentFolder);
  const fullRelativePath = normalizedParent ? `${normalizedParent}/${slugBase || "artifact"}` : (slugBase || "artifact");
  const validSlug = isArtifactName(slugBase);
  const validFolder = isValidRelativeFolder(parentFolder);
  const canSubmit = !creating && !!selectedProject && !!activeType && validSlug && validFolder;

  const submit = async () => {
    if (!canSubmit || !selectedProject || !activeType) return;
    setCreating(true);
    setError(null);
    try {
      const tryCreate = async (slug: string) => {
        const relPath = normalizedParent ? `${normalizedParent}/${slug}` : slug;
        return artifactsApi.create({
          expectedEpoch: epoch,
          projectId: selectedProject.id,
          type: activeType.id,
          name: slug,
          title: derivedTitle.slice(0, 120),
          description: null,
          path: relPath,
        });
      };

      let reply = await tryCreate(slugBase);
      // If the user didn't explicitly type a slug and the auto-derived slug already exists, add a short suffix automatically!
      if (reply.status !== "ok" && customSlug === null && reply.error?.toLowerCase().includes("already")) {
        const suffix = Math.random().toString(36).slice(2, 6);
        const fallbackSlug = `${slugBase.slice(0, 58)}-${suffix}`;
        reply = await tryCreate(fallbackSlug);
      }

      if (reply.status !== "ok" || !reply.folder) {
        setError(reply.error || t("The artifact could not be created."));
        setCreating(false);
        return;
      }

      await onCreated({
        folder: reply.folder,
        sessionKind: reply.sessionKind ?? `artifact/${activeType.id}`,
        id: reply.id ?? null,
        title: reply.title ?? derivedTitle,
        projectId: selectedProject.id,
        subProjectId: reply.subProjectId ?? null,
        type: activeType,
        prompt: prompt.trim(),
        sessionSettings: providers.length > 0 ? startRequest(effectiveSession, settingsChoices.shown) : null,
      });
      onClose();
    } catch {
      setError(t("The artifact could not be created."));
      setCreating(false);
    }
  };

  const handlePromptKeyDown = (event: ReactKeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      void submit();
    }
  };

  const dismiss = () => {
    if (creating) return;
    if (folderPickerOpen) {
      setFolderPickerOpen(false);
      // Keep focus inside the modal dialog so a second Escape closes it cleanly.
      queueMicrotask(() => (chooseFolderRef.current ?? promptRef.current)?.focus());
      return;
    }
    onClose();
  };

  const accent = activeType?.color ?? undefined;

  return <AppWindow className="artifact-app-dialog" titleId={`${id}-heading`} keepOnOutsidePress storageKey="codealta.desktop.window.newArtifact.v1"
    title={<span className="new-artifact-window-title">
      <span className="new-artifact-window-icon" style={accent ? { color: accent } : undefined}>
        <PluginIcon icon={activeType?.icon ?? "panel-top"} size={15} />
      </span>
      {activeType ? t("New {type}", { type: activeType.name }) : t("New artifact")}
    </span>}
    preferredSize={viewport => ({ width: Math.min(620, viewport.width - 40), height: Math.min(folderPickerOpen ? 680 : 520, viewport.height - 40) })}
    minimumSize={{ width: 420, height: 380 }}
    closeLabel={t("Close")} onClose={() => { if (!creating) onClose(); }}
    onCancel={event => { event.preventDefault(); dismiss(); }}
    onKeyDown={event => { event.stopPropagation(); if (event.key === "Escape" && !event.nativeEvent.isComposing) { event.preventDefault(); dismiss(); } }}>
    <form className="new-artifact-dialog" onSubmit={event => { event.preventDefault(); void submit(); }}>
      <div className="new-artifact-body">
      {/* Type selector strip (compact pills when > 1 type, subtle description header always). */}
      {types.length > 1 && <div className="new-artifact-types" role="radiogroup" aria-label={t("Type of artifact")}>
        {types.map(candidate => {
          const active = candidate.id === activeType?.id;
          return <button key={candidate.id} type="button" role="radio" aria-checked={active}
            className="new-artifact-type-pill" data-active={active || undefined} disabled={creating}
            style={active && candidate.color ? { borderColor: candidate.color, color: candidate.color } : undefined}
            onClick={() => { setTypeId(candidate.id); setAgentPromptTouched(false); }}>
            <span style={candidate.color ? { color: candidate.color } : undefined}>
              <PluginIcon icon={candidate.icon ?? "panel-top"} size={14} />
            </span>
            <span>{candidate.name}</span>
          </button>;
        })}
      </div>}
      {activeType && <p className="new-artifact-type-summary">{activeType.description}</p>}

      {/* Primary prompt box — "Start with a prompt". */}
      <div className="new-artifact-prompt-field">
        <label htmlFor={`${id}-prompt`} className="new-artifact-label">
          {t("Start with a prompt")}
          <span className="new-artifact-label-hint">{t("Optional · Ctrl+Enter to start")}</span>
        </label>
        <TextArea id={`${id}-prompt`} inputRef={promptRef} fill rows={3} value={prompt} disabled={creating}
          className="new-artifact-prompt-input"
          placeholder={t("Describe what you want to create — or leave blank to open the artifact studio and prompt there…")}
          onKeyDown={handlePromptKeyDown}
          onChange={event => setPrompt(event.currentTarget.value)} />
      </div>

      {/* Compact Title & Location row. */}
      <div className="new-artifact-meta-grid">
        <div className="new-artifact-field">
          <label htmlFor={`${id}-title`} className="new-artifact-label">{t("Title")}</label>
          <InputGroup id={`${id}-title`} inputRef={titleRef} value={customTitle} maxLength={120} disabled={creating}
            placeholder={derivedTitle} onValueChange={setCustomTitle} />
        </div>
        <div className="new-artifact-field">
          <label htmlFor={`${id}-project`} className="new-artifact-label">{t("Project")}</label>
          <HTMLSelect id={`${id}-project`} fill value={projectId} disabled={creating || orderedProjects.length === 0}
            onChange={event => { setProjectId(event.currentTarget.value); setParentFolder("artifacts"); }}>
            {orderedProjects.length === 0 && <option value="">{t("No project open")}</option>}
            {orderedProjects.map(project => <option key={project.id} value={project.id}>
              {favoriteProjectIds.has(project.id) ? `★ ${project.name}` : project.name}
            </option>)}
          </HTMLSelect>
        </div>
      </div>

      {/* Location / Folder picker inside the chosen project. */}
      <div className="new-artifact-location">
        <div className="new-artifact-location-head">
          <span className="new-artifact-label">{t("Folder in project")}</span>
          <code className="new-artifact-path-preview" title={fullRelativePath}>{fullRelativePath}/</code>
          <Button ref={chooseFolderRef} variant="minimal" size="small" disabled={creating || !selectedProject}
            icon={<AppIcon name={folderPickerOpen ? "chevronDown" : "folder"} size={13} />}
            onClick={() => setFolderPickerOpen(open => !open)}>
            {folderPickerOpen ? t("Hide folders") : t("Choose folder…")}
          </Button>
        </div>

        {/* Quick-pick chips: favorites + default `artifacts` + existing artifact folders. */}
        <div className="new-artifact-folder-chips" aria-label={t("Suggested folders")}>
          {quickFolders.map(folder => {
            const selected = normalizedParent.toLowerCase() === folder.path.toLowerCase();
            return <button key={folder.path} type="button" className="new-artifact-folder-chip"
              data-active={selected || undefined} disabled={creating}
              onClick={() => setParentFolder(folder.path)}>
              {folder.favorite && <AppIcon name="star" size={11} />}
              <span>{folder.path}</span>
            </button>;
          })}
          {!quickFolders.some(f => f.path.toLowerCase() === normalizedParent.toLowerCase()) && normalizedParent && (
            <span className="new-artifact-folder-chip" data-active="true">
              <AppIcon name="folder" size={11} />
              <span>{normalizedParent}</span>
            </span>
          )}
        </div>

        {/* Expandable searchable project folder browser (modeled on `@` reference picker). */}
        {folderPickerOpen && selectedProject && <div className="new-artifact-folder-browser">
          <div className="new-artifact-folder-search-row">
            <div className="new-artifact-folder-col">
              <label htmlFor={`${id}-folder-search`} className="new-artifact-folder-sublabel">{t("Parent folder")}</label>
              <InputGroup id={`${id}-folder-search`} inputRef={folderSearchRef} type="search" value={folderQuery} spellCheck={false} maxLength={240}
                leftIcon={<AppIcon name="search" size={13} className="bp6-icon" />}
                rightElement={searchingFolders ? <ActivitySpinner size={12} /> : undefined}
                placeholder={t("Filter folders or type a path…")}
                onKeyDown={event => {
                  if (event.key === "Enter" && !event.ctrlKey && !event.metaKey) {
                    if (canCreateTypedFolder) {
                      event.preventDefault();
                      setParentFolder(typedNewFolder);
                      setFolderQuery("");
                    } else if (browseFolders.length > 0 && folderQuery.trim()) {
                      event.preventDefault();
                      setParentFolder(browseFolders[0]!);
                      setFolderQuery("");
                    }
                  }
                }}
                onValueChange={setFolderQuery} />
            </div>
            <div className="new-artifact-folder-col">
              <label htmlFor={`${id}-slug`} className="new-artifact-folder-sublabel">{t("Folder name")}</label>
              <InputGroup id={`${id}-slug`} className="new-artifact-slug-input" value={slugBase} maxLength={64} spellCheck={false}
                intent={slugBase && !validSlug ? "danger" : "none"}
                placeholder={t("folder-name")} onValueChange={setCustomSlug} />
            </div>
          </div>
          <div className="new-artifact-folder-list" role="listbox" aria-label={t("Project folders")}>
            {canCreateTypedFolder && <div className="new-artifact-folder-row new-artifact-folder-create" role="option"
              aria-selected={normalizedParent.toLowerCase() === typedNewFolder.toLowerCase()}
              onClick={() => { setParentFolder(typedNewFolder); setFolderQuery(""); }}>
              <AppIcon name="plus" size={14} />
              <span className="new-artifact-folder-row-path">{t("Use folder “{folder}”", { folder: typedNewFolder })}</span>
              <kbd className="new-artifact-kbd">Enter</kbd>
            </div>}
            <div className="new-artifact-folder-row" role="option" aria-selected={normalizedParent === ""}
              onClick={() => setParentFolder("")}>
              <AppIcon name="folder" size={14} />
              <span className="new-artifact-folder-row-path">{t("(Project root)")}</span>
            </div>
            {browseFolders.map(folder => {
              const selected = normalizedParent.toLowerCase() === folder.toLowerCase();
              const isFav = projectFavorites.includes(folder);
              const isExisting = existingFolders.some(item => item.toLowerCase() === folder.toLowerCase());
              return <div key={folder} className="new-artifact-folder-row" role="option" aria-selected={selected}
                onClick={() => setParentFolder(folder)}>
                <AppIcon name="folder" size={14} />
                <span className="new-artifact-folder-row-path">{folder}</span>
                {isExisting && <Tag minimal>{t("Has artifacts")}</Tag>}
                <button type="button" className="icon-button new-artifact-folder-star" data-on={isFav || undefined}
                  aria-label={t(isFav ? "Remove favorite folder {folder}" : "Favorite folder {folder}", { folder })}
                  title={t(isFav ? "Remove from favorite folders" : "Pin as favorite folder")}
                  onClick={event => { event.stopPropagation(); toggleFavoriteFolder(folder); }}>
                  <AppIcon name="star" size={12} />
                </button>
              </div>;
            })}
          </div>
        </div>}
      </div>

      {error && <p className="artifact-modal-error" role="alert">{error}</p>}
      </div>

      <footer className="new-artifact-footer">
        {providers.length > 0 && settingsChoices.provider
          ? <div className="new-artifact-agent-chip">
              <SessionSettingsChip id="new-artifact" providers={providers} choices={settingsChoices} value={effectiveSession}
                disabled={creating} withDefaults={false}
                onChange={next => {
                  if (next.agentPromptId !== effectiveSession.agentPromptId) setAgentPromptTouched(true);
                  setSessionChoice(next);
                }} />
            </div>
          : <span className="new-artifact-mode-hint">
              <AppIcon name="artifact" size={13} />
              <span>{t("Opens side-by-side in Artifact Mode")}</span>
              {activeType?.agentPrompt && <code className="new-artifact-mode-prompt">{activeType.agentPrompt}</code>}
            </span>}
        <div className="new-artifact-footer-actions">
          <Button variant="minimal" disabled={creating} onClick={onClose}>{t("Cancel")}</Button>
          <Button type="submit" intent="primary" loading={creating} disabled={!canSubmit || typesLoading}
            icon={<AppIcon name="artifact" size={14} />}>
            {prompt.trim() ? t("Start in Artifact Mode") : t("Create & open")}
          </Button>
        </div>
      </footer>
    </form>
  </AppWindow>;
}
