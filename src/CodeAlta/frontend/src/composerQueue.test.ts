import test from "node:test";
import assert from "node:assert/strict";
import { canSteerPrompt, clampQueueCount, createComposerQueue, queuePreview } from "./composerQueue";
import { linkAttachment } from "./promptImages";
import type { SessionReceiptView, SessionSendRequest, SessionSteerRequest } from "#neoastra";

const send = (key: string, text = "queued text"): SessionSendRequest => ({ expectedEpoch: "epoch", sessionId: "session", clientRequestId: key,
  text, selection: null, references: null, skills: true, images: null });
const steer = (key: string, text = "steer text"): SessionSteerRequest => ({ expectedEpoch: "epoch", sessionId: "session", clientRequestId: key,
  expectedRuntimeInstanceId: "runtime", expectedAttachmentGeneration: "1", expectedRunId: "run", text, skills: true });
const receipt = (key: string, kind: string, outcome: string | null = "Completed"): SessionReceiptView => ({ clientRequestId: key, sessionId: "session",
  operationId: "operation", targetOperationId: null, kind, state: outcome ? "terminal" : "pending", outcome, code: null, runId: "run" });

test("programmatic enqueue preserves its selection and awaits downstream ownership, not local insertion", async () => {
  const owner = createComposerQueue();
  const selection = { providerId: "provider", providerKey: "key", modelId: "model", agentPromptId: "default", reasoningEffort: null, permissionMode: null };
  const outcome = owner.admit("epoch", "session", "Do the plan", new AbortController().signal, selection);
  let settled = false; void outcome.then(() => { settled = true; });
  await Promise.resolve(); assert.equal(settled, false);
  const item = owner.list("epoch", "session")[0];
  assert.equal(item.selection?.agentPromptId, "default");
  assert.notEqual(item.selection, selection);
  owner.claim(item, { ...send("original"), selection: item.selection ?? null });
  await Promise.resolve(); assert.equal(settled, false);
  owner.sent(item.id);
  assert.equal(await outcome, true);
});

test("canceling queued work before dispatch removes it, but cancellation cannot release an original in flight", async () => {
  const owner = createComposerQueue(), waiting = new AbortController();
  const canceled = owner.admit("epoch", "session", "Not started", waiting.signal);
  waiting.abort(); assert.equal(await canceled, false);
  assert.deepEqual(owner.list("epoch", "session"), []);
  for (const accepted of [true, false]) {
    const lifetime = new AbortController();
    const pending = owner.admit("epoch", "session", "Captured", lifetime.signal);
    const item = owner.list("epoch", "session")[0];
    owner.claim(item, send("original"));
    let settled = false; void pending.then(() => { settled = true; });
    lifetime.abort(); await Promise.resolve(); assert.equal(settled, false);
    if (accepted) owner.sent(item.id); else owner.release(item.id); // Busy refusal cannot requeue after Close.
    assert.equal(await pending, accepted);
    assert.deepEqual(owner.list("epoch", "session"), []);
  }
});

test("uncertain queued admission stays protected after close until its original receipt is known", async () => {
  const owner = createComposerQueue(), lifetime = new AbortController();
  const pending = owner.admit("epoch", "session", "Original", lifetime.signal);
  const item = owner.list("epoch", "session")[0];
  owner.claim(item, send("original")); owner.uncertain(item.id, "transport");
  let settled = false; void pending.then(() => { settled = true; });
  lifetime.abort(); await Promise.resolve(); assert.equal(settled, false);
  assert.equal(owner.remove(owner.list("epoch", "session")[0]), false);
  owner.sent(item.id); assert.equal(await pending, true);
});

test("close during an admitted repeated Send never schedules a fresh repeat", async () => {
  const owner = createComposerQueue(), lifetime = new AbortController();
  const pending = owner.admit("epoch", "session", "Original", lifetime.signal);
  owner.edit(owner.list("epoch", "session")[0], "Original", 2);
  const item = owner.list("epoch", "session")[0];
  owner.claim(item, send("original")); lifetime.abort(); owner.sent(item.id);
  assert.equal(await pending, true, "the original still has a conclusive owner receipt");
  assert.deepEqual(owner.list("epoch", "session"), [], "Close cancels any not-yet-started repeats");
});

