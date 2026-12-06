import { Actions, DockLocation, Model, RowNode, TabNode, TabSetNode, type Action, type IJsonRowNode, type Node as LayoutNode } from "flexlayout-react";
import type { WorkspaceSnapshot } from "#neoastra";
import { draftKey, draftTabLimit, draftTabOf, hasDraftTab, isPreviewTab, openSessionTab, reconcileSessionTabs, resolveDraftTab, resolveSessionTab, selectedTab, sessionTabLimit, singleSessionTab, tabKey,
  type DraftTab, type SessionTab, type SessionTabMode, type SessionTabs } from "./sessionTabs";
import { emptyFileTabs, fileNodeId, fileTabLimit, isArtifactTab, isBrowserTab, isChangesTab, isClaudeCodeTab, isTerminalTab, sameFileTab, type FileTab, type FileTabs } from "./fileTabs";

const panelId = "session-tabs-panel";
// Presentation only: never persisted in the session list, recent history or draft owners.
export const sessionDraftNodeId = "session-draft";
export const sessionNodeId = (tab: SessionTab) => `session:${tabKey(tab)}`;
/** The node of the new-session prompt of a scope that has a tab of its own. */
export const draftNodeId = (draft: DraftTab) => `draft:${draftKey(draft)}`;

/**
 * The tabs as the dock shows them: the tabs of the window, and `scope`, the scope whose new-session prompt is the one
 * shown when no session is. That prompt is in the tab of its own when its scope has one, in the transient one otherwise.
 * With `single` the sessions share one tab: the session shown or that prompt, and nothing in it is transient.
 */
export type SessionTabView = SessionTabs & Readonly<{ scope?: DraftTab | null; single?: boolean;
  /** No tab for the prompt of a new session: a secondary window, which starts no session, while it holds other tabs. */
  noPrompt?: boolean }>;
/** The node that shows the new-session prompt when no session is shown: the tab of the scope, or the transient one. */
export const shownDraftNodeId = (state: SessionTabView) => state.scope && hasDraftTab(state, state.scope) ? draftNodeId(state.scope) : sessionDraftNodeId;

/** Whether the dock shows the transient new-session prompt as a tab. */
export const hasTransientDraft = (state: SessionTabView) => !state.active && !state.noPrompt && shownDraftNodeId(state) === sessionDraftNodeId;

// Project App's selection synchronously: its persistence effect can lag a render.
// Never rebind an invalid formerly active identity to a reused session ID.
// A selected session that has no tab yet is looked at: it takes the transient tab, unless it is opened to be kept.
// With a single tab (`single`) the selected session is the only one open, and the prompt shown without one leaves none.
export function sessionTabPresentation(state: SessionTabs, snapshot: WorkspaceSnapshot | undefined,
  projectId: string | null, sessionId: string | null, mode: SessionTabMode = "preview"): SessionTabView {
  const single = mode === "single";
  // While the catalog is not read the tabs stay what they are: nothing says yet which session is shown.
  if (!snapshot) return single ? { ...state, active: null, single } : { ...state, active: null };
  const shape = (view: SessionTabView): SessionTabView => single ? { ...singleSessionTab(view), single } : view;
  const valid = reconcileSessionTabs(state, snapshot);
  const scope = draftTabOf(snapshot, projectId);
  if (state.active?.sessionId === sessionId && !resolveSessionTab(snapshot, state.active)) return shape({ ...valid, active: null, scope });
  const selected = selectedTab(snapshot, projectId, sessionId);
  return shape({ ...(selected ? openSessionTab(valid, selected, mode) : { ...valid, active: null }), scope });
}

/** The panes of a dock that was never arranged: one, holding every tab. */
const defaultDockLayout = (): IJsonRowNode => ({ type: "row", id: "session-tabs-row", children: [
  { type: "tabset", id: panelId, selected: 0, children: [] },
] });

