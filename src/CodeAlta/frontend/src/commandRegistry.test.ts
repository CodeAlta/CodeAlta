import assert from "node:assert/strict";
import test from "node:test";
import { commandCategories, commandDefinitions, commandKeys, rankCommands, resolveCommandKey, searchCommands, type CommandKey } from "./commandRegistry";

const key = (value: string, modifiers: Partial<CommandKey> = {}): CommandKey => ({ key: value, ...modifiers });
const ctrl = (value: string, modifiers: Partial<CommandKey> = {}) => key(value, { ctrlKey: true, ...modifiers });

test("the snippets popup keeps Ctrl+Shift+S local to the prompt, not another text editor", () => {
  const gesture = ctrl("S", { shiftKey: true });
  assert.equal(resolveCommandKey(gesture, false, "prompt").command, "snippets");
  assert.equal(resolveCommandKey(gesture, false, "text").handled, false);
  assert.equal(resolveCommandKey({ ...gesture, repeat: true }, false, "prompt").command, null);
  assert.equal(resolveCommandKey({ ...gesture, isComposing: true }, false, "prompt").handled, false);
});

test("every command has a unique id, slash name and gesture, and a known category", () => {
  const ids = commandDefinitions.map(command => command.id);
  const names = commandDefinitions.map(command => command.name);
  const gestures = commandDefinitions.flatMap(command => command.keys ?? []);
  assert.equal(new Set(ids).size, ids.length);
  assert.equal(new Set(names).size, names.length);
  assert.equal(new Set(gestures.map(gesture => gesture.toLowerCase())).size, gestures.length);
  assert.ok(commandDefinitions.every(command => commandCategories.includes(command.category) && /^[a-z_]+$/.test(command.name)));
});

test("single-stroke gestures follow the terminal key map and work inside the prompt editor", () => {
  for (const focus of ["prompt", "text", "none"] as const) {
    assert.equal(resolveCommandKey(ctrl("ArrowLeft", { altKey: true }), false, focus).command, "previousTab");
    assert.equal(resolveCommandKey(ctrl("ArrowRight", { altKey: true }), false, focus).command, "nextTab");
    assert.equal(resolveCommandKey(ctrl("Tab"), false, focus).command, "switchTabs");
    assert.equal(resolveCommandKey(ctrl("Tab", { shiftKey: true }), false, focus).command, "switchTabs");
    assert.equal(resolveCommandKey(ctrl("PageDown"), false, focus).command, "nextTab");
    assert.equal(resolveCommandKey(ctrl("PageUp"), false, focus).command, "previousTab");
    assert.equal(resolveCommandKey(ctrl("w"), false, focus).command, "closeTab");
    // The key a terminal leaves to the application: Ctrl+W is the shell's.
    assert.equal(resolveCommandKey(ctrl("W", { shiftKey: true }), false, focus).command, "closeTab");
    assert.equal(resolveCommandKey(ctrl("T", { shiftKey: true }), false, focus).command, "reopenTab");
    assert.equal(resolveCommandKey(ctrl("t"), false, focus).command, "nextPrompt");
    assert.equal(resolveCommandKey(ctrl("p"), false, focus).command, "palette");
    assert.equal(resolveCommandKey(ctrl("o"), false, focus).command, "openProject");
    assert.equal(resolveCommandKey(ctrl("e"), false, focus).command, "editFile");
    assert.equal(resolveCommandKey(key("F8"), false, focus).command, "abort");
    assert.equal(resolveCommandKey(key("F10"), false, focus).command, "clearQueue");
    assert.equal(resolveCommandKey(ctrl("F11"), false, focus).command, "compact");
    assert.equal(resolveCommandKey(key("F3"), false, focus).command, "messagePrevious");
    // With Shift, the same keys go from one bookmarked message to the next.
    assert.equal(resolveCommandKey(key("F3", { shiftKey: true }), false, focus).command, "bookmarkPrevious");
    assert.equal(resolveCommandKey(key("F4", { shiftKey: true }), false, focus).command, "bookmarkNext");
    assert.equal(resolveCommandKey(ctrl("F4"), false, focus).command, "messageLatest");
    assert.equal(resolveCommandKey(key("F6"), false, focus).command, "expandPrompt");
    // Dictation starts and stops with one key, from the prompt it writes into as from anywhere else.
    assert.equal(resolveCommandKey(key("F9"), false, focus).command, "dictate");
    assert.equal(resolveCommandKey(key("F1"), false, focus).command, "help");
    // A new terminal, with the key it has in most editors and with a chord.
    assert.equal(resolveCommandKey(ctrl("`"), false, focus).command, "newTerminal");
    assert.deepEqual(resolveCommandKey(ctrl("j"), true, focus), { command: "newTerminal", chord: false, handled: true });
  }
});

