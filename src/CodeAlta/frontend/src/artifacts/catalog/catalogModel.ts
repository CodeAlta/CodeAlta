import { formatLocale } from "../../localization";

// What the catalog of artifacts reads: the records the commands of `alta artifact` write (one JSON object per line), as
// the plugin passes them on. The canvas does nothing an agent cannot, and reads what an agent reads.

/** What a command of the plugin answered: its exit code and its records, one JSON object per line. */
export type CatalogAnswer = Readonly<{ exitCode: number; records: string; truncated?: boolean | null; error?: string | null; projectId?: string | null }>;

/** A type of artifact a running plugin brings, as its card shows it. */
export type CatalogType = Readonly<{
  id: string;
  name: string;
  description: string;
  icon: string | null;
  color: string | null;
  command: string | null;
  agentPrompt?: string | null;
  offeredProtocols?: readonly string[] | null;
  inputSlots?: readonly Readonly<{ slot: string; displayName: string; required: boolean; accepts: readonly string[] }>[] | null;
}>;

/** An artifact, as a card or row of the catalog shows it. */
export type CatalogArtifact = Readonly<{
  id: string | null; title: string; description: string | null; typeId: string | null;
  /** `current`, `needsUpgrade`, `newer` or `invalid`. */
  state: string;
  /** The folder of the artifact: what opens it. */
  path: string;
  projectId: string | null; repositoryId: string | null;
  /** Declared by a project (`repo`), installed from outside (`installed`, `global`), kept apart by a session (`scratch`); null for a folder nothing declares. */
  scope: string | null;
  /** The id of the store that keeps it; null when none does. */
  store: string | null;
  labels: readonly string[];
  icon?: string | null;
  color?: string | null;
  banner?: string | null;
  entry?: string | null;
  updatedAt?: string | null;
}>;

/** A place of a store: a folder of this computer, or what a drive names. */
export type CatalogPlace = Readonly<{
  id: string; name: string;
  /** A place the store has of itself, such as the folder a drive gives CodeAlta: it is not disconnected. */
  permanent: boolean;
}>;

/** A store an artifact can be kept in, as one zip: a folder of this computer, or a drive a plugin brings. */
export type CatalogStore = Readonly<{
  id: string; name: string; description: string;
  /** A store of this computer: its places are folders the person names. Another one signs the person in and lets them choose in its own way. */
  local: boolean;
  /** Whether the store can be read and written now; `message` says what to do when it cannot. */
  ready: boolean; message: string | null;
  /** The account the store is signed in with, when the store has a name for it; null for a store without one, and for one nobody is signed in to. */
  account: string | null;
  /** Whether the store keeps a sign-in the person can end: somebody is signed in, with a name or without, or a sign-in is kept that cannot be read now. */
  signedIn: boolean;
  /** Whether connecting does something now: a sign-in, or one more place. Not so for a build the drive does not know, a sign-in that cannot be read, or a store that has every place it can have. */
  canConnect: boolean;
  places: readonly CatalogPlace[];
}>;

/** A project of the catalog; `parentId` names the repository whose map declares it, for a folder inside one. */
export type CatalogProject = Readonly<{ id: string; name: string; path: string; parentId?: string | null }>;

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
  return recordsOf(answer).filter(record => record.type === "alta.artifact.type" && text(record.id)).map(record => {
    const offeredProtocols = Array.isArray(record.offeredProtocols)
      ? record.offeredProtocols
          .map(item => typeof item === "string" ? item : (item && typeof item === "object" ? text((item as Wire).protocol) : null))
          .filter((p): p is string => !!p)
      : undefined;
    const inputSlots = Array.isArray(record.inputSlots)
      ? record.inputSlots
          .filter((item): item is Wire => !!item && typeof item === "object" && !!text((item as Wire).slot))
          .map(item => {
            const rawAccepts = Array.isArray(item.acceptedProtocols) ? item.acceptedProtocols : Array.isArray(item.accepts) ? item.accepts : [];
            return {
              slot: item.slot as string,
              displayName: text(item.displayName) ?? (item.slot as string),
              required: item.required === true,
              accepts: rawAccepts.filter((p): p is string => typeof p === "string" && p.length > 0),
            };
          })
      : undefined;
    return {
      id: record.id as string, name: text(record.name) ?? record.id as string, description: text(record.description) ?? "",
      icon: text(record.icon), color: text(record.color), command: text(record.command),
      ...(text(record.agentPrompt) ? { agentPrompt: text(record.agentPrompt) } : {}),
      ...(offeredProtocols && offeredProtocols.length > 0 ? { offeredProtocols } : {}),
      ...(inputSlots && inputSlots.length > 0 ? { inputSlots } : {}),
    };
  });
}

