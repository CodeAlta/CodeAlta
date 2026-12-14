import { useCallback, useEffect, useMemo, useState, useSyncExternalStore } from "react";
import { globalConfig, type GlobalConfigModelTiersResponse, type ModelFallbackSetting, type ModelTierChoiceItem, type ModelTierList } from "#neoastra";
import { keepIfSame } from "./keepIfSame";

// The tiers of models of the settings: complex, standard and quick, then the tiers of the user's own in their order, each
// an ordered list of targets (a model of a configured provider with its reasoning efforts in order). A session asks for a
// tier and runs on its first ready model; with the fallback on, it goes on with the next one when its provider fails.

/** The name of a tier: one of CodeAlta (complex, standard, quick) or one of the user's own. */
export type TierName = string;
export type BuiltInTierName = "complex" | "standard" | "quick";
export const builtInTierNames: readonly BuiltInTierName[] = Object.freeze(["complex", "standard", "quick"]);
const builtInTierLabels: Readonly<Record<BuiltInTierName, "Complex" | "Standard" | "Quick">> = Object.freeze({ complex: "Complex", standard: "Standard", quick: "Quick" });

/** The most tiers of the user's own, after those of CodeAlta. */
export const maximumCustomTiers = 8;
export const maximumTierNameLength = 32;
export const maximumTierLabelLength = 200;
export const maximumTierDescriptionLength = 200;
/** Names a tier of the user's own cannot take: they mean something else where a tier is asked. */
const reservedTierNames: readonly string[] = Object.freeze(["adaptive", "inherit"]);

/** Whether a tier is one of CodeAlta, which cannot be removed, renamed or moved. */
export const isBuiltInTier = (name: string | null | undefined): name is BuiltInTierName => builtInTierNames.some(builtIn => builtIn === name);

/** A target of a tier. Efforts are written as the host names them (Low, Medium, High, XHigh…). */
export type TierTarget = Readonly<{ providerKey: string; modelId: string; reasoning: readonly string[] }>;

/**
 * A tier as the settings hold it: its name, what the user calls it and when agents take it (for one of the user's own),
 * its models in order, and the model it gives now.
 */
export type TierEntry = Readonly<{ tier: TierName; builtIn: boolean; label: string | null; description: string | null; targets: readonly TierTarget[]; choice: ModelTierChoiceItem | null }>;

/** The tiers as the settings hold them, in order, with the model each gives now and the fallback. */
export type TierState = Readonly<{
  /** The tiers of CodeAlta first, always all three, then those of the user's own in their order. */
  tiers: readonly TierEntry[];
  fallback: ModelFallbackSetting;
  /** Where the tiers come from: the space's own, or the global ones. */
  source: "global" | "space";
  /** The space that sets Adaptive, independently of the tiers; null for global settings. */
  adaptiveSpaceId: string | null;
  /** How CodeAlta runs the turns of a session on Adaptive: its levels; null while it is not set up. */
  adaptive: AdaptiveChoice | null;
  /** Whether a session can be put on Adaptive: it is set up with a level. */
  adaptiveReady: boolean;
  /** The levels Adaptive proposes for the providers that are ready; null when it knows none of their models. */
  adaptiveProposal: readonly AdaptiveLevel[] | null;
  /**
   * What is wrong in the tiers the settings file writes, as the host says it; null when they read. The host then shows
   * them as none, and a save writes them again: what changes them says so first.
   */
  problem: string | null;
}>;

/** The levels of Adaptive, from the cheapest. */
export type AdaptiveLevelName = "low" | "medium" | "high" | "max";
export const adaptiveLevelNames: readonly AdaptiveLevelName[] = Object.freeze(["low", "medium", "high", "max"]);
export const adaptiveLevelLabels: Readonly<Record<AdaptiveLevelName, "Low" | "Medium" | "High" | "Max">> = Object.freeze({ low: "Low", medium: "Medium", high: "High", max: "Max" });

/**
 * A level of Adaptive: the model of its turns and the critics that review its changes of code (none for a recheck), with
 * the names of its model while its provider is ready.
 */
export type AdaptiveLevel = Readonly<{ level: AdaptiveLevelName; model: TierTarget; critics: readonly TierTarget[]; choice: ModelTierChoiceItem | null;
  /** The names of the critics as their providers give them; absent for a level the window changed. */
  criticNames?: readonly string[] }>;

/** Adaptive, as Settings > Models sets it up: the level a session takes when none is chosen, and the levels that are set. */
export type AdaptiveChoice = Readonly<{ level: AdaptiveLevelName; levels: readonly AdaptiveLevel[] }>;

/** The most critics of a level. */
export const maximumAdaptiveCritics = 3;

/** The name the composer and the model list give the choice of Adaptive, beside the tiers. */
export const adaptiveTier = "adaptive";

