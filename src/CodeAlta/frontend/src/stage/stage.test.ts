import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import {
  alignArtboards,
  autoArrangeArtboards,
  computeSnapDrag,
  distributeArtboards,
  intersectingArtboards,
  type ArtboardRect,
} from "./boardLayout";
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

test("boardLayout aligns, distributes, auto-arranges, snaps, and marquee-intersects artboards", () => {
  const rects: ArtboardRect[] = [
    { id: "a", x: 100, y: 40, width: 400, height: 300 },
    { id: "b", x: 600, y: 120, width: 200, height: 200 },
    { id: "c", x: 1100, y: 200, width: 300, height: 400 },
  ];

  // Align left, center-h, right, top, center-v, bottom
  assert.deepEqual(alignArtboards(rects, "left"), [
    { id: "b", x: 100, y: 120 },
    { id: "c", x: 100, y: 200 },
  ]);
  assert.deepEqual(alignArtboards(rects, "right"), [
    { id: "a", x: 1000, y: 40 },
    { id: "b", x: 1200, y: 120 },
  ]);
  assert.deepEqual(alignArtboards(rects, "top"), [
    { id: "b", x: 600, y: 40 },
    { id: "c", x: 1100, y: 40 },
  ]);
  assert.deepEqual(alignArtboards(rects, "bottom"), [
    { id: "a", x: 100, y: 300 },
    { id: "b", x: 600, y: 400 },
  ]);
  // Center H: group is [100, 1400], midX = 750 -> a: 550, b: 650, c: 600
  assert.deepEqual(alignArtboards(rects, "center-h"), [
    { id: "a", x: 550, y: 40 },
    { id: "b", x: 650, y: 120 },
    { id: "c", x: 600, y: 200 },
  ]);
  // Center V: group is [40, 600], midY = 320 -> a: 170, b: 220, c: 120
  assert.deepEqual(alignArtboards(rects, "center-v"), [
    { id: "a", x: 100, y: 170 },
    { id: "b", x: 600, y: 220 },
    { id: "c", x: 1100, y: 120 },
  ]);

  // Distribute horizontally: span [100, 1400] = 1300, totalWidth = 900, gap = 200 -> a=100, b=700, c=1100
  assert.deepEqual(distributeArtboards(rects, "horizontal"), [
    { id: "b", x: 700, y: 120 },
  ]);
  assert.deepEqual(distributeArtboards(rects.slice(0, 2), "horizontal"), []);

  // Auto-arrange 3 artboards -> 2 cols, row 1: a (0,0), b (464,0); row 2: c (0,396)
  const arranged = autoArrangeArtboards(rects);
  assert.deepEqual(arranged, [
    { id: "a", x: 0, y: 0 },
    { id: "b", x: 464, y: 0 },
    { id: "c", x: 0, y: 396 },
  ]);

  // Snap drag aligns moving edge to static edge within threshold and emits guide
  const moving: ArtboardRect[] = [{ id: "m", x: 0, y: 0, width: 300, height: 200 }];
  const statics: ArtboardRect[] = [{ id: "s", x: 400, y: 50, width: 300, height: 200 }];
  const snapped = computeSnapDrag(moving, statics, 394, 46, 10);
  assert.equal(snapped.dx, 400);
  assert.equal(snapped.dy, 50);
  assert.equal(snapped.guides.length, 2);
  // Threshold 0 disables snapping (Alt key bypass)
  const unsnapped = computeSnapDrag(moving, statics, 394, 46, 0);
  assert.equal(unsnapped.dx, 394);
  assert.equal(unsnapped.dy, 46);
  assert.equal(unsnapped.guides.length, 0);

  // Marquee intersection works regardless of drag direction
  assert.deepEqual(
    intersectingArtboards(rects, { minX: 700, minY: 250, maxX: 450, maxY: 80 }),
    ["a", "b"],
  );
});

