import { useCallback, useEffect, useMemo, useReducer, useRef, useState, type ReactNode } from "react";
import { Button, NonIdealState } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { showToast } from "../appToaster";
import type { FileTab } from "../fileTabs";
import { MarkdownLinkScopeContext } from "../MarkdownContent";
import type { MarkdownLinkScope } from "../markdownLinks";
import { PluginHtml } from "../PluginHtml";
import type { PluginScriptTab } from "../pluginScript/PluginScript";
import type { ScriptLoader } from "../pluginScript/scriptModule";
import { useShellLanguage } from "../shellLanguage";
import type { CanvasHub, CanvasInstanceEvent } from "./canvasHub";
import type { CanvasPluginControl, CanvasPluginProbe } from "./canvasPlugin";
import { CanvasIcon } from "./CanvasIcon";
import { useCanvasRpc } from "./useCanvasRpc";

/** What a canvas tab shows: its fragment, or why it has none. */
type Phase = "loading" | "ready" | "stopped" | "missing" | "failed" | "unavailable";

type View = Readonly<{
  phase: Phase; instanceId: string | null;
  /** The revision of what the host last said of the instance, and the revision of the fragment: the answer to an action is a fragment the host said nothing else with. */
  revision: number; htmlRevision: number;
  html: string; title: string | null; statusText: string | null; actions: boolean;
  /** The module of the plugin that draws the tab, its path on the origin of the application, or null for a fragment alone. */
  script: string | null; scriptProblem: string | null; input: string | null;
  /** The content fills the tab (`PluginCanvasLayout.Fill`) instead of being laid out as a document. */
  fill: boolean;
}>;

type Change =
  | Readonly<{ kind: "opening" }>
  | Readonly<{ kind: "opened"; instanceId: string; revision: number; html: string; title: string | null; statusText: string | null; actions: boolean;
    script: string | null; scriptProblem: string | null; input: string | null; fill: boolean }>
  | Readonly<{ kind: "refused"; phase: Exclude<Phase, "loading" | "ready"> }>
  | Readonly<{ kind: "event"; event: CanvasInstanceEvent }>
  | Readonly<{ kind: "html"; html: string; revision: number }>;

const initial: View = { phase: "loading", instanceId: null, revision: 0, htmlRevision: 0, html: "", title: null, statusText: null, actions: false, script: null, scriptProblem: null, input: null, fill: false };

/** The phase that a refusal of the host leaves a tab in. */
export function refusedPhase(status: string): Exclude<Phase, "loading" | "ready"> {
  return status === "plugin_stopped" ? "stopped" : status === "unknown_canvas" ? "missing" : status === "failed" || status === "limit" ? "failed" : "unavailable";
}

/**
 * What the state of a tab becomes with a change. An event older than what the host said when the tab opened is dropped. A fragment is told
 * from another by its own revision, whether an event or the answer to an action brings it: the answer is dropped when a newer fragment was
 * pushed before it came, and kept when what overtook it says nothing of the fragment (a title, a status). A state event of the host moves
 * the tab between its content and its placeholder.
 */
export function canvasView(view: View, change: Change): View {
  switch (change.kind) {
    case "opening": return view.phase === "ready" ? view : { ...initial, phase: "loading", title: view.title };
    case "opened": return { phase: "ready", instanceId: change.instanceId, revision: change.revision, htmlRevision: change.revision, html: change.html, title: change.title, statusText: change.statusText, actions: change.actions,
      script: change.script, scriptProblem: change.scriptProblem, input: change.input, fill: change.fill };
    case "refused": return { ...initial, phase: change.phase, title: view.title };
    case "html": return view.phase === "ready" && change.revision >= view.htmlRevision ? { ...view, html: change.html, htmlRevision: change.revision } : view;
    case "event": {
      const { event } = change;
      if (event.kind === "closed") return view;
      if (event.kind === "state") return event.state === "ready" ? view : { ...initial, instanceId: view.instanceId, revision: view.revision, title: view.title, phase: refusedPhase(event.state) };
      if (event.revision < view.revision) return view;
      const ready = event.state === "ready" || view.phase === "ready";
      if (!ready) return view;
      // The events come in the order of the host: only their fragment can be older than what the tab shows, when an action was answered since.
      const fragment = event.html !== null && event.revision >= view.htmlRevision;
      return { phase: "ready", instanceId: view.instanceId, revision: event.revision, htmlRevision: fragment ? event.revision : view.htmlRevision, html: fragment ? event.html : view.html,
        title: event.title ?? view.title, statusText: event.statusText === null ? view.statusText : event.statusText === "" ? null : event.statusText, actions: event.actions ?? view.actions,
        script: event.script === null ? view.script : event.script === "" ? null : event.script,
        scriptProblem: event.scriptProblem === null ? view.scriptProblem : event.scriptProblem === "" ? null : event.scriptProblem, input: event.input ?? view.input,
        fill: event.layout === null ? view.fill : event.layout === "fill" };
    }
  }
}

