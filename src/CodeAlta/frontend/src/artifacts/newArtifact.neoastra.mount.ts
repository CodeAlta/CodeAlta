// In-memory bridge for the dialog. The fixture never creates an artifact or session on disk.
export * from "../demo-api";
export const artifacts = {
  projectFolders: async () => ({ status: "ok", existingArtifactFolders: [], topFolders: [] }),
  create: async ({ type }: { type: string }) => ({ status: "ok", folder: "/repo/report", sessionKind: `artifact/${type}` }),
};
