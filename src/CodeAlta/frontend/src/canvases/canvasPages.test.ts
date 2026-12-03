import assert from "node:assert/strict";
import test from "node:test";
import type { CanvasItem } from "#neoastra";
import { canvasTab, canvasesTab, changesTab, editorTab, emptyFileTabs, fileTabKey, isCanvasesTab, openFileTab, persistFileTabs, reconcileFileTabs, restoreFileTabs, type FileTabs } from "../fileTabs";
import { defaultSpace, type Space } from "../spaces/spaces";
import {
  abandonedCanvas, addCanvasTabToSpace, bringCanvasTab, canvasCommandName, canvasCommands, canvasMenuItems, canvasPlacement, canvasRef, canvasRequestSpace, canvasScope, canvasStatusKey, canvasTabOf, closedCanvasTab,
  defaultCanvasTarget, explorerCanvases, explorerCanvasTab, matchesCanvasCommand, newCanvasPrompt, openCanvases, pluginSettingsPage, pluginSettingsPages, pluginSettingsTab, removeCanvasTabFromSpace, samePluginSettingsPage, sessionCanvasMenuEntries,
  sessionCanvasTarget, showsCanvas, tabCanvases, withCanvasStatus,
} from "./canvasPages";

const item = (id: string, scope: string, fields: Partial<CanvasItem> = {}): CanvasItem => ({ pluginKey: "global:tools", plugin: "Tools", package: "plugin:global:tools", id, title: id[0].toUpperCase() + id.slice(1),
  description: null, icon: null, iconData: null, scope, input: false, actions: 0, describes: false, placement: "Tab", ...fields });
const project = { id: "p1", path: "/code/one" };
const space = (id: string, projectIds: string[]): Space => ({ ...defaultSpace, id, name: id, isDefault: false, projectIds });

test("a canvas has a scope, and a ref that names its plugin", () => {
  assert.deepEqual(["Application", "Project", "Session", "Odd"].map(scope => canvasScope({ scope })), ["Application", "Project", "Session", "Application"]);
  assert.equal(canvasRef(item("board", "Session")), "global:tools/board");
});

test("a canvas of placement Explorer is a view of the Explorer: the Explorer offers it, and the tabs, the search and the menus do not", () => {
  assert.deepEqual(["Explorer", "explorer"].map(placement => canvasPlacement({ placement })), ["Explorer", "Tab"]);
  const aside = item("mobile-sessions", "Application", { pluginKey: "builtin:mobile", package: null, title: "Sessions", icon: "smartphone", placement: "Explorer" });
  const declared = [item("board", "Application"), aside, item("prefs", "Application", { placement: "Settings" })];
  assert.deepEqual(tabCanvases(declared).map(value => value.id), ["board"]);
  assert.deepEqual(canvasCommands(tabCanvases(declared), title => title, plugin => plugin).map(command => command.item.id), ["board"]);
  assert.deepEqual(explorerCanvases(declared), [aside]);
  assert.deepEqual(explorerCanvases([item("board", "Application")]), [], "a plugin that is not enabled offers no view");
  const tab = explorerCanvasTab(aside);
  assert.deepEqual([tab.view, tab.pluginKey, tab.canvasId, tab.projectId, tab.sessionId ?? null, tab.key ?? null, tab.name, tab.icon], ["canvas", "builtin:mobile", "mobile-sessions", "", null, null, "Sessions", "smartphone"],
    "its instance is the one of the application, in the space the window shows");
});

