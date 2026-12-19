import { useSyncExternalStore } from "react";
import { agentReferenceToken, modelReferenceToken, normalizeEffort, type RecentModelReference } from "./modelReferences";

/** Local storage key holding recently inserted model and agent prompt references for this window. */
export const recentModelReferencesKey = "codealta.desktop.modelReferences.v1";

/** Maximum number of recent references persisted in storage. */
export const maximumRecentModelReferences = 12;

/** Number of recent references highlighted at the top of the picker by default. */
export const visibleRecentModelReferences = 3;

const maximumFieldLength = 256;
const emptyRecent: readonly RecentModelReference[] = Object.freeze([]);

function validField(value: unknown): value is string {
  return typeof value === "string" && value.trim().length > 0 && value.length <= maximumFieldLength;
}

/** Parses persisted recent references; malformed entries are silently dropped without failing. */
export function restoreRecentModelReferences(read: () => string | null): readonly RecentModelReference[] {
  try {
    const raw = read();
    if (raw === null) return emptyRecent;
    const parsed = JSON.parse(raw) as unknown;
    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) return emptyRecent;
    const list = (parsed as Record<string, unknown>).recent;
    if (!Array.isArray(list)) return emptyRecent;
    const seen = new Set<string>();
    const result: RecentModelReference[] = [];
    for (const entry of list) {
      if (result.length >= maximumRecentModelReferences) break;
      if (!entry || typeof entry !== "object" || Array.isArray(entry)) continue;
      const record = entry as Record<string, unknown>;
      const at = typeof record.at === "number" && Number.isFinite(record.at) && record.at >= 0 ? record.at : 0;
      if (record.kind === "model" && validField(record.provider) && validField(record.model)) {
        const provider = record.provider.trim();
        const model = record.model.trim();
        if (record.effort != null && !validField(record.effort)) continue;
        const effort = normalizeEffort(record.effort);
        const ref = modelReferenceToken(provider, model, effort);
        const dedupe = ref.toLowerCase();
        if (seen.has(dedupe)) continue;
        seen.add(dedupe);
        result.push(Object.freeze({ kind: "model", ref, provider, model, effort, at }));
      } else if (record.kind === "agent" && validField(record.id)) {
        const id = record.id.trim();
        const ref = agentReferenceToken(id);
        const dedupe = ref.toLowerCase();
        if (seen.has(dedupe)) continue;
        seen.add(dedupe);
        result.push(Object.freeze({ kind: "agent", ref, id, at }));
      }
    }
    return Object.freeze(result);
  } catch {
    return emptyRecent;
  }
}

/** Persists recent references to storage; returns false if storage is unavailable or refuses writes. */
export function persistRecentModelReferences(write: (value: string) => void, recent: readonly RecentModelReference[]): boolean {
  try {
    write(JSON.stringify({ recent: recent.slice(0, maximumRecentModelReferences) }));
    return true;
  } catch {
    return false;
  }
}

/** Adds or promotes an inserted reference to the top of the recent list, deduplicating by canonical ref. */
export function recordRecentModelReference(
  current: readonly RecentModelReference[],
  entry: RecentModelReference,
): readonly RecentModelReference[] {
  const key = entry.ref.toLowerCase();
  const next = [Object.freeze(entry), ...current.filter(item => item.ref.toLowerCase() !== key)].slice(0, maximumRecentModelReferences);
  return Object.freeze(next);
}

const listeners = new Set<() => void>();
let cachedRaw: string | null | undefined;
let cachedValue: readonly RecentModelReference[] = emptyRecent;

function readSnapshot(): readonly RecentModelReference[] {
  let raw: string | null = null;
  try {
    raw = typeof localStorage === "undefined" ? null : localStorage.getItem(recentModelReferencesKey);
  } catch {
    return cachedValue;
  }
  if (raw !== cachedRaw) {
    cachedRaw = raw;
    cachedValue = restoreRecentModelReferences(() => raw);
  }
  return cachedValue;
}

/** Records a newly inserted model or agent prompt reference, persists it, and notifies all open panes. */
export function rememberModelReference(entry: RecentModelReference): readonly RecentModelReference[] {
  const current = readSnapshot();
  const next = recordRecentModelReference(current, entry);
  cachedValue = next;
  persistRecentModelReferences(value => {
    if (typeof localStorage !== "undefined") {
      localStorage.setItem(recentModelReferencesKey, value);
      cachedRaw = value;
    }
  }, next);
  for (const listener of [...listeners]) listener();
  return next;
}

/** Subscribes to the window's recently inserted model and agent prompt references. */
export function useRecentModelReferences(): readonly [readonly RecentModelReference[], typeof rememberModelReference] {
  const value = useSyncExternalStore(
    listener => { listeners.add(listener); return () => { listeners.delete(listener); }; },
    readSnapshot,
    () => emptyRecent,
  );
  return [value, rememberModelReference] as const;
}
