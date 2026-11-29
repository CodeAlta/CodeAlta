import { useEffect, useMemo, useState } from "react";
import { Button, HTMLSelect, InputGroup, Tab, Tabs, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../../ActivitySpinner";
import { AppIcon } from "../../AppIcon";
import { PluginIcon } from "../../pluginButtons/PluginIcon";
import { useShellLanguage } from "../../shellLanguage";
import { ArtifactStores, type CatalogPick, type CatalogStoresApi } from "./ArtifactStores";
import { artifactNameOf, artifactsOf, byProject, chosenProject, createdOf, creationProjects, isArtifactName, isArtifactZip, isPartial, problemOf, projectsOf, repositoryOf, spacesOf, storesOf, typesOf, type CatalogAnswer, type CatalogArtifact, type CatalogProject, type CatalogSpace, type CatalogStore, type CatalogType } from "./catalogModel";

/** What the catalog asks of the plugin: each is a command of `alta artifact`, run for the person. */
export type CatalogApi = Readonly<{
  context(): Promise<CatalogAnswer>;
  projects(): Promise<CatalogAnswer>;
  types(projectId: string | null): Promise<CatalogAnswer>;
  /** The artifacts of a project or of all of them, narrowed by their type and their words, by where they came from (`project`, `outside`), by the store that keeps them and by the space of their project. */
  list(request: { projectId: string | null; type: string | null; query: string | null; origin: string | null; store: string | null; space: string | null }): Promise<CatalogAnswer>;
  /** The spaces a list is narrowed by. */
  spaces(): Promise<CatalogAnswer>;
  create(request: { name: string; type: string; title: string; projectId: string }): Promise<CatalogAnswer>;
  /** Installs the copy of an artifact somebody gave the person, from its zip, in a project. */
  install(request: { zip: string; projectId: string }): Promise<CatalogAnswer>;
  open(folder: string): Promise<CatalogAnswer>;
  /** Asks the person for the zip of an artifact with the file dialog of the system; absent where the catalog has none, and the person then writes its path. */
  pickZip?(title: string): Promise<CatalogPick>;
}> & CatalogStoresApi;

// The name of a file, of its full path.
const fileNameOf = (path: string) => path.split(/[\\/]/u).at(-1) ?? path;

/** How long the catalog waits after a key before it searches, in milliseconds. */
export const catalogSearchMilliseconds = 250;

const allProjects = "";

/**
 * The catalog of artifacts, in two tabs. Artifacts: a card per type to start a new one, then the artifacts of a
 * project or of all of them, found by their words and narrowed; a row opens the artifact in a tab. Stores: where an
 * artifact can be kept as one file, and the places the person connected.
 */
export function ArtifactCatalog({ api, visible, pluginKey }: { api: CatalogApi; visible: boolean; pluginKey?: string | null }) {
  const { t } = useShellLanguage();
  const [projects, setProjects] = useState<readonly CatalogProject[]>([]);
  // The project whose artifacts are listed: the one the window shows first, or all of them.
  const [projectId, setProjectId] = useState<string | null>(null);
  const [types, setTypes] = useState<readonly CatalogType[]>([]);
  const [type, setType] = useState("");
  // What narrows the list beside that: where an artifact came from, the store that keeps it, the space of its project.
  const [origin, setOrigin] = useState("");
  const [store, setStore] = useState("");
  const [space, setSpace] = useState("");
  const [stores, setStores] = useState<readonly CatalogStore[]>([]);
  const [spaces, setSpaces] = useState<readonly CatalogSpace[]>([]);
  const [words, setWords] = useState("");
  const [query, setQuery] = useState("");
  const [artifacts, setArtifacts] = useState<readonly CatalogArtifact[] | null>(null);
  // Why the list could not be read, apart from why an artifact could not be shown: one does not hide the other.
  const [problem, setProblem] = useState<string | null>(null);
  const [openProblem, setOpenProblem] = useState<string | null>(null);
  const [partial, setPartial] = useState(false);
  const [version, setVersion] = useState(0);
  // The artifact being started: its type, and what the person wrote of it.
  const [draft, setDraft] = useState<Readonly<{ type: CatalogType; title: string; name: string | null; projectId: string }> | null>(null);
  const [creating, setCreating] = useState(false);
  const [createProblem, setCreateProblem] = useState<string | null>(null);
  // The copy being installed from its zip: where the zip is, and the project it goes in.
  // (`typed` when there is no file dialog to choose it with: the person writes its path.)
  const [copy, setCopy] = useState<Readonly<{ zip: string; projectId: string; typed: boolean }> | null>(null);
  const [choosing, setChoosing] = useState(false);
  const [tab, setTab] = useState<"artifacts" | "stores">("artifacts");
  const [installing, setInstalling] = useState(false);
  const [installProblem, setInstallProblem] = useState<string | null>(null);

  // The projects, read again with the list; the one the window shows is the one listed first, once: the project of
  // its own, or the repository above a folder a map declares. When that is not known, all of them.
  useEffect(() => {
    if (!visible) return;
    let current = true;
    void Promise.all([api.projects(), api.context()]).then(([listed, context]) => {
      if (!current) return;
      const known = projectsOf(listed);
      setProjects(known);
      setProjectId(chosen => chosen !== null ? chosen : repositoryOf(known, context.projectId)?.id ?? allProjects);
    }, () => { if (current) setProjectId(chosen => chosen ?? allProjects); });
    return () => { current = false; };
  }, [api, visible, version]);
  const holders = useMemo(() => creationProjects(projects), [projects]);

  // The types of the project, or those every project has. A type the project has not is no longer asked for.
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

  // The list: asked again when what it is asked for changes, when the tab shows again, and after an artifact was made.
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
  }, [api, projectId, type, query, origin, store, space, visible, version]);

  // The stores and the spaces the list is narrowed by: read when the tab shows. One that is gone since is no filter.
  useEffect(() => {
    if (!visible) return;
    let current = true;
    void api.stores().then(answer => {
      if (!current || problemOf(answer)) return;
      const listed = storesOf(answer);
      setStores(listed);
      setStore(asked => asked && !listed.some(candidate => candidate.id === asked) ? "" : asked);
    }, () => { /* The list is still narrowed by what else it can be. */ });
    void api.spaces().then(answer => {
      if (!current || problemOf(answer)) return;
      const listed = spacesOf(answer);
      setSpaces(listed);
      setSpace(asked => asked && !listed.some(candidate => candidate.id === asked) ? "" : asked);
    }, () => { /* A host without spaces has none to narrow by. */ });
    return () => { current = false; };
  }, [api, visible, version]);

  const groups = useMemo(() => byProject(artifacts ?? [], projects), [artifacts, projects]);
  const typeOf = (id: string | null) => types.find(candidate => candidate.id === id) ?? null;
  const show = async (path: string) => {
    try { setOpenProblem(problemOf(await api.open(path))); } catch { setOpenProblem("unavailable"); }
  };
  const open = (artifact: CatalogArtifact) => void show(artifact.path);
  // A new artifact goes in the project that is listed when it can hold one; with all of them listed, the person chooses.
  const start = (chosen: CatalogType) => {
    if (creating) return;
    setCreateProblem(null);
    setDraft({ type: chosen, title: "", name: null, projectId: holders.some(project => project.id === projectId) ? projectId! : holders.length === 1 ? holders[0].id : "" });
  };
  const name = draft ? draft.name ?? (draft.title.trim() ? artifactNameOf(draft.title) : "") : "";
  // The project of each form, while the list still has it: a project that left the list is chosen again.
  const draftProject = draft ? chosenProject(draft.projectId, holders) : "", copyProject = copy ? chosenProject(copy.projectId, holders) : "";
  const create = async () => {
    if (!draft || !isArtifactName(name) || !draftProject || creating) return;
    setCreating(true); setCreateProblem(null);
    try {
      const answer = await api.create({ name, type: draft.type.id, title: draft.title.trim() || name, projectId: draftProject });
      const failed = problemOf(answer);
      if (failed) { setCreateProblem(failed); return; }
      setDraft(null);
      setVersion(value => value + 1);
      // The artifact that was made is shown at once, in its tab. One that was made and cannot be shown is in the list.
      const made = createdOf(answer);
      if (made) await show(made.path); else setOpenProblem("unavailable");
    } catch {
      setCreateProblem("unavailable");
    } finally {
      setCreating(false);
    }
  };

  // The zip is chosen in the file dialog of the system; where there is none, its path is written.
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
      // The copy is shown at once, in its tab: what it carries waits there for the person to trust it.
      const made = createdOf(answer);
      if (made) await show(made.path); else setOpenProblem("unavailable");
    } catch {
      setInstallProblem("unavailable");
    } finally {
      setInstalling(false);
    }
  };

  return <div className="artifact-catalog" data-tab={tab}>
    <header className="artifact-catalog-bar">
      <Tabs id="artifact-catalog-tabs" selectedTabId={tab} onChange={next => setTab(next === "stores" ? "stores" : "artifacts")}>
        <Tab id="artifacts" title={t("Artifacts")} />
        <Tab id="stores" title={t("Stores")} />
      </Tabs>
      <Button size="small" icon={<AppIcon name="download" size={14} />} loading={choosing} disabled={installing || holders.length === 0} onClick={() => void startCopy()}
        title={t("Install the copy of an artifact somebody gave you, from its .alta-artifact.zip file")}>{t("Install a copy…")}</Button>
    </header>
    {tab === "stores" ? <ArtifactStores api={api} visible={visible} /> : <>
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
    <section className="artifact-catalog-types" aria-label={t("New artifact")}>
      <header>
        <h2>{t("New artifact")}</h2>
      </header>
      <div className="artifact-catalog-cards">
        {types.map(card => <button key={card.id} type="button" className="artifact-catalog-card" data-active={draft?.type.id === card.id || undefined}
          aria-pressed={draft?.type.id === card.id} disabled={creating} style={card.color ? { borderTopColor: card.color } : undefined} onClick={() => start(card)}>
          <span className="artifact-catalog-card-icon" style={card.color ? { color: card.color } : undefined}><PluginIcon icon={card.icon} pluginKey={pluginKey} size={20} /></span>
          <strong>{card.name}</strong>
          {card.command && <code>{card.command}</code>}
          <span>{card.description}</span>
        </button>)}
        {types.length === 0 && <p className="artifact-catalog-empty">{t("No type of artifact is available here.")}</p>}
      </div>
      {draft && <form className="artifact-catalog-draft" onSubmit={event => { event.preventDefault(); void create(); }}>
        <label>{t("Title")}<InputGroup autoFocus value={draft.title} maxLength={120} disabled={creating} onValueChange={title => setDraft({ ...draft, title })} /></label>
        <label>{t("Name")}<InputGroup value={name} maxLength={64} disabled={creating} intent={name && !isArtifactName(name) ? "danger" : "none"} aria-invalid={!!name && !isArtifactName(name)}
          onValueChange={value => setDraft({ ...draft, name: value })} /></label>
        <label>{t("Project")}<HTMLSelect value={draftProject} disabled={creating} onChange={event => setDraft({ ...draft, projectId: event.currentTarget.value })}>
          {!draftProject && <option value="">{t("Choose a project")}</option>}
          {holders.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
        </HTMLSelect></label>
        <Button type="submit" intent="primary" loading={creating} disabled={!isArtifactName(name) || !draftProject}>{t("Create")}</Button>
        <Button variant="minimal" disabled={creating} onClick={() => setDraft(null)}>{t("Cancel")}</Button>
        {createProblem && <p className="artifact-catalog-problem" role="alert">{t("The artifact could not be created.")} <span>{createProblem}</span></p>}
      </form>}
    </section>
    <section className="artifact-catalog-list" aria-label={t("Artifacts")}>
      <header>
        <InputGroup className="artifact-catalog-search" type="search" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} placeholder={t("Find an artifact")}
          aria-label={t("Find an artifact")} value={words} onValueChange={setWords} />
        <HTMLSelect aria-label={t("Project")} value={projectId ?? allProjects} onChange={event => setProjectId(event.currentTarget.value)}>
          <option value={allProjects}>{t("All projects")}</option>
          {holders.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
        </HTMLSelect>
        <HTMLSelect aria-label={t("Type")} value={type} onChange={event => setType(event.currentTarget.value)}>
          <option value="">{t("All types")}</option>
          {types.map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
        </HTMLSelect>
        <HTMLSelect aria-label={t("Where it came from")} value={origin} onChange={event => setOrigin(event.currentTarget.value)}>
          <option value="">{t("From anywhere")}</option>
          <option value="project">{t("Of a project")}</option>
          <option value="outside">{t("From outside")}</option>
        </HTMLSelect>
        <HTMLSelect aria-label={t("Where it is kept")} value={store} onChange={event => setStore(event.currentTarget.value)}>
          <option value="">{t("Kept anywhere")}</option>
          {stores.map(candidate => <option key={candidate.id} value={candidate.id}>{t("Kept in {store}", { store: candidate.name })}</option>)}
        </HTMLSelect>
        {spaces.length > 1 && <HTMLSelect aria-label={t("Space")} value={space} onChange={event => setSpace(event.currentTarget.value)}>
          <option value="">{t("Every space")}</option>
          {spaces.map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
        </HTMLSelect>}
        <Button variant="minimal" icon={<AppIcon name="refresh" size={14} />} aria-label={t("Refresh")} title={t("Refresh")} onClick={() => setVersion(value => value + 1)} />
      </header>
      {problem && <p className="artifact-catalog-problem" role="alert">{t("The artifacts could not be read.")} <span>{problem}</span></p>}
      {openProblem && <p className="artifact-catalog-problem" role="alert">{t("The artifact could not be shown.")} <span>{openProblem}</span></p>}
      {partial && <p className="artifact-catalog-empty" role="status">{t("There are more artifacts than are listed here: narrow the search.")}</p>}
      {artifacts === null ? <p className="artifact-catalog-empty" role="status" aria-label={t("Loading…")}><ActivitySpinner size={16} /></p>
        : artifacts.length === 0 && !problem ? <p className="artifact-catalog-empty">{query || type || origin || store || space ? t("No artifact matches.") : t("No artifact here yet.")}</p>
        : groups.map(group => <div key={group.project?.id ?? ""} className="artifact-catalog-group">
          {(projectId === allProjects || !group.project) && <h3>{group.project?.name ?? t("In no project")}</h3>}
          <ul>
            {group.artifacts.map(artifact => <li key={artifact.path}>
              <button type="button" className="artifact-catalog-row" title={artifact.path} onClick={() => open(artifact)}>
                <span className="artifact-catalog-row-icon" style={typeOf(artifact.typeId)?.color ? { color: typeOf(artifact.typeId)!.color! } : undefined}>
                  <PluginIcon icon={typeOf(artifact.typeId)?.icon ?? "panel-top"} pluginKey={pluginKey} size={16} />
                </span>
                <strong>{artifact.title}</strong>
                <span className="artifact-catalog-row-description">{artifact.description}</span>
                {artifact.labels.map(label => <Tag key={label} minimal>{label}</Tag>)}
                {(artifact.scope === "installed" || artifact.scope === "global") && <Tag minimal intent="warning">{t("Came from outside")}</Tag>}
                {artifact.store && <Tag minimal>{t("Kept in {store}", { store: stores.find(candidate => candidate.id === artifact.store)?.name ?? artifact.store })}</Tag>}
                {artifact.state === "needsUpgrade" && <Tag minimal>{t("Needs an upgrade")}</Tag>}
                {artifact.state === "newer" && <Tag minimal>{t("From a newer CodeAlta")}</Tag>}
                {artifact.state === "invalid" && <Tag minimal intent="danger">{t("Invalid")}</Tag>}
                <span className="artifact-catalog-row-type">{typeOf(artifact.typeId)?.name ?? artifact.typeId}</span>
              </button>
            </li>)}
          </ul>
        </div>)}
    </section>
    </>}
  </div>;
}
