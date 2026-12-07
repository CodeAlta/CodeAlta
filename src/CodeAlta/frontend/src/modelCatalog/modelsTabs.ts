// The tabs of Settings > Models: their order, their titles, what each says of itself in a few words, and the link and the
// settings that open one.
import type { MessageKey } from "../localization";
import { tierNames, type TierState } from "../modelTiers";

/** The tabs of the page, in their order: the page opens on the first. */
export const modelsTabs = Object.freeze(["models", "tiers", "adaptive"] as const);
/** A tab of the page. */
export type ModelsTab = typeof modelsTabs[number];
/** The title of each tab. */
export const modelsTabTitles: Readonly<Record<ModelsTab, MessageKey>> = Object.freeze({ models: "Models", tiers: "Tiers", adaptive: "Adaptive" });

/** The tab of each setting of the page (`builtInSettings.json`): the search of Settings and `alta settings open <id>` open it. */
export const modelsTabSettings: Readonly<Record<string, ModelsTab>> = Object.freeze({
  "models.inventory": "models", "models.group_by_provider": "models", "models.picker_rows": "models",
  "models.tiers": "tiers", "models.fallback.enabled": "tiers", "models.fallback.on_quota": "tiers", "models.fallback.on_unavailable": "tiers",
  "models.fallback.resume": "tiers", "models.fallback.max_resumes": "tiers",
  "models.adaptive": "adaptive",
});

/** The name of the Settings page that opens a tab: `models/<tab>`. */
export function modelsPageLink(tab: ModelsTab): string {
  return `models/${tab}`;
}

/**
 * The tab a Settings page name and a setting open: `models/<tab>`, or `models` with a setting of a tab; `models` alone
 * opens the first tab. Undefined for a page that is not this one.
 */
export function readModelsPageLink(page: string, setting: string | null = null): ModelsTab | undefined {
  const [root, tab, ...rest] = page.split("/");
  if (root !== "models" || rest.length > 0) return undefined;
  if (tab !== undefined) return (modelsTabs as readonly string[]).includes(tab) ? tab as ModelsTab : undefined;
  return (setting ? modelsTabSettings[setting] : undefined) ?? modelsTabs[0];
}

type Translate = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;

/**
 * What a tab says of itself under its title, in a few words: "128", "5 models · fallback on", "Enabled". Null for a tab with
 * nothing to say yet: the models or the tiers are not read.
 */
export function modelsTabStatus(tab: ModelsTab, models: number | null, tiers: TierState | null, t: Translate): string | null {
  switch (tab) {
    case "models": return models === null ? null : String(models);
    case "tiers": {
      if (!tiers) return null;
      const count = tierNames.reduce((sum, tier) => sum + tiers.tiers[tier].length, 0);
      return [count === 1 ? t("1 model") : t("{count} models", { count }), tiers.fallback.enabled ? t("fallback on") : null].filter(Boolean).join(" · ");
    }
    case "adaptive": return tiers ? t(tiers.adaptive ? "Enabled" : "Disabled") : null;
  }
}