export const maximumTierTargets = 16;
/** How many times in a row a session resumes by itself after a limit, unless the settings say otherwise; and the most they accept. */
export const defaultMaxResumes = 5;
export const maximumMaxResumes = 50;

/** A number of resumes in a row the host accepts: a whole number from 1 to 50, the default for anything else. */
export function readMaxResumes(value: unknown): number {
  return typeof value === "number" && Number.isInteger(value) && value >= 1 && value <= maximumMaxResumes ? value : defaultMaxResumes;
}
const maximumEfforts = 8;
const text = (value: unknown, limit = 256): value is string => typeof value === "string" && value.trim().length > 0 && value.length <= limit;
const builtInEntry = (tier: BuiltInTierName): TierEntry => Object.freeze({ tier, builtIn: true, label: null, description: null, targets: Object.freeze([]), choice: null });

export const emptyTiers: TierState = Object.freeze({
  tiers: Object.freeze(builtInTierNames.map(builtInEntry)),
  fallback: Object.freeze({ enabled: false, onQuota: true, onUnavailable: true, resume: false, maxResumes: defaultMaxResumes }),
  source: "global",
  adaptiveSpaceId: null,
  adaptive: null,
  adaptiveReady: false,
  adaptiveProposal: null,
  problem: null,
});

/** Whether the user set no tier: the composer then offers none and new sessions keep the default provider. */
export const noTiers = (state: TierState | null | undefined) => !state || state.tiers.every(entry => entry.targets.length === 0);

/** The tier of a name in the tiers; undefined for a tier they do not have. */
export const tierOf = (state: TierState | null | undefined, name: string | null | undefined): TierEntry | undefined =>
  name ? state?.tiers.find(entry => entry.tier === name) : undefined;

/** The model a tier gives now; null for a tier that gives none or that the tiers do not have. */
export const tierChoice = (state: TierState | null | undefined, name: string | null | undefined): ModelTierChoiceItem | null => tierOf(state, name)?.choice ?? null;

/** The name a tier is shown with: the translated one of a tier of CodeAlta, else what the user calls it, else its name. */
export function tierLabel(entry: Readonly<{ tier: string; label?: string | null }>, t: (key: "Complex" | "Standard" | "Quick") => string): string {
  return isBuiltInTier(entry.tier) ? t(builtInTierLabels[entry.tier]) : entry.label?.trim() || entry.tier;
}

/** Whether a name is written as a tier is: starts with a lower case letter or digit, then letters, digits and hyphens, 1 to 32 characters. */
export const tierNameWritten = (name: string) => name.length > 0 && name.length <= maximumTierNameLength && /^[a-z0-9][a-z0-9-]*$/.test(name);

/** What is wrong with the name of a new tier of the user's own; null for a name it can take. */
export function tierNameProblem(state: TierState, name: string): "written" | "builtIn" | "reserved" | "taken" | null {
  if (!tierNameWritten(name)) return "written";
  if (isBuiltInTier(name)) return "builtIn";
  if (reservedTierNames.includes(name)) return "reserved";
  return state.tiers.some(entry => entry.tier === name) ? "taken" : null;
}

/** Whether a description is one agents can read: on one line, 200 characters at most. */
export const tierDescriptionWritten = (description: string) => description.length <= maximumTierDescriptionLength && !/[\u0000-\u001f\u007f-\u009f\u2028\u2029]/.test(description);

// The label and the description as the settings keep them: trimmed, and null for none.
const metadata = (value: unknown, limit: number) => typeof value === "string" && value.trim() && value.length <= limit && tierDescriptionWritten(value) ? value.trim() : null;

