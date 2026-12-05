import assert from "node:assert/strict";
import test from "node:test";
import type { ArtifactViewTweak } from "./artifactHost";
import { noPageTweaks, pageDeclared, pageDocumentStarted, pageEdited, pagePanelValues, pageReset, pageSaid, pageShown, pageTweakValues, pageViewChanged } from "./artifactPageTweaks";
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
  // A value the control no longer allows gives way to the start, in the page and in the panel: both show the same.
  const narrowed = pageDeclared(pageDocumentStarted(state, "index.html"), manifest, [{ ...gap, max: 12 }, { ...mode, kind: "boolean", value: "true", options: [] }], false);
  assert.deepEqual([pageTweakValues(narrowed), pagePanelValues(narrowed), narrowed.edits], [{ gap: "8", mode: "true" }, { gap: "8", mode: "true" }, {}]);

  // Another document that declares a control of the same id starts it as it says; a page that takes its controls
  // back takes what was set for them too.
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(state, "pages/two.html"), manifest, [gap], false)), { gap: "8" });
  const withdrawn = pageDeclared(state, manifest, [], false);
  assert.deepEqual([withdrawn.controls.length, withdrawn.edits], [0, {}]);
  assert.deepEqual(pageTweakValues(pageDeclared(withdrawn, manifest, [gap], false)), { gap: "8" });
});

test("a page that declares what it declared already changed nothing", () => {
  const state = pageEdited(pageDeclared(started, manifest, [gap, note], false), "gap", "16");
  // (The same controls, made anew as the bridge makes them each time: the window has nothing to answer.)
  assert.equal(pageDeclared(state, manifest, [{ ...gap }, { ...note }], false), state);
  assert.notEqual(pageDeclared(state, manifest, [{ ...gap, max: 96 }, note], false), state);
  assert.notEqual(pageDeclared(state, manifest, [gap], false), state);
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
  // What the person was typing in the panel and did not finish gives way to what they set in the page, also when
  // that is the value the page has already.
  const typing = pageEdited(state, "gap", "1");
  assert.deepEqual([pagePanelValues(typing).gap, pageTweakValues(typing).gap], ["1", "8"]);
  const set = pageSaid(typing, { gap: "8" });
  assert.deepEqual([pagePanelValues(set.state).gap, set.answer], ["8", false]);
});

test("a control declared again as another kind is another control: what was set for the one before is not its value", () => {
  // A text the person set, which a switch would read as off; a number, which a text would show as it is.
  const text: ArtifactViewTweak = { id: "dark", label: "Dark", kind: "text", value: "no", options: [], fromPage: true };
  const toggle: ArtifactViewTweak = { ...text, kind: "boolean", value: "true" };
  const typed = pageEdited(pageDeclared(started, manifest, [text, gap], false), "dark", "false");
  assert.deepEqual(pageTweakValues(pageDeclared(typed, manifest, [toggle, gap], false)), { dark: "true", gap: "8" });
  assert.deepEqual(pageTweakValues(pageDeclared(typed, manifest, [{ ...text, label: "Dark mode" }, gap], false)), { dark: "false", gap: "8" }, "The same kind keeps it.");
  // Also when the document is read again, when it waits behind the page before, and for a value the page said.
  const loose: ArtifactViewTweak = { ...gap, kind: "text", value: "1rem", min: undefined, max: undefined, step: undefined };
  const set = pageSaid(pageDeclared(started, manifest, [gap], false), { gap: "16" }).state;
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(set, "index.html"), manifest, [loose], false)), { gap: "1rem" });
  assert.deepEqual(pageTweakValues(pageShown(pageDeclared(pageDocumentStarted(set, "index.html", true), manifest, [loose], true), manifest)), { gap: "1rem" });
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(set, "index.html"), manifest, [gap], false)), { gap: "16" });
});

