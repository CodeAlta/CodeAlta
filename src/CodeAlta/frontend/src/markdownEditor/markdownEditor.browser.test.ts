import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

const edge = browserExecutable;
const mac = process.platform === "darwin";
const equationModifiers = mac ? 3 : 1;

const sampleDoc = [
  "---",
  "title: Accessibility",
  "mode: light",
  "---",
  "",
  "# Accessibility",
  "",
  "Target: **WCAG 2.2 AA** with `hello` world, **$x^2$**, and [CodeAlta](https://codealta.io).",
  "",
  "[multi-line",
  "link](https://codealta.io/docs)",
  "",
  "- [ ] Audit contrast $O(n)$",
  "- [x] Verify keyboard",
  "",
  "| Pair | Ratio | APCA Lc |",
  "| :--- | :---: | ---: |",
  "| ink / surface | 15.3:1 | 96 |",
  "| ink-muted / surface | 7.2:1 | 80 |",
  "",
  "```mermaid",
  "flowchart LR",
  "  Edit[Edit] --> Preview[Preview]",
  "```",
  "",
  "> [!NOTE]",
  "> All contrast checks run automatically.",
  "",
  "$$",
  "a^2 + b^2 = c^2",
  "$$",
].join("\n");

test("MarkdownEditor renders live preview, Mermaid, interactive table, checkboxes, and read mode", { skip: !edge, timeout: testLimit(180_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-md-editor-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({
      entryPoints: [fileURLToPath(new URL("./markdownEditor.mount.tsx", import.meta.url))],
      outfile: join(root, "fixture.js"),
      bundle: true,
      platform: "browser",
      format: "iife",
      loader: { ".css": "empty", ".flf": "text", ".svg": "dataurl" },
    });
    const blueprintCss = await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8");
    const katexCss = await readFile(new URL("../../node_modules/katex/dist/katex.min.css", import.meta.url), "utf8");
    const styleCss = await readFile(new URL("../style.css", import.meta.url), "utf8");
    const editorCss = await readFile(new URL("./markdownEditor.css", import.meta.url), "utf8");
    await writeFile(join(root, "style.css"), `${blueprintCss}\n${katexCss}\n${styleCss}\n${editorCss}`);
    const page = join(root, "fixture.html");
    await writeFile(
      page,
      '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"><style>html,body,#root{height:100%;margin:0;}</style></head><body><div id="root"></div><script src="fixture.js"></script></body></html>',
    );

    browser = spawn(edge!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], {
      stdio: ["ignore", "ignore", "pipe"],
      windowsHide: true,
    });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (
      await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })
    ).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => {
      socket!.addEventListener("open", () => resolve(), { once: true });
      socket!.addEventListener("error", () => reject(Error("Browser unavailable")), { once: true });
    });

    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<any>((resolve, reject) => {
      const id = ++sequence;
      const timer = setTimeout(() => reject(Error(testLimitRanOut(testLimit(70_000), `the answer to ${method}`))), testLimit(70_000));
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data));
        if (message.id !== id) return;
        socket!.removeEventListener("message", reply);
        clearTimeout(timer);
        if (message.error) reject(Error(JSON.stringify(message.error)));
        else resolve(message.result);
      };
      socket!.addEventListener("message", reply);
      socket!.send(JSON.stringify({ id, method, params }));
    });

    const evaluate = async <T,>(expression: string): Promise<T> => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value as T;
    };

    const wait = (expression: string, ms = pageWaitLimit) => evaluate<boolean>(
      `new Promise(resolve=>{const end=Date.now()+${ms};const tick=()=>{let ok=false;try{ok=!!(${expression})}catch{}ok?resolve(true):Date.now()>end?resolve(false):setTimeout(tick,25)};tick()})`,
    );

    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait("window.markdownEditorFixture"), true);
    await evaluate(`window.markdownEditorFixture.render(${JSON.stringify(sampleDoc)})`);

    // 1. Verify rich blocks render (front matter table matching Preview, interactive table, mermaid SVG, alert, math)
    assert.equal(await wait("document.querySelector('table.markdown-front-matter th')?.textContent === 'title'"), true, "YAML front matter should render as .markdown-front-matter table on mount");
    assert.equal(await wait("document.querySelector('.ca-md-table-widget table')"), true, "GFM table should render as React table widget");
    assert.equal(await wait("document.querySelector('.ca-md-diagram-widget svg')"), true, "Mermaid block should render live SVG");
    assert.equal(await wait("document.querySelector('.ca-md-alert-widget[data-kind=\"note\"]')"), true, "GFM alert should render");
    assert.equal(await wait("document.querySelector('.ca-md-math-block-widget .katex')"), true, "Display math should render with KaTeX");
    assert.equal(await wait("document.querySelector('.cm-md-checkbox')"), true, "Task checkbox should render");

    // 2. Verify inline code pill hides backticks when cursor is not on it
    const inlineCodeText = await evaluate<string>("document.querySelector('.cm-md-inline-code')?.textContent ?? ''");
    assert.equal(inlineCodeText, "hello", "Inactive inline code should hide backticks");

    // 3. Click task checkbox and verify underlying Markdown toggles `[ ]` -> `[x]`
    await evaluate("document.querySelector('.cm-md-checkbox').click()");
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('- [x] Audit contrast')"), true, "Checkbox click should update Markdown source");

    // 4. Click a table cell, verify visual icon toolbar (no text labels), edit it, and verify Markdown updates cleanly
    await evaluate("document.querySelector('.ca-md-table tbody td .ca-md-table-cell-view').click()");
    assert.equal(await wait("document.querySelector('.ca-md-table-cell-input')"), true, "Clicking table cell should open inline input");
    const toolbarButtons = await evaluate<{ label: string | null; text: string; hasSvg: boolean }[]>(
      "[...document.querySelectorAll('.ca-md-table-toolbar button')].map(b => ({ label: b.getAttribute('aria-label'), text: (b.textContent ?? '').trim(), hasSvg: Boolean(b.querySelector('svg')) }))"
    );
    assert.equal(toolbarButtons.length, 11, "Table toolbar should expose all 11 icon controls");
    assert.ok(toolbarButtons.every(b => b.hasSvg && b.text === ""), `All table toolbar controls must be icon-only with SVG icons: ${JSON.stringify(toolbarButtons)}`);
    await evaluate(`(() => {
      const input = document.querySelector('.ca-md-table-cell-input');
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      setter.call(input, 'primary / bg');
      input.dispatchEvent(new Event('input', { bubbles: true }));
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    })()`);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('primary / bg')"), true, "Table cell edit should commit back to Markdown");

    // 5. Verify Ctrl+S inside an active table cell flushes draft before invoking onSave
    await evaluate("document.querySelectorAll('.ca-md-table tbody td .ca-md-table-cell-view')[1].click()");
    assert.equal(await wait("document.querySelector('.ca-md-table-cell-input')"), true);
    await evaluate(`(() => {
      const input = document.querySelector('.ca-md-table-cell-input');
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
      setter.call(input, '18.2:1');
      input.dispatchEvent(new Event('input', { bubbles: true }));
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 's', ctrlKey: true, bubbles: true }));
    })()`);
    assert.equal(await wait("window.markdownEditorFixture.getSaved().saveCount === 1"), true, "Ctrl+S in table cell should trigger onSave");
    const saved = await evaluate<{ savedValue: string | null; saveCount: number }>("window.markdownEditorFixture.getSaved()");
    assert.ok(saved.savedValue?.includes("18.2:1"), "Saved payload must contain flushed active table cell edit");

    // 6. Verify Tab on the very last cell auto-appends a new row
    const initialRowCount = await evaluate<number>("document.querySelectorAll('.ca-md-table tbody tr').length");
    await evaluate(`(() => {
      const cells = document.querySelectorAll('.ca-md-table tbody td .ca-md-table-cell-view');
      cells[cells.length - 1].click();
    })()`);
    assert.equal(await wait("document.querySelector('.ca-md-table-cell-input')"), true);
    await evaluate(`(() => {
      const input = document.querySelector('.ca-md-table-cell-input');
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab', bubbles: true }));
    })()`);
    assert.equal(await wait(`document.querySelectorAll('.ca-md-table tbody tr').length === ${initialRowCount + 1}`), true, "Tab on last cell should append a row");

    // 7. Switch to Read mode and verify clean reading state and read-only checkbox protection
    await evaluate("window.markdownEditorFixture.setMode('read')");
    assert.equal(await wait("document.querySelector('.ca-md-editor')?.getAttribute('data-mode') === 'read'"), true);
    const beforeReadClick = await evaluate<string>("window.markdownEditorFixture.getValue()");
    await evaluate("document.querySelector('.cm-md-checkbox')?.click()");
    const afterReadClick = await evaluate<string>("window.markdownEditorFixture.getValue()");
    assert.equal(afterReadClick, beforeReadClick, "Clicking checkbox in read mode must not mutate document");

    // 8. Verify standalone, container-nested, and inline images display as <img> when not editing the link,
    // and reveal raw Markdown when clicked to edit, returning to <img> when the cursor leaves.
    const imageDoc = [
      "# Visuals",
      "",
      "Standalone shot:",
      "",
      "![Hero shot](assets/hero.png){.shot}",
      "",
      "::: slot {name=media}",
      "![Container shot](assets/slot.png){.compare-shot}",
      ":::",
      "",
      "Inline ![Badge](assets/badge.png) inside a sentence.",
    ].join("\n");
    await evaluate(`window.markdownEditorFixture.render(${JSON.stringify(imageDoc)})`);
    assert.equal(await wait("document.querySelectorAll('.ca-md-editor img:not(.cm-widgetBuffer)').length === 3"), true,
      "Standalone, container-nested, and inline images should all render as <img> when cursor is elsewhere");
    assert.equal(await evaluate("Boolean(document.querySelector('.ca-md-inline-image-widget img[alt=\"Badge\"]'))"), true,
      "Inline image inside text should render with .ca-md-inline-image-widget");
    assert.equal(await evaluate("Boolean(document.querySelector('.ca-md-image-widget img[alt=\"Container shot\"]'))"), true,
      "Solo image inside ::: slot container should render as a full preview image");
    // Click the inline image to edit its Markdown link -> raw syntax appears and img count drops to 2
    await evaluate("document.querySelector('.ca-md-inline-image-widget').click()");
    assert.equal(await wait("document.querySelectorAll('.ca-md-editor img:not(.cm-widgetBuffer)').length === 2 && document.querySelector('.cm-content').textContent.includes('![Badge](assets/badge.png)')"), true,
      "Clicking an image should reveal raw Markdown link syntax for editing");
    // Move cursor back to line 1 -> inline image renders again (back to 3 images)
    await evaluate("window.markdownEditorFixture.revealLine(1)");
    assert.equal(await wait("document.querySelectorAll('.ca-md-editor img:not(.cm-widgetBuffer)').length === 3"), true,
      "Leaving the image link should restore inline image rendering");

    // 9. Verify CRLF preservation on external sync and edit without inserting extra blank lines
    const crlfDoc = "# Title\r\n\r\nLine A\r\nLine B";
    await evaluate(`window.markdownEditorFixture.render(${JSON.stringify(crlfDoc)})`);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('\\r\\n')"), true);
    const crlfVal = await evaluate<string>("window.markdownEditorFixture.getValue()");
    assert.equal(crlfVal, crlfDoc, "CRLF document should round-trip verbatim");

    // 10. Regression test: pasting multi-heading Markdown into an empty document must not crash
    // MarkdownToc (hooks must run unconditionally when the floating TOC transitions hidden <-> visible).
    const multiHeadingMd = [
      "### Quick triage",
      "",
      "- Item one",
      "",
      "### Decisions needed",
      "",
      "#### First decision",
      "Details here.",
    ].join("\n");
    await evaluate(`window.markdownEditorFixture.render("")`);
    assert.equal(await wait("Boolean(document.querySelector('.ca-md-editor .cm-content')) && !document.querySelector('.ca-md-toc')"), true,
      "Empty document should mount without floating TOC");
    await evaluate(`(() => {
      const cm = document.querySelector('.ca-md-editor .cm-content');
      cm.focus();
      const dt = new DataTransfer();
      dt.setData('text/plain', ${JSON.stringify(multiHeadingMd)});
      cm.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
    })()`);
    assert.equal(await wait("document.querySelectorAll('.ca-md-toc .ca-md-toc-item').length === 3"), true,
      "Pasting multi-heading Markdown into an empty document should render the floating TOC without crashing");
    // Transition back from visible TOC -> hidden TOC and verify no hook-count error
    await evaluate(`window.markdownEditorFixture.setExternalValue("")`);
    assert.equal(await wait("!document.querySelector('.ca-md-toc') && Boolean(document.querySelector('.ca-md-editor'))"), true,
      "Clearing headings should hide the floating TOC without crashing");

    // 11. WYSIWYG LaTeX equation editor: click rendered display math, edit via MathLive, preview raw source,
    // use Alt+= / toolbar Sigma button, and edit fenced ```math and extended LaTeX syntax.
    const mathDoc = [
      "# Equations",
      "",
      "Inline $x^2$, paren \\(a + b\\), and chem \\ce{H2O}.",
      "",
      "$$",
      "a^2 + b^2 = c^2",
      "$$",
      "",
      "```math",
      "E = mc^2",
      "```",
      "",
      "\\[",
      "\\nabla \\cdot E = \\rho",
      "\\]",
      "",
      "",
    ].join("\n");
    await evaluate(`window.markdownEditorFixture.render(${JSON.stringify(mathDoc)})`);
    assert.equal(await wait("document.querySelectorAll('.ca-md-math-block-widget .katex').length === 3"), true,
      "Display $$, fenced ```math, and \\[...\\] should all render as KaTeX block widgets");
    assert.equal(await wait("document.querySelectorAll('.cm-md-inline-math .katex').length === 3"), true,
      "Inline $...$, \\(...\\), and \\ce{...} should all render as inline KaTeX widgets");

    // 11a. Clicking the rendered display math widget opens the visual MathLive EquationEditor pre-filled with the formula.
    await evaluate("document.querySelector('.ca-md-math-block-widget').click()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.field === 'a^2+b^2=c^2' || window.markdownEditorFixture.equationDialog()?.source === 'a^2 + b^2 = c^2'"), true,
      "Clicking a rendered display math block should open EquationEditor with its LaTeX");
    const openDispDialog = await evaluate<{ title: string; source: string | null; action: string | null }>("window.markdownEditorFixture.equationDialog()");
    assert.equal(openDispDialog.title, "Edit equation");
    assert.equal(openDispDialog.action, "Replace");
    await evaluate("window.markdownEditorFixture.writeEquation('\\\\frac{a}{b}')");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.source === '\\\\frac{a}{b}'"), true);
    await evaluate("window.markdownEditorFixture.submitEquation()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog() === null"), true);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('$$\\n\\\\frac{a}{b}\\n$$')"), true,
      "Replacing a display equation should write back clean Markdown");
    assert.equal(await wait("document.querySelectorAll('.ca-md-math-block-widget .katex').length === 3"), true,
      "Replaced display equation should immediately render visually as KaTeX");

    // 11b. Clicking the Source button on a display math widget reveals raw LaTeX AND pops up the live KaTeX preview tooltip with its edit button.
    await evaluate(`(() => {
      const bar = document.querySelector('.ca-md-math-block-widget .ca-md-block-widget-bar');
      const sourceBtn = [...bar.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Source');
      sourceBtn.click();
    })()`);
    assert.equal(await wait("Boolean(document.querySelector('.ca-md-math-preview .katex'))"), true,
      "Editing raw LaTeX source should show the floating live KaTeX preview tooltip");
    await evaluate("document.querySelector('.ca-md-math-preview .prompt-math-preview-edit').click()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.source === '\\\\frac{a}{b}'"), true,
      "Clicking the edit button on the floating math preview should open EquationEditor");
    await evaluate("document.querySelector('dialog.equation-editor-dialog .app-window-close').click()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog() === null"), true);

    // 11c. Clicking the fenced ```math widget opens EquationEditor and replacing preserves the ```math fence.
    await evaluate("window.markdownEditorFixture.revealLine(1)");
    assert.equal(await wait("document.querySelectorAll('.ca-md-math-block-widget .katex').length === 3"), true);
    await evaluate("document.querySelectorAll('.ca-md-math-block-widget')[1].click()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.source === 'E = mc^2'"), true,
      "Clicking a fenced ```math block should open EquationEditor");
    await evaluate("window.markdownEditorFixture.writeEquation('F = ma')");
    await evaluate("window.markdownEditorFixture.submitEquation()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog() === null"), true);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('```math\\nF = ma\\n```')"), true,
      "Replacing a fenced ```math block in display mode should preserve the ```math fence");

    // 11d. Toolbar Sigma button on an empty line opens EquationEditor in Insert mode and Ctrl+Enter inserts a new display equation.
    await evaluate("window.markdownEditorFixture.revealLine(17)");
    await evaluate("document.querySelector('.ca-md-toolbar button[aria-label=\"Insert equation\"]').click()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.title === 'Insert equation' && window.markdownEditorFixture.equationDialog()?.field === ''"), true,
      "Toolbar equation button should open EquationEditor in Insert mode");
    await evaluate("window.markdownEditorFixture.writeEquation('x^3 + 1')");
    for (const type of ["keyDown", "keyUp"]) {
      await command("Input.dispatchKeyEvent", { type, key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, modifiers: 2 });
    }
    assert.equal(await wait("window.markdownEditorFixture.equationDialog() === null"), true);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('$$\\nx^3 + 1\\n$$')"), true,
      "Ctrl+Enter in EquationEditor should insert the new display equation");

    // 11e. Alt+= (Ctrl+Alt+= on macOS) opens EquationEditor directly from keyboard focus inside CodeMirror.
    await evaluate("window.markdownEditorFixture.revealLine(3)");
    for (const type of ["keyDown", "keyUp"]) {
      await command("Input.dispatchKeyEvent", { type, key: "=", code: "Equal", windowsVirtualKeyCode: 187, modifiers: equationModifiers });
    }
    assert.equal(await wait("window.markdownEditorFixture.equationDialog()?.title === 'Insert equation'"), true,
      "Pressing Alt+= inside MarkdownEditor should open EquationEditor");
    await evaluate("window.markdownEditorFixture.writeEquation('\\\\alpha')");
    await evaluate("window.markdownEditorFixture.submitEquation()");
    assert.equal(await wait("window.markdownEditorFixture.equationDialog() === null"), true);
    assert.equal(await wait("window.markdownEditorFixture.getValue().includes('$\\\\alpha$Inline')"), true,
      "Inserting an inline equation via Alt+= should write inline $...$ at the caret");

    // 11f. Ctrl+Z undoes the equation insertion in a single step.
    for (const type of ["keyDown", "keyUp"]) {
      await command("Input.dispatchKeyEvent", { type, key: "z", code: "KeyZ", windowsVirtualKeyCode: 90, modifiers: mac ? 4 : 2 });
    }
    assert.equal(await wait("!window.markdownEditorFixture.getValue().includes('$\\\\alpha$')"), true,
      "Undo should revert the inserted equation in one step");

    // 12. Clean unmount should leave zero dangling widgets/portals
    await evaluate("window.markdownEditorFixture.clear()");
    assert.equal(await wait("!document.querySelector('.ca-md-editor')"), true);
  } finally {
    try { socket?.close(); } catch { /* ignore */ }
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true }).catch(() => undefined);
  }
});
