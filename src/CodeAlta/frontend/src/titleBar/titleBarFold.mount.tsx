// Disposable page: the title bar actions with SessionTabStrip, zoom, and plugin buttons to verify fold, peek,
// touch, keyboard order, Escape consumption, narrow plugin attention, and crowded-tab synchronization.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { Button } from "@blueprintjs/core";
import { Model } from "flexlayout-react";
import type { WorkspaceSnapshot } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { ShellLanguageContext } from "../shellLanguage";
import { SessionTabStrip } from "../SessionTabStrip";
import { createSessionTabModel } from "../sessionTabLayout";
import { emptySessionTabs } from "../sessionTabs";
import { fileNodeId, type FileTab, type FileTabs } from "../fileTabs";
import { WindowZoom } from "../WindowZoom";
import { dragRegionRules } from "../regionChurn";
import { TitleBarActions } from "./TitleBarActions";
import type { TitleBarButtons } from "./titleBarFold";
import { PluginButtons } from "../pluginButtons/PluginButtons";
import { PluginButtonsContext, createHiddenButtons, type PluginButtonsHost } from "../pluginButtons/pluginButtonModel";

const dragSheet = new CSSStyleSheet();
dragSheet.replaceSync(dragRegionRules);
document.adoptedStyleSheets = [...document.adoptedStyleSheets, dragSheet];

const projects = [
  { id: "p1", name: "Alpha", path: "/fixture/p1", archived: false },
  { id: "p2", name: "Beta", path: "/fixture/p2", archived: false },
];
const snapshot: WorkspaceSnapshot = { configured: true, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false, projects, sessions: [] };
const open: FileTab[] = projects.map(project => ({ projectId: project.id, projectPath: project.path, view: "editor" as const }));
const files: FileTabs = { open, active: open[0], closed: [] };
const sessions = emptySessionTabs();

const pluginButtons = [
  { id: "p.alerts/alerts", pluginKey: "alerts", pluginId: "p.alerts", plugin: "Alerts", buttonId: "alerts", place: "TitleBar", label: "Alerts", tooltip: "Alerts",
    icon: "bell", iconData: null, commandId: "alerts.open", canvas: null, canvasScope: null, badge: "count", count: 3, tone: "Warning", disabled: false, hidden: false },
  { id: "p.stats/stats", pluginKey: "stats", pluginId: "p.stats", plugin: "Stats", buttonId: "stats", place: "TitleBar", label: "Stats", tooltip: "Stats",
    icon: "chart-column", iconData: null, commandId: "stats.open", canvas: null, canvasScope: null, badge: "none", count: 0, tone: "Info", disabled: false, hidden: false },
];

const hidden = createHiddenButtons(null);
const pluginHost: PluginButtonsHost = {
  epoch: "test-epoch",
  spaceId: "default",
  hidden,
  api: { buttons: async request => ({ status: "ok", place: request.place, buttons: pluginButtons }) as never },
  isActive: () => false,
  activate: () => { },
};

let windowEscapes = 0;
window.addEventListener("keydown", event => {
  if (event.key === "Escape" && !event.defaultPrevented) {
    windowEscapes++;
    (document.activeElement as HTMLElement | null)?.blur();
  }
});

function Fixture() {
  const [layout] = useState(() => {
    const json = createSessionTabModel().toJson();
    // Right pane is sized near the 200px crowded threshold when actions are shown vs folded.
    json.layout.children = [
      { type: "tabset", id: "pane-left", weight: 55, active: true, selected: 0,
        children: [{ type: "tab", id: fileNodeId(open[0]), name: "editor", component: "editor" }] },
      { type: "tabset", id: "pane-right", weight: 45, active: false, selected: 0,
        children: [{ type: "tab", id: fileNodeId(open[1]), name: "editor", component: "editor" }] },
    ];
    return Model.fromJson(json);
  });
  const [mode, setMode] = useState<TitleBarButtons>("auto");
  const [zoom, setZoom] = useState(100);
  const [showZoom, setShowZoom] = useState(true);
  const [showOverflowButton, setShowOverflowButton] = useState(false);
  Object.assign(window, {
    titleBarFixture: {
      setMode,
      setZoom,
      setShowZoom,
      setShowOverflowButton,
      getWindowEscapes: () => windowEscapes,
      resetWindowEscapes: () => { windowEscapes = 0; },
    },
  });
  return <PluginButtonsContext.Provider value={pluginHost}>
    <div className="ide-shell" data-window-zoom={showZoom ? "" : undefined} style={{ position: "relative", width: "100vw", height: "100vh" }}>
      <div className="workspace-shell" style={{ position: "relative", width: "100%", height: "100%" }}>
        {/* Placed before the dock in DOM order, matching main.tsx so keyboard order and app-region ordering match production. */}
        <TitleBarActions mode={mode}>
          {showOverflowButton && <Button variant="minimal" size="small" className="fleet-approvals-button" icon={<AppIcon name="server" size={16} />} aria-label="Fleet" />}
          <PluginButtons place="TitleBar" context={{ projectId: "p1", sessionId: null }} />
          <Button variant="minimal" size="small" className="home-open" icon={<AppIcon name="home" size={16} />} aria-label="Home" />
          <Button variant="minimal" size="small" className="documentation-open" icon={<AppIcon name="documentation" size={16} />} aria-label="Documentation" />
          {showZoom && <WindowZoom zoom={zoom} run={() => { }} />}
          <Button variant="minimal" size="small" className="theme-switch" icon={<AppIcon name="themeDark" size={16} />} aria-label="Theme" />
        </TitleBarActions>
        <main className="content" style={{ gridArea: "content", display: "flex", flexDirection: "column", minWidth: 0, minHeight: 0, width: "100%", height: "100%" }}>
          <SessionTabStrip layout={layout} state={sessions} snapshot={snapshot} files={files} capture={() => () => true}
            select={() => { }} close={() => { }} reopen={() => { }} renderFile={tab => <div>{tab.projectId}</div>}>New session</SessionTabStrip>
        </main>
      </div>
    </div>
  </PluginButtonsContext.Provider>;
}

document.documentElement.style.setProperty("--neoastra-titlebar-inset-right", "138px");
document.documentElement.dataset.theme = "dark";
document.documentElement.classList.add("bp6-dark");
createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}><Fixture /></ShellLanguageContext.Provider>
</StrictMode>);
