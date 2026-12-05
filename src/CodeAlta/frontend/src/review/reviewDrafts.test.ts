import assert from "node:assert/strict";
import test from "node:test";
import { createReviewDrafts, draftedFiles, draftLines } from "./reviewDrafts";

const place = (path: string, startLine: number, endLine = startLine, side: "old" | "new" = "new") => ({ path, side, startLine, endLine });
const thread = (id: string, path: string) => ({ id, path, side: "new" as const, startLine: 4, endLine: 4 });

test("a new comment keeps what is written at its place: the same place gives the same draft, another place another one", () => {
  const drafts = createReviewDrafts();
  const first = drafts.start(place("a.ts", 5));
  drafts.write(first.id, { body: "On a", suggestion: null });
  // Another file, another side and other lines are other comments; the place of the first gives it back with its text.
  const other = drafts.start(place("b.ts", 5)), old = drafts.start(place("a.ts", 5, 5, "old")), below = drafts.start(place("a.ts", 9));
  assert.equal(new Set([first.id, other.id, old.id, below.id]).size, 4);
  assert.equal(drafts.start(place("a.ts", 5)).id, first.id);
  assert.deepEqual(drafts.text(first.id), { body: "On a", suggestion: null });
  assert.deepEqual(drafts.text(other.id), { body: "", suggestion: null });
  assert.deepEqual(drafts.list().map(draft => [draft.path, draft.side, draft.startLine, draft.written]),
    [["a.ts", "new", 5, true], ["b.ts", "new", 5, false], ["a.ts", "old", 5, false], ["a.ts", "new", 9, false]]);
  // Removed, its place starts an empty comment again.
  drafts.remove(first.id);
  assert.deepEqual(drafts.text(first.id), { body: "", suggestion: null });
  assert.notEqual(drafts.start(place("a.ts", 5)).id, first.id);
});

test("typing tells the listeners only when a draft starts or stops holding a text", () => {
  const drafts = createReviewDrafts();
  let told = 0;
  const stop = drafts.subscribe(() => told++);
  const draft = drafts.start(place("a.ts", 2));
  assert.equal(told, 1);
  const before = drafts.list();
  drafts.write(draft.id, { body: "  ", suggestion: null });
  assert.equal(drafts.list(), before, "blank text is no text: the list is the same one");
  drafts.write(draft.id, { body: "H", suggestion: null });
  assert.equal(told, 2);
  const written = drafts.list();
  drafts.write(draft.id, { body: "Hello", suggestion: null });
  drafts.write(draft.id, { body: "Hello there", suggestion: null });
  assert.equal(told, 2);
  assert.equal(drafts.list(), written);
  assert.deepEqual(drafts.text(draft.id), { body: "Hello there", suggestion: null });
  // A suggestion alone is a text: an empty one proposes to delete the lines.
  drafts.write(draft.id, { body: "", suggestion: "" });
  assert.equal(told, 2);
  drafts.write(draft.id, { body: "", suggestion: null });
  assert.equal(told, 3);
  assert.equal(drafts.list()[0].written, false);
  stop();
  drafts.write(draft.id, { body: "again", suggestion: null });
  assert.equal(told, 3);
});

test("a draft moves to other lines with its text, and the drafts left empty go with the view of their file", () => {
  const drafts = createReviewDrafts();
  const draft = drafts.start(place("a.ts", 47));
  drafts.write(draft.id, { body: "A range", suggestion: "new text" });
  drafts.move(draft.id, { startLine: 47, endLine: 49 });
  assert.deepEqual(drafts.list().map(value => [value.id, value.startLine, value.endLine, value.written]), [[draft.id, 47, 49, true]]);
  assert.deepEqual(drafts.text(draft.id), { body: "A range", suggestion: "new text" });
  const same = drafts.list();
  drafts.move(draft.id, { startLine: 47, endLine: 49 });
  assert.equal(drafts.list(), same);

  drafts.start(place("a.ts", 3));
  drafts.start(place("a.ts", 0));
  const elsewhere = drafts.start(place("b.ts", 3));
  drafts.prune("a.ts");
  assert.deepEqual(drafts.list().map(value => value.id), [draft.id, elsewhere.id], "the written one of the file stays, and the empty one of another file");
  const pruned = drafts.list();
  drafts.prune("a.ts");
  assert.equal(drafts.list(), pruned);
});

