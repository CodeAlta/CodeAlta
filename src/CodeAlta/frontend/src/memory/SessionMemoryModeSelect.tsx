import { useEffect, useState } from "react";
import { Button, HTMLSelect, PopoverNext } from "@blueprintjs/core";
import { memory, type MemorySessionModeResponse } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { showToast } from "../appToaster";
import { useShellLanguage } from "../shellLanguage";
import { memoryModes, modeLabels, modeName, type SessionMemoryApi } from "./memoryModel";

/**
 * The memory mode of a session as the page shows it: what was asked, what applies, and what the host decided for it
 * (a Private session, a sandbox, what it saves only to wait for a review, the memories of its project only).
 */
export type SessionMemoryState = Readonly<{ key: string; requested: string; effective: string; confidential: boolean; tainted: boolean;
  sandboxed: boolean; pendingOnly: boolean; projectOnly: boolean }>;

export const sessionMemoryStateOf = (key: string, reply: MemorySessionModeResponse): SessionMemoryState =>
  ({ key, requested: reply.requestedMode, effective: reply.effectiveMode, confidential: reply.isConfidential, tainted: reply.isTainted,
    sandboxed: reply.isSandboxed, pendingOnly: reply.writesPendingOnly, projectOnly: reply.projectScopeOnly });

/**
 * The memory mode of one session, read from the host and changed there. `refresh` changes when the session did
 * something that may have changed what applies (a turn ended: it may have read text from outside).
 */
export function useSessionMemoryMode({ epoch, sessionId, enabled, refresh, api = memory }: {
  epoch: string; sessionId: string; enabled: boolean; refresh?: unknown; api?: SessionMemoryApi;
}) {
  const { t } = useShellLanguage();
  const key = `${epoch}:${sessionId}`;
  const [state, setState] = useState<SessionMemoryState | null>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (!enabled) return;
    const controller = new AbortController();
    void api.getSessionMode({ expectedEpoch: epoch, sessionId }, { signal: controller.signal, timeoutMilliseconds: 8000 }).then(reply => {
      if (!controller.signal.aborted && reply.status === "ok") setState(sessionMemoryStateOf(key, reply));
    }).catch(() => { /* The row is shown once the mode is known. */ });
    return () => controller.abort();
  }, [api, key, enabled, refresh]);
  async function change(mode: string) {
    setBusy(true);
    try {
      const reply = await api.setSessionMode({ expectedEpoch: epoch, sessionId, mode }, { timeoutMilliseconds: 30_000 }).catch(() => null);
      if (reply?.status !== "ok") {
        const message = reply?.status === "ui_automation_active"
          ? reply.errorMessage?.trim() || t("An agent is driving this window: make this change once it has stopped.")
          : t("The memory mode was not changed ({status}).", { status: reply?.status ?? "no_answer" });
        showToast({ message, intent: "warning", icon: "warning-sign", timeout: 6000 });
        return;
      }
      setState(sessionMemoryStateOf(key, reply));
    } finally { setBusy(false); }
  }
  async function forget(spaceId: string | null, projectId: string | null) {
    setBusy(true);
    try {
      const reply = await api.forgetSession({ expectedEpoch: epoch, sessionId, spaceId, projectId, permanent: null }, { timeoutMilliseconds: 30_000 }).catch(() => null);
      const said = forgetNotice(reply, t);
      showToast({ message: said.text, intent: said.intent, icon: said.intent === "warning" ? "warning-sign" : "info-sign", timeout: 6000 });
    } finally { setBusy(false); }
  }
  return { state: state?.key === key ? state : null, busy, change, forget };
}

/**
 * What the page says once a session was asked to forget what it saved: how many memories went to the Trash, that none
 * could be moved, or why nothing was (the session is gone, or memory is off or read only for it). `reply` is null when
 * the host did not answer.
 */
export function forgetNotice(reply: Readonly<{ status: string; removedCount: number; errorMessage?: string | null }> | null, t: ReturnType<typeof useShellLanguage>["t"]): Readonly<{ text: string; intent: "success" | "warning" | "none" }> {
  if (reply?.status === "not_found") return { text: t("This session is no longer known: nothing was forgotten."), intent: "warning" };
  if (reply?.status === "disabled_or_readonly") return { text: t("Memory is off or read only for this session: nothing was moved."), intent: "warning" };
  if (reply?.status === "ui_automation_active") return { text: reply.errorMessage?.trim() || t("An agent is driving this window: make this change once it has stopped."), intent: "warning" };
  if (reply?.status !== "ok") return { text: t("The memories of this session were not forgotten ({status}).", { status: reply?.status ?? "no_answer" }), intent: "warning" };
  if (reply.removedCount === 0) return { text: t("No eligible memories were moved."), intent: "none" };
  return { text: reply.removedCount === 1 ? t("1 memory of this session was moved to the Trash.") : t("{count} memories of this session were moved to the Trash.", { count: reply.removedCount }), intent: "success" };
}

