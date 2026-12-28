import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test, { after, before } from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

// The real Git view over a repository the page plays: the pages of the history, the search, the menus, the dialogs and
// what they ask git to do.
let root = "", browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined, sequence = 0;
const problems: string[] = [];
const command = (method: string, params: object = {}) => new Promise<any>((resolve, reject) => {
  const id = ++sequence;
  const timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
  const reply = (event: MessageEvent) => {
    const message = JSON.parse(String(event.data));
    if (message.id !== id) return;
    socket!.removeEventListener("message", reply); clearTimeout(timer);
    if (message.error) reject(Error(JSON.stringify(message.error))); else resolve(message.result);
  };
  socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
});
const evaluate = async <T,>(expression: string): Promise<T> => {
  const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
  assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
  return result.result?.value as T;
};
const until = async (expression: string, what: string) => assert.equal(await evaluate<boolean>(
  `new Promise(resolve=>{const end=Date.now()+${pageWaitLimit};const tick=()=>{let ok=false;try{ok=!!(${expression})}catch{}ok?resolve(true):Date.now()>end?resolve(false):setTimeout(tick,25)};tick()})`), true, what);
const key = async (name: string, code: number, modifiers = 0) => {
  const event = { key: name, code: name, windowsVirtualKeyCode: code, modifiers, ...(name === "Enter" ? { text: "\r" } : {}) };
  await command("Input.dispatchKeyEvent", { type: "keyDown", ...event }); await command("Input.dispatchKeyEvent", { type: "keyUp", ...event });
};
const type = (text: string) => command("Input.insertText", { text });
const quoted = (value: unknown) => JSON.stringify(value);
/** The element that says or is labelled with a text, among those a selector finds. */
const found = (selector: string, text: string) => `[...document.querySelectorAll(${quoted(selector)})].find(item => item.checkVisibility() && (item.getAttribute('aria-label') === ${quoted(text)} || item.textContent.trim() === ${quoted(text)}))`;
const click = async (selector: string, text: string) => { const target = found(selector, text); await until(target, `${selector} ${text}`); await evaluate(`${target}.click()`); };
const view = '.git-view:not([hidden]) ';
const ref = (name: string) => `[...document.querySelectorAll('.git-refs-row')].find(row => row.querySelector('.git-refs-name')?.textContent === ${quoted(name)})`;
const rowOf = (subject: string) => `[...document.querySelectorAll('.git-row')].find(row => row.querySelector('.git-row-text')?.textContent === ${quoted(subject)})`;
const menuOf = async (target: string) => { await until(target, target); await evaluate(`(${target}).dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 300, clientY: 200 }))`); await until("document.querySelector('.session-tab-popup [role=menuitem]')", "the menu"); };
const choose = async (text: string) => { await click(".session-tab-popup [role=menuitem]", text); };
const lastAction = () => evaluate<Record<string, unknown>>("gitFixture.state.actions.at(-1)");
const dialog = (title: string) => until(`document.querySelector('.git-dialog .bp6-heading')?.textContent === ${quoted(title)} && document.querySelector('.git-dialog form').contains(document.activeElement)`, `the dialog ${title}, with the keyboard`);
const closed = () => until("!document.querySelector('.git-dialog')", "the dialog closed");
const settled = () => until("document.querySelector('.git-list-footer') && !document.querySelector('.git-list-footer .activity-spinner') && !document.querySelector('.git-running')", "the history is read");

/** A new page on the view, after a change of what the page plays. */
async function open(request: object | null = { path: null, mode: "history" }, change = "", size: object = { width: 1240, height: 720 }) {
  await command("Page.navigate", { url: "about:blank" });
  await command("Page.navigate", { url: pathToFileURL(join(root, "fixture.html")).href });
  await until("window.gitFixture", "the fixture");
  await evaluate(`localStorage.clear(); ${change}; gitFixture.show(${quoted(request)}, ${quoted(size)})`);
}