test("the edit of a thread and the reply to it are kept by thread: an edit even emptied, a reply while it has a text", () => {
  const drafts = createReviewDrafts();
  assert.equal(drafts.onThread("c1"), null);
  drafts.writeOnThread(thread("c1", "a.ts"), "edit", { body: "Old text", suggestion: null });
  const listed = drafts.list();
  drafts.writeOnThread(thread("c1", "a.ts"), "edit", { body: "", suggestion: null });
  assert.equal(drafts.list(), listed, "typing in an edit tells nobody");
  assert.deepEqual(drafts.onThread("c1"), { kind: "edit", saving: false, body: "", suggestion: null });
  assert.deepEqual(drafts.list().map(draft => [draft.kind, draft.thread, draft.path, draft.written]), [["edit", "c1", "a.ts", true]]);

  drafts.writeOnThread(thread("c2", "b.ts"), "reply", { body: "", suggestion: null });
  assert.equal(drafts.onThread("c2"), null, "a reply without a text is not one being written");
  drafts.writeOnThread(thread("c2", "b.ts"), "reply", { body: "Because", suggestion: null });
  assert.deepEqual(drafts.onThread("c2"), { kind: "reply", saving: false, body: "Because", suggestion: null });
  drafts.writeOnThread(thread("c2", "b.ts"), "reply", { body: " ", suggestion: null });
  assert.equal(drafts.onThread("c2"), null);

  // A view that goes leaves the edit: it holds what the thread says until it is saved or cancelled.
  drafts.prune("a.ts");
  assert.notEqual(drafts.onThread("c1"), null);
  drafts.endOnThread("c1");
  assert.equal(drafts.onThread("c1"), null);
  assert.deepEqual(drafts.list(), []);
});

test("the files where a comment is being written: a new comment with a text, or one on a thread the review still has open", () => {
  const drafts = createReviewDrafts();
  drafts.start(place("empty.ts", 1));
  drafts.write(drafts.start(place("new.ts", 1)).id, { body: "x", suggestion: null });
  drafts.writeOnThread(thread("c1", "open.ts"), "reply", { body: "y", suggestion: null });
  drafts.writeOnThread(thread("c2", "resolved.ts"), "reply", { body: "y", suggestion: null });
  drafts.writeOnThread(thread("c3", "gone.ts"), "edit", { body: "y", suggestion: null });
  const files = draftedFiles(drafts.list(), [{ id: "c1", state: "addressed" }, { id: "c2", state: "resolved" }]);
  assert.deepEqual([...files].sort(), ["new.ts", "open.ts"]);
});

test("a draft is drawn on its lines, or on the last ones of a text that got shorter", () => {
  assert.deepEqual(draftLines({ startLine: 15, endLine: 18 }, 60), { startLine: 15, endLine: 18 });
  assert.deepEqual(draftLines({ startLine: 15, endLine: 18 }, 16), { startLine: 15, endLine: 16 });
  assert.deepEqual(draftLines({ startLine: 15, endLine: 18 }, 10), { startLine: 10, endLine: 10 });
  assert.deepEqual(draftLines({ startLine: 3, endLine: 4 }, 0), { startLine: 1, endLine: 1 }, "an empty text has its first line");
});

test("the stores a host names never give the same id, so a view given another store shows other editors", () => {
  const changes = createReviewDrafts("changes:"), branch = createReviewDrafts("branch:");
  const first = changes.start(place("a.ts", 0)), second = branch.start(place("a.ts", 0));
  assert.notEqual(first.id, second.id);
  changes.writeOnThread(thread("c1", "a.ts"), "edit", { body: "x", suggestion: null });
  branch.writeOnThread(thread("c1", "a.ts"), "edit", { body: "y", suggestion: null });
  assert.notEqual(changes.list()[1].id, branch.list()[1].id);
});

test("a draft being saved says so until the host answers: gone once saved, as it was when refused", async () => {
  const drafts = createReviewDrafts();
  const draft = drafts.start(place("a.ts", 3));
  drafts.write(draft.id, { body: "To save", suggestion: null });
  let answer: (done: boolean) => void = () => { };
  const refused = drafts.save(draft.id, () => new Promise<boolean>(resolve => { answer = resolve; }));
  assert.equal(drafts.list()[0].saving, true);
  answer(false);
  assert.equal(await refused, false);
  assert.deepEqual(drafts.list().map(value => [value.id, value.saving, value.written]), [[draft.id, false, true]]);
  assert.deepEqual(drafts.text(draft.id), { body: "To save", suggestion: null });
  // A host that fails is a refusal too: the draft stays to be saved again.
  await assert.rejects(drafts.save(draft.id, () => Promise.reject(new Error("lost"))));
  assert.equal(drafts.list()[0].saving, false);
  assert.equal(await drafts.save(draft.id, async () => true), true);
  assert.deepEqual(drafts.list(), []);

  // The edit of a thread or the reply to it, the same way.
  drafts.writeOnThread(thread("c1", "a.ts"), "reply", { body: "Because", suggestion: null });
  const sent = drafts.saveOnThread("c1", () => new Promise<boolean>(resolve => { answer = resolve; }));
  assert.equal(drafts.onThread("c1")?.saving, true);
  answer(true);
  assert.equal(await sent, true);
  assert.equal(drafts.onThread("c1"), null);
});
