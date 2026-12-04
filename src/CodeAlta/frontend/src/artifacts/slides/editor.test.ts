import assert from "node:assert/strict";
import test from "node:test";
import { unwrapInspectPayload } from "./editor";
import { estimateSpeakingDuration, extractNotesFromInspect } from "./NotesDrawer";
import { slidesStageAdapter } from "../../stage/slidesStageAdapter";

test("unwrapInspectPayload unwraps the { revision, changed, output } RPC operation envelope", () => {
  const envelope = {
    revision: "rev-42",
    changed: [],
    output: {
      title: "Q4 Review",
      themeId: "editorial-dark",
      canvasWidth: 1920,
      canvasHeight: 1080,
      slideCount: 3,
      defaultLayout: "content",
      defaultTransition: "fade",
      defaultMode: "dark",
      number: true,
      availableLayouts: ["title", "content", "two-column"],
      availableThemes: ["editorial-dark", "swiss-paper"],
      slide: {
        id: "intro",
        index: 0,
        title: "Q4 Review",
        layout: "title",
        recipe: "title",
        skipped: false,
        transition: "fade",
        tone: "surface",
        mode: "dark",
        sourceFile: "deck.md",
        isIncluded: false,
        hasNotes: true,
        notesMarkdown: "Hello",
        unmappedSlots: [],
      },
    },
  };

  const payload = unwrapInspectPayload(envelope);
  assert.ok(payload);
  assert.equal(payload.title, "Q4 Review");
  assert.deepEqual(payload.availableThemes, ["editorial-dark", "swiss-paper"]);
  assert.equal(payload.slide?.id, "intro");
  assert.equal(unwrapInspectPayload({ revision: "rev-1", changed: [], output: null }), null);
});

test("NotesDrawer helpers estimate speaking time and unwrap inspect notes payloads", () => {
  assert.deepEqual(estimateSpeakingDuration("   "), { words: 0, label: "0s" });
  const short = estimateSpeakingDuration("One two three four five six seven eight nine ten");
  assert.equal(short.words, 10);
  assert.equal(short.label, "~5s");
  const long = estimateSpeakingDuration(Array.from({ length: 195 }, () => "word").join(" "));
  assert.equal(long.words, 195);
  assert.equal(long.label, "~1m 30s");

  assert.equal(extractNotesFromInspect({ revision: "r1", output: { slide: { notesMarkdown: "Speak slowly." } } }), "Speak slowly.");
  assert.equal(extractNotesFromInspect({ slide: { notesMarkdown: "Direct." } }), "Direct.");
  assert.equal(extractNotesFromInspect({ output: { slide: {} } }), "");
  assert.equal(extractNotesFromInspect(null), null);
});

test("slidesStageAdapter.onInsertBlock preserves owning board:<slideId> alongside inserted nodeId on slide 2", async () => {
  const selections: (readonly string[])[] = [];
  const actions = slidesStageAdapter.bindActions({
    board: {
      schemaVersion: 1,
      kind: "slides",
      defaultView: "focused",
      railMode: "filmstrip",
      coverArtboard: "s1",
      pages: [{ id: "deck", name: "Deck" }],
      sections: [],
      artboards: [
        { id: "s1", page: "deck", title: "Slide 1", file: "generated/slides/s1.html", x: 0, y: 0, width: 1920, height: 1080, sizing: "fixed", radius: 0 },
        { id: "s2", page: "deck", title: "Slide 2", file: "generated/slides/s2.html", x: 2000, y: 0, width: 1920, height: 1080, sizing: "fixed", radius: 0 },
      ],
    },
    invokeOperation: async () => ({ output: { slideId: "s2", nodeId: "block-7" } }),
    getRevision: () => "r1",
    setActivePage: () => undefined,
    setSelection: ids => selections.push(ids),
    startEditArtboard: () => undefined,
    discardEditArtboard: () => undefined,
    editingBoardId: null,
    setPendingEditBoardId: () => undefined,
    optimisticMoveArtboards: () => undefined,
  }, true);

  await actions.onInsertBlock?.("s2", "text");
  assert.deepEqual(selections, [["board:s2", "block-7"]]);
});