/**
 * The tab of a canvas: a fragment that its plugin writes, drawn with the components of the window, and the actions
 * of the fragment sent back to the plugin. The plugin holds the state: the tab asks for it each time it is shown, so
 * what the plugin pushed while the tab was away is there when it comes back.
 *
 * A tab that is hidden stays mounted and keeps the latest fragment it was sent without drawing it; it draws it once it
 * is shown. While its plugin is not running, or its canvas is gone, the tab says so, with what can be done about it.
 */
export function CanvasPanel({ tab, spaceId, hub, visible, active, onActivate, onLook, onInstance, onAbandoned, onClose, onOpenSource, control, loadScript }: {
  tab: FileTab;
  /** The space the tab is in. */
  spaceId: string | null;
  hub: CanvasHub;
  visible: boolean;
  active: boolean;
  onActivate: () => void;
  /** The title, the status, the icon and the plugin folder the host gave the tab: the strip shows them. */
  onLook: (look: Readonly<{ title?: string; status?: string | null; icon?: string; plugin?: string }>) => void;
  /** The instance the tab shows, or null once it does not: the owner of the tab closes it with the tab. */
  onInstance?: (instanceId: string | null) => void;
  /**
   * The tab went away, or shows another instance, while the host opened this one in the space named: the owner of the tab says what becomes
   * of it, closed with a tab that was closed or hidden with a tab that left the page. Without an owner the instance is hidden.
   */
  onAbandoned?: (instanceId: string, spaceId: string | null) => void;
  onClose: () => void;
  /** Opens the code editor on the folder of the plugin. */
  onOpenSource: (folder: Readonly<{ id: string; path: string; name: string }>) => void;
  /** What can be done about a plugin that does not run; null when its folder is not known. */
  control: CanvasPluginControl | null;
  /** How the module of the tab's script is loaded: the window imports it, a test gives its own. */
  loadScript?: ScriptLoader;
}) {
  const { t } = useShellLanguage();
  const [view, change] = useReducer(canvasView, initial);
  const [retry, setRetry] = useState(0);
  const [shown, setShown] = useState<Readonly<{ html: string; script: string | null; problem: string | null }>>({ html: "", script: null, problem: null });
  const latest = useRef({ visible, onLook, onClose, onInstance, onAbandoned });
  latest.current = { visible, onLook, onClose, onInstance, onAbandoned };
  // The last run of the effect that asks for the instance, with what it asked for: React runs the effect of a new tab twice.
  const asking = useRef<Readonly<{ identity: string }> | null>(null);
  const pluginKey = tab.pluginKey ?? "", canvasId = tab.canvasId ?? "";
  const projectId = tab.projectId || null, sessionId = tab.sessionId ?? null, key = tab.key ?? null;

  // The instance of the tab: opened for it, given the events of its plugin, and told when the tab is shown or hidden.
  useEffect(() => {
    let cancelled = false;
    let detach = () => { };
    let opened: string | null = null;
    const mine = { identity: JSON.stringify([pluginKey, canvasId, spaceId, projectId, sessionId, key]) };
    asking.current = mine;
    change({ kind: "opening" });
    void (async () => {
      const reply = await hub.open({ pluginKey, canvasId, spaceId, projectId, sessionId, key, visible: latest.current.visible });
      if (cancelled) {
        // The tab went away, or shows another instance, while the host opened this one as shown: nothing else would tell the host that no tab
        // shows it. A later run that asks for the same instance says itself whether it is shown.
        const taken = asking.current !== mine && asking.current?.identity === mine.identity;
        if (taken || reply.status !== "ok" || !reply.instanceId) return;
        // A tab that was closed has no instance yet for its owner to close with it: the owner is given this one.
        const abandoned = latest.current.onAbandoned;
        if (abandoned) abandoned(reply.instanceId, spaceId); else void hub.setVisible(reply.instanceId, false);
        return;
      }
      if (reply.status !== "ok" || !reply.instanceId) {
        // The plugin may still be on its way, or its new version about to come: the tab asks again when the host says plugins changed.
        latest.current.onLook({ ...reply.icon ? { icon: reply.icon } : {} });
        change({ kind: "refused", phase: refusedPhase(reply.status) });
        return;
      }

      opened = reply.instanceId;
      latest.current.onInstance?.(reply.instanceId);
      change({ kind: "opened", instanceId: reply.instanceId, revision: reply.revision, html: reply.html ?? "", title: reply.title, statusText: reply.statusText, actions: reply.actions,
        script: reply.script ?? null, scriptProblem: reply.scriptProblem ?? null, input: reply.input ?? null, fill: reply.layout === "fill" });
      latest.current.onLook({ ...reply.title ? { title: reply.title } : {}, status: reply.statusText, ...reply.icon ? { icon: reply.icon } : {}, ...reply.package ? { plugin: reply.package } : {} });
      // The plugin closed the instance: its tab goes with it. A tab that is still there afterwards was asked for again by the plugin in the
      // same breath, so the window kept it: it asks for the instance the plugin has now. A tab that went away asks for nothing.
      detach = hub.attach(reply.instanceId, reply.revision, event => {
        if (event.kind !== "closed") { change({ kind: "event", event }); return; }
        latest.current.onClose();
        setRetry(value => value + 1);
      });
    })();
    return () => {
      cancelled = true;
      detach();
      if (opened) latest.current.onInstance?.(null);
      // The tab goes away with its space, or with a close that the owner of the tab reports itself: the instance only learns it is hidden.
      if (opened) void hub.setVisible(opened, false);
    };
  }, [hub, pluginKey, canvasId, spaceId, projectId, sessionId, key, retry]);

  // A tab that waits for its plugin asks again when plugins change.
  const waiting = view.phase !== "ready" && view.phase !== "loading";
  useEffect(() => waiting ? hub.subscribeChanges(() => setRetry(value => value + 1)) : undefined, [hub, waiting]);

  // The plugin is told whether the tab is shown. What it sends while the tab is hidden is drawn once it is shown.
  const instanceId = view.instanceId;
  useEffect(() => {
    if (!instanceId) return undefined;
    let current = true;
    // The host closes the oldest hidden instance to make room for another: a tab that is shown again and whose instance is gone asks for it again.
    void hub.setVisible(instanceId, visible).then(status => { if (current && visible && status === "unknown") setRetry(value => value + 1); });
    return () => { current = false; };
  }, [hub, instanceId, visible]);
  useEffect(() => { if (visible) setShown(current => current.html === view.html && current.script === view.script && current.problem === view.scriptProblem ? current : { html: view.html, script: view.script, problem: view.scriptProblem }); },
    [visible, view.html, view.script, view.scriptProblem]);
  // A tab that is shown draws the latest fragment at once, with the script that goes with it; one that is hidden keeps what it last drew, so a reloaded plugin does not start its script on a skeleton it has not drawn.
  const drawn = visible ? { html: view.html, script: view.script, problem: view.scriptProblem } : shown;

  // What the script of the tab sets (`alta.host.setTitle`, `setStatus`, `setBadge`) wins over what the plugin gives, until the script sets null, the script is
  // replaced (its plugin was reloaded) or the tab shows another instance. A script that fills the fragment starts again on each fragment the plugin writes, and
  // what it set ends with each run (see `usePluginScript`). A badge takes the place of the status while it is set.
  const [scripted, setScripted] = useState<Readonly<{ title?: string | null; status?: string | null; badge?: string | null }>>({});
  const scriptTab = useMemo<PluginScriptTab>(() => ({
    setTitle: value => setScripted(current => ({ ...current, title: value })),
    setStatus: value => setScripted(current => ({ ...current, status: value })),
    setBadge: value => setScripted(current => ({ ...current, badge: value })),
  }), []);
  useEffect(() => { setScripted({}); }, [view.script, view.instanceId]);

  // The strip follows the title and the status: those the script set, else those the plugin gives.
  const title = scripted.title ?? view.title, statusText = scripted.badge ?? scripted.status ?? view.statusText;
  useEffect(() => {
    if (view.phase === "ready") latest.current.onLook({ ...title ? { title } : {}, status: statusText });
  }, [view.phase, title, statusText]);

  const onAction = useCallback((action: string, value: string | null, values: Record<string, string>) => {
    if (!instanceId) return;
    void hub.action(instanceId, action, value, values).then(reply => {
      if (reply.closed) { onClose(); return; }
      if (reply.status === "ok") { if (reply.html !== null) change({ kind: "html", html: reply.html, revision: reply.revision }); return; }
      if (reply.status === "failed") showToast({ message: t("The plugin could not complete the action."), intent: "warning", icon: "warning-sign", timeout: 6000 }, `canvas-action-${instanceId}`);
    });
  }, [hub, instanceId, onClose, t]);

  // The calls of the script to its plugin: carried by the host, and paused while the tab is hidden.
  const rpc = useCanvasRpc(hub, view.instanceId, visible);
  const pane = useMemo(() => ({ projectId, sessionId }), [projectId, sessionId]);
  // The Markdown of the canvas (its relative links, the data files of its charts) starts from the folder of its session, or of its project.
  const linkScope = useMemo(() => sessionId ? { sessionId } : projectId ? { projectId } : null, [projectId, sessionId]);
  const scriptInput = useMemo(() => { try { return view.input ? JSON.parse(view.input) as unknown : null; } catch { return null; } }, [view.input]);
  // A canvas that fills its tab gives its content the whole tab; the placeholders of a tab without content stay as they are.
  return <div className="canvas-panel" data-phase={view.phase} data-layout={view.phase === "ready" && view.fill ? "fill" : undefined} data-visible={visible} data-active={active} tabIndex={-1}
    onFocusCapture={onActivate} onPointerDownCapture={onActivate}>
    {view.phase === "ready"
      ? <ScopedMarkdown scope={linkScope}><PluginHtml className="canvas-html" html={drawn.html} pluginKey={pluginKey} pane={pane} onAction={view.actions ? onAction : undefined}
        script={{ path: drawn.script, problem: drawn.problem, visible, tab: scriptTab, load: loadScript, rpc, context: { canvasId, instanceId: view.instanceId, spaceId, key, input: scriptInput } }} /></ScopedMarkdown>
      : view.phase === "loading"
        ? <div className="canvas-loading"><ActivitySpinner size={18} label={t("Loading…")} /></div>
        : <CanvasPlaceholder phase={view.phase} title={view.title ?? tab.name ?? t("Canvas")} icon={tab.icon} pluginKey={tab.pluginKey} control={control} onClose={onClose} onOpenSource={onOpenSource} onRebuilt={() => setRetry(value => value + 1)} />}
  </div>;
}

