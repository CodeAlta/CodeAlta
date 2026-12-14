import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import { createTierStore, readTierState } from "./modelTiers";
import { ModelTierSettings } from "./ModelTierSettings";
import { ShellLanguageContext } from "./shellLanguage";

const never = () => assert.fail("rendering must not act");
const provider = (id: string, name: string): ModelCatalogProvider =>
  ({ id, name, type: id, enabled: true, availability: "Ready", defaultModel: null, isDefault: false, observedAt: null });
const model = (id: string, name: string, efforts: string[]): ModelCatalogModel =>
  ({ id, name, efforts, defaultEffort: null, description: null, contextTokens: null, inputTokens: null, outputTokens: null, reasoning: true, tools: true, structuredOutput: null, imageInput: null });

test("the tiers show their models in order with their efforts, the model each gives, and the fallback", () => {
  const store = createTierStore(() => Promise.reject(new Error("not read")));
  store.set("epoch", readTierState({
    fallback: { enabled: true, onQuota: true, onUnavailable: false, resume: false, maxResumes: 5 },
    tiers: [
      { tier: "complex", builtIn: true, label: null, description: null, targets: [{ providerKey: "claude-code", modelId: "opus", reasoning: ["High", "XHigh"] }, { providerKey: "gone", modelId: "m", reasoning: [] }],
        choice: { providerKey: "claude-code", modelId: "opus", reasoning: "High", providerName: "Claude Code", modelName: "Opus" } },
      { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null },
      { tier: "quick", builtIn: true, label: null, description: null, targets: [{ providerKey: "claude-code", modelId: "haiku", reasoning: ["Low"] }], choice: null },
    ],
  })!);
  const html = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, {
      epoch: "epoch", store, api: { saveModelTiers: never },
      providers: [provider("claude-code", "Claude Code")],
      models: new Map([["claude-code", [model("opus", "Opus", ["Medium", "High", "XHigh"]), model("haiku", "Haiku", ["Low"])]]]),
    })));

  assert.match(html, /<h2 id="model-tiers-title">Model tiers<\/h2>/);
  assert.match(html, /aria-label="Complex"[^>]*>.*Gives Opus · High/);
  assert.match(html, /aria-label="Standard"[^>]*>.*No model yet\./);
  assert.match(html, /aria-label="Quick"[^>]*>.*No model ready/);
  // The models in order, named by the provider's inventory, with their efforts in order.
  assert.ok(html.indexOf("<strong>Opus</strong>") < html.indexOf("<strong>m</strong>"));
  assert.ok(html.indexOf(">High<") < html.indexOf(">XHigh<"));
  // A provider that is no longer configured is named by its key, and said.
  assert.match(html, /data-missing="true" title="Not a configured provider">gone</);
  assert.match(html, /aria-label="Remove Opus from Complex"/);
  assert.match(html, /aria-label="Move Opus"/);
  // The model of a row is a button that changes it, a row of a missing provider included.
  assert.match(html, /<button type="button" class="model-tier-model"[^>]*aria-label="Change the model of Opus"/);
  assert.match(html, /<button type="button" class="model-tier-model"[^>]*aria-label="Change the model of m"/);
  assert.match(html, /aria-label="Add a model to Standard"/);
  // The fallback and its triggers.
  assert.match(html, /Fall back to the next model of the tier when a provider fails/);
  assert.match(html, /Quota reached/);
});

test("tiers that are not read show no tier and no fallback to change, and say when they could not be read", async () => {
  const store = createTierStore(() => Promise.reject(new Error("no answer")));
  const render = (spaceId: string | null) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, { epoch: "epoch", spaceId, store, api: { saveModelTiers: never }, providers: [], models: new Map() })));
  for (const spaceId of [null, "business"]) {
    assert.equal(render(spaceId), '<p role="status" class="model-tiers-unread">Loading…</p>', "nothing that a change would save over what the host holds");
    await store.refresh("epoch", spaceId ? { spaceId } : null);
    const failed = render(spaceId);
    assert.match(failed, /^<div[^>]*role="alert"[^>]*>.*The model tiers could not be read\.<button[^>]*>.*Try again.*<\/button><\/div>$/);
    assert.doesNotMatch(failed, /<input|model-tier-settings/);
  }

  // Tiers that were read, and that the host no longer confirms: another window may have changed them, and a save
  // replaces them all. They are not offered to be changed until a reading answers.
  const read = { fallback: { enabled: true, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
    tiers: [{ tier: "complex", builtIn: true, label: null, description: null, targets: [{ providerKey: "claude-code", modelId: "opus", reasoning: [] }], choice: null }, { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null }] };
  const stale = createTierStore(() => Promise.reject(new Error("no answer")));
  stale.set("epoch", readTierState(read)!);
  const html = (store: typeof stale) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, { epoch: "epoch", store, api: { saveModelTiers: never }, providers: [], models: new Map() })));
  assert.match(html(stale), /class="model-tier-settings"/);
  await stale.refresh("epoch");
  assert.match(html(stale), /The model tiers could not be read\./);
  assert.doesNotMatch(html(stale), /<input|model-tier-settings|opus/);
  stale.set("epoch", readTierState(read)!);
  assert.match(html(stale), /class="model-tier-settings"/, "an answer of the host shows them again");
});

