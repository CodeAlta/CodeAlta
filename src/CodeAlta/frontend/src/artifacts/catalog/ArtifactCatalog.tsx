import { useEffect, useMemo, useState } from "react";
import { Button, HTMLSelect, InputGroup, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../../ActivitySpinner";
import { AppIcon } from "../../AppIcon";
import { PluginIcon } from "../../pluginButtons/PluginIcon";
import { useShellLanguage } from "../../shellLanguage";
import { artifactNameOf, artifactsOf, byProject, isArtifactName, problemOf, projectsOf, typesOf, type CatalogAnswer, type CatalogArtifact, type CatalogProject, type CatalogType } from "./catalogModel";

/** What the catalog asks of the plugin: each is a command of `alta artifact`, run for the person. */
export type CatalogApi = Readonly<{
  context(): Promise<CatalogAnswer>;
  projects(): Promise<CatalogAnswer>;
  types(projectId: string | null): Promise<CatalogAnswer>;
  list(request: { projectId: string | null; type: string | null; query: string | null }): Promise<CatalogAnswer>;
  create(request: { name: string; type: string; title: string; projectId: string }): Promise<CatalogAnswer>;
  open(folder: string): Promise<CatalogAnswer>;
}>;

/** How long the catalog waits after a key before it searches, in milliseconds. */
export const catalogSearchMilliseconds = 250;

const allProjects = "";

/**
 * The catalog of artifacts: a card per type to start a new one, then the artifacts of a project or of all of them,
 * found by their words and their type. A row opens the artifact in a tab.
 */
export function ArtifactCatalog({ api, visible, pluginKey }: { api: CatalogApi; visible: boolean; pluginKey?: string | null }) {
  const { t } = useShellLanguage();
  const [projects, setProjects] = useState<readonly CatalogProject[]>([]);
  // The project whose artifacts are listed: the one the window shows first, or all of them.
  const [projectId, setProjectId] = useState<string | null>(null);
  const [types, setTypes] = useState<readonly CatalogType[]>([]);
  const [type, setType] = useState("");
  const [words, setWords] = useState("");
  const [query, setQuery] = useState("");
  const [artifacts, setArtifacts] = useState<readonly CatalogArtifact[] | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [version, setVersion] = useState(0);
  // The artifact being started: its type, and what the person wrote of it.
  const [draft, setDraft] = useState<Readonly<{ type: CatalogType; title: string; name: string | null; projectId: string }> | null>(null);
  const [creating, setCreating] = useState(false);
  const [createProblem, setCreateProblem] = useState<string | null>(null);

  // The projects and the one the window shows, once.
  useEffect(() => {
    let current = true;
    void Promise.all([api.projects(), api.context()]).then(([listed, context]) => {
      if (!current) return;
      const known = projectsOf(listed);
      setProjects(known);
      setProjectId(known.some(project => project.id === context.projectId) ? context.projectId! : allProjects);
    }, () => { if (current) setProjectId(allProjects); });
    return () => { current = false; };
  }, [api]);

  // The types of the project, or those every project has.
  useEffect(() => {
    if (projectId === null) return;
    let current = true;
    void api.types(projectId || null).then(answer => { if (current) setTypes(typesOf(answer)); }, () => { if (current) setTypes([]); });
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
    void api.list({ projectId: projectId || null, type: type || null, query: query || null }).then(answer => {
      if (!current) return;
      const failed = problemOf(answer);
      setProblem(failed);
      setArtifacts(failed ? [] : artifactsOf(answer));
    }, () => { if (current) { setProblem("unavailable"); setArtifacts([]); } });
    return () => { current = false; };
  }, [api, projectId, type, query, visible, version]);

  const groups = useMemo(() => byProject(artifacts ?? [], projects), [artifacts, projects]);
  const typeOf = (id: string | null) => types.find(candidate => candidate.id === id) ?? null;
  const open = (artifact: CatalogArtifact) => void api.open(artifact.path).then(answer => setProblem(problemOf(answer)), () => setProblem("unavailable"));
  const start = (chosen: CatalogType) => {
    setCreateProblem(null);
    setDraft({ type: chosen, title: "", name: null, projectId: projectId || projects[0]?.id || "" });
  };
  const name = draft ? draft.name ?? artifactNameOf(draft.title) : "";
  const create = () => {
    if (!draft || !isArtifactName(name) || !draft.projectId || creating) return;
    setCreating(true); setCreateProblem(null);
    void api.create({ name, type: draft.type.id, title: draft.title.trim() || name, projectId: draft.projectId }).then(async answer => {
      const failed = problemOf(answer);
      if (failed) { setCreateProblem(failed); return; }
      setDraft(null);
      setVersion(value => value + 1);
      // The artifact that was made is shown at once, in its tab.
      const made = artifactsOf({ ...answer, records: answer.records.replaceAll('"alta.artifact.created"', '"alta.artifact.item"') })[0];
      if (made) setProblem(problemOf(await api.open(made.path)));
    }, () => setCreateProblem("unavailable")).finally(() => setCreating(false));
  };

  return <div className="artifact-catalog">
    <section className="artifact-catalog-types" aria-label={t("New artifact")}>
      <h2>{t("New artifact")}</h2>
      <div className="artifact-catalog-cards">
        {types.map(card => <button key={card.id} type="button" className="artifact-catalog-card" data-active={draft?.type.id === card.id || undefined}
          style={card.color ? { borderTopColor: card.color } : undefined} onClick={() => start(card)}>
          <span className="artifact-catalog-card-icon" style={card.color ? { color: card.color } : undefined}><PluginIcon icon={card.icon} pluginKey={pluginKey} size={20} /></span>
          <strong>{card.name}</strong>
          {card.command && <code>{card.command}</code>}
          <span>{card.description}</span>
        </button>)}
        {types.length === 0 && <p className="artifact-catalog-empty">{t("No type of artifact is available here.")}</p>}
      </div>
      {draft && <form className="artifact-catalog-draft" onSubmit={event => { event.preventDefault(); create(); }}>
        <label>{t("Title")}<InputGroup autoFocus value={draft.title} maxLength={120} onValueChange={title => setDraft({ ...draft, title })} /></label>
        <label>{t("Name")}<InputGroup value={name} maxLength={64} intent={name && !isArtifactName(name) ? "danger" : "none"} onValueChange={value => setDraft({ ...draft, name: value })} /></label>
        <label>{t("Project")}<HTMLSelect value={draft.projectId} onChange={event => setDraft({ ...draft, projectId: event.currentTarget.value })}>
          {projects.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
        </HTMLSelect></label>
        <Button type="submit" intent="primary" loading={creating} disabled={!isArtifactName(name) || !draft.projectId}>{t("Create")}</Button>
        <Button variant="minimal" onClick={() => setDraft(null)}>{t("Cancel")}</Button>
        {createProblem && <p className="artifact-catalog-problem" role="alert">{t("The artifact could not be created.")} <span>{createProblem}</span></p>}
      </form>}
    </section>
    <section className="artifact-catalog-list" aria-label={t("Artifacts")}>
      <header>
        <h2>{t("Artifacts")}</h2>
        <InputGroup className="artifact-catalog-search" type="search" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} placeholder={t("Find an artifact")} value={words} onValueChange={setWords} />
        <HTMLSelect aria-label={t("Project")} value={projectId ?? allProjects} onChange={event => setProjectId(event.currentTarget.value)}>
          <option value={allProjects}>{t("All projects")}</option>
          {projects.map(project => <option key={project.id} value={project.id}>{project.name}</option>)}
        </HTMLSelect>
        <HTMLSelect aria-label={t("Type")} value={type} onChange={event => setType(event.currentTarget.value)}>
          <option value="">{t("All types")}</option>
          {types.map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name}</option>)}
        </HTMLSelect>
        <Button variant="minimal" icon={<AppIcon name="refresh" size={14} />} aria-label={t("Refresh")} title={t("Refresh")} onClick={() => setVersion(value => value + 1)} />
      </header>
      {problem && <p className="artifact-catalog-problem" role="alert">{t("The artifacts could not be read.")} <span>{problem}</span></p>}
      {artifacts === null ? <p className="artifact-catalog-empty"><ActivitySpinner size={16} /></p>
        : artifacts.length === 0 && !problem ? <p className="artifact-catalog-empty">{query || type ? t("No artifact matches.") : t("No artifact here yet.")}</p>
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
                {artifact.state === "needsUpgrade" && <Tag minimal>{t("Needs an upgrade")}</Tag>}
                {artifact.state === "invalid" && <Tag minimal intent="danger">{t("Invalid")}</Tag>}
                <span className="artifact-catalog-row-type">{typeOf(artifact.typeId)?.name ?? artifact.typeId}</span>
              </button>
            </li>)}
          </ul>
        </div>)}
    </section>
  </div>;
}
