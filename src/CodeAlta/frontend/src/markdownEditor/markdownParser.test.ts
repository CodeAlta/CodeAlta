import assert from "node:assert/strict";
import test from "node:test";
import { Text } from "@codemirror/state";
import {
  extractMarkdownToc,
  findCodeFenceRanges,
  findColonContainers,
  findDisplayMathBlocks,
  findFootnoteRefsInLine,
  findFrontMatter,
  findInlineMathInLine,
  findSlideDirectiveLines,
  isHttpUrl,
  parseFencedCodeInfo,
  parseGfmAlertBlockquote,
  parseInlineImage,
  parseInlineLink,
  trimTrailingColonFenceFromTable,
} from "./markdownParser";

test("findFrontMatter detects valid YAML front matter and ignores horizontal rules", () => {
  const doc = Text.of([
    "---",
    "schema: codealta-design-system/v1",
    "title: \"Editorial\"",
    "defaultMode: light",
    "---",
    "",
    "# Heading",
  ]);
  const fm = findFrontMatter(doc);
  assert.ok(fm);
  assert.equal(fm.from, 0);
  assert.equal(fm.fieldCount, 3);
  assert.equal(fm.summary, "schema, title, defaultMode");

  const hrOnly = Text.of(["---", "", "# Not front matter"]);
  assert.equal(findFrontMatter(hrOnly), null);
});

test("findDisplayMathBlocks parses multi-line, single-line, bracket, and LaTeX environment display math while skipping code fences", () => {
  const doc = Text.of([
    "Intro",
    "$$",
    "\\int_0^1 x^2 dx = \\frac{1}{3}",
    "$$",
    "",
    "```tex",
    "$$",
    "not math",
    "$$",
    "```",
    "",
    "$$E = mc^2$$",
    "",
    "\\[",
    "\\nabla \\cdot E = \\frac{\\rho}{\\varepsilon_0}",
    "\\]",
    "",
    "\\begin{align}",
    "a &= b + c",
    "\\end{align}",
  ]);
  const fenceFrom = doc.line(6).from;
  const fenceTo = doc.line(10).to;
  const blocks = findDisplayMathBlocks(doc, [{ from: fenceFrom, to: fenceTo }]);
  assert.equal(blocks.length, 4);
  assert.equal(blocks[0]!.formula, "\\int_0^1 x^2 dx = \\frac{1}{3}");
  assert.equal(blocks[1]!.formula, "E = mc^2");
  assert.equal(blocks[2]!.formula, "\\nabla \\cdot E = \\frac{\\rho}{\\varepsilon_0}");
  assert.equal(blocks[2]!.open, "\\[");
  assert.equal(blocks[3]!.formula, "\\begin{align}\na &= b + c\n\\end{align}");
  assert.equal(blocks[3]!.open, "");
});

test("findInlineMathInLine distinguishes LaTeX formulas, parens, and chemistry from currency and escapes", () => {
  const line = "Cost is $5 or $10, escaped \\$x\\$, formula $O(n \\log n)$, paren \\(a + b\\), and \\ce{2H2 + O2 -> 2H2O}.";
  const spans = findInlineMathInLine(line, 100, []);
  assert.equal(spans.length, 3);
  assert.equal(spans[0]!.formula, "O(n \\log n)");
  assert.equal(spans[0]!.openLen, 1);
  assert.equal(spans[1]!.formula, "a + b");
  assert.equal(spans[1]!.openLen, 2);
  assert.equal(spans[2]!.formula, "\\ce{2H2 + O2 -> 2H2O}");
  assert.equal(spans[2]!.openLen, 0);
  assert.equal(spans[0]!.from, 100 + line.indexOf("$O("));
});

test("findFootnoteRefsInLine matches references but ignores definitions and links", () => {
  const line = "Text[^1] and [^note-2] but not [^def]: or [^lnk](https://a.test)";
  const refs = findFootnoteRefsInLine(line, 0, []);
  assert.deepEqual(refs.map(r => r.id), ["1", "note-2"]);
});