/**
 * What the form says under the mode of a session when the host restricts or narrows it (a Private session,
 * a space or project where memory is narrower, or a sandbox); null when the chosen mode applies as asked.
 */
export function sessionMemoryNote(state: Pick<SessionMemoryState, "requested" | "effective" | "confidential" | "sandboxed" | "pendingOnly" | "projectOnly">,
  t: ReturnType<typeof useShellLanguage>["t"]): Readonly<{ text: string; lock: boolean }> | null {
  if (state.confidential) return { text: t("Private session: memory is off, whatever is chosen here."), lock: true };
  if (state.effective !== state.requested) return { text: t("{mode} applies here: memory is narrowed by the settings, the space, the project or the session that started this one.", { mode: modeName(state.effective, t) }), lock: false };
  if (state.sandboxed && state.pendingOnly) return { text: t("Sandboxed session: what it wants to remember waits for your review, for its project only."), lock: false };
  if (state.sandboxed && state.projectOnly && state.effective !== "off") return { text: t("Sandboxed session: it reads the memories of its project only."), lock: false };
  return null;
}

/**
 * The memory mode of a session, a row of the form of the Agent chip: Read & learn, Read only or Off, with what applies
 * when it is something else (a Private session, a space or a project where memory is off), and the action that forgets
 * what the session saved. A change applies with the next prompt; what earlier turns already read stays in the
 * conversation, which Off says.
 */
export function SessionMemoryModeSelect({ id, state, disabled = false, draft = false, onChange, onForget, onOpenSettings }: {
  id: string; state: SessionMemoryState; disabled?: boolean;
  /** Draft session before its first turn: omits notes that refer to earlier turns. */
  draft?: boolean;
  onChange: (mode: string) => void;
  /** Moves the memories this session saved to the Trash; left out where it cannot. */
  onForget?: () => void;
  /** Opens Settings > Memory; left out where it cannot. */
  onOpenSettings?: () => void;
}) {
  const { t } = useShellLanguage();
  const note = sessionMemoryNote(state, t);
  return <div className="composer-memory" data-effective={state.effective} data-confidential={state.confidential || undefined} data-tainted={state.tainted || undefined}
    data-sandboxed={state.sandboxed || undefined} data-pending-only={state.pendingOnly || undefined} data-project-only={state.projectOnly || undefined}>
    <HTMLSelect fill id={id} className="composer-memory-mode" value={state.requested} disabled={disabled || state.confidential}
      aria-label={`${t("Memory")}: ${modeName(state.effective, t)}`} onChange={event => { if (event.target.value !== state.requested) onChange(event.target.value); }}>
      {memoryModes.map(mode => <option key={mode} value={mode}>{t(modeLabels[mode])}</option>)}
      {!(memoryModes as readonly string[]).includes(state.requested) && <option value={state.requested}>{state.requested}</option>}
    </HTMLSelect>
    {note && <p className="composer-memory-note" role="note">
      {note.lock && <AppIcon name="lock" size={12} />}<span>{note.text}</span></p>}
    {!draft && state.requested === "off" && !state.confidential && <p className="composer-memory-note">{t("What earlier turns read stays in this conversation: start a new session to leave it behind.")}</p>}
    <div className="composer-memory-actions">
      {onForget && <PopoverNext placement="top-start" content={<div className="provider-settings-confirm">
        <p>{t("Move the memories this session saved to the Trash? They can be restored in Settings.")}</p>
        <Button className="bp6-popover-dismiss" intent="danger" disabled={disabled} onClick={onForget}>{t("Forget")}</Button></div>}>
        <Button variant="minimal" size="small" className="composer-memory-forget" icon={<AppIcon name="eraser" size={13} />} disabled={disabled}>{t("Forget memories from this session")}</Button>
      </PopoverNext>}
      {onOpenSettings && <Button variant="minimal" size="small" className="composer-memory-settings" icon={<AppIcon name="memory" size={13} />} onClick={onOpenSettings}>{t("Open Memory")}</Button>}
    </div>
  </div>;
}
