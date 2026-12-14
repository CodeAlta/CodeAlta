import { useEffect, useRef, useSyncExternalStore } from "react";
import { createSessionDisplayStore } from "./sessionDisplay";
import type { SessionDisplayText, SessionDisplayToolActivity } from "#neoastra";
import type { createMutationCapability } from "./sessionOperations";
import { TimelineMessage } from "./TimelineMessage";
import { liveTextItem, liveToolItem } from "./liveTimeline";
import { useShellLanguage } from "./shellLanguage";

const transientDisplayErrors = new Set(["transport_failed", "ended_without_close", "capacity", "observation_failed"]);
const maxAutoReconnects = 4;

export function LiveSessionPanel({ store, hostEpoch, sessionId, capability, observing = true }: {
  store: ReturnType<typeof createSessionDisplayStore>; hostEpoch: string; sessionId: string;
  capability: ReturnType<typeof createMutationCapability>;
  observing?: boolean;
}) {
  const { t } = useShellLanguage();
  const observed = useSyncExternalStore(store.subscribe, store.getSnapshot);
  const canMutate = useSyncExternalStore(capability.subscribe, capability.canMutate);
  const scope = useRef<{ hostEpoch: string; sessionId: string; selection: ReturnType<typeof store.select> } | null>(null);
  const reconnect = useRef<{ key: string; attempts: number }>({ key: "", attempts: 0 });
  useEffect(() => {
    if (!observing) return;
    const owned = { hostEpoch, sessionId, selection: store.select(hostEpoch, sessionId, capability.observe) };
    scope.current = owned;
    return () => { owned.selection.detach(); if (scope.current === owned) scope.current = null; };
  }, [store, hostEpoch, sessionId, capability, observing]);
  // Never flash the previous selection during the render preceding effect cleanup/admission.
  const state = observed.hostEpoch === hostEpoch && observed.sessionId === sessionId ? observed : null;
  const snapshot = state?.snapshot;
  useEffect(() => {
    const key = `${hostEpoch}\n${sessionId}`;
    if (reconnect.current.key !== key) reconnect.current = { key, attempts: 0 };
    if (state?.kind === "connected") { reconnect.current.attempts = 0; return; }
    if (!observing || !canMutate || !state || state.cleanupBlocked || state.kind !== "error"
      || !state.code || !transientDisplayErrors.has(state.code) || reconnect.current.attempts >= maxAutoReconnects) return;
    const delay = 1000 * (1 << reconnect.current.attempts);
    const timer = globalThis.window.setTimeout(() => {
      const owned = scope.current;
      if (!owned || owned.hostEpoch !== hostEpoch || owned.sessionId !== sessionId
        || !capability.canMutate() || store.getSnapshot().cleanupBlocked) return;
      reconnect.current.attempts++;
      owned.selection = store.select(hostEpoch, sessionId, capability.observe);
    }, delay);
    return () => globalThis.window.clearTimeout(timer);
  }, [observing, canMutate, state?.kind, state?.code, state?.cleanupBlocked, hostEpoch, sessionId, capability, store]);
  // Keep the observation owner mounted, but don't put runtime diagnostics into
  // the conversation. The composer presents current run activity instead.
  if (!state || (state.kind !== "error" && !state.code && !state.cleanupBlocked
    && state.kind !== "closed" && !snapshot?.isClosed)) return null;
  return <section className="live-indicator" aria-label={t("Selected session live status")}>
    {(state.kind === "error" || state.kind === "closed" || snapshot?.isClosed || state.code || state.cleanupBlocked) && <button type="button" disabled={!canMutate || state.code === "stale_epoch" || state.cleanupBlocked} onClick={() => {
      const owned = scope.current;
      if (!owned || owned.hostEpoch !== hostEpoch || owned.sessionId !== sessionId || !capability.canMutate() || store.getSnapshot().cleanupBlocked) return;
      owned.selection = store.select(hostEpoch, sessionId, capability.observe);
    }}>{t("Reconnect live activity")}</button>}
  </section>;
}

export function LiveToolMessage({ row }: { row: SessionDisplayToolActivity }) {
  return <TimelineMessage item={liveToolItem(row)} toolTile />;
}

export function LiveTextMessage({ row }: { row: SessionDisplayText }) {
  const item = liveTextItem(row);
  return item ? <TimelineMessage item={item} /> : null;
}
