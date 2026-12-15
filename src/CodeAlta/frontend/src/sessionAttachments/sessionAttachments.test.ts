import assert from "node:assert/strict";
import test from "node:test";
import { clampTileSize, fileTypeLabel, filterSessionAttachments, groupSessionAttachmentsByDay, listSessionAttachments, localDay, projectSessionAttachments, readTileSize,
  sessionImageSource, steppedTileSize, thumbnailWidthFor, tileSizeKey, tileSizes, writeTileSize, type SessionAttachment } from "./sessionAttachments";
import type { TimelineImageState } from "../timelineImages";

const image = (offset: string, index: number, title: string, fromUser: boolean, timestamp: string, tool: string | null = fromUser ? null : "take_screenshot"): SessionAttachment =>
  ({ kind: "image", offset, index, title, mediaType: "image/png", fromUser, tool, timestamp });
const file = (offset: string, index: number, title: string, timestamp: string, mediaType = "application/pdf"): SessionAttachment =>
  ({ kind: "file", offset, index, title, mediaType, fromUser: true, tool: null, timestamp });

test("a list of attachments is accepted only when every attachment is well formed", () => {
  const good = { kind: "image", offset: "120", index: 0, title: "screenshot", mediaType: "image/png", fromUser: false, tool: "take_screenshot", timestamp: "2026-12-14T11:57:58Z" };
  const pdf = { ...good, kind: "file", offset: "400", fromUser: true, tool: null, mediaType: "application/pdf", title: "report.pdf" };
  assert.deepEqual(projectSessionAttachments({ status: "ok", attachments: [good, pdf], truncated: true, canReveal: true }), {
    status: "ok", truncated: true, canReveal: true, attachments: [good, pdf],
  });
  assert.deepEqual(projectSessionAttachments({ status: "ok", attachments: [] }), { status: "ok", attachments: [], truncated: false, canReveal: false });
  assert.deepEqual(projectSessionAttachments({ status: "missing_session" }), { status: "failed", reason: "missing_session" });
  for (const bad of [null, "ok", { status: "ok" }, { status: "ok", attachments: [null] }, { status: 7 }])
    assert.equal(projectSessionAttachments(bad).status, "failed");
  for (const change of [{ kind: "video" }, { kind: undefined }, { offset: "-1" }, { offset: "9223372036854775808" }, { offset: "01" }, { index: 2147483648 }, { offset: 12 }, { offset: "1".repeat(20) }, { index: -1 }, { index: 0.5 }, { title: "" },
    { title: "x".repeat(257) }, { mediaType: 7 }, { fromUser: "yes" }, { tool: 3 }, { timestamp: "yesterday" }])
    assert.equal(projectSessionAttachments({ status: "ok", attachments: [{ ...good, ...change }] }).status, "failed", JSON.stringify(change));
  assert.equal(projectSessionAttachments({ status: "ok", attachments: [good, good] }).status, "failed");
  assert.equal(projectSessionAttachments({ status: "ok", attachments: Array.from({ length: 2001 }, () => good) }).status, "failed");
});

test("a failed transport is a failed list", async () => {
  assert.deepEqual(await listSessionAttachments(async () => { throw new Error("closed"); }, "epoch", "session"), { status: "failed", reason: "read_failed" });
  let asked: unknown = null;
  const listed = await listSessionAttachments(async request => { asked = request; return { status: "ok", attachments: [] }; }, "epoch", "session");
  assert.deepEqual(asked, { expectedEpoch: "epoch", sessionId: "session" });
  assert.equal(listed.status, "ok");
});

test("the filter and the search keep attachments newest first, by title and by tool", () => {
  const attachments = [image("10", 0, "Login page", true, "2026-12-14T08:00:00"), file("10", 0, "report.pdf", "2026-12-14T08:00:00"),
    image("20", 0, "screenshot", false, "2026-12-14T09:00:00"), image("20", 1, "Blender study", false, "2026-12-15T07:00:00", "render")];
  const titles = (kept: SessionAttachment[]) => kept.map(shown => shown.title);
  assert.deepEqual(titles(filterSessionAttachments(attachments, "all", "")), ["Blender study", "screenshot", "report.pdf", "Login page"]);
  assert.deepEqual(titles(filterSessionAttachments(attachments, "pasted", "")), ["Login page"], "images the user pasted, not their files");
  assert.deepEqual(titles(filterSessionAttachments(attachments, "tools", "")), ["Blender study", "screenshot"]);
  assert.deepEqual(titles(filterSessionAttachments(attachments, "files", "")), ["report.pdf"]);
  assert.deepEqual(titles(filterSessionAttachments(attachments, "all", "SCREEN")), ["screenshot"], "the title, whatever the case");
  assert.deepEqual(titles(filterSessionAttachments(attachments, "all", "render")), ["Blender study"], "the tool");
  assert.deepEqual(titles(filterSessionAttachments(attachments, "all", "blender study")), ["Blender study"], "every word");
  assert.deepEqual(filterSessionAttachments(attachments, "files", "screenshot"), []);
});