test("queued prompts belong to their host and session, and are editable until they leave", () => {
  const owner = createComposerQueue();
  const added = owner.add("Queue", "epoch", "session", "queued text");
  assert.ok(added);
  assert.equal(owner.list("other", "session").length, 0);
  assert.equal(owner.list("epoch", "other").length, 0);
  assert.equal(owner.add("Queue", "epoch", "session", "   "), null, "an empty prompt is not queued");
  assert.equal(owner.edit(added, "changed", 3), true);
  assert.equal(owner.remove(added), false, "a stale row cannot delete the edited prompt");
  const edited = owner.list("epoch", "session")[0];
  assert.deepEqual([edited.text, edited.count, edited.state], ["changed", 3, "waiting"]);
  const claimed = owner.claim(edited, send("key", "changed"));
  assert.equal(claimed?.state, "sending");
  assert.equal(owner.claim(edited, send("other")), null, "one attempt at a time");
  assert.equal(owner.edit(claimed!, "retargeted"), false);
  assert.equal(owner.remove(claimed!), false);
});

test("a sent prompt leaves the queue once its repeats are done", () => {
  const owner = createComposerQueue();
  const added = owner.add("Queue", "epoch", "session", "again")!;
  owner.edit(added, "again", 2);
  const first = owner.claim(owner.list("epoch", "session")[0], send("first"))!;
  owner.sent(first.id);
  const repeated = owner.list("epoch", "session")[0];
  assert.deepEqual([repeated.count, repeated.state, repeated.request], [1, "waiting", undefined]);
  owner.sent(owner.claim(repeated, send("second"))!.id);
  assert.equal(owner.list("epoch", "session").length, 0);
});

test("a busy session keeps the prompt queued, and a refusal keeps it for another try", () => {
  const owner = createComposerQueue();
  const added = owner.add("Queue", "epoch", "session", "later")!;
  const claimed = owner.claim(added, send("key"))!;
  owner.release(claimed.id);
  const waiting = owner.list("epoch", "session")[0];
  assert.deepEqual([waiting.state, waiting.request, waiting.count], ["waiting", undefined, 1]);
  owner.fail(owner.claim(waiting, send("next"))!.id, "invalid_request");
  const failed = owner.list("epoch", "session")[0];
  assert.deepEqual([failed.state, failed.code], ["failed", "invalid_request"]);
  assert.equal(owner.edit(failed, "fixed"), true);
  owner.release(failed.id);
  assert.equal(owner.list("epoch", "session")[0].state, "waiting");
});

test("an unconfirmed send keeps its request and is settled by its receipt only", () => {
  const owner = createComposerQueue();
  const claimed = owner.claim(owner.add("Queue", "epoch", "session", "unsure")!, send("key"))!;
  owner.uncertain(claimed.id, "timeout");
  const unsure = owner.list("epoch", "session")[0];
  assert.equal(unsure.state, "uncertain");
  assert.equal(unsure.request, claimed.request);
  assert.equal(owner.remove(unsure), false, "it may still have been sent");
  owner.reconcile({ status: "ok", epoch: "other", rows: [receipt("key", "Send", null)], next: null });
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("else", "Send", null), receipt("key", "Steer")], next: null });
  assert.equal(owner.list("epoch", "session")[0].state, "uncertain");
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("key", "Send", null)], next: null });
  assert.equal(owner.list("epoch", "session").length, 0);
});

test("steering is listed first and stays until the agent takes it up", () => {
  const owner = createComposerQueue();
  owner.add("Queue", "epoch", "session", "queued");
  const added = owner.add("Steer", "epoch", "session", "steer text")!;
  assert.deepEqual(owner.list("epoch", "session").map(item => item.kind), ["Steer", "Queue"]);
  assert.equal(owner.edit(added, "changed"), false, "steering is sent as written");
  const claimed = owner.claim(added, steer("key"))!;
  owner.sent(claimed.id);
  const delivering = owner.list("epoch", "session")[0];
  assert.equal(delivering.state, "delivering");
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("key", "Steer")], next: null });
  assert.equal(owner.list("epoch", "session")[0].state, "delivering", "accepted by the host is not yet taken up by the agent");
  owner.delivered(delivering.id);
  assert.deepEqual(owner.list("epoch", "session").map(item => item.text), ["queued"]);
});

test("steering that cannot reach the turn becomes the next queued prompt", () => {
  const owner = createComposerQueue();
  owner.add("Queue", "epoch", "session", "queued");
  const claimed = owner.claim(owner.add("Steer", "epoch", "session", "steer text")!, steer("key"))!;
  owner.sent(claimed.id);
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("key", "Steer", "Failed")], next: null });
  assert.deepEqual(owner.list("epoch", "session").map(item => [item.kind, item.text, item.state, item.request]),
    [["Queue", "steer text", "waiting", undefined], ["Queue", "queued", "waiting", undefined]]);
  const idle = owner.add("Steer", "epoch", "session", "nothing runs")!;
  owner.requeue(idle.id);
  assert.equal(owner.list("epoch", "session")[0].text, "nothing runs");
});

