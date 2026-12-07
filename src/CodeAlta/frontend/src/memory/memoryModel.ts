import type { memory, MemoryOverviewResponse, MemorySettingsDto } from "#neoastra";
import type { IconName } from "../AppIcon";
import { formatLocale, type MessageKey } from "../localization";

/** The part of the host that keeps the memories; a test gives its own. */
export type MemoryApi = Pick<typeof memory, "overview" | "list" | "save" | "delete" | "restore" | "acceptPending" | "rejectPending" | "previewPromotion" | "applyPromotion"
  | "consolidateNow" | "acceptProposal" | "rejectProposal" | "previewClaudeImport" | "applyClaudeImport" | "saveSettings">;

/** The part of the host that keeps the memory mode of a session. */
export type SessionMemoryApi = Pick<typeof memory, "getSessionMode" | "setSessionMode" | "forgetSession">;

/** What a page of memories is read for: the host, the space shown and the project selected. */
export type MemoryTarget = Readonly<{ expectedEpoch: string; spaceId: string | null; projectId: string | null }>;

export const memoryScopes = Object.freeze(["project", "space", "user"] as const);
export type MemoryScope = typeof memoryScopes[number];
export const memoryTypes = Object.freeze(["user", "feedback", "project", "reference"] as const);
export const memoryModes = Object.freeze(["read_write", "read_only", "off"] as const);
export type MemoryMode = typeof memoryModes[number];

/** The tabs of the explorer: every memory in use, those of one scope, and the Trash. */
export const memoryTabs = Object.freeze(["all", "project", "space", "user", "trash"] as const);
export type MemoryTab = typeof memoryTabs[number];

// A value a newer host sends and this page does not know is shown as it is.
const named = (labels: Readonly<Record<string, MessageKey>>) => (value: string, t: (key: MessageKey) => string) => Object.hasOwn(labels, value) ? t(labels[value]) : value;

export const scopeLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ project: "Project", space: "Space", user: "User" });
export const scopeIcons: Readonly<Record<string, IconName>> = Object.freeze({ project: "folder", space: "space", user: "user" });
export const typeLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ user: "Preference", feedback: "Feedback", project: "Project fact", reference: "Reference" });
export const originLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ user: "Written by you", agent: "Saved by an agent", extracted: "Extracted", imported: "Imported" });
export const modeLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ read_write: "Read & learn", read_only: "Read only", off: "Off" });
export const modeHelp: Readonly<Record<string, MessageKey>> = Object.freeze({
  read_write: "Agents read the memories of the session and save what they learn.",
  read_only: "Agents read the memories of the session and save nothing.",
  off: "Agents neither read nor save memories.",
});
export const proposalKindLabels: Readonly<Record<string, MessageKey>> = Object.freeze({
  merge: "Merge", update: "Update", normalize_date: "Normalize a date", archive_stale: "Archive a stale memory", suggest_promotion: "Suggest a promotion" });
export const logKindLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ extract: "Extraction", consolidate: "Hygiene check" });

export const scopeName = named(scopeLabels);
export const typeName = named(typeLabels);
export const originName = named(originLabels);
export const modeName = named(modeLabels);
export const proposalKindName = named(proposalKindLabels);
export const logKindName = named(logKindLabels);

/** Where a memory can be promoted to, as the host names the targets, with the file each writes. */
export const promotionTargets = Object.freeze([
  { value: "agents", file: "AGENTS.md", rule: false },
  { value: "claude", file: "CLAUDE.md", rule: false },
  { value: "alta-rule", file: ".alta/rules/<id>.md", rule: true },
  { value: "claude-rule", file: ".claude/rules/<id>.md", rule: true },
] as const);
export type PromotionTarget = typeof promotionTargets[number]["value"];

/** The bounds of the numbers of `[memory]`, as the host clamps them. */
export const settingBounds = Object.freeze({
  indexMaxLines: [10, 200], indexMaxBytes: [1024, 32768], autoRecallMaxItems: [1, 10], extractIdleMinutes: [1, 1440], extractMinTurns: [1, 20],
  consolidateMinHours: [1, 720], consolidateMinSessions: [1, 100], maxBackgroundRunsPerDay: [1, 200],
} as const satisfies Partial<Record<keyof MemorySettingsDto, readonly [number, number]>>);
export type NumericSetting = keyof typeof settingBounds;

/** A whole number within the bounds of a setting, from what was typed; null for anything else. */
export function settingNumber(name: NumericSetting, text: string): number | null {
  const value = text.trim();
  if (!/^\d{1,6}$/.test(value)) return null;
  const [minimum, maximum] = settingBounds[name];
  const number = Number(value);
  return number >= minimum && number <= maximum ? number : null;
}

/** A size in bytes as the page shows it: bytes under 1 KiB, then KiB with one decimal. */
export function formatBytes(bytes: number, locale: string): string {
  if (bytes < 1024) return `${bytes.toLocaleString(formatLocale(locale))} B`;
  return `${(bytes / 1024).toLocaleString(formatLocale(locale), { maximumFractionDigits: 1 })} KiB`;
}

/**
 * How full the index of the memories given to every session is: the fuller of its lines and its bytes, from 0 to 1,
 * and whether it is near its limit (80 %) or over it (some memories are then left to `alta memory search`).
 */
export function snapshotUsage(overview: Pick<MemoryOverviewResponse, "snapshotLines" | "snapshotMaxLines" | "snapshotBytes" | "snapshotMaxBytes" | "snapshotTruncated">)
  : Readonly<{ ratio: number; state: "ok" | "near" | "full" }> {
  const part = (used: number, limit: number) => limit > 0 ? Math.min(1, Math.max(0, used / limit)) : 0;
  const ratio = Math.max(part(overview.snapshotLines, overview.snapshotMaxLines), part(overview.snapshotBytes, overview.snapshotMaxBytes));
  return { ratio, state: overview.snapshotTruncated ? "full" : ratio >= 0.8 ? "near" : "ok" };
}

/** Why memory is not in use where the page looks, most general first; empty when it is. */
export function memoryDisabledReasons(overview: Pick<MemoryOverviewResponse, "settings" | "spaceEnabled" | "projectDisabled">): readonly ("global" | "space" | "project")[] {
  return [...(overview.settings && !overview.settings.enabled ? ["global" as const] : []), ...(!overview.spaceEnabled ? ["space" as const] : []),
    ...(overview.projectDisabled ? ["project" as const] : [])];
}

/** What a save of a memory was refused for, in the words of the page; the host's own explanation goes under it. */
export function saveFailure(status: string): MessageKey {
  switch (status) {
    case "secret_detected": return "This looks like a secret, so it was not saved.";
    case "secret_store_unavailable": return "The memory could not be checked for secrets, so it was not saved.";
    case "invalid": case "invalid_id": return "The memory was not accepted.";
    case "revision_conflict": return "This memory changed on disk since it was opened. Close, reload and edit it again.";
    case "scope_limit": case "too_large": return "The memory is too large, or its scope is full.";
    case "unauthorized": return "Memory is off here, or this scope cannot be written.";
    case "stale_epoch": return "CodeAlta restarted. Close and reopen Settings.";
    default: return "The memory could not be saved.";
  }
}

/** The start of a hash, as the page shows one. */
export const shortRevision = (value: string) => value.length > 10 ? value.slice(0, 10) : value;