test("ArtboardCanvas and StageNavigatorRail support drag-move, multi-select align bar, F2 rename, and cross-page organization", () => {
  const canvasSource = readFileSync(new URL("./ArtboardCanvas.tsx", import.meta.url), "utf8");
  const railSource = readFileSync(new URL("./StageNavigatorRail.tsx", import.meta.url), "utf8");
  const stageCss = readFileSync(new URL("./stage.css", import.meta.url), "utf8");

  assert.ok(canvasSource.includes("SelectionAlignBar"), "Expected multi-selection alignment bar in ArtboardCanvas.");
  assert.ok(canvasSource.includes("onArtboardMove"), "Expected artboard move callback in ArtboardCanvas.");
  assert.ok(canvasSource.includes("startMarquee"), "Expected marquee multi-select in ArtboardCanvas.");
  const alignBarMatch = /\.stage-align-bar\.bp6-card\s*\{[^}]*z-index:\s*(\d+)/u.exec(stageCss);
  assert.ok(alignBarMatch && Number(alignBarMatch[1]) < 20, "Selection align bar z-index must stay below Blueprint portal z-index (20).");

  assert.ok(railSource.includes("onReorderPages"), "Expected page reordering support in StageNavigatorRail.");
  assert.ok(railSource.includes("onOrganizeArtboard"), "Expected cross-page/within-page artboard organization in StageNavigatorRail.");
  assert.ok(railSource.includes("Move to page"), "Expected accessible Move to page menu in StageNavigatorRail.");
  assert.ok(railSource.includes('e.key === "F2"'), "Expected F2 inline rename shortcut in StageNavigatorRail.");
});

test("parseBoardManifest supports v2 slides metadata and preserves all slides past the legacy 128 cap (129 & 300 slides)", async () => {
  const { MAX_BOARD_ARTBOARDS } = await import("./boardModel");
  assert.equal(MAX_BOARD_ARTBOARDS, 512);

  for (const count of [129, 300]) {
    const artboards = Array.from({ length: count }, (_, i) => ({
      id: `slide-${i + 1}`,
      page: "deck",
      title: `Slide ${i + 1}`,
      file: `generated/slides/slide-${i + 1}.html`,
      x: (i % 4) * 2040,
      y: Math.floor(i / 4) * 1260,
      width: 1920,
      height: 1080,
      sizing: "fixed",
      radius: 12,
      slideIndex: i,
      section: i % 10 === 0 ? `Section ${i / 10 + 1}` : null,
      skipped: i === 5,
      hasNotes: i % 2 === 0,
      stepCount: i % 3,
      sourceFile: i === 2 ? "slides/custom.md" : "deck.md",
      layout: "content",
      thumbnailKey: `thumb_${String(i).padStart(4, "0")}`,
    }));
    const manifest = parseBoardManifest({
      schemaVersion: 2,
      kind: "slides",
      railMode: "filmstrip",
      defaultView: "focused",
      coverArtboard: "slide-1",
      pages: [{ id: "deck", name: "Large Deck" }],
      sections: [],
      artboards,
    });
    assert.ok(manifest);
    assert.equal(manifest.schemaVersion, 2);
    assert.equal(manifest.kind, "slides");
    assert.equal(manifest.railMode, "filmstrip");
    assert.equal(manifest.artboards.length, count, `Expected all ${count} slides without truncation.`);
    assert.equal(manifest.artboards[count - 1]!.id, `slide-${count}`);
    assert.equal(manifest.artboards[5]!.skipped, true);
    assert.equal(manifest.artboards[0]!.hasNotes, true);
    assert.equal(manifest.artboards[2]!.sourceFile, "slides/custom.md");
    assert.equal(manifest.artboards[0]!.section, "Section 1");
    assert.equal(manifest.artboards[0]!.layout, "content");
  }
});

