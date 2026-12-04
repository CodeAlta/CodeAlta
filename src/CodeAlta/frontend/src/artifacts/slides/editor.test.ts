import assert from "node:assert/strict";
import test from "node:test";
import { unwrapInspectPayload } from "./editor";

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
