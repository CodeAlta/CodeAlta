import assert from "node:assert/strict";
import test from "node:test";
import { EditorSelection, EditorState, type TransactionSpec } from "@codemirror/state";
import type { Command, EditorView } from "@codemirror/view";
import {
  getActiveFormattingState,
  insertCodeBlock,
  insertLink,
  insertTableMarkdown,
  setHeadingLevel,
  smartEnterCommand,
  smartShiftTabCommand,
  smartTabCommand,
  toggleBlockquote,
  toggleInlineWrap,
  toggleListType,
  tryAutoCloseFence,
  tryPasteUrlAsLink,
} from "./markdownCommands";
import { createMarkdownLanguage } from "./markdownParser";

function createHarness(doc: string, anchor: number, head = anchor) {
  let state = EditorState.create({
    doc,
    selection: EditorSelection.single(anchor, head),
    extensions: [createMarkdownLanguage()],
  });
  const fakeView = {
    get state() { return state; },
    dispatch(spec: TransactionSpec) {
      state = state.update(spec).state;
    },
  } as unknown as EditorView;
  return {
    view: fakeView,
    get doc() { return state.doc.toString(); },
    get state() { return state; },
    get head() { return state.selection.main.head; },
    get selection() { return state.selection.main; },
    run(cmd: Command) { return cmd(fakeView); },
  };
}

test("toggleInlineWrap wraps and unwraps selections and words cleanly", () => {
  const h = createHarness("hello world", 0, 5);
  h.run(toggleInlineWrap("**"));
  assert.equal(h.doc, "**hello** world");
  assert.equal(h.doc.slice(h.selection.from, h.selection.to), "hello");

  // Running again unwraps
  h.run(toggleInlineWrap("**"));
  assert.equal(h.doc, "hello world");

  // Inline code on caret inside a word
  const h2 = createHarness("hello world", 2);
  h2.run(toggleInlineWrap("`"));
  assert.equal(h2.doc, "`hello` world");
});

test("setHeadingLevel sets, changes, and toggles ATX headings", () => {
  const h = createHarness("Accessibility", 4);
  h.run(setHeadingLevel(1));
  assert.equal(h.doc, "# Accessibility");
  assert.equal(getActiveFormattingState(h.state).headingLevel, 1);

  h.run(setHeadingLevel(2));
  assert.equal(h.doc, "## Accessibility");
  assert.equal(getActiveFormattingState(h.state).headingLevel, 2);

  // Clicking same heading level toggles back to paragraph
  h.run(setHeadingLevel(2));
  assert.equal(h.doc, "Accessibility");
  assert.equal(getActiveFormattingState(h.state).headingLevel, 0);
});

test("toggleListType switches between bullet, ordered, task, and plain text", () => {
  const h = createHarness("First\nSecond", 0, 12);
  h.run(toggleListType("bullet"));
  assert.equal(h.doc, "- First\n- Second");

  h.run(toggleListType("task"));
  assert.equal(h.doc, "- [ ] First\n- [ ] Second");

  h.run(toggleListType("ordered"));
  assert.equal(h.doc, "1. First\n2. Second");

  h.run(toggleListType("ordered"));
  assert.equal(h.doc, "First\nSecond");
});

test("toggleBlockquote adds and removes > prefixes", () => {
  const h = createHarness("Line 1\nLine 2", 0, 13);
  h.run(toggleBlockquote());
  assert.equal(h.doc, "> Line 1\n> Line 2");
  h.run(toggleBlockquote());
  assert.equal(h.doc, "Line 1\nLine 2");
});

test("smartEnterCommand continues lists, increments ordered lists, and exits empty items", () => {
  const hBullet = createHarness("- item", 6);
  assert.equal(hBullet.run(smartEnterCommand), true);
  assert.equal(hBullet.doc, "- item\n- ");
  // Empty bullet item exits list on second Enter
  assert.equal(hBullet.run(smartEnterCommand), true);
  assert.equal(hBullet.doc, "- item\n");

  const hTask = createHarness("- [x] done", 10);
  assert.equal(hTask.run(smartEnterCommand), true);
  assert.equal(hTask.doc, "- [x] done\n- [ ] ");

  const hOrdered = createHarness("1. first", 8);
  assert.equal(hOrdered.run(smartEnterCommand), true);
  assert.equal(hOrdered.doc, "1. first\n2. ");
});

test("smartTabCommand and smartShiftTabCommand indent and outdent lists", () => {
  const h = createHarness("- item", 4);
  h.run(smartTabCommand);
  assert.equal(h.doc, "  - item");
  h.run(smartShiftTabCommand);
  assert.equal(h.doc, "- item");
});