test("a canvas of placement Settings is the settings page of its plugin: Extensions lists it, and the tabs, the search and the menus do not", () => {
  assert.deepEqual(["Tab", "Settings", "Odd"].map(placement => canvasPlacement({ placement })), ["Tab", "Settings", "Tab"]);
  const prefs = item("prefs", "Application", { title: "Tools", description: "The settings of the tools.", icon: "wrench", placement: "Settings" });
  const other = item("other-prefs", "Application", { pluginKey: "builtin:mobile", package: null, title: "Mobile", icon: "smartphone", placement: "Settings" });
  const declared = [item("board", "Application"), prefs, item("list", "Project"), other];
  assert.deepEqual(tabCanvases(declared).map(value => value.id), ["board", "list"]);
  const tabs = [item("board", "Application")];
  assert.equal(tabCanvases(tabs), tabs, "the same list when every canvas is a tab");
  assert.deepEqual(canvasMenuItems(tabCanvases(declared), "Application").items.map(value => value.id), ["board"]);
  assert.deepEqual(canvasCommands(tabCanvases(declared), title => title, plugin => plugin).map(command => command.item.id), ["board", "list"], "the search has no command for a settings page");

  const pages = pluginSettingsPages(declared);
  assert.deepEqual(pages, [
    { pluginKey: "global:tools", canvasId: "prefs", title: "Tools", description: "The settings of the tools.", icon: "wrench", plugin: "plugin:global:tools" },
    { pluginKey: "builtin:mobile", canvasId: "other-prefs", title: "Mobile", description: null, icon: "smartphone", plugin: null },
  ], "one page for each, in the order of the declarations, named and iconed as the canvas");
  assert.deepEqual(pluginSettingsPages(tabs), [], "a plugin that stopped takes its page out of the list");
  assert.ok(samePluginSettingsPage(pages[0], pluginSettingsPage(prefs)));
  assert.ok(!samePluginSettingsPage(pages[0], pages[1]) && !samePluginSettingsPage(null, pages[0]));
  const tab = pluginSettingsTab(pages[1]);
  assert.deepEqual([tab.view, tab.pluginKey, tab.canvasId, tab.projectId, tab.sessionId ?? null, tab.key ?? null, tab.name, tab.icon], ["canvas", "builtin:mobile", "other-prefs", "", null, null, "Mobile", "smartphone"],
    "the one instance of a settings page has no project, session or key");
  assert.equal(fileTabKey(tab), fileTabKey(pluginSettingsTab({ ...pages[1], title: "Renamed" })), "the page is told from another by its canvas alone");
});

test("a canvas opened without a choice is about what is selected, and cannot be opened when the scope has nothing", () => {
  const selected = { project, session: { id: "s1", project } };
  assert.deepEqual(defaultCanvasTarget(item("stats", "Application"), { project: null, session: null }), { project: null, sessionId: null });
  assert.deepEqual(defaultCanvasTarget(item("list", "Project"), selected), { project, sessionId: null });
  assert.equal(defaultCanvasTarget(item("list", "Project"), { project: null, session: null }), null);
  assert.deepEqual(defaultCanvasTarget(item("run", "Session"), selected), { project, sessionId: "s1" });
  assert.deepEqual(defaultCanvasTarget(item("run", "Session"), { project: null, session: { id: "chat", project: null } }), { project: null, sessionId: "chat" }, "A chat has no project.");
  assert.equal(defaultCanvasTarget(item("run", "Session"), { project, session: null }), null);
});

test("the tab of a canvas is named by what its scope says, and shows the declaration until the plugin says better", () => {
  const board = item("board", "Application", { icon: "tick" });
  assert.deepEqual(canvasTabOf(board, { project, sessionId: "s1" }), canvasTab({ pluginKey: "global:tools", canvasId: "board" }, { title: "Board", icon: "tick", plugin: "plugin:global:tools" }),
    "An application canvas is about no project and no session, whatever the window has selected.");
  const list = canvasTabOf(item("list", "Project"), { project, sessionId: "s1" });
  assert.deepEqual([list.projectId, list.sessionId], ["p1", undefined]);
  const run = canvasTabOf(item("run", "Session"), { project, sessionId: "s1" });
  assert.deepEqual([run.projectId, run.sessionId], ["p1", "s1"]);
  assert.equal(fileTabKey(canvasTabOf(board, { project: null, sessionId: null })), fileTabKey(canvasTabOf(board, { project, sessionId: "s1" })), "It is one tab.");
});

test("the tabs of a canvas are the ones of its plugin and its id", () => {
  const board = item("board", "Application");
  const tabs = [canvasTabOf(board, { project: null, sessionId: null }), canvasTabOf(item("list", "Project"), { project, sessionId: null }), editorTab(project)];
  assert.deepEqual(openCanvases(tabs, board), [tabs[0]]);
  assert.ok(showsCanvas(tabs[1], item("list", "Project")) && !showsCanvas(tabs[2], board));
  assert.ok(!showsCanvas(tabs[0], { pluginKey: "other", id: "board" }));
});

