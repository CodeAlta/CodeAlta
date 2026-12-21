import assert from "node:assert/strict";
import test from "node:test";
import { ClipboardLimitError, isImageOnlyHtml, needsFilePaste, readClipboardFiles, deliverHostDrop, dropSurface, hostDropEvent, readHostDrop, slideHostDropEvent, type HostDropDetail, type SlideHostDropDetail } from "./hostDrops";
import { AttachmentError, attachmentLimits } from "./promptImages";

const id = (n: number) => n.toString(16).padStart(32, "0");

test("a files-dropped notice is read only when it is well formed", () => {
  const drop = { x: 12, y: 30, folders: ["/home/me/docs"], files: [{ id: id(1), name: "notes.txt", size: 5 }] };
  assert.deepEqual(readHostDrop(drop), drop);
  for (const value of [null, undefined, 7, {}, { ...drop, x: "12" }, { ...drop, y: Number.NaN }, { ...drop, folders: [], files: [] },
    { ...drop, folders: [""] }, { ...drop, folders: ["/a\0b"] }, { ...drop, folders: "/home" }, { ...drop, files: [{ id: "x", name: "a", size: 1 }] },
    { ...drop, files: [{ id: id(1), name: " ", size: 1 }] }, { ...drop, files: [{ id: id(1), name: "a", size: -1 }] },
    { ...drop, files: [{ id: id(1), name: "a", size: 1.5 }] }, { ...drop, files: [null] },
    { ...drop, folders: Array.from({ length: 257 }, (_, n) => `/f${n}`) }])
    assert.equal(readHostDrop(value), null, JSON.stringify(value));
});

test("only a trusted Linux paste of files or an image without text needs the native clipboard", () => {
  const uri = ["text/uri-list"];
  assert.equal(needsFilePaste(true, uri, 0, "Linux x86_64"), true);
  assert.equal(needsFilePaste(false, uri, 0, "Linux"), false);
  for (const platform of ["Win32", "MacIntel"])
    assert.equal(needsFilePaste(true, uri, 0, platform), false);
  assert.equal(needsFilePaste(true, uri, 1, "Linux"), false);
  for (const types of [["image/png"], ["text/html", "image/png"], ["Files"], []])
    assert.equal(needsFilePaste(true, types, 0, "Linux"), true);
  assert.equal(needsFilePaste(true, ["image/png"], 1, "Linux"), false);
  assert.equal(needsFilePaste(false, ["image/png"], 0, "Linux"), false);
  assert.equal(needsFilePaste(true, ["image/png"], 0, "Win32"), false);
  for (const types of [["text/plain"], ["text/plain", ...uri], ["text/html", ...uri], ["text/plain", "image/png"], ["text/html"]])
    assert.equal(needsFilePaste(true, types, 0, "Linux"), false);
});

test("a Linux paste of an image copied from a web page needs the native clipboard, rich text does not", () => {
  const copiedImage = '<meta http-equiv="content-type" content="text/html; charset=utf-8"><img src="https://images.example.com/cat.jpg" alt="A cat">';
  assert.equal(needsFilePaste(true, ["text/html"], 0, "Linux x86_64", copiedImage), true);
  assert.equal(needsFilePaste(true, ["text/html"], 0, "Win32", copiedImage), false);
  assert.equal(needsFilePaste(false, ["text/html"], 0, "Linux", copiedImage), false);
  assert.equal(needsFilePaste(true, ["text/html", "text/plain"], 0, "Linux", copiedImage), false);
  assert.equal(needsFilePaste(true, ["text/html"], 0, "Linux", "<p>Release notes</p>"), false);
  assert.equal(needsFilePaste(true, ["text/html"], 0, "Linux", '<p>See <img src="chart.png"> for the totals</p>'), false);
});