/** A dock with its panes: `layout` is the arrangement of one that was kept, by default the single pane. */
export function createSessionTabModel(layout: IJsonRowNode = defaultDockLayout()) {
  return Model.fromJson({ global: {
    enableEdgeDock: false, enableEdgeDockIndicators: false,
    tabEnableDrag: true, tabEnableRename: false, tabEnablePin: false,
    tabEnableFloat: false, tabEnableFloatIcon: false,
    tabEnablePopout: false, tabEnablePopoutIcon: false, tabEnablePopoutOverlay: false,
    // Keep file editors and queue dispatchers available; session transcripts mount only in visible tabs.
    tabEnableRenderOnDemand: false, tabEnableScrollbars: false,
    tabSetEnableClose: true, tabSetEnableCloseButton: false, tabSetEnableDeleteWhenEmpty: true,
    tabSetEnableDivide: true, tabSetEnableDrag: false, tabSetEnableDrop: true,
    tabSetEnableMaximize: false, tabSetEnableActiveIcon: false, tabSetEnableTabGroups: false,
  }, borders: [], layout });
}

const noFiles = emptyFileTabs();

// Only public actions; retained nodes (and their factory roots) are never rebuilt.
// The tabs of projects (their code editor, their changes) share the strip: an active one is the selected tab,
// over the session selection. An editor opens in the pane of the tab it was asked from.
// A changes tab opens beside the tab it was asked from: in the pane that already holds one, or in a new pane on
// the right. A terminal opens under it: in the pane that already holds one, or in a new pane at the bottom, a
// third of the height. From there each is a tab like any other and can be moved or closed. The pane of the
// terminals stays theirs: what is opened while the keyboard is in a terminal opens in a pane of the sessions.
//
// One tab is transient: the session that is looked at, or the new-session prompt of the selected scope. The preview of a
// Claude Code conversation is another one: the next preview takes its place, and so does the session it becomes. What becomes
// the transient tab takes the place of the one that leaves, in its pane and at its position, as the preview tab of a
// code editor does; so does the prompt that is given a tab of its own. Nodes say whether they are transient in their
// `config`, which is how the one that leaves is found. The single tab of the sessions is replaced the same way: the
// session or the prompt that takes it is where the one that leaves was.
export function reconcileSessionTabModel(model: Model, state: SessionTabView, label: (tab: SessionTab | null) => string, files: FileTabs = noFiles,
  fileLabel: (file: FileTab) => string = file => file.view, draftLabel: (draft: DraftTab) => string = () => label(null),
  parked: Map<string, BrowserPlace> = new Map()) {
  const open = state.open.slice(0, sessionTabLimit);
  const openFiles = files.open.slice(0, fileTabLimit);
  const drafts = (state.drafts ?? []).slice(0, draftTabLimit);
  const ids = new Set([...open.map(sessionNodeId), ...openFiles.map(fileNodeId), ...drafts.map(draftNodeId)]);
  const shownDraft = shownDraftNodeId(state);
  // The transient prompt: no session is shown, and the prompt of the scope has no tab of its own.
  const transientDraft = hasTransientDraft(state);
  if (transientDraft) ids.add(sessionDraftNodeId);
  const existing: TabNode[] = [];
  model.visitNodes(node => { if (node instanceof TabNode) existing.push(node); });
  const changeIds = new Set(openFiles.filter(isChangesTab).map(fileNodeId));
  const artifactIds = new Set(openFiles.filter(isArtifactTab).map(fileNodeId));
  const browserIds = new Set(openFiles.filter(isBrowserTab).map(fileNodeId));
  const terminalIds = new Set(openFiles.filter(isTerminalTab).map(fileNodeId));
  // The pane a new tab opens in: the active one, unless it holds nothing but terminals; then one that holds something else.
  const terminalsOnly = (pane: TabSetNode) => pane.getChildren().length > 0 && pane.getChildren().every(child => terminalIds.has(child.getId()));
  // The pane of the artifacts stays theirs when a session or new-session prompt opens, with the terminals, browsers and
  // changes shown beside them; so does a pane of terminals. The changes in a pane of their own take a session kept from there.
  const sideOnly = (pane: TabSetNode) => terminalsOnly(pane) || pane.getChildren().some(child => artifactIds.has(child.getId()))
    && pane.getChildren().every(child => terminalIds.has(child.getId()) || artifactIds.has(child.getId()) || browserIds.has(child.getId()) || changeIds.has(child.getId()));
  const home = () => {
    const active = model.getActiveTabset();
    if (active && !terminalsOnly(active)) return active.getId();
    let other: string | undefined;
    model.visitNodes(node => { if (node instanceof TabSetNode && !terminalsOnly(node)) other ??= node.getId(); });
    return other ?? active?.getId() ?? panelId;
  };
  const sessionHome = () => {
    const active = model.getActiveTabset();
    if (active && !sideOnly(active)) return active.getId();
    let other: string | undefined;
    model.visitNodes(node => { if (node instanceof TabSetNode && !sideOnly(node)) other ??= node.getId(); });
    return other ?? home();
  };
  // Where the transient tab that leaves is: what takes its place is added there, once.
  let left = existing.find(node => !ids.has(node.getId()) && node.getConfig()?.preview === true);
  const place = () => {
    const pane = left?.getParent();
    const at = pane instanceof TabSetNode ? { pane: pane.getId(), index: pane.getChildren().indexOf(left!) } : { pane: sessionHome(), index: -1 };
    left = undefined;
    return at;
  };
  // Where the preview of a Claude Code conversation that leaves is: the next preview takes its place, and so does the
  // session that continues it once it is imported.
  let leftConversation = existing.find(node => !ids.has(node.getId()) && node.getConfig()?.claudeCodePreview === true);
  const conversationPlace = () => {
    const pane = leftConversation?.getParent();
    const at = pane instanceof TabSetNode ? { pane: pane.getId(), index: pane.getChildren().indexOf(leftConversation!) } : { pane: sessionHome(), index: -1 };
    leftConversation = undefined;
    return at;
  };
  for (const tab of open) {
    const id = sessionNodeId(tab);
    const name = label(tab);
    const preview = !!state.single || isPreviewTab(state, tab);
    const node = model.getNodeById(id);
    if (!node) {
      const at = preview ? place() : leftConversation ? conversationPlace() : { pane: sessionHome(), index: -1 };
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "session", config: { preview } }, at.pane, DockLocation.CENTER, at.index, false));
    } else if (node instanceof TabNode) {
      if (node.getName() !== name) model.doAction(Actions.renameTab(id, name));
      if ((node.getConfig()?.preview === true) !== preview) model.doAction(Actions.updateNodeAttributes(id, { config: { ...node.getConfig(), preview } }));
    }
  }
  // What is in the transient tab now: the prompt of the scope, or the session that is looked at. A prompt that gets a
  // tab of its own while it is not the one shown is the one that was just left with something typed in it: it takes
  // that place, and what replaced it comes after it.
  const lookedAt = open.find(tab => isPreviewTab(state, tab));
  const replaced = model.getNodeById(transientDraft ? sessionDraftNodeId : lookedAt ? sessionNodeId(lookedAt) : "");
  for (const draft of drafts) {
    const id = draftNodeId(draft);
    const name = draftLabel(draft);
    const node = model.getNodeById(id);
    if (node instanceof TabNode) { if (node.getName() !== name) model.doAction(Actions.renameTab(id, name)); continue; }
    // The prompt that was in the transient tab keeps its place when it is given a tab of its own.
    const beside = replaced?.getParent();
    const at = !state.active && id === shownDraft ? place()
      : beside instanceof TabSetNode ? { pane: beside.getId(), index: beside.getChildren().indexOf(replaced!) } : { pane: sessionHome(), index: -1 };
    model.doAction(Actions.addTab({ type: "tab", id, name, component: "new-session", config: { preview: false } }, at.pane, DockLocation.CENTER, at.index, false));
  }
  parkBrowsers(model, open, openFiles, existing, files.active, parked);
  for (const file of openFiles) {
    const id = fileNodeId(file);
    const name = fileLabel(file);
    const node = model.getNodeById(id);
    if (node instanceof TabNode) {
      if (node.getName() !== name) model.doAction(Actions.renameTab(id, name));
      continue;
    }
    // The browser of a session that left this window waits for its session, out of the layout.
    if (isBrowserTab(file) && parked.has(file.sessionId ?? "")) continue;
    if (isClaudeCodeTab(file)) {
      const at = leftConversation ? conversationPlace() : { pane: sessionHome(), index: -1 };
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "claude-code-preview", config: { claudeCodePreview: true } }, at.pane, DockLocation.CENTER, at.index, false));
      continue;
    }
    // The browser of a session open in this window comes and goes with it, below.
    if (isBrowserTab(file) && open.some(tab => tab.sessionId === file.sessionId)) continue;
    const target = home();
    if (isBrowserTab(file)) {
      // In Artifact Mode, share the artifact pane on the right if one is open; otherwise open beside the session on the right.
      const artifactPane = findArtifactPane(model, artifactIds, model.getNodeById(target));
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "browser" }, artifactPane ? artifactPane.getId() : target, artifactPane ? DockLocation.CENTER : DockLocation.RIGHT, -1, false));
      continue;
    }
    if (isArtifactTab(file)) {
      // In Artifact Mode (`origin === "beside"`), or when a session/prompt is in front of the session pane, place the
      // artifact side-by-side on the right (reusing an existing separate artifact pane when one is already open).
      const sessionTarget = sessionHome();
      const targetNode = model.getNodeById(sessionTarget);
      const artifactPane = findArtifactPane(model, artifactIds, targetNode);
      const targetSelected = targetNode instanceof TabSetNode ? targetNode.getSelectedNode() : undefined;
      const sessionInFront = targetSelected instanceof TabNode && (targetSelected.getComponent() === "session" || targetSelected.getComponent() === "new-session");
      const splitBeside = file.origin === "beside" || sessionInFront;
      if (artifactPane) {
        model.doAction(Actions.addTab({ type: "tab", id, name, component: "editor" }, artifactPane.getId(), DockLocation.CENTER, -1, false));
        if (file.origin === "beside") model.doAction(Actions.selectTab(id));
      } else if (splitBeside) {
        model.doAction(Actions.addTab({ type: "tab", id, name, component: "editor" }, sessionTarget, DockLocation.RIGHT, -1, false));
        const pane = model.getNodeById(id)?.getParent();
        const row = pane?.getParent();
        if (pane instanceof TabSetNode && row instanceof RowNode && row.getChildren().length === 2) {
          model.doAction(Actions.adjustWeights(row.getId(), row.getChildren().map(child => child === pane ? 56 : 44)));
        }
      } else {
        model.doAction(Actions.addTab({ type: "tab", id, name, component: "editor" }, target, DockLocation.CENTER, -1, false));
      }
      continue;
    }
    if (!isChangesTab(file) && !isTerminalTab(file)) { model.doAction(Actions.addTab({ type: "tab", id, name, component: "editor" }, target, DockLocation.CENTER, -1, false)); continue; }
    // The pane that already holds a tab of the same kind.
    const alike = isChangesTab(file) ? changeIds : terminalIds;
    let beside: string | undefined;
    model.visitNodes(other => { if (other instanceof TabNode && other.getId() !== id && alike.has(other.getId())) beside ??= other.getParent()?.getId(); });
    if (isChangesTab(file)) {
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "changes" }, beside ?? target, beside ? DockLocation.CENTER : DockLocation.RIGHT, -1, false));
      continue;
    }
    model.doAction(Actions.addTab({ type: "tab", id, name, component: "terminal" }, beside ?? target, beside ? DockLocation.CENTER : DockLocation.BOTTOM, -1, false));
    if (beside) continue;
    // The new pane takes a third of the height it shares with the pane above it.
    const pane = model.getNodeById(id)?.getParent();
    const row = pane?.getParent();
    if (pane instanceof TabSetNode && row instanceof RowNode && row.getChildren().length === 2) {
      model.doAction(Actions.adjustWeights(row.getId(), row.getChildren().map(child => child === pane ? 34 : 66)));
    }
  }
  if (transientDraft) {
    const name = label(null);
    const closable = open.length + drafts.length > 0;
    const draft = model.getNodeById(sessionDraftNodeId);
    if (!draft) {
      const at = place();
      model.doAction(Actions.addTab({ type: "tab", id: sessionDraftNodeId, name, component: "new-session", config: { preview: true },
        enableClose: closable }, at.pane, DockLocation.CENTER, at.index, true));
    } else if (draft instanceof TabNode) {
      if (draft.getName() !== name) model.doAction(Actions.renameTab(sessionDraftNodeId, name));
      if (draft.isEnableClose() !== closable) model.doAction(Actions.updateNodeAttributes(sessionDraftNodeId, { enableClose: closable }));
      if (!draft.isEnableDrag()) model.doAction(Actions.updateNodeAttributes(sessionDraftNodeId, { enableDrag: true }));
    }
  }
  // Add the replacement before removing the last tab of a tabset: FlexLayout may
  // otherwise delete the target tabset when a lone temporary tab becomes a session.
  for (const node of existing) {
    if (!ids.has(node.getId())) model.doAction(Actions.deleteTab(node.getId()));
  }
  const activeFile = files.active && openFiles.find(file => fileNodeId(file) === fileNodeId(files.active!));
  const active = activeFile ? fileNodeId(activeFile) : state.active ? sessionNodeId(state.active) : shownDraft;
  const front = () => {
    const node = ids.has(active) ? model.getNodeById(active) : undefined;
    if (node instanceof TabNode && !node.isSelected()) model.doAction(Actions.selectTab(node.getId()));
    if (node instanceof TabNode && node.getParent() && model.getActiveTabset() !== node.getParent())
      model.doAction(Actions.setActiveTabset(node.getParent()!.getId()));
  };
  front();
  // A browser that comes back gets a pane, which FlexLayout makes the active one: the tab in front is put back in front after.
  let coupled = false;
  for (const file of openFiles) if (isBrowserTab(file)) coupled = coupleBrowser(model, open, file, fileLabel(file), fileNodeId(file) === active, parked, artifactIds) || coupled;
  if (coupled) front();
}

