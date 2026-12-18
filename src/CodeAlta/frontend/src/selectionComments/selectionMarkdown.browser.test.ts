import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;
const entry = new URL("./selectionComments.mount.tsx", import.meta.url);

test("markdownOfRange recovers Markdown accurately across inline, partial, block, table, code, math, diagram, and chrome cases", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  const page = await openReviewPage(entry, "!!window.selectionCommentsFixture");
  try {
    await page.evaluate("window.selectionCommentsFixture.loadMath()");
    await page.until('!!document.querySelector(\'article[data-row-offset="10"] .markdown-math .katex-mathml\')', "window.selectionCommentsFixture.snapshot()");
    await page.evaluate("window.selectionCommentsFixture.injectMermaidBlock()");

    const selectAndRead = async (setupJs: string) =>
      page.value<{ messageKey: string; messageRole: string; messageTitle: string; markdown: string; anchor: { start: number; end: number } | null } | null>(
        `(() => { ${setupJs}; return window.selectionCommentsFixture.markdownForSelection(); })()`,
      );

    // 1. Full paragraph with inline bold, italic, strikethrough, inline code, and backticks-in-code.
    const inlineRich = await selectAndRead(`
      const p = document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')[0];
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(
      inlineRich?.markdown,
      "After thinking about this, we need **both sides** and *italic text* and ~~old approach~~ and `inlineCode` plus ``code `with` ticks``.",
    );

    // 2. Partial selection inside <strong> ("both" inside "both sides").
    const partialBold = await selectAndRead(`
      const strong = document.querySelector('article[data-row-offset="10"] .markdown-content > p strong');
      const r = document.createRange(); r.setStart(strong.firstChild, 0); r.setEnd(strong.firstChild, 4);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(partialBold?.markdown, "**both**");

    // 3. Links, sub, sup, kbd, and partial selection inside a link.
    const linkPara = await selectAndRead(`
      const p = document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')[1];
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(
      linkPara?.markdown,
      "See [the architecture guide](https://example.com/arch) and `task-42` and <kbd>Ctrl+Enter</kbd> with H<sub>2</sub>O and x<sup>2</sup>.",
    );

    const partialLink = await selectAndRead(`
      const a = document.querySelector('article[data-row-offset="10"] .markdown-content a[href="https://example.com/arch"]');
      const r = document.createRange(); r.setStart(a.firstChild, 4); r.setEnd(a.firstChild, 16);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(partialLink?.markdown, "[architecture](https://example.com/arch)");

    // 4. Full heading vs partial phrase inside heading.
    const fullHeading = await selectAndRead(`
      const h = document.querySelector('article[data-row-offset="10"] .markdown-content > h2');
      const r = document.createRange(); r.selectNodeContents(h);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(fullHeading?.markdown, "## My main concern with E");

    const partialHeading = await selectAndRead(`
      const h = document.querySelector('article[data-row-offset="10"] .markdown-content > h2');
      const r = document.createRange(); r.setStart(h.firstChild, 8); r.setEnd(h.firstChild, 15);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(partialHeading?.markdown, "concern");

    // 5. Line break (<br>) inside paragraph.
    const brPara = await selectAndRead(`
      const p = document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')[2];
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(brPara?.markdown, "First line\nSecond line after break");

    // 6. Table: full table, partial body rows (recovering thead headers!), and single cell (unwrapped).
    const fullTable = await selectAndRead(`
      const t = document.querySelector('article[data-row-offset="10"] .markdown-content table');
      const r = document.createRange(); r.selectNodeContents(t);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(
      fullTable?.markdown,
      [
        "| Information | Generator-generated method | Evaluator |",
        "| :--- | :---: | ---: |",
        "| Caller location | yes | no |",
        "| Pipe \\| test | alpha | beta |",
      ].join("\n"),
    );

    const bodyRowsOnly = await selectAndRead(`
      const rows = document.querySelectorAll('article[data-row-offset="10"] .markdown-content table tbody tr');
      const r = document.createRange(); r.setStartBefore(rows[0]); r.setEndAfter(rows[1]);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(
      bodyRowsOnly?.markdown,
      [
        "| Information | Generator-generated method | Evaluator |",
        "| :--- | :---: | ---: |",
        "| Caller location | yes | no |",
        "| Pipe \\| test | alpha | beta |",
      ].join("\n"),
    );

    const singleCell = await selectAndRead(`
      const td = document.querySelector('article[data-row-offset="10"] .markdown-content table tbody tr td');
      const r = document.createRange(); r.selectNodeContents(td);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(singleCell?.markdown, "Caller location");

    // 7. GitHub alert & plain blockquote.
    const alertQuote = await selectAndRead(`
      const q = document.querySelector('article[data-row-offset="10"] .markdown-content blockquote.markdown-alert');
      const r = document.createRange(); r.selectNodeContents(q);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(alertQuote?.markdown, "> [!WARNING]\n> Watch out for **nested** edge cases.");

    const plainQuote = await selectAndRead(`
      const q = document.querySelector('article[data-row-offset="10"] .markdown-content blockquote:not(.markdown-alert)');
      const r = document.createRange(); r.selectNodeContents(q);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(plainQuote?.markdown, "> Plain quote line 1\n> Plain quote line 2");

    // 8. Nested unordered list, ordered list with start="3", and task list.
    const ulNested = await selectAndRead(`
      const ul = document.querySelector('article[data-row-offset="10"] .markdown-content > ul:not(.markdown-task-list)');
      const r = document.createRange(); r.selectNodeContents(ul);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(ulNested?.markdown, "- First bullet\n  - Nested bullet\n- Second bullet");

    const olStart = await selectAndRead(`
      const ol = document.querySelector('article[data-row-offset="10"] .markdown-content > ol');
      const r = document.createRange(); r.selectNodeContents(ol);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(olStart?.markdown, "3. Third ordered item\n4. Fourth ordered item");

    const taskList = await selectAndRead(`
      const ul = document.querySelector('article[data-row-offset="10"] .markdown-content > ul.markdown-task-list');
      const r = document.createRange(); r.selectNodeContents(ul);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(taskList?.markdown, "- [ ] Open task item\n- [x] Done task item");

    // 9. Fenced code block (excluding Copy button), partial slice inside code block, and 4-backtick dynamic fence.
    const fullCode = await selectAndRead(`
      const pre = document.querySelector('article[data-row-offset="10"] .markdown-content > pre[data-language="csharp"]');
      const r = document.createRange(); r.selectNodeContents(pre);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(
      fullCode?.markdown,
      "```csharp\n[Assertion]\ninternal static AssertionFailure? IsInRange<T>(T target) {\n    return null;\n}\n```",
    );

    const partialCode = await selectAndRead(`
      const code = document.querySelector('article[data-row-offset="10"] .markdown-content > pre[data-language="csharp"] > code');
      const walker = document.createTreeWalker(code, NodeFilter.SHOW_TEXT);
      let first, last;
      for (let n = walker.nextNode(); n; n = walker.nextNode()) {
        if (!first && n.nodeValue.includes("AssertionFailure")) first = n;
        if (n.nodeValue.includes("return")) last = n;
      }
      const r = document.createRange(); r.setStart(first, 0); r.setEnd(last, last.nodeValue.length);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.ok(partialCode?.markdown.startsWith("```csharp\n"), partialCode?.markdown);
    assert.ok(partialCode?.markdown.includes("AssertionFailure"), partialCode?.markdown);
    assert.ok(partialCode?.markdown.endsWith("\n```"), partialCode?.markdown);

    const fenceWithTicks = await selectAndRead(`
      const pre = document.querySelector('article[data-row-offset="10"] .markdown-content > pre[data-language="markdown"]');
      const r = document.createRange(); r.selectNodeContents(pre);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(fenceWithTicks?.markdown, "````markdown\n```ts\nconst tick = 1;\n```\n````");

    // 10. Inline & display KaTeX math.
    const inlineMath = await selectAndRead(`
      const p = Array.from(document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')).find(el => el.textContent.includes("Inline formula"));
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(inlineMath?.markdown, "Inline formula $E = mc^2$ in text.");

    const displayMath = await selectAndRead(`
      const block = document.querySelector('article[data-row-offset="10"] .markdown-content .markdown-math-block');
      const r = document.createRange(); r.selectNodeContents(block);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(displayMath?.markdown, "$$\n\\sum_{i=1}^n i = \\frac{n(n+1)}{2}\n$$");

    // 11. Rendered Mermaid block recovers fenced source without tool chrome.
    const mermaid = await selectAndRead(`
      const block = document.querySelector('article[data-row-offset="10"] .markdown-rendered[data-fixture-mermaid] .markdown-diagram');
      const r = document.createRange(); r.selectNodeContents(block);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(mermaid?.markdown, "```mermaid\ngraph TD\n  A --> B\n```");

    // 12. Footnote reference and footnote note (excluding back-arrow button).
    const footnoteRef = await selectAndRead(`
      const p = Array.from(document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')).find(el => el.textContent.includes("Reference to note"));
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(footnoteRef?.markdown, "Reference to note[^1].");

    const footnoteNote = await selectAndRead(`
      const notes = document.querySelector('article[data-row-offset="10"] .markdown-content .markdown-footnotes');
      const r = document.createRange(); r.selectNodeContents(notes);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(footnoteNote?.markdown, "[^1]: Footnote body with **emphasis**.");

    // 13. Local image and fenced container.
    const localImg = await selectAndRead(`
      const p = document.querySelector('article[data-row-offset="10"] .markdown-content a[href="docs/arch.png"]').parentElement;
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(localImg?.markdown, "![Architecture diagram](docs/arch.png)");

    const container = await selectAndRead(`
      const c = document.querySelector('article[data-row-offset="10"] .markdown-content .markdown-container');
      const r = document.createRange(); r.selectNodeContents(c);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(container?.markdown, "::: tip Custom note\nInside container body.\n:::");

    // 14. Clamping from heading into body works; compact tool rows and cross-message selections return null.
    const clampedFromHeading = await selectAndRead(`
      const art = document.querySelector('article[data-row-offset="10"]');
      const heading = art.querySelector('.message-heading strong');
      const h2 = art.querySelector('.markdown-content > h2');
      const r = document.createRange(); r.setStart(heading.firstChild, 0); r.setEnd(h2.firstChild, 7);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(clampedFromHeading?.markdown, "## My main");

    const compactTool = await selectAndRead(`
      const p = document.querySelector('article.timeline-compact .markdown-content p');
      const r = document.createRange(); r.selectNodeContents(p);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(compactTool, null);

    const crossMessage = await selectAndRead(`
      const userP = document.querySelector('article[data-row-offset="5"] .markdown-content p');
      const asstH2 = document.querySelector('article[data-row-offset="10"] .markdown-content h2');
      const r = document.createRange(); r.setStart(userP.firstChild, 0); r.setEnd(asstH2.firstChild, 5);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
    `);
    assert.equal(crossMessage, null);

    // 15. Anchor round-trip accurately locates the exact selected range text.
    const anchorTrip = await page.value<{ original: string; rebuilt: string | null } | null>(`(() => {
      const strong = document.querySelector('article[data-row-offset="10"] .markdown-content > p strong');
      const r = document.createRange(); r.selectNodeContents(strong);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      return window.selectionCommentsFixture.roundTripAnchor("10");
    })()`);
    assert.equal(anchorTrip?.original, "both sides");
    assert.equal(anchorTrip?.rebuilt, "both sides");

    const recovery = await page.value<Record<string, string>>(`(() => {
      const content = document.querySelector('article[data-row-offset="10"] .markdown-content');
      const read = (a, b = a, start = 0, end = b.length ?? b.childNodes.length) => {
        const s = getSelection();
        s.setBaseAndExtent(a, start, b, end);
        return window.selectionCommentsFixture.markdownForSelection()?.markdown;
      };
      const extra = document.createElement('div');
      extra.innerHTML = '<p><strong><em>nested</em></strong> <code>a  b</code></p>'
        + '<ol reversed><li>three</li><li value="8">eight</li><li>seven</li></ol><p>after</p>'
        + '<blockquote><pre data-language="js"><button class="markdown-terminal">Paste</button><code>x()</code></pre></blockquote>';
      content.append(extra);
      const cells = content.querySelectorAll('tbody td');
      const pre = extra.querySelector('pre');
      const tasks = content.querySelectorAll('.markdown-task-item');
      const math = content.querySelector('.markdown-math .katex-html');
      const diagram = content.querySelector('[data-fixture-mermaid] .markdown-diagram');
      const refused = document.createElement('p');
      refused.className = 'markdown-diagram-refused';
      refused.textContent = 'Diagram not drawn';
      extra.append(refused);
      const result = {
        inline: read(extra.querySelector('p')),
        task: read(tasks[0].lastChild, tasks[1].lastChild),
        container: read(content.querySelector('.markdown-container p')),
        refusal: read(refused.firstChild),
        math: read(math, math.closest('p').lastChild),
        diagram: read(diagram, extra.querySelector('em').firstChild),
        reversed: read(extra.querySelectorAll('li')[2].firstChild, extra.querySelector('ol + p').firstChild),
        table: read(cells[1].firstChild, cells[4].firstChild, 1, 3),
        cell: read(cells[3].firstChild, cells[3].firstChild, 3, 8),
        code: read(pre.querySelector('code').firstChild),
        button: read(pre.querySelector('button').firstChild),
        footnote: read(content.querySelector('.markdown-footnote-note p')),
        nested: read(content.querySelector('ul li')),
      };
      const block = content.querySelector('[data-fixture-mermaid]');
      const source = block.querySelector('pre');
      source.hidden = false;
      block.querySelector('.markdown-diagram').hidden = true;
      source.dataset.language = "vega-lite";
      source.querySelector('code').textContent = 'abc def';
      result.source = read(source.querySelector('code').firstChild, source.querySelector('code').firstChild, 4);
      return result;
    })()`);
    assert.deepEqual(recovery, {
      inline: "***nested*** `a  b`",
      task: "- [ ] Open task item\n- [x] Done task item",
      container: "::: tip Custom note\nInside container body.\n:::",
      refusal: "",
      math: "$E = mc^2$ in text.",
      diagram: "```mermaid\ngraph TD\n  A --> B\n```\n\n***nested***",
      reversed: "7. seven\n\nafter",
      table: "| Information | Generator-generated method | Evaluator |\n| :--- | :---: | ---: |\n|  | es | no |\n| Pipe \\| test | alp |  |",
      cell: "e | t",
      code: "> ```js\n> x()\n> ```",
      button: "",
      footnote: "[^1]: Footnote body with **emphasis**.",
      nested: "- First bullet\n  - Nested bullet",
      source: "```vega-lite\ndef\n```",
    });

    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
