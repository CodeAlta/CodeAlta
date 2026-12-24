import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

const options = { entry: "../userMessageMarkdown.mount.tsx", fixture: "userMarkdown", width: 900, height: 650 } as const;
// Exactly the unfenced inputs from #713.
const generic = "Show me IApiRequest<T>";
const markup = "What about\n<ViewModelScope Model=@ViewModel>\n  <EditForm Model=@ViewModel.Model/>\n</ViewModelScope>";
const normalized = (text: string) => text.replace(/\r\n/g, "\n").replace(/\n[ \t]+/g, "\n").trim();

test("user markup survives streaming, completion, history, Details and Copy without changing source", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    for (const source of [generic, markup]) {
      const parts = await page.evaluate<{ prefix: string; text: string; source: string; markdown: string; copy: string }[]>(
        `userMarkdown.stream(${JSON.stringify(source)})`);
      for (const part of parts) {
        assert.equal(normalized(part.text), normalized(part.prefix), `streamed prefix: ${part.prefix}`);
        assert.equal(part.source, part.prefix);
        assert.equal(part.markdown, part.prefix);
        assert.equal(part.copy, part.prefix);
      }
      for (const phase of ["complete", "history"]) {
        const shown = await page.evaluate<{ text: string; source: string; markdown: string; copy: string }>(
          `userMarkdown.show(${JSON.stringify(source)}, ${JSON.stringify(phase)})`);
        assert.equal(normalized(shown.text), normalized(source), phase);
        assert.equal(shown.source, source);
        assert.equal(shown.markdown, source);
        assert.equal(shown.copy, source);
        assert.equal(await page.evaluate("document.querySelectorAll('.markdown-content t, .markdown-content viewmodelscope, .markdown-content editform').length"), 0);
        const before = await page.evaluate<number>("userMarkdown.copies.length");
        await page.click(".copy-markdown");
        await page.until(`userMarkdown.copies.length === ${before + 1}`, "the original message is copied");
        assert.equal(await page.evaluate("userMarkdown.copies.at(-1)"), source);
      }
    }

    await page.evaluate(`userMarkdown.details(${JSON.stringify(markup)})`);
    const details = await page.evaluate<string[]>("Array.from(document.querySelectorAll('dialog .markdown-content'), e => e.textContent)");
    assert.deepEqual(details.map(normalized), [normalized(markup), `Detail\n${normalized(markup)}`]);
    assert.equal(await page.evaluate("document.querySelectorAll('dialog viewmodelscope, dialog editform').length"), 0);
  }, options);
});

test("literal user HTML retains Markdown and leaves other message renderers unchanged", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    const html = '<b>literal</b>\n<details><summary>More</summary>body</details>\n<script>literal</script>\n'
      + '<img src="local.png">\n<!-- slide id="example" -->';
    await page.evaluate(`userMarkdown.show(${JSON.stringify(html)})`);
    assert.equal(normalized(await page.evaluate<string>("document.querySelector('.markdown-content').textContent")), normalized(html));
    assert.equal(await page.evaluate("document.querySelectorAll('.markdown-content b, .markdown-content details, .markdown-content script, .markdown-content img, .markdown-content [data-container]').length"), 0);

    // Same component and source, different categories: a cached user render must not leak into other renderers or back.
    for (const category of ["assistant", "tool", "plugin", "user", "assistant"]) {
      await page.evaluate(`userMarkdown.show("<b>literal</b>", "history", ${JSON.stringify(category)})`);
      assert.equal(await page.evaluate("document.querySelectorAll('.markdown-content b').length"), category === "user" ? 0 : 1, category);
    }
    await page.evaluate('userMarkdown.delegated("<b>literal</b>")');
    assert.equal(await page.evaluate("document.querySelectorAll('.markdown-content b').length"), 1, "an agent message retains its rendering");

    const source = "# Heading\n\n**bold** and *emphasis* with `IApiRequest<T>`\nnext line\n\n- item\n\n"
      + "[link](https://example.invalid/) <https://example.invalid/>\n\n"
      + "```razor\r\n<ViewModelScope Model=@ViewModel>\r\n  <EditForm Model=@ViewModel.Model/>\r\n</ViewModelScope>\r\n```\n\n"
      + "| A | B |\n| - | - |\n| one | two |\n\n~~removed~~";
    await page.evaluate(`userMarkdown.show(${JSON.stringify(source)})`);
    const rendered = await page.evaluate("document.querySelector('.markdown-content').innerHTML");
    const before = await page.evaluate<number>("userMarkdown.copies.length");
    await page.click(".copy-markdown");
    await page.until(`userMarkdown.copies.length === ${before + 1}`, "the Markdown source is copied");
    assert.equal(await page.evaluate("userMarkdown.copies.at(-1)"), source, "including CRLF in the fence");
    await page.evaluate(`userMarkdown.show(${JSON.stringify(source)}, "history", "assistant")`);
    assert.equal(await page.evaluate("document.querySelector('.markdown-content').innerHTML"), rendered);

    const review = `# Review of your changes: comments\nRound 1 · 1 comment\n\n${markup}`;
    await page.evaluate(`userMarkdown.show(${JSON.stringify(review)})`);
    await page.click(".review-prompt-head");
    assert.ok(normalized(await page.evaluate<string>("document.querySelector('.review-prompt-body').textContent")).includes(normalized(markup)));
    assert.equal(await page.evaluate("document.querySelectorAll('.review-prompt-body viewmodelscope, .review-prompt-body editform').length"), 0);
  }, options);
});