/** Where the browser of a session was beside it when it went: the side, its share of the room, and any shared pane it docked in. */
export type BrowserPlace = Readonly<{ side: "center" | "left" | "right" | "top" | "bottom"; share: number | null; paneId?: string }>;

const sides = { center: DockLocation.CENTER, left: DockLocation.LEFT, right: DockLocation.RIGHT, top: DockLocation.TOP, bottom: DockLocation.BOTTOM } as const;

function findArtifactPane(model: Model, artifactIds: ReadonlySet<string>, exclude: LayoutNode | undefined): TabSetNode | undefined {
  let found: TabSetNode | undefined;
  model.visitNodes(other => {
    if (!found && other instanceof TabNode && artifactIds.has(other.getId())) {
      const parent = other.getParent();
      if (parent instanceof TabSetNode && parent !== exclude) found = parent;
    }
  });
  return found;
}

// The browser of a session open in the same window is shown while the session is: its tab in its pane is in front, or the
// browser is the tab in front of that pane. When another session takes the place of its session, the browser leaves the
// layout and the tab of the session keeps where it was; it comes back there with its session. The browser of a session that
// is open in another window is a tab like any other: changing the session shown here changes nothing for it.
// Whether it changed the layout. A browser asked to be in front (wanted) is shown, as when it was just opened.
function coupleBrowser(model: Model, open: readonly SessionTab[], file: FileTab, name: string, wanted: boolean, parked: Map<string, BrowserPlace>,
  artifactIds: ReadonlySet<string>): boolean {
  const session = open.find(tab => tab.sessionId === file.sessionId);
  const sessionNode = session ? model.getNodeById(sessionNodeId(session)) : undefined;
  if (!(sessionNode instanceof TabNode) || !(sessionNode.getParent() instanceof TabSetNode)) return false;
  const sessionPane = sessionNode.getParent() as TabSetNode;
  const id = fileNodeId(file);
  const node = model.getNodeById(id);
  const browser = node instanceof TabNode ? node : null;
  // The tab in front of the pane, as the pane says it: TabNode.isSelected tells what was rendered, not what is selected.
  const inFront = sessionPane.getSelectedNode();
  const shown = wanted || inFront === sessionNode || (browser !== null && inFront === browser);
  if (shown && !browser) {
    const place = parked.get(file.sessionId ?? "") ?? sessionNode.getConfig()?.browserPlace as BrowserPlace | undefined;
    parked.delete(file.sessionId ?? "");
    const savedPane = place?.paneId ? model.getNodeById(place.paneId) : undefined;
    const targetPane = savedPane instanceof TabSetNode && savedPane !== sessionPane ? savedPane
      : !place ? findArtifactPane(model, artifactIds, sessionPane)
      : undefined;
    if (targetPane) {
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "browser" }, targetPane.getId(), DockLocation.CENTER, -1, false));
    } else {
      model.doAction(Actions.addTab({ type: "tab", id, name, component: "browser" }, sessionPane.getId(), sides[place?.side ?? "right"], -1, false));
      const pane = model.getNodeById(id)?.getParent();
      const row = pane?.getParent();
      if (place?.share && pane instanceof TabSetNode && pane !== sessionPane && row instanceof RowNode && row.getChildren().length === 2) {
        model.doAction(Actions.adjustWeights(row.getId(), row.getChildren().map(child => child === pane ? place.share! * 100 : (1 - place.share!) * 100)));
      }
    }
  } else if (!shown && browser) {
    parked.delete(file.sessionId ?? "");
    const browserPane = browser.getParent();
    const saved = browserPlace(sessionPane, browserPane);
    const sharedPane = browserPane instanceof TabSetNode && browserPane !== sessionPane && browserPane.getChildren().length > 1 ? browserPane.getId() : undefined;
    model.doAction(Actions.updateNodeAttributes(sessionNode.getId(), { config: { ...sessionNode.getConfig(), browserPlace: sharedPane ? { ...saved, paneId: sharedPane } : saved } }));
    model.doAction(Actions.deleteTab(id));
  } else return false;
  return true;
}

