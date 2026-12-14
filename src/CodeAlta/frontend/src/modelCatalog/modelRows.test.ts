import assert from "node:assert/strict";
import test from "node:test";
import type { ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import { emptyTiers, type TierState } from "../modelTiers";
import { changedFacetValues, changedModelColumns, changedModelListPreferences, defaultModelColumns, defaultModelListPreferences, filterModels, modelFacetCounts, modelRows, modelUses, nextModelSort, offeredFacetValues, orderModels,
  persistModelListPreferences, restoreModelListPreferences, type ModelListPreferences } from "./modelRows";

const provider = (id: string, name = id): ModelCatalogProvider => ({ id, name, type: "openai-chat", enabled: true, availability: "Ready", isDefault: false, defaultModel: null, observedAt: null });
const model = (id: string, more: Partial<ModelCatalogModel> = {}): ModelCatalogModel => ({ id, name: id, description: null, efforts: [], defaultEffort: null, contextTokens: null,
  inputTokens: null, outputTokens: null, reasoning: null, tools: null, structuredOutput: null, imageInput: null, ...more });

const providers = [provider("zeta", "Zeta"), provider("alpha", "Alpha")];
const models = new Map([
  ["zeta", [
    model("z-large", { name: "Large", contextTokens: 400_000, reasoning: true, tools: true, imageInput: true, price: { input: 5, output: 25, cacheRead: null, cacheWrite: null, source: "zeta" }, releaseDate: "2026-05-22" }),
    model("z-small", { name: "Small", contextTokens: 128_000, reasoning: false, tools: true, price: { input: 0.5, output: 2, cacheRead: null, cacheWrite: null, source: "zeta" }, releaseDate: "2026-10-01", description: "Fast and inexpensive" }),
    model("z-old", { name: "Old", contextTokens: 32_000, deprecated: true }),
  ]],
  ["alpha", [
    model("a-open", { name: "Open", contextTokens: 200_000, tools: true, structuredOutput: true, openWeights: true }),
    model("a-mini", { name: "Mini", reasoning: true, tools: true, imageInput: true, structuredOutput: true, price: { input: 1, output: 4, cacheRead: null, cacheWrite: null, source: "alpha" } }),
  ]],
]);
const tiers: TierState = { ...emptyTiers,
  tiers: [
    { ...emptyTiers.tiers[0], targets: [{ providerKey: "Zeta", modelId: "Z-LARGE", reasoning: ["High"] }] }, emptyTiers.tiers[1],
    { ...emptyTiers.tiers[2], targets: [{ providerKey: "zeta", modelId: "z-small", reasoning: [] }, { providerKey: "gone", modelId: "a-open", reasoning: [] }] },
    { tier: "review", builtIn: false, label: "Review", description: null, targets: [{ providerKey: "alpha", modelId: "a-mini", reasoning: [] }], choice: null },
  ],
  adaptive: { level: "medium", levels: [
    { level: "low", model: { providerKey: "zeta", modelId: "z-small", reasoning: [] }, critics: [], choice: null },
    { level: "max", model: { providerKey: "zeta", modelId: "z-large", reasoning: [] }, critics: [{ providerKey: "alpha", modelId: "a-mini", reasoning: [] }, { providerKey: "zeta", modelId: "z-large", reasoning: [] }], choice: null },
  ] } };
const rows = modelRows(providers, models, tiers);
const ids = (list: readonly { model: ModelCatalogModel }[]) => list.map(row => row.model.id);

test("the rows are the models of every provider, in the order of the providers and the order each reports", () => {
  assert.deepEqual(ids(rows), ["z-large", "z-small", "z-old", "a-open", "a-mini"]);
  assert.equal(new Set(rows.map(row => row.key)).size, 5);
  // Two providers that list the same id have a row each.
  const twice = modelRows(providers, new Map([["zeta", [model("same")]], ["alpha", [model("same")]]]), null);
  assert.notEqual(twice[0].key, twice[1].key);
  assert.deepEqual(modelRows(providers, new Map(), tiers), []);
});

test("a model says the tiers and the levels of Adaptive that use it, whatever the case of its names", () => {
  assert.deepEqual(modelUses(tiers, "zeta", "z-large"), [{ kind: "tier", tier: "complex", label: null }, { kind: "adaptive", level: "max", critic: false }, { kind: "adaptive", level: "max", critic: true }]);
  assert.deepEqual(modelUses(tiers, "zeta", "z-small"), [{ kind: "tier", tier: "quick", label: null }, { kind: "adaptive", level: "low", critic: false }]);
  assert.deepEqual(modelUses(tiers, "alpha", "a-mini"), [{ kind: "tier", tier: "review", label: "Review" }, { kind: "adaptive", level: "max", critic: true }], "a tier of the user's own after those of CodeAlta");
  assert.deepEqual(modelUses(tiers, "alpha", "a-open"), [], "the same id of another provider is another model");
  assert.deepEqual(modelUses(null, "zeta", "z-large"), []);
  assert.deepEqual(rows.map(row => row.uses.length), [3, 2, 0, 0, 2]);
});

test("the facets count the models of each value, and offer only what the catalog knows", () => {
  const counts = modelFacetCounts(rows);
  assert.deepEqual([...counts.provider], [["zeta", 3], ["alpha", 2]]);
  assert.deepEqual(Object.fromEntries(counts.capability), { reasoning: 2, tools: 4, image: 2, structured: 2 });
  assert.deepEqual(Object.fromEntries(counts.status), { current: 4, deprecated: 1 });
  assert.deepEqual(Object.fromEntries(counts.used), { tiers: 3, adaptive: 3 });
  assert.deepEqual(Object.fromEntries(counts.property), { price: 3, openWeights: 1 });
  // Without a deprecated model the status would not narrow the list; without tiers, prices or open weights there is nothing to choose.
  const plain = modelFacetCounts(modelRows(providers, new Map([["zeta", [model("one")]]]), null));
  assert.deepEqual([plain.status.size, plain.used.size, plain.property.size, plain.capability.size], [0, 0, 0, 0]);
  // A value chosen before that the list no longer has filters nothing.
  assert.deepEqual(offeredFacetValues({ provider: ["gone", "alpha"], status: ["deprecated"], used: ["tiers"], other: ["x"] }, plain), {});
  assert.deepEqual(offeredFacetValues({ provider: ["gone", "alpha"], status: ["deprecated"] }, counts), { provider: ["alpha"], status: ["deprecated"] });
});

test("the filters combine with each other and with the text", () => {
  assert.deepEqual(ids(filterModels(rows, {}, "")), ids(rows));
  // Several providers add up.
  assert.deepEqual(ids(filterModels(rows, { provider: ["alpha"] }, "")), ["a-open", "a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { provider: ["alpha", "zeta"] }, "")), ids(rows));
  // A model has every capability and every property chosen.
  assert.deepEqual(ids(filterModels(rows, { capability: ["tools"] }, "")), ["z-large", "z-small", "a-open", "a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { capability: ["tools", "reasoning", "image"] }, "")), ["z-large", "a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { capability: ["structured"], property: ["price"] }, "")), ["a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { property: ["price", "openWeights"] }, "")), []);
  assert.deepEqual(ids(filterModels(rows, { property: ["openWeights"] }, "")), ["a-open"]);
  // Deprecated models are shown alone, or hidden.
  assert.deepEqual(ids(filterModels(rows, { status: ["deprecated"] }, "")), ["z-old"]);
  assert.deepEqual(ids(filterModels(rows, { status: ["current"] }, "")), ["z-large", "z-small", "a-open", "a-mini"]);
  // Used in a tier, in a level of Adaptive, or in either.
  assert.deepEqual(ids(filterModels(rows, { used: ["tiers"] }, "")), ["z-large", "z-small", "a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { used: ["adaptive"] }, "")), ["z-large", "z-small", "a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { used: ["tiers", "adaptive"], provider: ["alpha"] }, "")), ["a-mini"]);
  // The text is every word, in the provider, the name, the id or the description.
  assert.deepEqual(ids(filterModels(rows, {}, "ZETA small")), ["z-small"]);
  assert.deepEqual(ids(filterModels(rows, {}, "inexpensive")), ["z-small"]);
  assert.deepEqual(ids(filterModels(rows, { capability: ["reasoning"] }, "alpha")), ["a-mini"]);
  assert.deepEqual(ids(filterModels(rows, { provider: ["alpha"] }, "large")), []);
});

test("the list sorts by a column both ways, and groups keep the models of a provider together", () => {
  assert.deepEqual(ids(orderModels(rows, null, false)), ids(rows));
  assert.deepEqual(ids(orderModels(rows, { column: "model", direction: "asc" }, false)), ["z-large", "a-mini", "z-old", "a-open", "z-small"]);
  assert.deepEqual(ids(orderModels(rows, { column: "provider", direction: "asc" }, false)), ["a-open", "a-mini", "z-large", "z-small", "z-old"]);
  // A model without the value comes last both ways.
  assert.deepEqual(ids(orderModels(rows, { column: "context", direction: "asc" }, false)), ["z-old", "z-small", "a-open", "z-large", "a-mini"]);
  assert.deepEqual(ids(orderModels(rows, { column: "context", direction: "desc" }, false)), ["z-large", "a-open", "z-small", "z-old", "a-mini"]);
  assert.deepEqual(ids(orderModels(rows, { column: "outputPrice", direction: "desc" }, false)), ["z-large", "a-mini", "z-small", "z-old", "a-open"]);
  assert.deepEqual(ids(orderModels(rows, { column: "inputPrice", direction: "asc" }, false)), ["z-small", "a-mini", "z-large", "z-old", "a-open"]);
  assert.deepEqual(ids(orderModels(rows, { column: "release", direction: "desc" }, false)).slice(0, 2), ["z-small", "z-large"]);
  // Grouped: the providers stay in their order, and the sort orders the models of each.
  assert.deepEqual(ids(orderModels(rows, null, true)), ids(rows));
  assert.deepEqual(ids(orderModels(rows, { column: "context", direction: "asc" }, true)), ["z-old", "z-small", "z-large", "a-open", "a-mini"]);
  assert.deepEqual(ids(orderModels(rows, { column: "model", direction: "desc" }, true)), ["z-small", "z-old", "z-large", "a-open", "a-mini"]);
  // A column that is not of the list sorts nothing.
  assert.deepEqual(ids(orderModels(rows, { column: "nothing", direction: "desc" }, false)), ids(rows));
});

test("a header sorts ascending, then descending, then gives the order of the providers back", () => {
  assert.deepEqual(nextModelSort(null, "context"), { column: "context", direction: "asc" });
  assert.deepEqual(nextModelSort({ column: "context", direction: "asc" }, "context"), { column: "context", direction: "desc" });
  assert.equal(nextModelSort({ column: "context", direction: "desc" }, "context"), null);
  assert.deepEqual(nextModelSort({ column: "context", direction: "desc" }, "model"), { column: "model", direction: "asc" });
});

test("the list remembers its filters, sort, grouping and columns, and reads only what is its own", () => {
  let stored: string | null = null;
  const preferences: ModelListPreferences = { values: { provider: ["alpha"], capability: ["tools", "image"] }, sort: { column: "outputPrice", direction: "desc" }, grouped: false, columns: ["id", "release", "knowledge"] };
  assert.equal(persistModelListPreferences(value => { stored = value; }, preferences), true);
  assert.deepEqual(restoreModelListPreferences(() => stored), preferences);
  assert.equal(restoreModelListPreferences(() => null), defaultModelListPreferences);
  assert.equal(restoreModelListPreferences(() => "{"), defaultModelListPreferences);
  assert.equal(restoreModelListPreferences(() => "[]"), defaultModelListPreferences);
  assert.equal(restoreModelListPreferences(() => { throw new Error("no storage"); }), defaultModelListPreferences);
  assert.equal(persistModelListPreferences(() => { throw new Error("full"); }, preferences), false);
  assert.deepEqual(restoreModelListPreferences(() => JSON.stringify({ values: { provider: ["a", 3, "", "a"], nothing: ["x"], status: "deprecated" }, sort: { column: "nothing", direction: "asc" }, grouped: "yes", columns: ["knowledge", "nothing", "id"] })),
    { values: { provider: ["a"] }, sort: null, grouped: true, columns: ["id", "knowledge"] });
  assert.deepEqual(restoreModelListPreferences(() => JSON.stringify({ sort: { column: "context", direction: "sideways" } })), { values: {}, sort: null, grouped: true, columns: defaultModelColumns });
  assert.deepEqual(restoreModelListPreferences(() => JSON.stringify({ columns: [] })).columns, [], "no optional column is a choice too");
});

test("a change made in a window keeps what another window stored meanwhile", () => {
  const mine: ModelListPreferences = { values: { provider: ["alpha"] }, sort: null, grouped: true, columns: ["id", "context"] };
  // The other window hid a column and sorted; this one, which still shows what it read at first, turns the grouping off.
  const theirs: ModelListPreferences = { values: { provider: ["alpha"] }, sort: { column: "context", direction: "desc" }, grouped: true, columns: ["id"] };
  let stored: string | null = null;
  persistModelListPreferences(value => { stored = value; }, theirs);
  const ungroup = (value: ModelListPreferences) => ({ ...value, grouped: false });
  assert.deepEqual(changedModelListPreferences(mine, () => stored, ungroup), { ...theirs, grouped: false });
  // With nothing stored, or a storage that cannot be read, the window keeps its own.
  assert.deepEqual(changedModelListPreferences(mine, () => null, ungroup), { ...mine, grouped: false });
  assert.deepEqual(changedModelListPreferences(mine, () => { throw new Error("no storage"); }, ungroup), { ...mine, grouped: false });

  // Down to one filter: this window, which shows the provider it chose, chooses a capability; the status the other
  // window chose meanwhile is kept, and so is a provider this window does not list any more.
  const shown = { provider: ["alpha"] };
  assert.deepEqual(changedFacetValues({ provider: ["alpha", "gone"], status: ["current"] }, shown, { provider: ["alpha"], capability: ["tools"] }),
    { provider: ["alpha", "gone"], capability: ["tools"], status: ["current"] });
  // A filter this window changes takes its values, emptied too; Clear empties the filters it shows.
  assert.deepEqual(changedFacetValues({ provider: ["alpha", "zeta"], status: ["current"] }, shown, { provider: ["zeta"] }), { provider: ["zeta"], status: ["current"] });
  assert.deepEqual(changedFacetValues({ provider: ["alpha"], status: ["current"] }, shown, {}), { status: ["current"] });
  assert.deepEqual(changedFacetValues({}, {}, {}), {});
  // Down to one column: the other window hid the id, this one shows the release date.
  assert.deepEqual(changedModelColumns(["context", "output"], "release", true), ["context", "output", "release"]);
  assert.deepEqual(changedModelColumns(["context", "output", "release"], "output", false), ["context", "release"]);
  assert.deepEqual(changedModelColumns(["context"], "context", true), ["context"]);
});
