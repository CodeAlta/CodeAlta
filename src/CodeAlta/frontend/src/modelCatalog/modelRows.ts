// The list of the models of every provider on Settings > Models: its rows, the facets that filter them with the text of
// its search, its sort and its groups, its columns, and what it remembers between starts.
import { useSyncExternalStore } from "react";
import type { ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import { facetCounts, sortRows, type Facet, type FacetValues, type SortValue, type TableSort } from "../fleet/console/tableRows";
import type { AdaptiveLevelName, TierName, TierState, TierTarget } from "../modelTiers";

/** Where the settings use a model: a tier, or a level of Adaptive, for its turns or as a critic. */
export type ModelUse = Readonly<{ kind: "tier"; tier: TierName; label: string | null } | { kind: "adaptive"; level: AdaptiveLevelName; critic: boolean }>;

/** A row of the list: a model of a provider, and where the settings use it. */
export type ModelRow = Readonly<{ key: string; provider: ModelCatalogProvider; model: ModelCatalogModel; uses: readonly ModelUse[] }>;

const same = (left: string, right: string) => left.toLowerCase() === right.toLowerCase();

/** The key of the row of a model: a provider may list the id another provider lists too. */
export const modelRowKey = (providerId: string, modelId: string) => `${providerId}\n${modelId}`;

/** Where the global tiers and Adaptive use a model, the tiers first, then the levels from the cheapest. */
export function modelUses(tiers: TierState | null, providerId: string, modelId: string): ModelUse[] {
  if (!tiers) return [];
  const is = (target: TierTarget) => same(target.providerKey, providerId) && same(target.modelId, modelId);
  const uses: ModelUse[] = [];
  for (const entry of tiers.tiers) if (entry.targets.some(is)) uses.push({ kind: "tier", tier: entry.tier, label: entry.label });
  for (const level of tiers.adaptive?.levels ?? []) {
    if (is(level.model)) uses.push({ kind: "adaptive", level: level.level, critic: false });
    if (level.critics.some(is)) uses.push({ kind: "adaptive", level: level.level, critic: true });
  }
  return uses;
}

/** Every model of every provider as rows: the providers in their order, the models of each in the order it reports them. */
export function modelRows(providers: readonly ModelCatalogProvider[], models: ReadonlyMap<string, readonly ModelCatalogModel[]>, tiers: TierState | null): ModelRow[] {
  return providers.flatMap(provider => (models.get(provider.id) ?? []).map(model =>
    ({ key: modelRowKey(provider.id, model.id), provider, model, uses: modelUses(tiers, provider.id, model.id) })));
}

/** The facets of the list, in the order of its filters. */
export const modelFacetIds = Object.freeze(["provider", "capability", "status", "used", "property"] as const);
export type ModelFacetId = typeof modelFacetIds[number];

/** What a model can do, as its provider or models.dev says it. */
export const modelCapabilities = Object.freeze(["reasoning", "tools", "image", "structured"] as const);
export type ModelCapability = typeof modelCapabilities[number];

const capable: Readonly<Record<ModelCapability, (model: ModelCatalogModel) => boolean>> = Object.freeze({
  reasoning: model => model.reasoning === true, tools: model => model.tools === true,
  image: model => model.imageInput === true, structured: model => model.structuredOutput === true,
});

/** Whether the catalog knows what the tokens of a model cost. */
export const hasKnownPrice = (model: ModelCatalogModel) => model.price?.input != null || model.price?.output != null;

const facets: Readonly<Record<ModelFacetId, Facet<ModelRow>>> = Object.freeze({
  provider: { id: "provider", values: row => [row.provider.id] },
  capability: { id: "capability", values: row => modelCapabilities.filter(capability => capable[capability](row.model)) },
  status: { id: "status", values: row => [row.model.deprecated ? "deprecated" : "current"] },
  used: { id: "used", values: row => [...new Set(row.uses.map(use => use.kind === "tier" ? "tiers" : "adaptive"))] },
  property: { id: "property", values: row => [...(hasKnownPrice(row.model) ? ["price"] : []), ...(row.model.openWeights === true ? ["openWeights"] : [])] },
});

// A model is kept when it has every capability and every property chosen; for the other facets, one of the values chosen.
const narrowing: ReadonlySet<ModelFacetId> = new Set(["capability", "property"]);

/**
 * How many models have each value of each facet, in the order the values first come. A facet that would not narrow the
 * list has no value: the status when no model is deprecated.
 */
export function modelFacetCounts(rows: readonly ModelRow[]): Readonly<Record<ModelFacetId, ReadonlyMap<string, number>>> {
  const counts = Object.fromEntries(modelFacetIds.map(id => [id, facetCounts(rows, facets[id])])) as Record<ModelFacetId, ReadonlyMap<string, number>>;
  if (!counts.status.has("deprecated")) counts.status = new Map();
  return counts;
}

/** The values chosen that the list still offers: a provider that is gone, or a status no model has, filters nothing. */
export function offeredFacetValues(values: FacetValues, counts: Readonly<Record<ModelFacetId, ReadonlyMap<string, number>>>): FacetValues {
  return Object.fromEntries(modelFacetIds.map(id => [id, (values[id] ?? []).filter(value => counts[id].has(value))]).filter(([, chosen]) => chosen.length > 0));
}

/** What a model says of itself to the search: its provider, its name, its id and its description. */
export const modelSearchText = (row: ModelRow) => `${row.provider.id} ${row.provider.name} ${row.model.id} ${row.model.name} ${row.model.description ?? ""}`;

/** The models that match the filters and the text: every facet that has values, and every word of the text. */
export function filterModels(rows: readonly ModelRow[], values: FacetValues, query: string): ModelRow[] {
  const words = query.trim().toLocaleLowerCase().split(/\s+/u).filter(Boolean);
  const active = modelFacetIds.filter(id => (values[id]?.length ?? 0) > 0);
  return rows.filter(row => {
    for (const id of active) {
      const has = facets[id].values(row), chosen = values[id]!;
      if (narrowing.has(id) ? !chosen.every(value => has.includes(value)) : !chosen.some(value => has.includes(value))) return false;
    }
    if (words.length === 0) return true;
    const said = modelSearchText(row).toLocaleLowerCase();
    return words.every(word => said.includes(word));
  });
}

/** The columns a person shows or hides, in their order; the model is always shown, and its provider while the list is flat. */
export const optionalModelColumns = Object.freeze(["id", "context", "input", "output", "inputPrice", "outputPrice", "reasoning", "tools", "image", "structured",
  "effort", "release", "knowledge", "weights", "used"] as const);
export type OptionalModelColumn = typeof optionalModelColumns[number];
/** The columns shown until a person chooses others. */
export const defaultModelColumns: readonly OptionalModelColumn[] = Object.freeze(["id", "context", "output", "inputPrice", "outputPrice", "reasoning", "tools", "image"]);

const flag = (value: boolean | null | undefined): SortValue => value == null ? null : value ? 1 : 0;
const sortValues: Readonly<Record<string, (row: ModelRow) => SortValue>> = Object.freeze({
  model: row => row.model.name, provider: row => row.provider.name, id: row => row.model.id,
  context: row => row.model.contextTokens, input: row => row.model.inputTokens, output: row => row.model.outputTokens,
  inputPrice: row => row.model.price?.input, outputPrice: row => row.model.price?.output,
  reasoning: row => flag(row.model.reasoning), tools: row => flag(row.model.tools), image: row => flag(row.model.imageInput), structured: row => flag(row.model.structuredOutput),
  effort: row => row.model.defaultEffort, release: row => row.model.releaseDate, knowledge: row => row.model.knowledge,
  weights: row => flag(row.model.openWeights), used: row => row.uses.length || null,
});

/** What a column sorts by; null for a column that is not one of the list. */
export const modelSortValue = (column: string): ((row: ModelRow) => SortValue) | null => Object.hasOwn(sortValues, column) ? sortValues[column] : null;

/** The sort after the header of a column is clicked: ascending, then descending, then the order of the providers again. */
export function nextModelSort(current: TableSort | null, column: string): TableSort | null {
  if (current?.column !== column) return { column, direction: "asc" };
  return current.direction === "asc" ? { column, direction: "desc" } : null;
}

/**
 * The rows in the order shown: sorted by a column, or as the providers report them without one. Grouped, the models of
 * a provider stay together, the providers in the order they are given, and the sort orders the models of each.
 */
export function orderModels(rows: readonly ModelRow[], sort: TableSort | null, grouped: boolean, locale?: string): ModelRow[] {
  const sorted = sortRows(rows, sort ? modelSortValue(sort.column) : null, sort?.direction ?? "asc", locale);
  if (!grouped) return sorted;
  const order = new Map<string, number>();
  for (const row of rows) if (!order.has(row.provider.id)) order.set(row.provider.id, order.size);
  return sorted.map((row, index) => ({ row, index })).sort((left, right) => order.get(left.row.provider.id)! - order.get(right.row.provider.id)! || left.index - right.index)
    .map(entry => entry.row);
}

/** What the list remembers between starts: its filters, its sort, whether it groups by provider, and its columns. */
export type ModelListPreferences = Readonly<{ values: FacetValues; sort: TableSort | null; grouped: boolean; columns: readonly OptionalModelColumn[] }>;

export const modelListKey = "codealta.desktop.modelList.v1";
export const defaultModelListPreferences: ModelListPreferences = Object.freeze({ values: Object.freeze({}), sort: null, grouped: true, columns: defaultModelColumns });
// Most values kept in a facet, and the longest value kept.
const mostValues = 64;
const longestValue = 256;

/** The stored preferences, or the defaults when nothing is stored or it cannot be read; what is not of the list is left out. */
export function restoreModelListPreferences(read: () => string | null): ModelListPreferences {
  try {
    const raw = read();
    if (raw === null) return defaultModelListPreferences;
    const stored = JSON.parse(raw) as Record<string, unknown> | null;
    if (!stored || typeof stored !== "object" || Array.isArray(stored)) return defaultModelListPreferences;
    const kept = stored.values && typeof stored.values === "object" ? stored.values as Record<string, unknown> : {};
    const values: Record<string, string[]> = {};
    for (const id of modelFacetIds) {
      const chosen = Array.isArray(kept[id]) ? [...new Set(kept[id].filter((value): value is string => typeof value === "string" && !!value && value.length <= longestValue))].slice(0, mostValues) : [];
      if (chosen.length > 0) values[id] = chosen;
    }
    const by = stored.sort as Partial<TableSort> | null | undefined;
    const sort = by && typeof by.column === "string" && modelSortValue(by.column) && (by.direction === "asc" || by.direction === "desc") ? { column: by.column, direction: by.direction } : null;
    const columns = Array.isArray(stored.columns) ? optionalModelColumns.filter(column => (stored.columns as unknown[]).includes(column)) : defaultModelColumns;
    return { values, sort, grouped: typeof stored.grouped === "boolean" ? stored.grouped : defaultModelListPreferences.grouped, columns };
  } catch { return defaultModelListPreferences; }
}

/**
 * The preferences after a change made in a window: the change is made over what is stored, so that what another window
 * changed meanwhile is kept, down to one filter or one column (`changedFacetValues`, `changedModelColumns`); over what
 * this window has when nothing is stored or the storage cannot be read.
 */
export function changedModelListPreferences(current: ModelListPreferences, read: () => string | null, change: (stored: ModelListPreferences) => ModelListPreferences): ModelListPreferences {
  let stored: string | null = null;
  try { stored = read(); } catch { /* Without storage, the window keeps its own preferences. */ }
  return change(stored === null ? current : restoreModelListPreferences(() => stored));
}

/**
 * The filters after a window that showed `shown` changed them to `next`: the facets it changed take their new values,
 * the others keep what is stored, which another window may have chosen.
 */
export function changedFacetValues(stored: FacetValues, shown: FacetValues, next: FacetValues): FacetValues {
  const same = (left: readonly string[] = [], right: readonly string[] = []) => left.length === right.length && left.every(value => right.includes(value));
  return Object.fromEntries(modelFacetIds.map(id => [id, same(shown[id], next[id]) ? stored[id] ?? [] : next[id] ?? []] as const).filter(([, chosen]) => chosen.length > 0));
}

/** The columns after a window showed or hid one: the others keep what is stored. */
export function changedModelColumns(stored: readonly OptionalModelColumn[], column: OptionalModelColumn, shown: boolean): OptionalModelColumn[] {
  return optionalModelColumns.filter(other => other === column ? shown : stored.includes(other));
}

export function persistModelListPreferences(write: (value: string) => void, preferences: ModelListPreferences): boolean {
  try { write(JSON.stringify({ values: preferences.values, sort: preferences.sort, grouped: preferences.grouped, columns: preferences.columns })); return true; }
  catch { return false; }
}

const modelListListeners = new Set<() => void>();
let cachedModelListRaw: string | null | undefined;
let cachedModelListValue: ModelListPreferences = defaultModelListPreferences;

function readModelListSnapshot(): ModelListPreferences {
  let raw: string | null = null;
  try { raw = typeof localStorage === "undefined" ? null : localStorage.getItem(modelListKey); } catch { return cachedModelListValue; }
  if (raw !== cachedModelListRaw) {
    cachedModelListRaw = raw;
    cachedModelListValue = restoreModelListPreferences(() => raw);
  }
  return cachedModelListValue;
}

/** Updates and persists the model list preferences, merging against stored values and notifying subscribers. */
export function updateModelListPreferences(change: (current: ModelListPreferences) => ModelListPreferences): ModelListPreferences {
  const current = readModelListSnapshot();
  const next = changedModelListPreferences(current, () => typeof localStorage === "undefined" ? null : localStorage.getItem(modelListKey), change);
  cachedModelListValue = next;
  persistModelListPreferences(value => {
    if (typeof localStorage !== "undefined") {
      localStorage.setItem(modelListKey, value);
      cachedModelListRaw = value;
    }
  }, next);
  for (const listener of [...modelListListeners]) listener();
  return next;
}

/** Subscribes to model list preferences for this window. */
export function useModelListPreferences(): readonly [ModelListPreferences, typeof updateModelListPreferences] {
  const value = useSyncExternalStore(
    listener => { modelListListeners.add(listener); return () => { modelListListeners.delete(listener); }; },
    readModelListSnapshot,
    () => defaultModelListPreferences,
  );
  return [value, updateModelListPreferences] as const;
}