// The session of a browser can leave this window while its browser stays open: another session took its place in the
// transient tab, or its tab was closed. The browser then leaves the layout too, and waits in `parked` with where it was,
// for its session to come back. The session of a browser still had its tab here (its node is in `existing`) when it left:
// the browser of a session open in another window is never parked. A browser asked to be in front comes back as a tab;
// a browser that is no longer open is forgotten.
function parkBrowsers(model: Model, open: readonly SessionTab[], openFiles: readonly FileTab[], existing: readonly TabNode[],
  active: FileTab | null, parked: Map<string, BrowserPlace>) {
  const browsers = new Map(openFiles.filter(isBrowserTab).map(file => [file.sessionId ?? "", file]));
  for (const sessionId of [...parked.keys()]) if (!browsers.has(sessionId)) parked.delete(sessionId);
  if (active && isBrowserTab(active)) parked.delete(active.sessionId ?? "");
  for (const [sessionId, file] of browsers) {
    const browser = model.getNodeById(fileNodeId(file));
    if (!(browser instanceof TabNode) || open.some(tab => tab.sessionId === sessionId) || (active && sameFileTab(active, file))) continue;
    const left = existing.find(node => node.getComponent() === "session" && sessionOfNode(node) === sessionId);
    if (!left || !(left.getParent() instanceof TabSetNode)) continue;
    const browserPane = browser.getParent();
    const saved = browserPlace(left.getParent()!, browserPane);
    const sharedPane = browserPane instanceof TabSetNode && browserPane !== left.getParent() && browserPane.getChildren().length > 1 ? browserPane.getId() : undefined;
    parked.set(sessionId, sharedPane ? { ...saved, paneId: sharedPane } : saved);
    model.doAction(Actions.deleteTab(browser.getId()));
  }
}

