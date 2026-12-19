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

/**
 * Shared per-(epoch, provider) store for pending plugin-provider updates and in-flight updates/probes, so multiple
 * composers share one details check and stay in sync while an update runs.
 */
export function createProviderUpdateStore(api: ProviderUpdateApi = defaultApi, now: () => number = Date.now) {
  const states = new Map<string, ProviderUpdateState>();
  const checked = new Map<string, number>();
  const checking = new Map<string, Promise<void>>();
  const listeners = new Set<() => void>();

  const emit = () => {
    for (const listener of listeners) listener();
  };

  const getByKey = (key: string): ProviderUpdateState => states.get(key) ?? emptyProviderUpdate;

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
    const existing = checking.get(key);
    if (existing) return existing;
    const checkedAt = checked.get(key);
    if (!force && checkedAt !== undefined && (checkedAt === Infinity || now() - checkedAt < checkTtlMs)) {
      return Promise.resolve();
    }
    const work = api.details({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30_000 })
      .then(reply => {
        if (getByKey(key).phase !== "idle") return;
        if (reply.status === "ok" || reply.status === "read_failed") {
          checked.set(key, now());
          setByKey(key, { ...getByKey(key), version: reply.update?.trim() || null });
        } else {
          checked.set(key, Infinity);
          setByKey(key, { ...getByKey(key), version: null });
        }
      }, () => {
        // Retry after backoff instead of hammering on every render or focus change.
        checked.set(key, now() - checkTtlMs + errorBackoffMs);
      })
      .finally(() => {
        if (checking.get(key) === work) checking.delete(key);
      });
    checking.set(key, work);
    return work;
  }

  function markUpdated(epoch: string, providerKey: string) {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    checked.delete(key);
    const current = getByKey(key);
    if (current.phase === "idle") {
      setByKey(key, { ...current, version: null, error: null });
    }
  }

  async function startUpdate(epoch: string, providerKey: string, onProbed?: (providerKey: string) => Promise<void> | void): Promise<void> {
    if (!epoch || !providerKey) return;
    const key = keyOf(epoch, providerKey);
    const initial = getByKey(key);
    if (initial.phase !== "idle" || !initial.version) return;
    setByKey(key, { ...initial, phase: "updating", message: null, received: null, total: null, error: null });
    try {
      const events = await api.update({ expectedEpoch: epoch, key: providerKey }, { timeoutMilliseconds: 900_000 });
      let outcome: "none" | "done" | "failed" = "none";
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
          if (event.status === "apply_failed") {
            outcome = "failed";
            checked.delete(key);
            setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error: event.message ?? event.status });
          } else {
            outcome = "done";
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
          outcome = "failed";
          setByKey(key, {
            ...getByKey(key),
            phase: "idle",
            message: null,
            received: null,
            total: null,
            error: event.message ?? event.status ?? "failed",
          });
          break;
        }
      }
      if (outcome === "none") {
        setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error: "failed" });
      }
    } catch {
      setByKey(key, { ...getByKey(key), phase: "idle", message: null, received: null, total: null, error: "failed" });
    }
  }

  return { get, subscribe, check, markUpdated, startUpdate };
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
  const handled = useRef<Readonly<{ key: string; revision: number }> | null>(null);

  useEffect(() => {
    if (!active) return;
    void store.check(epoch, providerKey);
  }, [active, epoch, providerKey, store]);

  // Refresh models when another composer finished updating and probing this same provider.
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
      if (handled.current?.key === expectedKey) {
        handled.current = { key: expectedKey, revision: expectedRevision + 1 };
      }
      await onProbedRef.current?.(probedProvider);
    });
  };

  return { ...state, onUpdate };
}
