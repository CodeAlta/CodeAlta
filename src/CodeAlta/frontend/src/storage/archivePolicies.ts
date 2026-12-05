import type { storage, StorageArchivePolicy } from "#neoastra";
import type { MessageKey } from "../localization";
import type { SettingsScope } from "../settingsEditing";

/** One archive policy as its file writes it: the sessions it archives (labels by id, automations by name or id) and when. */
export type ArchivePolicy = StorageArchivePolicy;

/** What the page asks of the host for the archive policies: the `storage` service, or a fixture of it. */
export type ArchivePoliciesApi = Pick<typeof storage, "archivePolicies" | "addArchivePolicy" | "removeArchivePolicy">;

type Translate = (key: MessageKey, parameters?: Readonly<Record<string, string | number>>) => string;

/** The id of the archive policies of the user's file in the catalog of the settings. */
export const archivePoliciesSetting = "sessions.archive_policies";
/** The longest age a policy names, in days. */
export const maximumPolicyDays = 3650;
/** The most recent sessions a policy keeps at most. */
export const maximumPolicyKeepLast = 10_000;

/** A policy as one line: the names of its labels and its automations, then its age and what it keeps. */
export function archivePolicyText(policy: Pick<ArchivePolicy, "labels" | "automations" | "olderThanDays" | "keepLast">, labelNames: ReadonlyMap<string, string>, t: Translate): string {
  const names = [...policy.labels.map(id => labelNames.get(id) ?? id), ...policy.automations].join(", ");
  const days = policy.olderThanDays ?? null, keep = policy.keepLast ?? null;
  return [names, days === null ? null : days === 1 ? t("after 1 day") : t("after {days} days", { days }), keep === null ? null : t("keeps the last {count}", { count: keep })]
    .filter(part => part).join(" · ");
}

/** The whole number a field holds: undefined when it is empty, null when it is not a number from 1 to its maximum. */
export function policyNumber(draft: string, maximum: number): number | null | undefined {
  const text = draft.trim();
  if (text === "") return undefined;
  if (!/^\d+$/.test(text)) return null;
  const value = Number(text);
  return value >= 1 && value <= maximum ? value : null;
}

/** The value of the choice of a label in the list of what a policy archives. */
export const labelTarget = (id: string) => `label:${id}`;
/** The value of the choice of an automation in the list of what a policy archives. */
export const automationTarget = (name: string) => `automation:${name}`;

/**
 * The policy the row that adds one describes; null while it names no label and no automation, neither an age nor a
 * number of sessions to keep, or a number that is not one.
 */
export function draftArchivePolicy(target: string, days: string, keep: string, scope: SettingsScope): ArchivePolicy | null {
  const label = target.startsWith("label:") ? target.slice(6) : "", automation = target.startsWith("automation:") ? target.slice(11) : "";
  const olderThanDays = policyNumber(days, maximumPolicyDays), keepLast = policyNumber(keep, maximumPolicyKeepLast);
  if (!label && !automation || olderThanDays === null || keepLast === null || olderThanDays === undefined && keepLast === undefined) return null;
  return { scope, index: -1, labels: label ? [label] : [], automations: automation ? [automation] : [], olderThanDays: olderThanDays ?? null, keepLast: keepLast ?? null, applied: true };
}

const samePolicy = (left: ArchivePolicy, right: ArchivePolicy) => (left.olderThanDays ?? null) === (right.olderThanDays ?? null) && (left.keepLast ?? null) === (right.keepLast ?? null)
  && left.labels.length === right.labels.length && left.labels.every((label, index) => label === right.labels[index])
  && left.automations.length === right.automations.length && left.automations.every((name, index) => name === right.automations[index]);

const texts = (value: unknown): string[] | null => Array.isArray(value) && value.every(item => typeof item === "string") ? value as string[] : null;
const count = (value: unknown): number | null | undefined => value === null || value === undefined ? null : typeof value === "number" && Number.isInteger(value) ? value : undefined;

/** The policies of the user's file that an event of the settings carries; what is not a policy is left out. */
export function readArchivePolicies(value: unknown): ArchivePolicy[] {
  if (!Array.isArray(value)) return [];
  const policies: ArchivePolicy[] = [];
  for (const item of value as unknown[]) {
    if (typeof item !== "object" || item === null) continue;
    const entry = item as Record<string, unknown>;
    const labels = texts(entry.labels), automations = texts(entry.automations), olderThanDays = count(entry.olderThanDays), keepLast = count(entry.keepLast);
    if (labels && automations && olderThanDays !== undefined && keepLast !== undefined)
      policies.push({ scope: "Global", index: -1, labels, automations, olderThanDays, keepLast, applied: entry.applied !== false });
  }
  return policies;
}

/** What a change of the policies added and removed: the policies of one list that the other does not have. */
export function archivePolicyChanges(previous: unknown, value: unknown): Readonly<{ added: ArchivePolicy[]; removed: ArchivePolicy[] }> {
  const before = readArchivePolicies(previous), after = readArchivePolicies(value);
  const missingFrom = (list: ArchivePolicy[], others: ArchivePolicy[]) => {
    const left = [...others];
    return list.filter(policy => { const at = left.findIndex(other => samePolicy(other, policy)); if (at < 0) return true; left.splice(at, 1); return false; });
  };
  return { added: missingFrom(after, before), removed: missingFrom(before, after) };
}

/** Takes back a change of the policies of the user's file: removes what it added, adds again what it removed. Resolves to whether all of it was done. */
export async function undoArchivePolicyChange(api: ArchivePoliciesApi, epoch: string, changes: Readonly<{ added: readonly ArchivePolicy[]; removed: readonly ArchivePolicy[] }>): Promise<boolean> {
  try {
    for (const policy of changes.added)
      if ((await api.removeArchivePolicy({ expectedEpoch: epoch, projectId: null, scope: "Global", policy }, { timeoutMilliseconds: 30_000 })).status !== "ok") return false;
    for (const policy of changes.removed)
      if ((await api.addArchivePolicy({ expectedEpoch: epoch, projectId: null, scope: "Global", policy }, { timeoutMilliseconds: 30_000 })).status !== "ok") return false;
    return true;
  } catch { return false; }
}
