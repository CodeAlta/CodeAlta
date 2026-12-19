import { useEffect, useLayoutEffect, useSyncExternalStore } from "react";
import { globalConfig, modelCatalog, type GlobalConfigPluginProviderDetailsResponse } from "#neoastra";
import type { MessageKey } from "../localization";
import { downloadSize } from "./pluginProviderForm";

export type ProviderUpdatePhase = "idle" | "updating" | "probing";

export type ProviderUpdateState = Readonly<{
  /** The newer version offered by the provider's catalog, or null when up to date or unknown. */
  version: string | null;
  /** Current phase of an update started from a composer or Settings. */
  phase: ProviderUpdatePhase;
  /** Latest progress message from the update stream. */
  message: string | null;
  /** Bytes downloaded so far during the update, or null. */
  received: number | null;
  /** Total bytes to download during the update, or null when unknown. */
  total: number | null;
  /** Error text from the last failed update attempt, or null. */
  error: string | null;
  /** Incremented after probing so Settings reads the new command. */
  probeRevision: number;
}>;

export type ProviderUpdateApi = Readonly<{
  details: typeof globalConfig.pluginProviderDetails;
  update: typeof globalConfig.updatePluginProvider;
  revalidate: typeof modelCatalog.revalidate;
}>;

export const emptyProviderUpdate: ProviderUpdateState = Object.freeze({
  version: null,
  phase: "idle",
  message: null,
  received: null,
  total: null,
  error: null,
  probeRevision: 0,
});

const defaultApi: ProviderUpdateApi = {
  details: (request, options) => globalConfig.pluginProviderDetails(request, options),
  update: (request, options) => globalConfig.updatePluginProvider(request, options),
  revalidate: (request, options) => modelCatalog.revalidate(request, options),
};

const checkTtlMs = 30 * 60 * 1000;
const errorBackoffMs = 5 * 60 * 1000;

const keyOf = (epoch: string, providerKey: string) => `${epoch}\n${providerKey.toLowerCase()}`;

export function providerUpdateProgressText(
  state: Pick<ProviderUpdateState, "message" | "received" | "total">,
  t: (key: MessageKey, parameters?: Readonly<Record<string, string>>) => string,
): string {
  const size = state.total && state.total > 0
    ? t("{received} of {total}", { received: downloadSize(state.received), total: downloadSize(state.total) })
    : "";
  if (state.message && size) return `${state.message} — ${size}`;
  return state.message || size || t("Updating…");
}

export type ProviderUpdateOutcome =
  | Readonly<{ status: "ok" }>
  | Readonly<{ status: "failed"; error: string; configurationChanged?: boolean }>
  | Readonly<{ status: "skipped" }>;

export type ProviderUpdateStore = ReturnType<typeof createProviderUpdateStore>;

/**
 * Shared per-(epoch, provider) store for pending plugin-provider updates and in-flight updates/probes, so multiple
 * composers and Settings share one details check and stay in sync while an update runs.
 */
