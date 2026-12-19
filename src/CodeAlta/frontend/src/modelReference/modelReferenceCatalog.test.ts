import assert from "node:assert/strict";
import test from "node:test";
import { catalogFreshnessMilliseconds, createModelReferenceCatalogCache, type ModelReferenceCatalogApi } from "./modelReferenceCatalog";

test("catalog cache reuses fresh snapshots, separates project prompts, isolates epochs, and reports provider problems", async () => {
  let clock = 1_000;
  let providerCalls = 0;
  const modelCalls: string[] = [];
  const promptCalls: (string | null)[] = [];

  const api: ModelReferenceCatalogApi = {
    providers: async request => {
      providerCalls++;
      return {
        status: "ok",
        epoch: request.expectedEpoch,
        truncated: false,
        providers: [
          { id: "claude-code", name: "Claude Code", enabled: true, availability: "Ready", type: "claude-code", isDefault: true, defaultModel: "opus", observedAt: null },
          { id: "signed-out", name: "Signed Out", enabled: true, availability: "Failed", type: "codex", isDefault: false, defaultModel: null, observedAt: null, reason: "codex-cli-signed-out" },
          { id: "broken", name: "Broken", enabled: true, availability: "Ready", type: "openai", isDefault: false, defaultModel: null, observedAt: null },
          { id: "off", name: "Off", enabled: false, availability: "Unknown", type: "openai", isDefault: false, defaultModel: null, observedAt: null },
        ],
      };
    },
    models: async request => {
      modelCalls.push(request.providerId);
      if (request.providerId === "signed-out") {
        return { status: "unavailable", epoch: request.expectedEpoch, providerId: request.providerId, availability: "Failed", models: [], truncated: false, reason: "codex-cli-signed-out" };
      }
      if (request.providerId === "broken") throw new Error("network");
      return {
        status: "ok",
        epoch: request.expectedEpoch,
        providerId: request.providerId,
        availability: "Ready",
        truncated: false,
        models: [{ id: "opus", name: "Opus", description: null, efforts: ["High"], defaultEffort: "High", contextTokens: null, inputTokens: null, outputTokens: null, reasoning: true, tools: true, structuredOutput: true, imageInput: true }],
      };
    },
    prompts: async request => {
      promptCalls.push(request.projectId);
      return {
        status: "ok",
        projectId: request.projectId,
        omitted: 0,
        prompts: [{
          id: request.projectId ? `proj-${request.projectId}` : "default",
          name: request.projectId ? "Project Prompt" : "Default",
          description: null, kind: "Agent", scope: request.projectId ? "Project" : "BuiltIn",
          readOnly: false, shadowed: false, shadowedByScope: null, systemPromptId: null, append: false, inherits: [],
        }],
      };
    },
  };

  const cache = createModelReferenceCatalogCache(() => clock);
  const first = await cache.read("e1", "p1", api);
  assert.equal(first.projectId, "p1");
  assert.equal(first.failed, false);
  assert.equal(providerCalls, 1);
  assert.deepEqual(modelCalls.sort(), ["broken", "claude-code", "signed-out"]);
  assert.equal(first.models.get("claude-code")?.length, 1);
  assert.equal(first.problems.get("signed-out"), "signed_out");
  assert.equal(first.problems.get("broken"), "failed");
  assert.equal(cache.isFresh("e1", "p1"), true);

  // Second read within freshness window reuses cached models and prompts.
  await cache.read("e1", "p1", api);
  assert.equal(providerCalls, 1);
  assert.deepEqual(promptCalls, ["p1"]);

  // Switching project reuses cached models while fetching that project's prompts.
  const otherProject = await cache.read("e1", "p2", api);
  assert.equal(providerCalls, 1);
  assert.deepEqual(promptCalls, ["p1", "p2"]);
  assert.equal(otherProject.prompts[0].id, "proj-p2");
  assert.equal(cache.peek("e1", "p1")?.prompts[0].id, "proj-p1");

  // Advancing past freshness triggers a refresh.
  clock += catalogFreshnessMilliseconds + 1;
  assert.equal(cache.isFresh("e1", "p1"), false);
  await cache.read("e1", "p1", api);
  assert.equal(providerCalls, 2);

  // Epoch change invalidates previous cache completely.
  assert.equal(cache.peek("e2", "p1"), null);
  await cache.read("e2", "p1", api);
  assert.equal(providerCalls, 3);
});
function catalogApi(id: string): ModelReferenceCatalogApi {
  return {
    providers: async request => ({ status: "ok", epoch: request.expectedEpoch, truncated: false, providers: [
      { id, name: id, enabled: true, availability: "Ready", type: id, isDefault: true, defaultModel: null, observedAt: null },
    ] }),
    models: async request => ({ status: "ok", epoch: request.expectedEpoch, providerId: request.providerId, availability: "Ready", models: [], truncated: false }),
    prompts: async request => ({ status: "ok", projectId: request.projectId, omitted: 0, prompts: [
      { id, name: id, description: null, kind: "Agent", scope: "BuiltIn", readOnly: true, shadowed: false, shadowedByScope: null, systemPromptId: null, append: false, inherits: [] },
    ] }),
  };
}

test("late replies cannot repopulate a reset cache or overwrite a newer refresh or epoch", async () => {
  for (const change of ["reset", "refresh", "epoch"]) {
    const cache = createModelReferenceCatalogCache();
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    const slow = catalogApi("old");
    let calls = 0;
    const api: ModelReferenceCatalogApi = { ...slow,
      providers: async (request, options) => { calls++; await pending; return slow.providers(request, options); },
      prompts: async (request, options) => { calls++; await pending; return slow.prompts(request, options); },
    };
    const reads = [cache.read("one", null, api), cache.read("one", null, api)];
    const epoch = change === "epoch" ? "two" : "one";
    if (change === "reset") cache.reset();
    else await cache.read(epoch, null, catalogApi("new"), true);
    release();
    await Promise.all(reads);
    assert.equal(calls, 2);
    const snapshot = cache.peek(epoch, null);
    if (change === "reset") assert.equal(snapshot, null);
    else {
      assert.equal(snapshot?.providers[0]?.id, "new", change);
      assert.equal(snapshot?.prompts[0]?.id, "new", change);
    }
  }
});

test("stale models and wrong-project or failed prompts are not cached as successful reads", async () => {
  const cache = createModelReferenceCatalogCache();
  const api = catalogApi("global");
  const stale = await cache.read("e", null, { ...api,
    models: async (request, options) => ({ ...await api.models(request, options), epoch: "old" }),
  });
  assert.equal(stale.models.size, 0);
  assert.equal(cache.isFresh("e", null), false);
  const failures: ModelReferenceCatalogApi["prompts"][] = [
    async () => { throw Error("offline"); },
    (request, options) => api.prompts({ ...request, projectId: "other" }, options),
  ];
  for (const prompts of failures) {
    const result = await cache.read("e", "p", { ...api, prompts });
    assert.equal(result.promptsFailed, true);
    assert.equal(result.prompts.length, 0);
    assert.equal(result.providers[0].id, "global");
    assert.equal(result.problems.get("global"), "unavailable");
    assert.equal(cache.isFresh("e", "p"), false);
  }
  assert.equal((await cache.read("e", "p", api)).prompts[0].id, "global");
  const empty = await cache.read("e", "empty", { ...api,
    prompts: async request => ({ status: "ok", projectId: request.projectId, prompts: [], omitted: 0 }),
  });
  assert.equal(empty.promptsFailed, false);
  assert.equal(cache.isFresh("e", "empty"), true);
});
