import type { storage, StorageMaintenance, StorageRetentionMaintenance } from "#neoastra";
import { formatLocale, translate, type MessageKey } from "../localization";
import { storageBytes, storageSize } from "./storage";

export type MaintenanceApi = Pick<typeof storage, "watchMaintenance" | "watchRetention">;
export interface MaintenanceState {
  scratchpad?: StorageMaintenance;
  retention?: StorageRetentionMaintenance;
}

/** Window-owned observation only. Disposing cancels the two streams, never host maintenance. */
export function followMaintenance(api: MaintenanceApi, epoch: string, changed: (state: MaintenanceState) => void, initial: MaintenanceState = {}): () => void {
  const abort = new AbortController();
  let state = initial;
  const publish = (update: MaintenanceState) => {
    if (!abort.signal.aborted) { state = { ...state, ...update }; changed(state); }
  };
  async function follow<T extends { state: string }>(open: () => Promise<AsyncIterable<T>>, receive: (value: T) => void, unavailable: () => void, last: T | undefined) {
    try {
      for await (const value of await open()) {
        if (abort.signal.aborted) return;
        // These passes run once per host epoch, so replay cannot invalidate a known final result.
        if (!isFinal(last?.state)) { last = value; receive(value); }
      }
      if (!abort.signal.aborted && !isFinal(last?.state)) unavailable();
    } catch {
      // The host pass is single-shot: a later transport failure cannot invalidate an already-final outcome.
      if (!abort.signal.aborted && !isFinal(last?.state)) unavailable();
    }
  }
  void follow(() => api.watchMaintenance({ expectedEpoch: epoch }, { signal: abort.signal }),
    scratchpad => publish({ scratchpad }), () => publish({ scratchpad: {
      state: "unavailable", processedFiles: "0", processedDirectories: "0", removedBytes: "0", removedFiles: "0", removedDirectories: "0", skippedEntries: "0", reasons: [], startedAt: null, completedAt: null,
    } }), initial.scratchpad);
  void follow(() => api.watchRetention({ expectedEpoch: epoch }, { signal: abort.signal }),
    retention => publish({ retention }), () => publish({ retention: {
      state: "unavailable", examined: 0, deleted: 0, skipped: 0, reason: null, total: 0, freedBytes: "0",
    } }), initial.retention);
  return () => abort.abort();
}

function isFinal(state: string | undefined): boolean {
  return state === "completed" || state === "partial" || state === "skipped" || state === "canceled" || state === "failed";
}

/**
 * What a session cleanup has done so far: sessions checked out of all, sessions removed and space freed. Nothing
 * before the pass has listed its sessions, or when it never did (skipped, off): a long pass is never silent.
 */
export function retentionProgress(locale: string, value: { examined: number; total?: number; deleted: number; freedBytes?: string }): string | undefined {
  if (!value.total || !Number.isFinite(value.total) || value.total <= 0) return undefined;
  const count = (amount: number) => new Intl.NumberFormat(formatLocale(locale)).format(Number.isFinite(amount) ? Math.max(0, Math.floor(amount)) : 0);
  return translate(locale, "{examined} of {total} sessions checked, {deleted} removed, {size} freed.", {
    examined: count(value.examined), total: count(value.total), deleted: count(value.deleted),
    size: storageSize(storageBytes(value.freedBytes ?? "0"), locale),
  });
}

/** Disconnects stop observation, not maintenance: keep final results and mark unfinished work unavailable. */
export function disconnectedMaintenance(value: MaintenanceState): MaintenanceState {
  return {
    scratchpad: value.scratchpad && !isFinal(value.scratchpad.state) ? { ...value.scratchpad, state: "unavailable" } : value.scratchpad,
    retention: value.retention && !isFinal(value.retention.state) ? { ...value.retention, state: "unavailable" } : value.retention,
  };
}

export function scratchpadReason(reasons: readonly string[]): MessageKey | undefined {
  if (reasons.includes("invalid-configuration")) return "Check the storage configuration.";
  if (reasons.includes("disabled")) return "Scratchpad cleanup is off.";
  if (reasons.includes("canceled")) return "Scratchpad cleanup was canceled.";
  if (reasons.includes("platform-path-safety-unavailable")) return "Scratchpad cleanup does not run on this system.";
  if (reasons.length) return "Some scratchpad items were kept.";
  return undefined;
}
