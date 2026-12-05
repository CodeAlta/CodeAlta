import { useEffect, useId, useMemo, useRef, useState } from "react";
import { Button, HTMLSelect, InputGroup, Tag } from "@blueprintjs/core";
import type { WorkspaceProject } from "#neoastra";
import { artifacts as artifactsApi, sessionOperations } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon, artifactIconName } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { PluginIcon } from "../pluginButtons/PluginIcon";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactTypeCard } from "./ArtifactTypeChoice";
import { artifactNameOf, isArtifactName } from "./catalog/catalogModel";

const favoriteFoldersKey = "codealta.desktop.artifactFavoriteFolders.v1";

const designSystemStarters: readonly Readonly<{ id: string; label: string; hint: string }>[] = [
  { id: "blank", label: "Empty (start from scratch)", hint: "Blank canvas with Getting Started guide" },
  { id: "swiss-editorial", label: "Sample: Swiss Editorial", hint: "Warm paper, deep ink, vermilion accent" },
  { id: "technical-dark", label: "Sample: Technical Dark", hint: "Deep slate obsidian, cobalt accent, tabular mono" },
  { id: "warm-paper", label: "Sample: Warm Paper", hint: "Alabaster paper, forest sage, soft organic radii" },
  { id: "high-contrast-mono", label: "Sample: High-Contrast Mono", hint: "Stark WCAG AAA monochrome, razor-sharp 2px grid" },
  { id: "executive-deck", label: "Sample: Executive Deck", hint: "Boardroom navy, gold accent, 16:9 presentation focus" },
  { id: "clean-product", label: "Sample: Clean Product", hint: "Neutral SaaS workspace, balanced indigo accent" },
];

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

/** Result emitted when the user submits the New Artifact dialog and the artifact is created on disk. */
export type NewArtifactCreated = Readonly<{
  folder: string;
  id: string | null;
  title: string;
  projectId: string;
  subProjectId: string | null;
  type: ArtifactTypeCard;
  sessionKind: string;
}>;

/**
 * Compact modal dialog for creating a new artifact and opening Artifact Mode (dedicated session on the left where the
 * user writes their prompt and picks model/provider/agent prompt, side-by-side with the live artifact viewer on the right).
 */
