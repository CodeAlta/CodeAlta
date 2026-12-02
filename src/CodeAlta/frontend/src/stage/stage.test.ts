import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { boundsOfArtboards, isArtboardVisible, parseBoardManifest, resolveFocusedArtboard, type BoardArtboard } from "./boardModel";
import { clampCameraZoom, fitCameraToBounds, panCameraBy, screenToWorld, worldToScreen, zoomCameraAt } from "./useCanvasCamera";

test("parseBoardManifest parses valid multi-page board manifests and rejects malformed or unsafe paths", () => {
  const manifest = parseBoardManifest({
    schemaVersion: 1,
    defaultView: "board",
    coverArtboard: "colors",
    pages: [{ id: "foundations", name: "Foundations" }],
    sections: [{ id: "sec-1", page: "foundations", title: "Core", x: 0, y: -48 }],
    artboards: [
      { id: "colors", page: "foundations", title: "Color Palette", file: "generated/boards/colors.html", x: 0, y: 0, width: 960, height: 720, sizing: "fixed", radius: 12 },
      { id: "bad", page: "foundations", title: "Escape", file: "../secret.html", x: 100, y: 100, width: 400, height: 300 },
    ],
  });
  assert.ok(manifest);
  assert.equal(manifest.defaultView, "board");
  assert.equal(manifest.pages.length, 1);
  assert.equal(manifest.artboards.length, 1);
  assert.equal(manifest.artboards[0].id, "colors");
  assert.equal(manifest.artboards[0].file, "generated/boards/colors.html");
  assert.equal(parseBoardManifest({ schemaVersion: 1, pages: [], artboards: [] }), null);
  assert.equal(parseBoardManifest(null), null);
});

test("parseBoardManifest validates doc metadata, allows long doc- IDs, and infers legacy guidelines/doc boards", () => {
  const longDocId = "a".repeat(62);
  const manifest = parseBoardManifest({
    schemaVersion: 1,
    pages: [{ id: "guidelines", name: "Guidelines" }],
    artboards: [
      { id: "guidelines", page: "guidelines", title: "Guidelines", file: "generated/boards/guidelines.html", x: 0, y: 0, width: 960, height: 720 },
      { id: `doc-${longDocId}`, page: "guidelines", title: "Long Doc", file: `generated/boards/doc-${longDocId}.html`, x: 0, y: 0, width: 960, height: 720 },
      { id: "corrupt", page: "guidelines", title: "Corrupt", file: "generated/boards/corrupt.html", x: 0, y: 0, width: 960, height: 720, docId: "bad", docKind: "bogus" },
      { id: "notes-1", page: "guidelines", title: "Notes", file: "generated/boards/custom-notes-1.html", x: 0, y: 0, width: 960, height: 720, docId: "notes-1", docPath: "meta/pages.json#notes-1", docKind: "notes" },
    ],
  });
  assert.ok(manifest);
  assert.equal(manifest.artboards.length, 4);
  assert.equal(manifest.artboards[0]!.docId, "overview");
  assert.equal(manifest.artboards[0]!.docPath, "DESIGN.md");
  assert.equal(manifest.artboards[0]!.docKind, "doc");
  assert.equal(manifest.artboards[1]!.docId, longDocId);
  assert.equal(manifest.artboards[1]!.docKind, "doc");
  assert.equal(manifest.artboards[2]!.docId, null);
  assert.equal(manifest.artboards[2]!.docKind, null);
  assert.equal(manifest.artboards[3]!.docId, "notes-1");
  assert.equal(manifest.artboards[3]!.docKind, "notes");
});

test("camera math preserves cursor anchor on zoom and fits artboard bounds cleanly", () => {
  const initial = { x: 40, y: 20, zoom: 1 };
  const worldBefore = screenToWorld(initial, 320, 240);
  const zoomed = zoomCameraAt(initial, 2.25, 320, 240);
  const worldAfter = screenToWorld(zoomed, 320, 240);
  assert.ok(Math.abs(worldBefore.x - worldAfter.x) < 1e-6);
  assert.ok(Math.abs(worldBefore.y - worldAfter.y) < 1e-6);

  const screenAgain = worldToScreen(zoomed, worldBefore.x, worldBefore.y);
  assert.ok(Math.abs(screenAgain.x - 320) < 1e-6);
  assert.ok(Math.abs(screenAgain.y - 240) < 1e-6);

  assert.equal(clampCameraZoom(0.01), 0.1);
  assert.equal(clampCameraZoom(99), 8.0);

  const panned = panCameraBy(initial, 15, -25);
  assert.deepEqual(panned, { x: 25, y: 45, zoom: 1 });

  const artboards: BoardArtboard[] = [
    { id: "a", page: "p1", title: "A", file: "a.html", x: 0, y: 0, width: 800, height: 600, sizing: "fixed", radius: 12 },
    { id: "b", page: "p1", title: "B", file: "b.html", x: 900, y: 0, width: 800, height: 600, sizing: "fixed", radius: 12 },
  ];
  const bounds = boundsOfArtboards(artboards)!;
  assert.deepEqual(bounds, { minX: 0, minY: -36, maxX: 1700, maxY: 600, width: 1700, height: 636 });

  const fitted = fitCameraToBounds(bounds, 1000, 700, 50);
  assert.ok(fitted.zoom > 0.4 && fitted.zoom <= 1.0);
  assert.equal(isArtboardVisible(artboards[0], fitted, { width: 1000, height: 700 }), true);
  assert.equal(isArtboardVisible({ id: "far", page: "p1", title: "Far", file: "far.html", x: 9000, y: 9000, width: 400, height: 400, sizing: "fixed", radius: 12 }, fitted, { width: 1000, height: 700 }), false);
});