// The session of the node of a session tab, by its id (`sessionNodeId`).
function sessionOfNode(node: TabNode): string | null {
  try {
    const key = JSON.parse(node.getId().slice("session:".length)) as unknown;
    return Array.isArray(key) && typeof key[1] === "string" ? key[1] : null;
  } catch { return null; }
}

/**
 * Brings an already-open side tab (such as an artifact) to the front of its own pane when that pane is separate from
 * session/prompt tabs, leaving the active tabset unchanged so the session or prompt stays focused beside it.
 */
export function revealBesideTab(model: Model, id: string) {
  const node = model.getNodeById(id);
  const pane = node?.getParent();
  if (!(node instanceof TabNode) || !(pane instanceof TabSetNode) || node.isSelected()) return;
  const hasSessionOrDraft = pane.getChildren().some(child =>
    child instanceof TabNode && (child.getComponent() === "session" || child.getComponent() === "new-session"));
  if (hasSessionOrDraft) return;
  const previousActive = model.getActiveTabset();
  model.doAction(Actions.selectTab(node.getId()));
  if (previousActive && previousActive !== pane) model.doAction(Actions.setActiveTabset(previousActive.getId()));
}

/** Where a pane of the browser is beside the pane of its session, by their boxes: a pane laid out nowhere yet is on the right. */
export function browserPlace(sessionPane: LayoutNode, browserPane: LayoutNode | undefined): BrowserPlace {
  if (!browserPane || browserPane === sessionPane) return { side: "center", share: null };
  const a = sessionPane.getRect(), b = browserPane.getRect();
  if (!(a.width > 0) || !(b.width > 0)) return { side: "right", share: null };
  const dx = (b.x + b.width / 2) - (a.x + a.width / 2), dy = (b.y + b.height / 2) - (a.y + a.height / 2);
  const across = Math.abs(dx) >= Math.abs(dy);
  const share = across ? b.width / (a.width + b.width) : b.height / (a.height + b.height);
  return { side: across ? (dx > 0 ? "right" : "left") : (dy > 0 ? "bottom" : "top"), share: Math.min(0.85, Math.max(0.15, share)) };
}