test("tiers the settings file writes wrong say so above the empty tiers a change would write", () => {
  const store = createTierStore(() => Promise.reject(new Error("not read")));
  const render = () => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, { epoch: "epoch", store, api: { saveModelTiers: never }, providers: [], models: new Map() })));
  const reply = { fallback: { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
    tiers: [{ tier: "complex", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null }] };
  store.set("epoch", readTierState({ ...reply, status: "invalid", message: "tiers.quick[0]: no model" })!);
  const invalid = render();
  assert.match(invalid, /role="alert"[^>]*>.*The settings file writes the model tiers wrong: they are shown as none, and a change here writes them again\.<div class="muted-text">tiers\.quick\[0\]: no model<\/div>/);
  assert.ok(invalid.indexOf("writes the model tiers wrong") < invalid.indexOf("model-tier-columns"), "above the tiers");
  // The host permits the repair: the tiers are there to be written again.
  assert.match(invalid, /aria-label="Add a model to Quick"/);
  // The tiers of a space are not the place of the repair: they would only be replaced by none.
  store.set("epoch", readTierState({ ...reply, status: "invalid", message: "tiers.quick[0]: no model" })!, { spaceId: "business" });
  const space = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, { epoch: "epoch", spaceId: "business", store, api: { saveModelTiers: never }, providers: [], models: new Map() })));
  assert.match(space, /Repair them on the Tiers tab of Settings &gt; Models\./);
  assert.doesNotMatch(space, /<input|model-tier-columns|Add a model/);
  store.set("epoch", readTierState({ ...reply, status: "ok", message: null })!);
  assert.doesNotMatch(render(), /writes the model tiers wrong/);
});

test("the resume after a limit is offered with the fallback on quota, and its number of resumes once it is on", () => {
  const render = (fallback: { enabled: boolean; onQuota: boolean; resume: boolean; maxResumes: number }) => {
    const store = createTierStore(() => Promise.reject(new Error("not read")));
    store.set("epoch", readTierState({ fallback: { onUnavailable: true, ...fallback },
      tiers: [{ tier: "complex", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null }, { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null }] })!);
    return renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
      createElement(ModelTierSettings, { epoch: "epoch", store, api: { saveModelTiers: never }, providers: [], models: new Map() })));
  };

  assert.doesNotMatch(render({ enabled: false, onQuota: true, resume: true, maxResumes: 5 }), /Resume when the limit resets/);
  assert.doesNotMatch(render({ enabled: true, onQuota: false, resume: true, maxResumes: 5 }), /Resume when the limit resets/, "Only a limit resets.");
  const off = render({ enabled: true, onQuota: true, resume: false, maxResumes: 5 });
  assert.match(off, /Resume when the limit resets/);
  assert.doesNotMatch(off, /times in a row/);
  const on = render({ enabled: true, onQuota: true, resume: true, maxResumes: 3 });
  assert.match(on, /<input[^>]*aria-label="Automatic resumes in a row"[^>]*value="3"/);
  assert.match(on, /At most.*times in a row/);
});

test("the global tiers name the spaces of a provider that is not in all of them, and those of a space say a provider it has not got", () => {
  const store = createTierStore(() => Promise.reject(new Error("not read")));
  const reply = {
    fallback: { enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: 5 },
    tiers: [
      { tier: "complex", builtIn: true, label: null, description: null, targets: [{ providerKey: "work-claude", modelId: "opus", reasoning: [] }, { providerKey: "claude-code", modelId: "opus", reasoning: [] }], choice: null },
      { tier: "standard", builtIn: true, label: null, description: null, targets: [], choice: null },
      { tier: "quick", builtIn: true, label: null, description: null, targets: [], choice: null },
    ],
  };
  store.set("epoch", readTierState(reply)!);
  store.set("epoch", readTierState({ ...reply, source: "space" })!, { spaceId: "personal" });
  const spaces = { of: (key: string) => key === "work-claude" ? ["business", "client"] : [], name: (id: string) => id === "business" ? "Business" : "Client" };
  const render = (spaceId: string | null) => renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: never } },
    createElement(ModelTierSettings, {
      epoch: "epoch", store, api: { saveModelTiers: never }, spaceId, spaces,
      providers: [provider("claude-code", "Claude Code"), provider("work-claude", "Work Claude")],
      models: new Map([["claude-code", [model("opus", "Opus", [])]], ["work-claude", [model("opus", "Opus", [])]]]),
    })));

  const global = render(null);
  assert.match(global, /<span class="model-tier-provider" title="Only in Business, Client">Work Claude · Only in Business, Client<\/span>/);
  assert.match(global, /<span class="model-tier-provider">Claude Code<\/span>/);
  assert.doesNotMatch(global, /data-outside/);

  const personal = render("personal");
  assert.match(personal, /data-outside="true" title="Not in this space">Work Claude · Not in this space</);
  assert.match(personal, /<span class="model-tier-provider">Claude Code<\/span>/);
  // The space has its own fallback.
  assert.match(personal, /Fall back to the next model of the tier when a provider fails/);
});
