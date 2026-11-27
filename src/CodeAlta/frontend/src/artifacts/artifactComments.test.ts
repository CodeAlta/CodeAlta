import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { commentProblem, openThreads, sendProblem, threadAbout, threadLook } from "./ArtifactComments";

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
  for (const error of ["nothing", "send_failed", "failed", "unavailable"]) assert.ok(sendProblem(error)! in messages, error);
  assert.notEqual(sendProblem("nothing"), sendProblem("failed"));
  for (const error of ["read_only", "failed", "invalid"]) assert.ok(commentProblem(error) in messages, error);
  assert.ok("The artifact as a whole" in messages);
});