/** The node of the tab in front: the active tab of a project, else the session shown, else the prompt shown. */
export function activeDockNodeId(state: SessionTabView, files: FileTabs): string {
  return files.active ? fileNodeId(files.active) : state.active ? sessionNodeId(state.active) : shownDraftNodeId(state);
}

/** The tabs of the dock in the order they are shown, pane after pane as the layout places them, and in a pane from left to right. */
export function dockNodeIds(model: Model): string[] {
  const order: string[] = [];
  model.visitNodes(node => { if (node instanceof TabNode && node.getParent() instanceof TabSetNode) order.push(node.getId()); });
  return order;
}

/** The tabs in front of the panes of the dock, one for each pane that has a tab: what the dock shows. */
export function frontDockNodeIds(model: Model): string[] {
  const front: string[] = [];
  model.visitNodes(node => {
    const selected = node instanceof TabSetNode ? node.getSelectedNode() : undefined;
    if (selected instanceof TabNode) front.push(selected.getId());
  });
  return front;
}

/**
 * The tabs of the pane that holds `current`, in strip order. Empty if the current tab is no longer in the dock.
 */
export function paneNodeIds(model: Model, current: string): string[] {
  const pane = model.getNodeById(current)?.getParent();
  return pane instanceof TabSetNode ? pane.getChildren().map(node => node.getId()) : [];
}

