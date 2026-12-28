import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { MachinePluginView, MachineView } from "#neoastra";
import { locales, translate } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import {
  machinePluginOriginLabel,
  machinePluginState,
  machinePluginStateIntent,
  machinePluginStateLabel,
  machinePluginsProblem,
  orderedMachinePlugins,
} from "./machinePluginsModel";
import { MachinePlugins } from "./MachinePlugins";

const plugin = (overrides: Partial<MachinePluginView>): MachinePluginView => ({
  id: "demo",
  name: "Demo",
  description: null,
  origin: "local",
  scope: "global",
  enabled: true,
  state: "running",
  canBuild: true,
  canToggle: true,
  sourceChanged: false,
  detail: null,
  errors: [],
  diagnostics: [],
  ...overrides,
});

const machine: MachineView = {
  id: "m1",
  name: "build-box",
  state: "online",
  os: "linux",
  version: "5.5.0",
  address: "build-box:2585",
  fingerprint: "ABCD",
  words: "apple river stone",
  sessions: 0,
  lastSeen: null,
  problem: null,
  permissions: ["view", "drive", "start", "manage"],
  pairedAt: "2026-12-01T00:00:00Z",
  paired: true,
  channel: "direct",
  tags: [],
  working: null,
  queued: null,
  sessionLimit: null,
  serversToJoin: [],
};

test("machine plugin states, origins and error codes map cleanly and translate in every locale", () => {
  assert.equal(machinePluginState({ state: "running" }), "running");
  assert.equal(machinePluginState({ state: "failed" }), "failed");
  assert.equal(machinePluginState({ state: "unsupported" }), "unsupported");
  assert.equal(machinePluginState({ state: "approval_required" }), "approval_required");
  assert.equal(machinePluginState({ state: "disabled" }), "disabled");
  assert.equal(machinePluginState({ state: "something_else" }), "stopped");

  assert.equal(machinePluginStateIntent("running"), "success");
  assert.equal(machinePluginStateIntent("failed"), "danger");
  assert.equal(machinePluginStateIntent("unsupported"), "warning");
  assert.equal(machinePluginStateIntent("approval_required"), "warning");
  assert.equal(machinePluginStateIntent("disabled"), "none");

  assert.equal(machinePluginsProblem("ok"), null);
  assert.equal(machinePluginsProblem("plugins.unsupported"), "This machine does not manage plugins remotely: update CodeAlta Node there.");
  assert.equal(machinePluginsProblem("plugins.unavailable"), "Plugins are turned off on this machine.");
  assert.equal(machinePluginsProblem("plugin.not_found"), "The machine no longer has that plugin.");
  assert.equal(machinePluginsProblem("plugin.running"), "Stop running provider sessions using this plugin before disabling or reloading it.");
  assert.equal(machinePluginsProblem("plugin.read_only"), "This plugin cannot be changed or built on a headless node.");
  assert.equal(machinePluginsProblem("offline"), "The machine does not answer: it is offline.");

  for (const locale of locales) {
    for (const state of ["running", "disabled", "failed", "unsupported", "stopped", "approval_required"] as const) {
      assert.ok(translate(locale, machinePluginStateLabel(state)).length > 0);
    }
    for (const origin of ["builtin", "local", "git", "config"]) {
      assert.ok(translate(locale, machinePluginOriginLabel(origin)).length > 0);
    }
  }
});

test("orderedMachinePlugins puts local source plugins first, then git, then built-in, then config", () => {
  const ordered = orderedMachinePlugins([
    plugin({ id: "cfg", name: "Cfg", origin: "config" }),
    plugin({ id: "jira", name: "Jira", origin: "builtin" }),
    plugin({ id: "git", name: "Git", origin: "builtin" }),
    plugin({ id: "ext", name: "Ext", origin: "git" }),
    plugin({ id: "zeta", name: "Zeta", origin: "local" }),
    plugin({ id: "alpha", name: "Alpha", origin: "local" }),
  ]);
  assert.deepEqual(ordered.map(item => item.id), ["alpha", "zeta", "ext", "git", "jira", "cfg"]);
});

test("MachinePlugins renders cleanly in SSR with expected heading and description", () => {
  const markup = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale: "en", choice: "en", setLanguage: () => {} } },
    createElement(MachinePlugins, {
      epoch: "e1",
      machine,
      api: {
        plugins: async () => ({ status: "ok", message: null, started: true, pluginsDirectory: "/home/me/.alta/plugins", plugins: [], problems: [] }),
        setPluginEnabled: async () => ({ status: "ok", message: null, change: "started", plugin: null }),
        buildPlugin: async () => ({ status: "ok", message: null, change: "built", plugin: null }),
        reloadPlugin: async () => ({ status: "ok", message: null, change: "reloaded", plugin: null }),
        refreshPlugins: async () => ({ status: "ok", message: null, changes: [], unchanged: 0 }),
      },
    })));
  assert.ok(markup.includes("Plugins"));
  assert.ok(markup.includes("build-box"));
});
