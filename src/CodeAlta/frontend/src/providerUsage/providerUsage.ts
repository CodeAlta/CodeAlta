import { limitLabel, type UsageLimit } from "../subscriptionUsage";

export type UsageProvider = Readonly<{ id: string; name: string; enabled: boolean }>;

/** Filter before reading: hidden and disabled providers must not start a usage request. */
export function visibleUsageProviders<T extends UsageProvider>(providers: readonly T[], favorites: readonly string[], favoritesOnly: boolean): T[] {
  const keys = new Set(favorites.map(key => key.toLowerCase()));
  return providers.filter(provider => provider.enabled && (!favoritesOnly || keys.has(provider.id.toLowerCase())));
}

/** Two distinct periods, shortest first. Prefer account-wide limits over model-specific limits of that period. */
export function gaugeLimits(limits: readonly UsageLimit[]): UsageLimit[] {
  const metered = limits.filter(limit => !limit.unlimited && limit.usedPercent !== null && Number.isFinite(limit.usedPercent));
  const windows = new Map<string, UsageLimit>();
  for (const limit of metered) {
    if (!limit.windowMinutes || limit.windowMinutes <= 0) continue;
    const label = gaugeWindowLabel(limit);
    const key = label === "Usage" ? String(limit.windowMinutes) : label;
    const previous = windows.get(key);
    if (!previous || previous.name && !limit.name || !!previous.name === !!limit.name && limit.usedPercent! > previous.usedPercent!)
      windows.set(key, limit);
  }
  const periods = [...windows.values()].sort((a, b) => a.windowMinutes! - b.windowMinutes!);
  if (periods.length > 1) return [periods[0], periods[periods.length - 1]];
  return periods.length ? periods : metered.slice(0, 1);
}

/** Short labels keep the two windows identifiable even when percentages have folded away. */
export function gaugeWindowLabel(limit: UsageLimit): "5 h" | "1 d" | "1 wk" | "1 mo" | "Usage" {
  switch (limitLabel(limit).key) {
    case "5-hour limit": return "5 h";
    case "Daily limit": return "1 d";
    case "Weekly limit": return "1 wk";
    case "Monthly limit": return "1 mo";
    default: return "Usage";
  }
}