/** The artifacts of an answer of `alta artifact list`, in the order the command gave them (the best matches first for a search). */
export function artifactsOf(answer: CatalogAnswer | null | undefined): CatalogArtifact[] {
  return recordsOf(answer).filter(record => record.type === "alta.artifact.item" && text(record.path)).map(record => ({
    id: text(record.id), title: text(record.title) ?? nameOfPath(record.path as string), description: text(record.description), typeId: text(record.typeId),
    state: text(record.state) ?? "current", path: record.path as string, projectId: text(record.projectId), repositoryId: text(record.repositoryId), scope: text(record.scope),
    store: text(record.store),
    labels: Array.isArray(record.labels) ? record.labels.filter((label): label is string => typeof label === "string") : [],
    ...(text(record.icon) ? { icon: text(record.icon) } : {}),
    ...(text(record.color) ? { color: text(record.color) } : {}),
    ...(text(record.banner) ? { banner: text(record.banner) } : {}),
    ...(text(record.entry) ? { entry: text(record.entry) } : {}),
    ...(text(record.updatedAt) ? { updatedAt: text(record.updatedAt) } : {}),
  }));
}

/** A space, as a list of artifacts is narrowed by one. */
export type CatalogSpace = Readonly<{ id: string; name: string }>;

/** The spaces of an answer of `alta space list`, in the order the command gave them. */
export function spacesOf(answer: CatalogAnswer | null | undefined): CatalogSpace[] {
  return recordsOf(answer).filter(record => record.type === "alta.space.item" && text(record.id)).map(record => ({ id: record.id as string, name: text(record.name) ?? record.id as string }));
}

/** The projects of an answer of `alta project list --detailed` that are not archived, by name. */
export function projectsOf(answer: CatalogAnswer | null | undefined): CatalogProject[] {
  return recordsOf(answer).filter(record => record.type === "alta.project.item" && text(record.projectId) && text(record.projectPath) && record.archived !== true)
    .map(record => ({ id: record.projectId as string, name: text(record.displayName) ?? text(record.name) ?? record.projectId as string, path: record.projectPath as string,
      parentId: text(record.parentId) }))
    .sort((left, right) => left.name.localeCompare(right.name));
}

/** The stores of an answer of `alta artifact stores`, in the order the command gave them. */
export function storesOf(answer: CatalogAnswer | null | undefined): CatalogStore[] {
  return recordsOf(answer).filter(record => record.type === "alta.artifact.store" && text(record.id)).map(record => ({
    id: record.id as string, name: text(record.name) ?? record.id as string, description: text(record.description) ?? "", local: !text(record.plugin),
    ready: record.ready === true, message: text(record.message), account: text(record.account), signedIn: record.signedIn === true, canConnect: record.canConnect !== false,
    places: (Array.isArray(record.locations) ? record.locations as unknown[] : []).flatMap(place => {
      const value = place && typeof place === "object" ? place as Wire : null;
      const id = text(value?.id);
      return id ? [{ id, name: text(value!.name) ?? id, permanent: value!.permanent === true }] : [];
    }),
  }));
}