test("a menu lists the first canvases of its scope and says when the page has more", () => {
  const items = [item("a", "Project"), item("b", "Session"), item("c", "Project"), item("d", "Project"), item("e", "Project"), item("f", "Project"), item("g", "Application")];
  const menu = canvasMenuItems(items, "Project");
  assert.deepEqual(menu.items.map(value => value.id), ["a", "c", "d", "e"]);
  assert.equal(menu.more, true);
  assert.deepEqual(canvasMenuItems(items, "Session"), { items: [items[1]], more: false });
  assert.deepEqual(canvasMenuItems(items, "Project", 5).more, false);
  assert.deepEqual(canvasMenuItems([], "Session"), { items: [], more: false });
});

test("a session canvas opened from a row is about that session and the project of its row, never the selected one", () => {
  const projectA = { id: "a", path: "/code/a", archived: false }, projectB = { id: "b", path: "/code/b", archived: false };
  const chat = { id: "chat-1", scopeKind: "global", projectId: null }, ofB = { id: "b-1", scopeKind: "project", projectId: "b" }, ofA = { id: "a-1", scopeKind: "project", projectId: "a" };
  // A chat has no project, whatever project is in front.
  assert.deepEqual(sessionCanvasTarget(chat, null), { project: null, sessionId: "chat-1" });
  assert.deepEqual(sessionCanvasTarget(chat, undefined), { project: null, sessionId: "chat-1" });
  assert.deepEqual(sessionCanvasTarget(chat, projectA), { project: null, sessionId: "chat-1" }, "a chat does not borrow the project in front");
  // A session of a project takes the project of its row: its id and its path.
  assert.deepEqual(sessionCanvasTarget(ofB, projectB), { project: { id: "b", path: "/code/b" }, sessionId: "b-1" });
  assert.deepEqual(sessionCanvasTarget(ofA, projectA), { project: { id: "a", path: "/code/a" }, sessionId: "a-1" }, "the selected scope, as it was");
  // It is never given a project that is not its own, nor one that cannot be worked in.
  assert.deepEqual(sessionCanvasTarget(ofB, projectA), { project: null, sessionId: "b-1" });
  assert.deepEqual(sessionCanvasTarget(ofB, { ...projectB, archived: true }), { project: null, sessionId: "b-1" });
  assert.deepEqual(sessionCanvasTarget(ofB, null), { project: null, sessionId: "b-1" });
});

test("the menu of a session row lists the session canvases after a separator, each for the session of the row", () => {
  const opened: unknown[] = [];
  let pages = 0;
  const actions = { label: (title: string) => `Open ${title}`, more: "More…", open: (value: CanvasItem, target: unknown) => { opened.push([value.id, target]); }, openPage: () => { pages++; } };
  const items = [item("status", "Application"), item("board", "Session"), item("steps", "Project"), item("notes", "Session")];
  const ofB = { id: "b-1", scopeKind: "project", projectId: "b" };
  const entries = sessionCanvasMenuEntries(items, ofB, { id: "b", path: "/code/b" }, actions);
  assert.deepEqual(entries.map(entry => "divider" in entry ? "—" : `${entry.key}|${entry.label}|${entry.icon}`),
    ["—", "canvas:global:tools/board|Open Board|canvases", "canvas:global:tools/notes|Open Notes|canvases"]);
  for (const entry of entries) if (!("divider" in entry)) entry.onSelect();
  assert.deepEqual(opened, [["board", { project: { id: "b", path: "/code/b" }, sessionId: "b-1" }], ["notes", { project: { id: "b", path: "/code/b" }, sessionId: "b-1" }]]);
  // More than a menu lists: the page of the canvases is one line away.
  const many = ["a", "b", "c", "d", "e"].map(id => item(id, "Session"));
  const long = sessionCanvasMenuEntries(many, { id: "chat-1", scopeKind: "global", projectId: null }, null, actions);
  assert.deepEqual(long.map(entry => "divider" in entry ? "—" : entry.label), ["—", "Open A", "Open B", "Open C", "Open D", "More…"]);
  const last = long.at(-1)!;
  if (!("divider" in last)) last.onSelect();
  assert.equal(pages, 1);
  // No session canvas, no line and no separator.
  assert.deepEqual(sessionCanvasMenuEntries([item("status", "Application"), item("steps", "Project")], ofB, null, actions), []);
  assert.deepEqual(sessionCanvasMenuEntries([], ofB, null, actions), []);
});