test("only HTML that shows nothing but images counts as a copied image", () => {
  assert.equal(isImageOnlyHtml('<img src="a.png">'), true);
  assert.equal(isImageOnlyHtml('<html><body><!--StartFragment--><div>&nbsp;<img src="a.png"/></div><!--EndFragment--></body></html>'), true);
  assert.equal(isImageOnlyHtml('<style>p { color: red }</style><img src="a.png">'), true);
  assert.equal(isImageOnlyHtml(""), false);
  assert.equal(isImageOnlyHtml("<p>No picture here</p>"), false);
  assert.equal(isImageOnlyHtml('<figure><img src="a.png"><figcaption>Sales by month</figcaption></figure>'), false);
});

test("a native paste reads files by id in order and stops when the draft changes", async () => {
  const files = [1, 2].map(n => ({ id: id(n), name: n + ".txt", size: 1 }));
  const read = async (request: { id: string }) => ({ status: "ok", mediaType: "text/plain", base64: btoa(request.id.slice(-1)) });
  const result = await readClipboardFiles(files, read, () => true);
  assert.deepEqual(result.map(file => file.title), ["1.txt", "2.txt"]);
  assert.deepEqual(result.map(file => atob(file.base64)), ["1", "2"]);
  let current = true;
  const stale = await readClipboardFiles(files, async request => {
    assert.equal(request.id, id(1));
    current = false;
    return read(request);
  }, () => current);
  assert.deepEqual(stale, []);
  current = true;
  const duringConversion = await readClipboardFiles(files, read, () => current, 0, async file => {
    current = false;
    return { title: file.name, mediaType: file.type, base64: btoa("1") };
  });
  assert.deepEqual(duringConversion, []);
});

test("clipboard files outside attachment limits are not opened", async () => {
  let reads = 0;
  for (const size of [0, attachmentLimits.fileBytes + 1]) {
    await assert.rejects(readClipboardFiles([{ id: id(1), name: "file", size }], async () => { reads++; }, () => true), AttachmentError);
  }
  await assert.rejects(
    readClipboardFiles([{ id: id(1), name: "file.txt", size: 10 }], async () => { reads++; }, () => true, attachmentLimits.totalBytes - 5),
    ClipboardLimitError,
  );
  assert.equal(reads, 0);
});

test("a native paste budgets the converted PNG, not the source file, before reading the next file", async () => {
  const items = [{ id: id(1), name: "shot.bmp", size: 8 }, { id: id(2), name: "notes.txt", size: 1 }];
  const reads: string[] = [];
  const read = async ({ id: key }: { id: string }) => {
    reads.push(key);
    return key === id(1) ? { status: "ok", mediaType: "image/bmp", base64: btoa("12345678") }
      : { status: "ok", mediaType: "text/plain", base64: btoa("a") };
  };
  const normalize = async (file: File) => ({
    title: file.name, mediaType: file.type === "image/bmp" ? "image/png" : file.type,
    base64: file.type === "image/bmp" ? btoa("png") : btoa(await file.text()),
  });
  const result = await readClipboardFiles(items, read, () => true, attachmentLimits.totalBytes - 4, normalize);
  assert.deepEqual(result.map(file => atob(file.base64)), ["png", "a"]);
  reads.length = 0;
  await assert.rejects(readClipboardFiles(items, read, () => true, attachmentLimits.totalBytes - 3, normalize), ClipboardLimitError);
  assert.deepEqual(reads, [id(1)]);
  const textOnly = await readClipboardFiles(items, read, () => true, attachmentLimits.totalBytes - 1,
    async file => file.type === "image/bmp" ? null : normalize(file));
  assert.deepEqual(textOnly.map(file => file.title), ["notes.txt"]);
});

test("an unreadable clipboard file does not report a folder AttachmentError", async () => {
  await assert.rejects(
    readClipboardFiles([{ id: id(1), name: "gone.txt", size: 4 }], async () => ({ status: "failed", name: "gone.txt" }), () => true),
    error => error instanceof Error && !(error instanceof AttachmentError),
  );
});

