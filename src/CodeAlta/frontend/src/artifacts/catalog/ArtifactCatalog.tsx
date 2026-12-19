import { useContext, useEffect, useMemo, useRef, useState } from "react";
import { Button, ButtonGroup, HTMLSelect, InputGroup, Menu, MenuDivider, MenuItem, PopoverNext, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../../ActivitySpinner";
import { AppIcon, artifactIconName } from "../../AppIcon";
import { PluginIcon } from "../../pluginButtons/PluginIcon";
import { useShellLanguage } from "../../shellLanguage";
import { DeleteArtifactDialog, RenameArtifactDialog } from "../ArtifactDialogs";
import { ArtifactShellContext, type ArtifactCardPreview } from "../artifactShell";
import { ArtifactStores, type CatalogPick, type CatalogStoresApi } from "./ArtifactStores";
import {
  artifactNameOf, artifactsOf, chosenProject, createdOf, creationProjects, formatRelativeTime, groupArtifacts,
  isArtifactName, isArtifactZip, isPartial, problemOf, projectsOf, repositoryOf, sortArtifacts, spacesOf, storesOf, typesOf,
  type CatalogAnswer, type CatalogArtifact, type CatalogGroupBy, type CatalogProject, type CatalogSortBy, type CatalogSpace, type CatalogStore, type CatalogType,
} from "./catalogModel";

/** What the catalog asks of the plugin: each is a command of `alta artifact`, run for the person. */
export type CatalogApi = Readonly<{
  context(): Promise<CatalogAnswer>;
  projects(): Promise<CatalogAnswer>;
  types(projectId: string | null): Promise<CatalogAnswer>;
  /** The artifacts of a project or of all of them, narrowed by their type and their words, by where they came from (`project`, `outside`), by the store that keeps them and by the space of their project. */
  list(request: { projectId: string | null; type: string | null; query: string | null; origin: string | null; store: string | null; space: string | null }): Promise<CatalogAnswer>;
  /** The spaces a list is narrowed by. */
  spaces(): Promise<CatalogAnswer>;
  create(request: { name: string; type: string; title: string; projectId: string; path?: string }): Promise<CatalogAnswer>;
  /** Renames an artifact (updates its title and optional description). */
  rename?(request: { folder: string; title: string; description?: string | null }): Promise<CatalogAnswer>;
  /** Deletes an artifact from its project map, optionally deleting its folder on disk. */
  delete?(request: { folder: string; deleteFiles?: boolean }): Promise<CatalogAnswer>;
  /** Installs the copy of an artifact somebody gave the person, from its zip, in a project. */
  install(request: { zip: string; projectId: string }): Promise<CatalogAnswer>;
  open(folder: string): Promise<CatalogAnswer>;
  /** Asks the person for the zip of an artifact with the file dialog of the system; absent where the catalog has none, and the person then writes its path. */
  pickZip?(title: string): Promise<CatalogPick>;
}> & CatalogStoresApi;

const fileNameOf = (path: string) => path.split(/[\\/]/u).at(-1) ?? path;

/** How long the catalog waits after a key before it searches, in milliseconds. */
export const catalogSearchMilliseconds = 250;

const allProjects = "";
const viewStorageKey = "codealta.desktop.artifactCatalogView.v1";
const sortStorageKey = "codealta.desktop.artifactCatalogSort.v1";
const groupStorageKey = "codealta.desktop.artifactCatalogGroup.v1";

type ViewMode = "cards" | "list";

function readPref<T extends string>(key: string, allowed: readonly T[], fallback: T): T {
  try {
    const value = localStorage.getItem(key);
    return value && (allowed as readonly string[]).includes(value) ? (value as T) : fallback;
  } catch {
    return fallback;
  }
}

function writePref(key: string, value: string) {
  try { localStorage.setItem(key, value); } catch { /* Storage unavailable. */ }
}

/**
 * The catalog of artifacts: a clean, spacious gallery with a "Make something new" tile strip (leading straight into
 * Artifact Mode via "Start with a prompt"), directly accessible search, a compact Filter / Sort / Group popover,
 * Card and List views with visual previews, and easy Rename / Delete / Artifact Mode actions.
 */
export function ArtifactCatalog({ api, visible, pluginKey }: { api: CatalogApi; visible: boolean; pluginKey?: string | null }) {
  const { t, locale } = useShellLanguage();
  const shell = useContext(ArtifactShellContext);

  const [tab, setTab] = useState<"artifacts" | "stores">("artifacts");
  const [projects, setProjects] = useState<readonly CatalogProject[]>([]);
  const [contextProjectId, setContextProjectId] = useState<string | null>(null);
  const [projectId, setProjectId] = useState<string | null>(null);
  const [types, setTypes] = useState<readonly CatalogType[]>([]);
  const [type, setType] = useState("");
  const [origin, setOrigin] = useState("");
  const [store, setStore] = useState("");
  const [space, setSpace] = useState("");
  const [stores, setStores] = useState<readonly CatalogStore[]>([]);
  const [spaces, setSpaces] = useState<readonly CatalogSpace[]>([]);
  const [words, setWords] = useState("");
  const [query, setQuery] = useState("");
  const [artifacts, setArtifacts] = useState<readonly CatalogArtifact[] | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [openProblem, setOpenProblem] = useState<string | null>(null);
  const [partial, setPartial] = useState(false);
  const [version, setVersion] = useState(0);

  // View & organization preferences (persisted).
  const [viewMode, setViewMode] = useState<ViewMode>(() => readPref(viewStorageKey, ["cards", "list"] as const, "cards"));
  const [sortBy, setSortBy] = useState<CatalogSortBy>(() => readPref(sortStorageKey, ["recent", "title", "type"] as const, "recent"));
  const [groupBy, setGroupBy] = useState<CatalogGroupBy>(() => readPref(groupStorageKey, ["none", "project", "type"] as const, "none"));
  const [filterOpen, setFilterOpen] = useState(false);
  const [projectPickerOpen, setProjectPickerOpen] = useState(false);
  const [projectSearch, setProjectSearch] = useState("");
  // Fallback inline creation form when rendered standalone without ArtifactShellContext (e.g. unit/browser tests).
  const [fallbackDraft, setFallbackDraft] = useState<Readonly<{ type: CatalogType; title: string; name: string | null; projectId: string }> | null>(null);
  const [creating, setCreating] = useState(false);
  const [createProblem, setCreateProblem] = useState<string | null>(null);

  // Rename & delete modals.
  const [renaming, setRenaming] = useState<CatalogArtifact | null>(null);
  const [deleting, setDeleting] = useState<CatalogArtifact | null>(null);
  const [refreshingBanners, setRefreshingBanners] = useState<ReadonlySet<string>>(() => new Set());
  const [bannerProblem, setBannerProblem] = useState<string | null>(null);

  // Install `.alta-artifact.zip` form.
  const [copy, setCopy] = useState<Readonly<{ zip: string; projectId: string; typed: boolean }> | null>(null);
  const [choosing, setChoosing] = useState(false);
  const [installing, setInstalling] = useState(false);
  const [installProblem, setInstallProblem] = useState<string | null>(null);

  // Lazy visual/text previews for cards (loaded via ArtifactShellContext.cardPreview when available).
  const [previews, setPreviews] = useState<Record<string, ArtifactCardPreview | null>>({});

  const shellVersion = shell?.version ?? 0;
  const shellFilter = shell?.catalogFilter ?? null;
  const appliedFilterRequest = useRef<number | null>(null);

  // When the user clicks a project's "Artifacts" link in the Explorer, switch to the Artifacts tab and filter to that project.
  useEffect(() => {
    if (!shellFilter || appliedFilterRequest.current === shellFilter.requestId) return;
    appliedFilterRequest.current = shellFilter.requestId;
    setTab("artifacts");
    setProjectId(shellFilter.projectId);
  }, [shellFilter]);

  useEffect(() => {
    if (!visible) return;
    let current = true;
    void Promise.all([api.projects(), api.context()]).then(([listed, context]) => {
      if (!current) return;
      const known = projectsOf(listed);
      setProjects(known);
      const ctxRepo = repositoryOf(known, context.projectId)?.id ?? null;
      setContextProjectId(ctxRepo);
      setProjectId(chosen => chosen !== null ? chosen : (shellFilter?.projectId ?? ctxRepo ?? allProjects));
    }, () => { if (current) setProjectId(chosen => chosen ?? shellFilter?.projectId ?? allProjects); });
    return () => { current = false; };
  }, [api, visible, version, shellVersion]);

  const holders = useMemo(() => creationProjects(projects), [projects]);

  useEffect(() => {
    if (projectId === null) return;
    let current = true;
    void api.types(projectId || null).then(answer => {
      if (!current) return;
      const listed = typesOf(answer);
      setTypes(listed);
      setType(asked => asked && !listed.some(candidate => candidate.id === asked) ? "" : asked);
    }, () => { if (current) setTypes([]); });
    return () => { current = false; };
  }, [api, projectId]);

  useEffect(() => {
    const timer = setTimeout(() => setQuery(words.trim()), catalogSearchMilliseconds);
    return () => clearTimeout(timer);
  }, [words]);

  useEffect(() => {
    if (projectId === null || !visible) return;
    let current = true;
    void api.list({ projectId: projectId || null, type: type || null, query: query || null, origin: origin || null, store: store || null, space: space || null }).then(answer => {
      if (!current) return;
      const failed = problemOf(answer);
      setProblem(failed);
      setArtifacts(failed ? [] : artifactsOf(answer));
      setPartial(!failed && isPartial(answer));
    }, () => { if (current) { setProblem("unavailable"); setArtifacts([]); setPartial(false); } });
    return () => { current = false; };
  }, [api, projectId, type, query, origin, store, space, visible, version, shellVersion]);

  useEffect(() => {
    if (!visible) return;
    let current = true;
    void api.stores().then(answer => {
      if (!current || problemOf(answer)) return;
      const listed = storesOf(answer);
      setStores(listed);
      setStore(asked => asked && !listed.some(candidate => candidate.id === asked) ? "" : asked);
    }, () => { /* Ignore optional store listing errors. */ });
    void api.spaces().then(answer => {
      if (!current || problemOf(answer)) return;
      const listed = spacesOf(answer);
      setSpaces(listed);
      setSpace(asked => asked && !listed.some(candidate => candidate.id === asked) ? "" : asked);
    }, () => { /* Ignore optional space listing errors. */ });
    return () => { current = false; };
  }, [api, visible, version]);

  // Track visibility transitions so switching back to or reopening the Artifacts canvas refreshes card previews from disk.
  const [visibleSeq, setVisibleSeq] = useState(0);
  const wasVisibleRef = useRef(false);
  useEffect(() => {
    if (visible && !wasVisibleRef.current) setVisibleSeq(seq => seq + 1);
    wasVisibleRef.current = visible;
  }, [visible]);

  // Load lightweight card previews lazily when in Cards view; re-fetch fresh from disk on reopen, tab switch, Refresh, or metadata change.
  const previewEpoch = `${visibleSeq}:${version}:${shellVersion}`;
  const loadedPreviewKeys = useRef(new Map<string, string>());
  const refreshedPaths = useRef(new Set<string>());
  useEffect(() => {
    if (!visible || viewMode !== "cards" || !shell || !artifacts?.length) return;
    let alive = true;
    const candidates = artifacts.filter((item, index) => index < 48 || refreshedPaths.current.has(item.path));
    const keyOf = (item: CatalogArtifact) => `${previewEpoch}\n${item.updatedAt ?? ""}\n${item.banner ?? ""}`;
    const stale = candidates.filter(item => loadedPreviewKeys.current.get(item.path) !== keyOf(item));
    if (stale.length === 0) return;
    void Promise.all(stale.map(async item => [item, await shell.cardPreview(item.path, { fresh: true })] as const)).then(entries => {
      if (!alive) return;
      for (const [item] of entries) loadedPreviewKeys.current.set(item.path, keyOf(item));
      setPreviews(current => {
        const next = { ...current };
        for (const [item, value] of entries) next[item.path] = value;
        return next;
      });
    });
    return () => { alive = false; };
  }, [visible, viewMode, shell, artifacts, previewEpoch]);

  const changeViewMode = (mode: ViewMode) => { setViewMode(mode); writePref(viewStorageKey, mode); };
  const changeSortBy = (next: CatalogSortBy) => { setSortBy(next); writePref(sortStorageKey, next); };
  const changeGroupBy = (next: CatalogGroupBy) => { setGroupBy(next); writePref(groupStorageKey, next); };

  const projectNames = useMemo(() => new Map(projects.map(project => [project.id, project.name])), [projects]);
  const typeOf = (id: string | null) => types.find(candidate => candidate.id === id) ?? null;

  // Sort (keeping server relevance order when searching unless user picked alphabetical/type) and group.
  const orderedArtifacts = useMemo(() => {
    if (!artifacts) return [];
    if (query && sortBy === "recent") return [...artifacts];
    return sortArtifacts(artifacts, sortBy);
  }, [artifacts, sortBy, query]);

  const effectiveGroupBy: CatalogGroupBy = groupBy;
  const groups = useMemo(() => groupArtifacts(orderedArtifacts, effectiveGroupBy, projects, types, {
    noProject: t("In no project"),
    unknownType: t("Other"),
  }), [orderedArtifacts, effectiveGroupBy, projects, types, t]);

  const show = async (path: string) => {
    try { setOpenProblem(problemOf(await api.open(path))); } catch { setOpenProblem("unavailable"); }
  };
  const open = (artifact: CatalogArtifact) => void show(artifact.path);

  const openInArtifactMode = (artifact: CatalogArtifact) => {
    if (shell) {
      const matchedType = typeOf(artifact.typeId);
      void shell.openArtifactMode({
        folder: artifact.path,
        title: artifact.title,
        projectId: artifact.repositoryId ?? null,
        subProjectId: artifact.projectId ?? null,
        typeId: artifact.typeId ?? null,
        agentPromptId: matchedType?.agentPrompt ?? null,
      });
    } else {
      open(artifact);
    }
  };

  // Start a new artifact of the chosen type (via NewArtifactDialog -> Artifact Mode when shell is present).
  const startNew = (chosen: CatalogType) => {
    const explicitProject = holders.some(p => p.id === projectId) ? projectId : (contextProjectId && holders.some(p => p.id === contextProjectId) ? contextProjectId : null);
    if (shell) {
      shell.startNewArtifact({ typeId: chosen.id, projectId: explicitProject });
      return;
    }
    if (creating) return;
    setCreateProblem(null);
    setFallbackDraft({ type: chosen, title: "", name: null, projectId: explicitProject ?? holders[0]?.id ?? "" });
  };

  // Standalone fallback creation handler (when rendered outside Desktop shell, e.g. isolated browser tests).
  const draftName = fallbackDraft ? fallbackDraft.name ?? (fallbackDraft.title.trim() ? artifactNameOf(fallbackDraft.title) : "") : "";
  const draftProject = fallbackDraft ? chosenProject(fallbackDraft.projectId, holders) : "";
  const copyProject = copy ? chosenProject(copy.projectId, holders) : "";
  const createFallback = async () => {
    if (!fallbackDraft || !isArtifactName(draftName) || !draftProject || creating) return;
    setCreating(true); setCreateProblem(null);
    try {
      const answer = await api.create({ name: draftName, type: fallbackDraft.type.id, title: fallbackDraft.title.trim() || draftName, projectId: draftProject });
      const failed = problemOf(answer);
      if (failed) { setCreateProblem(failed); return; }
      setFallbackDraft(null);
      setVersion(value => value + 1);
      const made = createdOf(answer);
      if (made) await show(made.path); else setOpenProblem("unavailable");
    } catch {
      setCreateProblem("unavailable");
    } finally {
      setCreating(false);
    }
  };

  const handleRename = async (artifact: CatalogArtifact, title: string, description: string | null) => {
    if (shell) {
      const result = await shell.renameArtifact(artifact.path, title, description);
      if (result.ok) setVersion(value => value + 1);
      return result;
    }
    if (!api.rename) return { ok: false, error: t("The artifact could not be renamed.") };
    const answer = await api.rename({ folder: artifact.path, title, description });
    const failed = problemOf(answer);
    if (failed) return { ok: false, error: failed };
    setVersion(value => value + 1);
    return { ok: true };
  };

  const handleDelete = async (artifact: CatalogArtifact, deleteFiles: boolean) => {
    if (shell) {
      const result = await shell.deleteArtifact(artifact.path, deleteFiles);
      if (result.ok) setVersion(value => value + 1);
      return result;
    }
    if (!api.delete) return { ok: false, error: t("The artifact could not be deleted.") };
    const answer = await api.delete({ folder: artifact.path, deleteFiles });
    const failed = problemOf(answer);
    if (failed) return { ok: false, error: failed };
    setVersion(value => value + 1);
    return { ok: true };
  };

  const isCustomBanner = (artifact: CatalogArtifact) => {
    const path = artifact.banner?.trim().replace(/\\/gu, "/").replace(/^(?:\.\/)+/u, "");
    return !!path && path.toLowerCase() !== "card/banner.jpg";
  };

  const handleRefreshBanner = async (artifact: CatalogArtifact) => {
    if (!shell?.refreshBanner || refreshingBanners.has(artifact.path)) return;
    setBannerProblem(null);
    setRefreshingBanners(prev => {
      const next = new Set(prev);
      next.add(artifact.path);
      return next;
    });
    try {
      // The shell bumps its version on success. Include this card even beyond the initial 48.
      refreshedPaths.current.add(artifact.path);
      const result = await shell.refreshBanner(artifact.path);
      if (result.ok) return;
      if (result.status === "custom") {
        setBannerProblem(t("This artifact uses a custom banner."));
      } else if (result.status === "chromium_unavailable") {
        setBannerProblem(t("No Chromium browser was found to render the preview banner. Open the artifact to capture it."));
      } else {
        setBannerProblem(t("The preview banner could not be refreshed."));
      }
    } catch {
      setBannerProblem(t("The preview banner could not be refreshed."));
    } finally {
      setRefreshingBanners(prev => {
        const next = new Set(prev);
        next.delete(artifact.path);
        return next;
      });
    }
  };

  const startCopy = async () => {
    if (installing || choosing) return;
    setInstallProblem(null);
    const inProject = copy?.projectId ?? (holders.some(project => project.id === projectId) ? projectId! : holders.length === 1 ? holders[0].id : "");
    if (!api.pickZip) { setTab("artifacts"); setCopy({ zip: "", projectId: inProject, typed: true }); return; }
    setChoosing(true);
    let pick: CatalogPick;
    try { pick = await api.pickZip(t("Choose the zip of an artifact")); } catch { pick = { status: "failed", path: null }; } finally { setChoosing(false); }
    if (pick.status === "canceled" || pick.status === "busy") return;
    setTab("artifacts");
    setCopy(pick.status === "ok" && pick.path ? { zip: pick.path, projectId: inProject, typed: false } : { zip: "", projectId: inProject, typed: true });
  };

  const install = async () => {
    const zip = copy?.zip.trim() ?? "";
    if (!copy || !isArtifactZip(zip) || !copyProject || installing) return;
    setInstalling(true); setInstallProblem(null);
    try {
      const answer = await api.install({ zip, projectId: copyProject });
      const failed = problemOf(answer);
      if (failed) { setInstallProblem(failed); return; }
      setCopy(null);
      setVersion(value => value + 1);
      const made = createdOf(answer);
      if (made) await show(made.path); else setOpenProblem("unavailable");
    } catch {
      setInstallProblem("unavailable");
    } finally {
      setInstalling(false);
    }
  };

  // Active filter tracking for badge + removable filter chips.
  const activeFilters: { key: string; label: string; clear: () => void }[] = [];
  if (type) activeFilters.push({ key: "type", label: `${t("Type")}: ${typeOf(type)?.name ?? type}`, clear: () => setType("") });
  if (origin) activeFilters.push({ key: "origin", label: origin === "outside" ? t("From outside") : t("Of a project"), clear: () => setOrigin("") });
  if (store) activeFilters.push({ key: "store", label: t("Kept in {store}", { store: stores.find(s => s.id === store)?.name ?? store }), clear: () => setStore("") });
  if (space) activeFilters.push({ key: "space", label: `${t("Space")}: ${spaces.find(s => s.id === space)?.name ?? space}`, clear: () => setSpace("") });

  const filterCount = (type ? 1 : 0) + (origin ? 1 : 0) + (store ? 1 : 0) + (space ? 1 : 0) + (groupBy !== "none" ? 1 : 0);
  const hasAnyFilter = !!(query || type || origin || store || space || (projectId && projectId !== allProjects));

  const clearAllFilters = () => {
    setType(""); setOrigin(""); setStore(""); setSpace("");
    setProjectId(allProjects);
    setGroupBy("none"); writePref(groupStorageKey, "none");
  };

  const sortLabel = sortBy === "title" ? t("Name") : sortBy === "type" ? t("Type") : t("Last updated");
  const groupLabel = groupBy === "project" ? t("Project") : groupBy === "type" ? t("Type") : t("None");
  const typeLabel = type ? (typeOf(type)?.name ?? type) : t("All types");
  const originLabel = origin === "project" ? t("Of a project") : origin === "outside" ? t("From outside") : t("From anywhere");
  const storeLabel = store ? (stores.find(s => s.id === store)?.name ?? store) : t("Kept anywhere");
  const spaceLabel = space ? (spaces.find(s => s.id === space)?.name ?? space) : t("Every space");
  const currentProjectLabel = projectId && projectId !== allProjects ? (projectNames.get(projectId) ?? projectId) : t("All projects");
  const filteredHolders = useMemo(() => {
    const q = projectSearch.trim().toLowerCase();
    return q ? holders.filter(project => project.name.toLowerCase().includes(q)) : holders;
  }, [holders, projectSearch]);

  const projectPickerMenu = <div className="artifact-project-picker-popover">
    {holders.length > 6 && <div className="artifact-project-picker-search">
      <InputGroup size="small" type="search" autoFocus
        leftIcon={<AppIcon name="search" size={13} className="bp6-icon" />}
        rightElement={projectSearch ? <Button variant="minimal" size="small" icon={<AppIcon name="close" size={11} />}
          aria-label={t("Clear search")} onClick={() => setProjectSearch("")} /> : undefined}
        placeholder={t("Filter projects…")} aria-label={t("Filter projects…")} value={projectSearch} onValueChange={setProjectSearch} />
    </div>}
    <Menu className="artifact-project-menu" aria-label={t("Project")}>
      <MenuItem roleStructure="listoption" selected={(projectId ?? allProjects) === allProjects}
        icon={<AppIcon name="grid" size={14} />} text={t("All projects")}
        onClick={() => { setProjectId(allProjects); setProjectPickerOpen(false); setProjectSearch(""); }} />
      {holders.length > 0 && <MenuDivider />}
      {filteredHolders.map(project => <MenuItem key={project.id} roleStructure="listoption" selected={projectId === project.id}
        icon={<AppIcon name="folder" size={14} />} text={project.name}
        onClick={() => { setProjectId(project.id); setProjectPickerOpen(false); setProjectSearch(""); }} />)}
      {filteredHolders.length === 0 && projectSearch.trim() && <MenuItem disabled text={t("No project matches.")} />}
    </Menu>
  </div>;

  const renderArtifactMenu = (artifact: CatalogArtifact) => {
    const fromOutside = artifact.scope === "installed" || artifact.scope === "global";
    const typeInfo = typeOf(artifact.typeId);
    const offered = typeInfo?.offeredProtocols ?? (artifact.typeId === "design-system" ? ["design.tokens/v1", "design.deck-theme/v1"] : []);
    const compatibleConsumers = offered.length > 0 && shell
      ? types.filter(candidate => {
          if (candidate.id === artifact.typeId) return false;
          if (candidate.inputSlots?.some(s => s.accepts.some(p => offered.includes(p)))) return true;
          return candidate.id === "page" && offered.includes("design.tokens/v1");
        })
      : [];
    return <Menu>
      <MenuItem icon={<AppIcon name="open" size={14} />} text={t("Open")} onClick={() => open(artifact)} />
      {!fromOutside && <MenuItem icon={<AppIcon name="newSession" size={14} />} text={t("Open in Artifact Mode")} onClick={() => openInArtifactMode(artifact)} />}
      {compatibleConsumers.map(consumer => {
        const slotName = consumer.inputSlots?.find(s => s.accepts.some(p => offered.includes(p)))?.slot ?? "theme";
        return <MenuItem key={`use-${consumer.id}`} icon={<AppIcon name="plus" size={14} />}
          text={`New ${consumer.name} using this…`}
          onClick={() => shell?.startNewArtifact({
            typeId: consumer.id,
            projectId: artifact.repositoryId ?? artifact.projectId ?? null,
            initialUses: { [slotName]: artifact.path },
          })} />;
      })}
      {!fromOutside && artifact.typeId !== "design-system" && shell && types.some(c => c.id === "design-system") && (
        <MenuItem icon={<AppIcon name="artifact" size={14} />} text="Extract Design System…"
          onClick={() => shell.startNewArtifact({ typeId: "design-system", projectId: artifact.repositoryId ?? artifact.projectId ?? null })} />
      )}
      {!fromOutside && (shell || api.rename) && <MenuItem icon={<AppIcon name="edit" size={14} />} text={t("Rename…")} onClick={() => setRenaming(artifact)} />}
      {!fromOutside && artifact.state !== "newer" && artifact.state !== "invalid" && shell?.refreshBanner && !isCustomBanner(artifact) && (
        <MenuItem
          icon={refreshingBanners.has(artifact.path) ? <ActivitySpinner size={14} /> : <AppIcon name="fileImage" size={14} />}
          text={refreshingBanners.has(artifact.path) ? t("Refreshing preview banner…") : t("Refresh preview banner")}
          disabled={refreshingBanners.has(artifact.path)}
          onClick={() => { void handleRefreshBanner(artifact); }}
        />
      )}
      {shell?.openArtifactFiles && <MenuItem icon={<AppIcon name="code" size={14} />} text={t("Open files in editor")}
        onClick={() => shell.openArtifactFiles?.(artifact.path, artifact.title, artifact.projectId ?? artifact.repositoryId ?? null)} />}
      {(shell || api.delete) && <>
        <MenuDivider />
        <MenuItem icon={<AppIcon name="trash" size={14} />} intent="danger" text={t("Delete…")} onClick={() => setDeleting(artifact)} />
      </>}
    </Menu>;
  };

  const filterMenu = <Menu className="artifact-filter-menu" aria-label={t("Filter and sort")}>
    <MenuItem icon={<AppIcon name="sort" size={14} />} text={t("Sort by")} label={sortLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Sort by") }}>
      <MenuItem roleStructure="listoption" selected={sortBy === "recent"} icon={<AppIcon name="reminder" size={14} />} text={t("Last updated")}
        onClick={() => changeSortBy("recent")} />
      <MenuItem roleStructure="listoption" selected={sortBy === "title"} icon={<AppIcon name="caseSensitive" size={14} />} text={t("Name")}
        onClick={() => changeSortBy("title")} />
      <MenuItem roleStructure="listoption" selected={sortBy === "type"} icon={<AppIcon name="artifact" size={14} />} text={t("Type")}
        onClick={() => changeSortBy("type")} />
    </MenuItem>
    <MenuItem icon={<AppIcon name="grid" size={14} />} text={t("Group by")} label={groupLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Group by") }}>
      <MenuItem roleStructure="listoption" selected={groupBy === "none"} icon={<AppIcon name="minus" size={14} />} text={t("None")}
        onClick={() => changeGroupBy("none")} />
      <MenuItem roleStructure="listoption" selected={groupBy === "project"} icon={<AppIcon name="folder" size={14} />} text={t("Project")}
        onClick={() => changeGroupBy("project")} />
      <MenuItem roleStructure="listoption" selected={groupBy === "type"} icon={<AppIcon name="artifact" size={14} />} text={t("Type")}
        onClick={() => changeGroupBy("type")} />
    </MenuItem>
    <MenuDivider />
    <MenuItem icon={<AppIcon name="artifact" size={14} />} text={t("Type")} label={typeLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Type") }}>
      <MenuItem roleStructure="listoption" selected={type === ""} icon={<AppIcon name="grid" size={14} />} text={t("All types")}
        onClick={() => setType("")} />
      {types.length > 0 && <MenuDivider />}
      {types.map(candidate => <MenuItem key={candidate.id} roleStructure="listoption" selected={type === candidate.id}
        icon={<span style={candidate.color ? { color: candidate.color } : undefined}><PluginIcon icon={candidate.icon ?? artifactIconName} pluginKey={pluginKey} size={14} /></span>}
        text={candidate.name} onClick={() => setType(candidate.id)} />)}
    </MenuItem>
    <MenuItem icon={<AppIcon name="globe" size={14} />} text={t("Origin")} label={originLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Where it came from") }}>
      <MenuItem roleStructure="listoption" selected={origin === ""} icon={<AppIcon name="globe" size={14} />} text={t("From anywhere")}
        onClick={() => setOrigin("")} />
      <MenuItem roleStructure="listoption" selected={origin === "project"} icon={<AppIcon name="folder" size={14} />} text={t("Of a project")}
        onClick={() => setOrigin("project")} />
      <MenuItem roleStructure="listoption" selected={origin === "outside"} icon={<AppIcon name="download" size={14} />} text={t("From outside")}
        onClick={() => setOrigin("outside")} />
    </MenuItem>
    {stores.length > 0 && <MenuItem icon={<AppIcon name="cloud" size={14} />} text={t("Store")} label={storeLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Where it is kept") }}>
      <MenuItem roleStructure="listoption" selected={store === ""} icon={<AppIcon name="cloud" size={14} />} text={t("Kept anywhere")}
        onClick={() => setStore("")} />
      <MenuDivider />
      {stores.map(candidate => <MenuItem key={candidate.id} roleStructure="listoption" selected={store === candidate.id}
        icon={<AppIcon name="archive" size={14} />} text={candidate.name} onClick={() => setStore(candidate.id)} />)}
    </MenuItem>}
    {spaces.length > 1 && <MenuItem icon={<AppIcon name="space" size={14} />} text={t("Space")} label={spaceLabel} shouldDismissPopover={false}
      submenuProps={{ "aria-label": t("Space") }}>
      <MenuItem roleStructure="listoption" selected={space === ""} icon={<AppIcon name="space" size={14} />} text={t("Every space")}
        onClick={() => setSpace("")} />
      <MenuDivider />
      {spaces.map(candidate => <MenuItem key={candidate.id} roleStructure="listoption" selected={space === candidate.id}
        icon={<AppIcon name="tag" size={14} />} text={candidate.name} onClick={() => setSpace(candidate.id)} />)}
    </MenuItem>}
    {(filterCount > 0 || (projectId && projectId !== allProjects)) && <>
      <MenuDivider />
      <MenuItem icon={<AppIcon name="reset" size={14} />} text={t("Reset filters")} onClick={clearAllFilters} />
    </>}
  </Menu>;

  const renderCard = (artifact: CatalogArtifact) => {
    const typeInfo = typeOf(artifact.typeId);
    const accent = artifact.color ?? typeInfo?.color ?? "#2d72d2";
    const iconName = artifact.icon ?? typeInfo?.icon ?? artifactIconName;
    const preview = previews[artifact.path];
    const fromOutside = artifact.scope === "installed" || artifact.scope === "global";
    const relTime = formatRelativeTime(artifact.updatedAt, locale);
    const projName = artifact.repositoryId ? projectNames.get(artifact.repositoryId) : null;
    const isMarkdown = preview?.format === "markdown" || artifact.entry?.toLowerCase().endsWith(".md");

    return <article key={artifact.path} className="artifact-gallery-card" data-state={artifact.state}
      onClick={() => open(artifact)}
      onKeyDown={event => { if (event.key === "Enter" || event.key === " ") { event.preventDefault(); open(artifact); } }}
      tabIndex={0} role="button" aria-label={artifact.title}>
      <div className="artifact-gallery-preview" style={{ "--artifact-accent": accent } as React.CSSProperties}>
        {preview?.bannerDataUrl
          ? <img className="artifact-gallery-banner" src={preview.bannerDataUrl} alt="" />
          : <div className="artifact-gallery-sheet">
              <div className="artifact-gallery-sheet-head">
                <span className="artifact-gallery-sheet-icon" style={{ color: accent }}>
                  <PluginIcon icon={iconName} pluginKey={pluginKey} size={13} />
                </span>
                <span className="artifact-gallery-sheet-title">{preview?.heading || artifact.title}</span>
              </div>
              {preview?.lines && preview.lines.length > 0
                ? <div className="artifact-gallery-sheet-lines">
                    {preview.lines.slice(0, 4).map((line, idx) => <p key={idx}>{line}</p>)}
                  </div>
                : artifact.description
                  ? <p className="artifact-gallery-sheet-desc">{artifact.description}</p>
                  : <div className="artifact-gallery-sheet-skeleton" aria-hidden="true"><span /><span /><span /></div>}
            </div>}
        {refreshingBanners.has(artifact.path) && (
          <div className="artifact-gallery-refreshing" role="status" aria-label={t("Refreshing preview banner…")}>
            <ActivitySpinner size={14} />
            <span>{t("Refreshing preview banner…")}</span>
          </div>
        )}
        <div className="artifact-gallery-badges">
          {fromOutside && <Tag minimal intent="warning">{t("From outside")}</Tag>}
          {artifact.state === "needsUpgrade" && <Tag minimal>{t("Needs an upgrade")}</Tag>}
          {artifact.state === "newer" && <Tag minimal>{t("From a newer CodeAlta")}</Tag>}
          {artifact.state === "invalid" && <Tag minimal intent="danger">{t("Invalid")}</Tag>}
          {isMarkdown && !fromOutside && artifact.state === "current" && <span className="artifact-format-pill">MD</span>}
        </div>
        <div className="artifact-gallery-hover-actions" onClick={event => event.stopPropagation()}>
          {!fromOutside && <Button size="small" className="artifact-card-ai-btn" icon={<AppIcon name="prompt" size={12} />}
            title={t("Open in Artifact Mode")} onClick={() => openInArtifactMode(artifact)}>{t("Artifact Mode")}</Button>}
          <PopoverNext placement="bottom-end" arrow={false} content={renderArtifactMenu(artifact)}>
            <Button size="small" className="artifact-card-menu-btn" icon={<AppIcon name="ellipsis" size={14} />}
              aria-label={t("Actions for {title}", { title: artifact.title })} title={t("More actions")} />
          </PopoverNext>
        </div>
      </div>
      <div className="artifact-gallery-foot">
        <div className="artifact-gallery-title-row">
          <strong title={artifact.title}>{artifact.title}</strong>
        </div>
        <div className="artifact-gallery-meta">
          <span className="artifact-gallery-type-dot" style={{ color: accent }}>
            <PluginIcon icon={iconName} pluginKey={pluginKey} size={12} />
          </span>
          <span>{typeInfo?.name ?? artifact.typeId ?? t("Artifact")}</span>
          {projName && !projectId && <><span>·</span><span className="artifact-gallery-project">{projName}</span></>}
          {relTime && <><span>·</span><span>{relTime}</span></>}
        </div>
      </div>
    </article>;
  };

  const renderRow = (artifact: CatalogArtifact) => {
    const typeInfo = typeOf(artifact.typeId);
    const accent = artifact.color ?? typeInfo?.color ?? "#2d72d2";
    const iconName = artifact.icon ?? typeInfo?.icon ?? artifactIconName;
    const fromOutside = artifact.scope === "installed" || artifact.scope === "global";
    const relTime = formatRelativeTime(artifact.updatedAt, locale);
    const projName = artifact.repositoryId ? projectNames.get(artifact.repositoryId) : null;

    return <li key={artifact.path} className="artifact-catalog-list-item">
      <button type="button" className="artifact-catalog-row" title={artifact.path} onClick={() => open(artifact)}>
        <span className="artifact-catalog-row-icon" style={{ color: accent }}>
          <PluginIcon icon={iconName} pluginKey={pluginKey} size={16} />
        </span>
        <strong>{artifact.title}</strong>
        <span className="artifact-catalog-row-description">{artifact.description}</span>
        {refreshingBanners.has(artifact.path) && <Tag minimal><ActivitySpinner size={11} /> {t("Refreshing preview banner…")}</Tag>}
        {artifact.labels.slice(0, 2).map(label => <Tag key={label} minimal>{label}</Tag>)}
        {fromOutside && <Tag minimal intent="warning">{t("Came from outside")}</Tag>}
        {artifact.store && <Tag minimal>{t("Kept in {store}", { store: stores.find(candidate => candidate.id === artifact.store)?.name ?? artifact.store })}</Tag>}
        {artifact.state === "needsUpgrade" && <Tag minimal>{t("Needs an upgrade")}</Tag>}
        {artifact.state === "newer" && <Tag minimal>{t("From a newer CodeAlta")}</Tag>}
        {artifact.state === "invalid" && <Tag minimal intent="danger">{t("Invalid")}</Tag>}
        {projName && !projectId && <span className="artifact-catalog-row-project">{projName}</span>}
        <span className="artifact-catalog-row-type">{typeInfo?.name ?? artifact.typeId}</span>
        {relTime && <span className="artifact-catalog-row-time">{relTime}</span>}
      </button>
      <div className="artifact-catalog-row-actions">
        {!fromOutside && <Button variant="minimal" size="small" icon={<AppIcon name="prompt" size={13} />}
          aria-label={t("Open in Artifact Mode")} title={t("Open in Artifact Mode")} onClick={() => openInArtifactMode(artifact)} />}
        {!fromOutside && (shell || api.rename) && <Button variant="minimal" size="small" icon={<AppIcon name="edit" size={13} />}
          aria-label={t("Rename…")} title={t("Rename…")} onClick={() => setRenaming(artifact)} />}
        <PopoverNext placement="bottom-end" arrow={false} content={renderArtifactMenu(artifact)}>
          <Button variant="minimal" size="small" icon={<AppIcon name="ellipsis" size={14} />}
            aria-label={t("Actions for {title}", { title: artifact.title })} title={t("More actions")} />
        </PopoverNext>
      </div>
    </li>;
  };

  return <div className="artifact-catalog" data-tab={tab} data-view={viewMode}>
    <div className="artifact-catalog-inner">
      {/* Top Page Header */}
      <header className="artifact-catalog-header">
        <div className="artifact-catalog-header-left">
          <h1>{t("Artifacts")}</h1>
          <div className="artifact-catalog-segmented" role="tablist" aria-label={t("Artifacts")}>
            <button type="button" role="tab" aria-selected={tab === "artifacts"} data-active={tab === "artifacts" || undefined}
              onClick={() => setTab("artifacts")}>{t("Artifacts")}</button>
            <button type="button" role="tab" aria-selected={tab === "stores"} data-active={tab === "stores" || undefined}
              onClick={() => setTab("stores")}>{t("Stores")}</button>
          </div>
        </div>
        <div className="artifact-catalog-header-actions">
          <Button variant="minimal" size="small" icon={<AppIcon name="download" size={14} />} loading={choosing}
            disabled={installing || holders.length === 0} onClick={() => void startCopy()}
            title={t("Install the copy of an artifact somebody gave you, from its .alta-artifact.zip file")}>
            {t("Install a copy…")}
          </Button>
          {types.length > 0 && <PopoverNext placement="bottom-end" arrow={false} content={<Menu aria-label={t("New artifact")}>
            {types.map(candidate => <MenuItem key={candidate.id}
              icon={<span style={candidate.color ? { color: candidate.color } : undefined}><PluginIcon icon={candidate.icon ?? artifactIconName} pluginKey={pluginKey} size={15} /></span>}
              text={t("New {type}", { type: candidate.name })} label={candidate.command ?? undefined}
              onClick={() => startNew(candidate)} />)}
          </Menu>}>
            <Button intent="primary" size="small" icon={<AppIcon name="plus" size={14} />} disabled={holders.length === 0 && !shell}>
              {t("New artifact")}
            </Button>
          </PopoverNext>}
        </div>
      </header>

      {tab === "stores" ? <ArtifactStores api={api} visible={visible} /> : <>
        {/* Install `.alta-artifact.zip` banner (only when triggered). */}
        {copy && <form className="artifact-catalog-draft artifact-catalog-install" onSubmit={event => { event.preventDefault(); void install(); }}>
          <p className="artifact-catalog-empty">{t("An artifact somebody gave you, as a .alta-artifact.zip file, is installed as a copy that came from outside: its page is shown, and what it carries waits for you to trust it.")}</p>
          {copy.typed
            ? <label>{t("Full path of the zip")}<InputGroup autoFocus className="artifact-catalog-zip" value={copy.zip} maxLength={1024} disabled={installing}
              intent={copy.zip.trim() && !isArtifactZip(copy.zip.trim()) ? "danger" : "none"} aria-invalid={!!copy.zip.trim() && !isArtifactZip(copy.zip.trim())}
              onValueChange={zip => setCopy({ ...copy, zip })} /></label>
            : <div className="artifact-catalog-chosen" title={copy.zip}>
              <AppIcon name="archive" size={16} />
              <strong>{fileNameOf(copy.zip)}</strong>
              <Button size="small" variant="minimal" disabled={installing || choosing} onClick={() => void startCopy()}>{t("Choose another…")}</Button>
            </div>}
          <label>{t("Project")}<HTMLSelect value={copyProject} disabled={installing} onChange={event => setCopy({ ...copy, projectId: event.currentTarget.value })}>
            {!copyProject && <option value="">{t("Choose a project")}</option>}
            {holders.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
          </HTMLSelect></label>
          <Button type="submit" intent="primary" loading={installing} disabled={!isArtifactZip(copy.zip.trim()) || !copyProject}>{t("Install")}</Button>
          <Button variant="minimal" disabled={installing} onClick={() => setCopy(null)}>{t("Cancel")}</Button>
          {!copy.typed && !isArtifactZip(copy.zip.trim()) && <p className="artifact-catalog-problem" role="alert">{t("This file is not the zip of an artifact: its name ends with .alta-artifact.zip.")}</p>}
          {installProblem && <p className="artifact-catalog-problem" role="alert">{t("The copy could not be installed.")} <span>{installProblem}</span></p>}
        </form>}

        {/* "Make something new" horizontal tile strip — 1-click into New Artifact dialog -> Artifact Mode */}
        <section className="artifact-catalog-create-strip" aria-label={t("Make something new")}>
          <h2 className="artifact-catalog-section-label">{t("Make something new")}</h2>
          <div className="artifact-type-tiles">
            {types.map(card => {
              const accent = card.color ?? "#2d72d2";
              return <button key={card.id} type="button" className="artifact-type-tile"
                title={card.description}
                style={{ "--tile-accent": accent } as React.CSSProperties}
                onClick={() => startNew(card)}>
                <span className="artifact-type-tile-surface">
                  <span className="artifact-type-tile-icon" style={{ color: accent }}>
                    <PluginIcon icon={card.icon ?? artifactIconName} pluginKey={pluginKey} size={26} />
                  </span>
                </span>
                <span className="artifact-type-tile-label">{card.name}</span>
              </button>;
            })}
            {types.length === 0 && <p className="artifact-catalog-empty">{t("No type of artifact is available here.")}</p>}
          </div>

          {/* Fallback form only when rendered standalone without Desktop shell */}
          {fallbackDraft && !shell && <form className="artifact-catalog-draft" onSubmit={event => { event.preventDefault(); void createFallback(); }}>
            <label>{t("Title")}<InputGroup autoFocus value={fallbackDraft.title} maxLength={120} disabled={creating} onValueChange={title => setFallbackDraft({ ...fallbackDraft, title })} /></label>
            <label>{t("Name")}<InputGroup value={draftName} maxLength={64} disabled={creating} intent={draftName && !isArtifactName(draftName) ? "danger" : "none"} aria-invalid={!!draftName && !isArtifactName(draftName)}
              onValueChange={value => setFallbackDraft({ ...fallbackDraft, name: value })} /></label>
            <label>{t("Project")}<HTMLSelect value={draftProject} disabled={creating} onChange={event => setFallbackDraft({ ...fallbackDraft, projectId: event.currentTarget.value })}>
              {!draftProject && <option value="">{t("Choose a project")}</option>}
              {holders.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
            </HTMLSelect></label>
            <Button type="submit" intent="primary" loading={creating} disabled={!isArtifactName(draftName) || !draftProject}>{t("Create")}</Button>
            <Button variant="minimal" disabled={creating} onClick={() => setFallbackDraft(null)}>{t("Cancel")}</Button>
            {createProblem && <p className="artifact-catalog-problem" role="alert">{t("The artifact could not be created.")} <span>{createProblem}</span></p>}
          </form>}
        </section>

        {/* Gallery Section: Clean Toolbar + Card Grid / List View */}
        <section className="artifact-catalog-list" aria-label={t("Artifacts")}>
          <header className="artifact-catalog-toolbar">
            <PopoverNext isOpen={projectPickerOpen} onInteraction={next => { setProjectPickerOpen(next); if (!next) setProjectSearch(""); }}
              placement="bottom-start" arrow={false} content={projectPickerMenu}>
              <Button variant="outlined" size="small" className="artifact-project-picker-btn"
                active={projectPickerOpen || (!!projectId && projectId !== allProjects)}
                icon={<AppIcon name={projectId && projectId !== allProjects ? "folder" : "grid"} size={14} />}
                endIcon={<AppIcon name="chevronDown" size={12} />}
                aria-label={t("Project")} title={t("Project")}>
                <span className="artifact-project-picker-label">{currentProjectLabel}</span>
              </Button>
            </PopoverNext>

            <InputGroup className="artifact-catalog-search" type="search"
              leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />}
              rightElement={words ? <Button variant="minimal" size="small" icon={<AppIcon name="close" size={12} />}
                aria-label={t("Clear search")} onClick={() => setWords("")} /> : undefined}
              placeholder={t("Find an artifact")} aria-label={t("Find an artifact")} value={words} onValueChange={setWords} />

            <div className="artifact-catalog-toolbar-right">
              <PopoverNext isOpen={filterOpen} onInteraction={setFilterOpen} placement="bottom-end" arrow={false} content={filterMenu}>
                <Button variant="outlined" size="small" className="artifact-toolbar-filter-btn" active={filterOpen || filterCount > 0}
                  icon={<AppIcon name="filter" size={14} />} endIcon={<AppIcon name="chevronDown" size={12} />}
                  aria-label={t("Filter and sort")} title={t("Filter and sort")}>
                  {filterCount > 0 ? <span className="artifact-filter-badge">{filterCount}</span> : undefined}
                </Button>
              </PopoverNext>

              <ButtonGroup className="artifact-view-group" role="group" aria-label={t("View mode")}>
                <Button variant="outlined" size="small" active={viewMode === "cards"}
                  aria-pressed={viewMode === "cards"} aria-label={t("Card view")} title={t("Card view")}
                  icon={<AppIcon name="grid" size={14} />} onClick={() => changeViewMode("cards")} />
                <Button variant="outlined" size="small" active={viewMode === "list"}
                  aria-pressed={viewMode === "list"} aria-label={t("List view")} title={t("List view")}
                  icon={<AppIcon name="list" size={14} />} onClick={() => changeViewMode("list")} />
              </ButtonGroup>

              <Button variant="minimal" size="small" className="artifact-toolbar-icon-btn" icon={<AppIcon name="refresh" size={14} />}
                aria-label={t("Refresh")} title={t("Refresh")} onClick={() => setVersion(value => value + 1)} />
            </div>
          </header>

          {/* Active filter chips (only when filters are set) */}
          {activeFilters.length > 0 && <div className="artifact-active-filters">
            {activeFilters.map(chip => <Tag key={chip.key} minimal onRemove={chip.clear}>{chip.label}</Tag>)}
            {activeFilters.length > 1 && <Button variant="minimal" size="small" onClick={clearAllFilters}>{t("Reset filters")}</Button>}
          </div>}

          {problem && <p className="artifact-catalog-problem" role="alert">{t("The artifacts could not be read.")} <span>{problem}</span></p>}
          {openProblem && <p className="artifact-catalog-problem" role="alert">{t("The artifact could not be shown.")} <span>{openProblem}</span></p>}
          {bannerProblem && <p className="artifact-catalog-problem" role="alert">{bannerProblem}</p>}
          {partial && <p className="artifact-catalog-empty" role="status">{t("There are more artifacts than are listed here: narrow the search.")}</p>}

          {artifacts === null ? <div className="artifact-catalog-loading" role="status" aria-label={t("Loading…")}><ActivitySpinner size={18} /></div>
            : orderedArtifacts.length === 0 && !problem
              ? <div className="artifact-catalog-empty-state">
                  <span className="artifact-catalog-empty-icon"><AppIcon name="artifact" size={28} /></span>
                  <p>{hasAnyFilter ? t("No artifact matches.") : t("No artifact here yet.")}</p>
                  {hasAnyFilter
                    ? <Button variant="outlined" size="small" onClick={() => { setWords(""); clearAllFilters(); }}>{t("Reset filters")}</Button>
                    : types[0] && <Button intent="primary" size="small" icon={<AppIcon name="plus" size={14} />}
                        onClick={() => startNew(types[0])}>{t("New {type}", { type: types[0].name })}</Button>}
                </div>
              : groups.map(group => <div key={group.key} className="artifact-catalog-group">
                  {group.heading && <h3 className="artifact-catalog-group-heading">{group.heading} <span>{group.artifacts.length}</span></h3>}
                  {viewMode === "cards"
                    ? <div className="artifact-gallery-grid">{group.artifacts.map(renderCard)}</div>
                    : <ul className="artifact-catalog-rows">{group.artifacts.map(renderRow)}</ul>}
                </div>)}
        </section>
      </>}
    </div>

    {renaming && <RenameArtifactDialog initialTitle={renaming.title} initialDescription={renaming.description}
      onSave={(nextTitle, nextDesc) => handleRename(renaming, nextTitle, nextDesc)} onClose={() => setRenaming(null)} />}
    {deleting && <DeleteArtifactDialog title={deleting.title} folder={deleting.path}
      fromOutside={deleting.scope === "installed" || deleting.scope === "global"}
      onConfirm={deleteFiles => handleDelete(deleting, deleteFiles)} onClose={() => setDeleting(null)} />}
  </div>;
}
