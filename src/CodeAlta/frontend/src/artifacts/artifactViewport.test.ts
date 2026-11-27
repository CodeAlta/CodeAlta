import assert from "node:assert/strict";
import test from "node:test";
import { artifactMessages } from "./messages";
import { artifactFrameBox, artifactViewports, artifactZooms, nextArtifactZoom } from "./artifactViewport";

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
