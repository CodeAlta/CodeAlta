import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { ctrl, openReviewPage, shift, type Point } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;

// Reviews in the code editor: drafts stay with their file across tabs (#498), and folding arrows in the gutter
// collapse and expand code without opening a comment composer (#591).
test("reviews in the code editor keep drafts per file and leave gutter folding to Monaco", { skip: !edge, timeout: testLimit(180_000) }, async t => {
  const page = await openReviewPage(new URL("./editorReview.mount.tsx", import.meta.url),
    `!!window.editorReviewFixture && !!document.querySelector(".editor-markdown .markdown-content [data-source-lines]")`, new URL("../demo-api.ts", import.meta.url));
  const { evaluate, value, until, frames, mouse, click, clickOn, key, type } = page;
  const f = "editorReviewFixture";
  try {
    const add = `document.querySelector(".editor-markdown .review-block-gutter .review-block-add")`;
    const written = (boxes: string) => `JSON.stringify([...document.querySelectorAll("${boxes}")].map(box => [box.getAttribute("aria-label"), box.value]))`;
    // The editors of new comments: after the blocks of the preview, and under the lines of the text.
    const onBlocks = written(".editor-markdown .review-block-host .review-editor textarea"), onLines = written(".review-zone .review-editor textarea");
    const are = (shown: string, ...editors: [string, string][]) => until(`${shown} === ${JSON.stringify(JSON.stringify(editors))}`, shown);
    const active = `[document.activeElement?.tagName, document.activeElement?.getAttribute("aria-label")]`;
    const inside = (element: string) => value<Point>(`(box => ({ x: Math.round(box.left + 20), y: Math.round(box.top + Math.min(box.height / 2, 8)) }))((${element}).getBoundingClientRect())`);
    const block = (lines: string) => `${f}.block("${lines}")`;
    // Hovers a block and waits for its + at its top.
    const hover = async (lines: string) => {
      await mouse("mouseMoved", { x: 1150, y: 1080 });
      await until(`!${add}`);
      await mouse("mouseMoved", await inside(block(lines)));
      await until(`!!${add} && Math.abs(${add}.getBoundingClientRect().top - ${block(lines)}.getBoundingClientRect().top) <= 1`,
        `[${add}?.getBoundingClientRect().top, ${block(lines)}?.getBoundingClientRect().top]`);
    };
    const previewOf = (name: string) => `document.querySelector(".editor-markdown .markdown-content h1")?.textContent === "Page ${name}"`;
    const tabOf = (file: string) => `[...document.querySelectorAll(".editor-tab")].find(tab => tab.textContent.includes("${file}"))`;

    await t.test("a comment being written stays with its file while another file is shown", async () => {
      // A comment on the first paragraph of a.md, left unfinished.
      await until(previewOf("A"));
      await hover("3-3");
      await click(await inside(add));
      await are(onBlocks, ["Comment on line 3 of a.md", ""]);
      await until(`document.activeElement?.getAttribute("aria-label") === "Comment on line 3 of a.md"`, active);
      await type("About A");

      // The other file: its preview has no editor of a comment, and a comment on the same block of it starts empty.
      await evaluate(`${f}.open("docs/b.md", "preview")`);
      await until(previewOf("B"), `document.querySelector(".editor-markdown")?.textContent`, testLimit(10_000));
      await frames();
      await are(onBlocks);
      await hover("3-3");
      await click(await inside(add));
      await are(onBlocks, ["Comment on line 3 of b.md", ""]);
      await until(`document.activeElement?.getAttribute("aria-label") === "Comment on line 3 of b.md"`, active);
      await type("About B");

      // Back: the comment is after its block with what was written, and a Shift-click extends it with its text.
      await clickOn(tabOf("a.md"));
      await until(previewOf("A"), `document.querySelector(".editor-markdown")?.textContent`, testLimit(10_000));
      await are(onBlocks, ["Comment on line 3 of a.md", "About A"]);
      assert.equal(await value(`${block("3-3")}.nextElementSibling.querySelector(".review-editor") !== null`), true);
      await clickOn(`document.querySelector(".editor-markdown .review-block-host .review-editor textarea")`);
      await until(`document.activeElement?.getAttribute("aria-label") === "Comment on line 3 of a.md"`, active);
      await hover("5-5");
      await click(await inside(add), shift);
      await are(onBlocks, ["Comment on lines 3 to 5 of a.md", "About A"]);

      // The text of the file shows the same comment under its lines, where it is written.
      await clickOn(`document.querySelector('.editor-mode button[aria-label="Text"]')`);
      await are(onLines, ["Comment on lines 3 to 5 of a.md", "About A"]);
      // Drawn under its lines once the editor has the text of the file.
      await until(`!!document.querySelector(".review-zone .review-editor textarea")?.offsetParent`, `document.querySelector(".review-zone")?.isConnected`, testLimit(10_000));
      await frames();
      await clickOn(`document.querySelector(".review-zone .review-editor textarea")`);
      await until(`document.activeElement?.getAttribute("aria-label") === "Comment on lines 3 to 5 of a.md"`, active);
      await key("Enter", ctrl);
      await until(`${f}.server.threads.length === 1`);
      assert.deepEqual(await value(`${f}.server.threads.map(thread => [thread.path, thread.startLine, thread.endLine, thread.body])`), [["docs/a.md", 3, 5, "About A"]]);
      await are(onLines);

      // The other file still has the comment written for it.
      await evaluate(`${f}.open("docs/b.md", "preview")`);
      await until(previewOf("B"), `document.querySelector(".editor-markdown")?.textContent`, testLimit(10_000));
      await are(onBlocks, ["Comment on line 3 of b.md", "About B"]);
    });

    await t.test("clicking the fold arrow collapses and expands code without opening a comment composer", async () => {
      await evaluate(`${f}.open("src/sample.ts", "source")`);
      const foldExpanded = `document.querySelector(".editor-surface .cldr.codicon-folding-expanded")`;
      const foldCollapsed = `document.querySelector(".editor-surface .cldr.codicon-folding-collapsed")`;
      const viewText = `(document.querySelector(".editor-surface .view-lines")?.textContent ?? "").replace(/\\u00a0/gu, " ")`;
      const center = (element: string) => value<Point>(`(box => ({ x: Math.round(box.left + box.width / 2), y: Math.round(box.top + box.height / 2) }))((${element}).getBoundingClientRect())`);
      await until(`(${viewText}).includes("const first = 1;") && !!${foldExpanded}`, viewText, testLimit(10_000));
      await frames();

      // Hovering and clicking the fold arrow collapses the function without showing + or opening a comment editor.
      const foldPoint = await center(foldExpanded);
      await mouse("mouseMoved", foldPoint);
      await frames();
      assert.equal(await value(`!!document.querySelector(".editor-surface .review-glyph-add")`), false);
      await click(foldPoint);
      await until(`!!${foldCollapsed} && !(${viewText}).includes("const first = 1;")`, `[!!${foldCollapsed}, ${viewText}, ${onLines}]`, testLimit(5_000));
      await are(onLines);

      // Clicking the collapsed fold arrow expands the function again without opening a comment editor.
      await click(await center(foldCollapsed));
      await until(`!!${foldExpanded} && (${viewText}).includes("const first = 1;")`, `[!!${foldExpanded}, ${viewText}, ${onLines}]`, testLimit(5_000));
      await are(onLines);

      // Hovering and clicking the glyph margin to the left of the line number still opens the comment composer.
      const glyphPoint = await value<Point>(`(() => {
        const margin = document.querySelector(".editor-surface .margin-view-overlays").getBoundingClientRect();
        const lineNumber = document.querySelector(".editor-surface .line-numbers").getBoundingClientRect();
        const fold = (${foldExpanded}).getBoundingClientRect();
        return { x: Math.round((margin.left + lineNumber.left) / 2), y: Math.round(fold.top + fold.height / 2) };
      })()`);
      await mouse("mouseMoved", glyphPoint);
      await until(`!!document.querySelector(".editor-surface .review-glyph-add")`);
      await click(glyphPoint);
      await are(onLines, ["Comment on line 1 of sample.ts", ""]);
    });

    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
