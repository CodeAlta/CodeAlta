import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { commentAuthor, commentProblem, maximumThreadMarks, openThreads, sendProblem, threadAbout, threadAboutLine, threadLook, threadMarks } from "./ArtifactComments";
import { inlineTargetLabel, matchingThreadsForPin, positionInlinePopover } from "./ArtifactInlineComment";

test("a thread says what it is about, and how far it went", () => {
  // The element as the page described it; the page is named when it is not the first one.
  assert.deepEqual(threadAbout({ kind: "element", page: "index.html", selector: "main > h1", text: "Start of the report" }), { label: null, text: "Start of the report" });
  assert.deepEqual(threadAbout({ kind: "element", page: "pages/costs.html", selector: "#total", text: "" }), { label: null, text: "pages/costs.html · #total" });
  assert.deepEqual(threadAbout({ kind: "document", page: "pages/costs.html", selector: null, text: null }), { label: null, text: "pages/costs.html" });
  assert.deepEqual(threadAbout({ kind: "document", page: null, selector: null, text: null }), { label: "The artifact as a whole", text: "" });

  assert.deepEqual([threadLook("open").intent, threadLook("addressed").intent, threadLook("resolved").intent, threadLook("later").intent], ["primary", "success", "none", "primary"]);
  for (const status of ["open", "addressed", "resolved"]) assert.ok(threadLook(status).label in messages, status);
  assert.equal(openThreads([{ id: "1", status: "open", kind: "document", comments: [] }, { id: "2", status: "addressed", kind: "document", comments: [] },
    { id: "3", status: "open", kind: "element", comments: [] }]), 2);
});

test("what was not kept or not sent is said in words", () => {
  assert.equal(sendProblem(undefined), null);
  const told = ["nothing", "changed", "secrets", "from_outside", "send_failed", "failed"].map(error => sendProblem(error)!);
  for (const message of told) assert.ok(message in messages, message);
  assert.equal(new Set(told).size, told.length, "Each reason has words of its own.");
  assert.equal(sendProblem("unavailable"), sendProblem("failed"));
  for (const error of ["read_only", "invalid_review", "failed", "invalid"]) assert.ok(commentProblem(error) in messages, error);
  assert.notEqual(commentProblem("invalid_review"), commentProblem("failed"));
  // Who wrote a comment is what the file of the review says: never "you", which the window cannot know.
  assert.deepEqual(commentAuthor({ author: "user", authorKind: "user" }), { label: "A person", text: "" });
  assert.deepEqual(commentAuthor({ author: "codex", authorKind: "agent" }), { label: null, text: "codex" });
  assert.ok("A person" in messages);
  assert.ok("Edit comment" in messages);
  assert.ok("Delete comment" in messages);
  assert.ok("edited" in messages);
  assert.ok("The artifact as a whole" in messages);
});

