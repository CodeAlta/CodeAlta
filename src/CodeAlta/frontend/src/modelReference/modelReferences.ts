import type { AgentPromptEntry, ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import { orderProviders, isFavoriteProvider, type ProviderListPreferences } from "../providerListOrder";
import { sectionModels } from "../modelOrder";

/** What the Ctrl+M picker inserts: a model of any provider (with optional reasoning effort) or an agent prompt. */
export type ModelReferenceKind = "model" | "agent";
export const modelReferenceKinds: readonly ModelReferenceKind[] = Object.freeze(["model", "agent"]);
export const defaultModelReferenceKinds: ReadonlySet<ModelReferenceKind> = new Set<ModelReferenceKind>(modelReferenceKinds);

/** A recently inserted reference remembered in local storage. */
export type RecentModelReference =
  | Readonly<{ kind: "model"; ref: string; provider: string; model: string; effort: string | null; at: number }>
  | Readonly<{ kind: "agent"; ref: string; id: string; at: number }>;

/** The parsed search query: optional `provider:` scope, optional `@effort` prefix, and free search words. */
export type ParsedReferenceQuery = Readonly<{
  providerFilter: string | null;
  effortPrefix: string | null;
  words: readonly string[];
}>;

/** A selectable row of the picker. */
export type ModelReferenceRow =
  | Readonly<{
    kind: "model";
    /** Stable key within the list; recent rows carry a `recent:` prefix so they never collide with catalog rows. */
    key: string;
    recent: boolean;
    provider: ModelCatalogProvider;
    favoriteProvider: boolean;
    model: ModelCatalogModel;
    /** Lowercase efforts supported by this model, deduplicated in catalog order. */
    efforts: readonly string[];
    /** Starting effort when this row is highlighted (from recent choice, provider default, high, model default, or first). */
    initialEffort: string | null;
    isDefaultModel: boolean;
    /** Optional match score when searching (lower is better). */
    score: number;
  }>
  | Readonly<{
    kind: "agent";
    key: string;
    recent: boolean;
    prompt: AgentPromptEntry;
    score: number;
  }>;

/** A visual group in the picker list: Recent, a provider's models (or status note), or Agent prompts. */
export type ModelReferenceSection =
  | Readonly<{ kind: "recent"; key: "recent"; rows: readonly ModelReferenceRow[] }>
  | Readonly<{ kind: "provider"; key: string; provider: ModelCatalogProvider; favorite: boolean; problem: string | null; rows: readonly ModelReferenceRow[] }>
  | Readonly<{ kind: "agents"; key: "agents"; rows: readonly ModelReferenceRow[] }>;

/** Maximum length of a prompt draft (matching MarkdownPromptEditor). */
const maximumPromptLength = 32768;

/** Normalizes a reasoning effort to the lowercase spelling used in `provider:model@effort`. */
export function normalizeEffort(effort: string | null | undefined): string | null {
  const value = effort?.trim().toLowerCase() ?? "";
  return value.length > 0 ? value : null;
}

/** Deduplicated lowercase list of efforts a model supports, preserving provider order. */
export function modelEfforts(model: Pick<ModelCatalogModel, "efforts">): readonly string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const raw of model.efforts ?? []) {
    const normalized = normalizeEffort(raw);
    if (normalized && !seen.has(normalized)) {
      seen.add(normalized);
      result.push(normalized);
    }
  }
  return result;
}

/**
 * Whether a model id contains `@` (e.g. Vertex-style `model@001`): backend `ModelTierTarget.TryParse` splits on the
 * last `@`, so omitting the effort on such a model would misparse its id when efforts exist.
 */
export const modelIdContainsAt = (modelId: string): boolean => modelId.includes("@");

/**
 * Starting reasoning effort for a model, in precedence order:
 * 1. `preferred` — the user's remembered/recent choice for this `(provider, model)` when still offered
 *    (explicit `null` keeps "no effort" when the user last inserted the model without `@effort`).
 * 2. `providerDefaultEffort` — the provider's explicitly configured default reasoning effort when offered.
 * 3. `"high"` when offered by the model.
 * 4. `model.defaultEffort` when offered by the model.
 * 5. First non-`"persistent"` offered effort, else the first offered effort, or `null` when the model lists none.
 */
