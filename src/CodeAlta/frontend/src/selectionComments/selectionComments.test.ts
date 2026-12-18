import assert from "node:assert/strict";
import test from "node:test";
import {
  composeSelectionCommentsPrompt,
  createSelectionComments,
  maximumSelectionCommentBody,
  maximumSelectionComments,
  quoteMarkdownLines,
  selectionSnippet,
} from "./selectionComments";

test("quoteMarkdownLines prefixes lines, blanks, nested quotes, and code fences", () => {
  assert.equal(quoteMarkdownLines("Hello **world**"), "> Hello **world**");
  assert.equal(
    quoteMarkdownLines("Line 1\r\n\r\nLine 2\n> nested"),
    "> Line 1\n>\n> Line 2\n> > nested",
  );
  assert.equal(
    quoteMarkdownLines("```ts\nconst x = 1;\n```"),
    "> ```ts\n> const x = 1;\n> ```",
  );
  assert.equal(quoteMarkdownLines("\n\n  \n"), ">   ");
  assert.equal(quoteMarkdownLines(""), "");
});

test("selectionSnippet collapses whitespace and cuts without splitting surrogate pairs", () => {
  assert.equal(selectionSnippet("  hello \n\t  world  "), "hello world");
  const emojiText = "a".repeat(18) + "😀😀😀";
  const cut = selectionSnippet(emojiText, 20);
  assert.ok(cut.endsWith("…"));
  // No lone high surrogate before the ellipsis.
  const beforeEllipsis = cut.charCodeAt(cut.length - 2);
  assert.ok(beforeEllipsis < 0xd800 || beforeEllipsis > 0xdbff);
});

test("composeSelectionCommentsPrompt formats single, multiple, user-origin, and composer text cleanly", () => {
  const store = createSelectionComments();
  assert.equal(composeSelectionCommentsPrompt([], "Plain message"), "Plain message");

  const c1 = store.add("s1", {
    messageKey: "10",
    messageRole: "assistant",
    messageTitle: "Assistant",
    quote: "The problem needs info from **both sides**.",
    anchor: { start: 0, end: 40 },
    body: "Only on the generator side.",
  })!;
  assert.equal(
    composeSelectionCommentsPrompt([c1], ""),
    "> The problem needs info from **both sides**.\n\nOnly on the generator side.",
  );

  const c2 = store.add("s1", {
    messageKey: "5",
    messageRole: "user",
    messageTitle: "You",
    quote: "| A | B |\n| --- | --- |\n| 1 | 2 |",
    anchor: null,
    body: "Actually ignore column B.",
  })!;
  assert.equal(
    composeSelectionCommentsPrompt([c1, c2], "Please update the proposal."),
    [
      "> The problem needs info from **both sides**.",
      "",
      "Only on the generator side.",
      "",
      "From my earlier message:",
      "",
      "> | A | B |",
      "> | --- | --- |",
      "> | 1 | 2 |",
      "",
      "Actually ignore column B.",
      "",
      "---",
      "",
      "Please update the proposal.",
    ].join("\n"),
  );
});

test("createSelectionComments isolates sessions, enforces caps, and supports partial removeIds", () => {
  const store = createSelectionComments();
  let notifications = 0;
  const unsub = store.subscribe(() => { notifications++; });

  const empty1 = store.list("a");
  const empty2 = store.list("a");
  assert.equal(empty1, empty2, "empty list keeps referential stability");

  // Rejects empty quote or body.
  assert.equal(store.add("a", { messageKey: "1", messageRole: "assistant", messageTitle: "Assistant", quote: "   ", anchor: null, body: "hi" }), null);
  assert.equal(store.add("a", { messageKey: "1", messageRole: "assistant", messageTitle: "Assistant", quote: "hi", anchor: null, body: "   " }), null);
  assert.equal(notifications, 0);

  const first = store.add("a", { messageKey: "1", messageRole: "assistant", messageTitle: "Assistant", quote: "one", anchor: { start: 0, end: 3 }, body: "first" })!;
  const second = store.add("a", { messageKey: "2", messageRole: "assistant", messageTitle: "Assistant", quote: "two", anchor: { start: 4, end: 7 }, body: "second" })!;
  const other = store.add("b", { messageKey: "1", messageRole: "assistant", messageTitle: "Assistant", quote: "other", anchor: null, body: "in session b" })!;
  assert.equal(store.list("a").length, 2);
  assert.equal(store.list("b").length, 1);
  assert.equal(store.list("a"), store.list("a"), "unchanged session list keeps reference");

  // Edit updates body and rejects blank edits.
  assert.equal(store.edit("a", first.id, "   "), false);
  assert.equal(store.edit("a", first.id, "first edited"), true);
  assert.equal(store.list("a")[0].body, "first edited");
  assert.equal(store.edit("a", "missing", "x"), false);

  // Body length cap.
  const longBody = "x".repeat(maximumSelectionCommentBody + 50);
  const longItem = store.add("b", { messageKey: "2", messageRole: "assistant", messageTitle: "Assistant", quote: "q", anchor: null, body: longBody })!;
  assert.equal(longItem.body.length, maximumSelectionCommentBody);

  // removeIds removes only sent comments and preserves comments added concurrently.
  const third = store.add("a", { messageKey: "3", messageRole: "assistant", messageTitle: "Assistant", quote: "three", anchor: null, body: "added during send" })!;
  assert.equal(store.removeIds("a", [first.id, second.id]), true);
  assert.deepEqual(store.list("a").map(c => c.id), [third.id]);
  assert.deepEqual(store.list("b").map(c => c.id), [other.id, longItem.id]);

  // Remove and clear.
  assert.equal(store.remove("a", third.id), true);
  assert.equal(store.list("a").length, 0);
  assert.equal(store.clear("a"), false);
  assert.equal(store.clear("b"), true);
  assert.equal(store.list("b").length, 0);

  // Per-session cap of 32 comments.
  for (let i = 0; i < maximumSelectionComments; i++) {
    assert.ok(store.add("cap", { messageKey: String(i), messageRole: "assistant", messageTitle: "Assistant", quote: `q${i}`, anchor: null, body: `b${i}` }));
  }
  assert.equal(store.add("cap", { messageKey: "33", messageRole: "assistant", messageTitle: "Assistant", quote: "overflow", anchor: null, body: "overflow" }), null);
  assert.equal(store.list("cap").length, maximumSelectionComments);

  unsub();
});