export function NewArtifactDialog({ epoch, projects, favoriteProjectIds, recentProjectIds = [], initialProjectId = null, initialTypeId = null, initialUses = null, typesSource, onCreated, onClose }: {
  epoch: string;
  /** Repository projects that can hold artifacts (non-archived, non-sub-project, non-machine). */
  projects: readonly WorkspaceProject[];
  favoriteProjectIds: ReadonlySet<string>;
  /** Project IDs ordered by most recent activity, used to pick a smart default project when none is explicit. */
  recentProjectIds?: readonly string[];
  initialProjectId?: string | null;
  initialTypeId?: string | null;
  /** Optional pre-selected input bindings keyed by slot name (value is provider folder or key). */
  initialUses?: Readonly<Record<string, string>> | null;
  typesSource: (projectPath: string | null) => Promise<readonly ArtifactTypeCard[]>;
  onCreated: (created: NewArtifactCreated) => void | Promise<void>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const id = useId();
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
  const [selectedInputs, setSelectedInputs] = useState<Record<string, string>>(() => ({ ...(initialUses ?? {}) }));
  const [designSystemStarter, setDesignSystemStarter] = useState<string>("blank");

  useEffect(() => {
    const timer = setTimeout(() => titleRef.current?.focus(), 30);
    return () => clearTimeout(timer);
  }, []);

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
  const declaredSlots = useMemo(() => activeType?.inputSlots ?? [], [activeType]);
  const discoveryKey = `${activeType?.id ?? ""}:${selectedProject?.id ?? ""}`;
  const [providersState, setProvidersState] = useState<Readonly<{
    key: string;
    loading: boolean;
    bySlot: Readonly<Record<string, readonly Readonly<{ folder: string; id: string; title: string; projectName?: string | null; sameProject: boolean; swatches?: readonly string[] | null }>[]>>;
  }>>({ key: "", loading: false, bySlot: {} });

  // Discover compatible provider artifacts (same-project first) for each declared input slot of the active type.
  useEffect(() => {
    if (declaredSlots.length === 0) {
      setProvidersState({ key: discoveryKey, loading: false, bySlot: {} });
      return;
    }
    let alive = true;
    setProvidersState({ key: discoveryKey, loading: true, bySlot: {} });
    void Promise.all(declaredSlots.map(async slot => {
      try {
        const res = await artifactsApi.inputsProviders({
          expectedEpoch: epoch,
          acceptedProtocols: [...slot.acceptedProtocols],
          projectId: selectedProject?.id ?? null,
          projectPath: selectedProject?.path ?? null,
          space: null,
        });
        return [slot.slot, res.status === "ok" ? res.providers : []] as const;
      } catch {
        return [slot.slot, []] as const;
      }
    })).then(entries => {
      if (!alive) return;
      const map: Record<string, readonly Readonly<{ folder: string; id: string; title: string; projectName?: string | null; sameProject: boolean; swatches?: readonly string[] | null }>[]> = {};
      for (const [slotName, list] of entries) map[slotName] = list;
      setProvidersState({ key: discoveryKey, loading: false, bySlot: map });
    });
    return () => { alive = false; };
  }, [declaredSlots, discoveryKey, epoch, selectedProject?.id, selectedProject?.path]);

  const providersReady = declaredSlots.length === 0 || (!providersState.loading && providersState.key === discoveryKey);
  const providersBySlot = providersReady ? providersState.bySlot : {};

  const projectFavorites = useMemo(() => favoritesByProject[projectId] ?? [], [favoritesByProject, projectId]);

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

  const defaultSuffix = useMemo(() => Math.random().toString(36).slice(2, 6), []);
  const derivedTitle = customTitle.trim() || (activeType ? `Untitled ${activeType.name}` : "Untitled Artifact");
  const slugBase = useMemo(() => {
    if (customSlug !== null) return customSlug.trim();
    const fromTitle = customTitle.trim();
    if (fromTitle) return artifactNameOf(fromTitle);
    const prefix = activeType ? artifactNameOf(activeType.id) : "artifact";
    return `${prefix}-${defaultSuffix}`;
  }, [customSlug, customTitle, activeType?.id, defaultSuffix]);

  const normalizedParent = normalizeRelativeFolder(parentFolder);
  const fullRelativePath = normalizedParent ? `${normalizedParent}/${slugBase || "artifact"}` : (slugBase || "artifact");
  const validSlug = isArtifactName(slugBase);
  const validFolder = isValidRelativeFolder(parentFolder);
  // Reconcile selected inputs strictly against the current type/project's discovered providers so switching types/projects never submits stale providers.
  const reconciledInputs = useMemo(() => {
    if (!providersReady) return {} as Record<string, string>;
    const out: Record<string, string> = {};
    for (const slot of declaredSlots) {
      const chosen = (selectedInputs[slot.slot] ?? "").trim();
      if (!chosen) continue;
      const providers = providersBySlot[slot.slot];
      if (providers && providers.some(p => p.folder === chosen)) {
        out[slot.slot] = chosen;
      }
    }
    return out;
  }, [declaredSlots, selectedInputs, providersBySlot, providersReady]);
  const hasPendingSelectedOrRequiredSlot = !providersReady && declaredSlots.some(slot => slot.required || (selectedInputs[slot.slot] ?? "").trim().length > 0);
  const hasMissingRequiredSlot = declaredSlots.some(slot => slot.required && !reconciledInputs[slot.slot]);
  const canSubmit = !creating && !!selectedProject && !!activeType && validSlug && validFolder && !hasPendingSelectedOrRequiredSlot && !hasMissingRequiredSlot;

  const submit = async () => {
    if (!canSubmit || !selectedProject || !activeType) return;
    setCreating(true);
    setError(null);
    try {
      const chosenUses = declaredSlots
        .map(slot => ({ slot: slot.slot, key: null, providerRef: reconciledInputs[slot.slot] ?? "" }))
        .filter(item => item.providerRef.length > 0);
      const tryCreate = async (slug: string) => {
        const relPath = normalizedParent ? `${normalizedParent}/${slug}` : slug;
        const inputJson = activeType.id === "design-system" && designSystemStarter !== "blank"
          ? JSON.stringify({ preset: designSystemStarter })
          : null;
        return artifactsApi.create({
          expectedEpoch: epoch,
          projectId: selectedProject.id,
          type: activeType.id,
          name: slug,
          title: derivedTitle.slice(0, 120),
          description: null,
          path: relPath,
          uses: chosenUses.length > 0 ? chosenUses : null,
          inputJson,
        });
      };

      let reply = await tryCreate(slugBase);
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
      });
      onClose();
    } catch {
      setError(t("The artifact could not be created."));
      setCreating(false);
    }
  };

  const dismiss = () => {
    if (creating) return;
    if (folderPickerOpen) {
      setFolderPickerOpen(false);
      queueMicrotask(() => (chooseFolderRef.current ?? titleRef.current)?.focus());
      return;
    }
    onClose();
  };

  const accent = activeType?.color ?? undefined;

  const preferredHeight = folderPickerOpen
    ? 640
    : declaredSlots.length > 0
      ? Math.min(620, 440 + declaredSlots.length * 64)
      : activeType?.id === "design-system"
        ? 500
        : 420;

  return <AppWindow className="artifact-app-dialog" titleId={`${id}-heading`} keepOnOutsidePress storageKey="codealta.desktop.window.newArtifact.v3"
    title={<span className="new-artifact-window-title">
      <span className="new-artifact-window-icon" style={accent ? { color: accent } : undefined}>
        <PluginIcon icon={activeType?.icon ?? artifactIconName} size={15} />
      </span>
      {activeType ? t("New {type}", { type: activeType.name }) : t("New artifact")}
    </span>}
    preferredSize={viewport => ({ width: Math.min(580, viewport.width - 40), height: Math.min(preferredHeight, viewport.height - 40) })}
    minimumSize={{ width: 420, height: 320 }}
    closeLabel={t("Close")} onClose={() => { if (!creating) onClose(); }}
    onCancel={event => { event.preventDefault(); dismiss(); }}
    onKeyDown={event => { event.stopPropagation(); if (event.key === "Escape" && !event.nativeEvent.isComposing) { event.preventDefault(); dismiss(); } }}>
    <form className="new-artifact-dialog" onSubmit={event => { event.preventDefault(); void submit(); }}>
      <div className="new-artifact-body">
        {types.length > 1 && <div className="new-artifact-types" role="radiogroup" aria-label={t("Type of artifact")}>
          {types.map(candidate => {
            const active = candidate.id === activeType?.id;
            return <button key={candidate.id} type="button" role="radio" aria-checked={active}
              className="new-artifact-type-pill" data-active={active || undefined} disabled={creating}
              style={active && candidate.color ? { borderColor: candidate.color, color: candidate.color } : undefined}
              onClick={() => setTypeId(candidate.id)}>
              <span style={candidate.color ? { color: candidate.color } : undefined}>
                <PluginIcon icon={candidate.icon ?? artifactIconName} size={14} />
              </span>
              <span>{candidate.name}</span>
            </button>;
          })}
        </div>}
        {activeType && <p className="new-artifact-type-summary">{activeType.description}</p>}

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

        {activeType?.id === "design-system" && (
          <div className="new-artifact-field">
            <label htmlFor={`${id}-ds-starter`} className="new-artifact-label">Starting point</label>
            <HTMLSelect id={`${id}-ds-starter`} fill value={designSystemStarter} disabled={creating}
              onChange={event => setDesignSystemStarter(event.currentTarget.value)}>
              {designSystemStarters.map(starter => (
                <option key={starter.id} value={starter.id}>
                  {starter.label} — {starter.hint}
                </option>
              ))}
            </HTMLSelect>
          </div>
        )}

        {declaredSlots.length > 0 && (
          <div className="new-artifact-inputs">
            {declaredSlots.map(slot => {
              const providers = providersBySlot[slot.slot] ?? [];
              const localProviders = providers.filter(p => p.sameProject);
              const remoteProviders = providers.filter(p => !p.sameProject);
              const currentVal = selectedInputs[slot.slot] ?? "";
              const chosenProvider = providers.find(p => p.folder === currentVal);
              return (
                <div key={slot.slot} className="new-artifact-input-slot">
                  <div className="new-artifact-input-slot-head">
                    <label htmlFor={`${id}-slot-${slot.slot}`} className="new-artifact-label">
                      {slot.displayName}
                    </label>
                    <Tag minimal intent={slot.required ? "warning" : "none"}>
                      {slot.required ? "Required" : "Optional"}
                    </Tag>
                    {chosenProvider?.swatches && chosenProvider.swatches.length > 0 && (
                      <span className="new-artifact-swatches" aria-hidden="true">
                        {chosenProvider.swatches.slice(0, 5).map((hex, i) => (
                          <span key={i} className="new-artifact-swatch-dot" style={{ background: hex }} />
                        ))}
                      </span>
                    )}
                  </div>
                  <HTMLSelect
                    id={`${id}-slot-${slot.slot}`}
                    fill
                    disabled={creating}
                    value={currentVal}
                    onChange={e => {
                      const val = e.currentTarget.value;
                      setSelectedInputs(prev => ({ ...prev, [slot.slot]: val }));
                    }}
                  >
                    {!slot.required && <option value="">None (use neutral defaults)</option>}
                    {slot.required && !currentVal && <option value="">Select {slot.displayName}…</option>}
                    {localProviders.length > 0 && (
                      <optgroup label="This project">
                        {localProviders.map(p => (
                          <option key={p.folder} value={p.folder}>{p.title}</option>
                        ))}
                      </optgroup>
                    )}
                    {remoteProviders.length > 0 && (
                      <optgroup label="Other projects">
                        {remoteProviders.map(p => (
                          <option key={p.folder} value={p.folder}>
                            {p.title}{p.projectName ? ` (${p.projectName})` : ""}
                          </option>
                        ))}
                      </optgroup>
                    )}
                  </HTMLSelect>
                </div>
              );
            })}
          </div>
        )}

        {error && <p className="artifact-modal-error" role="alert">{error}</p>}
      </div>

      <footer className="new-artifact-footer">
        <span className="new-artifact-mode-hint">
          <AppIcon name="artifact" size={13} />
          <span>{t("Opens side-by-side in Artifact Mode")}</span>
        </span>
        <div className="new-artifact-footer-actions">
          <Button variant="minimal" disabled={creating} onClick={onClose}>{t("Cancel")}</Button>
          <Button type="submit" intent="primary" loading={creating} disabled={!canSubmit || typesLoading}
            icon={<AppIcon name="artifact" size={14} />}>
            {t("Create & open")}
          </Button>
        </div>
      </footer>
    </form>
  </AppWindow>;
}