/** The tiers a reply of the host gives; null for one that is not such a reading. A tier of CodeAlta the host did not list is empty. */
export function readTierState(reply: Pick<GlobalConfigModelTiersResponse, "tiers" | "fallback"> & Partial<Pick<GlobalConfigModelTiersResponse, "source" | "spaceId" | "adaptiveSource" | "adaptive" | "adaptiveReady" | "adaptiveProposal" | "status" | "message">> | null | undefined): TierState | null {
  if (!reply || !Array.isArray(reply.tiers) || !reply.fallback) return null;
  const builtIn = new Map<string, TierEntry>(), custom: TierEntry[] = [];
  for (const list of reply.tiers) {
    const tier = typeof list?.tier === "string" ? list.tier : "";
    if (!tierNameWritten(tier) || reservedTierNames.includes(tier) || !Array.isArray(list.targets)) return null;
    if (builtIn.has(tier) || custom.some(entry => entry.tier === tier)) return null;
    const targets: TierTarget[] = [];
    for (const target of list.targets.slice(0, maximumTierTargets)) {
      if (!text(target?.providerKey) || !text(target.modelId) || !Array.isArray(target.reasoning)) return null;
      targets.push({ providerKey: target.providerKey, modelId: target.modelId, reasoning: target.reasoning.filter((effort: unknown): effort is string => text(effort, 32)).slice(0, maximumEfforts) });
    }
    const choice = list.choice && text(list.choice.providerKey) && text(list.choice.modelId) ? list.choice : null;
    if (isBuiltInTier(tier)) builtIn.set(tier, { tier, builtIn: true, label: null, description: null, targets, choice });
    else if (custom.length < maximumCustomTiers) custom.push({ tier, builtIn: false, label: metadata(list.label, maximumTierLabelLength),
      description: metadata(list.description, maximumTierDescriptionLength), targets, choice });
  }
  const tiers = [...builtInTierNames.map(tier => builtIn.get(tier) ?? builtInEntry(tier)), ...custom];
  return { tiers, fallback: { enabled: reply.fallback.enabled === true, onQuota: reply.fallback.onQuota !== false, onUnavailable: reply.fallback.onUnavailable !== false,
    resume: reply.fallback.resume === true, maxResumes: readMaxResumes(reply.fallback.maxResumes) },
    source: reply.source === "space" ? "space" : "global",
    adaptiveSpaceId: reply.adaptiveSource === "space" ? reply.spaceId ?? null : null,
    ...readAdaptive(reply.adaptive, reply.adaptiveReady),
    adaptiveProposal: readLevels(reply.adaptiveProposal), problem: reply.status === "invalid" ? reply.message ?? "" : null };
}

const readLevelName = (value: unknown): AdaptiveLevelName | undefined => adaptiveLevelNames.find(name => name === value);

function readTarget(value: unknown): TierTarget | null {
  const target = value as Partial<Record<"providerKey" | "modelId" | "reasoning", unknown>> | null | undefined;
  if (!text(target?.providerKey) || !text(target?.modelId)) return null;
  const reasoning = Array.isArray(target.reasoning) ? target.reasoning.filter((effort: unknown): effort is string => text(effort, 32)).slice(0, 1) : [];
  return { providerKey: target.providerKey, modelId: target.modelId, reasoning };
}

// The levels a reply gives, from the cheapest; a level that is not one, or without a model, is left out.
function readLevels(value: unknown): readonly AdaptiveLevel[] | null {
  if (!Array.isArray(value)) return null;
  const levels: AdaptiveLevel[] = [];
  for (const item of value.slice(0, adaptiveLevelNames.length)) {
    const level = readLevelName(item?.level), model = readTarget(item?.model);
    if (!level || !model || levels.some(existing => existing.level === level)) continue;
    const critics = Array.isArray(item.critics) ? item.critics.map(readTarget).filter((critic: TierTarget | null): critic is TierTarget => !!critic).slice(0, maximumAdaptiveCritics) : [];
    const choice = item.choice && text(item.choice.providerKey) && text(item.choice.modelId) ? item.choice as ModelTierChoiceItem : null;
    const names = Array.isArray(item.criticNames) && item.criticNames.length === critics.length && item.criticNames.every((name: unknown) => text(name))
      ? item.criticNames as string[] : undefined;
    levels.push(names ? { level, model, critics, choice, criticNames: names } : { level, model, critics, choice });
  }
  return levels.sort((left, right) => adaptiveLevelNames.indexOf(left.level) - adaptiveLevelNames.indexOf(right.level));
}

// Adaptive as a reply gives it: ready only with a level.
function readAdaptive(value: unknown, ready: unknown): Pick<TierState, "adaptive" | "adaptiveReady"> {
  const read = value as Partial<Record<"level" | "levels", unknown>> | null | undefined;
  if (!read) return { adaptive: null, adaptiveReady: false };
  const levels = readLevels(read.levels) ?? [];
  return { adaptive: { level: readLevelName(read.level) ?? "medium", levels }, adaptiveReady: levels.length > 0 && ready === true };
}

/** The level a session runs on, as the host resolves it: the one asked when it is set, else the default, else the nearest one (the cheaper on a tie). */
export function adaptiveLevelOf(adaptive: AdaptiveChoice | null | undefined, asked?: string | null): AdaptiveLevel | null {
  if (!adaptive || adaptive.levels.length === 0) return null;
  const wanted = readLevelName(asked) ?? adaptive.level;
  const index = adaptiveLevelNames.indexOf(wanted);
  return adaptive.levels.find(level => level.level === wanted)
    ?? [...adaptive.levels].sort((left, right) => Math.abs(adaptiveLevelNames.indexOf(left.level) - index) - Math.abs(adaptiveLevelNames.indexOf(right.level) - index)
      || adaptiveLevelNames.indexOf(left.level) - adaptiveLevelNames.indexOf(right.level))[0];
}