export function createProviderUpdateStore(api: ProviderUpdateApi = defaultApi, now: () => number = Date.now) {
  const states = new Map<string, ProviderUpdateState>();
  const checkAfter = new Map<string, number>();
  const checking = new Map<string, Promise<void>>();
  const checkGeneration = new Map<string, number>();
  const listeners = new Set<() => void>();
  const reloaders = new Set<{ key: string; reload: () => void | Promise<void> }>();
  let revision = 0;

  function onProbed(epoch: string, providerKey: string, reload: () => void | Promise<void>) {
    const entry = { key: keyOf(epoch, providerKey), reload };
    reloaders.add(entry);
    return () => { reloaders.delete(entry); };
  }

  const emit = () => {
    revision++;
    for (const listener of listeners) listener();
  };

  const getRevision = () => revision;

  const getByKey = (key: string): ProviderUpdateState => states.get(key) ?? emptyProviderUpdate;

  const bumpCheck = (key: string) => {
    const next = (checkGeneration.get(key) ?? 0) + 1;
    checkGeneration.set(key, next);
    checking.delete(key);
    return next;
  };

  const setByKey = (key: string, next: ProviderUpdateState) => {
    const previous = getByKey(key);
    if (previous.version === next.version
      && previous.phase === next.phase
      && previous.message === next.message
      && previous.received === next.received
      && previous.total === next.total
      && previous.error === next.error
      && previous.probeRevision === next.probeRevision) {
      return;
    }
    states.set(key, next);
    emit();
  };

  function get(epoch: string | null | undefined, providerKey: string | null | undefined): ProviderUpdateState {
    if (!epoch || !providerKey) return emptyProviderUpdate;
    return getByKey(keyOf(epoch, providerKey));
  }

  function subscribe(listener: () => void): () => void {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  }

  function applyDetails(key: string, reply: Pick<GlobalConfigPluginProviderDetailsResponse, "status" | "update">) {
    const version = reply.status === "not_found" ? null : reply.update?.trim() || null;
    const valid = reply.status === "ok" || reply.status === "read_failed" && !!version;
    // not_found also covers a temporarily unreadable configuration, and a provider can be added back.
    checkAfter.set(key, now() + (valid ? checkTtlMs : errorBackoffMs));
    if (!valid && reply.status !== "not_found") return;
    const current = getByKey(key);
    setByKey(key, { ...current, version, error: version === current.version ? current.error : null });
  }

  function check(epoch: string, providerKey: string, force = false): Promise<void> {
    if (!epoch || !providerKey) return Promise.resolve();
    const key = keyOf(epoch, providerKey);
    if (getByKey(key).phase !== "idle") return Promise.resolve();
    if (!force) {
      const existing = checking.get(key);
      if (existing) return existing;
      const retryAt = checkAfter.get(key);
      if (retryAt !== undefined && now() < retryAt) return Promise.resolve();
    }
    const generation = force ? bumpCheck(key) : (checkGeneration.get(key) ?? 0);
    const work = api.details({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30_000 })
      .then(reply => {
        if ((checkGeneration.get(key) ?? 0) !== generation || getByKey(key).phase !== "idle") return;
        applyDetails(key, reply);
      }, () => {
        if ((checkGeneration.get(key) ?? 0) !== generation) return;
        // Retry after backoff instead of hammering on every render or focus change.
        checkAfter.set(key, now() + errorBackoffMs);
      })
      .finally(() => {
        if (checking.get(key) === work) checking.delete(key);
      });
    checking.set(key, work);
    return work;
  }

  /** Shares a fresh details reading (e.g. from Settings) so composers stay in sync without an extra check. */
  function observeDetails(epoch: string, providerKey: string, reply: Pick<GlobalConfigPluginProviderDetailsResponse, "status" | "update">) {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    if (getByKey(key).phase !== "idle") return;
    bumpCheck(key);
    applyDetails(key, reply);
  }

  function markUpdated(epoch: string, providerKey: string) {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    bumpCheck(key);
    checkAfter.delete(key);
    const current = getByKey(key);
    if (current.phase === "idle") {
      setByKey(key, { ...current, version: null, error: null });
    }
  }

  // All plugin installs write the same configuration. Hold the reservation through the probe, including
  // gaps between batch items, so a different composer or panel cannot start a competing update.
  const updating = new Set<string>();
  const isBusy = (epoch: string) => updating.has(epoch);
  const changes = new Set<(epoch: string, keys: readonly string[]) => void>();
  function onChanged(listener: (epoch: string, keys: readonly string[]) => void) {
    changes.add(listener);
    return () => { changes.delete(listener); };
  }

  function beginUpdates(epoch: string) {
    if (!epoch || isBusy(epoch)) return null;
    updating.add(epoch);
    emit();
    const changed: string[] = [];
    return {
      update: async (providerKey: string, recheck = false, shouldContinue = () => true): Promise<ProviderUpdateOutcome> => {
        const outcome = await performUpdate(epoch, providerKey, recheck, shouldContinue);
        // apply_failed means the configuration was written even though it could not be applied.
        if (outcome.status === "ok" || outcome.status === "failed" && outcome.configurationChanged) changed.push(providerKey);
        return outcome;
      },
      release: () => {
        updating.delete(epoch);
        emit();
        if (changed.length) for (const listener of changes) listener(epoch, changed);
      },
    };
  }

  async function startUpdate(epoch: string, providerKey: string): Promise<ProviderUpdateOutcome> {
    const run = beginUpdates(epoch);
    if (!run) return { status: "skipped" };
    try { return await run.update(providerKey); }
    finally { run.release(); }
  }

  async function probe(epoch: string, providerKey: string, key: string) {
    checkAfter.delete(key);
    setByKey(key, { ...getByKey(key), version: null, phase: "probing", message: null, received: null, total: null, error: null });
    try {
      await api.revalidate({ expectedEpoch: epoch, providerId: providerKey, maxAgeSeconds: 0 }, { timeoutMilliseconds: 60_000 });
    } catch {
      // Refresh choices anyway so the dropdown reflects whatever state the host observed.
    }
    // Keep every picker disabled through its own model read, even when Settings started the update.
    // A failed read in one pane must not end the others' probing early.
    await Promise.allSettled([...reloaders].filter(entry => entry.key === key).map(async entry => entry.reload()));
    const after = getByKey(key);
    setByKey(key, {
      ...after,
      version: null,
      phase: "idle",
      message: null,
      received: null,
      total: null,
      error: null,
      probeRevision: after.probeRevision + 1,
    });
  }

  async function performUpdate(epoch: string, providerKey: string, recheck: boolean, shouldContinue: () => boolean): Promise<ProviderUpdateOutcome> {
    if (!providerKey) return { status: "skipped" };
    const key = keyOf(epoch, providerKey);
    if (recheck) {
      // A shared binary may already be current, but another account may still need a config write.
      // Only a successful details response with no offer proves the update was satisfied.
      bumpCheck(key);
      const reply = await api.details({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30_000 }).catch(() => null);
      if (!shouldContinue()) return { status: "skipped" };
      if (reply) applyDetails(key, reply);
      if (!reply || reply.status !== "ok" && !(reply.status === "read_failed" && reply.update?.trim())) {
        const error = reply?.detail ?? reply?.status ?? "failed";
        setByKey(key, { ...getByKey(key), error });
        return { status: "failed", error };
      }
      if (!reply.update?.trim()) {
        await probe(epoch, providerKey, key);
        return { status: "ok" };
      }
    }
    const initial = getByKey(key);
    if (initial.phase !== "idle" || !initial.version) return { status: "skipped" };
    bumpCheck(key);
    setByKey(key, { ...initial, phase: "updating", message: null, received: null, total: null, error: null });
    try {
      const events = await api.update({ expectedEpoch: epoch, key: providerKey }, { timeoutMilliseconds: 900_000 });
      let outcome: ProviderUpdateOutcome | null = null;
      for await (const event of events) {
        if (event.state === "progress") {
          const current = getByKey(key);
          setByKey(key, {
            ...current,
            message: event.message ?? null,
            received: event.received ?? null,
            total: event.total ?? null,
          });
        } else if (event.state === "done") {
          if (event.status && event.status !== "ok") {
            const error = event.message ?? event.status;
            const configurationChanged = event.status === "apply_failed";
            outcome = { status: "failed", error, configurationChanged };
            checkAfter.delete(key);
            const current = getByKey(key);
            setByKey(key, { ...current, phase: "idle", message: null, received: null, total: null, error,
              probeRevision: configurationChanged ? current.probeRevision + 1 : current.probeRevision });
            if (configurationChanged) void check(epoch, providerKey, true);
          } else {
            outcome = { status: "ok" };
            await probe(epoch, providerKey, key);
            void check(epoch, providerKey, true);
          }
          break;
        } else {
          const error = event.message ?? event.status ?? "failed";
          outcome = { status: "failed", error };
          setByKey(key, {
            ...getByKey(key),
            phase: "idle",
            message: null,
            received: null,
            total: null,
            error,
          });
          break;
        }
      }
      if (!outcome) {
        setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error: "failed" });
        return { status: "failed", error: "failed" };
      }
      return outcome;
    } catch {
      setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error: "failed" });
      return { status: "failed", error: "failed" };
    }
  }

  return { get, getRevision, subscribe, onProbed, onChanged, check, observeDetails, markUpdated, startUpdate, beginUpdates, isBusy };
}

