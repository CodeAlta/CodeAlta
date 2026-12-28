import type { MachinePluginView } from "#neoastra";
import type { MessageKey } from "../localization";
import { managementProblem } from "./machineManagement";

/** Known runtime states of a plugin on a remote machine. */
export type MachinePluginState = "running" | "disabled" | "failed" | "unsupported" | "stopped" | "approval_required";

/** Normalizes a plugin state reported by a machine. */
export function machinePluginState(plugin: Pick<MachinePluginView, "state">): MachinePluginState {
  switch (plugin.state) {
    case "running":
    case "disabled":
    case "failed":
    case "unsupported":
    case "approval_required":
      return plugin.state;
    default:
      return "stopped";
  }
}

/** Label for a plugin state on a machine. */
export function machinePluginStateLabel(state: MachinePluginState): MessageKey {
  switch (state) {
    case "running": return "Running";
    case "disabled": return "Off";
    case "failed": return "Failed";
    case "unsupported": return "Unsupported";
    case "approval_required": return "Needs approval";
    default: return "Stopped";
  }
}

/** Blueprint tag intent for a plugin state on a machine. */
export function machinePluginStateIntent(state: MachinePluginState): "success" | "danger" | "warning" | "none" {
  switch (state) {
    case "running": return "success";
    case "failed": return "danger";
    case "unsupported":
    case "approval_required":
      return "warning";
    default:
      return "none";
  }
}

/** Label for a plugin origin on a machine. */
export function machinePluginOriginLabel(origin: string): MessageKey {
  switch (origin) {
    case "builtin": return "Built-in";
    case "local": return "Source";
    case "git": return "Git";
    default: return "Configured";
  }
}

/** Maps a machine plugin RPC status code to a user-facing message key, or null for ok. */
export function machinePluginsProblem(status: string): MessageKey | null {
  switch (status) {
    case "ok": return null;
    case "plugins.unsupported": return "This machine does not manage plugins remotely: update CodeAlta Node there.";
    case "plugins.unavailable": return "Plugins are turned off on this machine.";
    case "plugin.not_found": return "The machine no longer has that plugin.";
    case "plugin.running": return "Stop running provider sessions using this plugin before disabling or reloading it.";
    case "plugin.read_only": return "This plugin cannot be changed or built on a headless node.";
    default: return managementProblem(status);
  }
}

/** Orders machine plugins: local source plugins first, then Git plugins, then built-ins, then config-only entries. */
export function orderedMachinePlugins(plugins: readonly MachinePluginView[]): MachinePluginView[] {
  const rank = (origin: string) => origin === "local" ? 0 : origin === "git" ? 1 : origin === "builtin" ? 2 : 3;
  return [...plugins].sort((left, right) =>
    rank(left.origin) - rank(right.origin)
    || left.name.localeCompare(right.name, undefined, { sensitivity: "base" })
    || left.id.localeCompare(right.id, undefined, { sensitivity: "base" }));
}