test("every canvas is a command, found by its words, refreshed with the declarations", () => {
  const commands = canvasCommands([item("release-board", "Project", { description: "Steps of a release." }), item("stats", "Application", { plugin: "Statistics" })],
    title => `Open canvas: ${title}`, plugin => `A canvas of ${plugin}.`);
  assert.deepEqual(commands.map(command => [command.key, command.name, command.label, command.description, command.group]), [
    ["canvas:global:tools/release-board", "open_release_board", "Open canvas: Release-board", "Steps of a release.", "Tools"],
    ["canvas:global:tools/stats", "open_stats", "Open canvas: Stats", "A canvas of Statistics.", "Statistics"]]);
  assert.equal(canvasCommandName({ id: "a.b-c" }), "open_a_b_c");
  assert.ok(matchesCanvasCommand(commands[0], ["release"]) && matchesCanvasCommand(commands[0], ["steps", "open"]) && matchesCanvasCommand(commands[1], ["statistics"]));
  assert.ok(!matchesCanvasCommand(commands[0], ["statistics"]));
  assert.ok(matchesCanvasCommand(commands[0], ["canvas"]), "The word that names the page finds every canvas.");
  assert.deepEqual(canvasCommands([], title => title, plugin => plugin), []);
});

test("the prompt of a new canvas names the skill that creates one", () => {
  assert.match(newCanvasPrompt, /codealta-plugin-runtime/u);
  assert.match(newCanvasPrompt, /canvas/u);
});

test("the page the plugin or the agent names holds the tab when it shows the project; the shown space otherwise", () => {
  const spaces = [defaultSpace, space("work", ["p1"]), space("play", ["p2"])];
  assert.equal(canvasRequestSpace(spaces, "play", "work", "p2"), "play", "Another space that has the project.");
  assert.equal(canvasRequestSpace(spaces, "play", "work", "p1"), "work", "A space without the project: the shown one, which has it.");
  assert.equal(canvasRequestSpace(spaces, "play", "work", "p3"), null, "No space has it: nothing is opened.");
  assert.equal(canvasRequestSpace(spaces, null, "play", null), "play", "An application canvas goes where the window is.");
  assert.equal(canvasRequestSpace(spaces, "gone", "work", "p1"), "work", "A space the window does not have is not named.");
  assert.equal(canvasRequestSpace(spaces, "default", "work", "p2"), "default", "The default space has every project.");
});

test("a tab comes to the front only when asked", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board" });
  const start = openFileTab(emptyFileTabs(), editorTab(project));
  assert.equal(bringCanvasTab(start, board, true).active, board);
  const quiet = bringCanvasTab(start, board, false);
  assert.deepEqual(quiet.open, [editorTab(project), board]);
  assert.equal(quiet.active, start.active, "The tab in front stays.");
  // Asked again, the same tab is not opened twice, and not brought to the front.
  assert.equal(bringCanvasTab(quiet, { ...board }, false).open.length, 2);
  assert.equal(bringCanvasTab(quiet, { ...board }, true).active?.canvasId, "board");
});

test("a canvas tab joins the tabs of a space that is not shown, in memory or in storage, without a window moving", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board" });
  const stored = new Map<string, string>();
  const read = () => stored.get("work") ?? null;
  const write = (value: string) => { stored.set("work", value); };

  // The space was not shown in this run and has nothing stored: it gets the tab, and keeps it for the next time it is shown.
  const first = addCanvasTabToSpace({ kept: undefined, read, write }, board, true);
  assert.deepEqual(first.open, [board]);
  assert.deepEqual(restoreFileTabs(read), { open: [board], active: board, closed: [] });

  // What was stored comes first: the tabs of the space stay, and the new one is not in front when it was not asked to be.
  const other = canvasTab({ pluginKey: "k", canvasId: "second", key: "x" });
  persistFileTabs(write, { open: [changesTab(project)], active: changesTab(project), closed: [] });
  const second = addCanvasTabToSpace({ kept: undefined, read, write }, other, false);
  assert.deepEqual(second.open.map(tab => tab.view), ["changes", "canvas"]);
  assert.equal(second.active?.view, "changes");
  assert.deepEqual(restoreFileTabs(read)?.open.map(tab => tab.view), ["changes", "canvas"]);

  // What the window kept of the space in this run wins over what was stored: it is what the space will show.
  const kept: FileTabs = { open: [editorTab(project)], active: editorTab(project), closed: [] };
  const third = addCanvasTabToSpace({ kept, read, write }, board, true);
  assert.deepEqual(third.open.map(tab => tab.view), ["editor", "canvas"]);
  assert.equal(third.active?.view, "canvas");
  assert.deepEqual(restoreFileTabs(read), third);

  // A stored value that cannot be read is replaced by the tab alone.
  stored.set("work", "{not json");
  assert.deepEqual(addCanvasTabToSpace({ kept: undefined, read, write }, board, false).open, [board]);
});

