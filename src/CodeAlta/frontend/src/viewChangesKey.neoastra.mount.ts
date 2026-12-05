// The isolated bridge of the session window, with projects that are git repositories: the Workspace chip above the
// prompt shows their branch and their changes.
import { projectGit as demoGit } from "./demo-api";
export * from "./selectedSessionMenu.neoastra.mount";

export const projectGit = {
  ...demoGit,
  status: async (request: { projectId: string }) => ({ status: "ok", projectId: request.projectId, branch: "main", detached: false, insertions: 12, deletions: 3, changedFiles: 2 }),
};
