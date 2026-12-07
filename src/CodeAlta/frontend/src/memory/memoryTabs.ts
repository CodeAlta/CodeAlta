// The tabs of Settings > Memory: their order, their titles, what each says of itself in a few words, and the link and the
// settings that open one.
import type { MemoryOverviewResponse } from "#neoastra";
import type { MessageKey } from "../localization";
import { modeLabels } from "./memoryModel";

/** The tabs of the page, in their order: the page opens on the first, its settings; the memories come after. */
export const memoryPageTabs = Object.freeze(["settings", "memories"] as const);
/** A tab of the page. */
export type MemoryPageTab = typeof memoryPageTabs[number];
/** The title of each tab. */
export const memoryPageTabTitles: Readonly<Record<MemoryPageTab, MessageKey>> = Object.freeze({ settings: "Settings", memories: "Memories" });

/** The tab the page is asked to open on; each request is a new ticket, so that the same tab can be asked for twice. */
export type MemoryTabFocus = Readonly<{ tab: MemoryPageTab; ticket: number }>;

// What the Memories tab holds beside the memories; every other setting of the page is one of [memory], on the Settings tab.
const memoriesTabSettings: ReadonlySet<string> = new Set(["memory.memories", "memory.hygiene", "memory.claude_import"]);

/** The tab of a setting of the page (`builtInSettings.json`): the search of Settings and `alta settings open <id>` open it. Undefined for a setting of another page. */
export function memoryTabOfSetting(setting: string): MemoryPageTab | undefined {
  if (!setting.startsWith("memory.")) return undefined;
  return memoriesTabSettings.has(setting) ? "memories" : "settings";
}

/** The name of the Settings page that opens a tab: `memory/<tab>`. */
export function memoryPageLink(tab: MemoryPageTab): string {
  return `memory/${tab}`;
}

/**
 * The tab a Settings page name and a setting open: `memory/<tab>`, or `memory` with a setting of a tab; `memory` alone
 * opens the first tab. Undefined for a page that is not this one.
 */
export function readMemoryPageLink(page: string, setting: string | null = null): MemoryPageTab | undefined {
  const [root, tab, ...rest] = page.split("/");
  if (root !== "memory" || rest.length > 0) return undefined;
  if (tab !== undefined) return (memoryPageTabs as readonly string[]).includes(tab) ? tab as MemoryPageTab : undefined;
  return (setting ? memoryTabOfSetting(setting) : undefined) ?? memoryPageTabs[0];
}

/** How many things wait for the user on the Memories tab: the memories to accept or reject, and the hygiene proposals. */
export function memoryReviewCount(overview: Pick<MemoryOverviewResponse, "pendingCount" | "proposals">): number {
  return overview.pendingCount + overview.proposals.length;
}

type Translate = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;

/** What a tab says of itself under its title, in a few words: "12 · 3 to review", "Read & learn". */
export function memoryTabStatus(tab: MemoryPageTab, overview: MemoryOverviewResponse, t: Translate): string | null {
  if (tab === "memories") {
    const review = memoryReviewCount(overview);
    return [String(overview.activeCount), review === 1 ? t("1 to review") : review > 1 ? t("{count} to review", { count: review }) : null].filter(Boolean).join(" · ");
  }
  return !overview.settings ? null : !overview.settings.enabled ? t("Off")
    : Object.hasOwn(modeLabels, overview.settings.defaultSessionMode) ? t(modeLabels[overview.settings.defaultSessionMode]) : overview.settings.defaultSessionMode;
}
