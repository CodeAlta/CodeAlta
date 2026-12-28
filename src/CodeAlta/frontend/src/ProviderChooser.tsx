import { useLayoutEffect, useRef, useState } from "react";
import { sessionOperations, type SessionProviderChoices } from "#neoastra";
import { ComposerProviderPicker } from "./ComposerProviderPicker";
import { useShellLanguage } from "./shellLanguage";
import { modalDialogOpen } from "./modalDialogs";

/** What keeps a session on its provider, for the refusals the user can do something about; null for the others. */
export function providerSelectionMessage(status: string) {
  switch (status) {
    case "queue_pending": return "A prompt is queued in this session. Send or remove it, then change the provider." as const;
    case "turn_unfinished": return "A turn of this session has not ended. Wait until it ends, then change the provider." as const;
    case "stale_runtime":
    case "stale_attachment":
    case "stale_selection": return "This session changed. Reopen the provider list and choose again." as const;
    case "unsupported": return "This machine runs an older version of CodeAlta that cannot change a session's provider. Update it, then try again." as const;
    case "machine_offline": return "The machine is offline. Wait until it connects again, then change the provider." as const;
    case "forbidden": return "This computer cannot change the provider on this machine." as const;
    case "policy_refused": return "The policy of the organization does not allow this provider." as const;
    case "fleet_stopped": return "The work of the fleet is stopped on this machine." as const;
    default: return null;
  }
}

export function providerChoiceStatus(value: SessionProviderChoices, epoch: string, sessionId: string, providerKey: string): string | null {
  if (value.epoch !== epoch || value.sessionId !== sessionId) return "stale_selection";
  if (value.status !== "ok") return value.status;
  return value.providerKey === providerKey && value.runtimeInstanceId && value.revision && value.providers.length <= 32 ? null : "stale_selection";
}

export function ProviderChooser({ epoch, sessionId, machineId = null, providerKey, providerName = null, machineProvider = false, disabled, current, onSelected, onBusyChange }: {
  epoch: string; sessionId: string; machineId?: string | null; providerKey: string; providerName?: string | null; machineProvider?: boolean; disabled: boolean;
  current: () => boolean; onSelected: () => Promise<void>;
  /** Reports an admitted switch so a hosting popover can stay mounted until it settles. */
  onBusyChange?: (busy: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [busy, setBusy] = useState(false);
  useLayoutEffect(() => { onBusyChange?.(busy); return () => { if (busy) onBusyChange?.(false); }; }, [busy]);
  const [choices, setChoices] = useState<SessionProviderChoices | null>(null);
  const [status, setStatus] = useState<string | null>(null);
  const scope = useRef<AbortController | null>(null), submitting = useRef(false);
  const latest = useRef({ current, disabled, epoch, sessionId, providerKey }); latest.current = { current, disabled, epoch, sessionId, providerKey };
  const valid = (controller: AbortController) => scope.current === controller && !controller.signal.aborted
    && latest.current.epoch === epoch && latest.current.sessionId === sessionId && latest.current.providerKey === providerKey
    && !latest.current.disabled && latest.current.current();
  const admitted = (controller: AbortController) => scope.current === controller && !controller.signal.aborted
    && latest.current.epoch === epoch && latest.current.sessionId === sessionId && latest.current.current();
  async function load() {
    if (disabled || !current() || submitting.current) return;
    scope.current?.abort();
    const controller = new AbortController(); scope.current = controller;
    setChoices(null); setStatus(null);
    try {
      const value = await sessionOperations.providerChoices({ expectedEpoch: epoch, sessionId, machineId }, { signal: controller.signal });
      if (!valid(controller)) return;
      const error = providerChoiceStatus(value, epoch, sessionId, providerKey);
      if (!error) { setChoices(value); return; }
      setStatus(error);
      if (machineProvider && value.status === "ok" && value.epoch === epoch && value.sessionId === sessionId
        && value.providerKey !== providerKey) await onSelected();
    } catch { if (valid(controller)) setStatus("unavailable"); }
  }
  useLayoutEffect(() => {
    submitting.current = false; setBusy(false); setChoices(null); setStatus(null);
    return () => { scope.current?.abort(); scope.current = null; };
  }, [epoch, sessionId, machineId, providerKey]);
  useLayoutEffect(() => {
    // A host transition can disable idle controls while an admitted selection
    // settles. Keep its completion owner, but never admit another mutation.
    if (submitting.current) return;
    scope.current?.abort(); scope.current = null; setChoices(null);
    if (!disabled) void load();
  }, [epoch, sessionId, machineId, providerKey, disabled]);
  async function select(provider: string) {
    const controller = scope.current;
    if (!controller || !valid(controller) || submitting.current || !choices || provider === providerKey
      || choices.providerKey !== providerKey || !choices.providers.some(value => value.id === provider)
      || modalDialogOpen()) return;
    submitting.current = true; setBusy(true); setStatus(null); setChoices(null);
    try {
      const result = await sessionOperations.selectProvider({ expectedEpoch: epoch, sessionId, machineId, providerKey: provider,
        expectedProviderKey: choices.providerKey!, runtimeInstanceId: choices.runtimeInstanceId!,
        attachmentGeneration: choices.attachmentGeneration, revision: choices.revision! }, { signal: controller.signal });
      if (!admitted(controller)) return;
      if (result.epoch !== epoch || result.sessionId !== sessionId) { setStatus("stale_selection"); return; }
      if (result.status !== "ok") setStatus(result.status);
      if (result.status === "ok" || result.status === "selected_cleanup_required") await onSelected();
      else if (machineProvider && ["stale_runtime", "stale_attachment", "stale_selection", "selection_unconfirmed"].includes(result.status)) {
        // Another client may have switched it. Keep the original refusal if the listing has not changed.
        try { await onSelected(); } catch { /* Reopening the list retries the read. */ }
      }
    } catch { if (admitted(controller)) { setStatus("selection_unconfirmed"); setChoices(null); } }
    finally { if (scope.current === controller) { submitting.current = false; setBusy(false); } }
  }
  const refusal = status ? providerSelectionMessage(status) : null;
  return <span className="provider-chooser">
    {/* A provider the session can no longer use (removed, turned off, out of its space) is named, and any other can be chosen. */}
    <ComposerProviderPicker id={`composer-provider-${sessionId}`} value={providerKey} providers={choices?.providers ?? []} disabled={disabled || busy || status === "unsupported"}
      loading={!choices && !status} machineProvider={machineProvider} currentName={providerName} unlisted={t("Unavailable")}
      title={t("History and draft are kept. The provider connects on your next Send.")}
      onOpen={() => { if (!choices && !busy) void load(); }} onChange={provider => void select(provider)} />
    {busy && <span role="status">{t("Switching provider…")}</span>}
    {status && <span role="alert">{refusal ? t(refusal) : t("Provider selection unavailable ({status}).", { status })}</span>}
  </span>;
}