/** The model a session on Adaptive starts its turns with at a level: the one of that level; null while it cannot be chosen. */
export function adaptiveChoice(state: TierState | null | undefined, level?: string | null): ModelTierChoiceItem | null {
  return state?.adaptive && state.adaptiveReady ? adaptiveLevelOf(state.adaptive, level)?.choice ?? null : null;
}

/** The name the draft of a new session gives Adaptive at a level, beside the tiers: `adaptive` for the default level. */
export const adaptiveTierOf = (level?: string | null) => readLevelName(level) ? `${adaptiveTier}:${level}` : adaptiveTier;

/** Whether a tier of a draft or a session is Adaptive, and its level when it names one. */
export function readAdaptiveTier(tier: string | null | undefined): Readonly<{ adaptive: boolean; level: AdaptiveLevelName | null }> {
  if (tier === adaptiveTier) return { adaptive: true, level: null };
  const level = tier?.startsWith(`${adaptiveTier}:`) ? readLevelName(tier.slice(adaptiveTier.length + 1)) : undefined;
  return level ? { adaptive: true, level } : { adaptive: false, level: null };
}

const modelOfTarget = (target: TierTarget) => target.modelId;

/**
 * The name the Agent chip and the lists give a tier, or Adaptive at a level; null for none. With the tiers of its scope,
 * a tier they do not have is none (the session runs on its model, without a tier); without them, a tier of the user's
 * own is named as it is written.
 */
export function sessionTierLabel(tier: string | null | undefined, t: (key: "Complex" | "Standard" | "Quick" | "Adaptive" | "Low" | "Medium" | "High" | "Max") => string,
  tiers?: TierState | null): string | null {
  if (!tier) return null;
  const adaptive = readAdaptiveTier(tier);
  if (adaptive.adaptive) return adaptive.level ? `${t("Adaptive")} ${t(adaptiveLevelLabels[adaptive.level])}` : t("Adaptive");
  if (tiers) { const entry = tierOf(tiers, tier); return entry ? tierLabel(entry, t) : null; }
  return isBuiltInTier(tier) || tierNameWritten(tier) ? tierLabel({ tier }, t) : null;
}

/** What a level does, in a few words: its model, and who reviews its changes (or its recheck). */
export function adaptiveLevelSummary(level: AdaptiveLevel, t: (key: "Recheck" | "Review by {models}", values?: Record<string, string>) => string): string {
  const model = level.choice?.modelName ?? modelOfTarget(level.model);
  const effort = level.choice?.reasoning ?? level.model.reasoning[0];
  const critics = level.criticNames ?? level.critics.map(modelOfTarget);
  const review = critics.length > 0 ? t("Review by {models}", { models: critics.join(", ") }) : t("Recheck");
  return [effort ? `${model} ${effort}` : model, review].join(" · ");
}

/**
 * Adaptive as the list of the composer offers it, after the tiers: each level with what it runs; `ready` false while
 * it is not set up, when choosing it offers to set it up.
 */
export function composerAdaptiveEntry(state: TierState | null | undefined,
  t: (key: "Not set up" | "No model ready" | "Recheck" | "Review by {models}" | "Low" | "Medium" | "High" | "Max", values?: Record<string, string>) => string)
  : Readonly<{ ready: boolean; detail: string; title: string | null; levels: readonly Readonly<{ level: AdaptiveLevelName; label: string; detail: string | null; title: string | null }>[] }> {
  if (!state?.adaptive || !state.adaptiveReady) return { ready: false, detail: t("Not set up"), title: null, levels: [] };
  const levels = state.adaptive.levels.map(level => {
    const summary = adaptiveLevelSummary(level, t);
    // Set up, while the provider of its model is not ready yet (a provider that starts).
    return { level: level.level, label: t(adaptiveLevelLabels[level.level]), detail: level.choice ? summary : null,
      title: level.choice ? `${level.choice.providerName} · ${summary}` : null };
  });
  const usual = adaptiveLevelOf(state.adaptive);
  const detail = usual?.choice ? adaptiveLevelSummary(usual, t) : t("No model ready");
  return { ready: true, detail, title: usual?.choice ? `${usual.choice.providerName} · ${detail}` : null, levels };
}

/** The tiers as the host saves them, in order: the label and the description go with the tiers of the user's own only. */
export function tierLists(state: TierState): ModelTierList[] {
  return state.tiers.map(entry => ({ tier: entry.tier, builtIn: entry.builtIn, label: entry.label, description: entry.description,
    targets: entry.targets.map(target => ({ ...target, reasoning: [...target.reasoning] })), choice: null }));
}

const sameModel = (left: TierTarget, right: TierTarget) =>
  left.providerKey.toLowerCase() === right.providerKey.toLowerCase() && left.modelId.toLowerCase() === right.modelId.toLowerCase();

