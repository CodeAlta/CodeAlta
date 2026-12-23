import test from "node:test";
import assert from "node:assert/strict";
import { copyTimelineMessage, messageCopyProblem } from "./messageCopy";
import type { TimelineItem } from "./timeline";
import type { MessageReader } from "./wholeMessage";

const item = { key: "42", textShortened: true, copyMarkdown: "visible start" } as TimelineItem;

test("Copy reads a shortened message even when it has not been expanded, and starts the write before the read ends", async () => {
  let finish!: (value: Awaited<ReturnType<MessageReader>>) => void;
  const reads: unknown[] = [], copies: string[] = [];
  const read: MessageReader = (offset, signal, purpose) => {
    reads.push([offset, signal.aborted, purpose]);
    return new Promise(resolve => { finish = resolve; });
  };
  let started = false;
  const copying = copyTimelineMessage(item, read, null, new AbortController().signal, async text => {
    started = true;
    copies.push(await text);
  });
  assert.equal(started, true, "the clipboard is opened during the click, not after fetching the message");
  assert.deepEqual(reads, [["42", false, "copy"]]);
  assert.deepEqual(copies, []);
  finish({ status: "ok", text: "visible start\nhidden end", complete: true });
  assert.equal(await copying, "copied");
  assert.deepEqual(copies, ["visible start\nhidden end"]);
});

test("Copy never falls back to a partial expansion, a missing reader, a failed read or an incomplete read", async () => {
  const copies: string[] = [];
  const write = async (text: string | Promise<string>) => { copies.push(await text); };
  const signal = new AbortController().signal;
  assert.equal(await copyTimelineMessage(item, null, null, signal, write), "unavailable");
  assert.equal(await copyTimelineMessage(item, async () => ({ status: "failed", reason: "missing_record" }), null, signal, write), "missing_record");
  assert.equal(await copyTimelineMessage(item, async () => { throw new Error("private read failure"); }, null, signal, write), "read_failed");
  assert.equal(await copyTimelineMessage(item, async () => ({ status: "ok", text: "partial", complete: false }), null, signal, write), "too_large");
  assert.deepEqual(copies, []);
  assert.equal(await copyTimelineMessage(item, async () => ({ status: "ok", text: "whole", complete: true }),
    { status: "ok", text: "expanded but partial", complete: false }, signal, write), "copied");
  assert.deepEqual(copies, ["whole"]);
});

test("Copy uses complete cached text and copies unshortened and live messages synchronously", async () => {
  const copies: (string | Promise<string>)[] = [];
  const write = async (text: string | Promise<string>) => { copies.push(text); };
  const signal = new AbortController().signal;
  const read: MessageReader = async () => { assert.fail("no fetch needed"); };
  assert.equal(await copyTimelineMessage(item, read, { status: "ok", text: "whole", complete: true }, signal, write), "copied");
  assert.equal(await copyTimelineMessage({ ...item, key: "live", textShortened: undefined }, read, null, signal, write), "copied");
  assert.deepEqual(copies, ["whole", "visible start"]);
});

test("Copy cancellation cannot write a late message, and failure reasons contain no source or exception text", async () => {
  const controller = new AbortController(), copies: string[] = [];
  const read: MessageReader = async () => {
    controller.abort();
    return { status: "ok", text: "private message", complete: true };
  };
  assert.equal(await copyTimelineMessage(item, read, null, controller.signal, async text => { copies.push(await text); }), "aborted");
  assert.deepEqual(copies, []);
  const signal = new AbortController().signal;
  const visible = { ...item, textShortened: undefined };
  for (const [name, reason] of [["NotAllowedError", "clipboard_denied"], ["SecurityError", "clipboard_security"],
    ["ClipboardUnavailableError", "clipboard_unavailable"], ["private error name", "clipboard_failed"]] as const) {
    const outcome = await copyTimelineMessage(visible, null, null, signal, async () => { throw Object.assign(new Error("private clipboard content"), { name }); });
    assert.equal(outcome, reason);
    assert.doesNotMatch(messageCopyProblem(reason), /private/);
  }
});