// A page of plain objects: a body with two panes, each with a transcript and a composer surface, and a dialog.
function page({ hidden = false, onePane = false } = {}) {
  type Node = { name: string; classes: string[]; role?: string; children: Node[]; parentElement: Node | null; shown: boolean; isConnected: boolean;
    dataset: Record<string, string>;
    events: CustomEvent[]; closest: (selector: string) => Node | null; matches: (selector: string) => boolean;
    querySelectorAll: (selector: string) => Node[]; getClientRects: () => { length: number }; dispatchEvent: (event: Event) => boolean };
  const make = (name: string, classes: string[], children: Node[] = [], role?: string): Node => {
    const node: Node = { name, classes, role, children, parentElement: null, shown: true, isConnected: true, dataset: {}, events: [],
      matches: selector => selector === ".prompt-surface" ? classes.includes("prompt-surface") : selector.includes("dialog") ? role === "dialog" : false,
      closest: selector => { for (let current: Node | null = node; current; current = current.parentElement) if (current.matches(selector)) return current; return null; },
      querySelectorAll: selector => node.children.flatMap(child => [...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector)]),
      getClientRects: () => ({ length: node.shown ? 1 : 0 }),
      dispatchEvent: event => { node.events.push(event as CustomEvent); return true; } };
    for (const child of children) child.parentElement = node;
    return node;
  };
  const left = { transcript: make("left-transcript", []), surface: make("left-surface", ["prompt-surface"]) };
  const right = { transcript: make("right-transcript", []), surface: make("right-surface", ["prompt-surface"]) };
  const dialogButton = make("dialog-button", []);
  const sidebar = make("sidebar", []);
  const panes = onePane ? [make("left-pane", [], [left.transcript, left.surface])]
    : [make("left-pane", [], [left.transcript, left.surface]), make("right-pane", [], [right.transcript, right.surface])];
  make("body", [], [sidebar, ...panes, make("dialog", [], [dialogButton], "dialog")]);
  if (hidden) right.surface.shown = false;
  const at: Record<string, Node> = { "1,1": left.transcript, "1,2": left.surface, "2,1": right.transcript, "2,2": right.surface, "0,0": sidebar, "9,9": dialogButton };
  const root = { elementFromPoint: (x: number, y: number) => at[`${x},${y}`] ?? null } as unknown as Document;
  return { root, left, right };
}

test("a host drop goes to the composer under its point, or to the one of the pane under it", () => {
  const { root, left, right } = page();
  assert.equal(dropSurface(root, 1, 2), left.surface);
  assert.equal(dropSurface(root, 2, 2), right.surface);
  assert.equal(dropSurface(root, 1, 1), left.surface, "The transcript of a pane leads to its composer.");
  assert.equal(dropSurface(root, 2, 1), right.surface);
  assert.equal(dropSurface(root, 0, 0), null, "Between two panes there is no composer to choose.");
  assert.equal(dropSurface(root, 9, 9), null, "A dialog takes nothing.");
  assert.equal(dropSurface(root, 5, 5), null);
  const one = page({ onePane: true });
  assert.equal(dropSurface(one.root, 0, 0), one.left.surface, "With one pane, any point outside a dialog leads to its composer.");
  const hidden = page({ hidden: true });
  assert.equal(dropSurface(hidden.root, 0, 0), hidden.left.surface, "A composer that is not shown (another tab) does not count.");
  assert.equal(dropSurface(hidden.root, 2, 2), null);
});

