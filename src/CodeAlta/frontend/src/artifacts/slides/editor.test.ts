import assert from "node:assert/strict";
import test from "node:test";
import { optionLabel, unwrapInspectPayload } from "./editor";
import { formatElapsed, presentPosition } from "./PresenterView";
import { sorterDropBefore, sorterKeyTarget } from "./SlideSorter";
import { exportOptionWords } from "../ArtifactExport";
import { acquireLiveSlideThumb, maximumLiveSlideThumbs, releaseLiveSlideThumb } from "../../stage/SlideThumb";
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

test("Ids of the deck format read as names in the inspector and the export options", () => {
  assert.equal(optionLabel("two-column"), "Two columns");
  assert.equal(optionLabel("surface-alt"), "Alternate surface");
  assert.equal(optionLabel("editorial-dark"), "Editorial Dark");
  assert.equal(optionLabel("hero_kpi"), "Hero Kpi");
  assert.equal(optionLabel("none"), "None");

  assert.equal(exportOptionWords("includeBuildSteps"), "Include build steps");
  assert.equal(exportOptionWords("visual-copy"), "Visual copy");
  assert.equal(exportOptionWords("strict"), "Strict");
});

test("The sorter lands a dragged slide on the half it is dropped on, and its arrow keys walk the grid", () => {
  const slides = [{ id: "a" }, { id: "b" }, { id: "c" }];
  // "a" dragged: the others are what it lands among.
  const others = slides.filter(s => s.id !== "a");
  assert.equal(sorterDropBefore(others, "b", false), "b");
  assert.equal(sorterDropBefore(others, "b", true), "c");
  assert.equal(sorterDropBefore(others, "c", true), null, "After the last slide is the end of the deck.");

  // Seven slides in three columns: 0 1 2 / 3 4 5 / 6.
  assert.equal(sorterKeyTarget(7, 1, "ArrowRight", 3), 2);
  assert.equal(sorterKeyTarget(7, 1, "ArrowDown", 3), 4);
  assert.equal(sorterKeyTarget(7, 4, "ArrowUp", 3), 1);
  assert.equal(sorterKeyTarget(7, 5, "ArrowDown", 3), null, "No slide below in the last row.");
  assert.equal(sorterKeyTarget(7, 0, "ArrowLeft", 3), null);
  assert.equal(sorterKeyTarget(7, 3, "End", 3), 6);
  assert.equal(sorterKeyTarget(7, 0, "Home", 3), null, "Already there.");
  assert.equal(sorterKeyTarget(7, 3, "a", 3), null);
});

test("The presenter says where the show is and how long it has run", () => {
  assert.equal(presentPosition(0, 14, 0, 0), "1 / 14");
  assert.equal(presentPosition(4, 14, 2, 3), "5 / 14 · step 2/3");
  assert.equal(presentPosition(0, 0, 0, 0), "No slides");
  assert.equal(formatElapsed(0), "00:00");
  assert.equal(formatElapsed(754), "12:34");
  assert.equal(formatElapsed(3725), "1:02:05");
});

test("Only so many slide thumbnails load the compiled slide at once, and a place given back is taken again", () => {
  const owners = Array.from({ length: maximumLiveSlideThumbs + 1 }, (_, index) => Symbol(`thumb-${index}`));
  try {
    for (const owner of owners.slice(0, maximumLiveSlideThumbs)) assert.equal(acquireLiveSlideThumb(owner), true);
    const waiting = owners.at(-1)!;
    assert.equal(acquireLiveSlideThumb(waiting), false, "The deck of hundreds of slides never loads hundreds of documents.");
    assert.equal(acquireLiveSlideThumb(owners[0]!), true, "A thumbnail that holds a place keeps it.");
    releaseLiveSlideThumb(owners[0]!);
    assert.equal(acquireLiveSlideThumb(waiting), true);
  } finally {
    for (const owner of owners) releaseLiveSlideThumb(owner);
  }
});
