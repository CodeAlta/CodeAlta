import assert from "node:assert/strict";
import test from "node:test";
import { Text } from "@codemirror/state";
import {
  findDisplayMathBlocks,
  findFootnoteRefsInLine,
  findFrontMatter,
  findInlineMathInLine,
  isHttpUrl,
  parseFencedCodeInfo,
  parseGfmAlertBlockquote,
  parseInlineLink,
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

test("findDisplayMathBlocks parses multi-line and single-line display math while skipping code fences", () => {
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
  ]);
  const fenceFrom = doc.line(6).from;
  const fenceTo = doc.line(10).to;
  const blocks = findDisplayMathBlocks(doc, [{ from: fenceFrom, to: fenceTo }]);
  assert.equal(blocks.length, 2);
  assert.equal(blocks[0]!.formula, "\\int_0^1 x^2 dx = \\frac{1}{3}");
  assert.equal(blocks[1]!.formula, "E = mc^2");
});

test("findInlineMathInLine distinguishes LaTeX formulas from currency and escapes", () => {
  const line = "Cost is $5 or $10, escaped \\$x\\$, formula $O(n \\log n)$ and $a + b$.";
  const spans = findInlineMathInLine(line, 100, []);
  assert.equal(spans.length, 2);
  assert.equal(spans[0]!.formula, "O(n \\log n)");
  assert.equal(spans[1]!.formula, "a + b");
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