test("parseGfmAlertBlockquote parses all 5 GitHub alert kinds", () => {
  const alert = parseGfmAlertBlockquote("> [!WARNING]\n> Watch out for **drift**.\n> Second line.");
  assert.ok(alert);
  assert.equal(alert.kind, "warning");
  assert.equal(alert.label, "Warning");
  assert.equal(alert.bodyMarkdown, "Watch out for **drift**.\nSecond line.");

  assert.equal(parseGfmAlertBlockquote("> Normal quote"), null);
});

test("parseFencedCodeInfo extracts language, body, and closed state", () => {
  const doc = Text.of([
    "```mermaid title=flow",
    "flowchart LR",
    "  A --> B",
    "```",
  ]);
  const info = parseFencedCodeInfo(doc, 0, doc.length);
  assert.equal(info.language, "mermaid");
  assert.equal(info.closed, true);
  assert.equal(info.code, "flowchart LR\n  A --> B");
});

test("parseInlineLink extracts label range, destination URL, and optional title", () => {
  const doc = Text.of(["See [CodeAlta [docs]](https://codealta.io \"Official site\") now."]);
  const start = doc.sliceString(0).indexOf("[");
  const end = doc.sliceString(0).indexOf(")") + 1;
  const link = parseInlineLink(doc, start, end);
  assert.ok(link);
  assert.equal(doc.sliceString(link.labelFrom, link.labelTo), "CodeAlta [docs]");
  assert.equal(link.url, "https://codealta.io");
  assert.equal(link.title, "Official site");
});

test("isHttpUrl accepts clean HTTP(S) URLs and rejects spaces/schemes", () => {
  assert.equal(isHttpUrl("https://codealta.io/docs"), true);
  assert.equal(isHttpUrl("http://localhost:3000"), true);
  assert.equal(isHttpUrl("javascript:alert(1)"), false);
  assert.equal(isHttpUrl("not a url"), false);
});

test("findColonContainers parses nested containers and trimTrailingColonFenceFromTable strips closing colons", () => {
  const doc = Text.of([
    ":::: slot {name=media}",
    "::: chart {#bench-chart type=column title=\"Tasks resolved\"}",
    "| Model | CodeAlta |",
    "| --- | --- |",
    "| Opus | 50 |",
    ":::",
    "::::",
  ]);
  const containers = findColonContainers(doc, []);
  assert.equal(containers.filter(c => c.role === "open").length, 2);
  assert.equal(containers.filter(c => c.role === "close").length, 2);
  assert.equal(containers[0]!.kind, "slot");
  assert.equal(containers[0]!.label, "media");
  assert.equal(containers[1]!.depth, 2);
  assert.equal(containers[1]!.kind, "chart");
  assert.ok(containers[1]!.label.includes("column"));

  const tableFrom = doc.line(3).from;
  const greedyTo = doc.line(7).to;
  const trimmed = trimTrailingColonFenceFromTable(doc, tableFrom, greedyTo);
  assert.equal(trimmed.raw, "| Model | CodeAlta |\n| --- | --- |\n| Opus | 50 |");
});

