// The isolated bridge of the window, with a host that answers the model tiers: Settings > Models shows its Tiers and
// Adaptive tabs once they are read. Used by modelsSettings.browser.test.ts.
import type { GlobalConfigModelTiersResponse } from "#neoastra";
import { globalConfig as baseConfig } from "../selectedSessionMenu.neoastra.mount";

export * from "../selectedSessionMenu.neoastra.mount";

const tiers: GlobalConfigModelTiersResponse = { status: "ok", message: null, source: "global", spaceId: null, pending: false,
  fallback: { enabled: true, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
  tiers: [{ tier: "complex", targets: [{ providerKey: "fixture", modelId: "new", reasoning: ["High"] }], choice: null }, { tier: "standard", targets: [], choice: null }, { tier: "quick", targets: [], choice: null }],
  adaptive: null, adaptiveReady: false, adaptiveProposal: null };

export const globalConfig = Object.freeze({ ...baseConfig, modelTiers: async () => tiers, saveModelTiers: async () => tiers, saveAdaptive: async () => tiers });