const targetsOf = (state: TierState, tier: TierName): readonly TierTarget[] => tierOf(state, tier)?.targets ?? [];

function withTier(state: TierState, tier: TierName, targets: readonly TierTarget[]): TierState {
  return { ...state, tiers: state.tiers.map(entry => entry.tier === tier ? { ...entry, targets } : entry) };
}

/**
 * Adds a tier of the user's own after the others, without a model; null for a name it cannot take (see
 * `tierNameProblem`), a description agents cannot read, or when there are as many as the settings take.
 */
export function addCustomTier(state: TierState, tier: Readonly<{ name: string; label?: string | null; description?: string | null }>): TierState | null {
  if (tierNameProblem(state, tier.name) || state.tiers.filter(entry => !entry.builtIn).length >= maximumCustomTiers) return null;
  const label = tier.label?.trim() || null, description = tier.description?.trim() || null;
  if ((label && !tierDescriptionWritten(label)) || (description && !tierDescriptionWritten(description))) return null;
  return { ...state, tiers: [...state.tiers, { tier: tier.name, builtIn: false, label, description, targets: [], choice: null }] };
}

/** Changes what the user calls a tier of their own and when agents take it; null for one of CodeAlta, or text it cannot take. */
export function editCustomTier(state: TierState, name: TierName, change: Readonly<{ label: string | null; description: string | null }>): TierState | null {
  const entry = tierOf(state, name);
  const label = change.label?.trim() || null, description = change.description?.trim() || null;
  if (!entry || entry.builtIn || (label && !tierDescriptionWritten(label)) || (description && !tierDescriptionWritten(description))) return null;
  return { ...state, tiers: state.tiers.map(item => item === entry ? { ...item, label, description } : item) };
}

/** Removes a tier of the user's own, with its models; null for one of CodeAlta. */
export function removeCustomTier(state: TierState, name: TierName): TierState | null {
  const entry = tierOf(state, name);
  return !entry || entry.builtIn ? null : { ...state, tiers: state.tiers.filter(item => item !== entry) };
}

/** Moves a tier of the user's own one place earlier (-1) or later (1) among them; null when it cannot go there. */
export function moveCustomTier(state: TierState, name: TierName, by: -1 | 1): TierState | null {
  const at = state.tiers.findIndex(entry => entry.tier === name), to = at + by;
  if (at < 0 || state.tiers[at].builtIn || to < 0 || to >= state.tiers.length || state.tiers[to].builtIn) return null;
  const tiers = [...state.tiers];
  [tiers[at], tiers[to]] = [tiers[to], tiers[at]];
  return { ...state, tiers };
}

/** Adds a model at the end of a tier; null when the tier has it already, is full, or is not one of the tiers. */
export function addTierTarget(state: TierState, tier: TierName, target: TierTarget): TierState | null {
  if (!tierOf(state, tier)) return null;
  const targets = targetsOf(state, tier);
  if (targets.length >= maximumTierTargets || targets.some(existing => sameModel(existing, target))) return null;
  return withTier(state, tier, [...targets, target]);
}

/** Removes the target at an index of a tier. */
export function removeTierTarget(state: TierState, tier: TierName, index: number): TierState {
  return withTier(state, tier, targetsOf(state, tier).filter((_, at) => at !== index));
}

/**
 * Moves a target before the one at `to.index` (the end for the length of the tier), in its tier or into another one;
 * null for a move that changes nothing or that the other tier refuses (it has the model already, or is full).
 */
export function moveTierTarget(state: TierState, from: Readonly<{ tier: TierName; index: number }>, to: Readonly<{ tier: TierName; index: number }>): TierState | null {
  const source = targetsOf(state, from.tier);
  const moved = source[from.index];
  if (!moved || !tierOf(state, to.tier)) return null;
  if (from.tier === to.tier) {
    const index = Math.max(0, Math.min(to.index, source.length));
    if (index === from.index || index === from.index + 1) return null;
    const rest = source.filter((_, at) => at !== from.index);
    const at = index > from.index ? index - 1 : index;
    return withTier(state, from.tier, [...rest.slice(0, at), moved, ...rest.slice(at)]);
  }

  const target = targetsOf(state, to.tier);
  if (target.length >= maximumTierTargets || target.some(existing => sameModel(existing, moved))) return null;
  const index = Math.max(0, Math.min(to.index, target.length));
  const removed = withTier(state, from.tier, source.filter((_, at) => at !== from.index));
  return withTier(removed, to.tier, [...target.slice(0, index), moved, ...target.slice(index)]);
}

