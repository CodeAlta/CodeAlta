import assert from "node:assert/strict";
import test from "node:test";
import type { ArtifactViewTweak } from "./artifactHost";
import { noPageTweaks, pageDeclared, pageDocumentStarted, pageEdited, pagePanelValues, pageReset, pageSaid, pageShown, pageTweakValues } from "./artifactPageTweaks";
import { carriedTweaks, changedTweaks, startingTweaks } from "./ArtifactTweaks";

const manifest: ArtifactViewTweak[] = [{ id: "accent", label: "Accent", kind: "color", value: "#2d72d2", options: [] }];
const gap: ArtifactViewTweak = { id: "gap", label: "Gap", kind: "number", value: "8", min: 0, max: 48, step: 4, options: [], fromPage: true };
const mode: ArtifactViewTweak = { id: "mode", label: "Mode", kind: "select", value: "nothing it lists", options: ["dense", "airy"], fromPage: true };
const note: ArtifactViewTweak = { id: "note", label: "Note", kind: "text", options: [], fromPage: true };
const started = pageDocumentStarted(noPageTweaks, "index.html");

test("a page declares its controls: never those of the manifest, and a start its control does not allow is none", () => {
  const state = pageDeclared(started, manifest, [gap, mode, note, { ...manifest[0], label: "The accent again", fromPage: true }], false);
  assert.deepEqual(state.controls.map(tweak => [tweak.id, tweak.value ?? null]), [["gap", "8"], ["mode", null], ["note", null]]);
  assert.deepEqual(pageTweakValues(state), { gap: "8" });
  assert.deepEqual(pagePanelValues(state), { gap: "8" });
  // Asking for the values the page starts with gives nothing a control refuses.
  assert.deepEqual(pageTweakValues(pageReset(pageEdited(state, "mode", "airy"))), { gap: "8" });
});

test("what the person set for a control of the page is kept apart from what the page starts with, and goes with its document", () => {
  let state = pageDeclared(started, manifest, [gap, mode], false);
  state = pageEdited(pageEdited(state, "gap", "16"), "mode", "airy");
  assert.deepEqual(state.edits, { gap: "16", mode: "airy" });
  // A number half typed is shown in the panel, and is no value for the page yet.
  const typing = pageEdited(state, "gap", "1");
  assert.deepEqual([pagePanelValues(typing).gap, pageTweakValues(typing).gap], ["1", "8"]);
  assert.equal(pageEdited(state, "accent", "#000000"), state, "A tweak of the manifest is none of the page.");

  // The same document read again declares its controls again: what the person set comes back; a start that changed
  // is the new start where the person set nothing.
  let again = pageDocumentStarted(state, "index.html");
  assert.deepEqual([again.controls.length, again.edits], [0, { gap: "16", mode: "airy" }]);
  again = pageDeclared(again, manifest, [{ ...gap, value: "12" }, note], false);
  assert.deepEqual(pageTweakValues(again), { gap: "16" });
  assert.deepEqual(again.edits, { gap: "16" }, "What was set for a control that is gone is gone with it.");
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(pageReset(state), "index.html"), manifest, [{ ...gap, value: "12" }], false)), { gap: "12" });
  // A value the control no longer allows gives way to the start.
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(state, "index.html"), manifest, [{ ...gap, max: 12 }], false)), { gap: "8" });

  // Another document that declares a control of the same id starts it as it says; a page that takes its controls
  // back takes what was set for them too.
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(state, "pages/two.html"), manifest, [gap], false)), { gap: "8" });
  const withdrawn = pageDeclared(state, manifest, [], false);
  assert.deepEqual([withdrawn.controls.length, withdrawn.edits], [0, {}]);
  assert.deepEqual(pageTweakValues(pageDeclared(withdrawn, manifest, [gap], false)), { gap: "8" });
});

test("a page changes the values of its own controls, and none of the manifest", () => {
  const state = pageDeclared(started, manifest, [gap, mode], false);
  // A value its control allows is kept, and the page is given what there is.
  let said = pageSaid(state, { gap: "12", accent: "#ff0000", constructor: "x", unknown: "1" });
  assert.deepEqual([said.state.edits, said.answer], [{ gap: "12" }, true]);
  assert.deepEqual(pageTweakValues(said.state), { gap: "12" });
  // What a page says of a tweak of the manifest changes nothing: a save writes what the person set, never what a page said.
  const values = { accent: "#2d72d2" };
  assert.deepEqual(changedTweaks(manifest, values), []);
  assert.deepEqual([pageSaid(state, { accent: "#ff0000" }).state, pageSaid(state, { accent: "#ff0000" }).answer], [state, false]);
  // A value that is refused changes nothing, and the page is given what there is, so that it shows it.
  said = pageSaid(said.state, { gap: "13" });
  assert.deepEqual([said.state.edits, said.answer], [{ gap: "12" }, true]);
  // A page that says what the tab has already is answered nothing: one that echoes what it is given comes to rest.
  const echoed = pageSaid(said.state, { gap: "12" });
  assert.deepEqual([echoed.state === said.state, echoed.answer], [true, false]);
  assert.deepEqual(pageSaid(state, { gap: "8" }), { state, answer: false }, "The value it starts with is no change.");
});

test("a document the person does not see yet changes nothing that shows, and is taken when it is shown", () => {
  const shown = pageEdited(pageDeclared(started, manifest, [gap], false), "gap", "16");
  // The page that follows a change of the files starts behind the one before, and declares other controls.
  let state = pageDocumentStarted(shown, "index.html", true);
  state = pageDeclared(state, manifest, [note], true);
  assert.deepEqual([state.controls.map(tweak => tweak.id), state.edits, state.staged?.controls.map(tweak => tweak.id)], [["gap"], { gap: "16" }, ["note"]]);
  // It breaks and is never shown: the one before keeps its controls and what was set. It is shown: its controls are taken.
  assert.deepEqual(pageTweakValues(state), { gap: "16" });
  const taken = pageShown(state, manifest);
  assert.deepEqual([taken.controls.map(tweak => tweak.id), taken.edits, taken.staged], [["note"], {}, null]);
  // One that declares the same control again gets what the person set; one that declares nothing has none.
  assert.deepEqual(pageTweakValues(pageShown(pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [gap], true), manifest)), { gap: "16" });
  assert.deepEqual(pageShown(pageDocumentStarted(shown, "index.html", true), manifest).controls, []);
  assert.equal(pageShown(shown, manifest), shown);
});

test("the values of the manifest are carried as they were before a page had controls: what a page declared is none of them", () => {
  // The manifest takes an id a page had declared: what was set for the control of the page is no value of the tweak.
  const page = pageEdited(pageDeclared(started, manifest, [gap], false), "gap", "16");
  const next = [...manifest, { ...gap, fromPage: undefined, value: "4" }];
  const carried = carriedTweaks(next, { accent: "#2d72d2" }, startingTweaks(manifest));
  assert.deepEqual([carried, changedTweaks(next, carried)], [{ accent: "#2d72d2", gap: "4" }, []]);
  assert.deepEqual(pageDeclared(pageDocumentStarted(page, "index.html"), next, [gap], false).controls, [], "The control is the manifest's now.");
  // A tweak the manifest no longer has is not kept.
  assert.deepEqual(carriedTweaks([], { accent: "#ff0000" }, { accent: "#2d72d2" }), {});
});
