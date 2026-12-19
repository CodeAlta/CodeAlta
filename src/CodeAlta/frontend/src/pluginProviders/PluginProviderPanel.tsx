import { useEffect, useRef, useState, useSyncExternalStore } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import { globalConfig, type GlobalConfigPluginProviderDetailsResponse, type GlobalConfigPluginSignInMethod, type ModelCatalogCapability } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { ActivitySpinner } from "../ActivitySpinner";
import { PaintedProgressBar } from "../PaintedProgressBar";
import { Copyable } from "../ProviderAccount";
import { useShellLanguage } from "../shellLanguage";
import { downloadSize } from "./pluginProviderForm";
import { emptyProviderUpdate, providerUpdates, type ProviderUpdateStore } from "./providerUpdates";
import { terminalCommandLine } from "./terminalCommand";

export type PluginProviderApi = Pick<typeof globalConfig, "pluginProviderDetails" | "updatePluginProvider" | "pluginProviderSignIn">;

const noopSubscribe = () => () => {};

/**
 * The account of a provider of a plugin and what it runs: its sign-in first, then its command as its plugin says it (the
 * command of an ACP agent) with the update its catalog offers, and what it can and cannot do once tested.
 */
export function PluginProviderPanel({ epoch, providerKey, api = globalConfig, updateStore, capabilities, signedOut, blocked, onChanged, onSignedIn, runInTerminal }: {
  epoch: string; providerKey: string; api?: PluginProviderApi;
  /** Shared update store synced with composers; defaults to the global store when using the live RPC api. */
  updateStore?: ProviderUpdateStore | null;
  /** What the provider can and cannot do, from its last test; null before one. */
  capabilities: readonly ModelCatalogCapability[] | null;
  /** Whether its last test found it signed out: its sign-in shows at once. */
  signedOut: boolean;
  /** Why it cannot be signed in now (unsaved changes), or null. */
  blocked: string | null;
  /** Called when the provider was updated: the page reads it again. */
  onChanged: () => void;
  /** Called when the provider was signed in: the page tests it again. */
  onSignedIn: () => void;
  /** Runs a command in a terminal of the window, when the window can. */
  runInTerminal?: (command: string) => void;
}) {
  const { t } = useShellLanguage();
  const [details, setDetails] = useState<GlobalConfigPluginProviderDetailsResponse | null>(null);
  const [methods, setMethods] = useState<readonly GlobalConfigPluginSignInMethod[] | null>(null);
  const [loadingMethods, setLoadingMethods] = useState(false);
  const [busy, setBusy] = useState<"update" | "signIn" | null>(null);
  const [progress, setProgress] = useState<Readonly<{ message: string | null; received: number | null; total: number | null }> | null>(null);
  const [notice, setNotice] = useState<Readonly<{ text: string; intent: "success" | "danger" | "none" }> | null>(null);
  // What the sign-in the plugin runs shows the user: its address, and the code of a device flow.
  const [prompt, setPrompt] = useState<Readonly<{ url: string | null; userCode: string | null; browserOpened: boolean }> | null>(null);
  const signingIn = useRef<AbortController | null>(null);
  const [signingMethod, setSigningMethod] = useState<string | null>(null);
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; signingIn.current?.abort(); }; }, []);
  const sharedStore = updateStore === undefined ? (api === globalConfig ? providerUpdates : null) : updateStore;
  const sharedUpdate = useSyncExternalStore(
    sharedStore ? sharedStore.subscribe : noopSubscribe,
    () => (sharedStore ? sharedStore.get(epoch, providerKey) : emptyProviderUpdate),
    () => emptyProviderUpdate,
  );
  const sharedUpdating = sharedStore !== null && sharedUpdate.phase === "updating";
  const sharedProbing = sharedStore !== null && sharedUpdate.phase === "probing";
  const sharedBusy = sharedUpdating || sharedProbing;
  const effectiveBusy = busy !== null || sharedBusy;
  const onChangedRef = useRef(onChanged);
  onChangedRef.current = onChanged;
  const storeKey = `${epoch}\n${providerKey.toLowerCase()}`;
  const handledRevision = useRef<Readonly<{ key: string; revision: number }> | null>(null);

  useEffect(() => {
    const abort = new AbortController();
    setDetails(null); setMethods(null); setNotice(null);
    void api.pluginProviderDetails({ expectedEpoch: epoch, key: providerKey, signIn: false }, { signal: abort.signal, timeoutMilliseconds: 30000 })
      .then(reply => {
        if (abort.signal.aborted) return;
        setDetails(reply);
        if (reply.status === "ok") sharedStore?.observeDetails(epoch, providerKey, reply.update);
      }, () => undefined);
    return () => abort.abort();
  }, [api, epoch, providerKey, sharedStore]);

  // Refresh the command and update button when a composer finished updating this provider while Settings was open.
  useEffect(() => {
    if (!sharedStore) { handledRevision.current = null; return; }
    if (!handledRevision.current || handledRevision.current.key !== storeKey) {
      handledRevision.current = { key: storeKey, revision: sharedUpdate.probeRevision };
      return;
    }
    if (sharedUpdate.probeRevision === handledRevision.current.revision) return;
    handledRevision.current = { key: storeKey, revision: sharedUpdate.probeRevision };
    onChangedRef.current();
    void api.pluginProviderDetails({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30000 })
      .then(reply => {
        if (!alive.current) return;
        setDetails(reply);
        if (reply.status === "ok") sharedStore.observeDetails(epoch, providerKey, reply.update);
      }, () => undefined);
  }, [api, epoch, providerKey, sharedStore, sharedUpdate.probeRevision, storeKey]);

  async function readMethods() {
    if (loadingMethods || blocked) return;
    setLoadingMethods(true); setNotice(null);
    try {
      // Reading the ways to sign in starts the agent: it is done on demand.
      const reply = await api.pluginProviderDetails({ expectedEpoch: epoch, key: providerKey, signIn: true }, { timeoutMilliseconds: 120000 });
      if (!alive.current) return;
      if (reply.status === "ok") setMethods(reply.signInMethods);
      else setNotice({ text: t("The sign-in did not complete: {reason}", { reason: reply.detail ?? reply.status }), intent: "danger" });
    } catch { if (alive.current) setNotice({ text: t("The sign-in did not complete: {reason}", { reason: "timeout" }), intent: "danger" }); }
    finally { if (alive.current) setLoadingMethods(false); }
  }

  async function signIn(method: GlobalConfigPluginSignInMethod) {
    if (effectiveBusy) return;
    const abort = new AbortController();
    signingIn.current = abort;
    setBusy("signIn"); setSigningMethod(method.id); setNotice(null); setPrompt(null);
    try {
      // The stream gives the address to open once the plugin has it, then how the sign-in ended; closing it cancels it.
      const events = await api.pluginProviderSignIn({ expectedEpoch: epoch, key: providerKey, methodId: method.id }, { signal: abort.signal });
      for await (const event of events) {
        if (abort.signal.aborted || !alive.current) return;
        if (event.kind === "prompt") setPrompt({ url: event.url, userCode: event.userCode, browserOpened: event.browserOpened });
        // The host prepared the provider again before it said so: the test that follows shows its models.
        else if (event.kind === "completed") { setNotice({ text: t("Signed in."), intent: "success" }); onSignedIn(); }
        else setNotice(event.status === "canceled" ? { text: t("Sign-in canceled."), intent: "none" }
          : { text: t("The sign-in did not complete: {reason}", { reason: event.message ?? event.status ?? "failed" }), intent: "danger" });
      }
    } catch { if (alive.current && !abort.signal.aborted) setNotice({ text: t("The sign-in did not complete: {reason}", { reason: "failed" }), intent: "danger" }); }
    finally {
      if (signingIn.current === abort) signingIn.current = null;
      if (alive.current && !abort.signal.aborted) { setBusy(null); setSigningMethod(null); setPrompt(null); }
    }
  }

  function cancelSignIn() {
    signingIn.current?.abort();
    signingIn.current = null;
    setBusy(null); setSigningMethod(null); setPrompt(null); setNotice({ text: t("Sign-in canceled."), intent: "none" });
  }

  async function update() {
    const version = details?.update ?? (sharedStore ? sharedUpdate.version : null);
    if (effectiveBusy || !version) return;
    setNotice(null);
    if (sharedStore) {
      sharedStore.observeDetails(epoch, providerKey, version);
      const expectedRevision = sharedStore.get(epoch, providerKey).probeRevision;
      const outcome = await sharedStore.startUpdate(epoch, providerKey, () => {
        if (handledRevision.current?.key === storeKey) {
          handledRevision.current = { key: storeKey, revision: expectedRevision + 1 };
        }
      });
      if (!alive.current || outcome.status === "skipped") return;
      if (outcome.status === "ok") {
        setNotice({ text: t("Updated to {version}.", { version }), intent: "success" }); onChanged();
        // The update changed what the provider runs and what it can be updated to.
        void api.pluginProviderDetails({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30000 })
          .then(reply => {
            if (!alive.current) return;
            setDetails(reply);
            if (reply.status === "ok") sharedStore.observeDetails(epoch, providerKey, reply.update);
          }, () => undefined);
      } else {
        setNotice({ text: t("The update did not complete: {reason}", { reason: outcome.error }), intent: "danger" });
      }
      return;
    }
    setBusy("update"); setProgress({ message: null, received: null, total: null });
    try {
      const events = await api.updatePluginProvider({ expectedEpoch: epoch, key: providerKey }, { timeoutMilliseconds: 900000 });
      for await (const event of events) {
        if (!alive.current) return;
        if (event.state === "progress") setProgress({ message: event.message, received: event.received, total: event.total });
        else if (event.state === "done") {
          if (event.status && event.status !== "ok") {
            setNotice({ text: t("The update did not complete: {reason}", { reason: event.message ?? event.status }), intent: "danger" });
          } else {
            setNotice({ text: t("Updated to {version}.", { version }), intent: "success" }); onChanged();
            // The update changed what the provider runs and what it can be updated to.
            void api.pluginProviderDetails({ expectedEpoch: epoch, key: providerKey, signIn: false }, { timeoutMilliseconds: 30000 })
              .then(reply => { if (alive.current) setDetails(reply); }, () => undefined);
          }
        }
        else setNotice({ text: t("The update did not complete: {reason}", { reason: event.message ?? event.status ?? "failed" }), intent: "danger" });
      }
    } catch { if (alive.current) setNotice({ text: t("The update did not complete: {reason}", { reason: "failed" }), intent: "danger" }); }
    finally { if (alive.current) { setBusy(null); setProgress(null); } }
  }

  const shownProgress = sharedUpdating
    ? { message: sharedUpdate.message, received: sharedUpdate.received, total: sharedUpdate.total }
    : progress;
  const shownUpdateVersion = details?.update ?? (sharedStore ? sharedUpdate.version : null);
  const showUpdateButton = !!shownUpdateVersion || sharedBusy;
  const updatingNow = busy === "update" || sharedUpdating;
  const windows = typeof navigator !== "undefined" && /Windows/i.test(navigator.userAgent);
  return <div className="provider-settings-wide plugin-provider-panel">
    <div className="plugin-provider-sign-in">
      <AppIcon name="user" size={16} /><strong>{t("Account")}</strong>
      {signedOut && <Tag minimal intent="warning">{t("Not signed in")}</Tag>}
      <span className="provider-settings-spacer" />
      {methods === null
        ? <Button size="small" intent={signedOut ? "primary" : "none"} disabled={loadingMethods || effectiveBusy || !!blocked} title={blocked ?? undefined}
            icon={loadingMethods ? <ActivitySpinner size={12} /> : <AppIcon name="user" size={13} />} onClick={() => void readMethods()}>{t("Sign in")}</Button>
        : methods.map(method => method.terminalCommand
          ? <div key={method.id} className="plugin-provider-terminal-method">
              <span>{method.description ?? t("Run this command in a terminal to sign in, then test the provider again.")}</span>
              <Copyable value={terminalCommandLine(method.terminalCommand, method.terminalEnvironment ?? [], windows)} label={method.label} code />
              {runInTerminal && <Button size="small" icon={<AppIcon name="terminal" size={13} />}
                onClick={() => runInTerminal(terminalCommandLine(method.terminalCommand!, method.terminalEnvironment ?? [], windows))}>{t("Run in a terminal")}</Button>}
            </div>
          : <Button key={method.id} size="small" intent="primary" disabled={effectiveBusy} title={method.description ?? undefined}
              icon={signingMethod === method.id ? <ActivitySpinner size={12} /> : <AppIcon name="user" size={13} />} onClick={() => void signIn(method)}>
              {signingMethod === method.id ? t("Signing in…") : method.label}</Button>)}
    </div>
    <div className="plugin-provider-command">
      <AppIcon name="terminal" size={16} /><span className="plugin-provider-label">{t("Command")}</span>
      {details?.summary ? <code title={details.summary}>{details.summary}</code> : details ? <span className="bp6-text-muted">—</span> : <ActivitySpinner size={12} />}
      {showUpdateButton && <Button size="small" intent="primary" variant="outlined" disabled={effectiveBusy} icon={updatingNow || sharedProbing ? <ActivitySpinner size={12} /> : <AppIcon name="download" size={13} />}
        onClick={() => void update()}>{updatingNow ? t("Updating…") : sharedProbing ? t("Probing…") : t("Update to {version}", { version: shownUpdateVersion! })}</Button>}
    </div>
    {details?.detail && <small className="plugin-provider-detail">{details.detail}</small>}
    {shownProgress && <div className="plugin-provider-progress" role="status">
      <span>{shownProgress.message}{shownProgress.total ? ` — ${t("{received} of {total}", { received: downloadSize(shownProgress.received), total: downloadSize(shownProgress.total) })}` : ""}</span>
      <PaintedProgressBar value={shownProgress.total ? (shownProgress.received ?? 0) / shownProgress.total : undefined} />
    </div>}
    <div className="plugin-provider-capabilities" aria-label={t("What it can do")}>
      {capabilities && capabilities.length > 0
        ? capabilities.map(capability => <Tag key={capability.id} minimal round intent={capability.supported ? "success" : "none"}
            className={capability.supported ? undefined : "plugin-provider-unsupported"} title={capability.detail ?? undefined}
            icon={<AppIcon name={capability.supported ? "check" : "minus"} size={12} />}>{capability.label}</Tag>)
        : <small className="bp6-text-muted">{t("Test the provider to see what it can do.")}</small>}
    </div>
    {busy === "signIn" && <Callout compact intent="primary" className="provider-account-running" icon={<ActivitySpinner size={16} />}>
      <p>{t(!prompt ? "Starting the sign-in…" : prompt.userCode ? "Enter this code on the sign-in page to finish:" : prompt.browserOpened
        ? "Finish the sign-in in the browser window that opened." : "Open this address in a browser to finish the sign-in:")}</p>
      {prompt?.userCode && <Copyable code value={prompt.userCode} label={t("Copy code")} />}
      {prompt?.url && <Copyable value={prompt.url} label={t("Copy address")} />}
      <Button size="small" onClick={cancelSignIn}>{t("Cancel")}</Button>
    </Callout>}
    {notice && <Callout compact intent={notice.intent} role={notice.intent === "danger" ? "alert" : "status"}>{notice.text}</Callout>}
  </div>;
}
