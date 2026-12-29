import assert from "node:assert/strict";
import test from "node:test";
import { builtInSettings } from "./settingsCatalog";
import { foldText, groupResults, matchCounts, searchSettings, settingResults } from "./settingsSearch";

const ids = (query: string, locale = "en") => searchSettings(builtInSettings, query, locale).settings.map(match => match.entry.id);

test("a word of the label finds a setting before a word of its help or of its page", () => {
  const found = ids("title");
  const inLabel = (id: string) => /title/i.test(builtInSettings.find(entry => entry.id === id)!.label);
  const labelled = found.filter(inLabel);
  assert.deepEqual(found.slice(0, labelled.length), labelled, "the labels first");
  assert.ok(labelled.includes("sessions.title"));
  assert.ok(ids("keep awake").includes("general.keep_awake"));
  assert.deepEqual(ids("zzzz"), []);
});

test("every word must be found, in any text of the setting", () => {
  assert.deepEqual(ids("suggest prompt"), ["sessions.prompt_suggestions"]);
  assert.ok(!ids("suggest worktree").length);
});

test("the shown language and English both find a setting, accents aside", () => {
  assert.ok(ids("thème", "fr").includes("appearance.theme"), "in French");
  assert.ok(ids("theme", "fr").includes("appearance.theme"), "without the accent");
  assert.ok(ids("theme", "ja").includes("appearance.theme"), "in English whatever the language shown");
  assert.equal(foldText("Paramètres"), "parametres");
});

test("keywords find what its label does not say", () => {
  assert.ok(ids("dark mode").includes("appearance.theme"));
  assert.ok(ids("tailscale").includes("mcp_host.tailnet"));
});

test("pages are found by their name and their words; the results group by page in the order of the navigation", () => {
  const result = searchSettings(builtInSettings, "providers", "en");
  assert.equal(result.pages[0]?.page.id, "providers");
  const fallback = searchSettings(builtInSettings, "fallback", "en");
  const groups = groupResults(fallback, builtInSettings);
  assert.equal(groups[0].page, "models");
  assert.deepEqual(groups[0].settings.map(entry => entry.id).slice(0, 2), ["models.fallback.enabled", "models.fallback.on_quota"], "in the order of the page");
  const counts = matchCounts(fallback);
  assert.ok((counts.get("models") ?? 0) >= 5);
});

test("Secrets and environment is found by what it holds, and each of its tabs by its own words", () => {
  for (const query of ["secret", "vault", "variable", "environment variable", "env"])
    assert.ok(searchSettings(builtInSettings, query, "en").pages.some(match => match.page.id === "secrets"), `the page, by "${query}"`);
  assert.equal(searchSettings(builtInSettings, "secrets and environment", "en").pages[0]?.page.id, "secrets");
  assert.ok(ids("environment variable").includes("secrets.environment"));
  assert.ok(ids("vault").includes("secrets.vaults"));
  assert.ok(ids("variables").includes("secrets.variables"));
  assert.ok(ids("gh_token").includes("secrets.environment"), "the variable people look for");
  const opened: string[] = [];
  const results = settingResults(builtInSettings, "environment variables of projects", "en", (page, setting) => opened.push(`${page}/${setting ?? ""}`));
  assert.equal(results[0].path, "Agent & models › Secrets and environment");
  results[0].run();
  assert.deepEqual(opened, ["secrets/secrets.environment"], "which opens the page on its Environment tab");
});

test("a setting that is not here is not found", () => {
  const entries = builtInSettings.map(entry => entry.id === "general.keep_awake" ? { ...entry, available: false } : entry);
  assert.ok(!searchSettings(entries, "keep awake", "en").settings.some(match => match.entry.id === "general.keep_awake"));
});

test("the search of the window gets the settings and the pages, and opens them", () => {
  const opened: string[] = [];
  const results = settingResults(builtInSettings, "keep awake", "en", (page, setting) => opened.push(`${page}/${setting ?? ""}`));
  assert.equal(results[0].label, "Keep computer awake when CodeAlta is running");
  assert.equal(results[0].path, "Personalization › General");
  results[0].run();
  assert.deepEqual(opened, ["general/general.keep_awake"]);
});