test("caret and typing keys stay with text fields and only navigate outside text", () => {
  assert.equal(resolveCommandKey(key("ArrowUp", { altKey: true }), false, "none").command, "previousSession");
  assert.deepEqual(resolveCommandKey(key("ArrowUp", { altKey: true }), false, "prompt"), { command: null, chord: false, handled: false });
  assert.equal(resolveCommandKey(ctrl("f"), false, "none").command, "searchSessions");
  assert.equal(resolveCommandKey(ctrl("f"), false, "prompt").handled, false);
  // Ctrl+Shift+F searches the sessions from the prompt too, where Ctrl+F finds in the session.
  for (const focus of ["none", "prompt", "text"] as const) {
    assert.equal(resolveCommandKey(key("F", { ctrlKey: true, shiftKey: true }), false, focus, false).command, "searchSessions", focus);
    assert.equal(resolveCommandKey(key("f", { metaKey: true, shiftKey: true }), false, focus, true).command, "searchSessions", focus);
  }
  assert.equal(resolveCommandKey(ctrl("f"), false, "none", true).command, "searchSessions", "Ctrl+F on macOS, as before.");
  assert.equal(resolveCommandKey(key("F2"), false, "text").handled, false);
  for (const typed of ["a", "?", "/", "Enter", "Escape", "ArrowDown"])
    assert.equal(resolveCommandKey(key(typed), false, "prompt").handled, false, typed);
});

test("Ctrl+G starts a chord completed with or without Ctrl; an unknown second key is swallowed", () => {
  assert.deepEqual(resolveCommandKey(ctrl("g"), false, "prompt"), { command: null, chord: true, handled: true });
  // Releasing and pressing modifiers between the strokes does not end the chord.
  assert.deepEqual(resolveCommandKey(key("Control", { ctrlKey: true }), true, "prompt"), { command: null, chord: true, handled: false });
  const expected: [string, string][] = [["t", "sessionInfo"], ["d", "reminders"], ["u", "usage"], ["o", "models"], ["r", "providers"],
    ["h", "prompts"], ["k", "skills"], ["n", "plugins"], ["y", "mcp"], ["l", "logs"], ["a", "about"], ["w", "settings"],
    ["s", "focusSidebar"], ["p", "focusPrompt"], ["g", "toggleNavigator"], ["f", "bookmarks"]];
  for (const [second, command] of expected) {
    assert.deepEqual(resolveCommandKey(ctrl(second), true, "prompt"), { command, chord: false, handled: true }, second);
    assert.deepEqual(resolveCommandKey(key(second), true, "none"), { command, chord: false, handled: true }, second);
  }
  assert.deepEqual(resolveCommandKey(key("z"), true, "prompt"), { command: null, chord: false, handled: true });
  assert.equal(resolveCommandKey(ctrl("t", { shiftKey: true }), true, "none").handled, false);
});

test("composition, already handled keys and held keys never run a command", () => {
  assert.equal(resolveCommandKey(ctrl("w", { isComposing: true }), false, "prompt").handled, false);
  assert.equal(resolveCommandKey(ctrl("w", { keyCode: 229 }), false, "prompt").handled, false);
  assert.equal(resolveCommandKey(ctrl("w", { defaultPrevented: true }), false, "prompt").handled, false);
  assert.deepEqual(resolveCommandKey(ctrl("w", { repeat: true }), false, "none"), { command: null, chord: false, handled: true });
  assert.equal(resolveCommandKey(key("w", { metaKey: true }), false, "none").handled, false);
});

