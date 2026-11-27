// What the catalog of artifacts reads: the records the commands of `alta artifact` write (one JSON object per line), as
// the plugin passes them on. The canvas does nothing an agent cannot, and reads what an agent reads.

/** What a command of the plugin answered: its exit code and its records, one JSON object per line. */
export type CatalogAnswer = Readonly<{ exitCode: number; records: string; truncated?: boolean | null; error?: string | null; projectId?: string | null }>;

/** A type of artifact a running plugin brings, as its card shows it. */
export type CatalogType = Readonly<{ id: string; name: string; description: string; icon: string | null; color: string | null; command: string | null }>;

/** An artifact, as a row of the catalog shows it. */
export type CatalogArtifact = Readonly<{
  id: string | null; title: string; description: string | null; typeId: string | null;
  /** `current`, `needsUpgrade`, `newer` or `invalid`. */
  state: string;
  /** The folder of the artifact: what opens it. */
  path: string;
  projectId: string | null; repositoryId: string | null;
  /** Declared by a project (`repo`), installed from outside (`installed`, `global`), kept apart by a session (`scratch`); null for a folder nothing declares. */
  scope: string | null;
  labels: readonly string[];
}>;

/** A project an artifact can be created in: a repository, not a folder a map declares inside one. */
export type CatalogProject = Readonly<{ id: string; name: string; path: string }>;

type Wire = Record<string, unknown>;
const text = (value: unknown): string | null => typeof value === "string" && value.length > 0 ? value : null;

/** The records of an answer: the lines that are JSON objects, whatever else a line holds. */
export function recordsOf(answer: CatalogAnswer | null | undefined): Wire[] {
  const records: Wire[] = [];
  for (const line of (answer?.records ?? "").split("\n")) {
    if (!line.trim()) continue;
    try {
      const value: unknown = JSON.parse(line);
      if (value && typeof value === "object" && !Array.isArray(value)) records.push(value as Wire);
    } catch { /* A line that is no JSON is no record. */ }
  }
  return records;
}

/** Why a command failed, as the command says it; null when it succeeded. */
export function problemOf(answer: CatalogAnswer | null | undefined): string | null {
  if (!answer) return "unavailable";
  if (answer.exitCode === 0) return null;
  for (const record of recordsOf(answer)) {
    if (typeof record.type === "string" && record.type.endsWith("error") && text(record.message)) return text(record.message);
  }
  return text(answer.error) ?? `exit ${answer.exitCode}`;
}

/** The types of artifact of an answer of `alta artifact types`. */
export function typesOf(answer: CatalogAnswer | null | undefined): CatalogType[] {
  return recordsOf(answer).filter(record => record.type === "alta.artifact.type" && text(record.id)).map(record => ({
    id: record.id as string, name: text(record.name) ?? record.id as string, description: text(record.description) ?? "",
    icon: text(record.icon), color: text(record.color), command: text(record.command),
  }));
}

/** The artifacts of an answer of `alta artifact list`, in the order the command gave them (the best matches first for a search). */
export function artifactsOf(answer: CatalogAnswer | null | undefined): CatalogArtifact[] {
  return recordsOf(answer).filter(record => record.type === "alta.artifact.item" && text(record.path)).map(record => ({
    id: text(record.id), title: text(record.title) ?? nameOfPath(record.path as string), description: text(record.description), typeId: text(record.typeId),
    state: text(record.state) ?? "current", path: record.path as string, projectId: text(record.projectId), repositoryId: text(record.repositoryId), scope: text(record.scope),
    labels: Array.isArray(record.labels) ? record.labels.filter((label): label is string => typeof label === "string") : [],
  }));
}

/** The projects of an answer of `alta project list` an artifact can be created in, by name. */
export function projectsOf(answer: CatalogAnswer | null | undefined): CatalogProject[] {
  return recordsOf(answer).filter(record => text(record.projectId) && text(record.projectPath) && record.archived !== true && !text(record.parentId))
    .map(record => ({ id: record.projectId as string, name: text(record.displayName) ?? text(record.name) ?? record.projectId as string, path: record.projectPath as string }))
    .sort((left, right) => left.name.localeCompare(right.name));
}

/** The last name of a path, whatever its separators. */
export function nameOfPath(path: string): string {
  return path.replace(/[\\/]+$/u, "").split(/[\\/]/u).at(-1) ?? path;
}

/**
 * The name of an artifact made from its title: the name of its folder, 1 to 64 lowercase letters, digits and hyphens,
 * no hyphen at either end and no two in a row. Empty when the title has no letter or digit a name can hold.
 */
export function artifactNameOf(title: string): string {
  return title.normalize("NFKD").replace(/[\u0300-\u036f]/gu, "").toLowerCase().replace(/[^a-z0-9]+/gu, "-").replace(/^-+|-+$/gu, "").slice(0, 64).replace(/-+$/u, "");
}

/** Whether a text is the name of an artifact. */
export function isArtifactName(name: string): boolean {
  return /^[a-z0-9]+(?:-[a-z0-9]+)*$/u.test(name) && name.length <= 64;
}

/** The artifacts of a list, grouped by the project that holds them, the projects by name and those of no project last. */
export function byProject(artifacts: readonly CatalogArtifact[], projects: readonly CatalogProject[]): { project: CatalogProject | null; artifacts: CatalogArtifact[] }[] {
  const groups = new Map<string, CatalogArtifact[]>();
  for (const artifact of artifacts) {
    const key = artifact.repositoryId ?? "";
    const group = groups.get(key);
    if (group) group.push(artifact); else groups.set(key, [artifact]);
  }
  const named = new Map(projects.map(project => [project.id, project]));
  return [...groups].map(([id, list]) => ({ project: named.get(id) ?? (id ? { id, name: id, path: "" } : null), artifacts: list }))
    .sort((left, right) => left.project === null ? 1 : right.project === null ? -1 : left.project.name.localeCompare(right.project.name));
}
