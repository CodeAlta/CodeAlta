import assert from "node:assert/strict";
import test from "node:test";
import {
  maximumPromptLength,
  planPromptQuoteInsertion,
  quoteMarkdownLines,
} from "./selectionComments";

test("quoteMarkdownLines prefixes lines, blanks, nested quotes, alerts, tables, and code fences", () => {
  assert.equal(quoteMarkdownLines("Hello **world**"), "> Hello **world**");
  assert.equal(
    quoteMarkdownLines("Line 1\r\n\r\nLine 2\n> nested"),
    "> Line 1\n>\n> Line 2\n> > nested",
  );
  assert.equal(
    quoteMarkdownLines("> [!WARNING]\n> Watch out"),
    "> > [!WARNING]\n> > Watch out",
  );
  assert.equal(
    quoteMarkdownLines("```ts\nconst x = 1;\n```"),
    "> ```ts\n> const x = 1;\n> ```",
  );
  assert.equal(
    quoteMarkdownLines("| A | B |\n| --- | --- |\n| 1 | 2 |"),
    "> | A | B |\n> | --- | --- |\n> | 1 | 2 |",
  );
  assert.equal(quoteMarkdownLines("```\nx\n  \t\n\ny\n```"), "> ```\n> x\n>   \t\n>\n> y\n> ```");
  assert.equal(quoteMarkdownLines("\n\n  \n"), "");
  assert.equal(quoteMarkdownLines("   \t  "), "");
  assert.equal(quoteMarkdownLines(""), "");
});

test("planPromptQuoteInsertion inserts into empty and whitespace-only prompts with caret below the quote", () => {
  const fromEmpty = planPromptQuoteInsertion("", "We need **both sides**.");
  assert.deepEqual(fromEmpty, {
    start: 0,
    end: 0,
    insertion: "> We need **both sides**.\n\n",
    text: "> We need **both sides**.\n\n",
    caret: "> We need **both sides**.\n\n".length,
  });

  const fromWhitespace = planPromptQuoteInsertion("  \n\t ", "Hello");
  assert.deepEqual(fromWhitespace, {
    start: 0,
    end: 5,
    insertion: "> Hello\n\n",
    text: "> Hello\n\n",
    caret: "> Hello\n\n".length,
  });
});

test("planPromptQuoteInsertion separates quotes cleanly from existing text and repeated quotes", () => {
  // Existing text without trailing newline gets a blank-line separator.
  const afterText = planPromptQuoteInsertion("First thought", "Quoted line");
  assert.equal(afterText?.text, "First thought\n\n> Quoted line\n\n");
  assert.equal(afterText?.caret, afterText?.text.length);

  // Trailing spaces on the last line are cleaned before the blank line.
  const afterTrailingSpaces = planPromptQuoteInsertion("First thought   ", "Quoted line");
  assert.equal(afterTrailingSpaces?.text, "First thought\n\n> Quoted line\n\n");

  // Single trailing newline gets one extra newline so there is one blank line.
  const afterOneBreak = planPromptQuoteInsertion("First thought\n", "Quoted line");
  assert.equal(afterOneBreak?.text, "First thought\n\n> Quoted line\n\n");

  // Single trailing newline plus stray spaces on the empty line.
  const afterOneBreakSpaces = planPromptQuoteInsertion("First thought\n   ", "Quoted line");
  assert.equal(afterOneBreakSpaces?.text, "First thought\n\n> Quoted line\n\n");

  // Repeated quote right after a previous quote (already ends with \n\n) avoids triple blank lines.
  const first = planPromptQuoteInsertion("", "First passage")!;
  const second = planPromptQuoteInsertion(first.text, "Second passage")!;
  assert.equal(second.text, "> First passage\n\n> Second passage\n\n");
  assert.equal(second.caret, second.text.length);

  // Stray spaces on the blank line after a previous quote are stripped so the second `>` starts at column 1.
  const secondAfterSpaces = planPromptQuoteInsertion("> First passage\n\n  ", "Second passage")!;
  assert.equal(secondAfterSpaces.text, "> First passage\n\n> Second passage\n\n");

  // Multi-quote conversation: quote 1 + reply + quote 2 + code block.
  const withReply = `${first.text}Only on the generator side.`;
  const third = planPromptQuoteInsertion(withReply, "```ts\nconst x = 1;\n```")!;
  assert.equal(
    third.text,
    [
      "> First passage",
      "",
      "Only on the generator side.",
      "",
      "> ```ts",
      "> const x = 1;",
      "> ```",
      "",
      "",
    ].join("\n"),
  );
  assert.equal(third.caret, third.text.length);
});

test("planPromptQuoteInsertion supports CRLF line endings and enforces maxLength", () => {
  const first = planPromptQuoteInsertion("", "Line 1\nLine 2", maximumPromptLength, "\r\n")!;
  assert.equal(first.text, "> Line 1\r\n> Line 2\r\n\r\n");
  assert.equal(first.caret, first.text.length);

  const second = planPromptQuoteInsertion(first.text, "Next", maximumPromptLength, "\r\n")!;
  assert.equal(second.text, "> Line 1\r\n> Line 2\r\n\r\n> Next\r\n\r\n");
  assert.equal(second.caret, second.text.length);

  const afterSingleCrlf = planPromptQuoteInsertion("Hello\r\n", "Next", maximumPromptLength, "\r\n")!;
  assert.equal(afterSingleCrlf.text, "Hello\r\n\r\n> Next\r\n\r\n");

  assert.equal(planPromptQuoteInsertion("a\r\n \t\r\n  ", "Next", maximumPromptLength, "\r\n")?.text, "a\r\n \t\r\n> Next\r\n\r\n");
  const draft = "first" + "\r\n".repeat(64) + "last";
  assert.equal(planPromptQuoteInsertion(draft, "Next", maximumPromptLength, "\r\n")?.text, draft + "\r\n\r\n> Next\r\n\r\n");
  assert.equal(planPromptQuoteInsertion("", "   "), null);
  assert.equal(planPromptQuoteInsertion("a".repeat(10), "12345", 15), null);
  assert.ok(planPromptQuoteInsertion("a".repeat(10), "12345", 22));
});