test("StageHostAdapter decouples ArtifactTab from hardcoded typeId branches and dispatches slides + design-system operations", async () => {
  await import("./designSystemStageAdapter");
  await import("./slidesStageAdapter");
  const { resolveStageAdapter } = await import("./stageAdapter");

  const ds = resolveStageAdapter("design-system");
  const slides = resolveStageAdapter("slides");
  assert.ok(ds && slides);
  assert.equal(ds.supportsPresent, false);
  assert.equal(ds.supportsInlineDocEdit, true);
  assert.equal(slides.supportsPresent, true);
  assert.equal(slides.supportsInlineDocEdit, true);

  const calls: Array<{ op: string; input: Record<string, unknown> }> = [];
  const selections: Array<readonly string[]> = [];
  const manifest = parseBoardManifest({
    schemaVersion: 2,
    kind: "slides",
    railMode: "filmstrip",
    defaultView: "focused",
    coverArtboard: "intro",
    pages: [{ id: "deck", name: "Deck" }],
    sections: [],
    artboards: [
      { id: "intro", page: "deck", title: "Intro", file: "generated/slides/intro.html", x: 0, y: 0, width: 1920, height: 1080, sourceFile: "deck.md", skipped: false },
      { id: "deep", page: "deck", title: "Deep Dive", file: "generated/slides/deep.html", x: 2040, y: 0, width: 1920, height: 1080, sourceFile: "slides/deep.md", skipped: true },
    ],
  })!;
  const actions = slides.bindActions({
    board: manifest,
    invokeOperation: async (op, input) => {
      calls.push({ op, input });
      if (op === "insert-slide") return { output: { slideId: "new-slide", index: 1 } };
      if (op === "duplicate-slides") return { output: { createdIds: ["intro-copy"] } };
      return { output: {} };
    },
    getRevision: () => "rev-1",
    setActivePage: () => undefined,
    setSelection: ids => { selections.push(ids); },
    startEditArtboard: () => undefined,
    discardEditArtboard: () => undefined,
    editingBoardId: null,
    setPendingEditBoardId: () => undefined,
    optimisticMoveArtboards: () => undefined,
  }, true);

  await actions.onAddSlide?.("intro");
  await actions.onDuplicateSlide?.("intro");
  await actions.onToggleSkipSlide?.(manifest.artboards[0]!);
  await actions.onToggleExtractSlide?.(manifest.artboards[0]!);
  await actions.onToggleExtractSlide?.(manifest.artboards[1]!);
  await actions.onReorderSlide?.("deep", "intro");
  await actions.onDeleteSlide?.("deep");

  assert.deepEqual(calls.map(c => c.op), [
    "insert-slide",
    "duplicate-slides",
    "set-slide",
    "extract-slide",
    "inline-slide",
    "move-slides",
    "delete-slides",
  ]);
  assert.deepEqual(calls[2]!.input, { id: "intro", skip: true });
  assert.deepEqual(calls[5]!.input, { ids: ["deep"], before: "intro" });
  assert.deepEqual(selections, [["board:new-slide"], ["board:intro-copy"], ["board:deep"]]);

  // ArtifactTab must use resolveStageAdapter with zero hardcoded `view.typeId === "design-system"` branches,
  // and render the audience presentation overlay with strict `sandbox="allow-scripts"`.
  const tabSource = readFileSync(new URL("../artifacts/ArtifactTab.tsx", import.meta.url), "utf8");
  assert.equal(/view\.typeId\s*===\s*["']design-system["']/.test(tabSource), false, "ArtifactTab must not hardcode view.typeId === 'design-system'.");
  assert.ok(tabSource.includes("resolveStageAdapter"), "ArtifactTab must resolve stage adapters via registry.");
  assert.ok(tabSource.includes("PresenterView"), "ArtifactTab must delegate presentation to PresenterView.");
  const presenterSource = readFileSync(new URL("../artifacts/slides/PresenterView.tsx", import.meta.url), "utf8");
  assert.ok(presenterSource.includes('sandbox="allow-scripts"'), "Audience presentation iframe must enforce sandbox=\"allow-scripts\" without allow-same-origin.");

  const railSource = readFileSync(new URL("./StageNavigatorRail.tsx", import.meta.url), "utf8");
  assert.ok(railSource.includes('board.railMode === "filmstrip"'), "StageNavigatorRail must support filmstrip rail mode for slides.");
});

test("SlideThumbnailCache enforces bounded LRU eviction, concurrency limit, and cancellation", async () => {
  const { SlideThumbnailCache, buildSlideThumbnailSvgDataUri } = await import("./SlideThumbnailCache");
  const cache = new SlideThumbnailCache({ maxEntries: 16, maxConcurrent: 1 });
  let running = 0;
  let maxObserved = 0;

  const slowRender = (label: string) => async (signal: AbortSignal) => {
    running += 1;
    maxObserved = Math.max(maxObserved, running);
    await new Promise(resolve => setTimeout(resolve, 10));
    running -= 1;
    if (signal.aborted) return null;
    return `data:text/plain,${label}`;
  };

  const a = cache.acquire({ key: "k1", render: slowRender("one") });
  const b = cache.acquire({ key: "k2", render: slowRender("two") });
  b.cancel();
  assert.equal(await a.promise, "data:text/plain,one");
  assert.equal(await b.promise, null);
  assert.equal(maxObserved, 1);
  assert.equal(cache.get("k1"), "data:text/plain,one");

  for (let i = 0; i < 20; i++) cache.set(`bulk-${i}`, `v-${i}`);
  assert.equal(cache.size, 16);
  const uri = buildSlideThumbnailSvgDataUri({ title: "Hello <World>", layout: "two-column", skipped: true, mode: "dark" });
  assert.ok(uri.startsWith("data:image/svg+xml;charset=utf-8,"));
});

test("selectSlidesBoardRenderTiers renders all 38 visible overview slides via static frames without flooding scripted iframes, and caps 300-slide decks", async () => {
  const { MAX_SLIDES_BOARD_LIVE_IFRAMES, MAX_SLIDES_BOARD_PREVIEW_IFRAMES, selectSlidesBoardRenderTiers } = await import("./boardModel");
  const makeBoards = (count: number): BoardArtboard[] => Array.from({ length: count }, (_, i) => ({
    id: `s-${i + 1}`,
    page: "deck",
    title: `Slide ${i + 1}`,
    file: `generated/slides/s-${i + 1}.html`,
    x: (i % 4) * 2040,
    y: Math.floor(i / 4) * 1260,
    width: 1920,
    height: 1080,
    sizing: "fixed",
    radius: 12,
    layout: "content",
    mode: "dark",
  }));

  // 38-slide deck zoomed out to 10% (like codealta-presentation in Board overview):
  // Every single slide renders either live (selected) or as a real script-less static preview — ZERO stuck on placeholders!
  const deck38 = makeBoards(38);
  const overview = selectSlidesBoardRenderTiers({
    boards: deck38,
    camera: { x: -200, y: -200, zoom: 0.1 },
    viewport: { width: 1200, height: 1400 },
    selectedIds: new Set(["s-1"]),
  });
  assert.deepEqual([...overview.liveIds], ["s-1"]);
  assert.equal(overview.previewIds.size, 37);
  assert.equal(overview.liveIds.size + overview.previewIds.size, 38);

  // Zoomed in (>= 22%) or interactive mode: up to 12 nearest visible slides promote to full live scripted iframes,
  // and remaining visible slides stay rendered as static previews.
  const zoomedIn = selectSlidesBoardRenderTiers({
    boards: deck38,
    camera: { x: 0, y: 0, zoom: 0.3 },
    viewport: { width: 1200, height: 900 },
    selectedIds: new Set(["s-1"]),
  });
  assert.ok(zoomedIn.liveIds.has("s-1"));
  assert.ok(zoomedIn.liveIds.size <= MAX_SLIDES_BOARD_LIVE_IFRAMES);
  assert.ok(zoomedIn.liveIds.size >= 4);

  // 300-slide deck zoomed all the way out: strictly capped at live + MAX_SLIDES_BOARD_PREVIEW_IFRAMES (64)
  // so WebView2 never mounts 300 iframes at once.
  const deck300 = makeBoards(300);
  const giant = selectSlidesBoardRenderTiers({
    boards: deck300,
    camera: { x: 0, y: 0, zoom: 0.05 },
    viewport: { width: 1400, height: 1000 },
    selectedIds: new Set(["s-1"]),
  });
  assert.equal(giant.liveIds.size, 1);
  assert.equal(giant.previewIds.size, MAX_SLIDES_BOARD_PREVIEW_IFRAMES);
});

test("parseBoardManifest preserves tall component artboard heights up to 16384px and clamps above", async () => {
  const { parseBoardManifest } = await import("./boardModel");
  const parsed = parseBoardManifest({
    schemaVersion: 1,
    defaultView: "board",
    coverArtboard: "tall",
    pages: [{ id: "specimens", name: "Specimens" }],
    sections: [],
    artboards: [
      { id: "tall", page: "specimens", title: "Components", file: "generated/boards/components-light.html", x: 0, y: 0, width: 1440, height: 7576, sizing: "fixed", radius: 12 },
      { id: "clamped", page: "specimens", title: "Too Tall", file: "generated/boards/components-dark.html", x: 1504, y: 0, width: 1440, height: 25000, sizing: "fixed", radius: 12 },
    ],
  });
  assert.ok(parsed);
  assert.equal(parsed.artboards[0]!.height, 7576);
  assert.equal(parsed.artboards[1]!.height, 16384);
});
