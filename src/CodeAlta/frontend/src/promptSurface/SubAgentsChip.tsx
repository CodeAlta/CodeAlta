import { useContext, useEffect, useId, useRef, useState } from "react";
import { Button, Checkbox, PopoverNext } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { SessionLinksContext } from "../SessionReference";
import { useShellLanguage } from "../shellLanguage";
import type { SubSessionAtWork } from "../spaces/spaces";
import { stopSubAgentsFailureMessage, type StopSubAgentsResult } from "../stopSubAgents";

/**
 * The sub-agents at work under the session, below its prompt: how many, with a dot that says whether one waits for
 * the user, and on a click each of them, which opens it, plus an action to stop all active sub-agents, asked about in
 * the same popover. Nothing is shown while none works. Folded into the `⋯` menu, the chip keeps the menu open while its
 * popover is used.
 */
export function SubAgentsChip({ sessions, parentRunning = false, onStopAll }: {
  sessions: readonly SubSessionAtWork[] | undefined;
  /** Whether the parent session itself is currently running a turn. */
  parentRunning?: boolean;
  /** Stops all active sub-agents (and optionally the parent session itself when `includeRoot` is true). */
  onStopAll?: (includeRoot: boolean) => Promise<StopSubAgentsResult>;
}) {
  const { t } = useShellLanguage();
  const links = useContext(SessionLinksContext);
  const confirmId = useId();
  const [open, setOpen] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const [stopParent, setStopParent] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const stopRef = useRef<HTMLButtonElement>(null);
  const alive = useRef(true);
  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);
  // The question takes the focus on Cancel, so Enter leaves everything as it is; leaving it gives the focus back to
  // the action it came from, so Escape then closes the popover.
  useEffect(() => {
    const timer = setTimeout(() => (confirming ? cancelRef : stopRef).current?.focus(), 0);
    return () => clearTimeout(timer);
  }, [confirming]);
  useEffect(() => {
    if (!parentRunning) setStopParent(false);
  }, [parentRunning]);
  // If all sub-agents finished on their own while the popover was closed or idle, reset local state.
  useEffect(() => {
    if (!sessions?.length) {
      setOpen(false);
      setConfirming(false);
      setError(null);
    }
  }, [sessions?.length]);

  if (!sessions?.length) return null;
  const count = sessions.length;
  const waiting = sessions.filter(session => session.state === "waiting").length;
  const label = waiting
    ? t("{count} sub-agent(s) at work, {waiting} waiting for you", { count, waiting })
    : t("{count} sub-agent(s) at work", { count });
  const state = (session: SubSessionAtWork) => t(session.state === "waiting" ? "Waits for your answer" : session.state === "running" ? "At work" : "Background tasks");

  function beginConfirm() {
    setStopParent(parentRunning);
    setError(null);
    setConfirming(true);
  }

  function cancelConfirm() {
    if (busy) return;
    setConfirming(false);
    setError(null);
  }

  async function confirmStop() {
    if (!onStopAll || busy) return;
    setBusy(true);
    setError(null);
    const result = await onStopAll(parentRunning && stopParent);
    if (!alive.current) return;
    setBusy(false);
    if (result.kind === "stopped") {
      setConfirming(false);
      setOpen(false);
      return;
    }
    setError(t(stopSubAgentsFailureMessage(result.code)));
  }

  const content = confirming
    ? <div className="confirm-form sub-agents-confirm" role="alertdialog" aria-labelledby={`${confirmId}-title`} aria-describedby={`${confirmId}-detail`}
        onKeyDown={event => { if (event.key === "Escape" && !busy) { event.preventDefault(); event.stopPropagation(); cancelConfirm(); } }}>
        <strong id={`${confirmId}-title`}>{count === 1 ? t("Stop 1 sub-agent?") : t("Stop {count} sub-agents?", { count })}</strong>
        <p id={`${confirmId}-detail`}>{count === 1 ? t("Stops this active sub-agent and clears its queued prompts.") : t("Stops all active sub-agents and clears their queued prompts.")}</p>
        {parentRunning && <Checkbox checked={stopParent} disabled={busy} label={t("Also stop this session")} onChange={event => setStopParent(event.currentTarget.checked)} />}
        {error && <p role="alert" className="confirm-error">{error}</p>}
        <div className="rename-actions">
          <Button ref={cancelRef} variant="minimal" size="small" text={t("Cancel")} disabled={busy} onClick={cancelConfirm} />
          <Button intent="danger" size="small" text={count === 1 && !(parentRunning && stopParent) ? t("Stop") : t("Stop all")} loading={busy} onClick={() => void confirmStop()} />
        </div>
      </div>
    : <div className="sub-agents-list" role="group" aria-label={t("Sub-agents at work")}>
        <header><AppIcon name="subAgents" size={15} /><strong>{t("Sub-agents at work")}</strong><span>{count}</span></header>
        <ul>{sessions.map(session => {
          const title = links?.title(session.sessionId) ?? session.title ?? session.sessionId.slice(0, 8);
          return <li key={session.sessionId} data-state={session.state}>
            <span className="sub-agents-dot" aria-hidden="true" />
            {links ? <button type="button" className="sub-agents-open" title={t("Open the session {title}", { title })} onClick={() => { setOpen(false); links.open(session.sessionId); }}>{title}</button>
              : <span className="sub-agents-title">{title}</span>}
            <small>{state(session)}</small>
          </li>;
        })}</ul>
        {onStopAll && <footer className="sub-agents-footer">
          <Button ref={stopRef} intent="danger" variant="outlined" size="small" icon={<AppIcon name="stop" size={12} fill="currentColor" />}
            text={count === 1 ? t("Stop sub-agent…") : t("Stop all sub-agents…")} onClick={beginConfirm} />
        </footer>}
      </div>;

  return <PopoverNext isOpen={open} canEscapeKeyClose={!busy && !confirming}
    onInteraction={next => {
      if (busy) return;
      setOpen(next);
      if (!next) { setConfirming(false); setError(null); }
    }}
    content={content} placement="top-end" popoverClassName="sub-agents-popover">
    <Button variant="minimal" size="small" className="sub-agents-chip" data-waiting={waiting > 0 || undefined} data-keeps-menu aria-label={label} title={label}>
      <AppIcon name="subAgents" size={14} /><span className="sub-agents-dot" aria-hidden="true" /><span>{count}</span>
    </Button>
  </PopoverNext>;
}
