import { useEffect, useState } from "react";
import { sessionOperations, sessionRuntimeState } from "#neoastra";
import { RemoteControlButton } from "../RemoteControlButton";
import { entryRemoteControl, remoteControlView, type RemoteControlView } from "../remoteControl";
import { createRuntimeStateReader } from "../runtimeState";
import { useShellLanguage } from "../shellLanguage";
import { showToast } from "../appToaster";

/** Remote Control for a session with no foreground composer. Read and change only that session. */
export function RowRemoteControl({ sessionId, epoch, canMutate, onOpenLink, onClose }: {
  sessionId: string; epoch: string; canMutate: () => boolean; onOpenLink: (url: string) => void; onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [state, setState] = useState<RemoteControlView | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    const runtime = createRuntimeStateReader(sessionRuntimeState.current).forSelection({ expectedHostEpoch: epoch, sessionId }, controller.signal, result => {
      if (result.kind === "ready") setState(entryRemoteControl(result.snapshot.entry));
      if (result.kind === "error") {
        showToast({ intent: "warning", icon: "warning-sign", message: t("Remote Control is not available for this session.") });
        onClose();
      }
    });
    void runtime.refresh();
    const timer = setInterval(() => void runtime.refresh(true), 5000);
    return () => { controller.abort(); clearInterval(timer); };
  }, [epoch, sessionId]);
  return state && <RemoteControlButton state={state} onClose={onClose} onOpenLink={onOpenLink} onSet={async enabled => {
    if (!canMutate()) return "unavailable";
    const result = await sessionOperations.setRemoteControl({ expectedEpoch: epoch, sessionId, enabled }, { timeoutMilliseconds: 90_000 });
    if (result.status === "ok") setState(remoteControlView(result.remoteControl));
    return result.status;
  }} />;
}