test("the tab of an instance that a plugin closed leaves the tabs of a space that is not shown, in memory or in storage", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board", key: "x" }, { title: "Board", plugin: "plugin:global:k" });
  const notes = canvasTab({ pluginKey: "k", canvasId: "notes", project }, { title: "Notes" });
  const run = canvasTab({ pluginKey: "k", canvasId: "run", project, sessionId: "s1" });
  const stored = new Map<string, string>();
  const read = () => stored.get("work") ?? null;
  const write = (value: string) => { stored.set("work", value); };
  const closed = (canvasId: string, fields: Partial<Parameters<typeof closedCanvasTab>[0]> = {}) => closedCanvasTab({ pluginKey: "k", canvasId, projectId: null, sessionId: null, key: null, ...fields });

  // The host names the instance by its ids: it is the tab the window has, with its title and the folder of its project.
  assert.equal(fileTabKey(closed("board", { key: "x" })), fileTabKey(board));
  assert.equal(fileTabKey(closed("notes", { projectId: "p1" })), fileTabKey(notes));
  assert.equal(fileTabKey(closed("run", { projectId: "p1", sessionId: "s1" })), fileTabKey(run));
  assert.equal(fileTabKey(closed("run", { sessionId: "s1" })), fileTabKey(run), "A session names its tab, whether or not the host knows its project.");
  assert.notEqual(fileTabKey(closed("board")), fileTabKey(board), "Another key is another tab.");

  // The space was not shown in this run: its stored tabs lose the tab, and the others stay with the one that was in front.
  persistFileTabs(write, { open: [changesTab(project), board, notes, run], active: notes, closed: [] });
  const first = removeCanvasTabFromSpace({ kept: undefined, read, write }, closed("board", { key: "x" }));
  assert.deepEqual(first?.open, [changesTab(project), notes, run]);
  assert.deepEqual(restoreFileTabs(read), { open: [changesTab(project), notes, run], active: notes, closed: [] });
  // The tab that was in front of its space leaves no canvas in front.
  assert.equal(removeCanvasTabFromSpace({ kept: undefined, read, write }, closed("notes", { projectId: "p1" }))?.active, null);
  assert.deepEqual(restoreFileTabs(read), { open: [changesTab(project), run], active: null, closed: [] });

  // What the window kept of the space in this run is what the space will show: it loses the tab, and can open it again as a tab the user closed.
  const kept: FileTabs = { open: [editorTab(project), run], active: run, closed: [] };
  const second = removeCanvasTabFromSpace({ kept, read, write }, closed("run", { sessionId: "s1" }));
  assert.deepEqual(second, { open: [editorTab(project)], active: null, closed: [run] });
  assert.deepEqual(restoreFileTabs(read)?.open, [editorTab(project)]);

  // A tab that is not there changes nothing, and nothing is written for a space that has no tabs.
  const before = stored.get("work");
  assert.equal(removeCanvasTabFromSpace({ kept: second!, read, write }, closed("board", { key: "x" })), second);
  assert.equal(stored.get("work"), before);
  stored.clear();
  assert.equal(removeCanvasTabFromSpace({ kept: undefined, read, write }, closed("board", { key: "x" })), null);
  assert.equal(stored.size, 0);
});