test("Fleet pages, per-feature log levels, and newly indexed settings are found by search", () => {
  assert.ok(ids("kill switch").includes("fleet_policies.kill_switch"));
  assert.ok(ids("receive moved sessions").includes("machines.receive_moves"));
  assert.ok(ids("llama.cpp").includes("model_servers.builds"));
  assert.ok(ids("verify the chain").includes("fleet_audit.verify_chain"));
  assert.ok(ids("recovery key").includes("fleet_server.recovery"));
  assert.ok(ids("plans folder").includes("work_items.plans_folder"));
  assert.ok(ids("plans_folder").includes("work_items.plans_folder"));
  assert.ok(ids("git log level").includes("logging.features.git"));
  assert.ok(ids("show other spaces").includes("spaces.show_others"));
  assert.ok(ids("spaces adaptive").includes("spaces.adaptive"));
  assert.ok(ids("spaces critics").includes("spaces.adaptive"));
  assert.ok(ids("spaces co-author").includes("spaces.attribution"));
  assert.ok(ids("spaces external writing").includes("spaces.attribution"));
  assert.ok(ids("release notes").includes("about.release_notes.hide_on_startup"));
  assert.ok(ids("check connection").includes("network.connection_check"));
  assert.ok(ids("client configuration").includes("mcp_host.client_configuration"));
  assert.ok(ids("popup delay").includes("general.prompt_popup_delay"));
  assert.ok(ids("slash").includes("general.prompt_popup_delay"));
  assert.ok(searchSettings(builtInSettings, "policies", "en").pages.some(match => match.page.id === "fleetPolicies"));
  assert.ok(searchSettings(builtInSettings, "audit log", "en").pages.some(match => match.page.id === "fleetAudit"));
});

test("active plugin settings pages are found in Settings search and Global Search", () => {
  const pluginPages = [
    { id: "plugin/builtin:browser/browser-settings", title: "Browser", description: "Configure browser automation", icon: "globe", pluginKey: "builtin:browser" },
    { id: "plugin/builtin:mobile/mobile-settings", title: "Mobile", description: "Connect a phone to CodeAlta", icon: "mobile", pluginKey: "builtin:mobile" },
    { id: "plugin/acme-sync", title: "Acme Sync", description: "Sync workspace bookmarks", icon: null, pluginKey: "acme-sync" },
  ];
  const browser = searchSettings(builtInSettings, "browser", "en", pluginPages);
  assert.ok(browser.pages.some(match => match.page.id === "plugin/builtin:browser/browser-settings" && match.page.dynamic));
  const counts = matchCounts(browser);
  assert.ok(counts.has("plugin/builtin:browser/browser-settings"));

  const opened: string[] = [];
  const global = settingResults(builtInSettings, "acme sync", "en", (page, setting) => opened.push(`${page}/${setting ?? ""}`), pluginPages);
  assert.equal(global[0]?.label, "Acme Sync");
  assert.equal(global[0]?.path, "Settings › Extensions");
  global[0]?.run();
  assert.deepEqual(opened, ["plugin/acme-sync/"]);

  // An exact plugin-page title stays #1 in Global Search even when the plugin contributes 6+ settings on that page.
  const mobileEntries = [
    ...builtInSettings,
    ...["connect_phone", "provider", "own_address", "port", "https_port", "show_other_machines", "reset_access"].map(key => ({
      id: `plugins.mobile.${key}`, page: "plugin/builtin:mobile/mobile-settings", section: "Connection", label: `Mobile ${key}`,
      help: null, keywords: ["mobile"], kind: "complex" as const, choices: [], minimum: null, maximum: null, defaultValue: null,
      owner: "plugin" as const, writable: false, agents: "read" as const, scopes: ["user"] as const, applies: "now" as const,
      managedBy: null, available: true, builtIn: true, plugin: "mobile", pluginName: "Mobile", project: null,
    })),
  ];
  const mobileResults = settingResults(mobileEntries, "Mobile", "en", () => {}, pluginPages);
  assert.equal(mobileResults[0]?.key, "settings-page:plugin/builtin:mobile/mobile-settings");
  assert.equal(mobileResults[0]?.page, true);
});
