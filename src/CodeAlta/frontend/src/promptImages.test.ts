import test from "node:test";
import assert from "node:assert/strict";
import { allowsAttachments, AttachmentError, attachmentBytes, attachmentLimits, attachmentLink, createImageDrafts, fileTitle, freezeImages, isImageAttachment, isLinkAttachment, linkAttachment, pngHeader, readAttachedFile, readComposerFile, readPastedImage, stripPngMetadata, validImages, withLinkAttachments } from "./promptImages";
import { captureSubmission } from "./sessionOperations";
import { deflateSync } from "node:zlib";

test("remote attachments require a positive feature advertisement", () => {
  assert.equal(allowsAttachments(false), true);
  assert.equal(allowsAttachments(true), false);
  assert.equal(allowsAttachments(true, false), false);
  assert.equal(allowsAttachments(true, true), true);
});

test("paste decodes clipboard raster formats before validating the normalized PNG", async () => {
  const chunk = (type: string, data: Buffer) => {
    const result = Buffer.alloc(data.length + 12);
    result.writeUInt32BE(data.length); result.write(type, 4); data.copy(result, 8);
    let crc = 0xffffffff;
    for (const byte of result.subarray(4, -4)) {
      crc ^= byte;
      for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ (crc & 1 ? 0xedb88320 : 0);
    }
    result.writeUInt32BE(~crc >>> 0, result.length - 4);
    return result;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(1); header.writeUInt32BE(1, 4); header[8] = 8; header[9] = 6;
  const signature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
  const chunks = [chunk("IHDR", header), chunk("IDAT", deflateSync(Buffer.from([0, 255, 0, 0, 255]))), chunk("IEND", Buffer.alloc(0))];
  const normalized = Buffer.concat([signature, ...chunks]);
  const clipboardPng = Buffer.concat([signature, chunks[0], chunk("tEXt", Buffer.from("Software\0Clipboard")), ...chunks.slice(1)]);
  assert.throws(() => pngHeader(clipboardPng), "the former parser rejects this valid metadata-bearing PNG");
  const oldBitmap = Object.getOwnPropertyDescriptor(globalThis, "createImageBitmap");
  const oldDocument = Object.getOwnPropertyDescriptor(globalThis, "document");
  let closed = 0; let decoded: Blob | undefined; let drawn = 0;
  Object.defineProperty(globalThis, "createImageBitmap", { configurable: true, value: async (blob: Blob) => {
    decoded = blob;
    return { width: 1, height: 1, close: () => closed++ };
  } });
  Object.defineProperty(globalThis, "document", { configurable: true, value: {
    createElement: (tag: string) => {
      assert.equal(tag, "canvas");
      return { width: 0, height: 0, getContext: () => ({ drawImage: () => drawn++ }),
        toDataURL: () => `data:image/png;base64,${normalized.toString("base64")}` };
    },
  } });
  try {
    for (const type of ["image/png", "image/jpeg", "image/jpg", "image/webp", "image/gif", "image/bmp", "image/x-ms-bmp"]) {
      const file = new File([clipboardPng], "clipboard", { type });
      const image = await readPastedImage(file, "Screenshot");
      assert.equal(decoded, file, "browser receives the original clipboard file, without subset prevalidation");
      assert.deepEqual(image, { title: "Screenshot", mediaType: "image/png", base64: normalized.toString("base64") });
      assert.ok(Object.isFrozen(image));
    }
    assert.equal(closed, 7); assert.equal(drawn, 7);
    // The host distinguishes an unnamed clipboard image from a file-manager copy with the same name.
    const namedImage = new File([clipboardPng], "image.png", { type: "image/png" });
    assert.equal((await readComposerFile(namedImage, false)).title, "image.png");
    assert.equal((await readComposerFile(namedImage, true)).title, "image-1");
    assert.equal((await readComposerFile(new File([clipboardPng], "diagram.png", { type: "image/png" }), true)).title, "diagram.png");
    await assert.rejects(readPastedImage(new File(["<svg/>"], "vector", { type: "image/svg+xml" }), "Image"));
    Object.defineProperty(globalThis, "document", { configurable: true, value: { createElement: () => ({ getContext: () => null }) } });
    await assert.rejects(readPastedImage(new File([clipboardPng], "clipboard", { type: "image/png" }), "Image"));
    assert.equal(closed, 11, "failed conversion still releases the decoded bitmap");
  } finally {
    if (oldBitmap) Object.defineProperty(globalThis, "createImageBitmap", oldBitmap); else Reflect.deleteProperty(globalThis, "createImageBitmap");
    if (oldDocument) Object.defineProperty(globalThis, "document", oldDocument); else Reflect.deleteProperty(globalThis, "document");
  }
});

test("local handoff reserves capacity before persistence and never consumes source images", () => {
  const owner = createImageDrafts();
  const image = { title: "Original", mediaType: "image/png", base64: "AA==" };
  owner.replace("source", owner.get("source"), [image]);
  const original = owner.get("source");
  let writes = 0;
  assert.equal(owner.copyToEmpty("source", original, "target", () => { writes++; return false; }), false);
  assert.equal(owner.get("source"), original);
  assert.equal(owner.get("target").length, 0);
  assert.equal(owner.copyToEmpty("source", original, "target", () => {
    writes++;
    assert.equal(owner.replace("target", owner.get("target"), [image]), false, "reservation excludes reentrant destination writes");
    return true;
  }), true);
  assert.deepEqual(owner.get("target"), original);
  assert.equal(owner.get("source"), original);
  assert.equal(owner.copyToEmpty("source", original, "target", () => { writes++; return true; }), false);
  for (let i = 0; i < 6; i++) owner.replace(`full${i}`, owner.get(`full${i}`), [image]);
  assert.equal(owner.copyToEmpty("source", original, "overflow", () => { writes++; return true; }), false);
  assert.equal(writes, 2, "occupied/capacity refusal precedes text storage");
});

test("image-only capture preserves truly empty text and titles without admitting blank text-only or whitespace", () => {
  const selection = { providerKey: "p", agentPromptId: "default", modelId: "image", reasoningEffort: null };
  const images = [{ title: "Settings / image", mediaType: "image/png", base64: "AA==" }];
  const captured = captureSubmission("e", "s", "", "k", selection, null, images);
  assert.ok(captured);
  assert.equal(captured.text, "");
  images[0].title = "changed";
  assert.equal(captured.images![0].title, "Settings / image");
  assert.equal(captureSubmission("e", "s", "", "k", selection, null, []), null);
  assert.equal(captureSubmission("e", "s", " \n\t", "k", selection, null, images), null);
  assert.equal(captureSubmission("e", "s", "", "k", null, null, images), null);
});

test("local image copy rejects source ABA, pending destination reads and storage uncertainty", () => {
  const owner = createImageDrafts();
  const image = { title: "original", mediaType: "image/png", base64: "AA==" };
  owner.replace("source", owner.get("source"), [image]);
  const captured = owner.get("source");
  const finish = owner.beginRead("destination")!;
  assert.equal(owner.copyToEmpty("source", captured, "destination", () => assert.fail("pending read cannot persist text")), false);
  finish();
  assert.equal(owner.copyToEmpty("source", captured, "destination", () => {
    assert.equal(owner.beginRead("destination"), null);
    throw Error("text storage may have written before throwing");
  }), false);
  assert.equal(owner.get("source"), captured);
  assert.equal(owner.get("destination").length, 0);
  owner.replace("source", captured, [{ ...image, title: "new" }]);
  owner.replace("source", owner.get("source"), captured);
  assert.equal(owner.copyToEmpty("source", captured, "destination", () => assert.fail("stale capture cannot persist")), false);
});

test("image draft replacement is bounded, immutable and exact-revision fenced", () => {
  const owner = createImageDrafts();
  const empty = owner.get("a");
  const image = { title: "Image 1", mediaType: "image/png", base64: "AA==" };
  const frozen = freezeImages([image]);
  assert.equal(owner.replace("a", empty, frozen), true);
  image.title = "mutated";
  assert.equal(owner.get("a")[0].title, "Image 1");
  assert.equal(owner.replace("a", empty, []), false);
  assert.deepEqual(owner.get("b"), []);
  for (let index = 0; index < 7; index++) assert.equal(owner.replace(`s${index}`, owner.get(`s${index}`), frozen), true);
  assert.equal(owner.replace("overflow", owner.get("overflow"), frozen), false);
  assert.equal(owner.replace("a", owner.get("a"), []), true);
  assert.equal(owner.replace("overflow", owner.get("overflow"), frozen), true);
});

test("the PNG a canvas wrote is given without the metadata the canvas added to it", async () => {
  const chunk = (type: string, data: Buffer) => {
    const result = Buffer.alloc(data.length + 12);
    result.writeUInt32BE(data.length); result.write(type, 4); data.copy(result, 8);
    let crc = 0xffffffff;
    for (const byte of result.subarray(4, -4)) {
      crc ^= byte;
      for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ (crc & 1 ? 0xedb88320 : 0);
    }
    result.writeUInt32BE(~crc >>> 0, result.length - 4);
    return result;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(1); header.writeUInt32BE(1, 4); header[8] = 8; header[9] = 6;
  const signature = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
  const ihdr = chunk("IHDR", header); const srgb = chunk("sRGB", Buffer.from([0]));
  const idat = chunk("IDAT", deflateSync(Buffer.from([0, 255, 0, 0, 255]))); const iend = chunk("IEND", Buffer.alloc(0));
  // WebKit, the web view of the macOS application, writes an eXIf chunk in the PNG of a canvas.
  const webkit = Buffer.concat([signature, ihdr, srgb, chunk("eXIf", Buffer.alloc(68, 1)), idat, chunk("tEXt", Buffer.from("a\0b")), iend]);
  const narrow = Buffer.concat([signature, ihdr, srgb, idat, iend]);
  assert.throws(() => pngHeader(webkit), "the host accepts no such chunk");
  assert.deepEqual(Buffer.from(stripPngMetadata(webkit)), narrow);
  assert.equal(stripPngMetadata(narrow), narrow, "a PNG without such a chunk is given as it is");
  // A chunk a decoder cannot skip is not removed: the PNG stays one the header check refuses.
  const palette = Buffer.concat([signature, ihdr, chunk("PLTE", Buffer.alloc(3)), idat, iend]);
  assert.equal(stripPngMetadata(palette), palette);
  assert.throws(() => pngHeader(palette));
  for (const bytes of [new Uint8Array(), new TextEncoder().encode("<svg/>"), webkit.subarray(0, webkit.length - 5)])
    assert.equal(stripPngMetadata(bytes), bytes, "what is not a whole PNG is left to the header check");

  const oldBitmap = Object.getOwnPropertyDescriptor(globalThis, "createImageBitmap");
  const oldDocument = Object.getOwnPropertyDescriptor(globalThis, "document");
  Object.defineProperty(globalThis, "createImageBitmap", { configurable: true, value: async () => ({ width: 1, height: 1, close: () => {} }) });
  Object.defineProperty(globalThis, "document", { configurable: true, value: {
    createElement: () => ({ width: 0, height: 0, getContext: () => ({ drawImage: () => {} }), toDataURL: () => `data:image/png;base64,${webkit.toString("base64")}` }),
  } });
  try {
    const image = await readPastedImage(new File([webkit], "clipboard", { type: "image/png" }), "Screenshot");
    assert.deepEqual(image, { title: "Screenshot", mediaType: "image/png", base64: narrow.toString("base64") });
  } finally {
    if (oldBitmap) Object.defineProperty(globalThis, "createImageBitmap", oldBitmap); else Reflect.deleteProperty(globalThis, "createImageBitmap");
    if (oldDocument) Object.defineProperty(globalThis, "document", oldDocument); else Reflect.deleteProperty(globalThis, "document");
  }
});

test("PNG preview header refuses malformed and non-raster payloads regardless of size", () => {
  for (const bytes of [new Uint8Array(), new Uint8Array(65_537), new TextEncoder().encode("<svg/>")])
    assert.throws(() => pngHeader(bytes));
});

test("pending image reads are bounded and cannot overlap the same draft", () => {
  const owner = createImageDrafts();
  const releases = Array.from({ length: 8 }, (_, index) => owner.beginRead(String(index))!);
  assert.ok(releases.every(Boolean));
  assert.equal(owner.beginRead("0"), null);
  assert.equal(owner.beginRead("overflow"), null);
  releases[0](); assert.ok(owner.beginRead("overflow"));
});

test("title replacement uses exact snapshots, rejects invalid metadata and fences ABA", () => {
  const owner = createImageDrafts();
  const key = "scope";
  owner.replace(key, owner.get(key), [{ title: "Original", mediaType: "image/png", base64: "AA==" }]);
  const original = owner.get(key);
  for (const title of ["", "  ", "x".repeat(81), "bad\nname", "bad\u0085name"])
    assert.equal(owner.replace(key, original, [{ ...original[0], title }]), false);
  assert.equal(owner.replace(key, original, [{ ...original[0], title: "日本語 / local" }]), true);
  assert.equal(original[0].title, "Original");
  assert.equal(owner.replace(key, owner.get(key), original), true);
  assert.notEqual(owner.get(key), original, "returning to the same title never revives an old paste snapshot");
  assert.equal(owner.replace(key, original, []), false);
  assert.equal(owner.replace("replacement scope", original, []), false);
});

test("image requests preserve metadata without the former text and total-byte limits", () => {
  const images = [65_536, 32_768].map(size => ({ title: "漢".repeat(80), mediaType: "image/png", base64: btoa("a".repeat(size)) }));
  const selection = { providerKey: "p".repeat(256), agentPromptId: "a".repeat(256), modelId: "m".repeat(256), reasoningEffort: null };
  const captured = captureSubmission("e".repeat(64), "s".repeat(256), "\u0001".repeat(4096), "k".repeat(256), selection,
    { projectId: "p".repeat(256), projectPath: "\u0001".repeat(4096) }, images)!;
  assert.ok(captured);
  assert.ok(new TextEncoder().encode(JSON.stringify(captured)).length < 200 * 1024, "leave at least 8 KiB for the existing bridge envelope");
  images[0].title = "changed";
  assert.notEqual(captured.images![0].title, images[0].title);
  assert.ok(captureSubmission("e", "s", "x".repeat(32768), "k", selection, null, images));
  assert.ok(captureSubmission("e", "s", "x", "k", selection, null, [...images, images[1]]));
  assert.equal(captureSubmission("e", "s", "x".repeat(32769), "k", selection, null, images), null);
});

test("ordinary multi-megabyte images and more than three attachments remain in the draft", () => {
  const owner = createImageDrafts();
  const image = { title: "Screenshot", mediaType: "image/png", base64: btoa("a".repeat(2_000_000)) };
  assert.equal(owner.replace("draft", owner.get("draft"), [image, image, image, image]), true);
  assert.equal(owner.get("draft").length, 4);
});

test("a file of any type is an attachment beside the images, with a plain name and a bounded size", () => {
  const pdf = { title: "report.pdf", mediaType: "application/pdf", base64: btoa("%PDF-1.4") };
  const image = { title: "Shot / local", mediaType: "image/png", base64: "AA==" };
  assert.equal(validImages([image, pdf]), true);
  assert.equal(isImageAttachment(image), true);
  assert.equal(isImageAttachment(pdf), false);
  for (const invalid of [{ ...pdf, title: "folder/report.pdf" }, { ...pdf, title: "a\\b.pdf" }, { ...pdf, mediaType: "pdf" },
    { ...pdf, mediaType: "text/plain; charset=utf-8" }, { ...pdf, base64: "" }, { ...pdf, base64: "A" },
    { ...pdf, base64: btoa("a".repeat(attachmentLimits.fileBytes + 1)) }])
    assert.equal(validImages([invalid]), false, JSON.stringify({ ...invalid, base64: invalid.base64.slice(0, 8) }));
  assert.equal(validImages([{ ...pdf, base64: btoa("a".repeat(attachmentLimits.fileBytes)) }]), true);
  assert.equal(attachmentBytes([pdf, { ...pdf, base64: "AAAA" }]), 8 + 3, "%PDF-1.4 is 8 bytes.");
  const owner = createImageDrafts();
  assert.equal(owner.replace("draft", owner.get("draft"), [image, pdf]), true);
});

test("the name of a file is its title, cut to 80 characters with its extension kept", () => {
  assert.equal(fileTitle("report.pdf"), "report.pdf");
  assert.equal(fileTitle(" a/b\\c\u0007.txt "), "abc.txt");
  assert.equal(fileTitle(""), "file");
  const long = fileTitle("x".repeat(100) + ".docx");
  assert.equal(long.length, 80);
  assert.ok(long.endsWith("….docx"));
  assert.equal(fileTitle("y".repeat(100)).length, 80);
});

test("an attached file is read as it is, and an image the page cannot decode is attached as a file", async () => {
  const text = await readAttachedFile(new File(["hello"], "notes.txt", { type: "text/plain" }), null);
  assert.deepEqual(text, { title: "notes.txt", mediaType: "text/plain", base64: btoa("hello") });
  const unknown = await readAttachedFile(new File([new Uint8Array([0, 1, 2])], "data", { type: "" }), null);
  assert.equal(unknown.mediaType, "application/octet-stream");
  // No image decoder here: the image is kept as a file rather than refused.
  const picture = await readAttachedFile(new File([new Uint8Array([1, 2, 3])], "photo.png", { type: "image/png" }), "Image 1");
  assert.deepEqual(picture, { title: "photo.png", mediaType: "application/octet-stream", base64: btoa("\u0001\u0002\u0003") });
  assert.equal(validImages([text, unknown, picture]), true);
  await assert.rejects(readAttachedFile(new File([], "empty.txt", { type: "text/plain" }), null), AttachmentError);
});

test("audio previews normalize browser media types and infer only unambiguous file extensions", async () => {
  for (const [type, name, expected] of [
    ["audio/x-wav", "clip", "audio/wav"], ["audio/wave", "clip", "audio/wav"], ["audio/vnd.wave", "clip", "audio/wav"],
    ["audio/mp3", "clip", "audio/mpeg"], ["audio/m4a", "clip", "audio/mp4"], ["audio/x-m4a", "clip", "audio/mp4"],
    ["audio/webm;codecs=opus", "clip.webm", "audio/webm"], ["", "clip.WAV", "audio/wav"], ["", "clip.mp3", "audio/mpeg"],
    ["application/octet-stream", "clip.m4a", "audio/mp4"], ["application/octet-stream", "clip.ogg", "audio/ogg"],
    ["", "movie.mp4", "application/octet-stream"], ["", "movie.webm", "application/octet-stream"], ["video/mp4", "movie.m4a", "video/mp4"],
  ]) {
    const file = await readAttachedFile(new File(["sample"], name, { type }), null);
    assert.deepEqual(file, { title: name, mediaType: expected, base64: btoa("sample") });
    assert.ok(validImages([file]));
  }
});

test("issues and folders of the attach menu are chips that become links at the end of the prompt", () => {
  const issue = linkAttachment("issue", "#18 Fix the parser / lexer", "[#18](https://github.com/o/r/issues/18)");
  const folder = linkAttachment("folder", "docs", "[docs](docs)");
  const file = { title: "notes.txt", mediaType: "text/plain", base64: btoa("hi") };
  assert.equal(isLinkAttachment(issue), true);
  assert.equal(isLinkAttachment(file), false);
  assert.equal(attachmentLink(issue), "[#18](https://github.com/o/r/issues/18)");
  assert.equal(validImages([issue, folder, file]), true, "A link title may hold a slash.");
  assert.deepEqual(withLinkAttachments("Fix it ", [issue, file, folder]),
    { text: "Fix it\n\n[#18](https://github.com/o/r/issues/18)\n[docs](docs)", images: [file] });
  assert.deepEqual(withLinkAttachments("", [folder]), { text: "[docs](docs)", images: null });
  // A link the text already holds (typed with #) is not added twice.
  assert.deepEqual(withLinkAttachments("see [docs](docs)", [folder]), { text: "see [docs](docs)", images: null });
  const selection = { providerKey: "p", agentPromptId: "a", modelId: "m", reasoningEffort: null };
  const captured = captureSubmission("e", "s", "", "k", selection, null, [issue])!;
  assert.equal(captured.text, "[#18](https://github.com/o/r/issues/18)");
  assert.equal(captured.images, null, "The host gets the link as text, never as an attachment.");
  assert.equal(linkAttachment("issue", "x".repeat(100), "[#1](https://github.com/o/r/issues/1)").title.length, 80);
});