/** The title a tab of the dock shows: its node's name. */
export function dockNodeName(model: Model, id: string): string {
  const node = model.getNodeById(id);
  return node instanceof TabNode ? node.getName() : id;
}

/**
 * The tab `delta` places after `current` among the tabs of the dock, around them. Only tabs that are there are gone
 * through, so going through them opens none. Null when there is no other tab.
 */
export function cycleDockTab(model: Model, current: string, delta: 1 | -1): string | null {
  const order = dockNodeIds(model);
  const at = order.indexOf(current);
  if (order.length === 0 || at >= 0 && order.length === 1) return null;
  return order[at < 0 ? (delta > 0 ? 0 : order.length - 1) : (at + delta + order.length) % order.length];
}

export type SessionTabIntent = { kind: "select" | "close"; tab: SessionTab };
export function sessionTabAction(action: Action, state: SessionTabs, snapshot: WorkspaceSnapshot | undefined,
  current: () => boolean): SessionTabIntent | null {
  if (!current() || !snapshot || (action.type !== Actions.SELECT_TAB && action.type !== Actions.DELETE_TAB)) return null;
  const id = action.type === Actions.SELECT_TAB ? action.data.tabNode : action.data.node;
  const matches = state.open.slice(0, sessionTabLimit).filter(tab => sessionNodeId(tab) === id);
  if (matches.length !== 1 || !resolveSessionTab(snapshot, matches[0])) return null;
  return { kind: action.type === Actions.SELECT_TAB ? "select" : "close", tab: matches[0] };
}