test("a host drop reads each file once and gives the files and the folders to the composer", async () => {
  const { root, left } = page();
  const reads: string[] = [];
  const replies: Record<string, unknown> = {
    [id(1)]: { status: "ok", name: "notes.txt", mediaType: "text/plain", base64: btoa("hello") },
    [id(2)]: { status: "failed", name: "gone.txt" },
    [id(3)]: { status: "too_large", name: "grown.bin" },
    [id(5)]: { status: "ok", name: "bad.txt", mediaType: "text/plain", base64: "%%%" },
  };
  const result = await deliverHostDrop({ x: 1, y: 1, folders: ["/home/me/docs"], files: [
    { id: id(1), name: "notes.txt", size: 5 }, { id: id(2), name: "gone.txt", size: 3 }, { id: id(3), name: "grown.bin", size: 9 },
    { id: id(4), name: "huge.bin", size: attachmentLimits.fileBytes + 1 }, { id: id(5), name: "bad.txt", size: 3 }, { id: id(6), name: "thrown.txt", size: 3 }] },
  async ({ id: read }) => { reads.push(read); if (read === id(6)) throw new Error("closed"); return replies[read]; }, root);
  assert.equal(result.delivered, true);
  assert.deepEqual(result.problems, [{ name: "gone.txt", reason: "unreadable" }, { name: "grown.bin", reason: "too_large" },
    { name: "huge.bin", reason: "too_large" }, { name: "bad.txt", reason: "unreadable" }, { name: "thrown.txt", reason: "unreadable" }]);
  assert.deepEqual(reads, [id(1), id(2), id(3), id(5), id(6)], "A file larger than an attachment is not read.");
  const [event] = left.surface.events;
  assert.equal(event.type, hostDropEvent);
  const detail = event.detail as HostDropDetail;
  assert.deepEqual(detail.folders, ["/home/me/docs"]);
  assert.deepEqual(detail.files.map(file => [file.name, file.type, file.size]), [["notes.txt", "text/plain", 5]]);
  assert.equal(await detail.files[0].text(), "hello");
});

test("a host drop where no composer is reads nothing", async () => {
  const { root } = page();
  const reads: string[] = [];
  assert.deepEqual(await deliverHostDrop({ x: 0, y: 0, folders: [], files: [{ id: id(1), name: "a.txt", size: 1 }] },
    async ({ id: read }) => { reads.push(read); return {}; }, root), { delivered: false, problems: [] });
  assert.deepEqual(reads, []);
});

// A drop is read within what the prompt under it can still take (`data-attached-bytes` of its surface): the page never
// holds more than the limit of a prompt, whatever the number of files dropped.
test("a host drop reads its files within the total of the prompt, and says which were left out", async () => {
  const { root, left } = page();
  const mib = 1024 * 1024;
  left.surface.dataset.attachedBytes = String(attachmentLimits.totalBytes - 4 * mib);
  const content = (size: number) => btoa("a".repeat(size));
  const replies: Record<string, unknown> = {
    [id(1)]: { status: "ok", mediaType: "text/plain", base64: content(3 * mib) },
    [id(3)]: { status: "ok", mediaType: "text/plain", base64: content(mib - 5) },
    [id(4)]: { status: "ok", mediaType: "text/plain", base64: content(10) },
  };
  const reads: string[] = [];
  const result = await deliverHostDrop({ x: 1, y: 2, folders: [], files: [
    { id: id(1), name: "three.txt", size: 3 * mib }, { id: id(2), name: "two.txt", size: 2 * mib },
    { id: id(3), name: "one.txt", size: mib - 5 }, { id: id(4), name: "grew.txt", size: 0 }] },
  async ({ id: read }) => { reads.push(read); return replies[read]; }, root);
  assert.deepEqual(result.problems, [{ name: "two.txt", reason: "over_total" }, { name: "grew.txt", reason: "over_total" }]);
  assert.deepEqual(reads, [id(1), id(3), id(4)], "A file larger than what is left is not read.");
  const detail = left.surface.events[0].detail as HostDropDetail;
  assert.deepEqual(detail.files.map(file => [file.name, file.size]), [["three.txt", 3 * mib], ["one.txt", mib - 5]]);
});