test("ArtboardCanvas and ArtifactTab scope Space/V/H/Ctrl+Z shortcuts locally instead of stealing window keydown from prompt surfaces", () => {
  const canvasSource = readFileSync(new URL("./ArtboardCanvas.tsx", import.meta.url), "utf8");
  const tabSource = readFileSync(new URL("../artifacts/ArtifactTab.tsx", import.meta.url), "utf8");
  assert.equal(/window\.addEventListener\(["']keydown["']/.test(canvasSource), false, "ArtboardCanvas must not register a global window keydown listener.");
  assert.ok(canvasSource.includes("onKeyDown={onStageKeyDown}"), "ArtboardCanvas should handle stage shortcuts on the focusable stage container.");
  assert.ok(tabSource.includes("onKeyDown={onArtifactTabKeyDown}"), "ArtifactTab should scope Ctrl+Z/Redo to the artifact tab container.");
});

test("FloatingStageToolbar stays below Blueprint portal overlay z-index and places tooltips above the bar", () => {
  const stageCss = readFileSync(new URL("./stage.css", import.meta.url), "utf8");
  const toolbarMatch = /\.stage-floating-toolbar\.bp6-card\s*\{[^}]*z-index:\s*(\d+)/u.exec(stageCss);
  assert.ok(toolbarMatch, "Expected z-index on .stage-floating-toolbar.bp6-card.");
  assert.ok(Number(toolbarMatch[1]) < 20, `Floating toolbar z-index (${toolbarMatch[1]}) must stay below Blueprint portal overlay z-index (20).`);
  const canvasSource = readFileSync(new URL("./ArtboardCanvas.tsx", import.meta.url), "utf8");
  const toolbarSection = canvasSource.slice(canvasSource.indexOf("export function FloatingStageToolbar"));
  const tooltips = toolbarSection.match(/<Tooltip\b[^>]*>/gu) ?? [];
  assert.ok(tooltips.length >= 7);
  for (const tag of tooltips) {
    assert.ok(tag.includes('placement="top"'), `Expected placement="top" on floating toolbar tooltip: ${tag}`);
  }
});

test("resolveFocusedArtboard keeps the active artboard focused when an inner element replaces board selection", () => {
  const manifest = parseBoardManifest({
    schemaVersion: 1,
    defaultView: "board",
    coverArtboard: "overview",
    pages: [
      { id: "foundations", name: "Foundations" },
      { id: "brand", name: "Brand Book" },
    ],
    sections: [],
    artboards: [
      { id: "overview", page: "foundations", title: "System Overview", file: "generated/boards/overview.html", x: 0, y: 0, width: 960, height: 720 },
      { id: "colors", page: "foundations", title: "Colors & Contrast", file: "generated/boards/colors.html", x: 1000, y: 0, width: 960, height: 720 },
      { id: "voice", page: "brand", title: "Writing & Voice", file: "generated/boards/voice.html", x: 0, y: 0, width: 960, height: 720 },
    ],
  })!;
  // Clicking an inner token clears selectedBoardId (e.g. selection = ["color.accent"]) while lastFocusedBoardId stays "colors".
  assert.equal(resolveFocusedArtboard(manifest, "foundations", null, null, "colors")?.id, "colors");
  // Switching to another page falls back to the first artboard on that page instead of null (overview index.html).
  assert.equal(resolveFocusedArtboard(manifest, "brand", null, null, "colors")?.id, "voice");
  // Explicit board selection on the active page takes precedence over lastFocusedBoardId.
  assert.equal(resolveFocusedArtboard(manifest, "foundations", "overview", null, "colors")?.id, "overview");
  // Active inline Markdown editing always stays focused.
  assert.equal(resolveFocusedArtboard(manifest, "brand", "voice", "colors", "voice")?.id, "colors");
  // With no selection or history, defaults to the first artboard on the active page.
  assert.equal(resolveFocusedArtboard(manifest, "foundations", null, null, null)?.id, "overview");
});

test("StageNavigatorRail distinguishes editable Markdown docs on the left rail and DesignSystemEditor drops the redundant right Docs tab", () => {
  const railSource = readFileSync(new URL("./StageNavigatorRail.tsx", import.meta.url), "utf8");
  const editorSource = readFileSync(new URL("../artifacts/designSystem/editor.tsx", import.meta.url), "utf8");
  assert.ok(railSource.includes("stage-rail-board-doc-badge"), "Expected distinct MD badge for editable Markdown docs in left rail.");
  assert.ok(railSource.includes('name={isDoc ? "notes" : "file"}'), "Expected distinct notes icon for editable Markdown docs in left rail.");
  assert.ok(railSource.includes("onEditArtboard"), "Expected inline edit action for Markdown docs in left rail.");
  assert.equal(/id="docs"/.test(editorSource), false, "Right-hand DesignSystemEditor must not render the redundant Docs tab.");
});