export function startingEffort(
  model: Pick<ModelCatalogModel, "efforts" | "defaultEffort">,
  preferred?: string | null,
  providerDefaultEffort?: string | null,
): string | null {
  const efforts = modelEfforts(model);
  if (efforts.length === 0) return null;
  if (preferred === null) return null;
  const wanted = normalizeEffort(preferred);
  if (wanted && efforts.includes(wanted)) return wanted;
  const configured = normalizeEffort(providerDefaultEffort);
  if (configured && efforts.includes(configured)) return configured;
  if (efforts.includes("high")) return "high";
  const fallback = normalizeEffort(model.defaultEffort);
  if (fallback && efforts.includes(fallback)) return fallback;
  return efforts.find(effort => effort !== "persistent") ?? efforts[0];
}

/**
 * Resolves a typed `@prefix` (e.g. `hi` -> `high`) against the model's supported efforts.
 * Returns `null` when nothing matches or the prefix is empty.
 */
export function matchEffortPrefix(efforts: readonly string[], prefix: string | null): string | null {
  const clean = normalizeEffort(prefix);
  if (!clean || efforts.length === 0) return null;
  const exact = efforts.find(value => value === clean);
  if (exact) return exact;
  return efforts.find(value => value.startsWith(clean)) ?? null;
}

/**
 * Cycles the selected reasoning effort for a model row (Tab / Shift+Tab).
 * Includes a `null` ("no effort") stop before the first effort unless `allowNone` is false (e.g. model id contains `@`).
 */
export function nextEffort(efforts: readonly string[], current: string | null, delta: 1 | -1, allowNone = true): string | null {
  if (efforts.length === 0) return null;
  const stops: readonly (string | null)[] = allowNone ? [null, ...efforts] : efforts;
  const normalized = normalizeEffort(current);
  const index = stops.indexOf(normalized);
  if (index < 0) return delta > 0 ? stops[0] : stops[stops.length - 1];
  return stops[(index + delta + stops.length) % stops.length];
}

/** Raw grammar token for a model reference: `provider:model@effort` or `provider:model`. */
export function modelReferenceToken(providerId: string, modelId: string, effort: string | null): string {
  const base = `${providerId.trim()}:${modelId.trim()}`;
  const cleanEffort = normalizeEffort(effort);
  return cleanEffort ? `${base}@${cleanEffort}` : base;
}

/** Raw grammar token for an agent prompt reference: `agent:<id>`. */
export function agentReferenceToken(promptId: string): string {
  return `agent:${promptId.trim()}`;
}

/** Inline-code Markdown text inserted into the prompt for a model reference. */
export function formatModelReference(providerId: string, modelId: string, effort: string | null): string {
  return `\`${modelReferenceToken(providerId, modelId, effort)}\``;
}

/** Inline-code Markdown text inserted into the prompt for an agent prompt reference. */
export function formatAgentReference(promptId: string): string {
  return `\`${agentReferenceToken(promptId)}\``;
}

/**
 * Parses the search box into optional `provider:` filter, `@effort` prefix, and free-text search words.
 * Examples:
 * - `opus` -> `{ providerFilter: null, effortPrefix: null, words: ["opus"] }`
 * - `codex: gpt @hi` -> `{ providerFilter: "codex", effortPrefix: "hi", words: ["gpt"] }`
 * - `claude:opus@high` -> `{ providerFilter: "claude", effortPrefix: "high", words: ["opus"] }`
 */
export function parseReferenceQuery(raw: string, matchesId: (word: string) => boolean = () => false): ParsedReferenceQuery {
  let providerFilter: string | null = null;
  let effortPrefix: string | null = null;
  const words: string[] = [];
  for (const part of raw.trim().split(/\s+/u).filter(Boolean)) {
    let token = part.toLowerCase();
    // A provider qualifier is only meaningful once. A model tag such as llama:8b is part of the id.
    const colon = token.indexOf(":");
    const suffix = token.lastIndexOf("@");
    if (!providerFilter && colon > 0 && /^[a-z0-9._-]+$/u.test(token.slice(0, colon)) &&
        !matchesId(token) && !(suffix > colon && matchesId(token.slice(0, suffix)))) {
      providerFilter = token.slice(0, colon);
      token = token.slice(colon + 1);
    }
    // A version such as model@001 is searchable literally, including before a second @ for effort.
    const at = token.lastIndexOf("@");
    if (at === 0 || at > 0 && !matchesId(token)) {
      if (at < token.length - 1) effortPrefix = token.slice(at + 1);
      token = token.slice(0, at);
    }
    if (token) words.push(token);
  }
  return { providerFilter, effortPrefix, words };
}

