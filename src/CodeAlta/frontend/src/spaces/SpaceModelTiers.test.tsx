import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { GlobalConfigModelTiersResponse } from "#neoastra";
import { createTierStore, readTierState } from "../modelTiers";
import { ShellLanguageContext } from "../shellLanguage";
import { SpaceModelTiers } from "./SpaceModelTiers";
import { readAssignments, type Space } from "./spaces";
import type { SpacesHub } from "./spacesHub";

const never = () => assert.fail("rendering must not act");
const space: Space = { id: "business", name: "Business", description: null, icon: null, color: null, isDefault: false, projectIds: [], file: null, agentPrompt: null, disabledTools: [], ownTiers: false, ownAdaptive: false, identityEmail: null, identityParts: [], ownAppearance: false, sceneCount: 0 };
const reply = (source: "global" | "space"): GlobalConfigModelTiersResponse => ({
  status: "ok", message: null, source, spaceId: "business", adaptiveSource: "global", adaptive: null, adaptiveReady: false, adaptiveProposal: null, pending: false,
  fallback: { enabled: true, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
  tiers: [
    { tier: "complex", builtIn: true, label: null, description: null, targets: [{ providerKey: "claude-code", modelId: "opus", reasoning: ["High"] }],
      choice: { providerKey: "claude-code", modelId: "opus", reasoning: "High", providerName: "Claude Code", modelName: "Opus" } },
    { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null },
    { tier: "quick", builtIn: true, label: null, description: null, targets: source === "space" ? [{ providerKey: "claude-code", modelId: "haiku", reasoning: ["Low"] }] : [], choice: null },
  ],
});

function render(source: "global" | "space" | null, store = createTierStore(() => Promise.reject(new Error("not read")))) {
  if (source) store.set("epoch", readTierState(reply(source))!, { spaceId: "business" });
  const snapshot = { spaces: [space], assignments: readAssignments({ status: "ok", providers: [{ key: "codex", spaces: ["personal"] }], mcpServers: [], plugins: [], skills: [], prompts: [] }) };
  const hub = { hostEpoch: () => "epoch", subscribe: () => () => {}, getSnapshot: () => snapshot } as unknown as SpacesHub;
  return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(SpaceModelTiers, { space, spaces: [space], hub, canEdit: true, busy: false, run: never, store, api: { saveModelTiers: never, saveAdaptive: never } })));
}

test("a space on the global tiers says what they give, and one with tiers of its own edits them with its own fallback", () => {
  const global = render("global");
  assert.match(global, /<option value="global" selected="">Use global<\/option>/);
  assert.match(global, /Complex: Opus · High/);
  assert.doesNotMatch(global, /model-tier-columns/);
  assert.doesNotMatch(global, /Fall back to the next model/, "The usual settings have their fallback on Settings > Models.");

  const own = render("space");
  assert.match(own, /<option value="space" selected="">Customize<\/option>/);
  assert.match(own, /class="model-tier-settings" data-space="true" aria-label="Model tiers"/);
  assert.match(own, /<strong>haiku<\/strong>/);
  // The space has a fallback of its own beside its tiers.
  assert.match(own, /Fall back to the next model of the tier when a provider fails/);
  assert.doesNotMatch(own, /id="model-tiers-title"/);
});

test("Adaptive follows its own source, even with no levels or no tiers of the space", () => {
  const global = render("space");
  assert.match(global, /data-setting="spaces.adaptive"/);
  assert.match(global, /<option value="global" selected="">Use the global settings<\/option>/);
  assert.doesNotMatch(global, /adaptive-grid/);

  const store = createTierStore(never);
  store.set("epoch", readTierState({ ...reply("global"), adaptiveSource: "space", adaptive: { level: "high", levels: [] } })!, { spaceId: "business" });
  const own = render(null, store);
  assert.match(own, /id="space-adaptive-business"/);
  assert.match(own, /class="adaptive-grid"/);
  assert.match(own, /Give a level its model to use Adaptive/);
  assert.doesNotMatch(own, /model-tier-columns|Set up Adaptive|models.adaptive/);
});

test("while the settings file writes the tiers wrong, a space is not offered to customize the empty tiers the host answers", () => {
  // The host answers no tier for the space too, whatever it holds: Customize would replace its tiers by none.
  const store = createTierStore(() => Promise.reject(new Error("not read")));
  store.set("epoch", readTierState({ ...reply("global"), status: "invalid", message: "tiers.quick[0]: no model",
    tiers: [{ tier: "complex", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null }] })!, { spaceId: "business" });
  const invalid = render(null, store);
  assert.match(invalid, /<select[^>]*disabled=""/);
  assert.match(invalid, /role="alert"[^>]*>.*The settings file writes the model tiers wrong\. Repair them on the Tiers tab of Settings &gt; Models\.<div class="muted-text">tiers\.quick\[0\]: no model<\/div>/);
  assert.doesNotMatch(invalid, /model-tier-settings|No model ready|a change here writes them again/);

  // A space whose own file writes custom tiers wrong still edits its kept tiers and its Adaptive settings, and can repair on save.
  const ownInvalidStore = createTierStore(() => Promise.reject(new Error("not read")));
  ownInvalidStore.set("epoch", readTierState({ ...reply("space"), status: "invalid", message: "new_sessions.custom_tiers[2].name: bad" })!, { spaceId: "business" });
  const ownInvalid = render(null, ownInvalidStore);
  assert.doesNotMatch(ownInvalid, /id="space-tiers-business"[^>]*disabled=""/);
  assert.match(ownInvalid, /The space file writes the model tiers wrong: invalid entries were left out, and a change here writes them again\./);
  assert.match(ownInvalid, /data-setting="spaces.adaptive"/);
});

test("until the tiers of a space are read, nothing of them can be changed; a read that failed says so and offers to try again", async () => {
  // Not read yet: the choice is not offered, and no tier or fallback that a change would save empty.
  const store = createTierStore(() => Promise.reject(new Error("no answer")));
  const loading = render(null, store);
  assert.match(loading, /<select[^>]*disabled=""/);
  assert.match(loading, /<p role="status" class="model-tiers-unread">Loading…<\/p>/);
  assert.doesNotMatch(loading, /model-tier-settings|model-tier-columns|Fall back to the next model|Try again/);

  // The host did not answer.
  await store.refresh("epoch", { spaceId: "business" });
  const failed = render(null, store);
  assert.match(failed, /role="alert"[^>]*>.*The model tiers could not be read\.<button/);
  assert.match(failed, /Try again/);
  assert.match(failed, /<select[^>]*disabled=""/);
  assert.doesNotMatch(failed, /Loading…|model-tier-settings|Fall back to the next model/);
  // The tiers of another space, or the global ones, are another reading.
  assert.equal(store.failed("epoch"), false);

  // Tiers of its own that were read, and that the host no longer confirms, are not offered to be changed either.
  const stale = createTierStore(() => Promise.reject(new Error("no answer")));
  assert.match(render("space", stale), /class="model-tier-settings" data-space="true"/);
  await stale.refresh("epoch", { spaceId: "business" });
  const unconfirmed = render(null, stale);
  assert.match(unconfirmed, /The model tiers could not be read\./);
  assert.match(unconfirmed, /<select[^>]*disabled=""/);
  assert.doesNotMatch(unconfirmed, /model-tier-settings|haiku|Fall back to the next model/);
});