test("a sent steering prompt is taken back from the run before it leaves the list", () => {
  const owner = createComposerQueue();
  const claimed = owner.claim(owner.add("Steer", "epoch", "session", "steer text")!, steer("key"))!;
  assert.equal(owner.remove(claimed), false, "on its way");
  assert.equal(owner.withdraw(claimed), null, "not accepted yet");
  owner.sent(claimed.id);
  const delivering = owner.list("epoch", "session")[0];
  // Only dropping the row left the prompt with the run, which gave it to the agent at its next tool result.
  assert.equal(owner.remove(delivering), false, "the run may still give it to the agent");
  assert.equal(owner.withdraw(delivering), claimed.request, "the request of its steer names it to the host");
  const asking = owner.list("epoch", "session")[0];
  assert.equal(asking.withdrawal, "asking");
  assert.equal(owner.withdraw(asking), null, "one take-back at a time");
  owner.withdrawn(asking.id, "withdrawn");
  assert.equal(owner.list("epoch", "session").length, 0);
});

test("a steering prompt the agent already has says so, and a lost answer can be tried again", () => {
  const owner = createComposerQueue();
  const claimed = owner.claim(owner.add("Steer", "epoch", "session", "steer text")!, steer("key"))!;
  owner.sent(claimed.id);
  owner.withdraw(owner.list("epoch", "session")[0]);
  owner.withdrawn(claimed.id, "failed");
  const again = owner.list("epoch", "session")[0];
  assert.deepEqual([again.state, again.withdrawal], ["delivering", "failed"]);
  owner.withdraw(again);
  owner.withdrawn(claimed.id, "taken");
  const taken = owner.list("epoch", "session")[0];
  assert.deepEqual([taken.state, taken.withdrawal], ["delivering", "taken"]);
  assert.equal(owner.withdraw(taken), null);
  assert.equal(owner.remove(taken), true, "it can still leave the list");
  assert.equal(owner.list("epoch", "session").length, 0);
});

test("a steering prompt taken back after the host refused it is not sent as the next prompt", () => {
  const owner = createComposerQueue();
  const claimed = owner.claim(owner.add("Steer", "epoch", "session", "steer text")!, steer("key"))!;
  owner.sent(claimed.id);
  owner.withdraw(owner.list("epoch", "session")[0]);
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("key", "Steer", "Failed")], next: null });
  const pending = owner.list("epoch", "session")[0];
  assert.equal(owner.claim(pending, send("fresh-send")), null, "an idle composer cannot resend a prompt being deleted");
  owner.withdrawn(claimed.id, "failed");
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("key", "Steer", "Failed")], next: null });
  const retry = owner.list("epoch", "session")[0];
  assert.equal(owner.claim(retry, send("fresh-send")), null, "even a lost withdrawal reply must not authorize a new Send");
  assert.equal(owner.withdraw(retry), claimed.request);
  owner.withdrawn(claimed.id, "withdrawn");
  assert.equal(owner.list("epoch", "session").length, 0);
});

test("an echo dismisses only its own steer even when two pending prompts have the same text", () => {
  const owner = createComposerQueue();
  for (const key of ["first", "second"]) {
    const item = owner.add("Steer", "epoch", "session", "same")!;
    owner.claim(item, steer(key, "same")); owner.sent(item.id);
  }
  owner.observeRun("epoch", "session", "run", [{ kind: "User", clientRequestId: "first" }]);
  const remaining = owner.list("epoch", "session");
  assert.equal(remaining.length, 1);
  assert.equal(owner.withdraw(remaining[0])?.clientRequestId, "second");
});

test("steering now takes one send of a queued prompt", () => {
  const owner = createComposerQueue();
  const added = owner.add("Queue", "epoch", "session", "repeat me")!;
  owner.edit(added, "repeat me", 2);
  assert.equal(owner.steerNow(owner.list("epoch", "session")[0]), true);
  assert.deepEqual(owner.list("epoch", "session").map(item => [item.kind, item.text, item.count]), [["Steer", "repeat me", 1], ["Queue", "repeat me", 1]]);
  assert.equal(owner.steerNow(owner.list("epoch", "session")[1]), true);
  assert.deepEqual(owner.list("epoch", "session").map(item => item.kind), ["Steer", "Steer"]);
  const image = [{ title: "Image 1", mediaType: "image/png", base64: "AAAA" }];
  const withImage = owner.add("Queue", "epoch", "session", "look", image)!;
  assert.equal(owner.steerNow(withImage, true, false), false, "a file-capable host still needs an image-capable model");
  assert.equal(owner.steerNow(withImage, true, true), true);
});