test("insertLink and tryPasteUrlAsLink create Markdown links cleanly", () => {
  const h = createHarness("Read docs here", 5, 9);
  assert.equal(tryPasteUrlAsLink(h.view, "https://codealta.io"), true);
  assert.equal(h.doc, "Read [docs](https://codealta.io) here");

  const h2 = createHarness("Click here", 6, 10);
  h2.run(insertLink("https://example.com"));
  assert.equal(h2.doc, "Click [here](https://example.com)");
});

test("tryAutoCloseFence closes new triple backtick fences and keeps cursor on opener", () => {
  const h = createHarness("``", 2);
  assert.equal(tryAutoCloseFence(h.view, 2, 2, "`"), true);
  assert.equal(h.doc, "```\n\n```");
  assert.equal(h.head, 3);
});

test("insertTableMarkdown and insertCodeBlock emit valid GFM blocks", () => {
  const h = createHarness("", 0);
  h.run(insertTableMarkdown(2, 3));
  assert.ok(h.doc.includes("| Column 1 | Column 2 | Column 3 |"));
  assert.ok(h.doc.includes("| --- | --- | --- |"));

  const hCode = createHarness("", 0);
  hCode.run(insertCodeBlock("ts", "const x = 1;"));
  assert.equal(hCode.doc, "```ts\nconst x = 1;\n```\n");
});

test("readOnly state blocks all mutating commands cleanly", () => {
  let state = EditorState.create({
    doc: "hello world",
    selection: EditorSelection.single(0, 5),
    extensions: [createMarkdownLanguage(), EditorState.readOnly.of(true)],
  });
  let dispatched = 0;
  const fakeView = {
    get state() { return state; },
    dispatch(spec: TransactionSpec) {
      dispatched++;
      state = state.update(spec).state;
    },
  } as unknown as EditorView;

  assert.equal(toggleInlineWrap("**")(fakeView), false);
  assert.equal(setHeadingLevel(1)(fakeView), false);
  assert.equal(toggleListType("bullet")(fakeView), false);
  assert.equal(toggleBlockquote()(fakeView), false);
  assert.equal(insertTableMarkdown(2, 2)(fakeView), false);
  assert.equal(tryPasteUrlAsLink(fakeView, "https://codealta.io"), false);
  assert.equal(tryAutoCloseFence(fakeView, 0, 0, "`"), false);
  assert.equal(dispatched, 0);
  assert.equal(state.doc.toString(), "hello world");
});

test("toggleInlineWrap handles multi-selection cleanly without corrupting offsets", () => {
  let state = EditorState.create({
    doc: "alpha beta gamma",
    selection: EditorSelection.create([
      EditorSelection.range(0, 5),
      EditorSelection.range(6, 10),
    ]),
    extensions: [createMarkdownLanguage(), EditorState.allowMultipleSelections.of(true)],
  });
  const fakeView = {
    get state() { return state; },
    dispatch(spec: TransactionSpec) {
      state = state.update(spec).state;
    },
  } as unknown as EditorView;

  assert.equal(toggleInlineWrap("**")(fakeView), true);
  assert.equal(state.doc.toString(), "**alpha** **beta** gamma");
  assert.equal(toggleInlineWrap("**")(fakeView), true);
  assert.equal(state.doc.toString(), "alpha beta gamma");
});

test("setHeadingLevel converts and clears Setext headings without leaving underline", () => {
  const h = createHarness("Overview\n========", 3);
  assert.equal(getActiveFormattingState(h.state).headingLevel, 1);
  h.run(setHeadingLevel(0));
  assert.equal(h.doc, "Overview");

  const h2 = createHarness("Section\n-------", 2);
  assert.equal(getActiveFormattingState(h2.state).headingLevel, 2);
  h2.run(setHeadingLevel(3));
  assert.equal(h2.doc, "### Section");
});

test("smartEnterCommand does not hijack Enter inside indented code blocks", () => {
  const h = createHarness("    - not a list", 16);
  assert.equal(h.run(smartEnterCommand), false);
});

test("toggleListType on an empty line moves caret after the inserted marker", () => {
  const h = createHarness("Intro\n", 6);
  h.run(toggleListType("bullet"));
  assert.equal(h.doc, "Intro\n- ");
  assert.equal(h.head, 8);

  const hTask = createHarness("", 0);
  hTask.run(toggleListType("task"));
  assert.equal(hTask.doc, "- [ ] ");
  assert.equal(hTask.head, 6);
});

test("smartTabCommand and smartShiftTabCommand nest ordered lists with 3 spaces and restart at 1.", () => {
  const h = createHarness("1. one\n2. two\n3. sub", 20);
  h.run(smartTabCommand);
  assert.equal(h.doc, "1. one\n2. two\n   1. sub");
  h.run(smartShiftTabCommand);
  assert.equal(h.doc, "1. one\n2. two\n1. sub");
});
