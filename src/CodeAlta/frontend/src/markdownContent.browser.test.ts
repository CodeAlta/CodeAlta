import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "./browserTarget";
import { isSanitizerParseReport } from "./sanitizerParseReport";
import { devToolsAnswerLimit, testLimit, testLimitRanOut } from "./testTime";

const edge = browserExecutable;

test("production MarkdownContent retains useful HTML without resource or app authority under production CSP", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  const directory = await mkdtemp(join(tmpdir(), "codealta-markdown-boundary-"));
  let browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined;
  try {
    const config = JSON.parse(await readFile(new URL("../../neoastra.json", import.meta.url), "utf8")) as { assets: { csp: string } };
    const bundle = await build({ entryPoints: [fileURLToPath(new URL("./markdownContent.mount.tsx", import.meta.url))],
      bundle: true, platform: "browser", format: "iife", write: false });
    const origin = "https://markdown-production.invalid", page = origin + "/index.html", script = origin + "/fixture.js";
    // The page is in UTF-8, as the window's own: the bundle is a classic script, which is read in the encoding of the page.
    const assets = new Map([[page, '<!doctype html><html><head><meta charset="utf-8"><link rel="icon" href="data:,"></head><body><div id="app"></div><script src="/fixture.js"></script></body></html>'], [script, bundle.outputFiles[0].text]]);
    browser = spawn(edge!, [...browserBaseArgs,
      "--host-resolver-rules=MAP * ~NOTFOUND", `--user-data-dir=${join(directory, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(directory, "profile"), browser);
    // Loopback is solely the Node-to-CDP control channel, never a page asset or application bridge.
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(5000)) })).json() as { type: string; url: string; webSocketDebuggerUrl: string }[];
    socket = new WebSocket(pages.find(p => p.type === "page" && p.url === "about:blank")!.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", reject, { once: true }); });
    let sequence = 0;
    type Reply = { result?: { value?: unknown }; exceptionDetails?: unknown };
    const pending = new Map<number, (reply: { result?: Reply; error?: unknown }) => void>();
    const command = (method: string, params: object = {}) => new Promise<Reply>((resolve, reject) => {
      const id = ++sequence;
      const timer = setTimeout(() => { pending.delete(id); reject(new Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))); }, devToolsAnswerLimit);
      pending.set(id, reply => { clearTimeout(timer); reply.error ? reject(new Error(JSON.stringify(reply.error))) : resolve(reply.result ?? {}); });
      socket!.send(JSON.stringify({ id, method, params }));
    });
    const attempts: string[] = [], blocked: string[] = [], failures: string[] = [], baseDiagnostics: string[] = [], inertParseDiagnostics: string[] = [];
    let picturesRead = false;
    socket.addEventListener("message", event => {
      const m = JSON.parse(String(event.data));
      if (pending.has(m.id)) { pending.get(m.id)!(m); pending.delete(m.id); }
      if (m.method === "Fetch.requestPaused") {
        const { requestId, request } = m.params; attempts.push(request.url);
        const body = assets.get(request.url);
        const action = body === undefined
          ? (blocked.push(request.url), command("Fetch.failRequest", { requestId, errorReason: "BlockedByClient" }))
          : command("Fetch.fulfillRequest", { requestId, responseCode: 200, responseHeaders: [
            { name: "Content-Type", value: request.url === page ? "text/html" : "text/javascript" },
            { name: "Content-Security-Policy", value: config.assets.csp }], body: Buffer.from(body).toString("base64") });
        void action.catch(error => failures.push(String(error)));
      }
      // A picture of the disk that the window read is drawn from its `data:` URL, which the policy of the page allows.
      if (m.method === "Network.requestWillBeSent" && !assets.has(m.params.request.url)
        && !(picturesRead && m.params.request.url.startsWith("data:image/png;base64,"))) failures.push(`request attempt: ${m.params.request.url}`);
      if (["Page.windowOpen", "Page.frameAttached", "Page.frameRequestedNavigation", "Runtime.exceptionThrown"].includes(m.method)) failures.push(JSON.stringify(m));
      if (m.method === "Page.frameNavigated" && m.params.frame.url !== page) failures.push(JSON.stringify(m));
      if (m.method === "Log.entryAdded" && m.params.entry.source === "security") {
        const text = String(m.params.entry.text);
        // The report of the inert parse of the sanitizer: nothing runs there (`executed` stays 0, no `on*` reaches the page).
        const inertParse = isSanitizerParseReport(text, m.params.entry.stackTrace?.callFrames);
        if (text.includes("base-uri 'none'") && (text.includes("https://remote.invalid/base/") || text.includes("base URI to ''"))) baseDiagnostics.push(text);
        else if (inertParse) inertParseDiagnostics.push(text);
        else failures.push(text);
      }
    });
    await command("Page.enable"); await command("Runtime.enable"); await command("Network.enable"); await command("Log.enable");
    await command("Fetch.enable", { patterns: [{ urlPattern: "*", requestStage: "Request" }] });
    await command("Page.navigate", { url: page });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const reply = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(reply.exceptionDetails, undefined, JSON.stringify(reply.exceptionDetails)); return reply.result?.value as T;
    };
    let ready = false;
    for (let i = 0; i < 100 && !ready; i++) { ready = await evaluate<boolean>("!!window.markdownFixture"); if (!ready) await new Promise(resolve => setTimeout(resolve, 40)); }
    assert.ok(ready);
    const cases = await evaluate<{ id: string; source: string }[]>("markdownFixture.cases");
    const check = async () => {
      // Render is synchronous; this observes bounded deferred parse/sanitize/insertion effects together.
      await new Promise(resolve => setTimeout(resolve, 600));
      const s = await evaluate<{ location: string; base: string; parsedBases: string[]; frames: number; executed: number; opens: string[]; prohibited: string[]; attributes: string[]; policies: { directive: string; uri: string }[] }>("markdownFixture.snapshot()");
      assert.deepEqual(blocked, [], "intercepted attempts are failures, not safe loads"); assert.deepEqual(failures, []);
      assert.equal(s.location, page); assert.equal(s.base, page); assert.equal(s.frames, 0); assert.equal(s.executed, 0); assert.deepEqual(s.opens, []);
      assert.ok(s.parsedBases.every(base => base === page));
      assert.deepEqual(s.prohibited, []); assert.deepEqual(s.attributes, []);
      // Each violation is also a log entry: an inline handler is allowed only as the report of an inert parse (above).
      const inline = s.policies.filter(p => p.directive === "script-src-attr" && p.uri === "inline");
      assert.ok(inline.length <= inertParseDiagnostics.length, "an inline handler reported outside the inert parse of the sanitizer");
      assert.ok(s.policies.every(p => p.directive === "base-uri" && (p.uri === "https://remote.invalid/base/" || p.uri === "") || inline.includes(p)));
    };
    for (let i = 0; i < cases.length; i++) {
      assert.equal(await evaluate(`markdownFixture.run(${i})`), true, `useful HTML control: ${cases[i].id}`);
      await check();
      if (cases[i].id === "code") {
        assert.deepEqual(await evaluate("markdownFixture.codeCheck()"), ["<a>&\n", "indented\n", "raw <b>"]);
        assert.deepEqual(await evaluate("markdownFixture.state.copies"), [cases[i].source], "Copy retains CRLF and original markup");
        // A block has a button of its own, which copies the block as it is written; an authored button is not one.
        assert.deepEqual(await evaluate("markdownFixture.copyCheck()"), { blocks: 3, buttons: 3, languages: ["unknown-tool", null, "ts"], copied: ["<a>&"], marked: [true, false, false] });
        await check();
      }
      if (cases[i].id === "front-matter") {
        // The entries are a table of names and values, built from the text: nothing of it is Markdown or HTML.
        assert.deepEqual(await evaluate("markdownFixture.texts('table.markdown-front-matter th')"), ["name", "description", "tags", "metadata"]);
        assert.deepEqual(await evaluate("markdownFixture.texts('table.markdown-front-matter td').slice(0, 2)"), ["release-notes", "Writes: <b>notes</b>"]);
        assert.deepEqual(await evaluate("markdownFixture.texts('table.markdown-front-matter td li')"), ["docs", "release"]);
        assert.deepEqual(await evaluate("markdownFixture.texts('table.markdown-front-matter td pre code')"), ["owner: me\n"]);
        // The text below is the document, without a rule or a heading made of the delimiters.
        assert.deepEqual(await evaluate("[markdownFixture.texts('h1'), document.querySelectorAll('.markdown-content hr, .markdown-content h2, .markdown-content table b').length]"), [["Title"], 0]);
      }
      if (cases[i].id === "tasks") {
        assert.deepEqual(await evaluate("Array.from(document.querySelectorAll('.markdown-content .markdown-task')).map(e => e.getAttribute('aria-checked'))"), ["false", "true", "true", "false", "true"]);
        assert.deepEqual(await evaluate("markdownFixture.texts('li')"), ["open", "done now", "plain", "numbered", "first", "second"].map((text, index) => index < 4 ? text : `\n${text}\n`));
        assert.equal(await evaluate("document.querySelectorAll('.markdown-content li:not(.markdown-task-item)').length"), 1, "An item without a mark is an item of the list.");
        assert.equal(await evaluate("document.querySelector('.markdown-content li strong')?.textContent"), "now");
      }
      if (cases[i].id === "alerts") {
        assert.deepEqual(await evaluate("markdownFixture.texts('.markdown-alert-title')"), ["Note", "Warning"]);
        assert.deepEqual(await evaluate("markdownFixture.texts('blockquote.markdown-alert > p:not(.markdown-alert-title)')"), ["Useful to know.", "Careful."]);
        assert.equal(await evaluate("document.querySelector('.markdown-content blockquote:not(.markdown-alert)')?.textContent.trim()"), "[!UNKNOWN]\na plain quote");
      }
      if (cases[i].id === "spoof") {
        // What the renderer gives its own elements cannot be authored: the classes, the role and the kind are removed.
        assert.equal(await evaluate("document.querySelectorAll('.markdown-content [class], .markdown-content [role], .markdown-content [data-alert]').length"), 0);
      }
      if (cases[i].id === "file-images") {
        // A picture of the disk is a link to its file with the image of the renderer in it, not drawn where nothing reads it.
        // An authored <img>, and a link written in HTML that says it is a picture, are none.
        assert.deepEqual(await evaluate("Array.from(document.querySelectorAll('.markdown-content a[href]'), a => [a.getAttribute('href'), a.textContent, a.querySelectorAll('img').length])"),
          [["out/chart.png", "chart <b>", 1], ["C:/pics/my%20plot.png", "my plot.png", 1]]);
        assert.equal(await evaluate("document.querySelectorAll('.markdown-content img').length"), 2);
        assert.equal(await evaluate("document.querySelectorAll('.markdown-content img[src], .markdown-content [data-file-image], .markdown-content [data-file-link]').length"), 0);
      }
      if (cases[i].id === "links") {
        // A page of the web, and a file where the Markdown wrote the link: an `<a>` written in HTML only opens a page.
        assert.deepEqual(await evaluate("Array.from(document.querySelectorAll('.markdown-content a[href]'), a => a.getAttribute('href'))"),
          ["https://remote.invalid/safe", "/path", "src/Program.cs#L3", "https://remote.invalid/authored"]);
        const rect = await evaluate<{ x: number; y: number; width: number; height: number }>("markdownFixture.linkRect()");
        for (const button of ["left", "middle"]) for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, button, x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, clickCount: 1 });
        await evaluate("markdownFixture.linkRect()");
        await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
        await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 }); await check();
      }
    }
    assert.deepEqual(await evaluate("markdownFixture.memoCheck()"), { identity: true, focused: true, selection: "line", scroll: 30, reparsed: false });
    // A message with an explicit grant opens only from trusted activation; rendering and scripted clicks are inert.
    await evaluate("markdownFixture.renderGranted(); document.querySelector('.markdown-content a').click()");
    assert.deepEqual(await evaluate("markdownFixture.state.external"), []);
    const activate = async (button = "left", modifiers = 0) => {
      const rect = await evaluate<{ x: number; y: number; width: number; height: number }>("markdownFixture.linkRect()");
      for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, button, modifiers,
        x: rect.x + rect.width / 2, y: rect.y + rect.height / 2, clickCount: 1 });
    };
    await activate(); await activate("left", 4); await activate("left", 2); await activate("left", 8); await activate("middle");
    await evaluate("markdownFixture.linkRect()");
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    // On macOS a Ctrl+click is the gesture of the context menu: the page gets no click, and nothing is opened.
    const gestures = process.platform === "darwin" ? 5 : 6;
    assert.deepEqual(await evaluate("markdownFixture.state.external"), Array(gestures).fill("https://remote.invalid/safe"), "One host action per normal, Cmd, Ctrl, Shift, middle and Enter gesture");
    await evaluate("document.querySelector('.markdown-content a').addEventListener('click', event => event.preventDefault(), { once: true })");
    await activate();
    await evaluate("markdownFixture.renderGranted('assistant', false)"); await activate();
    await evaluate("markdownFixture.renderGranted('tool')");
    // The inline preview of a compact row is not where a link is followed.
    assert.equal(await evaluate("!!document.querySelector('.markdown-content a')"), true); await activate();
    assert.equal(await evaluate("markdownFixture.state.external.length"), gestures);
    // The message of the user has links too: the files it names, and the pages.
    await evaluate("markdownFixture.renderGranted('user', true, '[Program.cs](src/Program.cs#L3) <a href=\"src/authored.cs\">authored</a>')"); await activate();
    assert.deepEqual(await evaluate(`markdownFixture.state.external.splice(${gestures})`), ["src/Program.cs#L3"], "A link of the Markdown to a file is followed as it is written");
    assert.equal(await evaluate("document.querySelectorAll('.markdown-content a[href]').length"), 1, "An <a> written in HTML names no file");
    await evaluate(`markdownFixture.renderGranted('assistant', true, '<details><summary><a href="https://remote.invalid/safe">Documentation</a></summary><p>Details</p></details>')`);
    await activate();
    assert.equal(await evaluate("markdownFixture.state.external.length"), gestures + 1, "Granted summary anchor opens without also toggling the disclosure");
    assert.equal(await evaluate("document.querySelector('.markdown-content details').open"), false);
    // In a block of HTML the anchor keeps its code block; in a paragraph the parser moves the anchor inside the `pre`, which then has no Copy.
    await evaluate(`markdownFixture.renderGranted('assistant', true, '<div><a href="https://remote.invalid/safe"><pre><code>linked code</code></pre></a></div>')`);
    const copiesBefore = await evaluate<number>("markdownFixture.state.copies.length");
    const copyRect = await evaluate<{ x: number; y: number; width: number; height: number }>("document.querySelector('.markdown-copy').getBoundingClientRect().toJSON()");
    for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, button: "left",
      x: copyRect.x + copyRect.width / 2, y: copyRect.y + copyRect.height / 2, clickCount: 1 });
    await evaluate("document.querySelector('.markdown-copy').focus()");
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    assert.deepEqual(await evaluate(`markdownFixture.state.copies.slice(${copiesBefore})`), ["linked code", "linked code"], "Mouse and keyboard Copy retain their action once each inside an anchor");
    assert.equal(await evaluate("markdownFixture.state.external.length"), gestures + 1, "Code-copy must not also open its enclosing link");
    await check();
    // A link just over the limit stays a link: it opens nothing, says why, and offers the address it may be the only place of.
    const tooLong = `https://remote.invalid/${"x".repeat(2048 - "https://remote.invalid/".length + 1)}`;
    assert.equal(tooLong.length, 2049);
    await evaluate(`markdownFixture.renderGranted('assistant', true, '[pull request](${tooLong})')`);
    assert.equal(await evaluate("document.querySelector('.markdown-content a[href]')?.getAttribute('href')"), tooLong);
    await activate();
    assert.match(await evaluate<string>(`new Promise(resolve => { const look = () => { const toast = document.querySelector('.bp6-toast'); toast ? resolve(toast.textContent) : setTimeout(look, 20); }; look(); })`),
      /too long to open: it has 2049 characters, and the limit is 2048\./);
    assert.equal(await evaluate("markdownFixture.state.external.length"), gestures + 1, "A link too long to open is not given to the opener");
    await evaluate("document.querySelector('.bp6-toast .bp6-button').click()");
    assert.equal(await evaluate("markdownFixture.state.copies.at(-1)"), tooLong);
    await evaluate(`new Promise(resolve => { const look = () => document.querySelector('.bp6-toast') ? setTimeout(look, 20) : resolve(true); look(); })`);
    // What is refused for another reason keeps no address, and where nothing opens links nothing is said.
    await evaluate(`markdownFixture.renderGranted('assistant', true, '<a href="javascript:${"x".repeat(2048)}">script</a>')`);
    assert.equal(await evaluate("document.querySelectorAll('.markdown-content a[href]').length"), 0);
    await evaluate(`markdownFixture.render('[pull request](${tooLong})', true)`);
    await activate();
    assert.equal(await evaluate(`new Promise(resolve => setTimeout(() => resolve(document.querySelectorAll('.bp6-toast').length), 100))`), 0);
    await check();
    // A window that reads the pictures of the disk draws one in its link, from where the session works; one it cannot read stays a link.
    picturesRead = true;
    await evaluate(`markdownFixture.renderPictures(${JSON.stringify("![chart](out/chart.png) ![gone](out/gone.png)")})`);
    let picture: { x: number; y: number; width: number; height: number } | null = null;
    for (let i = 0; i < 50 && !picture; i++) {
      picture = await evaluate("markdownFixture.pictureRect()");
      if (!picture) await new Promise(resolve => setTimeout(resolve, 20));
    }
    assert.ok(picture, "The picture is drawn");
    assert.deepEqual(await evaluate("markdownFixture.state.pictures"), ["out/chart.png@s1", "out/gone.png@s1"]);
    assert.deepEqual(await evaluate("Array.from(document.querySelectorAll('.markdown-content a[href]'), a => !!a.querySelector('img[src]'))"), [true, false]);
    await check();
    // A click opens its window, with the path of its file and the buttons that copy it and show it in the file manager; no link is followed.
    const clickPicture = async (modifiers = 0) => { for (const type of ["mousePressed", "mouseReleased"]) await command("Input.dispatchMouseEvent", { type, button: "left", modifiers,
      x: picture!.x + picture!.width / 2, y: picture!.y + picture!.height / 2, clickCount: 1 }); };
    await clickPicture();
    assert.deepEqual(await evaluate("markdownFixture.viewer()"), { open: true, title: "chart", path: "C:\\out\\chart.png", image: true, buttons: ["Copy path", "Reveal in File Explorer"] });
    assert.equal(await evaluate("markdownFixture.state.external.length"), gestures + 1);
    await evaluate("markdownFixture.revealPicture()");
    assert.deepEqual(await evaluate("markdownFixture.state.reveals"), ["out/chart.png@s1"], "The file is shown as the link names it");
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await evaluate("markdownFixture.viewer()"), null);
    // With a modifier, the link opens the file, as any link to a file does.
    await clickPicture(8);
    assert.equal(await evaluate("markdownFixture.viewer()"), null);
    assert.deepEqual(await evaluate(`markdownFixture.state.external.slice(${gestures + 1})`), ["out/chart.png"]);
    await check();
    // A block of a shell, in a session whose window opens terminals, pastes its commands there: those of a transcript without its
    // prompts and what they printed. A block of another language has no such button, nor a text of no session and no project.
    await evaluate(`markdownFixture.renderTerminal(${JSON.stringify("```console\n$ npm install\nadded 3 packages\n$ npm test\n```\n\n```json\n{}\n```")})`);
    assert.deepEqual(await evaluate("Array.from(document.querySelectorAll('.markdown-content pre'), pre => !!pre.querySelector(':scope > button.markdown-terminal'))"), [true, false]);
    assert.equal(await evaluate("document.querySelector('button.markdown-terminal').getAttribute('aria-label')"), "Paste in terminal");
    await evaluate("document.querySelector('button.markdown-terminal').click()");
    assert.deepEqual(await evaluate("markdownFixture.state.pastes"), ["npm install\nnpm test@s1"]);
    assert.equal(await evaluate("document.querySelector('button.markdown-terminal').getAttribute('data-pasted')"), "true", "it says it pasted");
    await check();
    await evaluate(`markdownFixture.renderTerminal(${JSON.stringify("```bash\nls\n```")}, null)`);
    assert.equal(await evaluate("document.querySelectorAll('button.markdown-terminal').length"), 0, "a text of no session and no project pastes nowhere");
    // The menu of a link: a page opens and copies its address; a file also copies its full path, as the host finds it, and goes outside CodeAlta.
    await evaluate(`markdownFixture.renderLinkMenu(${JSON.stringify("[page](https://remote.invalid/a) [file](src/Program.cs#L3) [gone](src/gone.cs) [mail](mailto:x@y.invalid)")})`);
    assert.deepEqual(await evaluate("markdownFixture.linkMenu('a[href^=https]')"), { prevented: true, items: ["Open", "Copy link"] });
    const copied = await evaluate<number>("markdownFixture.state.copies.length");
    assert.equal(await evaluate("markdownFixture.chooseLinkMenu('Copy link')"), 0, "The menu closes");
    assert.deepEqual(await evaluate(`markdownFixture.state.copies.slice(${copied})`), ["https://remote.invalid/a"]);
    assert.deepEqual(await evaluate("markdownFixture.linkMenu('a[href^=\"src/Program\"]')"), { prevented: true, items: ["Open", "Copy path", "Reveal in File Explorer", "Open in Visual Studio Code"] });
    await evaluate("markdownFixture.chooseLinkMenu('Copy path')");
    assert.deepEqual(await evaluate(`markdownFixture.state.copies.slice(${copied})`), ["https://remote.invalid/a", "C:\\work\\src\\Program.cs"]);
    await evaluate("markdownFixture.linkMenu('a[href^=\"src/Program\"]')");
    await evaluate("markdownFixture.chooseLinkMenu('Reveal in File Explorer')");
    await evaluate("markdownFixture.linkMenu('a[href^=\"src/Program\"]')");
    await evaluate("markdownFixture.chooseLinkMenu('Open in Visual Studio Code')");
    assert.deepEqual(await evaluate("markdownFixture.state.linkFiles"), ["path src/Program.cs#L3@s1", "path src/Program.cs#L3@s1", "reveal src/Program.cs#L3@s1", "path src/Program.cs#L3@s1", "editor src/Program.cs#L3@s1"],
      "The path is asked when a menu opens, and every action names the link, not a path");
    // A link the host cannot read is copied as it is written; Open follows the link as a click does.
    await evaluate("markdownFixture.linkMenu('a[href=\"src/gone.cs\"]')");
    await evaluate("markdownFixture.chooseLinkMenu('Copy path')");
    assert.deepEqual(await evaluate(`markdownFixture.state.copies.slice(${copied + 2})`), ["src/gone.cs"]);
    const opened = await evaluate<number>("markdownFixture.state.external.length");
    await evaluate("markdownFixture.linkMenu('a[href=\"src/gone.cs\"]')");
    await evaluate("markdownFixture.chooseLinkMenu('Open')");
    assert.deepEqual(await evaluate(`markdownFixture.state.external.slice(${opened})`), ["src/gone.cs"]);
    // A selected link, and a text that is no link, keep the menu of the system.
    await evaluate("markdownFixture.selectLink('a[href^=https]')");
    assert.deepEqual(await evaluate("markdownFixture.linkMenu('a[href^=https]')"), { prevented: false, items: [] });
    await evaluate("markdownFixture.clearSelection()");
    assert.deepEqual(await evaluate("markdownFixture.linkMenu('p')"), { prevented: false, items: [] });
    await check();
    // A document is wrapped in its source: its lines follow each other, where a message breaks them.
    await evaluate("markdownFixture.render('one\\ntwo', false)");
    assert.equal(await evaluate("document.querySelectorAll('.markdown-content br').length"), 1);
    await evaluate("markdownFixture.renderDocument('---\\ntitle: Guide\\n---\\n\\none\\ntwo\\n\\n- [x] done\\n\\n> [!TIP]\\n> Wrapped\\n> text.')"); await check();
    assert.deepEqual(await evaluate("[document.querySelectorAll('.markdown-content br').length, markdownFixture.texts('table.markdown-front-matter td'), markdownFixture.texts('p:not(.markdown-alert-title)')]"),
      [0, ["Guide"], ["one\ntwo", "Wrapped\ntext."]]);
    assert.deepEqual(await evaluate("[markdownFixture.texts('.markdown-alert[data-alert=tip] .markdown-alert-title'), document.querySelectorAll('.markdown-content .markdown-task[aria-checked=true]').length]"), [["Tip"], 1]);
    // A document rendered for a review: each block says which lines of the file it comes from, front matter included.
    // What the text writes in HTML says nothing, and a render that does not ask for lines is the one of before.
    const plan = '---\ntitle: Plan\n---\n\n# Heading\n\n- item a\n  - nested b\n\n| A |\n| - |\n| 1 |\n\n```ts\nconst x = 1;\n```\n\n    indented\n\n'
      + '> [!NOTE]\n> quoted\n\n***\n\n<p data-source-lines="1-2">spoof</p>\n\n<div data-source-lines="3-3">\n\nInside\n\n</div>\n\nInline <span data-source-lines="4-4">spoof</span> text';
    type SourceLinesRender = { html: string; stripped: string; attributes: number; blocks: string[] };
    const plain = await evaluate<SourceLinesRender>(`markdownFixture.renderSourceLines(${JSON.stringify(plan)}, false)`); await check();
    const marked = await evaluate<SourceLinesRender>(`markdownFixture.renderSourceLines(${JSON.stringify(plan)})`); await check();
    assert.deepEqual(marked.blocks, ["TABLE.markdown-front-matter 1-3", "H1 5-5", "LI 7-8", "LI 8-8", "TR 10-10", "TR 12-12", "PRE 14-16", "PRE 18-18",
      "BLOCKQUOTE.markdown-alert 20-21", "P 20-21", "HR 23-23", "P 29-29", "P 33-33"]);
    assert.equal(marked.attributes, marked.blocks.length);
    assert.equal(plain.attributes, 0);
    assert.equal(marked.stripped, plain.html, "The lines are the only difference");
    assert.deepEqual(await evaluate(`markdownFixture.texts('p').filter(text => text === 'spoof')`), ["spoof"]);
    const crlf = await evaluate<SourceLinesRender>(`markdownFixture.renderSourceLines(${JSON.stringify(`\ufeff${plan}`.replaceAll("\n", "\r\n"))})`); await check();
    assert.deepEqual(crlf.blocks, marked.blocks, "CRLF and a byte order mark");
    // A diagram has the lines of its block, before and after it is drawn.
    const diagram = await evaluate<SourceLinesRender>("markdownFixture.renderSourceLines('Text\\n\\n```mermaid\\ngraph TD; A-->B\\n```')");
    assert.deepEqual(diagram.blocks, ["P 1-1", "PRE 3-5"]);
    let drawn: string[] = [];
    for (let i = 0; i < 600 && !drawn.includes("DIV.markdown-rendered 3-5"); i++) {
      await new Promise(resolve => setTimeout(resolve, 100));
      drawn = await evaluate<string[]>("Array.from(document.querySelectorAll('.markdown-content [data-source-lines]'), e => `${e.tagName}${e.className ? `.${e.className}` : ''} ${e.getAttribute('data-source-lines')}`)");
    }
    // The drawing and its hidden source are one block: the lines are on it, not on either.
    assert.deepEqual(drawn, ["P 1-1", "DIV.markdown-rendered 3-5"]);
    // Same shared component used by Notes/live rendering, without timeline region opt-in.
    await evaluate("markdownFixture.render(markdownFixture.cases[0].source, false)"); await check();
    assert.equal(await evaluate("!!document.querySelector('.markdown-content details summary')"), true);
    for (const kind of ["parser", "sanitizer"]) {
      const fallback = await evaluate<{ source: string; text: string; html: string }>(`markdownFixture.fallback('${kind}')`);
      assert.equal(fallback.text, fallback.source, `${kind} error retains inert source`);
      assert.ok(fallback.html.startsWith("<pre>&lt;img")); assert.doesNotMatch(fallback.html, /private .* detail/);
      await check();
    }
    // Formulas show their source until KaTeX is loaded, then its drawing, with the LaTeX of each in its MathML. A formula
    // that cannot be read shows its source with KaTeX's message; one written in HTML is text. KaTeX asks for nothing.
    type MathState = { sources: string[]; inline: number; display: number; chemistry: string; errors: boolean[]; tex: string[]; buttons: string[]; authored: number; paragraphs: string[] };
    const formulas = "Energy $E=mc^2$ and water $\\ce{H2O}$.\n\n$$\n\\int_0^1 x\\,dx = \\tfrac12\n$$\n\nBad $\\frac{a}{$ here, <span data-math=\"spoof\">x^2</span> and $5 or $10.\n\n```math\na^2+b^2\n```";
    await evaluate(`markdownFixture.render(${JSON.stringify(formulas)}, false)`);
    // This bundle holds KaTeX: it is ready at the first render after the one that asked for it.
    let math = await evaluate<MathState>("markdownFixture.math()");
    for (let i = 0; i < 100 && math.display < 2; i++) { await new Promise(resolve => setTimeout(resolve, 50)); math = await evaluate<MathState>("markdownFixture.math()"); }
    assert.equal(math.inline, 2, "the bad formula is an error, not a drawing");
    assert.equal(math.display, 2, "the display block and the math fence");
    assert.match(math.chemistry, /^H\w?2O$/, "mhchem draws the formula of water (with a phantom that aligns its subscript)");
    assert.deepEqual(math.errors, [true]);
    assert.deepEqual(math.tex, ["E=mc^2", "\\ce{H2O}", "\\int_0^1 x\\,dx = \\tfrac12", "a^2+b^2"]);
    assert.deepEqual(math.buttons, ["Copy LaTeX", "Copy MathML", "Copy LaTeX", "Copy MathML"]);
    assert.equal(math.authored, 0);
    assert.ok(math.paragraphs.some(text => text.includes("x^2 and $5 or $10.")), "HTML and prices stay text");
    assert.deepEqual(await evaluate("markdownFixture.copyEquation('latex')"), ["$$\n\\int_0^1 x\\,dx = \\tfrac12\n$$"]);
    const mathml = await evaluate<string[]>("markdownFixture.copyEquation('mathml')");
    assert.match(mathml[0], /^<math xmlns="http:\/\/www\.w3\.org\/1998\/Math\/MathML" display="block">/);
    // Source shows the LaTeX of a displayed equation in its place, with the copy button of code; Preview the drawing again.
    const equationView = `(() => { const block = document.querySelector('.markdown-content .markdown-math-block'); const pre = block.querySelector(':scope > pre');
      return [block.querySelector('.markdown-math-display').hidden, pre.hidden, pre.querySelector('code').textContent, !!pre.querySelector('button.markdown-copy'),
        block.querySelector('button.markdown-source-toggle').textContent]; })()`;
    assert.deepEqual(await evaluate(equationView), [false, true, "\\int_0^1 x\\,dx = \\tfrac12", true, "Source"]);
    await evaluate("document.querySelector('.markdown-content .markdown-math-block button.markdown-source-toggle').click()");
    assert.deepEqual(await evaluate(equationView), [true, false, "\\int_0^1 x\\,dx = \\tfrac12", true, "Preview"]);
    await evaluate("document.querySelector('.markdown-content .markdown-math-block button.markdown-source-toggle').click()");
    assert.deepEqual((await evaluate<unknown[]>(equationView)).slice(0, 2), [false, true]);
    // Footnotes: numbered buttons whose title is their note, the notes at the end with a way back; written in HTML, a
    // reference is a plain `sup` and its attribute is removed.
    const notes = "Claim[^src] and an inline^[quick note], again[^src].\n\n<sup data-footnote=\"ref-1\">9</sup>\n\n[^src]: The *source*.";
    await evaluate(`markdownFixture.render(${JSON.stringify(notes)}, false)`);
    assert.deepEqual(await evaluate("markdownFixture.footnotes()"), {
      references: [["1", "The source.", "Footnote 1"], ["2", "quick note", "Footnote 2"], ["1", "The source.", "Footnote 1"]],
      notes: ["The source. ↩︎", "quick note ↩︎"], back: 2, authored: 1 });
    assert.deepEqual(await evaluate("markdownFixture.followFootnote('button.markdown-footnote-ref')"), { focused: "markdown-footnote-back:1", lit: ["markdown-footnote-note"] });
    assert.deepEqual(await evaluate("markdownFixture.followFootnote('button.markdown-footnote-back')"), { focused: "markdown-footnote-ref:1", lit: ["markdown-footnote", "markdown-footnote-note"] });
    // Fenced `:::` containers and `<!-- slide -->` dividers dress cleanly; authored data-container attributes are stripped.
    const containerDoc = '<!-- slide id="intro" layout="hero" -->\n\n::: notes title="Speaker: cue"\nSpeaker note\n:::\n\n<div data-container="notes" data-container-info="spoof">Plain</div>';
    await evaluate(`markdownFixture.renderDocument(${JSON.stringify(containerDoc)})`);
    assert.deepEqual(await evaluate(`({
      dividers: document.querySelectorAll('.markdown-content .markdown-slide-divider').length,
      dividerMeta: document.querySelector('.markdown-content .markdown-slide-divider-meta')?.textContent,
      containers: document.querySelectorAll('.markdown-content .markdown-container').length,
      kind: document.querySelector('.markdown-content .markdown-container-kind')?.textContent,
      info: document.querySelector('.markdown-content .markdown-container-info')?.textContent,
      spoofed: document.querySelectorAll('.markdown-content [data-container-info]').length,
    })`), { dividers: 1, dividerMeta: "intro · hero", containers: 1, kind: "notes", info: 'title="Speaker: cue"', spoofed: 0 });
    assert.deepEqual(attempts, [page, script]);
    assert.ok(baseDiagnostics.length > 0, "explicitly retain base-uri enforcement evidence");
    console.log(`Markdown production boundary: ${cases.length} cases, 2 fulfilled assets, 0 unexpected requests; ${baseDiagnostics.length} allowed base-uri diagnostics, ${inertParseDiagnostics.length} inert-parse handler diagnostics; 600ms deferred windows. HTTPS is not app://codealta.`);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    await endBrowser(browser);
    await rm(directory, { recursive: true, force: true, maxRetries: 20, retryDelay: 100 });
  }
});