test("clearing removes the prompts that have not left, and a prompt being edited is not sent", () => {
  const owner = createComposerQueue();
  const first = owner.add("Queue", "epoch", "session", "first")!;
  const second = owner.add("Queue", "epoch", "session", "second")!;
  owner.add("Queue", "epoch", "other", "elsewhere");
  owner.add("Steer", "epoch", "session", "steer text");
  owner.hold(second, true);
  assert.equal(owner.claim(second, send("held")), null);
  owner.hold(second, false);
  owner.claim(first, send("key"));
  owner.clear("epoch", "session");
  assert.deepEqual(owner.list("epoch", "session").map(item => [item.kind, item.text]), [["Steer", "steer text"], ["Queue", "first"]]);
  assert.equal(owner.list("epoch", "other").length, 1);
});

test("queued and steered prompts retain their images", () => {
  const owner = createComposerQueue();
  const image = [{ title: "Image 1", mediaType: "image/png", base64: "AAAA" }];
  const added = owner.add("Queue", "epoch", "session", "", image);
  assert.equal(added?.images, image);
  assert.equal(owner.add("Steer", "epoch", "session", "text", image)?.images, image);
});

test("only attachments that reach the host need file or image support, and a link supplies text", () => {
  const link = linkAttachment("folder", "docs", "[docs](docs)");
  const file = { title: "notes.txt", mediaType: "text/plain", base64: "aGk=" };
  assert.equal(canSteerPrompt("", [link], false, false), true);
  assert.equal(canSteerPrompt("", [file], true, true), false);
  assert.equal(canSteerPrompt("", [link, file], true, false), true);
  assert.equal(canSteerPrompt("read", [file], false, false), false);
  assert.equal(canSteerPrompt("read", [file], true, false), true);
  assert.equal(createComposerQueue().add("Queue", "epoch", "session", "x".repeat(32768), [link]), null);
});

test("a local steer with images whose model does not read images requeues with its images intact", () => {
  const owner = createComposerQueue();
  const images = [{ title: "Shot", mediaType: "image/png", base64: "AAAA" }];
  const item = owner.add("Steer", "epoch", "session", "look at this", images)!;
  const claimed = owner.claim(item, { ...steer("key", "look at this"), images })!;
  owner.sent(claimed.id);
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [{ ...receipt("key", "Steer", "Failed"), code: "image_unsupported" }], next: null });
  const requeued = owner.list("epoch", "session")[0]!;
  assert.deepEqual([requeued.kind, requeued.state, requeued.text, requeued.request], ["Queue", "waiting", "look at this", undefined]);
  assert.equal(requeued.images, images);
});

test("a turn ending before its steer settles cannot swallow a refused attachment or resubmit a plugin cancellation", () => {
  const files = [{ title: "notes.txt", mediaType: "text/plain", base64: "aGk=" }];
  for (const outcome of ["Failed", "Completed", "Cancelled"]) {
    const owner = createComposerQueue();
    const item = owner.add("Queue", "epoch", "session", "read", files)!;
    owner.edit(item, "read", 2);
    owner.steerNow(owner.list("epoch", "session")[0], true);
    const claimed = owner.claim(owner.list("epoch", "session")[0], { ...steer("key", "read"), images: files })!;
    owner.sent(claimed.id);
    owner.observeRun("epoch", "session", null, []);
    assert.equal(owner.list("epoch", "session").length, 2);
    const row = { ...receipt("key", "Steer", outcome), code: outcome === "Cancelled" ? "plugin_cancelled" : null };
    owner.reconcile({ status: "ok", epoch: "epoch", rows: [row], next: null });
    owner.observeRun("epoch", "session", null, []);
    const remaining = owner.list("epoch", "session").filter(item => item.kind === "Queue");
    assert.equal(remaining.length, outcome === "Failed" ? 2 : 1);
    assert.ok(remaining.every(item => item.images === files && item.count === 1 && item.state === "waiting"));
    if (outcome === "Completed") assert.equal(owner.list("epoch", "session").length, 1);
  }
});