/**
 * Changes the model of the target at an index of a tier, in its place. The target keeps the efforts it has that the new
 * model offers, in its order, or starts with those of `startingEfforts` when none remain. Null when the tier has that
 * model already, the target itself included, or has no target at the index.
 */
export function replaceTierTarget(state: TierState, tier: TierName, index: number, target: Readonly<{ providerKey: string; modelId: string }>,
  model: Readonly<{ efforts: readonly string[]; defaultEffort: string | null }> | undefined): TierState | null {
  const targets = targetsOf(state, tier);
  const replaced = targets[index];
  if (!replaced || targets.some(existing => sameModel(existing, { ...target, reasoning: [] }))) return null;
  const offered = model?.efforts ?? [];
  const kept = replaced.reasoning.map(effort => offered.find(value => value.toLowerCase() === effort.toLowerCase())).filter((effort): effort is string => effort !== undefined);
  const reasoning = kept.length > 0 ? [...new Set(kept)] : startingEfforts(model);
  return withTier(state, tier, targets.map((existing, at) => at === index ? { providerKey: target.providerKey, modelId: target.modelId, reasoning } : existing));
}

/** Gives the target at an index of a tier its reasoning efforts, in order. */
export function setTierReasoning(state: TierState, tier: TierName, index: number, reasoning: readonly string[]): TierState {
  return withTier(state, tier, targetsOf(state, tier).map((target, at) => at === index ? { ...target, reasoning: [...new Set(reasoning)].slice(0, maximumEfforts) } : target));
}

/** Moves the effort at `from` before the one at `to` (the end for the length of the list). */
export function moveEffort(efforts: readonly string[], from: number, to: number): readonly string[] {
  const moved = efforts[from];
  if (moved === undefined) return efforts;
  const rest = efforts.filter((_, at) => at !== from);
  const at = Math.max(0, Math.min(to > from ? to - 1 : to, rest.length));
  return [...rest.slice(0, at), moved, ...rest.slice(at)];
}

/** The effort a model starts a target with: its default when it says one, then High, then its first; none for a model without. */
export function startingEfforts(model: Readonly<{ efforts: readonly string[]; defaultEffort: string | null }> | undefined): readonly string[] {
  if (!model || model.efforts.length === 0) return [];
  const supported = (effort: string | null) => effort ? model.efforts.find(value => value.toLowerCase() === effort.toLowerCase()) : undefined;
  return [supported(model.defaultEffort) ?? supported("High") ?? model.efforts[0]];
}

/**
 * The tiers with a model as the list of the composer offers them, in order, with the model each gives now; none when
 * the user set no tier. A tier whose models are none of them ready is offered without a model. The title of a tier of
 * the user's own starts with its description.
 */
export function composerTierEntries(state: TierState | null | undefined, t: (key: "Complex" | "Standard" | "Quick") => string)
  : readonly Readonly<{ tier: TierName; label: string; detail: string | null; title: string | null }>[] | undefined {
  if (!state || noTiers(state)) return undefined;
  return state.tiers.filter(entry => entry.targets.length > 0).map(entry => {
    const choice = entry.choice;
    const gives = choice ? `${choice.providerName} · ${choice.modelName}${choice.reasoning ? ` · ${choice.reasoning}` : ""}` : null;
    return {
      tier: entry.tier,
      label: tierLabel(entry, t),
      detail: choice ? `${choice.modelName}${choice.reasoning ? ` · ${choice.reasoning}` : ""}` : null,
      title: [entry.description, gives].filter(Boolean).join("\n") || null,
    };
  });
}

/** Whose tiers are read: the global ones, those of a space, or those of the space of a session. */
export type TierScope = Readonly<{ spaceId?: string | null; sessionId?: string | null }>;

type Read = (request: { expectedEpoch: string; spaceId: string | null; sessionId: string | null },
  options: { signal?: AbortSignal; timeoutMilliseconds?: number }) => Promise<GlobalConfigModelTiersResponse>;

const scopeKey = (epoch: string, scope?: TierScope | null) => `${epoch}|${scope?.spaceId ?? ""}|${scope?.sessionId ?? ""}`;

/** How a store reads again the tiers of a scope whose providers are still prepared: after `delay`, `reads` times at most in a row. */
export type PendingRereads = Readonly<{ delay: number; reads: number; schedule: (run: () => void, delay: number) => void }>;

// Every 2 seconds for 3 minutes at most: a provider that takes longer is read again once the user changes a provider.
const pendingRereads: PendingRereads = { delay: 2000, reads: 90, schedule: (run, delay) => { setTimeout(run, delay); } };

/**
 * The tiers of the window, read from the host for each scope: Settings, the page of a space and the composers show
 * the same readings, and a save tells every one of them, after reading again the scopes it may change. A reading the
 * host says is pending (a provider of its models is still prepared, as when the window starts) is made again until it
 * is not, so that a tier does not stay without a model (#367).
 */