test("the open threads of the document that shows mark their elements, each once with how many", () => {
  const thread = (id: string, status: string, page: string | null, selector: string | null) => ({ id, status, kind: selector ? "element" : "artifact", page, selector, comments: [] });
  const threads = [
    thread("t1", "open", "index.html", "#title"), thread("t2", "open", "index.html", "main > p:nth-of-type(2)"), thread("t3", "open", "index.html", "#title"),
    thread("t4", "resolved", "index.html", "#footer"), thread("t5", "open", "pages/two.html", "#title"), thread("t6", "open", null, null),
    // A thread that came with an artifact from elsewhere names its element any way: it is not marked.
    thread("t7", "open", "index.html", "body *, script"),
    // A thread about an area the person drew: marked where it is. One without its area is not.
    { ...thread("t8", "open", "index.html", null), kind: "area", rect: { x: 40, y: 120, width: 300, height: 80 } }, { ...thread("t9", "open", "index.html", null), kind: "area" },
  ];
  assert.deepEqual(threadMarks(threads, "index.html"),
    [{ selector: "#title", count: 2 }, { selector: "main > p:nth-of-type(2)", count: 1 }, { rect: { x: 40, y: 120, width: 300, height: 80 }, count: 1 }]);
  assert.deepEqual(threadAbout({ kind: "area", page: "index.html", selector: null, text: null }), { label: "An area of the page", text: "" });
  assert.deepEqual(threadAbout({ kind: "area", page: "pages/two.html", selector: null, text: null }), { label: "An area of the page", text: "pages/two.html" });
  // The line of a thread says both: two areas of two pages do not read the same.
  const words = (key: string) => `<${key}>`;
  assert.equal(threadAboutLine(threadAbout({ kind: "area", page: "pages/two.html", selector: null, text: null }), words), "<An area of the page> · pages/two.html");
  assert.equal(threadAboutLine(threadAbout({ kind: "area", page: "index.html", selector: null, text: null }), words), "<An area of the page>");
  assert.equal(threadAboutLine(threadAbout({ kind: "element", page: "index.html", selector: "#total", text: "Total" }), words), "Total");
  assert.deepEqual(threadMarks(threads, "pages/two.html"), [{ selector: "#title", count: 1 }]);
  assert.deepEqual(threadMarks(threads, null), []);
  assert.equal(threadMarks(Array.from({ length: 200 }, (_, index) => thread(`n${index}`, "open", "index.html", `#e${index}`)), "index.html").length, maximumThreadMarks);
});

test("inline comment popover clamps to stage edges and matches element, area, and artboard pins", () => {
  const placed = positionInlinePopover({ x: 120, y: 80, width: 160, height: 40 }, { width: 900, height: 600 }, { width: 320, height: 150 });
  assert.ok(placed.card.left >= 12 && placed.card.left + 320 <= 900 - 12);
  assert.ok(placed.card.top >= 12 && placed.card.top + 150 <= 600 - 12);

  // Near the bottom-right corner, flips left and clamps upward instead of overflowing the stage.
  const corner = positionInlinePopover({ x: 860, y: 560, width: 40, height: 40 }, { width: 900, height: 600 }, { width: 320, height: 150 });
  assert.ok(corner.card.left >= 12 && corner.card.left + 320 <= 900 - 12);
  assert.ok(corner.card.top >= 12 && corner.card.top + 150 <= 600 - 12);
  assert.ok(corner.card.left < corner.pin.x, "Popover should flip left of pin near right edge.");

  const threads = [
    { id: "t1", status: "open", kind: "element", page: "generated/boards/colors.html", selector: "#swatch-accent", text: "accent", comments: [] },
    { id: "t2", status: "resolved", kind: "element", page: "generated/boards/colors.html", selector: "#swatch-accent", text: "accent", comments: [] },
    { id: "t3", status: "open", kind: "area", page: "generated/boards/colors.html", selector: null, rect: { x: 40, y: 80, width: 120, height: 60 }, comments: [] },
    { id: "t4", status: "open", kind: "document", page: "generated/boards/colors.html", selector: null, text: "Colors & Contrast", comments: [] },
  ];
  assert.deepEqual(matchingThreadsForPin(threads, { page: "generated/boards/colors.html", selector: "#swatch-accent", rect: null }).map(t => t.id), ["t1"]);
  assert.deepEqual(matchingThreadsForPin(threads, { page: "generated/boards/colors.html", selector: "", rect: { x: 41, y: 79, width: 120, height: 60 } }).map(t => t.id), ["t3"]);
  assert.deepEqual(matchingThreadsForPin(threads, { page: "generated/boards/colors.html", selector: "", rect: null }).map(t => t.id), ["t4"]);

  const titles = (file: string) => file === "generated/boards/colors.html" ? "Colors & Contrast" : null;
  assert.equal(inlineTargetLabel({ page: "generated/boards/colors.html", selector: "#swatch-accent", text: "accent", rect: null }, titles), "Colors & Contrast · accent");
  assert.equal(inlineTargetLabel({ page: "generated/boards/colors.html", selector: "", text: "Colors & Contrast", rect: null }, titles), "Colors & Contrast");
});