const options = { skip: !browserExecutable, timeout: testLimit(120_000) };
before(async () => {
  if (!browserExecutable) return;
  root = await mkdtemp(join(tmpdir(), "codealta-git-view-"));
  await build({ entryPoints: [fileURLToPath(new URL("./gitPanel.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife", loader: { ".ttf": "dataurl" },
    plugins: [{ name: "fixture", setup(bundle) {
      bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("../demo-api.ts", import.meta.url)) }));
      // The diffs are drawn without their workers: what they show is not the matter here.
      bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
      bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, () => ({ loader: "js", contents: 'export default class extends Worker { constructor() { super(URL.createObjectURL(new Blob([""], { type: "text/javascript" }))); } }' }));
    } }] });
  const styles = ["../../node_modules/@blueprintjs/core/lib/css/blueprint.css", "../style.css", "../worktrees/worktrees.css", "./git.css"];
  await writeFile(join(root, "style.css"), (await Promise.all(styles.map(path => readFile(new URL(path, import.meta.url), "utf8")))).join("\n"));
  await writeFile(join(root, "fixture.html"), '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="fixture.css"><link rel="stylesheet" href="style.css"></head>'
    + '<body class="bp6-dark" style="margin:0"><div id="root"></div><script src="fixture.js"></script></body></html>');
  browser = spawn(browserExecutable, [...browserBaseArgs, "--allow-file-access-from-files", `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "--window-size=1280,800", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
  const port = await waitForBrowserPort(join(root, "profile"), browser);
  const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
  socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
  await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("Browser unavailable")), { once: true }); });
  socket.addEventListener("message", event => { const message = JSON.parse(String(event.data)); if (message.method === "Runtime.exceptionThrown") problems.push(JSON.stringify(message.params.exceptionDetails).slice(0, 600)); });
  await command("Runtime.enable"); await command("Page.enable");
});
after(async () => {
  socket?.close();
  if (browser) await endBrowser(browser);
  if (root) await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
});

test("the history is read a page at a time and draws only the rows in sight", options, async () => {
  await open();
  await settled();
  assert.deepEqual(await evaluate("gitFixture.state.pages.filter(page => page.skip === 0).at(-1).limit"), 200, "the first page is small");
  assert.ok(await evaluate<number>("document.querySelectorAll('.git-row').length") < 80, "the rows out of sight are not drawn");
  // The changes that are not committed, the merge and the branches on their commits, joined by lines.
  assert.equal(await evaluate("document.querySelector('.git-row').textContent.includes('Uncommitted changes')"), true);
  assert.deepEqual(await evaluate(`[...${rowOf("Merge the parser")}.querySelectorAll('.git-ref')].map(badge => [badge.dataset.kind, badge.dataset.current ?? null, badge.querySelector('span').textContent])`), [["branch", "true", "main"]]);
  assert.ok(await evaluate<number>(`${rowOf("Merge the parser")}.querySelectorAll('.git-graph path').length`) >= 3, "a merge has the lines of its two parents");
  // Scrolled to the end, the rest follows; the times it was asked are the pages.
  await until(`(document.querySelector('.git-list').scrollTop = 1e9, ${rowOf("Change 899")})`, "the first commit of the repository");
  await settled();
  assert.equal(await evaluate("document.querySelector('.git-list-footer').textContent"), "903 commits");
  assert.ok(await evaluate("gitFixture.state.pages.at(-1).skip > 0 && gitFixture.state.pages.at(-1).snapshot === 's'"), "a later page goes on from the snapshot of the first");
  assert.ok(await evaluate<number>("document.querySelectorAll('.git-row').length") < 80);
});

test("a search stops the walk before it, and says what it found", options, async () => {
  await open(undefined, "gitFixture.state.holdHistory = true");
  await until("gitFixture.state.pages.length > 0", "the history is asked for");
  assert.equal(await evaluate("!!document.querySelector('.git-list-footer .activity-spinner') && !!document.querySelector('.git-refs-row')"), true, "the branches are there while the history is read");
  const stopped = await evaluate<number>("gitFixture.state.stopped");
  await evaluate("gitFixture.state.holdHistory = false; document.querySelector('.git-list').focus()");
  await key("/", 191);
  assert.equal(await evaluate("document.activeElement.type"), "search");
  await type("search author:grace");
  await settled();
  assert.ok(await evaluate<number>("gitFixture.state.stopped") > stopped, "the walk that was asked for before is stopped");
  assert.deepEqual(await evaluate("(({ words, author, path }) => ({ words, author, path }))(gitFixture.state.pages.at(-1))"), { words: ["search"], author: "grace", path: null });
  await until("document.querySelector('.git-list-footer').textContent === '1 commit found'", "the count");
  assert.equal(await evaluate("document.querySelectorAll('.git-graph').length"), 0, "what a search found is not joined by lines");
  // Hundreds of commits without a line between them would each keep a lane, in a graph nobody sees.
  await evaluate("gitFixture.state.laidOut = 0; document.activeElement.select()");
  await type("change");
  await until("document.querySelector('.git-list-footer').textContent.includes('Load more') || document.querySelector('.git-list-footer').textContent === '899 commits found'", "many commits");
  await until(`(document.querySelector('.git-list').scrollTop = 1e9, document.querySelector('.git-list-footer').textContent === '899 commits found')`, "all of them");
  assert.equal(await evaluate("gitFixture.state.laidOut"), 0, "no graph is laid out for a search");
  await key("Escape", 27);
  await until(rowOf("Merge the parser"), "the whole history again");
  await evaluate("document.querySelector('.git-search input').focus()");
  await type("nothing has this");
  await until("document.querySelector('.git-list-footer').textContent === 'No commit matches the search.'", "nothing found");
});

test("the history is narrowed to one branch, to what it has of its own and to first parents", options, async () => {
  await open();
  await settled();
  await menuOf(ref("feature/search") + " ?? " + ref("search"));
  await choose("Show only this branch");
  await until("gitFixture.state.pages.at(-1).scope === 'ref'", "the branch is asked for");
  await settled();
  assert.equal(await evaluate("document.querySelector('.git-only').textContent"), "feature/search");
  assert.equal(await evaluate(`!!(${rowOf("Merge the parser")})`), false);
  await click(".git-bar button", "Not in origin/main");
  await until("document.querySelectorAll('.git-row').length === 1", "only its own commit");
  assert.equal(await evaluate("gitFixture.state.pages.at(-1).exclude"), "refs/remotes/origin/main");
  await evaluate("document.querySelector('.git-only button').click()");
  await until(rowOf("Merge the parser"), "every branch again");
  await click(".git-bar button", "Current branch");
  await until(`gitFixture.state.pages.at(-1).scope === 'head' && !(${rowOf("Search by author")})`, "the current branch alone");
  await evaluate("document.querySelector('.git-toggle').click()");
  await until(`gitFixture.state.pages.at(-1).firstParent && !(${rowOf("Parse the words")})`, "without the commits that a merge brought");
});

test("the arrows move through the commits, and the one selected is shown with its files", options, async () => {
  await open();
  await settled();
  await evaluate("document.querySelector('.git-list').focus()");
  await key("ArrowDown", 40); await key("ArrowDown", 40);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Merge the parser'", "the commit");
  await until("document.querySelector('.git-detail-message')?.textContent === 'Why it was done.'", "its whole message");
  await until("document.querySelectorAll('.git-inspector .changes-file').length === 2", "its files");
  assert.equal(await evaluate("document.querySelectorAll('.git-detail .git-link').length"), 2, "both parents of a merge");
  assert.equal(await evaluate("document.activeElement.className"), "git-list", "the keyboard stays in the list");
  await evaluate("document.querySelectorAll('.git-detail .git-link')[1].click()");
  await until("document.querySelector('.git-detail h3')?.textContent === 'Parse the words'", "the parent that was pressed");
  // A branch far down is found by reading on.
  await evaluate(`(${ref("old")}).click()`);
  await until(`${rowOf("Change 400")}?.getAttribute('aria-selected') === 'true'`, "the commit of the branch, in sight");
  await evaluate("document.querySelector('.git-list').focus()");
  await key("Escape", 27);
  await until("!document.querySelector('.git-inspector')", "closed");
});

test("fetch, pull and push do what they say, and what git refuses says how to go on", options, async () => {
  await open();
  await settled();
  await click(view + ".git-tools button", "Fetch");
  await until("gitFixture.state.actions.length === 1", "fetch");
  assert.deepEqual(await lastAction(), { action: "fetch" });
  await until("!document.querySelector('.git-running')", "the end");
  await evaluate("gitFixture.state.answers.pull = { status: 'diverged', message: 'fatal: Not possible to fast-forward, aborting.' }");
  await click(view + ".git-tools button", "Pull");
  await until(`document.querySelector('${view}.git-notice')`, "the refusal");
  assert.deepEqual(await lastAction(), { action: "pull", mode: "ff" });
  assert.match(await evaluate(`document.querySelector('${view}.git-notice').textContent`), /both have commits of their own.*Not possible to fast-forward/u);
  await evaluate("gitFixture.state.answers = {}");
  await click(view + ".git-notice button", "Pull with a rebase");
  await until("gitFixture.state.actions.length === 3", "pull again");
  assert.deepEqual(await lastAction(), { action: "pull", mode: "rebase", autostash: true });
  await until("!document.querySelector('.git-notice') && !document.querySelector('.git-running')", "nothing left to say");
  await evaluate("gitFixture.state.answers.push = { status: 'rejected', message: null }");
  await click(view + ".git-tools button", "Push");
  await click(view + ".git-notice button", "Force push with lease…");
  await dialog("Force push this branch?");
  assert.equal(await evaluate("document.activeElement.textContent"), "Cancel", "a question starts on the answer that changes nothing");
  await evaluate("gitFixture.state.answers = {}");
  await click(".git-dialog button", "Force push");
  await closed();
  assert.deepEqual(await lastAction(), { action: "push", name: "main", target: "refs/remotes/origin/main", force: true, expected: await evaluate("gitFixture.id(2)") }, "only the commit that is shown for the remote is replaced");
  // One that takes long can be stopped.
  await evaluate("gitFixture.state.holdAction = true");
  await until(`${found(view + ".git-tools button", "Fetch")} && !${found(view + ".git-tools button", "Fetch")}.disabled`, "ready");
  await click(view + ".git-tools button", "Fetch");
  await click(view + ".git-running button", "Stop");
  await until("!document.querySelector('.git-running')", "stopped");
  assert.equal(await evaluate("!!document.querySelector('.git-notice')"), false, "what the user stopped is no failure");
});

test("a branch is made, and one with commits of its own is deleted only when it is asked again", options, async () => {
  await open();
  await settled();
  await menuOf(rowOf("Change 3"));
  await choose("Create a branch here…");
  await dialog("Create a branch");
  assert.equal(await evaluate("document.activeElement.tagName"), "INPUT");
  await type("main");
  await until("document.querySelector('.git-dialog button[type=submit]').disabled", "a name that is taken is not accepted");
  await evaluate("document.activeElement.select()");
  await type("fix/words");
  await until("!document.querySelector('.git-dialog button[type=submit]').disabled", "a name that is free");
  await key("Enter", 13);
  await closed();
  const made = await lastAction();
  assert.equal(made.action, "branchCreate"); assert.equal(made.name, "fix/words"); assert.equal(made.target, await evaluate("gitFixture.id(3)"));
  await menuOf(ref("old"));
  await choose("Delete…");
  await evaluate("gitFixture.state.answers.branchDelete = { status: 'not_merged', message: null }");
  await dialog("Delete this branch?");
  await click(".git-dialog button", "Delete");
  await until(found(".git-dialog button", "Delete with its commits"), "asked again");
  await evaluate("gitFixture.state.answers = {}");
  await click(".git-dialog button", "Delete with its commits");
  await closed();
  assert.deepEqual(await lastAction(), { action: "branchDelete", name: "old", force: true });
});

test("the branch that is checked out is first, and a folder of branches keeps the others", options, async () => {
  await open(undefined, `gitFixture.state.overview = { ...gitFixture.overviewOf(), branch: 'alta/calm-fern', branches: ['alta/bold-oak', 'alta/calm-fern', 'alta/deep-lake', 'main']
    .map((name, index) => ({ ...gitFixture.overviewOf().branches[0], name, commit: gitFixture.id(index), current: name === 'alta/calm-fern', upstream: null, ahead: null, behind: null })) }`);
  await until(ref("alta/calm-fern"), "the branch that is checked out");
  const names = `[...document.querySelectorAll('.git-refs-section')[0].querySelectorAll('.git-refs-row')].map(row => row.querySelector('.git-refs-name').textContent)`;
  assert.deepEqual(await evaluate(names), ["alta/calm-fern", "main", "alta"], "the worktrees CodeAlta made are in a folder that starts closed");
  await evaluate(`(${ref("alta")}).click()`);
  await until(ref("bold-oak"), "the folder opens");
  assert.deepEqual(await evaluate(names), ["alta/calm-fern", "main", "alta", "bold-oak", "deep-lake"]);
});

test("an interactive rebase is planned with the keyboard and the lists, and sent oldest first", options, async () => {
  await open();
  await settled();
  await menuOf(rowOf("Change 2"));
  await choose("Interactive rebase from here…");
  await dialog("Interactive rebase of main");
  await until("document.querySelectorAll('.git-rebase > li').length === 3", "the commits, the newest first");
  assert.deepEqual(await evaluate("[...document.querySelectorAll('.git-rebase strong')].map(item => item.textContent)"), ["Step 0", "Step 1", "Step 2"]);
  await click(".git-rebase > li:first-child button", "Move down");
  await until("document.querySelector('.git-rebase strong').textContent === 'Step 1'", "moved");
  const set = (index: number, action: string) => evaluate(`(() => { const list = document.querySelectorAll('.git-rebase select')[${index}]; Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set.call(list, ${quoted(action)}); list.dispatchEvent(new Event('change', { bubbles: true })); })()`);
  await set(0, "fixup");
  await set(1, "drop");
  await until("document.querySelector('.git-dialog button[type=submit]').textContent === 'Rebase into 1 commit'", "what is left");
  assert.match(await evaluate("document.querySelector('.git-dialog').textContent"), /Some of these commits were pushed/u);
  await evaluate("document.querySelector('.git-dialog button[type=submit]').click()");
  await closed();
  const sent = await evaluate<{ steps: { action: string; commit: string }[] }>("gitFixture.state.calls.at(-1)");
  assert.deepEqual(sent.steps.map(step => [step.action, step.commit.at(-1)]), [["pick", "2"], ["drop", "0"], ["fixup", "1"]]);
});

test("a rebase that stopped says where, and goes on once the conflicts are resolved", options, async () => {
  await open({ path: null }, `gitFixture.state.overview = { ...gitFixture.overviewOf(), operation: { kind: 'rebase', step: 2, total: 5, branch: 'main', onto: gitFixture.id(5), commit: gitFixture.id(1) },
    conflicts: [{ path: 'src/app.ts', ours: true, theirs: true }, { path: 'src/gone.ts', ours: false, theirs: true }] }`);
  const banner = `document.querySelector('${view}.git-operation')`;
  await until(banner, "the banner, over the changes too");
  assert.match(await evaluate(`${banner}.textContent`), /Rebasing main.*commit 2 of 5.*2 files with conflicts.*deleted by HEAD/u);
  assert.equal(await evaluate(`${found(view + ".git-operation button", "Continue")}.disabled`), true);
  await click(view + ".git-conflicts li:first-child button", "Use incoming");
  await until("gitFixture.state.actions.length === 1", "resolved");
  assert.deepEqual(await lastAction(), { action: "resolve", name: "src/app.ts", mode: "theirs" });
  await evaluate("gitFixture.state.overview = { ...gitFixture.state.overview, revision: 'r2', conflicts: [] }; document.querySelector('.changes-refresh').click()");
  await until(`!${found(view + ".git-operation button", "Continue")}.disabled`, "nothing in the way");
  await click(view + ".git-operation button", "Continue");
  await until("gitFixture.state.actions.at(-1).action === 'continue'", "continued");
});

test("conflicts without an operation, as a stash leaves them, are resolved before a commit", options, async () => {
  await open(undefined, `gitFixture.state.overview = { ...gitFixture.overviewOf(), conflicts: [{ path: 'src/app.ts', ours: true, theirs: true }] }`);
  await until(`document.querySelector('${view}.git-operation')`, "the banner");
  assert.match(await evaluate(`document.querySelector('${view}.git-operation').textContent`), /Conflicts to resolve.*1 file with conflicts.*Mark resolved/u);
  assert.equal(await evaluate(`!!${found(view + ".git-operation button", "Continue")} || !!${found(view + ".git-operation button", "Abort")}`), false, "there is nothing to continue");
  assert.equal(await evaluate(`${found(view + ".git-tools button", "Commit…")}.disabled`), true, "the marks are not committed");
});

test("the changes and the history are two views of one checkout", options, async () => {
  await open({ path: null });
  await until(`document.querySelectorAll('.git-view[data-view=changes] .changes-file').length === 2`, "the changes");
  assert.equal(await evaluate("gitFixture.state.pages.length"), 0, "the history is not read before it is shown");
  await click(view + ".git-modes button", "History");
  await settled();
  await until(ref("docs"), "the worktrees");
  await menuOf(ref("docs"));
  await choose("Show this worktree");
  await until("gitFixture.state.pages.at(-1).worktree === '/trees/app/docs'", "the history of the other checkout");
  await click(view + ".git-modes button", "Changes");
  await until("document.querySelector('.git-view[data-view=changes] .changes-worktree')?.textContent === 'docs'", "its changes");
  // Asked by another part of the window, the view is the one it asks for.
  await evaluate("gitFixture.show({ path: null, worktree: null, mode: 'history' })");
  await until("document.querySelector('.git-panel').dataset.mode === 'history' && gitFixture.state.pages.at(-1).worktree === null", "the history of the folder of the project");
});

test("a worktree that is gone leads back to the folder of the project", options, async () => {
  await open({ path: null, worktree: "/trees/app/gone", mode: "history" }, "gitFixture.state.overview = { ...gitFixture.overviewOf(), status: 'worktree_missing' }");
  await until(`document.querySelector('${view}.changes-empty')?.textContent.includes('The worktree is no longer there.')`, "why there is no history");
  await evaluate("gitFixture.state.overview = gitFixture.overviewOf()");
  await click(view + ".changes-empty button", "Show the folder of the project");
  await settled();
  assert.equal(await evaluate("gitFixture.state.pages.at(-1).worktree"), null);
});

test("the commit dialog commits the files that were left checked", options, async () => {
  await open();
  await settled();
  await click(view + ".git-tools button", "Commit…");
  await dialog("Commit");
  await until("document.querySelectorAll('.git-commit-file').length === 2", "the files");
  assert.equal(await evaluate("document.querySelector('.git-dialog button[type=submit]').disabled"), true, "a commit needs a message");
  await type("Say what changed");
  await evaluate("document.querySelectorAll('.git-commit-files input')[1].click()");
  await until("document.querySelector('.git-commit-files-header').textContent.includes('1 of 2 files')", "one left");
  await key("Enter", 13, 2);
  await closed();
  const sent = await evaluate<Record<string, unknown>>("gitFixture.state.calls.at(-1)");
  assert.deepEqual([sent.message, sent.paths, sent.amend], ["Say what changed", ["src/app.ts"], false]);
});

test("nothing is cut in a narrow pane", options, async () => {
  for (const width of [1100, 760, 520, 400]) {
    await open(undefined, "", { width, height: 640 });
    await settled();
    assert.deepEqual(await evaluate(`[...document.querySelectorAll('${view}.changes-header, ${view}.git-bar, ${view}.git-list')].filter(item => item.scrollWidth > item.clientWidth + 1).map(item => item.className)`), [], `${width}`);
    assert.deepEqual(await evaluate(`[...document.querySelectorAll('${view}.changes-header button, ${view}.git-bar button')].filter(item => item.checkVisibility() && item.getBoundingClientRect().right > ${width} + 1).map(item => item.textContent || item.ariaLabel)`), [], `${width}`);
  }
});

test("a pull that is chosen from the menu is not the one of the button after", options, async () => {
  await open();
  await settled();
  await click(view + ".git-tools button", "How to pull");
  await click(".bp6-popover .bp6-menu-item", "Merge when they diverged");
  await until("gitFixture.state.actions.length === 1", "the merge");
  assert.deepEqual(await lastAction(), { action: "pull", mode: "merge" });
  await until("!document.querySelector('.git-running')", "the end");
  await click(view + ".git-tools button", "Pull");
  await until("gitFixture.state.actions.length === 2", "the button");
  assert.deepEqual(await lastAction(), { action: "pull", mode: "ff" });
});

test("a commit made while the history is read far down leaves the rows where they are", options, async () => {
  await open(undefined, "gitFixture.history.push(...Array.from({ length: 700 }, (_, index) => gitFixture.commit(gitFixture.id(index, 'e'), `Older ${index}`, index < 699 ? [gitFixture.id(index + 1, 'e')] : [], 20000 + index)))");
  await until(`(document.querySelector('.git-list').scrollTop = 1e9, ${rowOf("Older 699")})`, "more than one page can hold");
  await settled();
  await evaluate("document.querySelector('.git-list').scrollTop = 28 * 1200");
  const first = "[...document.querySelectorAll('.git-row')].find(row => row.getBoundingClientRect().top >= document.querySelector('.git-list').getBoundingClientRect().top)?.dataset.commit";
  await until(`${first} === gitFixture.id(296, 'e')`, "a place far down");
  await evaluate("gitFixture.history.unshift(gitFixture.commit(gitFixture.id(1, 'f'), 'Made meanwhile', [gitFixture.id(0)], -1)); gitFixture.state.pages.length = 0; gitFixture.state.overview = { ...gitFixture.state.overview, revision: 'r2', tipsRevision: 't2' }; document.querySelector('.changes-refresh').click()");
  await until("document.querySelector('.git-list').scrollTop === 28 * 1201", "one row further down");
  assert.equal(await evaluate(first), await evaluate("gitFixture.id(296, 'e')"), "the same commit is there");
  assert.deepEqual(await evaluate("gitFixture.state.pages.map(page => [page.skip, page.limit])"), [[0, 1000], [1000, 603]], "as many as were shown are read again");
});

test("a list that is cut says so, and worktrees are made only of the project", options, async () => {
  await open(undefined, "gitFixture.state.truncated = true; gitFixture.state.overview = { ...gitFixture.overviewOf(), truncated: true }");
  await settled();
  assert.match(await evaluate("document.querySelector('.git-refs-warning').textContent"), /too many branches and tags/u);
  await click(view + ".git-tools button", "Commit…");
  await dialog("Commit");
  await until("document.querySelector('.git-dialog').textContent.includes('More files changed than are listed')", "the files that are missing");
  await open(undefined, "");
  await settled();
  await click(".git-refs-heading button", "Create a worktree…");
  await dialog("Create a worktree");
  await click(".git-dialog button", "Create");
  await closed();
  assert.equal(await evaluate("gitFixture.state.calls.at(-1).base"), await evaluate("gitFixture.id(0)"), "from the commit that is shown, wherever the project is");
  await open({ path: null, mode: "history", worktree: "/code/app/inner" }, "gitFixture.state.overview = { ...gitFixture.overviewOf(), root: '/code/app/inner', repositories: [{ root: '/code/app/inner', path: 'inner', changedFiles: 0, insertions: 0, deletions: 0 }] }");
  await settled();
  assert.equal(await evaluate(`${found(".git-refs-heading button", "Create a worktree…")}.disabled`), true);
  await menuOf(rowOf("Change 3"));
  assert.equal(await evaluate(`!!${found(".session-tab-popup [role=menuitem]", "Create a worktree here…")}`), false);
});

test("keyboard shortcuts navigate parents, back/forward, HEAD, sidebar, maximize, mode and help", options, async () => {
  await open();
  await settled();
  await evaluate("document.querySelector('.git-list').focus()");
  // j/k move through rows: uncommitted -> Merge the parser
  await key("j", 74); await key("j", 74);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Merge the parser'", "j moves to Merge the parser");
  // Metadata (Author/Parents) sits above the commit message body.
  assert.equal(await evaluate("document.querySelector('.git-detail dl').compareDocumentPosition(document.querySelector('.git-detail-message')) & Node.DOCUMENT_POSITION_FOLLOWING"), 4, "metadata precedes body");
  // p jumps to first parent, [ and ] step back and forward, Alt+ArrowLeft steps back, Shift+P jumps to second parent.
  await key("p", 80);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Change 1'", "p jumps to first parent");
  await key("[", 219);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Merge the parser'", "[ goes back");
  await key("]", 221);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Change 1'", "] goes forward");
  await key("ArrowLeft", 37, 1);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Merge the parser'", "Alt+Left goes back");
  await key("P", 80, 8);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Parse the words'", "Shift+P jumps to second parent");
  // h jumps to HEAD, u jumps to uncommitted changes.
  await key("h", 72);
  await until("document.querySelector('.git-detail h3')?.textContent === 'Merge the parser'", "h jumps to HEAD");
  await key("u", 85);
  await until("document.querySelector('.git-inspector-bar strong')?.textContent === 'Uncommitted changes'", "u selects uncommitted changes");
  // m toggles maximize, b toggles sidebar, ? toggles shortcuts popover.
  await key("m", 77);
  await until("document.querySelector('.git-history')?.dataset.maximized === 'true' && document.querySelector('.git-inspector')?.contains(document.activeElement)", "m maximizes inspector and keeps focus inside it");
  await key("m", 77);
  await until("!document.querySelector('.git-history')?.dataset.maximized && document.querySelector('.git-list') === document.activeElement", "m restores inspector and returns focus to list");
  await key("b", 66);
  await until("!document.querySelector('.git-side')", "b hides sidebar");
  await key("b", 66);
  await until("!!document.querySelector('.git-side')", "b shows sidebar");
  await key("?", 191, 8);
  await until("!!document.querySelector('.git-shortcuts')", "? opens shortcuts help");
  await key("Escape", 27);
  await until("!document.querySelector('.git-shortcuts')", "Escape closes shortcuts help");
  // 1/2 switch Changes and History modes directly from the keyboard.
  await key("1", 49);
  await until("document.querySelector('.git-panel')?.dataset.mode === 'changes'", "1 switches to Changes");
  await until("document.querySelector('.git-view[data-view=\"changes\"]')?.contains(document.activeElement)", "focus moves to Changes");
  await key("2", 50);
  await until("document.querySelector('.git-panel')?.dataset.mode === 'history'", "2 switches back to History");
});

test("a narrow pane keeps commit subjects from overlapping the time column", options, async () => {
  await open(undefined, "", { width: 280, height: 600 });
  await settled();
  assert.equal(await evaluate("getComputedStyle(document.querySelector('.git-row-subject')).overflow"), "hidden");
  assert.equal(await evaluate("getComputedStyle(document.querySelector('.git-row-time')).display"), "none");
  await open(undefined, "", { width: 380, height: 600 });
  await settled();
  const overlap = await evaluate<boolean>("(() => { const row = document.querySelectorAll('.git-row')[1]; const subj = row.querySelector('.git-row-subject').getBoundingClientRect(); const time = row.querySelector('.git-row-time').getBoundingClientRect(); return subj.right > time.left + 1; })()");
  assert.equal(overlap, false, "subject must not overlap time column");
});

test("the page had no error", options, () => assert.deepEqual(problems, []));
