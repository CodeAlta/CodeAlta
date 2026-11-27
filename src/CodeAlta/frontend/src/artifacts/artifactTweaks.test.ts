import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import type { ArtifactViewTweak } from "./artifactHost";
import { allowedTweak, carriedTweaks, changedTweaks, startingTweaks, tweaksProblem } from "./ArtifactTweaks";

const tweaks: ArtifactViewTweak[] = [
  { id: "accent", label: "Accent", kind: "color", value: "#2d72d2", options: [] },
  { id: "gap", label: "Gap", kind: "number", value: "8", min: 0, max: 32, step: 2, options: [] },
  { id: "dense", label: "Dense", kind: "boolean", value: "false", options: [] },
  { id: "theme", label: "Theme", kind: "select", value: "warm", options: ["warm", "cool"] },
  { id: "note", label: "Note", kind: "text", value: null, options: [] },
];

test("a page starts with the values its manifest gives, and a save writes what the person changed", () => {
  const start = startingTweaks(tweaks);
  assert.deepEqual(start, { accent: "#2d72d2", gap: "8", dense: "false", theme: "warm" });
  assert.deepEqual(changedTweaks(tweaks, start), []);
  assert.deepEqual(changedTweaks(tweaks, { ...start, gap: "12", note: "Hello", other: "x" }), [{ id: "gap", value: "12" }, { id: "note", value: "Hello" }]);
});

test("what the person changed and did not save is kept when the view opens again", () => {
  const saved = startingTweaks(tweaks);
  const mine = { ...saved, gap: "12", theme: "cool" };
  // The files of the page changed: the manifest gives the same values, and mine stay.
  assert.deepEqual(carriedTweaks(tweaks, mine, saved), { accent: "#2d72d2", gap: "12", dense: "false", theme: "cool" });
  // An agent changed a value I had not touched: the page starts with the new one.
  const edited = tweaks.map(tweak => tweak.id === "accent" ? { ...tweak, value: "#c2410c" } : tweak);
  assert.equal(carriedTweaks(edited, mine, saved).accent, "#c2410c");
  // A tweak that is gone, or a value its control no longer allows, is not carried.
  const narrowed = tweaks.filter(tweak => tweak.id !== "theme").map(tweak => tweak.id === "gap" ? { ...tweak, max: 10 } : tweak);
  assert.deepEqual(carriedTweaks(narrowed, mine, saved), { accent: "#2d72d2", gap: "8", dense: "false" });
  // After a save the manifest gives my values: nothing is left to carry.
  const afterSave = tweaks.map(tweak => tweak.id === "gap" ? { ...tweak, value: "12" } : tweak);
  assert.deepEqual(changedTweaks(afterSave, carriedTweaks(afterSave, { ...saved, gap: "12" }, saved)), []);
});

test("a control allows the values the host would save", () => {
  const [accent, gap, dense, theme, note] = tweaks as [ArtifactViewTweak, ArtifactViewTweak, ArtifactViewTweak, ArtifactViewTweak, ArtifactViewTweak];
  for (const value of ["0", "32", "8.5"]) assert.ok(allowedTweak(gap, value), value);
  for (const value of ["", " ", "-1", "33", "wide", "NaN", "Infinity"]) assert.ok(!allowedTweak(gap, value), value);
  assert.ok(allowedTweak(dense, "true") && !allowedTweak(dense, "yes"));
  assert.ok(allowedTweak(theme, "cool") && !allowedTweak(theme, "hot"));
  assert.ok(allowedTweak(accent, "#fff") && allowedTweak(accent, "#C2410C") && !allowedTweak(accent, "red") && !allowedTweak(accent, "#12345"));
  assert.ok(allowedTweak(note, "Hello") && !allowedTweak(note, "a\nb") && !allowedTweak(note, "x".repeat(501)));
  for (const status of ["read_only", "invalid", "failed"]) assert.ok(tweaksProblem(status) in messages, status);
});