test("a host drop of many large files reads only what one prompt takes", async () => {
  const { root } = page();
  const full = btoa("b".repeat(attachmentLimits.fileBytes));
  const reads: string[] = [];
  const files = Array.from({ length: 256 }, (_, n) => ({ id: id(n + 1), name: `part${n}.bin`, size: attachmentLimits.fileBytes }));
  const result = await deliverHostDrop({ x: 1, y: 2, folders: [], files },
    async ({ id: read }) => { reads.push(read); return { status: "ok", mediaType: "application/octet-stream", base64: full }; }, root);
  const fit = Math.floor(attachmentLimits.totalBytes / attachmentLimits.fileBytes);
  assert.equal(reads.length, fit);
  assert.equal(result.problems.length, 256 - fit);
  assert.ok(result.problems.every(problem => problem.reason === "over_total"));
});

// An image is attached as a PNG, which the total of the prompt counts, as for an image dropped on the page: a BMP that
// would not fit fits once converted. Only the converted image is kept, so that the page never holds more than the total.
test("a host drop counts an image by the PNG it becomes, and stops reading once the prompt is full", async () => {
  const { root, left } = page();
  const mib = 1024 * 1024;
  left.surface.dataset.attachedBytes = String(attachmentLimits.totalBytes - mib);
  const bmp = 1_920_054, png = 15_772;
  const replies: Record<string, unknown> = {
    [id(1)]: { status: "ok", mediaType: "image/bmp", base64: btoa("B".repeat(bmp)) },
    [id(3)]: { status: "ok", mediaType: "text/plain", base64: btoa("c".repeat(mib - png)) },
  };
  const reads: string[] = [];
  const result = await deliverHostDrop({ x: 1, y: 2, folders: [], files: [
    { id: id(1), name: "shot.bmp", size: bmp }, { id: id(2), name: "notes.txt", size: 2 * mib },
    { id: id(3), name: "rest.txt", size: mib - png }, { id: id(4), name: "late.png", size: 10 }] },
  async ({ id: read }) => { reads.push(read); return replies[read]; }, root,
  async file => file.type === "image/bmp"
    ? { title: file.name, mediaType: "image/png", base64: btoa("P".repeat(png)) }
    : { title: file.name, mediaType: file.type, base64: btoa(await file.text()) });
  assert.deepEqual(reads, [id(1), id(3)], "A file that is not an image and does not fit is not read, nor any once the prompt is full.");
  assert.deepEqual(result.problems, [{ name: "notes.txt", reason: "over_total" }, { name: "late.png", reason: "over_total" }]);
  const detail = left.surface.events[0].detail as HostDropDetail;
  assert.deepEqual(detail.files.map(file => [file.name, file.type, file.size]), [["shot.bmp", "image/png", png], ["rest.txt", "text/plain", mib - png]]);
});

test("a host drop of an image onto a focused slide stage delivers it to the slide target", async () => {
  const events: CustomEvent[] = [];
  const slideEl = {
    isConnected: true,
    getClientRects: () => [{ width: 800, height: 450 }],
    closest: (selector: string) => selector === "[data-slide-drop-target]" ? slideEl : null,
    dispatchEvent: (event: CustomEvent) => { events.push(event); return true; },
  };
  const root = { elementFromPoint: () => slideEl } as unknown as Document;
  const res = await deliverHostDrop(
    { x: 100, y: 100, folders: [], files: [{ id: id(7), name: "hero.png", size: 12 }, { id: id(8), name: "readme.txt", size: 5 }] },
    async () => ({ status: "ok", mediaType: "image/png", base64: btoa("PNGDATA") }),
    root,
  );
  assert.equal(res.delivered, true);
  assert.equal(events.length, 1);
  assert.equal(events[0].type, slideHostDropEvent);
  const detail = events[0].detail as SlideHostDropDetail;
  assert.deepEqual(detail.files, [{ name: "hero.png", base64: btoa("PNGDATA") }]);
});