test("findSlideDirectiveLines and extractMarkdownToc parse Slides decks and regular Markdown headings", () => {
  const slidesMd = [
    "---",
    "slides: 1",
    "title: Keynote",
    "---",
    "",
    "<!-- slide id=\"intro\" layout=\"hero\" section=\"Opening\" -->",
    "# Your agents.<br><span class=\"grad\">One workspace.</span>",
    "",
    "::: notes",
    "Welcome notes.",
    ":::",
    "",
    "---",
    "",
    "<!-- slide id=\"thesis\" layout=\"statement\" section=\"Opening\" -->",
    "> Not another chat box.",
  ].join("\n");

  const doc = Text.of(slidesMd.split("\n"));
  const directives = findSlideDirectiveLines(doc, []);
  assert.equal(directives.length, 2);
  assert.equal(directives[0]!.slideId, "intro");
  assert.equal(directives[0]!.layout, "hero");
  assert.equal(directives[0]!.section, "Opening");

  const slidesToc = extractMarkdownToc(slidesMd);
  assert.equal(slidesToc.isSlidesDeck, true);
  assert.equal(slidesToc.items.length, 2);
  assert.equal(slidesToc.items[0]!.kind, "slide");
  if (slidesToc.items[0]!.kind === "slide") {
    assert.equal(slidesToc.items[0]!.title, "Your agents. One workspace.");
    assert.equal(slidesToc.items[0]!.hasNotes, true);
  }
  if (slidesToc.items[1]!.kind === "slide") {
    assert.equal(slidesToc.items[1]!.title, "Not another chat box.");
  }

  const regularMd = "# Intro\n\n## Details\n\n```md\n# Not a heading\n```\n\n### Deep Dive\n";
  const mdToc = extractMarkdownToc(regularMd);
  assert.equal(mdToc.isSlidesDeck, false);
  assert.deepEqual(mdToc.items.map(i => (i.kind === "heading" ? `${i.level}:${i.title}@${i.line}` : "")), [
    "1:Intro@1",
    "2:Details@3",
    "3:Deep Dive@9",
  ]);

  // Real compiler include directive (`<!-- include src="slides/intro.md" -->`) is recognized in both directives & TOC,
  // while directives inside fenced code blocks are ignored by whole-document code-fence exclusion.
  const incDeck = [
    "---",
    "slides: 1",
    "---",
    "",
    "```md",
    '<!-- slide id="fake-inside-code" -->',
    "::: notes",
    "not a real container",
    "```",
    "",
    '<!-- include src="slides/intro.md" -->',
    "",
    "---",
    "",
    '<!-- slide id="real-slide" -->',
    "# Real Slide",
  ].join("\n");
  const incDoc = Text.of(incDeck.split("\n"));
  const fenceExcl = findCodeFenceRanges(incDoc);
  assert.equal(fenceExcl.length, 1);
  const incDirs = findSlideDirectiveLines(incDoc, fenceExcl);
  assert.equal(incDirs.length, 2);
  assert.equal(incDirs[0]!.kind, "include");
  assert.equal(incDirs[0]!.includePath, "slides/intro.md");
  assert.equal(incDirs[1]!.kind, "slide");
  assert.equal(incDirs[1]!.slideNumber, 2);
  assert.equal(incDirs[1]!.slideId, "real-slide");

  const incToc = extractMarkdownToc(incDeck);
  assert.equal(incToc.isSlidesDeck, true);
  assert.equal(incToc.items.length, 2);
  assert.equal(incToc.items[0]!.kind === "slide" ? incToc.items[0]!.slideId : "", "intro");
  assert.equal(incToc.items[1]!.kind === "slide" ? incToc.items[1]!.slideId : "", "real-slide");
});

test("parseInlineImage parses titles, angle-bracket paths, nested brackets, and trailing slide attributes", () => {
  const line1 = '![CodeAlta Desktop](assets/split-three.webp){.shot .tall}';
  const doc1 = Text.of([line1]);
  const parsed1 = parseInlineImage(doc1, 0, line1.indexOf("{"));
  assert.ok(parsed1);
  assert.equal(parsed1.alt, "CodeAlta Desktop");
  assert.equal(parsed1.url, "assets/split-three.webp");
  assert.equal(parsed1.attrText, "{.shot .tall}");
  assert.equal(parsed1.fullTo, line1.length);

  const line2 = 'See ![Diagram [v2]](<assets/my chart.png> "Overview") here.';
  const doc2 = Text.of([line2]);
  const start2 = line2.indexOf("![");
  const end2 = line2.indexOf(")") + 1;
  const parsed2 = parseInlineImage(doc2, start2, end2);
  assert.ok(parsed2);
  assert.equal(parsed2.alt, "Diagram [v2]");
  assert.equal(parsed2.url, "assets/my chart.png");
  assert.equal(parsed2.title, "Overview");
  assert.equal(parsed2.attrText, null);
  assert.equal(parsed2.fullTo, end2);
});