/**
 * Whether a text is the full path of a folder, on any system: from the root (`/…`), from a drive (`C:\…`) or from a
 * share (`\\server\share`). The host decides for the system it runs on; this only keeps a name or a relative path
 * from being sent.
 */
export function isFullPath(path: string): boolean {
  return /^(?:\/|[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+)/u.test(path) && !/[\u0000-\u001f\u007f]/u.test(path);
}

/** The projects an artifact can be created in: those of their own, not a folder a map declares inside one. */
export function creationProjects(projects: readonly CatalogProject[]): CatalogProject[] {
  return projects.filter(project => !project.parentId);
}

/**
 * The project of its own that holds a project: itself, or the repository above a folder a map declares. Null when the
 * project is not listed, or its repository is not: nothing is guessed in its place.
 */
export function repositoryOf(projects: readonly CatalogProject[], projectId: string | null | undefined): CatalogProject | null {
  const byId = new Map(projects.map(project => [project.id, project]));
  let current = projectId ? byId.get(projectId) ?? null : null;
  for (let depth = 0; current?.parentId && depth < 16; depth++) current = byId.get(current.parentId) ?? null;
  return current && !current.parentId ? current : null;
}

/** The artifact a command made, created or installed from a zip, as its record says; null when the answer names none. */
export function createdOf(answer: CatalogAnswer | null | undefined): CatalogArtifact | null {
  const record = recordsOf(answer).find(candidate => (candidate.type === "alta.artifact.created" || candidate.type === "alta.artifact.unpacked") && text(candidate.path));
  return record ? artifactsOf({ exitCode: 0, records: JSON.stringify({ ...record, type: "alta.artifact.item" }) })[0] ?? null : null;
}

/**
 * The project a form writes in: the one that was chosen while it is still one of those that hold artifacts, else none
 * (empty). A list read again may no longer have what was chosen before it.
 */
export function chosenProject(projectId: string, holders: readonly Readonly<{ id: string }>[]): string {
  return holders.some(project => project.id === projectId) ? projectId : "";
}

/**
 * Whether a text is the full path of the zip of an artifact, as the person writes it for the system they are on: a file
 * `<anything>.alta-artifact.zip`. The copy gets a name made from that of its file.
 */
export function isArtifactZip(path: string): boolean {
  const file = path.split(/[\\/]/u).at(-1) ?? "";
  return isFullPath(path) && file.length > ".alta-artifact.zip".length && file.toLowerCase().endsWith(".alta-artifact.zip");
}

/** Whether an answer holds less than there is: it was cut, or the command says that it listed only the first ones. */
export function isPartial(answer: CatalogAnswer | null | undefined): boolean {
  return answer?.truncated === true || recordsOf(answer).some(record => record.truncated === true);
}

/** The last name of a path, whatever its separators. */
export function nameOfPath(path: string): string {
  return path.replace(/[\\/]+$/u, "").split(/[\\/]/u).at(-1) ?? path;
}

// The names Windows keeps for devices, which no folder is given (`ArtifactPath` of the host has the same).
const deviceName = /^(?:con|prn|aux|nul|com[1-9]|lpt[1-9])$/u;
const defaultName = "artifact";

/**
 * The name of an artifact made from its title, as the host makes one (`ArtifactName.FromTitle`): its letters without
 * their accents, in lowercase, and a hyphen for everything else, 64 characters at most. A title with no letter or digit
 * a name can hold gives `artifact`, and the name of a device keeps its word behind it (`artifact-nul`).
 */
export function artifactNameOf(title: string): string {
  let name = "";
  for (const character of title.normalize("NFD")) {
    if (name.length === 64) break;
    if (/\p{Mn}/u.test(character)) continue;
    const lower = character.toLowerCase();
    if (/^[a-z0-9]$/u.test(lower)) name += lower;
    else if (name.length > 0 && !name.endsWith("-")) name += "-";
  }
  name = name.replace(/-+$/u, "");
  return name === "" ? defaultName : deviceName.test(name) ? `${defaultName}-${name}` : name;
}

/** Whether a text is the name of an artifact, as the host takes one (`ArtifactName.IsValid`). */
export function isArtifactName(name: string): boolean {
  return /^[a-z0-9]+(?:-[a-z0-9]+)*$/u.test(name) && name.length <= 64 && !deviceName.test(name);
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

export type CatalogSortBy = "recent" | "title" | "type";
export type CatalogGroupBy = "none" | "project" | "type";

/** Sorts a list of artifacts by last updated (newest first), title (A-Z), or type then title. */
export function sortArtifacts(artifacts: readonly CatalogArtifact[], sortBy: CatalogSortBy): CatalogArtifact[] {
  const copy = [...artifacts];
  const stamp = (value: string | null | undefined) => {
    if (!value) return 0;
    const parsed = Date.parse(value);
    return Number.isNaN(parsed) ? 0 : parsed;
  };
  return copy.sort((left, right) => {
    if (sortBy === "recent") {
      const diff = stamp(right.updatedAt) - stamp(left.updatedAt);
      if (diff !== 0) return diff;
    } else if (sortBy === "type") {
      const typeDiff = (left.typeId ?? "").localeCompare(right.typeId ?? "");
      if (typeDiff !== 0) return typeDiff;
    }
    return left.title.localeCompare(right.title);
  });
}

/** Groups artifacts according to the chosen grouping mode (`none`, `project`, or `type`). */
export function groupArtifacts(
  artifacts: readonly CatalogArtifact[],
  groupBy: CatalogGroupBy,
  projects: readonly CatalogProject[],
  types: readonly CatalogType[],
  labels: Readonly<{ noProject: string; unknownType: string }>,
): { key: string; heading: string | null; artifacts: CatalogArtifact[] }[] {
  if (groupBy === "none") return artifacts.length === 0 ? [] : [{ key: "all", heading: null, artifacts: [...artifacts] }];
  if (groupBy === "project") {
    return byProject(artifacts, projects).map(group => ({
      key: `project:${group.project?.id ?? ""}`,
      heading: group.project?.name ?? labels.noProject,
      artifacts: group.artifacts,
    }));
  }
  const typeNames = new Map(types.map(type => [type.id, type.name]));
  const groups = new Map<string, CatalogArtifact[]>();
  for (const artifact of artifacts) {
    const key = artifact.typeId ?? "";
    const bucket = groups.get(key);
    if (bucket) bucket.push(artifact); else groups.set(key, [artifact]);
  }
  return [...groups].map(([id, list]) => ({
    key: `type:${id}`,
    heading: (id ? typeNames.get(id) ?? id : labels.unknownType),
    artifacts: list,
  })).sort((left, right) => (left.heading ?? "").localeCompare(right.heading ?? ""));
}

/** Formats an ISO timestamp as a crisp relative label (`2h ago`, `3d ago`) or short calendar date (`Nov 28`). */
export function formatRelativeTime(iso: string | null | undefined, locale: string, now = Date.now()): string | null {
  if (!iso) return null;
  const parsed = Date.parse(iso);
  if (Number.isNaN(parsed)) return null;
  const seconds = Math.max(0, Math.floor((now - parsed) / 1000));
  if (seconds < 60) return "just now";
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes}m ago`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours}h ago`;
  const days = Math.floor(hours / 24);
  if (days < 7) return `${days}d ago`;
  const date = new Date(parsed);
  const sameYear = date.getFullYear() === new Date(now).getFullYear();
  try {
    return new Intl.DateTimeFormat(formatLocale(locale || undefined), sameYear ? { month: "short", day: "numeric" } : { month: "short", day: "numeric", year: "numeric" }).format(date);
  } catch {
    return date.toISOString().slice(0, 10);
  }
}