// The scope of the Markdown below, where the canvas has one; else the one around it.
function ScopedMarkdown({ scope, children }: { scope: MarkdownLinkScope | null; children: ReactNode }) {
  return scope ? <MarkdownLinkScopeContext.Provider value={scope}>{children}</MarkdownLinkScopeContext.Provider> : <>{children}</>;
}

/** Why a canvas shows nothing, and what to do: build the plugin again, open its source, or close the tab. */
function CanvasPlaceholder({ phase, title, icon, pluginKey, control, onClose, onOpenSource, onRebuilt }: {
  phase: Exclude<Phase, "loading" | "ready">; title: string; icon?: string; pluginKey?: string; control: CanvasPluginControl | null; onClose: () => void;
  onOpenSource: (folder: Readonly<{ id: string; path: string; name: string }>) => void; onRebuilt: () => void;
}) {
  const { t } = useShellLanguage();
  const [probe, setProbe] = useState<CanvasPluginProbe | null>(null);
  const [building, setBuilding] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  // What the host says of the package is read when the placeholder appears: the first reason the plugin did not start.
  useEffect(() => {
    let current = true;
    setProbe(null);
    if (control) void control.probe().then(value => { if (current) setProbe(value); });
    return () => { current = false; };
  }, [control, phase]);
  async function rebuild() {
    if (!control || building) return;
    setBuilding(true);
    setProblem(null);
    const outcome = await control.rebuild();
    setBuilding(false);
    if (outcome.ok) onRebuilt();
    else setProblem(outcome.message ?? t("The plugin could not be built."));
  }

  const state = probe?.state;
  const description = building ? t("Building the plugin…")
    : phase === "missing" ? t("The plugin no longer has this canvas.")
    : phase === "failed" ? t("The plugin could not show this canvas.")
    : state === "failed" ? t("The plugin did not start.")
    : state === "disabled" ? t("The plugin is turned off.")
    : t("The plugin is not running.");
  const detail = problem ?? (state === "failed" ? probe?.message : null);
  const actions: ReactNode[] = [];
  // A plugin that the host does not list any more has nothing to build.
  if (control && state !== "unknown") actions.push(<Button key="rebuild" size="small" icon={building ? <ActivitySpinner size={13} /> : "build"} disabled={building} onClick={() => void rebuild()}>{t("Rebuild plugin")}</Button>);
  return <NonIdealState className="canvas-placeholder" icon={<CanvasIcon name={icon} pluginKey={pluginKey} size={32} />} title={title} description={<>
    <span className="canvas-placeholder-reason" role="status">{description}</span>
    {detail && <code className="canvas-placeholder-detail">{detail}</code>}
  </>} action={<div className="canvas-placeholder-actions">
    {actions}
    {probe?.folder && <Button key="source" size="small" icon="code" onClick={() => onOpenSource(probe.folder!)}>{t("Open plugin source")}</Button>}
    <Button key="close" size="small" variant="minimal" icon="cross" onClick={onClose}>{t("Close")}</Button>
  </div>} />;
}