export function createTierStore(read: Read, rereads: PendingRereads = pendingRereads) {
  let readings: ReadonlyMap<string, TierState> = new Map();
  // The scopes whose last reading gave no tiers, with none planned after it: until a reading or a save answers.
  let failures: ReadonlySet<string> = new Set();
  // The scopes a save of another scope may have changed, until they are read again: what the window has of them is
  // what the host held before that save.
  let awaited: ReadonlySet<string> = new Set();
  const scopes = new Map<string, Readonly<{ epoch: string; scope: TierScope | null }>>();
  const loading = new Set<string>();
  // The pending readings made in a row for each scope, and the scopes whose next reading is planned.
  const pending = new Map<string, number>();
  const planned = new Set<string>();
  // How many saves each scope took, its own or those that may change it: a reading that started before one answers what
  // the host held before it.
  const saves = new Map<string, number>();
  // The saves of each scope: the last one that started, and the last one whose answer was kept. Their answers are kept in
  // the order they were asked, whoever asks (the tiers, Adaptive, the choice of a space).
  const tickets = new Map<string, { asked: number; kept: number }>();
  // The scopes a save asked to read again while a reading of them was running: they are read once it ends.
  const again = new Set<string>();
  const listeners = new Set<() => void>();
  const tell = () => { for (const listener of [...listeners]) listener(); };
  // A reading that says what the window already has changes nothing: the composers read their scope each time a session is
  // shown, and none of them has to render again for it.
  const put = (key: string, state: TierState) => {
    const known = readings.get(key);
    if (known && keepIfSame(known, state) === known) return;
    readings = new Map(readings).set(key, state);
    tell();
  };
  const fail = (key: string, failed: boolean) => {
    if (failures.has(key) === failed) return;
    const next = new Set(failures);
    if (failed) next.add(key); else next.delete(key);
    failures = next;
    tell();
  };
  const wait = (key: string, waiting: boolean) => {
    if (awaited.has(key) === waiting) return;
    const next = new Set(awaited);
    if (waiting) next.add(key); else next.delete(key);
    awaited = next;
    tell();
  };
  async function refresh(epoch: string, scope: TierScope | null = null) {
    const key = scopeKey(epoch, scope);
    scopes.set(key, { epoch, scope });
    if (loading.has(key)) return;
    loading.add(key);
    const saved = saves.get(key) ?? 0;
    // A save that answered meanwhile is newer than this reading: what it answered stays, whatever the reading says.
    const current = () => (saves.get(key) ?? 0) === saved;
    try {
      const reply = await read({ expectedEpoch: epoch, spaceId: scope?.spaceId ?? null, sessionId: scope?.sessionId ?? null },
        { timeoutMilliseconds: 15_000 });
      if (current()) {
        const state = reply.status === "ok" || reply.status === "invalid" ? readTierState(reply) : null;
        if (state) put(key, state);
        if (reply.status !== "ok" || reply.pending !== true) pending.delete(key);
        else planAgain(key, epoch, scope);
        fail(key, !state);
        wait(key, false);
      }
    } catch {
      // The reading the window has stays for what shows it; one made while the providers are prepared is tried again.
      // The failure is said until a reading answers: a reading that is only planned confirms nothing.
      if (current()) {
        if (pending.has(key)) planAgain(key, epoch, scope);
        fail(key, true);
        wait(key, false);
      }
    }
    finally { loading.delete(key); }
    if (again.delete(key)) await refresh(epoch, scope);
  }
  // Plans the next reading of a scope whose providers are prepared, `reads` in a row at most. Past the last one, the count
  // starts again with the next reading asked from outside (a change of the providers).
  function planAgain(key: string, epoch: string, scope: TierScope | null) {
    const count = (pending.get(key) ?? 0) + 1;
    if (count > rereads.reads) { pending.delete(key); return; }
    pending.set(key, count);
    if (planned.has(key)) return;
    planned.add(key);
    rereads.schedule(() => { planned.delete(key); void refresh(epoch, scope); }, rereads.delay);
  }
  return Object.freeze({
    /** The readings, by scope; a new map each time one changes. */
    get: () => readings,
    /** The reading of a scope, or undefined until it is read. */
    of: (epoch: string, scope?: TierScope | null) => readings.get(scopeKey(epoch, scope)),
    /** The scopes whose last reading failed, by their key; a new set each time one changes. */
    failures: () => failures,
    /** Whether the last reading of a scope failed, with no other one planned and none that answered since. */
    failed: (epoch: string, scope?: TierScope | null) => failures.has(scopeKey(epoch, scope)),
    /** Reads the tiers of a scope again from the host. */
    refresh,
    /** Reads again every scope of a host the window read, once its providers changed what the tiers give. */
    async refreshAll(epoch: string) {
      await Promise.all([...scopes.values()].filter(known => known.epoch === epoch).map(known => refresh(known.epoch, known.scope)));
    },
    /** The scopes that wait to be read again after a save of another one, by their key; a new set each time one changes. */
    awaited: () => awaited,
    /** Whether a scope waits to be read again after a save that may have changed it. */
    awaits: (epoch: string, scope?: TierScope | null) => awaited.has(scopeKey(epoch, scope)),
    /**
     * A save of a scope starts: its ticket goes with its answer to `set`, which keeps the answers of a scope in the
     * order their saves were asked.
     */
    begin(epoch: string, scope: TierScope | null = null): number {
      const key = scopeKey(epoch, scope);
      const mine = tickets.get(key) ?? { asked: 0, kept: 0 };
      tickets.set(key, mine);
      return ++mine.asked;
    },
    /**
     * What a save answered, for its scope; the other scopes of the host wait to be read again, as the save may change
     * them. With the ticket of the save, an answer older than one already kept is left out (the host answered it before
     * the newer save): false then.
     */
    set(epoch: string, state: TierState, scope: TierScope | null = null, ticket?: number): boolean {
      const key = scopeKey(epoch, scope);
      if (ticket !== undefined) {
        const mine = tickets.get(key);
        if (mine && ticket <= mine.kept) return false;
        tickets.set(key, { asked: Math.max(mine?.asked ?? 0, ticket), kept: ticket });
      }
      saves.set(key, (saves.get(key) ?? 0) + 1);
      put(key, state);
      fail(key, false);
      wait(key, false);
      for (const [other, known] of scopes) {
        if (other === key || known.epoch !== epoch) continue;
        // What the window has of the scope, and what a reading of it that runs will answer, may be from before the
        // save: nothing is changed over it until it is read again.
        saves.set(other, (saves.get(other) ?? 0) + 1);
        wait(other, true);
        if (loading.has(other)) again.add(other); else void refresh(known.epoch, known.scope);
      }
      return true;
    },
    subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; },
  });
}