test("help lists bindings then typed hints", () => {
  const help = commandDefinitions.find(command => command.id === "help")!;
  assert.deepEqual(commandKeys(help), ["F1", "?"]);
  assert.deepEqual(commandKeys(commandDefinitions.find(command => command.id === "send")!), ["Enter"]);
  const find = commandDefinitions.find(command => command.id === "findInSession")!;
  assert.deepEqual(commandKeys(find, false), ["Ctrl+F"]);
  assert.deepEqual(commandKeys(find, true), ["Cmd+F"], "A hint names the gesture of the platform.");
});

test("side questions are discoverable by /ask", () => {
  const found = searchCommands("/ask", command => command.label, command => command.description);
  assert.equal(found[0]?.id, "sideQuestion");
});

test("the commands a search finds come with their score: nothing typed lists them all as they are registered", () => {
  const label = (command: { label: string }) => command.label;
  const description = (command: { description: string }) => command.description;
  const all = rankCommands("", label, description);
  assert.deepEqual(all.map(item => item.command.id), commandDefinitions.filter(command => !command.hidden).map(command => command.id));
  assert.ok(all.every(item => item.score === 0));
  // The search of the window is a command as well, under its own name and under the one it had.
  assert.equal(rankCommands("search", label, description)[0].command.id, "palette");
  assert.ok(rankCommands("command_palette", label, description).some(item => item.command.id === "palette"));
  // A better match has a lower score, and the list is in that order.
  const found = rankCommands("model", label, description);
  assert.deepEqual(found.slice(0, 2).map(item => item.command.name), ["model", "model_providers"]);
  assert.ok(found[0].score === 0 && found[1].score > found[0].score);
  assert.deepEqual(found.map(item => item.score), [...found.map(item => item.score)].sort((left, right) => left - right));
  assert.deepEqual(searchCommands("model", label, description), found.map(item => item.command));
});

test("command search ranks the slash name first, needs every word and hides internal commands", () => {
  const label = (command: { label: string }) => command.label;
  const description = (command: { description: string }) => command.description;
  const names = (query: string) => searchCommands(query, label, description).map(command => command.name);
  assert.equal(names("").length, commandDefinitions.filter(command => !command.hidden).length);
  assert.ok(!names("").includes("steer"));
  assert.equal(names("models")[0], "models");
  assert.equal(names("/models")[0], "models");
  assert.deepEqual(names("model").slice(0, 2), ["model", "model_providers"]);
  assert.equal(names("tab left")[0], "tab_left");
  assert.equal(names("stop")[0], "abort");
  assert.equal(names("/edit")[0], "edit");
  assert.equal(names("open file")[0], "edit");
  assert.equal(names("open")[0], "open");
  // The folder of the session outside CodeAlta: by the slash names, by the editors and by the file manager of each system.
  assert.equal(names("/external_editor")[0], "external_editor");
  assert.equal(names("vscode")[0], "external_editor");
  assert.equal(names("cursor")[0], "external_editor");
  assert.equal(names("/file_explorer")[0], "file_explorer");
  assert.equal(names("explorer")[0], "file_explorer");
  assert.equal(names("finder")[0], "file_explorer");
  // The window of the worktrees is found by its slash name, and by what one comes to do there.
  assert.equal(names("/worktree")[0], "worktree");
  assert.equal(names("worktrees")[0], "worktree");
  assert.ok(names("remove checkouts").includes("worktree"));
  assert.deepEqual(names("zzz-nothing"), []);
  assert.ok(names("session").includes("session_info") && names("session").includes("new_session"));
});

test("a session is forked and rewound by commands of the session, found by what one comes to do", () => {
  const label = (command: { label: string }) => command.label;
  const description = (command: { description: string }) => command.description;
  const names = (query: string) => searchCommands(query, label, description).map(command => command.name);
  const fork = commandDefinitions.find(command => command.id === "fork")!, rewind = commandDefinitions.find(command => command.id === "rewind")!;
  assert.deepEqual([fork.name, fork.category, rewind.name, rewind.category], ["fork", "Session", "rewind", "Session"]);
  // Beside the compaction, the other command that changes what a session holds.
  const order = commandDefinitions.map(command => command.id);
  assert.deepEqual(order.slice(order.indexOf("compact"), order.indexOf("compact") + 3), ["compact", "fork", "rewind"]);
  assert.equal(names("/fork")[0], "fork");
  assert.equal(names("/rewind")[0], "rewind");
  for (const word of ["branch", "duplicate", "copy", "clone"]) assert.ok(names(word).includes("fork"), word);
  for (const word of ["undo", "roll back", "revert"]) assert.ok(names(word).includes("rewind"), word);
  // A fork has the key of the row of a session, from anywhere: it opens a window that says what it does before
  // anything is done. Not Ctrl+Shift+F, which searches the files of the code editor.
  assert.deepEqual(fork.keys, ["Ctrl+Shift+B"]);
  assert.equal(rewind.keys, undefined);
});

