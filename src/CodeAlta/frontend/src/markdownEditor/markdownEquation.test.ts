import assert from "node:assert/strict";
import test from "node:test";
import { EditorSelection, EditorState, type TransactionSpec } from "@codemirror/state";
import type { EditorView } from "@codemirror/view";
import { getActiveFormattingState } from "./markdownCommands";
import {
  applyMarkdownEquation,
  findMarkdownMathAt,
  formatMarkdownEquation,
} from "./markdownEquation";
import { createMarkdownLanguage, isRangeActive } from "./markdownParser";

function createHarness(doc: string, anchor: number, head = anchor) {
  let state = EditorState.create({
    doc,
    selection: EditorSelection.single(anchor, head),
    extensions: [createMarkdownLanguage()],
  });
  const view = {
    get state() { return state; },
    dispatch(spec: TransactionSpec) {
      state = state.update(spec).state;
    },
  } as unknown as EditorView;
  return {
    view,
    get doc() { return state.doc.toString(); },
    get state() { return state; },
    get head() { return state.selection.main.head; },
  };
}

test("findMarkdownMathAt detects inline, display, bracket, chemistry, environment, and fenced math", () => {
  const doc = [
    "---",
    "title: $not_math$",
    "---",
    "",
    "Inline $x^2$, paren \\(a+b\\), gh $`c^2`$, chem \\ce{H2O}, code `$skip$`.",
    "",
    "$$",
    "a^2 + b^2 = c^2",
    "$$",
    "",
    "\\[",
    "E = mc^2",
    "\\]",
    "",
    "\\begin{align}",
    "x &= 1",
    "\\end{align}",
    "",
    "```math",
    "\\int_0^1 x\\,dx",
    "```",
    "",
    "```ts",
    "const price = \"$x^2$\";",
    "```",
  ].join("\n");

  const h = createHarness(doc, 0);

  // Skips YAML front matter
  assert.equal(findMarkdownMathAt(h.state, doc.indexOf("$not_math$") + 2), null);

  // Inline $...$
  const dollar = findMarkdownMathAt(h.state, doc.indexOf("$x^2$") + 2);
  assert.ok(dollar);
  assert.equal(dollar.tex, "x^2");
  assert.equal(dollar.display, false);

  // Inline \(...\)
  const paren = findMarkdownMathAt(h.state, doc.indexOf("\\(a+b\\)") + 3);
  assert.ok(paren);
  assert.equal(paren.tex, "a+b");
  assert.equal(paren.display, false);

  // GitHub inline $`...`$
  const gh = findMarkdownMathAt(h.state, doc.indexOf("$`c^2`$") + 3);
  assert.ok(gh);
  assert.equal(gh.tex, "c^2");
  assert.equal(gh.display, false);

  // Bare chemistry \ce{H2O}
  const chem = findMarkdownMathAt(h.state, doc.indexOf("\\ce{H2O}") + 4);
  assert.ok(chem);
  assert.equal(chem.tex, "\\ce{H2O}");
  assert.equal(chem.display, false);

  // Regular inline code is skipped
  assert.equal(findMarkdownMathAt(h.state, doc.indexOf("`$skip$`") + 3), null);

  // Display $$...$$
  const disp = findMarkdownMathAt(h.state, doc.indexOf("a^2 + b^2"));
  assert.ok(disp);
  assert.equal(disp.tex.trim(), "a^2 + b^2 = c^2");
  assert.equal(disp.display, true);

  // Display \[...\]
  const bracket = findMarkdownMathAt(h.state, doc.indexOf("E = mc^2"));
  assert.ok(bracket);
  assert.equal(bracket.tex.trim(), "E = mc^2");
  assert.equal(bracket.display, true);

  // Display \begin{align}...\end{align}
  const env = findMarkdownMathAt(h.state, doc.indexOf("x &= 1"));
  assert.ok(env);
  assert.equal(env.display, true);
  assert.ok(env.tex.includes("\\begin{align}"));

  // Fenced ```math block
  const fenced = findMarkdownMathAt(h.state, doc.indexOf("\\int_0^1"));
  assert.ok(fenced);
  assert.equal(fenced.display, true);
  assert.equal(fenced.tex, "\\int_0^1 x\\,dx");
  assert.equal(fenced.fence?.openLine, "```math");
  assert.equal(fenced.fence?.closeLine, "```");

  // Non-math fenced code block is skipped
  assert.equal(findMarkdownMathAt(h.state, doc.indexOf("$x^2$", doc.indexOf("```ts")) + 2), null);
});

test("findMarkdownMathAt clamps unclosed display math to its paragraph", () => {
  const doc = "$$\nx^2 + y\n\nLater paragraph prose.";
  const h = createHarness(doc, 0);

  const inside = findMarkdownMathAt(h.state, doc.indexOf("x^2"));
  assert.ok(inside);
  assert.equal(inside.tex.trim(), "x^2 + y");
  assert.equal(inside.to, doc.indexOf("\n\n"));

  const later = findMarkdownMathAt(h.state, doc.indexOf("Later"));
  assert.equal(later, null);
});

test("formatMarkdownEquation preserves fenced math blocks in display mode and converts to inline when toggled", () => {
  const doc = "```math\na + b\n```\n";
  const h = createHarness(doc, 10);
  const target = findMarkdownMathAt(h.state, 10);
  assert.ok(target?.fence);

  assert.equal(
    formatMarkdownEquation({ tex: "x^2 + y^2", display: true }, target, "", "\n"),
    "```math\nx^2 + y^2\n```",
  );
  assert.equal(
    formatMarkdownEquation({ tex: "x^2 + y^2", display: false }, target, "", "\n"),
    "$x^2 + y^2$",
  );
});

test("applyMarkdownEquation writes back inline and display equations and places caret cleanly", () => {
  // Replace inline $x^2$ -> caret stays right after closing $
  const hInline = createHarness("Area $x^2$ here", 7);
  const inlineTarget = findMarkdownMathAt(hInline.state, 7)!;
  assert.equal(getActiveFormattingState(hInline.state).inMath, true);
  applyMarkdownEquation(hInline.view, { tex: "\\pi r^2", display: false }, inlineTarget.from, inlineTarget.to, inlineTarget);
  assert.equal(hInline.doc, "Area $\\pi r^2$ here");
  assert.equal(hInline.head, "Area $\\pi r^2$".length);

  // Replace display $$...$$ followed by newline -> caret moves to next line so block renders visually right away
  const hDisp = createHarness("Intro\n\n$$\na^2\n$$\n\nOutro", 11);
  const dispTarget = findMarkdownMathAt(hDisp.state, 11)!;
  applyMarkdownEquation(hDisp.view, { tex: "b^2 + c^2", display: true }, dispTarget.from, dispTarget.to, dispTarget);
  assert.equal(hDisp.doc, "Intro\n\n$$\nb^2 + c^2\n$$\n\nOutro");
  const blockEnd = hDisp.doc.indexOf("$$", 10) + 2;
  assert.equal(isRangeActive(hDisp.state.selection, dispTarget.from, blockEnd), false);

  // Insert brand-new display equation at EOF -> adds trailing newline and moves caret onto it
  const hNew = createHarness("Heading\n\n", 9);
  applyMarkdownEquation(hNew.view, { tex: "E = mc^2", display: true }, 9, 9, null);
  assert.equal(hNew.doc, "Heading\n\n$$\nE = mc^2\n$$\n");
  assert.equal(hNew.head, hNew.doc.length);
  assert.equal(isRangeActive(hNew.state.selection, 9, hNew.doc.length - 1), false);
});
