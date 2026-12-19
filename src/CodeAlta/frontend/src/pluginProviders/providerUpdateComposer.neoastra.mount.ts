// Synthetic host for the real draft model reads, including replies delivered after cancellation.
export * from "../demo-api";

export const catalog = {
  updated: false,
  holdRefresh: false,
  releaseRefresh: () => {},
  refreshing: false,
};

export const workspace = {
  draftPrompts: async ({ expectedHostEpoch }: { expectedHostEpoch: string }) => ({
    status: "ok", hostEpoch: expectedHostEpoch, projectId: null, projectPath: null, prompts: [{ id: "default", name: "Default" }],
  }),
  draftPermissionModes: async ({ expectedHostEpoch, providerId }: { expectedHostEpoch: string; providerId: string }) => ({
    status: "ok", hostEpoch: expectedHostEpoch, providerId, permissionModes: [], defaultPermissionMode: null,
  }),
};

export const modelCatalog = {
  revalidate: async ({ expectedEpoch }: { expectedEpoch: string }) => {
    if (catalog.holdRefresh) await new Promise<void>(resolve => { catalog.releaseRefresh = resolve; });
    return { status: "ok", epoch: expectedEpoch };
  },
  models: async ({ expectedEpoch, providerId }: { expectedEpoch: string; providerId: string }) => ({
    status: "ok", epoch: expectedEpoch, providerId, availability: "Ready",
    models: [{ id: "gemini", name: catalog.updated ? "Gemini New" : "Gemini Old", efforts: [], defaultEffort: null }],
  }),
};
