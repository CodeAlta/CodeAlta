import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { commentAuthor, commentProblem, openThreads, sendProblem, threadAbout, threadLook } from "./ArtifactComments";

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
  assert.ok("The artifact as a whole" in messages);
});
