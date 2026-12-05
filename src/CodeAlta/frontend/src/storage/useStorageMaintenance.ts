import { useEffect, useRef, useState } from "react";
import { translate, type Locale } from "../localization";
import { disconnectedMaintenance, followMaintenance, scratchpadReason, type MaintenanceApi, type MaintenanceState } from "./maintenance";

/**
 * App owns the subscription: navigating away from Settings must not lose maintenance outcomes.
 * Cleanup progress and outcomes are shown in Settings › Storage, without startup toasts.
 */
export function useStorageMaintenance(api: MaintenanceApi, epoch: string | null, locale: Locale, available = true) {
  const [snapshot, setSnapshot] = useState<{ epoch: string; value: MaintenanceState }>();
  const latest = useRef(snapshot);
  useEffect(() => {
    if (latest.current?.epoch !== epoch) { latest.current = undefined; setSnapshot(undefined); }
    if (!epoch) return;
    const previous: MaintenanceState = latest.current?.value ?? {};
    const publish = (value: MaintenanceState) => {
      latest.current = { epoch, value };
      setSnapshot(latest.current);
    };
    if (!available) { publish(disconnectedMaintenance(previous)); return; }
    return followMaintenance(api, epoch, publish, previous);
  }, [api, epoch, available]);
  const value = snapshot?.epoch === epoch ? snapshot.value : undefined;
  const scratchpad = value?.scratchpad;
  const reason = scratchpad ? scratchpadReason(scratchpad.reasons) : undefined;
  const state = scratchpad?.state;
  const summaryState = state === "running" || state === "completed" || state === "skipped" || state === "partial" || state === "canceled"
    ? state : "unavailable";
  const maintenance = scratchpad && state !== "notstarted" && state !== "not_started" ? {
    state: summaryState,
    processedFiles: scratchpad.processedFiles,
    processedDirectories: scratchpad.processedDirectories,
    reasons: reason && state !== "canceled" ? [translate(locale, reason)] : [],
  } as const : undefined;
  return { maintenance, retention: value?.retention?.state === "not_started" ? undefined : value?.retention };
}