test("a session is forked and archived with Ctrl and Shift from the prompt as from anywhere, never with a letter alone (#322)", () => {
  for (const mac of [false, true]) for (const focus of ["prompt", "text", "none"] as const) {
    assert.equal(resolveCommandKey(ctrl("B", { shiftKey: true }), false, focus, mac).command, "fork", `${focus} ${mac}`);
    assert.equal(resolveCommandKey(ctrl("A", { shiftKey: true }), false, focus, mac).command, "archiveSession", `${focus} ${mac}`);
    for (const typed of ["a", "A", "f", "F"]) assert.equal(resolveCommandKey(key(typed), false, focus, mac).handled, false, typed);
  }
  const archive = commandDefinitions.find(command => command.id === "archiveSession")!;
  assert.deepEqual([archive.name, archive.category, archive.keys], ["archive", "Session", ["Ctrl+Shift+A"]]);
});

test("the changes of a session open with the key of the Source Control view of VS Code, beside the Ctrl+G of the two-stroke keys", () => {
  const changes = commandDefinitions.find(command => command.id === "viewChanges")!;
  assert.deepEqual([changes.name, changes.category, commandKeys(changes, false), commandKeys(changes, true)], ["changes", "Session", ["Ctrl+Shift+G"], ["Ctrl+Shift+G"]]);
  for (const mac of [false, true]) for (const focus of ["prompt", "text", "none"] as const) {
    assert.deepEqual(resolveCommandKey(ctrl("G", { shiftKey: true }), false, focus, mac), { command: "viewChanges", chord: false, handled: true }, `${focus} ${mac}`);
    // Ctrl+G alone still starts a two-stroke key, and with Shift it is no second stroke of one.
    assert.deepEqual(resolveCommandKey(ctrl("g"), false, focus, mac), { command: null, chord: true, handled: true });
    assert.equal(resolveCommandKey(ctrl("G", { shiftKey: true }), true, focus, mac).command, null);
    // Held down, it opens them once.
    assert.deepEqual(resolveCommandKey(ctrl("G", { shiftKey: true, repeat: true }), false, focus, mac), { command: null, chord: false, handled: true });
  }
  const label = (command: { label: string }) => command.label;
  const description = (command: { description: string }) => command.description;
  assert.equal(searchCommands("/changes", label, description)[0]?.id, "viewChanges");
  for (const word of ["diff", "git", "source control"]) assert.ok(searchCommands(word, label, description).some(command => command.id === "viewChanges"), word);
});

test("the history of the repository opens beside its changes, with H for history", () => {
  const history = commandDefinitions.find(command => command.id === "viewHistory")!;
  assert.deepEqual([history.name, history.category, commandKeys(history, false)], ["git_history", "Session", ["Ctrl+Shift+H"]]);
  for (const mac of [false, true]) for (const focus of ["prompt", "text", "none"] as const) assert.equal(resolveCommandKey(ctrl("H", { shiftKey: true }), false, focus, mac).command, "viewHistory", `${focus} ${mac}`);
  for (const word of ["log", "graph", "branches", "rebase"]) assert.ok(searchCommands(word, command => command.label, command => command.description).some(command => command.id === "viewHistory"), word);
});

test("zoom takes the keys of a browser, with or without Shift for the plus key", () => {
  for (const focus of ["prompt", "text", "none"] as const) {
    assert.equal(resolveCommandKey(ctrl("="), false, focus).command, "zoomIn");
    assert.equal(resolveCommandKey(ctrl("+", { shiftKey: true }), false, focus).command, "zoomIn");
    // The plus key of the numeric keypad.
    assert.equal(resolveCommandKey(ctrl("+"), false, focus).command, "zoomIn");
    assert.equal(resolveCommandKey(ctrl("-"), false, focus).command, "zoomOut");
    assert.equal(resolveCommandKey(ctrl("0"), false, focus).command, "resetZoom");
  }
  assert.equal(resolveCommandKey(key("="), false, "none").command, null);
  // Not on macOS, where Ctrl+Alt+= opens the equation editor.
  assert.equal(resolveCommandKey(ctrl("=", { altKey: true }), false, "none", false).command, null);
});