test("a document the person does not see yet changes nothing that shows, and is taken when it is shown", () => {
  const shown = pageEdited(pageDeclared(started, manifest, [gap], false), "gap", "16");
  // The page that follows a change of the files starts behind the one before, and declares other controls.
  let state = pageDocumentStarted(shown, "index.html", true);
  state = pageDeclared(state, manifest, [note], true);
  assert.deepEqual([state.controls.map(tweak => tweak.id), state.edits, state.staged?.declared?.map(tweak => tweak.id)], [["gap"], { gap: "16" }, ["note"]]);
  // It breaks and is never shown: the one before keeps its controls and what was set. It is shown: its controls are taken.
  assert.deepEqual(pageTweakValues(state), { gap: "16" });
  const taken = pageShown(state, manifest);
  assert.deepEqual([taken.controls.map(tweak => tweak.id), taken.edits, taken.staged], [["note"], {}, null]);
  // One that declares the same control again gets what the person set; one that declares nothing has none.
  assert.deepEqual(pageTweakValues(pageShown(pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [gap], true), manifest)), { gap: "16" });
  assert.deepEqual(pageShown(pageDocumentStarted(shown, "index.html", true), manifest).controls, []);
  assert.equal(pageShown(shown, manifest), shown);
  // A page that said nothing yet took nothing back: what was set stays for when it declares. One that declared none
  // did take its controls back, and what was set for them with it.
  const silent = pageShown(pageDocumentStarted(shown, "index.html", true), manifest);
  assert.deepEqual(pageTweakValues(pageDeclared(silent, manifest, [gap], false)), { gap: "16" });
  const withdrawn = pageShown(pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [], true), manifest);
  assert.deepEqual([withdrawn.edits, pageTweakValues(pageDeclared(withdrawn, manifest, [gap], false))], [{}, { gap: "8" }]);
  // One that took its controls back and declared them again while it waited starts them as it says: what was set
  // before was of the controls it took back. The page in front keeps its value meanwhile.
  let again = pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [], true);
  again = pageDeclared(again, manifest, [gap], true);
  assert.deepEqual([pageTweakValues(again), pageTweakValues(pageShown(again, manifest))], [{ gap: "16" }, { gap: "8" }]);
  // Each thing it declared while it waited is heard as it would be were it shown: a control it did not declare for
  // a time is another control when it comes back, as it is for a page the person sees.
  let partly = pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [note], true);
  partly = pageDeclared(partly, manifest, [note, gap], true);
  const seen = pageDeclared(pageDeclared(pageDocumentStarted(shown, "index.html"), manifest, [note], false), manifest, [note, gap], false);
  assert.deepEqual([pageTweakValues(pageShown(partly, manifest)), pageTweakValues(seen)], [{ gap: "8" }, { gap: "8" }]);
  // A document of another path that waited does not get what was set in the one before.
  assert.deepEqual(pageTweakValues(pageShown(pageDeclared(pageDocumentStarted(shown, "pages/two.html", true), manifest, [gap], true), manifest)), { gap: "8" });
});

test("the controls of a page go with its view, and one the manifest takes is the manifest's", () => {
  const shown = pageEdited(pageDeclared(started, manifest, [gap, note], false), "gap", "16");
  // The view is replaced and nothing is kept in front (the person reloaded it, or it could not be read): no control
  // of the page before stays, also when the page that follows never starts. What was set waits for the same document.
  const gone = pageViewChanged(shown, manifest, false);
  assert.deepEqual([gone.controls, gone.edits, gone.path], [[], { gap: "16" }, "index.html"]);
  assert.deepEqual(pageTweakValues(pageDeclared(pageDocumentStarted(gone, "index.html"), manifest, [gap], false)), { gap: "16" });
  // The page before is kept in front while the next one starts: its controls stay, but what waited behind it was
  // of a view that is gone.
  const staged = pageDeclared(pageDocumentStarted(shown, "index.html", true), manifest, [mode], true);
  const kept = pageViewChanged(staged, manifest, true);
  assert.deepEqual([kept.controls.map(tweak => tweak.id), kept.staged, kept.edits], [["gap", "note"], null, { gap: "16" }]);
  assert.equal(pageShown(kept, manifest), kept, "Nothing of the view that is gone is taken.");
  // The manifest has `gap` by now: it is no control of a page any more, and what was set for it as one is nothing
  // of the manifest's tweak.
  const taken = pageViewChanged(shown, [...manifest, { ...gap, fromPage: undefined, value: "4" }], true);
  assert.deepEqual([taken.controls.map(tweak => tweak.id), taken.edits], [["note"], {}]);
  assert.equal(pageViewChanged(pageDeclared(started, manifest, [gap], false), manifest, true).controls.length, 1);
  assert.equal(pageViewChanged(noPageTweaks, manifest, false), noPageTweaks);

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
