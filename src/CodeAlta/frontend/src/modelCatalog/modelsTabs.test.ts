import assert from "node:assert/strict";
import test from "node:test";
import { translate, type MessageKey } from "../localization";
import { emptyTiers, type TierState } from "../modelTiers";
import { builtInSettings } from "../settings/settingsCatalog";
import { settingResults } from "../settings/settingsSearch";
import { modelsPageLink, modelsTabSettings, modelsTabStatus, modelsTabs, readModelsPageLink } from "./modelsTabs";

const t = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => translate("en", key, parameters);

test("Settings > Models opens on its first tab, the list of the models, and a link names another", () => {
  assert.deepEqual([...modelsTabs], ["models", "tiers", "adaptive"]);
  assert.equal(readModelsPageLink("models"), "models");
  for (const tab of modelsTabs) assert.equal(readModelsPageLink(modelsPageLink(tab)), tab);
  assert.equal(readModelsPageLink("models/adaptive", "models.tiers"), "adaptive", "the tab the link names");
  for (const other of ["providers", "modelServers", "models/nothing", "models/tiers/more"]) assert.equal(readModelsPageLink(other, "models.tiers"), undefined, other);
});

test("every setting of the page opens the tab that holds it", () => {
  const settings = builtInSettings.filter(entry => entry.page === "models").map(entry => entry.id);
  assert.deepEqual(Object.keys(modelsTabSettings).sort(), [...settings].sort(), "each setting of the catalog has its tab");
  assert.equal(readModelsPageLink("models", "models.picker_rows"), "models");
  assert.equal(readModelsPageLink("models", "models.tiers"), "tiers");
  for (const id of settings.filter(id => id.startsWith("models.fallback."))) assert.equal(readModelsPageLink("models", id), "tiers", id);
  assert.equal(readModelsPageLink("models", "models.adaptive"), "adaptive");
  assert.equal(readModelsPageLink("models", "sessions.title"), "models", "a setting of another page opens the first tab");
  // What the search of Settings opens for a setting of a tab is that tab.
  const opened: string[] = [];
  settingResults(builtInSettings, "resume when the limit resets", "en", (page, setting) => opened.push(readModelsPageLink(page, setting) ?? "?"))[0].run();
  assert.deepEqual(opened, ["tiers"]);
});

test("a tab says in a few words what it holds, once it is read", () => {
  const model = { providerKey: "a", modelId: "m", reasoning: [] };
  const tiers: TierState = { ...emptyTiers, tiers: emptyTiers.tiers.map(entry => entry.tier === "complex" ? { ...entry, targets: [model] } : entry) };
  assert.equal(modelsTabStatus("models", 128, tiers, t), "128");
  assert.equal(modelsTabStatus("models", null, tiers, t), null);
  assert.equal(modelsTabStatus("tiers", 128, tiers, t), "1 model");
  assert.equal(modelsTabStatus("tiers", 0, { ...tiers, tiers: tiers.tiers.map(entry => entry.tier === "quick" ? { ...entry, targets: [model] } : entry), fallback: { ...tiers.fallback, enabled: true } }, t), "2 models · fallback on");
  assert.equal(modelsTabStatus("tiers", 0, emptyTiers, t), "0 models");
  assert.equal(modelsTabStatus("adaptive", 0, tiers, t), "Disabled");
  assert.equal(modelsTabStatus("adaptive", 0, { ...tiers, adaptive: { level: "medium", levels: [] } }, t), "Enabled");
  for (const tab of ["tiers", "adaptive"] as const) assert.equal(modelsTabStatus(tab, 3, null, t), null);
});