export type TierStore = ReturnType<typeof createTierStore>;

/** The tiers of this window. */
export const tierStore = createTierStore((request, options) => globalConfig.modelTiers(request, options));

/**
 * The tiers of a host for a scope (the global ones without one), read when the host or the scope changes; null until
 * they are read.
 */
export function useTiers(epoch: string | null | undefined, scope: TierScope | null = null, store: TierStore = tierStore): TierState | null {
  const readings = useSyncExternalStore(store.subscribe, store.get, store.get);
  const spaceId = scope?.spaceId ?? null, sessionId = scope?.sessionId ?? null;
  useEffect(() => { if (epoch) void store.refresh(epoch, spaceId || sessionId ? { spaceId, sessionId } : null); }, [epoch, spaceId, sessionId, store]);
  return epoch ? readings.get(scopeKey(epoch, spaceId || sessionId ? { spaceId, sessionId } : null)) ?? null : null;
}

/**
 * The tiers of a scope for what changes them: the tiers as the host holds them now, whether their last reading failed,
 * and what reads them again. A save replaces the whole of what the host holds, so nothing is changed over tiers that
 * are not read (the window would save the empty ones it shows), nor over a reading the host no longer confirms (what
 * another window changed meanwhile would be saved over), nor over one a save of another scope may have changed and
 * that is not read again yet: `tiers` is null in these cases. What only shows the tiers (a composer) keeps the last
 * reading, with `useTiers`.
 */
export type TierReading = Readonly<{ tiers: TierState | null; failed: boolean; retrying: boolean; retry: () => void }>;

export function useTierReading(epoch: string | null | undefined, scope: TierScope | null = null, store: TierStore = tierStore): TierReading {
  const read = useTiers(epoch, scope, store);
  const failures = useSyncExternalStore(store.subscribe, store.failures, store.failures);
  const [retrying, setRetrying] = useState(false);
  const spaceId = scope?.spaceId ?? null, sessionId = scope?.sessionId ?? null;
  const awaited = useSyncExternalStore(store.subscribe, store.awaited, store.awaited);
  const key = epoch ? scopeKey(epoch, spaceId || sessionId ? { spaceId, sessionId } : null) : null;
  const failed = key !== null && failures.has(key);
  const retry = useCallback(() => {
    if (!epoch) return;
    setRetrying(true);
    void store.refresh(epoch, spaceId || sessionId ? { spaceId, sessionId } : null).finally(() => setRetrying(false));
  }, [epoch, spaceId, sessionId, store]);
  const tiers = failed || (key !== null && awaited.has(key)) ? null : read;
  return useMemo(() => ({ tiers, failed, retrying, retry }), [tiers, failed, retrying, retry]);
}