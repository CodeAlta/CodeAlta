import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserCommands, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { pageWaitLimit, testLimit } from "../testTime";

test("Ctrl+M opens the model & agent prompt picker, pre-selects recent, cycles effort with Tab, filters operators, replaces selection, and inserts prompts", { skip: !browserExecutable, timeout: testLimit(60_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-model-ref-picker-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({
      entryPoints: [fileURLToPath(new URL("./modelReferencePicker.mount.tsx", import.meta.url))],
      outfile: join(root, "fixture.js"),
      bundle: true,
      platform: "browser",
      format: "iife",
      loader: { ".css": "empty", ".svg": "dataurl" },
      plugins: [{
        name: "isolated-model-ref-picker",
        setup(bundle) {
          bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
          bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, async () => {
            const worker = await build({ entryPoints: [fileURLToPath(new URL("../../node_modules/monaco-editor/esm/vs/editor/editor.worker.js", import.meta.url))],
              bundle: true, platform: "browser", format: "iife", write: false });
            return { loader: "js", contents: `export default class extends Worker { constructor() {
              const url=URL.createObjectURL(new Blob([${JSON.stringify(worker.outputFiles[0].text)}],{type:"text/javascript"}));
              super(url); URL.revokeObjectURL(url);
            } }` };
          });
          bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("../demo-api.ts", import.meta.url)) }));
        },
      }],
    });
    await writeFile(join(root, "style.css"),
      await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8")
      + await readFile(new URL("./modelReference.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body><div id="root" class="owned-session prompt-surface"></div><script src="fixture.js"></script></body></html>');

    browser = spawn(browserExecutable!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => {
      socket!.addEventListener("open", () => resolve(), { once: true });
      socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true });
    });

    const problems: string[] = [];
    const command = browserCommands(browser, socket, event => {
      if (event.method === "Runtime.exceptionThrown") problems.push(event.params.exceptionDetails.exception?.description ?? event.params.exceptionDetails.text);
      if (event.method === "Runtime.consoleAPICalled" && event.params.type === "error")
        problems.push(event.params.args.map((arg: { value?: string }) => arg.value).join(" "));
    });
    const evaluate = async (expression: string) => {
      const value = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(value.exceptionDetails, undefined, JSON.stringify(value.exceptionDetails));
      return value.result?.value;
    };
    const until = (condition: string) => evaluate(`new Promise(resolve => { const end = Date.now() + ${pageWaitLimit}; (function check() {
      if (${condition}) resolve(true); else if (Date.now() > end) resolve(false); else setTimeout(check, 20); })(); })`);
    const press = async (key: string, code: string, virtual: number, modifiers = 0) => {
      await command("Input.dispatchKeyEvent", { type: "keyDown", key, code, windowsVirtualKeyCode: virtual, modifiers });
      await command("Input.dispatchKeyEvent", { type: "keyUp", key, code, windowsVirtualKeyCode: virtual, modifiers });
    };
    const ctrlM = () => press("m", "KeyM", 77, 2);
    const dialog = "document.querySelector('dialog[open].model-reference-palette')";
    const prompt = "fixture.input.current.value";
    const focused = "fixture.input.current.contains(document.activeElement)";
    const frame = () => evaluate("new Promise(resolve => requestAnimationFrame(() => resolve(true)))");

    await command("Page.enable");
    await command("Runtime.enable");
    await command("Emulation.setFocusEmulationEnabled", { enabled: true });
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 650, deviceScaleFactor: 1, mobile: false });
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await until("!!document.querySelector('#prompt')"), true);
    const primary = await evaluate("/Mac/u.test(navigator.platform)") ? 4 : 2; // CDP Meta or Control
    await evaluate("fixture.input.current.focus()");
    await evaluate(`for (const options of [{ isComposing: true }, { keyCode: 229 }, { key: 'Dead' }]) {
      document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'm', code: 'KeyM', ctrlKey: true, ...options }));
    }`);
    await frame();
    assert.equal(await evaluate(`!!${dialog}`), false);

    // A command must not open over another modal.
    await evaluate("window.other = document.body.appendChild(document.createElement('dialog')); other.showModal(); fixture.input.current.openModelPicker()");
    await frame();
    assert.equal(await evaluate(`!!${dialog}`), false);
    await evaluate("other.close(); other.remove(); fixture.input.current.focus()");

    const locales: string[] = await evaluate("fixture.locales");
    const language = async (locale: string) => {
      await evaluate(`fixture.setLocale('${locale}')`);
      assert.equal(await until(`fixture.locale === '${locale}'`), true);
    };
    for (const locale of locales) {
      await language(locale);
      const sizes = await evaluate(`(() => {
        const el = document.getElementById('prompt');
        const result = [900, 690, 460].map(width => {
          el.style.width = width + 'px';
          const style = getComputedStyle(el, '::after');
          return { width, text: style.content, lines: parseFloat(style.height) / parseFloat(style.lineHeight) };
        });
        el.style.width = '';
        return result;
      })()`);
      for (const { width, text, lines } of sizes) {
        assert.ok(text.includes("Ctrl+M") && text.includes("Ctrl+Shift+S"), `${locale} at ${width}px: ${text}`);
        assert.ok(lines > 0 && lines <= 2, `${locale} at ${width}px uses ${lines} placeholder lines`);
      }
    }
    await language("en");

    // 1. Ctrl+M opens pre-selected on the recent combo; Blueprint dropdown replaces pill strip; rows have strictly uniform height;
    //    default effort is high when there is no remembered or configured choice; hover stays distinct from active selection; long preview stays single-line.
    await command("Input.insertText", { text: "Run with" });
    await ctrlM();
    assert.equal(await until(`!!${dialog} && ${dialog}.querySelectorAll('[role=option]').length >= 5`), true, "picker opens with loaded catalog");
    assert.equal(await evaluate(`${dialog}.querySelector('[aria-selected="true"]')?.dataset.recent`), "true", "recent row is pre-selected");
    assert.equal(await evaluate(`${dialog}.querySelector('.model-reference-preview-button')?.textContent`), "`claude-code:opus@high`");
    // Model with vendor defaultEffort="Low" and no recent/provider preference defaults to "high" in its Blueprint dropdown.
    assert.equal(await evaluate(`${dialog}.querySelector('[data-provider="codex"][data-model="gpt-6.1-sol"] select')?.value`), "high", "defaults to high when available");
    // Favorite provider (claude-code) appears before non-favorite (codex).
    assert.deepEqual(
      await evaluate(`[...${dialog}.querySelectorAll('[data-section="provider"]')].map(el => el.dataset.provider)`),
      ["claude-code", "codex", "ollama"],
    );

    // Uniform row height & zero vertical shift across selection moves and mouse hover.
    const measureLayout = () => evaluate(`(() => {
      const d = ${dialog};
      const rows = [...d.querySelectorAll('[role=option]')];
      const footer = d.querySelector('footer.reference-hint');
      const preview = d.querySelector('.model-reference-preview-button');
      return {
        heights: rows.map(r => Math.round(r.getBoundingClientRect().height * 10) / 10),
        tops: rows.map(r => Math.round(r.getBoundingClientRect().top * 10) / 10),
        selectedIndex: rows.findIndex(r => r.getAttribute('aria-selected') === 'true'),
        footerHeight: Math.round(footer.getBoundingClientRect().height * 10) / 10,
        previewHeight: preview ? Math.round(preview.getBoundingClientRect().height * 10) / 10 : 0,
        previewInsideFooter: preview ? (preview.getBoundingClientRect().top >= footer.getBoundingClientRect().top - 0.5 && preview.getBoundingClientRect().bottom <= footer.getBoundingClientRect().bottom + 0.5) : true,
        previewTitle: preview?.getAttribute('title') ?? '',
      };
    })()`);
    const beforeMove = await measureLayout();
    assert.ok(beforeMove.heights.every((h: number) => h === 36), `all rows have identical height: ${JSON.stringify(beforeMove.heights)}`);
    // Hovering an unselected row must not hijack active selection nor shift any row vertically.
    const thirdRowPoint = await evaluate(`(() => {
      const r = ${dialog}.querySelectorAll('[role=option]')[2].getBoundingClientRect();
      return { x: r.left + 40, y: r.top + r.height / 2 };
    })()`);
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: thirdRowPoint.x, y: thirdRowPoint.y });
    await frame();
    const afterHover = await measureLayout();
    assert.equal(afterHover.selectedIndex, 0, "hovering does not steal active selection");
    assert.deepEqual(afterHover.tops, beforeMove.tops, "hovering causes 0 px vertical shift");
    assert.deepEqual(afterHover.heights, beforeMove.heights, "hovering keeps identical row heights");

    const longIndex = await evaluate(`[...${dialog}.querySelectorAll('[role=option]')].findIndex(row => row.dataset.model?.startsWith("very-long-"))`);
    assert.ok(longIndex > 0);
    for (let step = 0; step < longIndex; step++) {
      await press("ArrowDown", "ArrowDown", 40);
      await frame();
      const snap = await measureLayout();
      assert.deepEqual(snap.heights, beforeMove.heights, `step ${step + 1}: uniform row heights`);
      assert.deepEqual(snap.tops, beforeMove.tops, `step ${step + 1}: 0 px vertical shift on selection move`);
      assert.equal(snap.footerHeight, beforeMove.footerHeight, `step ${step + 1}: footer height stays strictly single-line`);
      assert.equal(snap.previewInsideFooter, true, `step ${step + 1}: preview button stays inside single-line footer`);
    }
    const longSnap = await measureLayout();
    assert.ok(longSnap.previewTitle.includes("very-long-enterprise-model-identifier-for-single-line-footer-verification-2026"), `long ref exposed in tooltip: ${longSnap.previewTitle}`);
    assert.equal(longSnap.footerHeight, beforeMove.footerHeight, "very long model ref does not wrap footer onto a second line");

    // Verify unmistakable active selection styling in both dark and light themes.
    const checkSelectionContrast = () => evaluate(`(() => {
      const d = ${dialog};
      const active = d.querySelector('[role=option][aria-selected="true"]');
      const inactive = d.querySelector('[role=option][aria-selected="false"]');
      const aStyle = getComputedStyle(active);
      const iStyle = getComputedStyle(inactive);
      return {
        bgDiffers: aStyle.backgroundColor !== iStyle.backgroundColor,
        borderDiffers: aStyle.borderColor !== iStyle.borderColor,
        hasAccentBar: aStyle.boxShadow !== 'none',
      };
    })()`);
    const settleSelection = () => evaluate(`Promise.all([...${dialog}.querySelectorAll('[role=option]')].flatMap(row => row.getAnimations()).map(a => a.finished)).then(() => true)`);
    await settleSelection();
    const darkContrast = await checkSelectionContrast();
    assert.deepEqual(darkContrast, { bgDiffers: true, borderDiffers: true, hasAccentBar: true }, "dark theme selected row is clearly highlighted");
    await evaluate(`document.documentElement.classList.remove('bp6-dark'); document.documentElement.setAttribute('data-theme', 'light')`);
    await settleSelection();
    const lightContrast = await checkSelectionContrast();
    assert.deepEqual(lightContrast, { bgDiffers: true, borderDiffers: true, hasAccentBar: true }, "light theme selected row is clearly highlighted");
    await evaluate(`document.documentElement.removeAttribute('data-theme'); document.documentElement.classList.add('bp6-dark')`);
    await frame();

    for (const locale of locales) {
      await language(locale);
      const failures = await evaluate(`(() => {
        const d = ${dialog}, surface = d.querySelector('.app-window'), footer = d.querySelector('footer');
        const original = surface.style.width, errors = [];
        for (const width of [880, 690, 680, 560, 460]) {
          surface.style.width = width + 'px';
          const button = footer.querySelector('button'), preview = button.getBoundingClientRect();
          if (button.scrollHeight > button.clientHeight || button.firstChild.scrollWidth <= button.firstChild.clientWidth)
            errors.push([width, 'preview not ellipsized or clipped vertically', button.scrollHeight, button.clientHeight]);
          const bounds = footer.getBoundingClientRect();
          if (preview.width < 60 || preview.y < bounds.y || preview.bottom > bounds.bottom || footer.scrollWidth > footer.clientWidth)
            errors.push([width, 'preview', preview.width, preview.y - bounds.y]);
          const list = d.querySelector('.reference-list');
          if (list.scrollWidth > list.clientWidth) errors.push([width, 'list overflow']);
          const selects = [...list.querySelectorAll('select')].map(el => el.getBoundingClientRect());
          if (!selects.every(r => r.height === 24 && r.right === selects[0].right)) errors.push([width, 'dropdowns']);
          if (width > 560) {
            const tags = [...list.querySelectorAll('.model-reference-tag[data-tone=default]')].map(el => el.getBoundingClientRect().right);
            if (tags.length < 2 || tags[0] !== tags[1]) errors.push([width, 'default tags', tags]);
          }
        }
        surface.style.width = original;
        return errors;
      })()`);
      assert.deepEqual(failures, [], locale);
    }
    await language("en");

    const versioned = `${dialog}.querySelector('[data-model$="@001"] select')`;
    assert.equal(await evaluate(`${versioned}.querySelector('option[value=""]')`), null);
    await press("Tab", "Tab", 9);
    await press("Tab", "Tab", 9);
    assert.equal(await evaluate(`${versioned}.value`), "low", "cycling a versioned id skips the empty suffix");

    // A native popup dismissed without changing the value leaves the closed select focused.
    const effortSelect = `${dialog}.querySelector('[data-model="gpt-6.1-sol"] select')`;
    const searchFocused = `document.activeElement === ${dialog}.querySelector('input[role="combobox"]')`;
    await evaluate(`${effortSelect}.focus()`);
    await press("Tab", "Tab", 9);
    assert.equal(await evaluate(`${effortSelect}.value`), "xhigh", "Tab cycles after leaving a dropdown unchanged");
    assert.equal(await evaluate(searchFocused), true);
    await press("Tab", "Tab", 9, 8);
    assert.equal(await evaluate(`${effortSelect}.value`), "high");
    await press("ArrowRight", "ArrowRight", 39);
    assert.equal(await evaluate(`${effortSelect}.value`), "xhigh");
    await press("ArrowLeft", "ArrowLeft", 37);
    assert.equal(await evaluate(`${effortSelect}.value`), "high");

    await press("ArrowRight", "ArrowRight", 39);
    await press("ArrowRight", "ArrowRight", 39);
    const previewText = `${dialog}.querySelector('.model-reference-preview-button').textContent`;
    assert.equal(await evaluate(previewText), "`codex:gpt-6.1-sol`", "omitting the suffix is not @none");
    await press("ArrowRight", "ArrowRight", 39);
    assert.equal(await evaluate(previewText), "`codex:gpt-6.1-sol@none`");

    // Selecting an effort directly via the Blueprint dropdown updates the row without inserting or closing, and restores search focus.
    await evaluate(`(() => {
      const sel = ${effortSelect};
      sel.focus();
      sel.value = 'xhigh';
      sel.dispatchEvent(new Event('change', { bubbles: true }));
      sel.click();
    })()`);
    await frame();
    assert.equal(await evaluate(`!!${dialog}`), true, "dropdown change does not close or insert");
    assert.equal(await evaluate(`${dialog}.querySelector('.model-reference-preview-button')?.textContent`), "`codex:gpt-6.1-sol@xhigh`");
    assert.equal(await evaluate(searchFocused), true);

    // Return to the recent row by focusing its dropdown without changing it.
    await evaluate(`${dialog}.querySelector('[data-recent] select').focus()`);
    await press("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog} && ${prompt} === "Run with \`claude-code:opus@high\` "`), true, "inserts recent model ref with clean spacing");
    assert.equal(await until(focused), true, "restores focus to prompt");

    // 2. Ctrl+M -> filter with `codex: sol @lo` -> Tab cycles effort -> Enter inserts updated ref & updates recent.
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await command("Input.insertText", { text: "codex: sol @lo" });
    assert.equal(await until(`${dialog}.querySelectorAll('[role=option]').length === 1`), true, "provider and effort filters narrow to 1 model");
    assert.equal(await evaluate(`${dialog}.querySelector('.model-reference-preview-button')?.textContent`), "`codex:gpt-6.1-sol@low`");
    await press("ArrowLeft", "ArrowLeft", 37);
    assert.equal(await evaluate(`${effortSelect}.value`), "low", "left arrow edits non-empty search");
    await press("Tab", "Tab", 9);
    assert.equal(await until(`${dialog}.querySelector('.model-reference-preview-button')?.textContent === "\`codex:gpt-6.1-sol@medium\`"`), true, "Tab cycles effort inline");
    await press("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog} && ${prompt} === "Run with \`claude-code:opus@high\` \`codex:gpt-6.1-sol@medium\` "`), true);

    // 3. Reopening puts newly inserted codex:gpt-6.1-sol@medium at index 0; Ctrl+M twice cycles to Agent prompts; Enter inserts `agent:plan`.
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    assert.equal(await evaluate(`${dialog}.querySelector('.model-reference-preview-button')?.textContent`), "`codex:gpt-6.1-sol@medium`", "most recently inserted ref is now pre-selected");
    await ctrlM(); // All -> Models
    await ctrlM(); // Models -> Agent prompts
    assert.equal(await until(`${dialog}.querySelectorAll('[role=option][data-kind="model"]').length === 0`), true, "Ctrl+M switches to Agent prompts only");
    await command("Input.insertText", { text: "plan" });
    assert.equal(await until(`${dialog}.querySelectorAll('[role=option]').length === 1`), true);
    await press("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog} && ${prompt}.endsWith("\`agent:plan\` ")`), true, "inserts agent prompt reference");

    // Enter while composing is not a choice. Shift+Ctrl+2 is '@' on some layouts.
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await evaluate("document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, key: 'Enter', isComposing: true }))");
    await frame();
    assert.equal(await evaluate(`!!${dialog}`), true);
    await press("@", "Digit2", 50, primary | 8);
    await frame();
    assert.equal(await evaluate(`${dialog}.querySelectorAll('[role=option][data-kind=model]').length`), 0);
    await command("Input.insertText", { text: "not-an-agent" });
    await press("Enter", "Enter", 13);
    await frame();
    assert.equal(await evaluate(`!!${dialog}`), true, "no match: Enter leaves search open");
    await press("Escape", "Escape", 27);

    // 4. Selection replacement and Escape preservation.
    await evaluate(`{ const p = fixture.input.current; p.focus(); p.setSelectionRange(0, 3); }`);
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await evaluate(`${effortSelect}.focus()`);
    await press("Escape", "Escape", 27);
    assert.equal(await until(`!${dialog}`), true);
    assert.equal(await evaluate(`${prompt}.startsWith("Run with ")`), true, "Escape leaves prompt untouched");
    assert.equal(await until(focused), true);

    await frame();
    assert.deepEqual(await evaluate("[fixture.input.current.selectionStart, fixture.input.current.selectionEnd]"), [0, 3]);

    // Reopen without selecting again: Enter replaces the original selection.
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await press("Enter", "Enter", 13);
    assert.equal(await until(`!${dialog} && ${prompt}.startsWith("\`agent:plan\` with ")`), true, "replaces selected text in place");
    await frame();
    assert.equal(await evaluate("fixture.input.current.selectionStart"), 13);
    await press("z", "KeyZ", 90, primary);
    assert.equal(await until(`${prompt}.startsWith("Run with ")`), true, "one undo restores the selection text");

    // Hitting the prompt limit never consumes the selection or updates the draft.
    await evaluate("fixture.input.current.replaceText('x'.repeat(32768))");
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await press("Enter", "Enter", 13);
    assert.equal(await until(`${dialog}?.querySelector('[role=alert]')`), true);
    assert.equal(await evaluate(`${prompt}.length`), 32768);
    await press("Escape", "Escape", 27);
    await press("z", "KeyZ", 90, primary);
    assert.equal(await until(`${prompt}.startsWith("Run with ")`), true);

    await evaluate(`document.querySelector('[aria-label="Edit queued prompt"]').click()`);
    assert.equal(await until("!!document.querySelector('.expanded-prompt-dialog .prompt-editor')?.contains(document.activeElement)"), true, "queued editor takes focus");
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true, "Ctrl+M also works inside the modal queued prompt editor");
    await press("Escape", "Escape", 27);
    assert.equal(await until(`!${dialog} && !!document.querySelector('.expanded-prompt-dialog .prompt-editor')?.contains(document.activeElement)`), true);
    await ctrlM();
    assert.equal(await until(`!!${dialog}`), true);
    await press("Enter", "Enter", 13);
    assert.equal(await until("fixture.queued().includes('`agent:plan`')"), true, "edits the queue item, not the composer");
    assert.equal(await evaluate(`${prompt}.startsWith("Run with ")`), true);
    assert.deepEqual(problems, []);
    await command("Browser.close").catch(() => { });
  } finally {
    try { socket?.close(); } catch { /* ignore */ }
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});
