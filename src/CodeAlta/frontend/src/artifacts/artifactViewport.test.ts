import assert from "node:assert/strict";
import test from "node:test";
import { artifactMessages } from "./messages";
import { artifactFrameBox, artifactViewports, artifactZooms, clipBannerCaptureRect, computeFocusedSlideBannerRect, nextArtifactZoom } from "./artifactViewport";

test("the zoom steps through its list and stays at its ends", () => {
  assert.equal(nextArtifactZoom(1, 1), 1.1);
  assert.equal(nextArtifactZoom(1, -1), 0.9);
  assert.equal(nextArtifactZoom(2, 1), 2);
  assert.equal(nextArtifactZoom(0.5, -1), 0.5);
  // A zoom that is none of the list goes to the next one of it.
  assert.equal(nextArtifactZoom(0.8, 1), 0.9);
  assert.equal(nextArtifactZoom(0.8, -1), 0.75);
  assert.ok(artifactZooms.includes(1) && artifactZooms.every((zoom, index) => index === 0 || zoom > artifactZooms[index - 1]!));
});

test("the page is laid out at its width and drawn at its zoom", () => {
  // The width of the tab, as it is: the frame fills its box.
  assert.deepEqual(artifactFrameBox(null, 1), { box: { width: "100%" }, frame: { width: "100%", height: "100%" } });
  // Drawn at half its size, the page is laid out twice as wide and twice as high as what is seen.
  assert.deepEqual(artifactFrameBox(null, 0.5), { box: { width: "100%" }, frame: { width: "200%", height: "200%", transform: "scale(0.5)" } });
  // A phone: the page is 390 wide whatever the zoom, and the box has the size that is seen.
  assert.deepEqual(artifactFrameBox(390, 1), { box: { width: "390px" }, frame: { width: "390px", height: "100%" } });
  assert.deepEqual(artifactFrameBox(390, 1.5), { box: { width: "585px" }, frame: { width: "390px", height: "66.6667%", transform: "scale(1.5)" } });
});

test("each size has a name the window can say", () => {
  assert.deepEqual(artifactViewports.map(viewport => viewport.id), ["fit", "desktop", "tablet", "phone"]);
  for (const viewport of artifactViewports) assert.ok(viewport.label in artifactMessages, viewport.label);
});

test("focused slide banner rect strips letterbox padding accurately", () => {
  // Wide container (1200x600) fits a 1920x1080 slide by height (600 - 24 = 576 -> 1024x576 centered).
  const wide = computeFocusedSlideBannerRect({ left: 100, top: 50, width: 1200, height: 600 }, 1920, 1080);
  assert.ok(wide);
  assert.equal(Math.round(wide.width), 1024);
  assert.equal(Math.round(wide.height), 576);
  assert.equal(Math.round(wide.x), 188);
  assert.equal(Math.round(wide.y), 62);

  // Tall container (600x800) uses pad=12 (<800px wide) and fits by width (600 - 12 = 588 -> 588x330.75 centered).
  const tall = computeFocusedSlideBannerRect({ left: 0, top: 0, width: 600, height: 800 }, 1920, 1080);
  assert.ok(tall);
  assert.equal(Math.round(tall.width), 588);
  assert.equal(Math.round(tall.height), 331);
  assert.equal(Math.round(tall.x), 6);

  // Exact native canvas size uses scale=1 with zero padding.
  const exact = computeFocusedSlideBannerRect({ left: 10, top: 20, width: 1920, height: 1080 }, 1920, 1080);
  assert.deepEqual(exact, { x: 10, y: 20, width: 1920, height: 1080 });

  // Too-small container returns null.
  assert.equal(computeFocusedSlideBannerRect({ left: 0, top: 0, width: 40, height: 40 }, 1920, 1080), null);
});

test("clipBannerCaptureRect clamps to container and window bounds", () => {
  const clipped = clipBannerCaptureRect(
    { left: -20, top: 10, right: 900, bottom: 1400 },
    { left: 50, top: 40, right: 850, bottom: 1000 },
    { width: 1280, height: 800 },
    true,
  );
  // Width = 800, rawHeight = 760, capped at 0.75 * 800 = 600.
  assert.deepEqual(clipped, { x: 50, y: 40, width: 800, height: 600 });

  // Without tall-ratio clamping (used for Slides), preserves exact height within viewport.
  const slideClipped = clipBannerCaptureRect(
    { left: 50, top: 40, right: 450, bottom: 440 },
    null,
    { width: 1280, height: 800 },
    false,
  );
  assert.deepEqual(slideClipped, { x: 50, y: 40, width: 400, height: 400 });
});
