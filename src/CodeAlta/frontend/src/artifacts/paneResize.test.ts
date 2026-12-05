import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { computeResizedPaneWidth } from "./paneResize";

test("computeResizedPaneWidth clamps left-edge and right-edge pane drags", () => {
  // Right-side pane grows when dragging left (smaller clientX) and shrinks when dragging right.
  assert.equal(computeResizedPaneWidth(304, 800, 700, "left", 260, 520), 404);
  assert.equal(computeResizedPaneWidth(304, 800, 200, "left", 260, 520), 520);
  assert.equal(computeResizedPaneWidth(304, 800, 950, "left", 260, 520), 260);
  // Left-side rail grows when dragging right (larger clientX) and shrinks when dragging left.
  assert.equal(computeResizedPaneWidth(196, 200, 260, "right", 150, 360), 256);
  assert.equal(computeResizedPaneWidth(196, 200, 50, "right", 150, 360), 150);
  assert.equal(computeResizedPaneWidth(196, 200, 600, "right", 150, 360), 360);
});

test("pane resizing disables iframe pointer-events and uses pointer capture with full cleanup", () => {
  const resizeSource = readFileSync(new URL("./paneResize.ts", import.meta.url), "utf8");
  const cssSource = readFileSync(new URL("./artifacts.css", import.meta.url), "utf8");
  assert.ok(resizeSource.includes("setPointerCapture"), "Pane resizer must capture the pointer so drags over iframes continue.");
  assert.ok(resizeSource.includes("pointercancel") && resizeSource.includes("lostpointercapture"), "Pane resizer must clean up on cancel and lost capture.");
  assert.ok(/\.artifact-body\[data-resizing\]\s+iframe\s*\{[^}]*pointer-events:\s*none/u.test(cssSource), "Active pane resize must disable iframe pointer events.");
});

test("ArtifactTab wires consistent resize handles for Pages/Slides rail, Inspector, Tweaks, and Comments", () => {
  const tabSource = readFileSync(new URL("./ArtifactTab.tsx", import.meta.url), "utf8");
  assert.ok(tabSource.includes('"Resize pages rail"') && tabSource.includes('"Resize slides rail"'));
  assert.ok(tabSource.includes('aria-label="Resize inspector"'));
  assert.ok(tabSource.includes('aria-label="Resize comments"'));
  assert.ok(tabSource.includes('aria-label="Resize tweaks"'));
});

test("a drawer dragged by its top edge grows as the pointer goes up, within its bounds", () => {
  // Positions are along the drag: y for the top edge. Up (a smaller y) makes the drawer taller.
  assert.equal(computeResizedPaneWidth(200, 600, 540, "top", 120, 440), 260);
  assert.equal(computeResizedPaneWidth(200, 600, 700, "top", 120, 440), 120);
  assert.equal(computeResizedPaneWidth(200, 600, 100, "top", 120, 440), 440);
});