export const providerUpdates = createProviderUpdateStore();

/**
 * Watches pending and in-progress updates for one provider in a composer. Only checks when `enabled` is true
 * (a local plugin provider whose plugin exposes a catalog).
 */
export function useProviderUpdate(
  epoch: string | null | undefined,
  providerKey: string | null | undefined,
  enabled: boolean,
  onProbed?: (providerKey: string) => Promise<void> | void,
  store = providerUpdates,
): ProviderUpdateState & Readonly<{ onUpdate: () => void; updateBlocked: boolean }> {
  const active = enabled && !!epoch && !!providerKey;
  const state = useSyncExternalStore(
    store.subscribe,
    () => (active ? store.get(epoch, providerKey) : emptyProviderUpdate),
    () => emptyProviderUpdate,
  );
  // Only committed, mounted composers of the probed host and provider participate in a reload.
  useLayoutEffect(() => {
    if (active && onProbed) return store.onProbed(epoch, providerKey, () => onProbed(providerKey));
  }, [active, epoch, providerKey, store, onProbed]);

  useEffect(() => {
    if (!active) return;
    void store.check(epoch, providerKey);
  }, [active, epoch, providerKey, store]);

  const onUpdate = () => {
    if (active) void store.startUpdate(epoch, providerKey);
  };

  const updateBlocked = useSyncExternalStore(store.subscribe, () => active && store.isBusy(epoch), () => false);
  return { ...state, onUpdate, updateBlocked };
}
