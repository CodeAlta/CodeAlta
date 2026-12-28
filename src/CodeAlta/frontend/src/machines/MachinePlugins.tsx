import { useEffect, useRef, useState } from "react";
import { Button, Callout, Switch, Tag } from "@blueprintjs/core";
import { machines, type MachinePluginView, type MachinePluginsView, type MachineView } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import type { MessageKey } from "../localization";
import { machinePluginOriginLabel, machinePluginState, machinePluginStateIntent, machinePluginStateLabel, machinePluginsProblem, orderedMachinePlugins } from "./machinePluginsModel";

/** The plugin management calls on the page of a machine. */
export type MachinePluginsApi = Pick<typeof machines, "plugins" | "setPluginEnabled" | "buildPlugin" | "reloadPlugin" | "refreshPlugins">;

type Problem = { key: MessageKey; detail?: string | null; errors?: readonly string[] } | null;

/**
 * The plugins of a machine this computer manages: built-in plugins, local source plugins, and any Git plugin declarations.
 * Any manager sees them and their errors; only a computer paired with the machine enables, disables, builds, reloads or
 * refreshes them. UI-only plugins are shown as unsupported, and Git plugins cannot be approved headlessly.
 */
export function MachinePlugins(props: { epoch: string; machine: MachineView; api?: MachinePluginsApi }) {
  const { epoch, machine } = props;
  return <PluginPanel key={`${epoch}:${machine.id}:${machine.state}:${machine.channel}:${machine.paired}`} {...props} />;
}