test("the equation editor opens with Word's key from the prompt, Ctrl+Alt+= on macOS, and is found by what it writes", () => {
  const key = (modifiers: { ctrlKey?: boolean; altKey?: boolean }, mac = false) => resolveCommandKey({ key: "=", ...modifiers }, false, "prompt", mac).command;
  assert.equal(key({ altKey: true }), "insertEquation");
  assert.equal(key({ altKey: true }, true), null, "Option+= types ≠ on macOS");
  assert.equal(key({ ctrlKey: true, altKey: true }, true), "insertEquation");
  const label = (command: { label: string }) => command.label;
  const description = (command: { description: string }) => command.description;
  for (const query of ["/equation", "math", "latex", "formula"])
    assert.equal(searchCommands(query, label, description)[0]?.name, "equation", query);
});

test("the attach commands have their gestures in the prompt and their slash names", () => {
  const key = (key: string, modifiers: { ctrlKey?: boolean; altKey?: boolean; metaKey?: boolean } = {}, mac = false) =>
    resolveCommandKey({ key, ...modifiers }, false, "prompt", mac).command;
  assert.equal(key("u", { ctrlKey: true }), "attachFiles");
  // On macOS the files are attached with Cmd+U, and Ctrl+U is left to the text field (it deletes to the line start there).
  assert.equal(key("u", { metaKey: true }, true), "attachFiles");
  assert.equal(key("u", { ctrlKey: true }, true), null);
  assert.equal(key("u", { metaKey: true }, false), null, "Cmd+U elsewhere is the system's");
  assert.equal(key("c", { metaKey: true }, true), null, "the Command key keeps everything else");
  assert.equal(key("f", { ctrlKey: true, altKey: true }, true), "attachFolder", "a command without macKeys keeps its gesture on macOS");
  const files = commandDefinitions.find(command => command.id === "attachFiles")!;
  assert.deepEqual([commandKeys(files, true), commandKeys(files, false)], [["Cmd+U"], ["Ctrl+U"]]);
  assert.equal(key("f", { ctrlKey: true, altKey: true }), "attachFolder");
  assert.equal(key("i", { ctrlKey: true, altKey: true }), "attachIssues");
  assert.deepEqual(commandDefinitions.filter(command => command.id.startsWith("attach")).map(command => command.name), ["attach_files", "attach_folder", "attach_issues"]);
});

test("the model and agent prompt picker opens with Ctrl+M on every platform without conflicting with Ctrl+G Ctrl+M", () => {
  const command = commandDefinitions.find(entry => entry.id === "insertModel")!;
  assert.deepEqual([command.name, command.category, commandKeys(command, false), commandKeys(command, true)],
    ["insert_model", "Prompt", ["Ctrl+M"], ["Ctrl+M"]]);
  for (const mac of [false, true]) for (const focus of ["prompt", "text", "none"] as const) {
    assert.deepEqual(resolveCommandKey(ctrl("m"), false, focus, mac), { command: "insertModel", chord: false, handled: true }, `${focus} ${mac}`);
    assert.deepEqual(resolveCommandKey(ctrl("m"), true, focus, mac), { command: "automations", chord: false, handled: true }, `${focus} chord ${mac}`);
  }
  for (const key of [ctrl("m", { isComposing: true }), ctrl("m", { keyCode: 229 }), ctrl("Dead", { code: "KeyM" }), ctrl("m", { altKey: true }), ctrl(",", { code: "KeyM" })]) {
    assert.notEqual(resolveCommandKey(key, false, "prompt").command, "insertModel");
  }
  assert.equal(resolveCommandKey(ctrl("ь", { code: "KeyM" }), false, "prompt").command, "insertModel");
  assert.equal(resolveCommandKey(ctrl("ь", { code: "KeyM" }), true, "prompt").command, "automations");
  const label = (entry: { label: string }) => entry.label;
  const description = (entry: { description: string }) => entry.description;
  assert.equal(searchCommands("/insert_model", label, description)[0]?.id, "insertModel");
});