test("steering a repeat cannot bypass the image queue limit or take a prompt being edited", () => {
  const owner = createComposerQueue();
  const files = [{ title: "notes.txt", mediaType: "text/plain", base64: "aGk=" }];
  const item = owner.add("Queue", "epoch", "session", "read", files)!;
  owner.hold(item, true);
  assert.equal(owner.steerNow(item, true), false);
  owner.hold(item, false);
  owner.edit(item, "read", 2);
  for (let i = 1; i < 8; ++i) assert.ok(owner.add("Queue", "epoch", "session", "more", files));
  assert.equal(owner.steerNow(owner.list("epoch", "session")[0], true), false);
  assert.equal(owner.steerNow(owner.list("epoch", "session")[1], true), true, "one-for-one replacement needs no extra slot");
});

test("an exact Send retry owns one repeat until its reply and can release it on busy", () => {
  const owner = createComposerQueue();
  const request = send("key");
  owner.edit(owner.add("Queue", "epoch", "session", request.text)!, request.text, 2);
  const first = owner.claim(owner.list("epoch", "session")[0], request)!;
  owner.uncertain(first.id, "timeout");
  const pending = owner.list("epoch", "session")[0];
  assert.equal(owner.claim(pending, send("different")), null);
  assert.ok(owner.claim(pending, request));
  owner.release(first.id);
  const waiting = owner.list("epoch", "session")[0];
  assert.deepEqual([waiting.state, waiting.count, waiting.request], ["waiting", 2, undefined]);

  const next = owner.claim(waiting, send("next"))!;
  owner.uncertain(next.id, "timeout");
  assert.ok(owner.claim(owner.list("epoch", "session")[0], next.request!));
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [receipt("next", "Send")], next: null });
  owner.sent(next.id);
  assert.deepEqual(owner.list("epoch", "session").map(row => [row.state, row.count]), [["waiting", 1]]);
});

test("an exact steer retry owns the row until its reply, even if a failed receipt arrives first", () => {
  const owner = createComposerQueue();
  const request = steer("key");
  const item = owner.add("Steer", "epoch", "session", request.text)!;
  owner.claim(item, request);
  owner.uncertain(item.id, "timeout");
  const pending = owner.list("epoch", "session")[0];
  assert.equal(owner.claim(pending, steer("different")), null);
  assert.ok(owner.claim(pending, request));
  const failed = receipt("key", "Steer", "Failed");
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [failed], next: null });
  assert.equal(owner.list("epoch", "session")[0].state, "sending");
  owner.sent(item.id, failed);
  owner.sent(item.id, failed);
  assert.deepEqual(owner.list("epoch", "session").map(row => [row.kind, row.state]), [["Queue", "waiting"]]);
});

test("a refused remote upload keeps the steered file without scheduling a second send", () => {
  const owner = createComposerQueue();
  const files = [{ title: "notes.txt", mediaType: "text/plain", base64: "aGk=" }];
  const item = owner.add("Queue", "epoch", "session", "steer text", files)!;
  assert.equal(owner.steerNow(item), false);
  assert.equal(owner.steerNow(item, true), true);
  const claimed = owner.claim(owner.list("epoch", "session")[0]!, { ...steer("key"), images: files })!;
  owner.sent(claimed.id);
  owner.reconcile({ status: "ok", epoch: "epoch", rows: [{ ...receipt("key", "Steer", "Failed"), message: "Policy refused" }], next: null });
  const failed = owner.list("epoch", "session")[0]!;
  assert.equal(failed.state, "failed");
  assert.equal(failed.images, files);
  assert.equal(failed.code, "Policy refused");
});

test("the sessions that have rows are named once, until their last row leaves", () => {
  const owner = createComposerQueue();
  assert.deepEqual(owner.sessions("epoch"), []);
  const first = owner.add("Queue", "epoch", "one", "first")!;
  owner.add("Steer", "epoch", "one", "steer");
  const other = owner.add("Queue", "epoch", "two", "other")!;
  owner.add("Queue", "older", "three", "of another host");
  assert.deepEqual(owner.sessions("epoch"), ["one", "two"]);
  assert.deepEqual(owner.sessions("older"), ["three"]);
  // A row that is being sent still needs its session; a session with no row left is not named.
  owner.claim(other, send("key"));
  assert.deepEqual(owner.sessions("epoch"), ["one", "two"]);
  owner.sent(other.id);
  owner.remove(first);
  assert.deepEqual(owner.sessions("epoch"), ["one"]);
});

test("the row shows one line, and the repeat count stays a whole number of at least one", () => {
  assert.equal(queuePreview("  first line\n\n  second\tline  "), "first line second line");
  assert.deepEqual([clampQueueCount(0), clampQueueCount(2.9), clampQueueCount(Number.NaN), clampQueueCount(100000)], [1, 2, 1, 999]);
});
