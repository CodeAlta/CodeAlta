import { useEffect, useRef, useSyncExternalStore } from "react";
import { globalConfig, modelCatalog } from "#neoastra";
import type { MessageKey } from "../localization";
import { downloadSize } from "./pluginProviderForm";

export type ProviderUpdatePhase = "idle" | "updating" | "probing";

export type ProviderUpdateState = Readonly<{
  /** The newer version offered by the provider's catalog, or null when up to date or unknown. */
  version: string | null;
  /** Current phase of an update started from the composer. */
  phase: ProviderUpdatePhase;
  /** Latest progress message from the update stream. */
  message: string | null;
  /** Bytes downloaded so far during the update, or null. */
  received: number | null;
  /** Total bytes to download during the update, or null when unknown. */
  total: number | null;
  /** Error text from the last failed update attempt, or null. */
  error: string | null;
  /** Incremented after an update finishes probing so other mounted composers refresh their models. */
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
  | Readonly<{ status: "failed"; error: string }>
  | Readonly<{ status: "skipped" }>;

export type ProviderUpdateStore = ReturnType<typeof createProviderUpdateStore>;

/**
 * Shared per-(epoch, provider) store for pending plugin-provider updates and in-flight updates/probes, so multiple
 * composers and Settings share one details check and stay in sync while an update runs.
 */
export function createProviderUpdateStore(api: ProviderUpdateApi = defaultApi, now: () => number = Date.now) {
  const states = new Map<string, ProviderUpdateState>();
  const checked = new Map<string, number>();
  const checking = new Map<string, Promise<void>>();
  const checkGeneration = new Map<string, number>();
  const listeners = new Set<() => void>();

  const emit = () => {
    for (const listener of listeners) listener();
  };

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

  function check(epoch: string, providerKey: string, force = false): Promise<void> {
    if (!epoch || !providerKey) return Promise.resolve();
    const key = keyOf(epoch, providerKey);
    if (getByKey(key).phase !== "idle") return Promise.resolve();
    if (!force) {
      const existing = checking.get(key);
      if (existing) return existing;
      const checkedAt = checked.get(key);
      if (checkedAt !== undefined && (checkedAt === Infinity || now() - checkedAt < checkTtlMs)) {
        return Promise.resolve();
      }
    }
    const generation = force ? bumpCheck(key) : (checkGeneration.get(key) ?? 0);
    const work = api.details({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30_000 })
      .then(reply => {
        if ((checkGeneration.get(key) ?? 0) !== generation || getByKey(key).phase !== "idle") return;
        const version = reply.update?.trim() || null;
        if (reply.status === "ok") {
          checked.set(key, now());
          setByKey(key, { ...getByKey(key), version });
        } else if (reply.status === "read_failed") {
          if (version) {
            checked.set(key, now());
            setByKey(key, { ...getByKey(key), version });
          } else {
            checked.set(key, now() - checkTtlMs + errorBackoffMs);
          }
        } else if (reply.status === "not_found") {
          checked.set(key, Infinity);
          setByKey(key, { ...getByKey(key), version: null });
        } else {
          checked.set(key, now() - checkTtlMs + errorBackoffMs);
        }
      }, () => {
        if ((checkGeneration.get(key) ?? 0) !== generation) return;
        // Retry after backoff instead of hammering on every render or focus change.
        checked.set(key, now() - checkTtlMs + errorBackoffMs);
      })
      .finally(() => {
        if (checking.get(key) === work) checking.delete(key);
      });
    checking.set(key, work);
    return work;
  }

  /** Shares a fresh details reading (e.g. from Settings) so composers stay in sync without an extra check. */
  function observeDetails(epoch: string, providerKey: string, update: string | null | undefined) {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    bumpCheck(key);
    checked.set(key, now());
    const current = getByKey(key);
    if (current.phase === "idle") {
      setByKey(key, { ...current, version: update?.trim() || null });
    }
  }

  function markUpdated(epoch: string, providerKey: string) {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    bumpCheck(key);
    checked.delete(key);
    const current = getByKey(key);
    if (current.phase === "idle") {
      setByKey(key, { ...current, version: null, error: null });
    }
  }

  async function startUpdate(epoch: string, providerKey: string, onProbed?: (providerKey: string) => Promise<void> | void): Promise<ProviderUpdateOutcome> {
    if (!epoch || !providerKey) return { status: "skipped" };
    const key = keyOf(epoch, providerKey);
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
            outcome = { status: "failed", error };
            checked.delete(key);
            setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error });
          } else {
            outcome = { status: "ok" };
            checked.delete(key);
            setByKey(key, { ...getByKey(key), version: null, phase: "probing", message: null, received: null, total: null, error: null });
            try {
              await api.revalidate({ expectedEpoch: epoch, providerId: providerKey, maxAgeSeconds: 0 }, { timeoutMilliseconds: 60_000 });
            } catch {
              // Refresh choices anyway so the dropdown reflects whatever state the host observed.
            }
            try {
              await onProbed?.(providerKey);
            } catch {
              // Leave the error unshown here; reopening or refreshing the model list retries.
            }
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

  return { get, subscribe, check, observeDetails, markUpdated, startUpdate };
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
): ProviderUpdateState & Readonly<{ onUpdate: () => void }> {
  const active = enabled && !!epoch && !!providerKey;
  const key = active ? keyOf(epoch, providerKey) : "";
  const state = useSyncExternalStore(
    store.subscribe,
    () => (active ? store.get(epoch, providerKey) : emptyProviderUpdate),
    () => emptyProviderUpdate,
  );
  const onProbedRef = useRef(onProbed);
  onProbedRef.current = onProbed;
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);
  const handled = useRef<Readonly<{ key: string; revision: number }> | null>(null);

  useEffect(() => {
    if (!active) return;
    void store.check(epoch, providerKey);
  }, [active, epoch, providerKey, store]);

  // Refresh models when another composer or Settings finished updating and probing this same provider.
  useEffect(() => {
    if (!active) {
      handled.current = null;
      return;
    }
    if (!handled.current || handled.current.key !== key) {
      handled.current = { key, revision: state.probeRevision };
      return;
    }
    if (state.probeRevision === handled.current.revision) return;
    handled.current = { key, revision: state.probeRevision };
    void onProbedRef.current?.(providerKey);
  }, [active, key, providerKey, state.probeRevision]);

  const onUpdate = () => {
    if (!active) return;
    const expectedKey = key;
    const expectedRevision = store.get(epoch, providerKey).probeRevision;
    void store.startUpdate(epoch, providerKey, async probedProvider => {
      if (!alive.current) return;
      if (handled.current?.key === expectedKey) {
        handled.current = { key: expectedKey, revision: expectedRevision + 1 };
      }
      await onProbedRef.current?.(probedProvider);
    });
  };

  return { ...state, onUpdate };
}
