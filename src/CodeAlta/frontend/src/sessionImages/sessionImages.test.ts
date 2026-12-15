import assert from "node:assert/strict";
import test from "node:test";
import { filterSessionImages, groupSessionImagesByDay, listSessionImages, localDay, projectSessionImages, sessionImageSource, type SessionImage } from "./sessionImages";
import type { TimelineImageState } from "../timelineImages";

const image = (offset: string, index: number, title: string, fromUser: boolean, timestamp: string, tool: string | null = fromUser ? null : "take_screenshot"): SessionImage =>
  ({ offset, index, title, mediaType: "image/png", fromUser, tool, timestamp });

test("a list of images is accepted only when every image is well formed", () => {
  const good = { offset: "120", index: 0, title: "screenshot", mediaType: "image/png", fromUser: false, tool: "take_screenshot", timestamp: "2026-12-14T11:57:58Z" };
  assert.deepEqual(projectSessionImages({ status: "ok", images: [good, { ...good, offset: "400", fromUser: true, tool: null, mediaType: null }], truncated: true }), {
    status: "ok", truncated: true, images: [good, { ...good, offset: "400", fromUser: true, tool: null, mediaType: null }],
  });
  assert.deepEqual(projectSessionImages({ status: "ok", images: [] }), { status: "ok", images: [], truncated: false });
  assert.deepEqual(projectSessionImages({ status: "missing_session" }), { status: "failed", reason: "missing_session" });
  for (const bad of [null, "ok", { status: "ok" }, { status: "ok", images: [null] }, { status: 7 }])
    assert.equal(projectSessionImages(bad).status, "failed");
  for (const change of [{ offset: "-1" }, { offset: 12 }, { offset: "1".repeat(20) }, { index: -1 }, { index: 0.5 }, { title: "" }, { title: "x".repeat(257) },
    { mediaType: 7 }, { fromUser: "yes" }, { tool: 3 }, { timestamp: "yesterday" }])
    assert.equal(projectSessionImages({ status: "ok", images: [{ ...good, ...change }] }).status, "failed", JSON.stringify(change));
  assert.equal(projectSessionImages({ status: "ok", images: Array.from({ length: 2001 }, () => good) }).status, "failed");
});

test("a failed transport is a failed list", async () => {
  assert.deepEqual(await listSessionImages(async () => { throw new Error("closed"); }, "epoch", "session"), { status: "failed", reason: "read_failed" });
  let asked: unknown = null;
  const listed = await listSessionImages(async request => { asked = request; return { status: "ok", images: [] }; }, "epoch", "session");
  assert.deepEqual(asked, { expectedEpoch: "epoch", sessionId: "session" });
  assert.equal(listed.status, "ok");
});

test("the filter and the search keep images newest first, by title and by tool", () => {
  const images = [image("10", 0, "Login page", true, "2026-12-14T08:00:00"), image("20", 0, "screenshot", false, "2026-12-14T09:00:00"),
    image("20", 1, "Blender study", false, "2026-12-15T07:00:00", "render")];
  assert.deepEqual(filterSessionImages(images, "all", "").map(shown => shown.title), ["Blender study", "screenshot", "Login page"]);
  assert.deepEqual(filterSessionImages(images, "user", "").map(shown => shown.title), ["Login page"]);
  assert.deepEqual(filterSessionImages(images, "tools", "").map(shown => shown.title), ["Blender study", "screenshot"]);
  assert.deepEqual(filterSessionImages(images, "all", "SCREEN").map(shown => shown.title), ["screenshot"], "the title, whatever the case");
  assert.deepEqual(filterSessionImages(images, "all", "render").map(shown => shown.title), ["Blender study"], "the tool");
  assert.deepEqual(filterSessionImages(images, "all", "blender study").map(shown => shown.title), ["Blender study"], "every word");
  assert.deepEqual(filterSessionImages(images, "user", "screenshot"), []);
});

test("images are grouped by the local day they were recorded, in the order given", () => {
  const images = [image("30", 0, "c", true, "2026-12-15T07:00:00"), image("20", 0, "b", true, "2026-12-14T23:00:00"), image("10", 0, "a", true, "2026-12-14T08:00:00")];
  assert.deepEqual(groupSessionImagesByDay(images).map(day => [day.day, day.images.map(shown => shown.title)]),
    [["2026-12-15", ["c"]], ["2026-12-14", ["b", "a"]]]);
  assert.deepEqual(groupSessionImagesByDay([]), []);
  assert.equal(localDay(new Date(2026, 0, 5, 23, 59)), "2026-01-05");
});

test("the viewer reads every image through the source of its record, across records", async () => {
  const asked: string[] = [];
  const read = (offset: string) => ({ key: `record:${offset}`, peek: () => undefined,
    load: async (index: number): Promise<TimelineImageState> => { asked.push(`${offset}/${index}`); return { status: "ready", url: `data:image/png;base64,${offset}${index}` }; } });
  const images = [image("20", 1, "second of 20", false, "2026-12-14T09:00:00"), image("20", 0, "first of 20", false, "2026-12-14T09:00:00"),
    image("10", 0, "only of 10", true, "2026-12-14T08:00:00")];
  const viewer = sessionImageSource(images, read);
  assert.deepEqual(viewer.images, [{ index: 0, title: "second of 20", mediaType: "image/png" }, { index: 1, title: "first of 20", mediaType: "image/png" },
    { index: 2, title: "only of 10", mediaType: "image/png" }]);
  for (const index of [0, 1, 2]) await viewer.source.load(index);
  assert.deepEqual(asked, ["20/1", "20/0", "10/0"]);
  assert.deepEqual(await viewer.source.load(3), { status: "failed" });
});