/** What an action of the dock asks of the new-session prompt of a scope that has a tab of its own. */
export type DraftTabIntent = { kind: "select" | "close"; draft: DraftTab };
export function draftTabAction(action: Action, state: SessionTabs, snapshot: WorkspaceSnapshot | undefined, current: () => boolean): DraftTabIntent | null {
  if (!current() || !snapshot || (action.type !== Actions.SELECT_TAB && action.type !== Actions.DELETE_TAB)) return null;
  const id = action.type === Actions.SELECT_TAB ? action.data.tabNode : action.data.node;
  const matches = (state.drafts ?? []).slice(0, draftTabLimit).filter(draft => draftNodeId(draft) === id);
  return matches.length === 1 && resolveDraftTab(snapshot, matches[0]) ? { kind: action.type === Actions.SELECT_TAB ? "select" : "close", draft: matches[0] } : null;
}

export type FileTabIntent = { kind: "select" | "close"; file: FileTab };
export function fileTabAction(action: Action, files: FileTabs, current: () => boolean): FileTabIntent | null {
  if (!current() || (action.type !== Actions.SELECT_TAB && action.type !== Actions.DELETE_TAB)) return null;
  const id = action.type === Actions.SELECT_TAB ? action.data.tabNode : action.data.node;
  const matches = files.open.slice(0, fileTabLimit).filter(file => fileNodeId(file) === id);
  return matches.length === 1 ? { kind: action.type === Actions.SELECT_TAB ? "select" : "close", file: matches[0] } : null;
}

/**
 * What a click of another button than the main one on a node of the dock does: the middle button closes a tab
 * as its close button does, where it has one. A click with a key held, another button or the bar of a pane does nothing.
 */
export function tabMiddleClickAction(node: LayoutNode, button: number): Action | null {
  return button === 1 && node instanceof TabNode && node.isEnableClose() ? Actions.deleteTab(node.getId()) : null;
}

export function ownsSessionTabContent(id: string, state: SessionTabs) {
  return !!state.active && id === sessionNodeId(state.active);
}

// Layout owns geometry and must apply accepted GUI actions before App projects focus.
// Unrecognized/mutation actions still cannot bypass catalog or captured-lifetime checks.
export function sessionLayoutActionAllowed(model: Model, action: Action, state: SessionTabs,
  snapshot: WorkspaceSnapshot | undefined, current: () => boolean, files: FileTabs = noFiles): boolean {
  if (!current() || !snapshot) return false;
  const valid = (node: TabNode) => node.getId() === sessionDraftNodeId && !state.active
    || !!fileTabAction(Actions.selectTab(node.getId()), files, current)
    || !!draftTabAction(Actions.selectTab(node.getId()), state, snapshot, current)
    || !!sessionTabAction(Actions.selectTab(node.getId()), state, snapshot, current);
  if (action.type === Actions.SELECT_TAB) return action.data.tabNode === sessionDraftNodeId && !state.active
    || !!fileTabAction(action, files, current) || !!draftTabAction(action, state, snapshot, current)
    || !!sessionTabAction(action, state, snapshot, current);
  if (action.type === Actions.ADJUST_WEIGHTS) return model.getNodeById(action.data.nodeId) instanceof RowNode;
  if (action.type === Actions.SET_ACTIVE_TABSET) {
    const node = model.getNodeById(action.data.tabsetNode);
    const selected = node instanceof TabSetNode ? node.getSelectedNode() : undefined;
    return !!selected && valid(selected);
  }
  if (action.type !== Actions.MOVE_NODE) return false;
  const source = model.getNodeById(action.data.fromNode);
  const target = model.getNodeById(action.data.toNode);
  if (!(target instanceof RowNode || target instanceof TabSetNode)) return false;
  const movable = (node: TabNode) => valid(node);
  return source instanceof TabNode ? movable(source)
    : source instanceof TabSetNode && source.getTabNodes().length > 0 && source.getTabNodes().every(movable);
}
