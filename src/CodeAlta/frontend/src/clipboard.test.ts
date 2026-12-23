import test from "node:test";
import assert from "node:assert/strict";
import { copyText } from "./clipboard";

test("a promised clipboard item opens the clipboard before its text resolves", async () => {
  let finish!: (text: string) => void, opened = false;
  const copied: string[] = [];
  class Item {
    readonly data: Record<string, Promise<Blob>>;
    constructor(data: Record<string, Promise<Blob>>) { this.data = data; }
  }
  const window = { Blob, ClipboardItem: Item, navigator: { clipboard: {
    async write(items: Item[]) { opened = true; copied.push(await (await items[0].data["text/plain"]).text()); },
    async writeText() { assert.fail("asynchronous text must keep the original gesture"); },
  } } } as unknown as Window & typeof globalThis;
  const writing = copyText(window, new Promise(resolve => { finish = resolve; }));
  assert.equal(opened, true);
  assert.deepEqual(copied, []);
  finish("whole text");
  await writing;
  assert.deepEqual(copied, ["whole text"]);
});

test("clipboard failures and rejected text promises are observed even if opening the clipboard throws", async () => {
  const failure = new Error("text unavailable");
  const noClipboard = { navigator: {} } as Window & typeof globalThis;
  await assert.rejects(copyText(noClipboard, Promise.reject(failure)), { name: "ClipboardUnavailableError" });
  const window = { Blob, ClipboardItem: class { constructor() { throw new DOMException("denied", "NotAllowedError"); } },
    navigator: { clipboard: { write() { assert.fail("no item"); } } } } as unknown as Window & typeof globalThis;
  await assert.rejects(copyText(window, Promise.reject(failure)), { name: "NotAllowedError" });
});

test("plain text writes immediately and a browser without ClipboardItem uses writeText", async () => {
  const copies: string[] = [];
  const window = { navigator: { clipboard: { async writeText(text: string) { copies.push(text); } } } } as unknown as Window & typeof globalThis;
  const plain = copyText(window, "ready");
  assert.deepEqual(copies, ["ready"]);
  await plain;
  await copyText(window, Promise.resolve("loaded"));
  assert.deepEqual(copies, ["ready", "loaded"]);
});
