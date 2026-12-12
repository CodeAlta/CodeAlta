/** The git facts shown beside the composer: the branch (or a short commit when detached) and the changes against HEAD. */
export type ProjectGitView = Readonly<{ branch: string | null; detached: boolean;
  changes: Readonly<{ insertions: number; deletions: number; files: number }> | null }>;

const count = (value: unknown): value is number => Number.isInteger(value) && (value as number) >= 0;

/** A repository choice for a project outside git. Only its root goes to checkout RPCs; the editor uses the project-relative path. */
export type ProjectRepository = Readonly<{ root: string; path: string; changedFiles: number | null }>;

export function projectRepositories(reply: unknown, projectId: string): readonly ProjectRepository[] | null {
  const value = reply as Record<string, unknown> | null;
  if (!value || value.projectId !== projectId || !Array.isArray(value.repositories) || !value.repositories.length) return null;
  const choices: ProjectRepository[] = [];
  for (const repo of value.repositories) {
    if (!repo || typeof repo.root !== "string" || !repo.root || typeof repo.path !== "string" || /[\\:\0-\x1f]/.test(repo.path)
      || repo.path.split("/").some((part: string) => !part || part === "." || part === "..")
      || repo.changedFiles !== null && !count(repo.changedFiles)) return null;
    choices.push({ root: repo.root, path: repo.path, changedFiles: repo.changedFiles });
  }
  return choices;
}

/** Accepts a well-formed `projectGit.status` answer for the asked project; anything else shows nothing. */
export function projectGitStatus(reply: unknown, projectId: string): ProjectGitView | null {
  if (!reply || typeof reply !== "object") return null;
  const value = reply as Record<string, unknown>;
  if (value.status !== "ok" || value.projectId !== projectId || typeof value.detached !== "boolean") return null;
  if (value.branch === null ? !projectRepositories(value, projectId) : typeof value.branch !== "string" || !value.branch || value.branch.length > 256) return null;
  const changes = count(value.insertions) && count(value.deletions) && count(value.changedFiles)
    ? { insertions: value.insertions, deletions: value.deletions, files: value.changedFiles } : null;
  return { branch: value.branch as string | null, detached: value.detached, changes };
}
