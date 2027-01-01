import assert from "node:assert/strict";
import test from "node:test";
import { renderToStaticMarkup } from "react-dom/server";
import { AppearanceSettings } from "./AppearanceSettings";
import { createAppearancePreview } from "./appearancePreview";
import type { ColorSchemeLibrary } from "./colorSchemeLibrary";
import { colorSchemeOf, defaultColorScheme } from "./colorSchemes";
import { GeneralSettings } from "./GeneralSettings";
import { PermissionSettings } from "./PermissionSettings";
import { builtInSettings } from "./settings/settingsCatalog";
import type { SettingValueSource } from "./settings/settingValues";

const library: ColorSchemeLibrary = { status: "ok", directory: null, problems: [], reload: async () => {},
  reveal: async () => ({ status: "unavailable", message: null }), save: async () => ({ status: "unavailable", id: null, message: null }),
  remove: async () => ({ status: "unavailable", message: null }) };
const noop = () => {};

test("Appearance, General and Permissions preferences each have exactly one home", () => {
  const appearance = renderToStaticMarkup(<AppearanceSettings theme="dark" setTheme={noop} darker setDarker={noop}
    sort="recent" setSort={noop} desktopCollapsed setDesktopCollapsed={noop} recentSessionCount={17} setRecentSessionCount={noop}
    subAgentCount={9} setSubAgentCount={noop} titleBarButtons="auto" setTitleBarButtons={noop} sessionWidth={75} setSessionWidth={noop} notices={{}}
    schemes={{ colorScheme: defaultColorScheme, setColorScheme: noop, shownScheme: colorSchemeOf(defaultColorScheme), variant: "darker",
      customSchemes: [], library, preview: createAppearancePreview(), platform: null }} />);
  const general = renderToStaticMarkup(<GeneralSettings remoteControl={{ reconnect: true, set: noop }}
    closing={{ behavior: "keep", platform: "windows", set: noop }} keepAwake={{ on: true, set: noop }}
    turnAlerts={{ mode: "all", platform: "windows", set: noop }} promptPopupDelay={{ milliseconds: 250, set: noop }} />);
  const permissions = renderToStaticMarkup(<PermissionSettings permissions={null} confirms={{ sessionDelete: false, projectArchive: false, pluginStop: false, set: noop }} />);
  const homes = [
    [appearance, ["Theme", "Darker dark theme", "Color scheme", "Sort projects", "Recent session display count (1–50)",
      "Sub-agent display count (1–50)", "Collapse desktop project rail", "Title bar buttons", "Width of the conversation", "Entry appearance", "Changes are shown", "Code font", "Prompt font"]],
    [general, ["Language", "Show the welcome page at startup", "Animate the welcome page", "Turn Remote Control back on when CodeAlta starts", "When the window is closed",
      "Keep computer awake when CodeAlta is running", "When a session is done or waits for you", "Popup trigger delay (ms)"]],
    [permissions, ["Ask before deleting a session", "Ask before archiving a project"]],
  ] as const;
  for (const [home, labels] of homes) for (const label of labels) {
    const field = new RegExp(`(?:<label|<span class="settings-field-label")[^>]*>${label.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}<`, "g");
    assert.equal([...home.matchAll(field)].length, 1, label);
    for (const [other] of homes) if (home !== other) assert.equal([...other.matchAll(field)].length, 0, label);
  }
  for (const title of ["Theme and colors", "Fonts", "Explorer", "Title bar", "Conversation and changes"]) assert.ok(appearance.includes(`>${title}</h2>`));
  for (const title of ["Language", "Welcome page", "Startup and closing", "Notifications", "Prompt"]) assert.ok(general.includes(`>${title}</h2>`));
  assert.match(permissions, /Agent permissions<\/h2>/);
  assert.match(permissions, /Confirmations<\/h2>/);
  assert.match(permissions.match(/<select[^>]*id="settings-permission-mode"[^>]*>/)![0], /disabled/);
  for (const id of ["settings-confirm-session-delete", "settings-confirm-project-archive"]) {
    assert.match(permissions, new RegExp(`id="${id}"`));
    assert.doesNotMatch(permissions.match(new RegExp(`<input[^>]*id="${id}"[^>]*>`))![0], /disabled/);
  }
});

test("General leaves unavailable shell controls out without hiding local welcome preferences", () => {
  const general = renderToStaticMarkup(<GeneralSettings remoteControl={null} closing={null} keepAwake={null} promptPopupDelay={null} />);
  assert.doesNotMatch(general, /settings-reconnect-remote-control|settings-on-close|settings-keep-awake|settings-turn-alerts|settings-prompt-popup-delay/);
  assert.match(general, /settings-language/);
  assert.match(general, /settings-landing-startup/);
  assert.match(general, /settings-landing-animation/);
  assert.doesNotMatch(general, /settings-instance-title/);
});

test("General shows GPU rendering with the way out of a frozen window, only where the host offers it", () => {
  const entry = builtInSettings.find(setting => setting.id === "general.gpu_rendering")!;
  const source: SettingValueSource = { get: async () => ({ status: "ok", value: "auto", source: "default", message: null, choices: null }),
    set: async () => ({ status: "ok", value: null, previous: null, message: null }) };
  const general = renderToStaticMarkup(<GeneralSettings gpuRendering={{ entry, source }} />);
  assert.match(general, />Graphics<\/h2>/);
  assert.match(general, /data-setting="general.gpu_rendering"/);
  assert.match(general, /alta --no-gpu/);
  assert.match(general, /Applies at next startup/);
  assert.doesNotMatch(renderToStaticMarkup(<GeneralSettings />), /GPU rendering/);
});

test("General shows the id of this instance with the warning that it is public", () => {
  const entry = builtInSettings.find(setting => setting.id === "instance.id")!;
  const source: SettingValueSource = { get: async () => ({ status: "ok", value: "worker-ab12", source: "user", message: null, choices: null }),
    set: async () => ({ status: "ok", value: null, previous: null, message: null }) };
  const general = renderToStaticMarkup(<GeneralSettings instance={{ entry, source }} />);
  assert.match(general, />This instance<\/h2>/);
  assert.match(general, /data-setting="instance.id"/);
  assert.match(general, /It is public: everyone who can see the repository sees it in its labels and git refs\./);
});

test("the alerts of the sessions name the mark of the application as each platform shows it", () => {
  const choices = (platform: string, mode: "all" | "mark" | "off" = "all") => [...renderToStaticMarkup(<GeneralSettings turnAlerts={{ mode, platform, set: noop }} />)
    .matchAll(/<option value="([a-z]+)"[^>]*>([^<]+)</g)].filter(match => ["all", "mark", "off"].includes(match[1])).map(match => `${match[1]}=${match[2]}`);
  assert.deepEqual(choices("macos"), ["all=Notification and Dock badge", "mark=Dock badge only", "off=Off"]);
  assert.deepEqual(choices("windows"), ["all=Notification and taskbar badge", "mark=Taskbar badge only", "off=Off"]);
  assert.deepEqual(choices("linux"), ["all=Notification and launcher badge", "mark=Launcher badge only", "off=Off"]);
  const off = renderToStaticMarkup(<GeneralSettings turnAlerts={{ mode: "off", platform: "macos", set: noop }} />);
  assert.match(off, /CodeAlta does not tell you when a session is done or waits for you while it is in the background\./);
});