test("a tab that a plugin asked for and closed in a space that is not shown is there or not by what came last", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board" });
  const stored = new Map<string, string>();
  const source = { kept: undefined, read: () => stored.get("work") ?? null, write: (value: string) => { stored.set("work", value); } };
  const closed = closedCanvasTab({ pluginKey: "k", canvasId: "board", projectId: null, sessionId: null, key: null });

  addCanvasTabToSpace(source, board, true);
  removeCanvasTabFromSpace(source, closed);
  assert.deepEqual(restoreFileTabs(source.read)?.open, [], "asked for, then closed");
  addCanvasTabToSpace(source, board, true);
  assert.deepEqual(restoreFileTabs(source.read)?.open, [board], "closed, then asked for again");
});

test("an instance opened for a tab that went away is closed with a tab that was closed, and hidden with one that is still in its space", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board" }, { title: "Board" });
  const run = canvasTab({ pluginKey: "k", canvasId: "run", project, sessionId: "s1" });
  // The tab left the page with its space, or asks again: it is still one of the tabs of the space, whatever its title became.
  assert.equal(abandonedCanvas([editorTab(project), canvasTab({ pluginKey: "k", canvasId: "board" }, { title: "Renamed" })], board), "hide");
  // The tab was closed while the host opened its instance: nothing shows the instance, and nothing else would close it.
  assert.equal(abandonedCanvas([editorTab(project), run], board), "close");
  assert.equal(abandonedCanvas([], run), "close");
});

test("the status of a canvas tab is the one of its space: the same canvas in another space has its own", () => {
  const board = canvasTab({ pluginKey: "k", canvasId: "board" }, { title: "Board" });
  const notes = canvasTab({ pluginKey: "k", canvasId: "notes", project });
  const status = (statuses: ReadonlyMap<string, string>, tab: typeof board, space: string) => statuses.get(canvasStatusKey(tab, space));

  // The board is a tab of two spaces, with an instance in each. The plugin gives a status to the one of "work".
  let statuses = withCanvasStatus(new Map(), board, "work", "3 of 8");
  assert.equal(status(statuses, board, "work"), "3 of 8");
  assert.equal(status(statuses, board, "play"), undefined, "the tab of the other space, whose plugin said nothing or does not run, shows no status");
  statuses = withCanvasStatus(statuses, board, "play", "1 of 2");
  statuses = withCanvasStatus(statuses, notes, "work", "saved");
  assert.deepEqual([status(statuses, board, "work"), status(statuses, board, "play"), status(statuses, notes, "work")], ["3 of 8", "1 of 2", "saved"]);

  // The tab of "work" is closed, or its plugin clears its status: the one of "play" keeps its own.
  const closed = withCanvasStatus(statuses, board, "work", null);
  assert.deepEqual([status(closed, board, "work"), status(closed, board, "play"), status(closed, notes, "work")], [undefined, "1 of 2", "saved"]);
  assert.equal(status(withCanvasStatus(statuses, board, "work", ""), board, "work"), undefined, "an empty status is none");
  // The title a tab was given is no part of what names it, and nothing changes when the status is the same.
  assert.equal(status(statuses, canvasTab({ pluginKey: "k", canvasId: "board" }, { title: "Renamed" }), "work"), "3 of 8");
  assert.equal(withCanvasStatus(statuses, board, "work", "3 of 8"), statuses);
  assert.equal(withCanvasStatus(statuses, notes, "play", null), statuses);
});

test("the Canvases page is one tab, stored and restored with the others, and it lasts", () => {
  assert.deepEqual(canvasesTab, { projectId: "", projectPath: "", view: "canvases" });
  assert.ok(isCanvasesTab(canvasesTab) && !isCanvasesTab(canvasTab({ pluginKey: "k", canvasId: "board" })));
  const state = openFileTab(openFileTab(emptyFileTabs(), editorTab(project)), canvasesTab);
  assert.equal(openFileTab(state, { ...canvasesTab }).open.length, 2, "Asked again, the one that is open is shown.");
  let written = "";
  persistFileTabs(value => { written = value; }, state);
  assert.deepEqual(restoreFileTabs(() => written), state);
  // It stays when a project goes, as the application's own tabs do.
  const catalog = { projects: [], sessions: [] } as unknown as Parameters<typeof reconcileFileTabs>[1];
  assert.deepEqual(reconcileFileTabs(state, catalog).open, [canvasesTab]);
  // A page of this kind that names a project is not understood.
  assert.equal(restoreFileTabs(() => JSON.stringify({ version: 1, open: [{ projectId: "p1", projectPath: "/x", view: "canvases" }], active: null }))?.open.length, 0);
});
