import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { translate } from "./localization";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "./browserTarget";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "./testTime";

const edge = browserExecutable;
const fixture = "window.settingsFilesFixture";
const calls = (method: string) => `${fixture}.state.calls.filter(call => call.method === ${JSON.stringify(method)}).map(call => call.request)`;
// The rows of the files of the page, above its list.
const rows = "[...document.querySelectorAll('.settings-file-locations > .settings-file-location')]";
const button = (scope: string, title: string) => `${scope}.querySelector('button[title=${JSON.stringify(title)}]')`;

test("a settings page says where its files are, and opens, copies and shows them", { skip: !edge, timeout: testLimit(120_000) }, async t => {
  const root = await mkdtemp(join(tmpdir(), "codealta-settings-files-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./settingsFiles.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife",
      define: { "import.meta.env.VITE_DEMO_MODE": '"false"' }, plugins: [{ name: "isolated-settings-files", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./settingsFiles.neoastra.mount.ts", import.meta.url)) }));
      } }] });
    await writeFile(join(root, "style.css"), await readFile(new URL("../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("./style.css", import.meta.url), "utf8") + await readFile(new URL("./plugins/plugins.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(edge!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<{ result?: { value?: unknown }; exceptionDetails?: unknown }>((resolve, reject) => {
      const id = ++sequence, timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(`${method}: ${JSON.stringify(message.error)}`)); else resolve(message.result ?? {});
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value;
    };
    // An action, then the answers of the host and what React shows of them.
    const act = (script: string) => evaluate(`(async () => { ${script}; for (let turn = 0; turn < 4; turn++) await new Promise(resolve => requestAnimationFrame(() => setTimeout(resolve, 0))); return true; })()`);
    const until = async (expression: string, label = expression) => assert.equal(await evaluate(`new Promise((resolve, reject) => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      try { if (${expression}) resolve(true); else if (Date.now() > end) resolve(false); else setTimeout(check, 20); } catch (error) { reject(error); } })(); })`), true, label);
    await command("Page.enable");
    const navigate = async (url: string) => {
      const loaded = new Promise<void>((resolve, reject) => {
        const timer = setTimeout(() => { socket!.removeEventListener("message", onLoad); reject(Error(testLimitRanOut(devToolsAnswerLimit, "Page.loadEventFired"))); }, devToolsAnswerLimit);
        const onLoad = (event: MessageEvent) => {
          if ((JSON.parse(String(event.data)) as { method?: string }).method !== "Page.loadEventFired") return;
          socket!.removeEventListener("message", onLoad);
          clearTimeout(timer);
          resolve();
        };
        socket!.addEventListener("message", onLoad);
      });
      await command("Page.navigate", { url });
      await loaded;
    };
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await navigate(pathToFileURL(page).href);
    await until(`${rows}.length === 2`, "the folders of the plugins are listed above the list");

    // Each row has its scope, its whole path, and its buttons; a folder CodeAlta creates is opened before it exists.
    const home = "C:\\Users\\someone-with-a-long-name\\.alta\\plugins", work = "D:\\work\\a-project-with-a-long-name\\.alta\\plugins";
    assert.deepEqual(await evaluate(`${rows}.map(row => [row.querySelector('.settings-file-label').textContent, row.querySelector('code').textContent, row.querySelector('code').title,
      [...row.querySelectorAll('button')].map(value => value.title)])`), [
      ["Global", home, home, ["Edit in the code editor", "Copy path", "Reveal in File Explorer"]],
      ["Project", work, work, ["Edit in the code editor", "Copy path"]]]);

    // In a narrow window a path is cut at its start: its end, which says what it is, stays in view.
    await act(`${fixture}.setWidth(430)`);
    assert.deepEqual(await evaluate(`${rows}.map(row => { const code = row.querySelector('code').getBoundingClientRect(), text = row.querySelector('bdi').getBoundingClientRect(), frame = row.getBoundingClientRect();
      return [text.left < code.left - 1, Math.abs(text.right - code.right) <= 1, code.height < 24, [...row.querySelectorAll('button')].every(value => value.getBoundingClientRect().right <= frame.right + 1)]; })`),
      [[true, true, true, true], [true, true, true, true]], "start cut, end shown, one line, buttons in the row");
    // Nothing of the page is wider than the page: what would make it scroll sideways is named.
    assert.deepEqual(await evaluate(`(() => { const page = document.querySelector('main'), edge = page.getBoundingClientRect().right - parseFloat(getComputedStyle(page).paddingRight);
      return [...page.querySelectorAll('*')].filter(value => value.getBoundingClientRect().right > edge + 1 && value.getBoundingClientRect().width > 0)
        .map(value => value.tagName.toLowerCase() + '.' + value.className).slice(0, 6); })()`), [], "the page does not scroll sideways");
    await act(`${fixture}.setWidth(900)`);

    // Open: the page names the folder by kind and scope, never by its path, and leaves Settings once it is shown.
    await act(`${button(`${rows}[0]`, "Edit in the code editor")}.click()`);
    assert.deepEqual(await evaluate(calls("files.open")), [{ expectedEpoch: "epoch", projectId: "p", kind: "plugins", scope: "Global", id: null, part: null }]);
    assert.equal(await evaluate(`${fixture}.state.opened`), 1);
    // A folder that cannot be shown says so, and the page stays.
    await act(`${fixture}.state.openStatus = "failed"; ${button(`${rows}[1]`, "Edit in the code editor")}.click()`);
    assert.equal(await evaluate(`${fixture}.state.opened`), 1);
    assert.equal(await evaluate("document.querySelector('[role=alert].bp6-callout')?.textContent"), translate("en", "The file could not be opened."));
    await act(`${fixture}.state.openStatus = "ok"`);

    // Copy and show.
    await act(`${button(`${rows}[1]`, "Copy path")}.click()`);
    assert.deepEqual(await evaluate(`${fixture}.state.copied`), [work]);
    await act(`${button(`${rows}[0]`, "Reveal in File Explorer")}.click()`);
    assert.deepEqual(await evaluate(calls("files.reveal")), [{ expectedEpoch: "epoch", projectId: "p", kind: "plugins", scope: "Global", id: null, part: null }]);

    // The card of a source plugin has the path of its folder, shown in the file manager by the id of that folder.
    const card = (name: string) => `[...document.querySelectorAll('.plugin-cards .plugin-card')].find(value => value.querySelector('strong').textContent === ${JSON.stringify(name)})`;
    assert.equal(await evaluate(`${card("commits")}.querySelector('.settings-file-location code').title`), `${home}\\commits`);
    assert.equal(await evaluate(`${card("MCP")}.querySelector('.settings-file-location')`), null, "A plugin that ships with CodeAlta has no folder.");
    await act(`${button(card("commits"), "Reveal in File Explorer")}.click()`);
    assert.deepEqual(await evaluate(calls("reveal")), [{ expectedEpoch: "epoch", projectId: "plugin:global:commits", path: "" }]);

    // A configuration file that does not parse is named in red above the list, and is opened from there.
    const problem = "document.querySelector('.plugin-problems .plugin-failure')";
    assert.equal(await evaluate(`[...${problem}.childNodes].filter(node => node.nodeType === Node.TEXT_NODE).map(node => node.textContent).join("")`),
      translate("en", "The configuration file {path} could not be read.", { path: "D:\\work\\a-project-with-a-long-name\\.alta\\config.toml" }) + " (2,1): expected ]");
    assert.equal(await evaluate(`getComputedStyle(${problem}).color !== getComputedStyle(${card("commits")}.querySelector('strong')).color`), true, "what could not be read is not in the color of the text");
    await act(`${button(problem, "Edit in the code editor")}.click()`);
    assert.deepEqual(await evaluate(`${calls("files.open")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", kind: "config", scope: "Project", id: null, part: null });
    assert.equal(await evaluate(`${fixture}.state.opened`), 2);

    // Remove: the red button of a source plugin asks first, with the name of what goes; a built-in plugin has none.
    const trash = (name: string) => `${card(name)}.querySelector('button.bp6-intent-danger')`;
    const confirm = "document.querySelector('.provider-settings-confirm')";
    assert.equal(await evaluate(`${trash("MCP")}`), null);
    assert.equal(await evaluate(`${trash("commits")}.getAttribute('aria-label')`), "Remove commits");
    assert.equal(await evaluate(`getComputedStyle(${trash("commits")}).color !== getComputedStyle(${button(card("commits"), "Edit in the code editor")}).color`), true, "the button is red");
    await act(`${trash("commits")}.click()`);
    await until(`${confirm} !== null`, "the confirmation is shown");
    assert.equal(await evaluate(`${confirm}.querySelector('p').textContent`), translate("en", "Remove {name}?", { name: "commits" }));
    assert.deepEqual(await evaluate(calls("delete")), [], "Nothing is removed before it is confirmed.");
    // The folder could not be moved: the page says so, and the plugin stays listed.
    await act(`${fixture}.state.deleteStatus = "trash_failed"; ${confirm}.querySelector('button').click()`);
    assert.deepEqual(await evaluate(calls("delete")), [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", id: "commits", key: null }]);
    await until(`document.querySelector('[role=alert].bp6-callout')?.textContent === ${JSON.stringify(translate("en", "It could not be moved to the Trash."))}`, "the failure is said");
    assert.equal(await evaluate(`${card("commits")} !== undefined`), true);
    // Confirmed again, it is removed: the list is read again without it, and the other plugin stays.
    await until(`${confirm} === null`, "the confirmation closed");
    await act(`${fixture}.state.deleteStatus = "ok"; ${trash("commits")}.click()`);
    await until(`${confirm} !== null`);
    await act(`${confirm}.querySelector('button').click()`);
    await until(`${card("commits")} === undefined`, "the removed plugin is no longer listed");
    assert.equal(await evaluate("document.querySelector('[role=status].bp6-callout')?.textContent"), translate("en", "Removed."));
    assert.equal(await evaluate(`${card("local")} !== undefined && ${calls("delete")}.length === 2`), true);

    // Turning off or building again a plugin whose agents are at work asks first, beside its row; one without is changed at once.
    const question = "document.querySelector('.confirm-form')";
    const toggle = `${card("local")}.querySelector('.bp6-switch input')`;
    const enabledCalls = `${calls("setEnabled")}.length`;
    // The row in view, as the user sees it when they click its switch.
    await act(`${card("local")}.scrollIntoView({ block: "nearest" })`);
    await act(`${toggle}.click()`);
    assert.equal(await evaluate(enabledCalls), 1, "no session at work: turned off at once");
    assert.equal(await evaluate(question), null);
    await act(`${fixture}.state.providerSessions.local = 2; ${toggle}.click()`);
    await until(`${question} !== null`, "the question is asked");
    assert.deepEqual(await evaluate(`[${question}.querySelector('strong').textContent, ${question}.querySelector('p').textContent]`),
      [translate("en", "Turn off {name}?", { name: "local" }), translate("en", "{count} sessions run with its agents: their turns are stopped. They can go on later.", { count: 2 })]);
    // Measured once it has opened: its animation scales it.
    await until(`!${question}.closest('.bp6-popover').parentElement.className.includes('appear-active')`, "the question has opened");
    // Below the row, at its end where its switch is, or above it when the row is near the bottom of the window.
    assert.equal(await evaluate(`(() => { const asked = ${question}.closest('.bp6-popover').getBoundingClientRect(), row = ${card("local")}.getBoundingClientRect();
      return (Math.abs(asked.top - row.bottom) < 24 || Math.abs(asked.bottom - row.top) < 24) && Math.abs(asked.right - row.right) < 24; })()`), true, "beside the row");
    assert.equal(await evaluate(enabledCalls), 1, "nothing is turned off before the answer");
    await act(`[...${question}.querySelectorAll('.rename-actions button')][0].click()`);
    await until(`${question} === null`, "Cancel closes the question");
    assert.equal(await evaluate(enabledCalls), 1);
    // Building it again asks the same way, and goes on once answered.
    await act(`${fixture}.state.providerSessions.local = 1; ${button(card("local"), "Build and reload")}.click()`);
    await until(`${question} !== null`, "the question of a reload");
    assert.deepEqual(await evaluate(`[${question}.querySelector('strong').textContent, ${question}.querySelector('p').textContent]`),
      [translate("en", "Build and reload {name}?", { name: "local" }), translate("en", "A session runs with its agents: its turn is stopped. It can go on later.")]);
    await act(`[...${question}.querySelectorAll('.rename-actions button')][1].click()`);
    await until(`${calls("reload")}.length === 1 && ${question} === null`, "reloaded once answered");
    // Not asked again once the user said so.
    await act(`${toggle}.click()`);
    await until(`${question} !== null`);
    await act(`${question}.querySelector('input[type=checkbox]').click()`);
    await act(`[...${question}.querySelectorAll('.rename-actions button')][1].click()`);
    await until(`${enabledCalls} === 2 && ${fixture}.state.stopQuestionDismissed`, "turned off, and the question is not asked again");
    await act(`${toggle}.click()`);
    await until(`${enabledCalls} === 3`, "turned off at once");
    assert.equal(await evaluate(question), null);

    await t.test("a built-in plugin's switch writes Global even with Project selected", async () => {
      const projectScope = "[...document.querySelectorAll('.settings-scope button')].find(value => value.textContent === 'Project: a-project')";
      await act(`${projectScope}.click()`);
      await act(`${card("Jira")}.querySelector('.bp6-switch input').click()`);
      await until(`${calls("setEnabled")}.length === 4`);
      assert.deepEqual(await evaluate(`${calls("setEnabled")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", scope: "Global", id: "jira", enabled: false, key: null });
    });

    await t.test("Git selection is visible and current, with no default folders or stale reviews", async () => {
      const byText = (text: string) => `[...document.querySelectorAll("button")].find(button => button.textContent.trim() === ${JSON.stringify(text)})`;
      const fill = (selector: string, value: string) => `const field = document.querySelector('${selector}');
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(field, ${JSON.stringify(value)});
        field.dispatchEvent(new Event("input", { bubbles: true }))`;
      await act(`const f = ${fixture}; f.setWidth(430);
        f.state.listed = ["first", "second"].map(id => ({ ...f.state.listed[0], id, name: id, scope: "Project", folder: null, path: null,
          origin: "git", git: { key: id, owner: "project/config.toml", repo: "https://github.com/team/tools", path: "plugins/" + id,
            selector: "main", installed: "b".repeat(40), latest: "a".repeat(40), checkedAt: new Date().toISOString(),
            admission: "Verified", update: "Available", actions: ["upgrade","check","source"] } })); f.setEpoch("git")`);
      await until(`document.querySelectorAll(".plugin-git input").length === 2`);
      await act(`${byText("Install from Git")}.click()`);
      assert.equal(await evaluate('document.querySelector(".plugin-git-panel code").textContent'), work.replace(/plugins$/, "config.toml"));
      await act(fill(".plugin-git-panel input", "https://github.com/team/tools"));
      await act(`${byText("Inspect")}.click()`);
      assert.deepEqual(await evaluate(`[...document.querySelectorAll(".plugin-git-panel input[type=checkbox]")].map(c => c.checked)`), [false, false, true]);
      assert.equal(await evaluate(`${byText("Review changes")}.disabled`), true);
      assert.equal(await evaluate(`[...document.querySelectorAll(".plugin-git-panel, .plugin-git")].every(e => e.scrollWidth <= e.clientWidth + 1)`), true);
      await act(`document.querySelector(".plugin-git-panel input[type=checkbox]").click()`);
      assert.equal(await evaluate(`${byText("Review changes")}.disabled`), false);
      await act(`${byText("Install from Git")}.click()`);
      const all = '[...document.querySelectorAll("label")].find(l => l.textContent === "Select visible").querySelector("input")';
      await act(`${all}.click()`);
      assert.equal(await evaluate(`${byText("Upgrade selected (2)")}.disabled`), false);
      await act(fill(".plugin-toolbar-search input", "second"));
      assert.equal(await evaluate('document.querySelectorAll(".plugin-git input:checked").length'), 0);
      await act(`${all}.click(); ${fixture}.state.holdGit = true`);
      await act(`${byText("Upgrade selected (1)")}.click()`);
      assert.deepEqual(await evaluate(`${calls("git")}.at(-1).selection.map(r => r.id)`), ["second"]);
      assert.equal(await evaluate(`!!document.querySelector(".plugin-git-progress [role=status]") && !document.querySelector("progress") && ${byText("Cancel")}.disabled === false`), true,
        "what runs is said beside a Cancel button that stays active");
      await act(`${fixture}.setProjectId("another")`);
      await act(`${fixture}.state.pendingGit()`);
      assert.equal(await evaluate('document.body.textContent.includes("stale-owner")'), false);

      // When system verification is unavailable, opening Install from Git shows the reason up front and disables Inspect.
      const reason = "Windows Hello is not available in a Remote Desktop session, and Windows credential verification is unavailable: This Windows session is not interactive.";
      await act(`const f = ${fixture}; f.state.holdGit = false; f.state.verification = { available: false, reason: ${JSON.stringify(reason)} }; f.setEpoch("git-unverified")`);
      await until(`document.querySelector(".plugin-git-notice")?.textContent.includes(${JSON.stringify(reason)})`, "external plugins surface verification unavailability up front");
      await act(`${byText("Install from Git")}.click()`);
      await until(`document.querySelector(".plugin-git-panel .plugin-git-warnings")?.textContent.includes(${JSON.stringify(reason)})`, "Install from Git shows the verification reason immediately");
      await act(fill(".plugin-git-panel input", "https://github.com/team/tools"));
      assert.equal(await evaluate(`${byText("Inspect")}.disabled`), true, "Inspect stays disabled while system verification is unavailable");
      await act(`${byText("Install from Git")}.click()`);
      await act(`const f = ${fixture}; f.state.verification = { available: true, reason: null }; f.setEpoch("git-verified")`);
      await act(`${byText("Install from Git")}.click()`);
      await until(`document.querySelector(".plugin-git-panel .plugin-git-warnings") === null`, "Install from Git clears the warning once verification is available");
      await act(fill(".plugin-git-panel input", "https://github.com/team/tools"));
      assert.equal(await evaluate(`${byText("Inspect")}.disabled`), false);

      // A reopened panel checks again even without a new listing. An aborted probe must not affect its successor.
      await act(`${byText("Install from Git")}.click(); ${fixture}.state.holdAvailability = true`);
      await act(`${byText("Install from Git")}.click()`);
      await act(fill(".plugin-git-panel input", "https://github.com/team/tools"));
      assert.equal(await evaluate(`${byText("Inspect")}.disabled`), true, "wait for the new probe before inspecting");
      await act(`${byText("Install from Git")}.click(); ${fixture}.state.holdAvailability = false`);
      await act(`${byText("Install from Git")}.click()`);
      await act(fill(".plugin-git-panel input", "https://github.com/team/tools"));
      await until(`!${byText("Inspect")}.disabled`);
      await act(`const f = ${fixture}; f.state.verification = { available: false, reason: "stale probe" }; f.state.pendingGit()`);
      assert.equal(await evaluate(`${byText("Inspect")}.disabled`), false);
      assert.equal(await evaluate('document.body.textContent.includes("stale probe")'), false);
    });

    // The Skills page, when the configuration file of the user does not parse: the skills are listed all the same,
    // and the file is named in red above the list, where it is opened in the code editor.
    await navigate(pathToFileURL(page).href + "?skills");
    await until(`document.querySelectorAll('.skill-settings .settings-editor-rows .bp6-card').length === 2`, "the skills are listed although a configuration file was not read");
    // The list is in groups by origin, the project first: each heading counts the skills of its group that are enabled.
    assert.deepEqual(await evaluate(`[...document.querySelectorAll('.skill-settings .settings-editor-rows .bp6-card strong')].map(value => value.textContent)`), ["triage", "release-notes"]);
    assert.deepEqual(await evaluate(`[...document.querySelectorAll('.skill-settings .skill-group-heading')].map(value => [value.querySelector('h3').textContent, value.querySelector('.skill-group-count').textContent])`),
      [["Project", "1/1"], ["User", "1/1"]]);
    assert.equal(await evaluate("document.querySelector('.skill-settings .bp6-non-ideal-state')"), null, "the page is not blank");
    assert.equal(await evaluate(`[...${problem}.childNodes].filter(node => node.nodeType === Node.TEXT_NODE).map(node => node.textContent).join("")`),
      translate("en", "The configuration file {path} could not be read.", { path: "C:\\Users\\someone\\.alta\\config.toml" }) + " (1,8): expected ]");
    assert.equal(await evaluate(`(${problem}.compareDocumentPosition(document.querySelector('.skill-settings .settings-editor-rows')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0`), true,
      "the file is named above the list");
    await act(`${button(problem, "Edit in the code editor")}.click()`);
    assert.deepEqual(await evaluate(`${calls("files.open")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", kind: "config", scope: "Global", id: null, part: null });
    assert.equal(await evaluate(`${fixture}.state.opened`), 1, "the window leaves Settings for the code editor");

    // Malformed metadata must not collapse rows, suppress their details or send an empty name to removal.
    await navigate(pathToFileURL(page).href + "?skills=invalid");
    const skillRows = "[...document.querySelectorAll('.skill-settings .settings-editor-rows .bp6-card')]";
    const skillRow = (name: string) => `${skillRows}.find(value => value.querySelector('strong').textContent === ${JSON.stringify(name)})`;
    const skillDetail = "document.querySelector('.skill-detail')";
    await until(`${skillRows}.length === 4`, "unnamed skills and duplicate names each have their own row");
    assert.deepEqual(await evaluate(`${skillRows}.map(row => row.querySelector('input').disabled)`), [true, true, false, false], "only usable names have enablement switches");
    assert.equal(await evaluate("document.querySelector('.settings-scope [aria-checked=true]')?.textContent"), "Global");
    await act(`${skillRow("Broken second")}.querySelector('strong').click()`);
    await until(`${skillDetail}?.querySelector('.skill-detail-diagnostics')?.textContent.includes('Broken second: invalid YAML.')`, "the second unnamed skill has its own diagnostic");
    assert.equal(await evaluate(`${skillRow("Broken second")}.getAttribute('aria-current')`), "true");
    assert.equal(await evaluate(`${skillRow("Broken first")}.getAttribute('aria-current')`), null);
    assert.deepEqual(await evaluate(`${calls("skills.detail")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", id: "broken-second", name: null, source: "ProjectAlta", spaceId: null });
    await until(`${skillDetail}?.querySelector('.skill-detail-instructions')?.textContent.includes('Instructions for broken-second')`, "the right body is shown");
    assert.ok((await evaluate(`${skillDetail}.textContent`) as string).includes("C:\\skills\\broken-second\\SKILL.md"));

    // Bulk toggles name the filter, and the host switches every usable name that matches it.
    const bulk = (text: string) => `[...document.querySelectorAll('.settings-editor-toolbar button')].find(value => value.textContent === ${JSON.stringify(text)})`;
    await act(`${bulk("Disable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 1`);
    assert.deepEqual(await evaluate(calls("skills.setMatchingEnabled")), [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "", enabled: false, spaceId: null, sources: null, state: null }]);
    assert.deepEqual(await evaluate(calls("skills.setAllEnabled")), []);
    assert.deepEqual(await evaluate(calls("skills.setEnabled")), []);
    const filter = (text: string) => `(() => { const input = document.querySelector('input[type=search]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(text)}); input.dispatchEvent(new Event('input', { bubbles: true })); })()`;
    await act(filter("Broken"));
    assert.deepEqual(await evaluate(`[${bulk("Enable all")}.disabled, ${bulk("Disable all")}.disabled]`), [true, true], "a list with only unnamed skills has no bulk toggle action");
    await act(filter(""));
    await until(`${skillDetail}?.querySelector('.skill-detail-diagnostics')?.textContent.includes('Broken second: invalid YAML.')`);

    // Cached detail is fenced by project and epoch as well as row id, even when the fake host takes time to answer.
    for (const [change, context] of [[`${fixture}.setProjectId('other')`, "epoch/other"], [`${fixture}.setEpoch('next')`, "next/other"]]) {
      await act(`${fixture}.state.holdDetails = true; ${change}`);
      await until(`${fixture}.state.pendingDetails.length > 0`);
      assert.equal(await evaluate(`${skillDetail}.querySelector('.skill-detail-instructions')`), null, "the old scope's detail is hidden while the new one loads");
      await act(`${fixture}.state.holdDetails = false; ${fixture}.state.pendingDetails.splice(0).forEach(value => value.resolve())`);
      await until(`${skillDetail}?.querySelector('.skill-detail-instructions')?.textContent.includes(${JSON.stringify(context)})`);
    }
    await act(`${fixture}.setEpoch('epoch'); ${fixture}.setProjectId('p')`);
    await until(`${skillDetail}?.querySelector('.skill-detail-instructions')?.textContent.includes('epoch/p')`);

    // Remove from the details while Global is selected: identity and project, not the write scope, select the file.
    await act(`${skillDetail}.querySelector('button.bp6-intent-danger').click()`);
    await until(`${confirm} !== null`);
    assert.equal(await evaluate(`${confirm}.querySelector('p').textContent`), "Remove Broken second?");
    await act(`${confirm}.querySelector('button').click()`);
    await until(`${skillRow("Broken second")} === undefined`);
    assert.deepEqual(await evaluate(calls("skills.delete")), [{ expectedEpoch: "epoch", projectId: "p", id: "broken-second", name: null, source: "ProjectAlta", spaceId: null }]);
    assert.equal(await evaluate(`${skillRow("Broken first")} !== undefined`), true, "the first unnamed skill stays");
    await until(`${confirm} === null`, "the first confirmation has closed");

    // The same is true for two files with the same nonempty name and source.
    await act(`${skillRow("Duplicate second")}.querySelector('strong').click()`);
    await until(`${skillDetail}?.querySelector('.skill-detail-instructions')?.textContent.includes('Instructions for duplicate-second')`);
    assert.equal(await evaluate(`${skillRow("Duplicate second")}.getAttribute('aria-current')`), "true");
    assert.deepEqual(await evaluate(`${calls("skills.detail")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", id: "duplicate-second", name: null, source: "ProjectAlta", spaceId: null });
    await act(`${skillRow("Duplicate second")}.querySelector('button.bp6-intent-danger').click()`);
    await until(`${confirm} !== null`);
    assert.equal(await evaluate(`${confirm}.querySelector('p').textContent`), "Remove Duplicate second?");
    await act(`${confirm}.querySelector('button').click()`);
    await until(`${skillRow("Duplicate second")} === undefined`);
    assert.deepEqual(await evaluate(`${calls("skills.delete")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", id: "duplicate-second", name: null, source: "ProjectAlta", spaceId: null });
    assert.deepEqual(await evaluate(`${skillRows}.map(row => row.querySelector('strong').textContent)`), ["Broken first", "Duplicate first"]);

    // A thousand skills listed, and thirty the host left out, in a window of 900×650: the list draws only the rows in view, every
    // row can still be reached, nothing overflows, and the bulk switches name the filter, so they reach the skills left out too.
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 650, deviceScaleFactor: 1, mobile: false });
    await navigate(pathToFileURL(page).href + "?skills=many");
    await until(`${skillRows}.length > 0`, "the many skills are listed");
    await act(`${fixture}.setHeight(650)`);
    const drawn = () => evaluate(`${skillRows}.length`) as Promise<number>;
    const names = `${skillRows}.map(row => row.querySelector('strong').textContent)`;
    assert.ok(await drawn() < 120, `only the rows in view are drawn: ${await drawn()}`);
    assert.equal((await evaluate(names) as string[])[0], "skill-0000");
    assert.equal(await evaluate("document.querySelector('.skill-settings-omitted')?.textContent"),
      "30 more skills are not listed here. Enable all and Disable all act on them too when they match the filter.");
    assert.equal(await evaluate("[...document.querySelectorAll('.skill-settings, .skill-settings .settings-editor-rows, .skill-settings-lists')].some(value => value.scrollWidth > value.clientWidth + 1)"), false, "nothing overflows sideways");
    // Down to the end, whichever element scrolls: the list itself or the dialog around it. The last row is the last skill
    // of the last group, the skills of the user.
    for (let step = 0; step < 40 && !(await evaluate(names) as string[]).includes("skill-0998"); step++) {
      await act("for (const value of [document.querySelector('.skill-settings .settings-editor-rows'), document.querySelector('.skill-settings-lists'), document.querySelector('.settings-dialog-content')]) value.scrollTop += 4000");
    }
    assert.ok((await evaluate(names) as string[]).includes("skill-0998"), "the last listed skill is reached");
    assert.ok(await drawn() < 120, `the end draws only the rows in view: ${await drawn()}`);
    // Back to the top, and the rows drawn there again.
    await act("for (const value of [document.querySelector('.skill-settings .settings-editor-rows'), document.querySelector('.skill-settings-lists'), document.querySelector('.settings-dialog-content')]) value.scrollTop = 0");
    await until(`${names}.includes('skill-0000')`, "the first rows are drawn again at the top");

    // A filter of a few skills draws them all; Disable all sends the filter, and the host switches what matches it.
    await act(filter("task 12"));
    await until(`${skillRows}.length === 11`, "skill 12 and skills 120 to 129");
    await act(`${bulk("Disable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 1`);
    assert.deepEqual(await evaluate(`${calls("skills.setMatchingEnabled")}.at(-1)`), { expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "task 12", enabled: false, spaceId: null, sources: null, state: null });
    assert.equal(await evaluate(`${fixture}.state.skills.filter(value => !value.enabled).length`), 11);
    // Without a filter, every skill: the thirty left out of the listing too.
    await act(filter(""));
    await act(`${bulk("Disable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 2`);
    assert.equal(await evaluate(`${fixture}.state.skills.filter(value => !value.enabled).length`), 1030);

    // The skills of the MCP servers, below the local ones: a group per server, which its heading names, each skill with a
    // mark when it has the name of a local skill, and its switch, which writes to the scope chosen on the page.
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await navigate(pathToFileURL(page).href + "?skills=mcp");
    const localRows = "[...document.querySelectorAll('.skill-settings .settings-editor-rows:not(.skill-settings-mcp) > .bp6-card')]";
    const mcpRows = "[...document.querySelectorAll('.skill-settings-mcp [data-mcp-skill]')]";
    const mcpRow = (name: string) => `${mcpRows}.find(value => value.querySelector('strong').textContent === ${JSON.stringify(name)})`;
    const mcpDetail = "document.querySelector('.skill-mcp-detail')";
    await until(`${mcpRows}.length === 3 && ${localRows}.length === 2`, "the skills of the servers are listed with the local ones");
    assert.deepEqual(await evaluate("[...document.querySelectorAll('.skill-settings-mcp .settings-editor-group')].map(value => value.textContent)"),
      ["From the MCP server billing", "From the MCP server docs-server-with-a-long-name"]);
    assert.deepEqual(await evaluate(`${mcpRows}.map(row => [row.querySelector('strong').textContent, [...row.querySelectorAll('.bp6-tag')].map(tag => tag.textContent),
      row.querySelector('input').getAttribute('aria-label'), row.querySelector('input').checked])`), [
      ["refunds", [], "Enable refunds from billing", true],
      ["release-notes", ["Named like a local skill"], "Enable release-notes from billing", true],
      ["live-search", [], "Enable live-search from docs-server-with-a-long-name", false]]);
    assert.equal(await evaluate("document.querySelector('.skill-settings-mcp-problem')?.textContent"), "skill://docs/broken/SKILL.md: the frontmatter has no name.");
    assert.equal(await evaluate("(document.querySelector('.skill-settings .settings-editor-rows:not(.skill-settings-mcp)').compareDocumentPosition(document.querySelector('.skill-settings-mcp')) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0"), true,
      "the skills of the servers come after the local ones");
    assert.equal(await evaluate(`${mcpDetail} === null && ${localRows}[0].getAttribute('aria-current') === 'true'`), true, "the first local skill is selected first");
    // The switch, in the Global scope, then in the scope of the project.
    await act(`${mcpRow("refunds")}.querySelector('input').click()`);
    await until(`${calls("skills.setMcpEnabled")}.length === 1 && !${mcpRow("refunds")}.querySelector('input').checked`, "the switch writes and the list is read again");
    assert.deepEqual(await evaluate(calls("skills.setMcpEnabled")),
      [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", server: "billing", uri: "skill://billing/refunds/SKILL.md", name: "refunds", enabled: false }]);
    assert.deepEqual(await evaluate(calls("skills.setEnabled")), [], "a skill of a server is not switched by its name");
    await act("[...document.querySelectorAll('.settings-scope button')].find(value => value.textContent === 'Project: a-project').click()");
    await act(`${mcpRow("refunds")}.querySelector('input').click()`);
    await until(`${calls("skills.setMcpEnabled")}.length === 2 && ${mcpRow("refunds")}.querySelector('input').checked`);
    assert.deepEqual(await evaluate(`${calls("skills.setMcpEnabled")}.at(-1)`),
      { expectedEpoch: "epoch", projectId: "p", scope: "Project", server: "billing", uri: "skill://billing/refunds/SKILL.md", name: "refunds", enabled: true });

    // Its details: the fields of its SKILL.md, allowed-tools marked ignored, its files with their sizes, and its approval.
    await act(`${mcpRow("refunds")}.querySelector('strong').click()`);
    await until(`${mcpDetail}?.querySelector('h2')?.textContent === 'refunds'`, "a skill of a server shows its details");
    assert.equal(await evaluate(`${mcpRow("refunds")}.getAttribute('aria-current') === 'true' && ${localRows}.every(row => !row.hasAttribute('aria-current'))`), true,
      "one row is selected, among the local and the servers' skills");
    assert.deepEqual(await evaluate(`[...${mcpDetail}.querySelectorAll('.skill-detail-facts > div')].map(row => [row.querySelector('dt').textContent, row.querySelector('dd').textContent])`), [
      ["Address", "skill://billing/refunds/SKILL.md"], ["Approval", "ApprovedForget approval"], ["license", "MIT"], ["allowed-tools", "Bash(git:*) ReadIgnored"],
      ["Files", "2 files, 3 KBSKILL.md 1 KBscripts/a-script-with-a-rather-long-name-to-wrap.ps1 2 KB"]]);
    // Its SKILL.md is read from its server when asked, shown as the local ones are, without its frontmatter.
    const showContent = `${mcpDetail}.querySelector('[data-mcp-show-content]')`;
    await act(`${showContent}.click()`);
    await until(`${mcpDetail}.querySelector('.skill-detail-instructions h1')?.textContent === 'From billing'`, "the SKILL.md is shown");
    assert.deepEqual(await evaluate(calls("skills.mcpContent")), [{ expectedEpoch: "epoch", projectId: "p", server: "billing", uri: "skill://billing/refunds/SKILL.md" }]);
    assert.deepEqual(await evaluate(`[${mcpDetail}.querySelector('.skill-detail-instructions').textContent.includes('name:'), ${mcpDetail}.querySelector('[data-mcp-unverified]'), ${showContent}.textContent]`),
      [false, null, "Hide content"]);
    await act(`${showContent}.click()`);
    assert.equal(await evaluate(`${mcpDetail}.querySelector('.skill-detail-instructions')`), null, "the content is hidden again");
    // Content the host could not check against the listing says so; a read that fails says why.
    await act(`${fixture}.state.mcpContentVerified = false; ${showContent}.click()`);
    await until(`${mcpDetail}.querySelector('[data-mcp-unverified]')?.textContent === 'Not verified' && !!${mcpDetail}.querySelector('.skill-detail-instructions')`);
    await act(`${showContent}.click(); ${fixture}.state.mcpContentStatus = "read_failed"`);
    await act(`${showContent}.click()`);
    await until(`${mcpDetail}.querySelector('[role=alert]')?.textContent === 'The server did not answer.'`, "the failure is said in place");
    await act(`${showContent}.click()`);
    // Forget approval asks first, beside its button; then the next load of the skill asks again.
    await act(`${mcpDetail}.querySelector('[data-mcp-forget]').click()`);
    await until(`${confirm} !== null`, "the confirmation is shown");
    assert.equal(await evaluate(`${confirm}.querySelector('p').textContent`), "Forget the approval of refunds?");
    assert.deepEqual(await evaluate(calls("skills.forgetMcpApproval")), [], "nothing is forgotten before it is confirmed");
    await act(`${confirm}.querySelector('button').click()`);
    await until(`${mcpDetail}.querySelector('[data-mcp-approval]')?.dataset.mcpApproval === 'not_approved'`, "the approval is forgotten");
    assert.deepEqual(await evaluate(calls("skills.forgetMcpApproval")), [{ expectedEpoch: "epoch", projectId: "p", server: "billing", uri: "skill://billing/refunds/SKILL.md" }]);
    assert.deepEqual(await evaluate(`[${mcpDetail}.querySelector('[data-mcp-approval]').textContent, ${mcpDetail}.querySelector('[data-mcp-forget]')]`), ["Not approved", null]);
    await until(`${confirm} === null`, "the confirmation closed");
    // A skill whose files changed since it was approved can be forgotten too; one its server generates has no files to list.
    await act(`${mcpRow("release-notes")}.querySelector('strong').click()`);
    await until(`${mcpDetail}?.querySelector('[data-mcp-approval]')?.textContent === 'Changed since it was approved' && !!${mcpDetail}.querySelector('[data-mcp-forget]')`);
    await act(`${mcpRow("live-search")}.querySelector('strong').click()`);
    await until(`${mcpDetail}?.querySelector('h2')?.textContent === 'live-search'`);
    assert.deepEqual(await evaluate(`[[...${mcpDetail}.querySelectorAll('header .bp6-tag')].map(tag => tag.textContent), ${mcpDetail}.querySelector('[data-mcp-approval]').textContent,
      ${mcpDetail}.querySelector('[data-mcp-forget]'), [...${mcpDetail}.querySelectorAll('dt')].some(value => value.textContent === 'Files')]`),
      [["MCP · docs-server-with-a-long-name", "Disabled", "Generated by its server"], "Allowed once only", null, false]);
    // The filter keeps the skills of the servers that match it, and a local skill selected again shows its own details.
    await act(filter("refunds"));
    await until(`${mcpRows}.length === 1 && ${localRows}[0].textContent === 'No skill matches the filter.'`);
    assert.equal(await evaluate(`${mcpDetail}?.querySelector('h2')?.textContent`), "refunds", "with no local skill shown, the first skill of a server is");
    await act(filter(""));
    await act(`${localRows}[1].querySelector('strong').click()`);
    await until(`${mcpDetail} === null && ${localRows}[1].getAttribute('aria-current') === 'true' && ${mcpRows}.every(row => !row.hasAttribute('aria-current'))`);
    // Reload reads both lists again.
    const listed = await evaluate(`[${calls("skills.list")}.length, ${calls("skills.listMcp")}.length]`) as number[];
    await act("[...document.querySelectorAll('.settings-editor-actions button')].find(value => value.textContent === 'Reload').click()");
    await until(`${calls("skills.list")}.length > ${listed[0]} && ${calls("skills.listMcp")}.length > ${listed[1]}`, "Reload reads the local skills and those of the servers");
    // In a window of 900×650, with the details of a skill of a server: nothing is wider than the page.
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 650, deviceScaleFactor: 1, mobile: false });
    await act(`${fixture}.setHeight(650); ${mcpRow("refunds")}.querySelector('strong').click()`);
    await until(`${mcpDetail}?.querySelector('h2')?.textContent === 'refunds'`);
    assert.deepEqual(await evaluate(`(() => { const page = document.querySelector('main'), edge = page.getBoundingClientRect().right - parseFloat(getComputedStyle(page).paddingRight);
      return [...page.querySelectorAll('*')].filter(value => value.getBoundingClientRect().right > edge + 1 && value.getBoundingClientRect().width > 0)
        .map(value => value.tagName.toLowerCase() + '.' + value.className).slice(0, 6); })()`), [], "the page does not scroll sideways");
    assert.equal(await evaluate("[...document.querySelectorAll('.skill-settings, .skill-settings-lists, .skill-settings-mcp, .skill-mcp-detail')].some(value => value.scrollWidth > value.clientWidth + 1)"), false);

    // A host that could not list the skills of the servers: the local list stays whole and usable, and says it.
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await navigate(pathToFileURL(page).href + "?skills=mcp-failed");
    await until(`${localRows}.length === 2 && !!document.querySelector('.skill-settings-mcp-failed')`, "the local skills are listed although the servers' could not be read");
    assert.deepEqual(await evaluate("[document.querySelector('.skill-settings-mcp'), document.querySelector('.skill-settings-mcp-failed').textContent]"),
      [null, "The skills of the MCP servers could not be read."]);
    await act(`${localRows}[0].querySelector('input').click()`);
    await until(`${calls("skills.setEnabled")}.length === 1`);
    assert.deepEqual(await evaluate(calls("skills.setEnabled")), [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", name: "triage", enabled: false }]);

    // Skills of every origin: the overview counts them by origin and by state, and each count filters the list.
    await navigate(pathToFileURL(page).href + "?skills=origins");
    const chips = (group: string) => `[...document.querySelectorAll('.skill-overview .skill-chip[data-skill-${group}]')]`;
    const chip = (group: string, value: string) => `document.querySelector('.skill-overview .skill-chip[data-skill-${group}=${JSON.stringify(value)}]')`;
    const headings = "[...document.querySelectorAll('.skill-settings-lists .skill-group-heading')]";
    const shownNames = `${localRows}.map(row => row.querySelector('strong').textContent)`;
    await until(`${mcpRows}.length === 3 && ${localRows}.length === 9`, "the skills of every origin are listed");
    assert.deepEqual(await evaluate(`${chips("origin")}.map(value => [value.dataset.skillOrigin, value.textContent, value.getAttribute('aria-pressed')])`), [
      ["all", "All12", "true"], ["project", "Project3", "false"], ["user", "User1", "false"], ["claude", "Claude Code2", "false"], ["copilot", "GitHub Copilot1", "false"],
      ["plugin", "Plugins1", "false"], ["builtin", "Built-in1", "false"], ["mcp", "MCP3", "false"]]);
    assert.deepEqual(await evaluate(`[...${chips("status")}, ...${chips("arrangement")}].map(value => value.textContent)`),
      ["Enabled10", "Disabled2", "Manual only1", "Needs attention1", "Used recently2"]);
    assert.deepEqual(await evaluate(`${headings}.map(value => [value.querySelector('h3').textContent, value.querySelector('.skill-group-count').textContent, !!value.querySelector('.brand-icon')])`), [
      ["Project", "2/3", false], ["User", "1/1", false], ["Claude Code", "2/2", true], ["GitHub Copilot", "1/1", true], ["Plugins", "1/1", false], ["Built-in", "1/1", false],
      ["From the MCP server billing", "2/2", false], ["From the MCP server docs-server-with-a-long-name", "0/1", false]]);
    // A row has the icon of the folder its skill is read from, which says where that is, and whose the skill is when its heading does not.
    assert.deepEqual(await evaluate(`${localRows}.map(row => [row.querySelector('strong').textContent, row.querySelector('.skill-row-logo').dataset.skillLayout, row.querySelector('.skill-row-logo').title,
      row.querySelector('.skill-row-cue')?.textContent ?? null])`), [
      ["triage", "alta", "Skill of the project, read from .alta/skills", null], ["house-style", "agents", "Skill of the project, read from .agents/skills", null],
      ["deploy", "folder", "Skill of an added folder: tools/skills", null], ["release-notes", "alta", "Skill of the user, read from ~/.alta/skills", null],
      ["commit", "claude", "Skill of the project, read from .claude/skills", "Project"], ["review", "claude", "Skill of the user, read from ~/.claude/skills", "User"],
      ["pr-summary", "copilot", "Skill of the user, read from ~/.copilot/skills", "User"], ["jira-triage", "plugin", "Skill of the plugin jira", "jira"],
      ["artifact-page", "builtin", "Skill that ships with CodeAlta", null]]);
    // A group folds away its rows, and unfolds them.
    const foldGroup = (group: string) => `document.querySelector('.skill-group-heading[data-skill-group=${JSON.stringify(group)}] .skill-group-toggle')`;
    await act(`${foldGroup("#group:project")}.click()`);
    assert.deepEqual(await evaluate(`[${localRows}.length, ${foldGroup("#group:project")}.getAttribute('aria-expanded'), ${foldGroup("#group:project")}.getAttribute('aria-label')]`), [6, "false", "Expand Project"]);
    await act(`${foldGroup("#group:project")}.click(); ${foldGroup("mcp:billing")}.click()`);
    assert.deepEqual(await evaluate(`[${localRows}.length, ${mcpRows}.length, ${foldGroup("mcp:billing")}.getAttribute('aria-expanded')]`), [9, 1, "false"]);
    await act(`${foldGroup("mcp:billing")}.click()`);
    // An origin: its skills alone, and the bulk switches name its sources to the host.
    await act(`${chip("origin", "claude")}.click()`);
    assert.deepEqual(await evaluate(`[${shownNames}, ${mcpRows}.length, ${chip("origin", "claude")}.getAttribute('aria-pressed'), ${chip("origin", "all")}.getAttribute('aria-pressed')]`),
      [["commit", "review"], 0, "true", "false"]);
    await act(`${bulk("Disable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 1`);
    assert.deepEqual(await evaluate(`${calls("skills.setMatchingEnabled")}.at(-1)`),
      { expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "", enabled: false, spaceId: null, sources: ["ProjectClaude", "UserClaude"], state: null });
    await until(`${chip("status", "disabled")}.textContent === 'Disabled3'`, "the overview counts again once the host switched non-shadowed skills");
    // A shadowed-only filter leaves bulk switches disabled so overridden rows cannot mutate winning skills elsewhere.
    await act(`${chip("status", "issues")}.click()`);
    assert.deepEqual(await evaluate(`[${shownNames}, ${bulk("Enable all")}.disabled, ${bulk("Disable all")}.disabled]`), [["review"], true, true]);
    await act(`${chip("status", "issues")}.click()`);
    // A state with an origin: both go to the host. The same count clicked again lists every state.
    await act(`${chip("status", "manual")}.click()`);
    assert.deepEqual(await evaluate(shownNames), ["commit"]);
    await act(`${bulk("Enable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 2`);
    assert.deepEqual(await evaluate(`${calls("skills.setMatchingEnabled")}.at(-1)`),
      { expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "", enabled: true, spaceId: null, sources: ["ProjectClaude", "UserClaude"], state: "manual" });
    await act(`${chip("status", "manual")}.click()`);
    assert.deepEqual(await evaluate(`[${shownNames}, ${chip("status", "manual")}.getAttribute('aria-pressed')]`), [["commit", "review"], "false"]);
    // The MCP servers alone: no local row, and no bulk switch, which says why.
    await act(`${chip("origin", "mcp")}.click()`);
    assert.deepEqual(await evaluate(`[document.querySelector('.skill-settings .settings-editor-rows:not(.skill-settings-mcp)'), ${mcpRows}.length, ${bulk("Enable all")}.disabled, ${bulk("Disable all")}.disabled,
      document.querySelector('.skill-settings-bulk').title, document.querySelector('.skill-mcp-detail h2').textContent]`),
      [null, 3, true, true, "Enable all and Disable all switch local skills: a skill of an MCP server is switched in its row.", "refunds"]);
    await act(`${chip("origin", "mcp")}.click()`);
    await until(`${localRows}.length === 9`, "the same origin clicked again lists every origin");
    // A text finds a skill by where it comes from too, and the host applies the same provenance-aware filter over all rows.
    await act(filter("jira"));
    assert.deepEqual(await evaluate(shownNames), ["jira-triage"]);
    await act(filter("tools/skills"));
    assert.deepEqual(await evaluate(shownNames), ["deploy"]);
    await act(`${bulk("Disable all")}.click()`);
    await until(`${calls("skills.setMatchingEnabled")}.length === 3`);
    assert.deepEqual(await evaluate(`${calls("skills.setMatchingEnabled")}.at(-1)`),
      { expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "tools/skills", enabled: false, spaceId: null, sources: null, state: null });
    await act(filter(""));
    // The list by name, then the most used first, without headings; the choice is kept for the next time.
    const arrangement = "document.querySelector('.skill-arrangement select')";
    const arrangeBy = (value: string) => `(() => { const select = ${arrangement}; select.value = ${JSON.stringify(value)}; select.dispatchEvent(new Event('change', { bubbles: true })); })()`;
    await act(arrangeBy("name"));
    assert.deepEqual(await evaluate(`[${shownNames}, document.querySelectorAll('.skill-settings .settings-editor-rows:not(.skill-settings-mcp) .skill-group-heading').length]`),
      [["artifact-page", "commit", "deploy", "house-style", "jira-triage", "pr-summary", "release-notes", "review", "triage"], 0]);
    // Without headings every row says whose its skill is, and how often it was used.
    assert.deepEqual(await evaluate(`${localRows}.slice(0, 2).map(row => [row.querySelector('.skill-row-cue').textContent, row.querySelector('.skill-row-uses')?.textContent ?? null])`),
      [["Built-in", null], ["Project", "3×"]]);
    await act(`${chip("arrangement", "used")}.click()`);
    assert.deepEqual(await evaluate(`[(${shownNames}).slice(0, 3), ${arrangement}.value, ${chip("arrangement", "used")}.getAttribute('aria-pressed'), localStorage.getItem('codealta.desktop.skills.arrangement.v1')]`),
      [["release-notes", "commit", "artifact-page"], "used", "true", "used"]);
    await act(arrangeBy("grouped"));
    assert.equal(await evaluate(`${headings}.length`), 8);
    // The details of a skill of Claude Code: where it comes from, how it is called, and the fields of its SKILL.md.
    await act(`${localRows}.find(row => row.querySelector('strong').textContent === 'commit').querySelector('strong').click()`);
    await until(`${skillDetail}?.querySelector('.skill-detail-instructions')?.textContent.includes('Instructions for commit')`);
    assert.deepEqual(await evaluate(`[${skillDetail}.querySelector('.skill-detail-logo .brand-icon').dataset.brand, ${skillDetail}.querySelector('.skill-detail-logo').title,
      [...${skillDetail}.querySelectorAll('.skill-detail-badges .bp6-tag')].map(tag => tag.textContent)]`),
      ["claudecode", "Skill of the project, read from .claude/skills", ["Claude Code · Project", "Enabled", "Manual only", "Used 3×"]]);
    assert.deepEqual(await evaluate(`[...${skillDetail}.querySelectorAll('.skill-detail-facts > div[data-skill-fact]')].map(row => [row.querySelector('dt').textContent, [...row.querySelectorAll('dd code')].map(code => code.textContent)])`), [
      ["Argument hint", ["[message]"]], ["When to use", []], ["Applies to", ["src/**/*.ts", "docs/**"]], ["Execution", ["fork", "Explore", "sonnet", "high"]]]);
    assert.equal(await evaluate(`${skillDetail}.querySelectorAll('dl.skill-detail-facts > div > dd > .settings-file-location').length`), 2, "the folder and the file of the skill keep their rows");
    // The folders skills are read from are one folded line, which counts them; unfolded, each has the icon of its tool.
    const folders = "document.querySelector('.skill-folders')";
    assert.deepEqual(await evaluate(`[${folders}.dataset.setting, ${folders}.querySelector('.skill-folders-body'), ${folders}.querySelector('.skill-folders-summary').textContent,
      ${folders}.querySelector('.skill-folders-toggle').getAttribute('aria-expanded')]`), ["skills.folders", null, "Read by CodeAlta: 4No folder added.", "false"]);
    await act(`${folders}.querySelector('.skill-folders-toggle').click()`);
    assert.deepEqual(await evaluate(`[...${folders}.querySelectorAll('.settings-file-locations > .settings-file-location')].map(row => [row.querySelector('.settings-file-label').textContent,
      row.querySelector('.settings-file-label .brand-icon')?.dataset.brand ?? null, row.querySelector('code').textContent])`), [
      ["Global", null, "C:\\Users\\someone\\.alta\\skills"], ["Global", "claudecode", "C:\\Users\\someone\\.claude\\skills"],
      ["Project", null, "D:\\work\\a-project\\.alta\\skills"], ["Project", "githubcopilot", "D:\\work\\a-project\\.github\\skills"]]);
    // A folder added for the project can be relative to it: the popover says so once the project is chosen.
    const addFolder = `${folders}.querySelector('button[aria-label="Add a folder of skills"]')`;
    const hint = "document.querySelector('.skill-folders-popover [data-skill-folder-hint]')";
    await act(`${addFolder}.click()`);
    await until("!!document.querySelector('.skill-folders-popover')", "the popover that adds a folder is shown");
    assert.deepEqual(await evaluate(`[${hint}, document.querySelector('#skill-folder-path').placeholder]`), [null, "Full path of a folder of skills"]);
    await act("[...document.querySelectorAll('.skill-folders-scope button')].find(value => value.textContent === 'Project: a-project').click()");
    assert.deepEqual(await evaluate(`[${hint}.textContent, ${hint}.querySelector('code').textContent, document.querySelector('#skill-folder-path').placeholder]`),
      ["For a project, a path relative to its folder works too, such as tools/skills.", "tools/skills", "Full path, or relative to the project folder"]);
    await act(`${addFolder}.click()`);
    await until("!document.querySelector('.skill-folders-popover')", "the popover closed");
    // In a window of 900×650 the overview and the toolbar wrap: nothing is wider than the page.
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 650, deviceScaleFactor: 1, mobile: false });
    await act(`${fixture}.setHeight(650)`);
    assert.deepEqual(await evaluate(`(() => { const page = document.querySelector('main'), edge = page.getBoundingClientRect().right - parseFloat(getComputedStyle(page).paddingRight);
      return [...page.querySelectorAll('*')].filter(value => value.getBoundingClientRect().right > edge + 1 && value.getBoundingClientRect().width > 0)
        .map(value => value.tagName.toLowerCase() + '.' + value.className).slice(0, 6); })()`), [], "the page does not scroll sideways");
    await act(`${folders}.querySelector('.skill-folders-toggle').click()`);
    assert.equal(await evaluate("localStorage.getItem('codealta.desktop.skills.folders.v1')"), "hidden");
    // In a page narrower still, as in a small Settings window, the details go under the list, which keeps a height of
    // its own, and the page scrolls: neither is squeezed beside the other.
    assert.equal(await evaluate("document.querySelector('.skill-settings-lists').getBoundingClientRect().right <= document.querySelector('.skill-detail').getBoundingClientRect().left"), true, "side by side at 900");
    await act(`${fixture}.setWidth(600)`);
    assert.deepEqual(await evaluate(`(() => { const list = document.querySelector('.skill-settings-lists').getBoundingClientRect(), detail = document.querySelector('.skill-detail').getBoundingClientRect();
      return [list.bottom <= detail.top, Math.round(list.width) === Math.round(detail.width), list.height >= 200, getComputedStyle(document.querySelector('.skill-overview .skill-chips')).display]; })()`),
      [true, true, true, "contents"]);
    assert.equal(await evaluate("[...document.querySelectorAll('.skill-settings, .skill-settings-lists, .skill-detail, .settings-editor-toolbar')].some(value => value.scrollWidth > value.clientWidth + 1)"), false, "nothing overflows sideways");
    await act(`${fixture}.setWidth(900)`);

    // The list of the Agent prompts page, in its column of 300 px: the tags of a row with spaces go under its name, which
    // keeps the width of the row; a row with a single tag keeps it beside its name.
    await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await navigate(pathToFileURL(page).href + "?prompts");
    const promptRows = "[...document.querySelectorAll('.prompt-settings .settings-editor-list > .bp6-card')]";
    await until(`${promptRows}.length === 3 && !!document.querySelector('.prompt-settings .space-scope')`, "the prompts are listed with their spaces");
    assert.deepEqual(await evaluate(`${promptRows}.map(row => { const name = row.querySelector('.settings-editor-name strong'), tags = row.querySelector('.settings-editor-tags');
      return [name.textContent, name.scrollWidth > name.clientWidth, tags.getBoundingClientRect().top >= row.querySelector('.settings-editor-name').getBoundingClientRect().bottom - 1,
        row.scrollWidth > row.clientWidth + 1]; })`),
      [["Implementation", false, true, false], ["Planning", false, true, false], ["default", false, false, false]]);

    await t.test("MCP details explain removal and target the selected definition's file without hiding the form", async () => {
      await navigate(pathToFileURL(page).href + "?mcp");
      const list = "document.querySelectorAll('.mcp-settings .settings-editor-list > .bp6-card')";
      const detail = "document.querySelector('.mcp-settings .settings-split-detail')";
      const note = "document.querySelector('.mcp-settings .settings-editor-note')";
      await until(`${list}.length === 5 && ${rows}.length === 5 && ${detail}?.querySelector('#mcp-key')?.value === 'local'`);
      assert.equal(await evaluate(note + " === null"), true, "the writable definition has no note");
      assert.ok(await evaluate(`${detail}.querySelector('.settings-editor-footer').textContent.includes('Remove')`));

      await act(`${list}[1].click()`);
      assert.equal(await evaluate(`${note}.querySelector('code').title`), "D:\\work\\a-project\\.mcp.json");
      assert.ok(await evaluate(`${note}.textContent.includes('Enabled')`));
      assert.equal(await evaluate(`${detail}.querySelector('.settings-editor-footer').textContent.includes('Remove')`), false);
      await act(`${list}[1].querySelector('input').click()`);
      assert.deepEqual(await evaluate(calls("mcp.setEnabled")),
        [{ expectedEpoch: "epoch", projectId: "p", scope: "Project", key: "docs", origin: "Common", enabled: false }]);

      // A short, side-by-side Settings dialog still lets the input be scrolled into view and clicked.
      await command("Emulation.setDeviceMetricsOverride", { width: 1050, height: 710, deviceScaleFactor: 1, mobile: false });
      await act(`${fixture}.setWidth(625); ${fixture}.setHeight(515)`);
      await act(`${detail}.querySelector('#mcp-key').scrollIntoView({ block: 'center' })`);
      assert.deepEqual(await evaluate(`(() => {
        const pane = ${detail}, input = pane.querySelector('#mcp-key'), box = input.getBoundingClientRect();
        const hit = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
        const bounds = el => ({ y: el.getBoundingClientRect().y, height: el.getBoundingClientRect().height });
        return hit === input ? null : { hit: hit?.className, input: bounds(input), pane: bounds(pane), header: bounds(pane.firstElementChild),
          footer: bounds(pane.lastElementChild), note: bounds(${note}), scrollTop: pane.scrollTop };
      })()`), null, "the note does not cover the form");

      // The overridden definition shares its scope with the one in use: its switch would turn that one off.
      assert.deepEqual(await evaluate(`[1, 2, 3].map(at => ${list}[at].querySelector('input').disabled)`), [false, true, false]);
      await act(`${list}[2].click()`);
      assert.equal(await evaluate(`${note}.querySelector('code').title`), "D:\\work\\a-project\\.github\\mcp.json");
      assert.ok(await evaluate(`${note}.textContent.includes('no effect') && !${note}.textContent.includes('Enabled')`));
      await act(`${button(note, "Edit in the code editor")}.click()`);
      await act(`${list}[3].click()`);
      assert.equal(await evaluate(`${note}.querySelector('code').title`), "C:\\Users\\someone\\.copilot\\mcp-config.json");
      await act(`${button(note, "Edit in the code editor")}.click()`);
      assert.deepEqual(await evaluate(calls("files.open")), ["Project", "Global"].map(scope =>
        ({ expectedEpoch: "epoch", projectId: "p", kind: "mcp", scope, id: "Copilot", part: null })));
      assert.equal(await evaluate(`${fixture}.state.opened`), 2);
      await act(`${list}[4].click()`);
      assert.ok(await evaluate(`${list}[4].textContent.includes('Built-in')`));
      assert.ok(await evaluate(`${note}.textContent.includes('cannot be removed') && !${note}.querySelector('code, button')`));
    });

    await t.test("a repository definition is inline, read-only, and explains each locked switch", async () => {
      await navigate(pathToFileURL(page).href + "?mcp&repository");
      const row = "[...document.querySelectorAll('.mcp-settings .settings-editor-list > .bp6-card')].find(card => card.querySelector('strong')?.textContent === 'shared')";
      await until(`${row}?.textContent.includes('Inherited from shop')`);
      assert.ok(await evaluate(`${row}.querySelector('input').disabled && ${row}.textContent.includes('Disabled by shop')`));
      await act(`${row}.click()`);
      await until("document.querySelector('#mcp-command')?.value === 'shared'");
      assert.ok(await evaluate("document.querySelector('#mcp-command').disabled && !document.querySelector('.mcp-settings .settings-editor-footer')"));
      assert.ok(await evaluate("document.querySelector('.mcp-tools-list li').textContent.includes('Disabled by shop') && document.querySelector('.mcp-tools-list input').disabled"));
    });

    await t.test("the tools of an MCP server are listed with a switch each, and its test lists them", async () => {
      await command("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
      await navigate(pathToFileURL(page).href + "?mcp");
      const list = "document.querySelectorAll('.mcp-settings .settings-editor-list > .bp6-card')";
      const detail = "document.querySelector('.mcp-settings .settings-split-detail')";
      const tools = `[...(${detail}?.querySelectorAll('.mcp-tools-list > li') ?? [])]`;
      const tool = (name: string) => `${tools}.find(row => row.querySelector('.mcp-tool-name code').textContent === ${JSON.stringify(name)})`;
      const testButton = `[...${detail}.querySelectorAll('.mcp-tools-bar button')].find(value => value.textContent === 'Test')`;
      const type = (selector: string, text: string) => `(() => { const input = ${detail}.querySelector(${JSON.stringify(selector)});
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, ${JSON.stringify(text)}); input.dispatchEvent(new Event('input', { bubbles: true })); })()`;
      await until(`${list}.length === 5 && ${tools}.length === 4`, "the tools CodeAlta last listed for the selected server are shown");
      // Each tool by its name, with its title, the name agents call it by, what is said of it, and its switch: on, and usable.
      assert.deepEqual(await evaluate(`${tools}.map(row => [row.querySelector('.mcp-tool-name').textContent, row.querySelector('.mcp-tool-alias')?.textContent ?? null,
        [...row.querySelectorAll('.bp6-tag')].map(tag => tag.textContent), row.querySelector('input').checked, row.querySelector('input').disabled])`), [
        ["lookupThe lookup tool", "mcp__local__lookup", [], true, false],
        ["searchThe search tool", "mcp__local__search", ["Turned off"], false, false],
        // What allowed_tools leaves out is off, and its switch does not change that.
        ["writeThe write tool", "mcp__local__write", ["Turned off"], false, true],
        // A name of the policy that the server does not list: shown, off, so that it can be turned back on.
        ["gone", null, ["Not listed", "Turned off"], false, false]]);
      assert.equal(await evaluate(`${detail}.querySelector('.mcp-tools-bar [role=status]').textContent.startsWith('Tools listed ')`), true);
      assert.ok(await evaluate(`${detail}.querySelector('.mcp-tools').textContent.includes('2 more tools are not shown.')`));
      assert.equal(await evaluate(`${tool("lookup")}.querySelector('input').getAttribute('aria-label')`), "lookup", "a switch is named by its tool");

      // A switch writes at once, in the scope of the server, and the tool stays in the list, turned off. What is typed in the form stays.
      await act(type("#mcp-command", "edited-command"));
      assert.equal(await evaluate(`${testButton}.disabled && ${testButton}.title`), "Save before testing.", "the test is the one of the saved server");
      await act(`${tool("lookup")}.querySelector('input').click()`);
      await until(`${tool("lookup")}?.dataset.state === 'disabled' && !${tool("lookup")}.querySelector('input').checked`, "the tool is turned off and stays visible");
      assert.deepEqual(await evaluate(calls("mcp.setToolEnabled")),
        [{ expectedEpoch: "epoch", projectId: "p", scope: "Project", key: "local", origin: "CodeAlta", tool: "lookup", enabled: false }]);
      assert.deepEqual(await evaluate(`[[...${tool("lookup")}.querySelectorAll('.bp6-tag')].map(tag => tag.textContent), ${detail}.querySelector('#mcp-command').value]`),
        [["Turned off"], "edited-command"]);
      await act(`${tool("search")}.querySelector('input').click()`);
      await until(`${tool("search")}?.dataset.state === 'enabled' && ${tool("search")}.querySelector('.bp6-tag') === null`, "a tool is turned on again");
      // The name the server does not list goes once it is turned back on: nothing names it any more.
      await act(`${tool("gone")}.querySelector('input').click()`);
      await until(`${tools}.length === 3 && !${tool("gone")}`, "the name only the policy held is gone");
      assert.deepEqual(await evaluate(`${calls("mcp.setToolEnabled")}.slice(1).map(request => [request.tool, request.enabled])`), [["search", true], ["gone", true]]);
      // The project sets the tools of the server: the switch says that it changed nothing.
      await act(`${fixture}.mcp.toolStatus = "overridden"; ${tool("search")}.querySelector('input').click()`);
      await until(`document.querySelector('.mcp-settings > [role=alert]')?.textContent === "The project's config.toml sets the tools of this server."`);
      assert.equal(await evaluate(`${tool("search")}.querySelector('input').checked`), true);

      // So does the switch of a server when the project decides whether it is enabled: it stays as the policy has it.
      await act(`${fixture}.mcp.toolStatus = "ok"; ${fixture}.mcp.enabledStatus = "overridden"; ${list}[3].querySelector('input').click()`);
      await until(`document.querySelector('.mcp-settings > [role=alert]')?.textContent === "The project's config.toml sets whether this server is enabled."`);
      assert.deepEqual(await evaluate(`[${list}[3].querySelector('input').checked, ${calls("mcp.setEnabled")}.at(-1)]`),
        [true, { expectedEpoch: "epoch", projectId: "p", scope: "Global", key: "copilot", origin: "Copilot", enabled: false }]);
      await act(`${fixture}.mcp.enabledStatus = "ok"`);

      // A server whose tools were never listed says so, and its test lists them.
      await act(`${fixture}.mcp.toolStatus = "ok"; ${list}[1].click()`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'docs' && ${detail}.querySelector('.mcp-tools-bar [role=status]')?.textContent === 'Its tools have not been listed yet.'`);
      assert.equal(await evaluate(`${detail}.querySelector('.mcp-tools-list')`), null);
      // A test that fails says why, with what the host explains.
      await act(`${fixture}.mcp.testStatus = "test_failed"; ${fixture}.mcp.testDetail = "MCP server 'docs' did not start."; ${testButton}.click()`);
      await until(`${detail}.querySelector('.mcp-tools [role=alert]')?.textContent === "The server could not be tested.MCP server 'docs' did not start."`, "the failure is said in place");
      assert.equal(await evaluate(`${detail}.querySelector('.mcp-tools-list')`), null);
      // While a test runs its button waits. Leaving the server ends the test: the host is told, and nothing is listed.
      await act(`${fixture}.mcp.testStatus = "ok"; ${fixture}.mcp.holdTest = true; ${testButton}.click()`);
      await until(`${testButton}.classList.contains('bp6-loading') && ${detail}.querySelector('.mcp-tools [role=alert]') === null`, "the test runs");
      await act(`${list}[0].click()`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'local' && ${fixture}.mcp.testSignals.at(-1).aborted`, "the test of the server that was left is ended");
      await act(`${fixture}.mcp.pendingTests.splice(0).forEach(resolve => resolve()); ${list}[1].click()`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'docs' && ${detail}.querySelector('.mcp-tools-bar [role=status]')?.textContent === 'Its tools have not been listed yet.'`);
      assert.equal(await evaluate(`${testButton}.classList.contains('bp6-loading')`), false);
      // Once a test answers, the tools are listed, each with its switch, and the page says what the server answered.
      await act(`${testButton}.click()`);
      await until(`${testButton}.classList.contains('bp6-loading')`, "the test runs");
      await act(`${fixture}.mcp.holdTest = false; ${fixture}.mcp.pendingTests.splice(0).forEach(resolve => resolve())`);
      await until(`${tools}.length === 2 && ${detail}?.querySelector('.mcp-tools-bar [role=status]')?.textContent?.startsWith('Tools listed ')`, "the tools the test listed are shown");
      assert.equal(await evaluate(`${detail}.querySelector('.mcp-tools > .bp6-callout[role=status]')?.textContent`), "The server lists 2 tools.");
      assert.deepEqual(await evaluate(`${tools}.map(row => [row.querySelector('.mcp-tool-name code').textContent, row.querySelector('.mcp-tool-alias').textContent, row.querySelector('input').checked])`),
        [["fetch", "mcp__docs__fetch", true], ["index", "mcp__docs__index", true]]);
      assert.deepEqual(await evaluate(calls("mcp.test")), [1, 2, 3].map(() => ({ expectedEpoch: "epoch", projectId: "p", scope: "Project", key: "docs", origin: "Common" })));
      // The same server of another project is another one: its tools and its test are its own.
      await act(`${fixture}.mcp.holdTest = true; ${testButton}.click()`);
      await until(`${testButton}.classList.contains('bp6-loading')`);
      await act(`${fixture}.setProjectId("q")`);
      await until(`${fixture}.mcp.testSignals.at(-1).aborted && !${testButton}.classList.contains('bp6-loading')`, "a test does not go on in the page of another project");
      await act(`${fixture}.mcp.holdTest = false; ${fixture}.mcp.pendingTests.splice(0).forEach(resolve => resolve()); ${fixture}.setProjectId("p")`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'docs' && ${tools}.length === 2`);

      // The authorization of an HTTP server waits for the browser. The same server of another project is another one: the
      // authorization is ended with the page of its project, and does not go on in the page of the other.
      const running = `${detail}.querySelector('.provider-account-running')`;
      await act(`${list}[3].click()`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'copilot' && !!${detail}.querySelector('.mcp-authorization-group')`);
      await act(`[...${detail}.querySelectorAll('.mcp-authorization-group button')].find(value => value.textContent === 'Authorize').click()`);
      await until(`${running}?.textContent.includes('https://auth.example.test/authorize?state=1')`, "the authorization shows the address to open");
      assert.deepEqual(await evaluate(calls("mcp.login")), [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", key: "copilot", origin: "Copilot" }]);
      await act(`${fixture}.setProjectId("q")`);
      await until(`${fixture}.mcp.loginSignals.at(-1).aborted && ${running} === null`, "an authorization does not go on in the page of another project");
      await act(`${fixture}.setProjectId("p")`);
      await until(`${detail}.querySelector('#mcp-key')?.value === 'copilot' && ${running} === null`);

      // An overridden definition has no tools of its own: they are those of the definition in use.
      await act(`${list}[2].click()`);
      await until(`${detail}.querySelector('.settings-editor-note') !== null`);
      assert.equal(await evaluate(`${detail}.querySelector('.mcp-tools')`), null);

      // In a narrow Settings dialog the rows of the tools stay within the form.
      await act(`${fixture}.setWidth(625); ${list}[0].click()`);
      await until(`${tools}.length === 3`);
      assert.deepEqual(await evaluate(`(() => { const pane = ${detail}, edge = pane.getBoundingClientRect().right;
        return [...pane.querySelectorAll('.mcp-tools *')].filter(value => value.getBoundingClientRect().right > edge + 1 && value.getBoundingClientRect().width > 0)
          .map(value => value.tagName.toLowerCase() + '.' + value.className).slice(0, 6); })()`), [], "the tools do not make the form scroll sideways");
    });

    await t.test("a repository-disabled user skill is eligible only for Global bulk changes", async () => {
      await navigate(pathToFileURL(page).href + "?skills=inherited");
      await until(`${skillRows}.length === 1`);
      assert.equal(await evaluate(`${skillRows}[0].querySelector('input').disabled`), true, "The individual switch shows the effective state.");
      assert.deepEqual(await evaluate(`[${bulk("Enable all")}.disabled, ${bulk("Disable all")}.disabled]`), [false, false], "The global setting is independent.");
      await act(`${bulk("Disable all")}.click()`);
      await until(`${calls("skills.setMatchingEnabled")}.length === 1`);
      assert.deepEqual(await evaluate(calls("skills.setMatchingEnabled")), [{ expectedEpoch: "epoch", projectId: "p", scope: "Global", query: "", enabled: false, spaceId: null, sources: null, state: null }]);
      await act("[...document.querySelectorAll('.settings-scope button')].find(value => value.textContent === 'Project: a-project').click()");
      assert.deepEqual(await evaluate(`[${bulk("Enable all")}.disabled, ${bulk("Disable all")}.disabled]`), [true, true]);
    });
  } finally {
    // Edge's launcher can exit while the browser it started goes on: the browser itself is asked to close.
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
});