test("attachments are grouped by the local day they were recorded, in the order given", () => {
  const attachments = [image("30", 0, "c", true, "2026-12-15T07:00:00"), file("20", 0, "b", "2026-12-14T23:00:00"), image("10", 0, "a", true, "2026-12-14T08:00:00")];
  assert.deepEqual(groupSessionAttachmentsByDay(attachments).map(day => [day.day, day.attachments.map(shown => shown.title)]),
    [["2026-12-15", ["c"]], ["2026-12-14", ["b", "a"]]]);
  assert.deepEqual(groupSessionAttachmentsByDay([]), []);
  assert.equal(localDay(new Date(2026, 0, 5, 23, 59)), "2026-01-05");
});

test("the viewer reads every image through the source of its record, across records, and passes the files", async () => {
  const asked: string[] = [];
  const read = (offset: string) => ({ key: `record:${offset}`, peek: () => undefined,
    load: async (index: number): Promise<TimelineImageState> => { asked.push(`${offset}/${index}`); return { status: "ready", url: `data:image/png;base64,${offset}${index}` }; } });
  const attachments = [image("20", 1, "second of 20", false, "2026-12-14T09:00:00"), file("20", 0, "notes.txt", "2026-12-14T09:00:00", "text/plain"),
    image("20", 0, "first of 20", false, "2026-12-14T09:00:00"), image("10", 0, "only of 10", true, "2026-12-14T08:00:00")];
  const viewer = sessionImageSource(attachments, read);
  assert.deepEqual(viewer.images, [{ index: 0, title: "second of 20", mediaType: "image/png" }, { index: 1, title: "first of 20", mediaType: "image/png" },
    { index: 2, title: "only of 10", mediaType: "image/png" }]);
  assert.deepEqual(viewer.positions, [0, -1, 1, 2], "a file has no place in the viewer");
  for (const index of [0, 1, 2]) await viewer.source.load(index);
  assert.deepEqual(asked, ["20/1", "20/0", "10/0"]);
  assert.deepEqual(await viewer.source.load(3), { status: "failed" });
});

test("a file shows the short name of its type", () => {
  assert.equal(fileTypeLabel("application/pdf"), "PDF");
  assert.equal(fileTypeLabel("text/plain; charset=utf-8"), "TXT");
  assert.equal(fileTypeLabel("audio/mpeg"), "MP3");
  assert.equal(fileTypeLabel("application/vnd.openxmlformats-officedocument.wordprocessingml.document"), "DOCX");
  assert.equal(fileTypeLabel("text/csv"), "CSV");
  assert.equal(fileTypeLabel("application/x-yaml"), "YAML");
  assert.equal(fileTypeLabel("application/octet-stream"), null);
  assert.equal(fileTypeLabel(null), null);
  assert.equal(fileTypeLabel("application/constructor"), null);
  assert.equal(fileTypeLabel("text/__proto__"), null);
  assert.equal(fileTypeLabel("application/averyveryverylongtype"), null);
});

test("the size of the tiles stays within its bounds, on its steps, and is kept for the next window", () => {
  assert.equal(clampTileSize(160), 160);
  assert.equal(clampTileSize(171), 180, "the nearest step");
  assert.equal(clampTileSize(40), tileSizes.minimum);
  assert.equal(clampTileSize(9000), tileSizes.maximum);
  assert.equal(clampTileSize("240"), 240);
  for (const bad of [undefined, null, "big", Number.NaN, Number.POSITIVE_INFINITY]) assert.equal(clampTileSize(bad), tileSizes.initial, String(bad));
  assert.equal(steppedTileSize(160, 1), 180);
  assert.equal(steppedTileSize(160, -1), 140);
  assert.equal(steppedTileSize(tileSizes.maximum, 1), tileSizes.maximum);
  assert.equal(steppedTileSize(tileSizes.minimum, -1), tileSizes.minimum);

  const kept = new Map<string, string>();
  const storage = { getItem: (key: string) => kept.get(key) ?? null, setItem: (key: string, value: string) => { kept.set(key, value); } };
  assert.equal(readTileSize(storage), tileSizes.initial, "nothing kept yet");
  writeTileSize(255, storage);
  assert.equal(kept.get(tileSizeKey), "260");
  assert.equal(readTileSize(storage), 260);
  kept.set(tileSizeKey, "garbage");
  assert.equal(readTileSize(storage), tileSizes.initial);
  const refusing = { getItem: () => { throw new Error("denied"); }, setItem: () => { throw new Error("denied"); } };
  assert.equal(readTileSize(refusing), tileSizes.initial);
  assert.doesNotThrow(() => writeTileSize(200, refusing));
  assert.equal(readTileSize(null), tileSizes.initial);
});

test("the small copy of an image is twice as wide as its tile, between 240 and 720 pixels", () => {
  assert.equal(thumbnailWidthFor(100), 240);
  assert.equal(thumbnailWidthFor(160), 320);
  assert.equal(thumbnailWidthFor(200), 400);
  assert.equal(thumbnailWidthFor(220), 480, "by steps of 80");
  assert.equal(thumbnailWidthFor(360), 720);
});