function PluginPanel({ epoch, machine, api = machines }: { epoch: string; machine: MachineView; api?: MachinePluginsApi }) {
  const { t } = useShellLanguage();
  const [view, setView] = useState<MachinePluginsView | null>(null);
  const [problem, setProblem] = useState<Problem>(null);
  const [actionProblem, setActionProblem] = useState<Problem>(null);
  const [workingId, setWorkingId] = useState<string | null>(null);
  const [generation, setGeneration] = useState(0);
  const action = useRef<AbortController | null>(null);
  useEffect(() => () => action.current?.abort(), []);

  useEffect(() => {
    const abort = new AbortController();
    api.plugins({ expectedEpoch: epoch, machineId: machine.id }, { signal: abort.signal }).then(value => {
      if (abort.signal.aborted) return;
      const failed = machinePluginsProblem(value.status);
      if (failed) {
        setView(null);
        setProblem({ key: failed, detail: value.status === "plugins.unsupported" ? null : value.message });
      } else {
        setProblem(null);
        setView(value);
      }
    }, () => {
      if (!abort.signal.aborted) {
        setView(null);
        setProblem({ key: "The machine does not answer: it is offline." });
      }
    });
    return () => abort.abort();
  }, [api, epoch, machine.id, machine.state, generation]);

  const busy = workingId !== null;
  const refreshing = workingId === "";
  const canChange = machine.paired && machine.channel !== "relayed" && view?.started;

  async function change(plugin?: MachinePluginView, enabled?: boolean) {
    if (!canChange || action.current) return;
    const abort = new AbortController();
    action.current = abort;
    setWorkingId(plugin?.id ?? "");
    setActionProblem(null);
    const request = { expectedEpoch: epoch, machineId: machine.id };
    const options = { signal: abort.signal };
    try {
      const result = !plugin ? await api.refreshPlugins(request, options)
        : enabled === undefined ? await api.reloadPlugin({ ...request, id: plugin.id, force: false }, options)
        : await api.setPluginEnabled({ ...request, id: plugin.id, enabled }, options);
      if (abort.signal.aborted) return;
      const failed = machinePluginsProblem(result.status);
      if (failed) setActionProblem({ key: failed, detail: result.message });
      else if ("changes" in result) {
        const broken = result.changes.filter(item => item.change === "build_failed" || item.change === "start_failed");
        if (broken.length > 0) setActionProblem({
          key: "Some plugins failed to build or start on this machine.",
          detail: broken.map(item => item.message ? `${item.id}: ${item.message}` : item.id).join(" · "),
        });
      } else if (result.change === "build_failed" || result.change === "start_failed" || (enabled === undefined && result.change === "disabled")) {
        setActionProblem({
          key: enabled === undefined ? "The plugin build or reload failed on this machine." : "The plugin did not start on this machine.",
          detail: result.message, errors: result.plugin?.errors,
        });
      }
    } catch {
      if (!abort.signal.aborted) setActionProblem({ key: "The machine does not answer: it is offline." });
    } finally {
      if (!abort.signal.aborted) {
        action.current = null;
        setWorkingId(null);
        setGeneration(value => value + 1);
      }
    }
  }

  const plugins = view ? orderedMachinePlugins(view.plugins) : [];
  return <section className="machine-section machine-plugins-section" aria-label={t("Plugins")}>
    <div className="machine-section-head">
      <h2>{t("Plugins")}</h2>
      {view?.started && <Button size="small" icon={refreshing ? <ActivitySpinner size={13} /> : <AppIcon name="refresh" size={13} />}
        disabled={!canChange || busy} onClick={() => void change()}>{t("Refresh")}</Button>}
    </div>
    <p className="muted-text">{t("The plugins of {name}: built-in plugins and local source plugins. UI-only plugins do not run on a headless node; Git plugins require interactive verification.", { name: machine.name })}</p>
    {problem && <Callout compact intent="warning" role="alert">{t(problem.key)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    {actionProblem && <Callout compact intent="warning" role="alert" className="machine-plugin-action-problem">
      {t(actionProblem.key)}
      {actionProblem.detail && <div className="muted-text">{actionProblem.detail}</div>}
      {actionProblem.errors && actionProblem.errors.length > 0 && <pre className="machine-plugin-errors">{actionProblem.errors.join("\n")}</pre>}
    </Callout>}
    {view && !machine.paired && <Callout compact intent="primary" className="machine-paired-only">
      {t("This computer reaches {name} through your server: it sees its plugins, but only a computer paired with {name} enables, disables, builds or reloads them. To do it from this one, run altanode pair --manage on {name}, then paste the link in Pair a machine… here.", { name: machine.name })}
    </Callout>}
    {view && machine.paired && machine.channel === "relayed" && <Callout compact intent="primary" className="machine-paired-only">
      {t("Connect directly to {name} to change plugins.", { name: machine.name })}
    </Callout>}
    {view && !view.started && <Callout compact intent="warning" role="status">{t("Plugins are turned off on this machine.")}</Callout>}
    {view?.problems.map(text => <Callout key={text} compact intent="warning">{text}</Callout>)}
    {!view && !problem && <ActivitySpinner size={14} />}
    {view && plugins.length === 0 && <p className="muted-text machine-empty">{t("No plugin found on {name}.", { name: machine.name })}</p>}
    {plugins.length > 0 && <ul className="machine-plugins">{plugins.map(plugin => {
      const state = machinePluginState(plugin);
      const isWorking = workingId === plugin.id;
      const meta = [plugin.version && `v${plugin.version}`, plugin.path, plugin.repo].filter(Boolean).join(" · ");
      return <li key={`${plugin.scope}:${plugin.origin}:${plugin.id}`} data-plugin={plugin.id} data-state={state} data-origin={plugin.origin}>
        <span className="machine-plugin-main">
          <span className="machine-plugin-title">
            <strong>{plugin.name}</strong>
            {plugin.name.toLowerCase() !== plugin.id.toLowerCase() && <code className="muted-text">{plugin.id}</code>}
            <Tag minimal round intent={machinePluginStateIntent(state)}>{t(machinePluginStateLabel(state))}</Tag>
            <Tag minimal round>{t(machinePluginOriginLabel(plugin.origin))}</Tag>
            {plugin.sourceChanged && <Tag minimal round intent="warning">{t("Source changed")}</Tag>}
          </span>
          {plugin.description && <small className="muted-text">{plugin.description}</small>}
          {meta && <small className="muted-text machine-plugin-meta">{meta}</small>}
          {plugin.detail && !plugin.errors.includes(plugin.detail) && <small className={state === "failed" ? "machine-plugin-problem" : "muted-text"}>{plugin.detail}</small>}
          {plugin.diagnostics.filter(text => text !== plugin.detail).map(text => <small key={text} className="muted-text">{text}</small>)}
          {plugin.errors.length > 0 && <pre className="machine-plugin-errors">{plugin.errors.join("\n")}</pre>}
        </span>
        <span className="machine-plugin-actions">
          {plugin.canBuild && <Button size="small" intent={state === "failed" || plugin.sourceChanged ? "primary" : undefined}
            icon={isWorking ? <ActivitySpinner size={13} /> : <AppIcon name="refresh" size={13} />}
            disabled={!canChange || busy} aria-label={`${t("Build and reload")} — ${plugin.name}`} text={t("Build and reload")} onClick={() => void change(plugin)} />}
          {plugin.canToggle && <Switch className="machine-plugin-switch" checked={plugin.enabled} disabled={!canChange || busy}
            aria-label={plugin.name} onChange={event => void change(plugin, event.currentTarget.checked)} />}
        </span>
      </li>;
    })}</ul>}
  </section>;
}