/**
 * Inserts a formatted reference (e.g. `` `claude-code:opus@high` `` or `` `agent:plan` ``) in place of `[start, end]`,
 * adding a leading space when preceded by word text and a trailing space when typing continues after it.
 */
export function insertModelReference(text: string, start: number, end: number, reference: string): { text: string; caret: number } | null {
  const clean = reference.trim();
  if (!clean || start < 0 || end < start || end > text.length) return null;
  const before = start > 0 && !/[\s\p{Ps}\p{Pi}"']/u.test(text[start - 1]) ? " " : "";
  const closed = text[end] !== undefined && /[.,;:!?"'。，、；：！？\p{Pe}\p{Pf}\r\n]/u.test(text[end]);
  const after = closed || (text[end] !== undefined && /\s/u.test(text[end])) ? "" : " ";
  const next = text.slice(0, start) + before + clean + after + text.slice(end);
  if (next.length > maximumPromptLength) return null;
  const caret = start + before.length + clean.length + (closed ? 0 : 1);
  return { text: next, caret };
}

/** Toggles a kind in the filter set; with `alone`, shows that kind by itself (or restores both if already alone). */
export function toggledModelKinds(current: ReadonlySet<ModelReferenceKind>, kind: ModelReferenceKind, alone: boolean): ReadonlySet<ModelReferenceKind> {
  if (alone) return current.size === 1 && current.has(kind) ? new Set(modelReferenceKinds) : new Set([kind]);
  const next = new Set(current);
  if (next.has(kind)) {
    if (next.size > 1) next.delete(kind);
  } else {
    next.add(kind);
  }
  return next;
}

/** Cycles the active kind filter on Ctrl+M inside the dialog: All -> Models -> Agent prompts -> All. */
export function cycledModelKinds(current: ReadonlySet<ModelReferenceKind>): ReadonlySet<ModelReferenceKind> {
  if (current.has("model") && current.has("agent")) return new Set(["model"]);
  if (current.has("model")) return new Set(["agent"]);
  return new Set(modelReferenceKinds);
}

/** Scores a single word against a field: exact (0) < prefix (1000) < word start (2000+) < substring (3000+); null if no match. */
function fieldScore(text: string, word: string): number | null {
  const value = text.toLowerCase();
  if (!value) return null;
  if (value === word) return 0;
  if (value.startsWith(word)) return 1000;
  const index = value.indexOf(word);
  if (index < 0) return null;
  return /[\s_.:/-]/u.test(value[index - 1]) ? 2000 + index : 3000 + index;
}

/** Matches all words across prioritized fields; returns combined score (lower is better) or null if any word misses. */
function matchFields(fields: readonly (readonly [string, number])[], words: readonly string[]): number | null {
  if (words.length === 0) return 0;
  let total = 0;
  for (const word of words) {
    let best: number | null = null;
    for (const [text, bias] of fields) {
      const score = fieldScore(text, word);
      if (score !== null && (best === null || score + bias < best)) best = score + bias;
    }
    if (best === null) return null;
    total += best;
  }
  return total;
}

function providerMatchesFilter(provider: ModelCatalogProvider, filter: string): boolean {
  const id = provider.id.toLowerCase();
  const name = provider.name.toLowerCase();
  const type = provider.type.toLowerCase();
  return id === filter || id.startsWith(filter) || name.startsWith(filter) || id.includes(filter) || name.includes(filter) || type.includes(filter);
}

/** Filters agent prompts to concrete, non-shadowed agent prompts (excluding system templates and abstract base prompts). */
export function selectableAgentPrompts(prompts: readonly AgentPromptEntry[]): readonly AgentPromptEntry[] {
  return prompts.filter(entry => entry.kind === "Agent" && !entry.shadowed && !entry.isAbstract);
}

export type BuildModelReferenceSectionsInput = Readonly<{
  providers: readonly ModelCatalogProvider[];
  models: ReadonlyMap<string, readonly ModelCatalogModel[]>;
  modelsOrder?: ReadonlyMap<string, string | null>;
  problems: ReadonlyMap<string, string>;
  prompts: readonly AgentPromptEntry[];
  recent: readonly RecentModelReference[];
  providerPreferences: ProviderListPreferences;
  kinds: ReadonlySet<ModelReferenceKind>;
  query: string;
  recentLimit?: number;
}>;

export type BuiltModelReferenceView = Readonly<{
  parsed: ParsedReferenceQuery;
  sections: readonly ModelReferenceSection[];
  rows: readonly ModelReferenceRow[];
  counts: Readonly<{ model: number; agent: number }>;
}>;

/**
 * Builds the sections and flat navigable row list for the Ctrl+M picker:
 * - When the search is empty: up to `recentLimit` (default 3) recent items first (pre-selected at index 0),
 *   then enabled providers ordered with favorites first (each showing its models, with deprecated last), then the providers
 *   that only have a status note, then selectable agent prompts.
 * - When searching: matching models (grouped by provider, ranked by match score, favorites first) and matching agent prompts;
 *   recent items are not duplicated above matching results so keyboard navigation stays compact.
 */
export function buildModelReferenceSections(input: BuildModelReferenceSectionsInput): BuiltModelReferenceView {
  const enabledProviders = input.providers.filter(provider => provider.enabled);
  const parsed = parseReferenceQuery(input.query, word =>
    enabledProviders.some(provider => input.models.get(provider.id)?.some(model => model.id.toLowerCase().includes(word))));
  const recentLimit = input.recentLimit ?? 3;
  const searching = parsed.words.length > 0 || parsed.providerFilter !== null || parsed.effortPrefix !== null;
  const orderedProviders = orderProviders(
    enabledProviders.map(provider => ({ key: provider.id, enabled: provider.enabled, provider })),
    input.providerPreferences,
  ).map(entry => entry.provider);

  const providersById = new Map<string, ModelCatalogProvider>();
  for (const provider of enabledProviders) providersById.set(provider.id.toLowerCase(), provider);

  const prompts = selectableAgentPrompts(input.prompts);
  const promptsById = new Map<string, AgentPromptEntry>();
  for (const prompt of prompts) promptsById.set(prompt.id.toLowerCase(), prompt);

  // Remember the newest still-valid choice, even when searching or beyond the visible Recent section.
  const recentEffortByModel = new Map<string, string | null>();
  const recentRows: ModelReferenceRow[] = [];
  for (const item of input.recent) {
    if (item.kind === "model") {
      if (!input.kinds.has("model")) continue;
      const provider = providersById.get(item.provider.toLowerCase());
      if (!provider) continue;
      const list = input.models.get(provider.id) ?? [];
      const id = item.model.toLowerCase();
      const model = list.find(candidate => candidate.id.toLowerCase() === id);
      if (!model) continue;
      const efforts = modelEfforts(model);
      const initialEffort = normalizeEffort(item.effort);
      if (initialEffort !== null ? !efforts.includes(initialEffort) : efforts.length && modelIdContainsAt(model.id)) continue;
      const key = `${provider.id}\n${model.id}`;
      if (!recentEffortByModel.has(key)) recentEffortByModel.set(key, initialEffort);
      if (searching || recentRows.length >= recentLimit) continue;
      recentRows.push({
        kind: "model",
        key: `recent:model:${key}\n${initialEffort ?? ""}`,
        recent: true,
        provider,
        favoriteProvider: isFavoriteProvider(input.providerPreferences, provider.id),
        model,
        efforts,
        initialEffort,
        isDefaultModel: !!provider.defaultModel && provider.defaultModel.toLowerCase() === model.id.toLowerCase(),
        score: 0,
      });
    } else {
      if (searching || recentRows.length >= recentLimit || !input.kinds.has("agent")) continue;
      const prompt = promptsById.get(item.id.toLowerCase());
      if (!prompt) continue;
      recentRows.push({
        kind: "agent",
        key: `recent:agent:${prompt.id}`,
        recent: true,
        prompt,
        score: 0,
      });
    }
  }

  // Match all models across enabled providers (for both display and kind counts).
  let totalMatchedModels = 0;
  const providerSections: ModelReferenceSection[] = [];
  const wantsAgentOnlyByFilter = parsed.providerFilter === "agent";
  const exactProvider = parsed.providerFilter && providersById.get(parsed.providerFilter);

  for (const provider of orderedProviders) {
    if (wantsAgentOnlyByFilter) break;
    if (parsed.providerFilter && (exactProvider ? provider !== exactProvider : !providerMatchesFilter(provider, parsed.providerFilter))) continue;
    const favorite = isFavoriteProvider(input.providerPreferences, provider.id);
    const problem = input.problems.get(provider.id) ?? null;
    const rawModels = input.models.get(provider.id) ?? [];
    const order = input.modelsOrder?.get(provider.id) ?? null;
    const sectioned = sectionModels(rawModels, order);
    const orderedModels = [...sectioned.frontier, ...sectioned.other];
    const matched: ModelReferenceRow[] = [];
    for (const model of orderedModels) {
      const efforts = modelEfforts(model);
      const effortOverride = parsed.effortPrefix ? matchEffortPrefix(efforts, parsed.effortPrefix) : null;
      if (parsed.effortPrefix && !effortOverride) continue;
      const score = matchFields([
        [model.name, 0],
        [model.id, 5],
        [provider.name, 15],
        [provider.id, 15],
        [model.description ?? "", 30],
      ], parsed.words);
      if (score === null) continue;
      const key = `${provider.id}\n${model.id}`;
      const initialEffort = effortOverride ?? startingEffort(model, recentEffortByModel.get(key), provider.defaultReasoningEffort);
      matched.push({
        kind: "model",
        key: `model:${key}`,
        recent: false,
        provider,
        favoriteProvider: favorite,
        model,
        efforts,
        initialEffort,
        isDefaultModel: !!provider.defaultModel && provider.defaultModel.toLowerCase() === model.id.toLowerCase(),
        score,
      });
    }
    // Deprecated models sink to the end of their provider group; when searching, rank by score first.
    matched.sort((left, right) => {
      if (left.kind !== "model" || right.kind !== "model") return 0;
      const leftDep = left.model.deprecated ? 1 : 0;
      const rightDep = right.model.deprecated ? 1 : 0;
      if (leftDep !== rightDep) return leftDep - rightDep;
      if (searching && left.score !== right.score) return left.score - right.score;
      return 0;
    });
    totalMatchedModels += matched.length;
    if (!input.kinds.has("model")) continue;
    // Show a provider header when it has matching models, or when not searching and it has a status problem.
    if (matched.length > 0 || (!searching && problem)) {
      providerSections.push({
        kind: "provider",
        key: `provider:${provider.id}`,
        provider,
        favorite,
        problem,
        rows: matched,
      });
    }
  }

  // Match agent prompts (hidden if a specific non-"agent" provider: filter or @effort filter is active).
  const matchedAgents: ModelReferenceRow[] = [];
  if ((!parsed.providerFilter || wantsAgentOnlyByFilter) && !parsed.effortPrefix) {
    for (const prompt of prompts) {
      const score = matchFields([
        [prompt.name || prompt.id, 0],
        [prompt.id, 5],
        [prompt.description ?? "", 20],
        [prompt.scope, 30],
      ], parsed.words);
      if (score === null) continue;
      matchedAgents.push({
        kind: "agent",
        key: `agent:${prompt.id}`,
        recent: false,
        prompt,
        score,
      });
    }
    if (searching) matchedAgents.sort((left, right) => left.score - right.score);
  }

  const sections: ModelReferenceSection[] = [];
  if (recentRows.length > 0) sections.push({ kind: "recent", key: "recent", rows: recentRows });
  // A provider whose models cannot be listed keeps its place in the order only among the others like it, after every
  // provider that has rows: the first rows of the list are the ones that can be inserted.
  sections.push(...providerSections.filter(section => section.rows.length > 0), ...providerSections.filter(section => section.rows.length === 0));
  if (input.kinds.has("agent") && matchedAgents.length > 0) {
    sections.push({ kind: "agents", key: "agents", rows: matchedAgents });
  }

  const rows = sections.flatMap(section => section.rows);
  return {
    parsed,
    sections,
    rows,
    counts: { model: totalMatchedModels, agent: matchedAgents.length },
  };
}
