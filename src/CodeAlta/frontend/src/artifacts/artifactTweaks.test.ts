import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import type { ArtifactViewTweak } from "./artifactHost";
import { allowedTweak, carriedTweaks, changedTweaks, givenTweaks, registeredTweaks, saidTweaks, sixDigitColor, slidTweak, startingTweaks, tweakValue, tweaksProblem } from "./ArtifactTweaks";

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
  for (const value of ["0", "32", "8", "+8", "8.0", "1e1"]) assert.ok(allowedTweak(gap, value), value);
  // Out of its range, off its step, or a number only for a language.
  for (const value of ["", " ", "-1", "33", "8.5", "7", "wide", "NaN", "Infinity", "0x10", " 8", "1_0"]) assert.ok(!allowedTweak(gap, value), value);
  assert.ok(allowedTweak({ ...gap, step: undefined }, "8.5") && allowedTweak({ ...gap, min: 0.1, step: 0.1 }, "0.3"));
  assert.ok(allowedTweak(dense, "true") && !allowedTweak(dense, "yes"));
  assert.ok(allowedTweak(theme, "cool") && !allowedTweak(theme, "hot"));
  assert.ok(allowedTweak(accent, "#fff") && allowedTweak(accent, "#C2410C") && !allowedTweak(accent, "red") && !allowedTweak(accent, "#12345"));
  assert.ok(allowedTweak(note, "Hello") && !allowedTweak(note, "a\nb") && !allowedTweak(note, "a\u0085b") && !allowedTweak(note, "x".repeat(501)));
  assert.ok(!allowedTweak(note, Object as unknown as string));
  for (const status of ["read_only", "changed", "invalid", "failed"]) assert.ok(tweaksProblem(status) in messages, status);
});

test("the id of a tweak names its value and nothing else of an object", () => {
  const named: ArtifactViewTweak[] = [{ id: "constructor", label: "Mode", kind: "text", value: null, options: [] }, { id: "toString", label: "Text", kind: "text", value: "a", options: [] }];
  const start = startingTweaks(named);
  assert.equal(tweakValue(start, "constructor"), undefined);
  assert.deepEqual(changedTweaks(named, start), []);
  // What a page is given is what a message carries: texts, of the tweaks that have one.
  assert.deepEqual(structuredClone(givenTweaks(named, start)), { toString: "a" });
  assert.deepEqual(givenTweaks(named, { ...start, constructor: "wide" }), { toString: "a", constructor: "wide" });
  assert.deepEqual(carriedTweaks(named, { ...start, constructor: "wide" }, start), { toString: "a", constructor: "wide" });
  // A number half typed is not a value yet.
  assert.deepEqual(givenTweaks(tweaks, { ...startingTweaks(tweaks), gap: "1e" }), { accent: "#2d72d2", dense: "false", theme: "warm" });
});

test("a slider draws a number a person can point at, and a field takes the others", () => {
  const gap = tweaks[1]!;
  assert.ok(slidTweak(gap) && slidTweak({ ...gap, step: undefined }) && slidTweak({ ...gap, min: -10, max: 10, step: 1 }));
  // No end, no range, or more places than a slider draws: its labels would be counted one by one.
  for (const other of [{ ...gap, max: undefined }, { ...gap, max: 0 }, { ...gap, step: 1e-9 }, { ...gap, min: 1e15, max: 1e15 + 2, step: 1 }, { ...gap, step: 64 }, tweaks[4]!])
    assert.ok(!slidTweak(other), JSON.stringify(other));
});

test("a colour is given to the control of the system with six digits", () => {
  assert.deepEqual(["#fff", "#C2410C", "#1aB", "red", ""].map(sixDigitColor), ["#ffffff", "#c2410c", "#11aabb", "#000000", "#000000"]);
});

test("a control the page declares has what the person set for it before, else what the page starts it with", () => {
  const declared: ArtifactViewTweak[] = [{ id: "accent", label: "Accent", kind: "color", value: "#2d72d2", options: [] }];
  const fromPage: ArtifactViewTweak[] = [
    { id: "gap", label: "Gap", kind: "number", value: "8", min: 0, max: 48, step: 4, options: [], fromPage: true },
    { id: "mode", label: "Mode", kind: "select", value: "nothing it lists", options: ["dense", "airy"], fromPage: true },
    { id: "note", label: "Note", kind: "text", options: [], fromPage: true },
  ];
  // The page declares them for the first time: each starts as the page says, when its control allows that.
  assert.deepEqual(registeredTweaks(declared, fromPage, { accent: "#c2410c" }), { accent: "#c2410c", gap: "8" });
  // The page was read again: what the person set stays, unless the control no longer allows it; what was set for a
  // control that is gone is gone.
  assert.deepEqual(registeredTweaks(declared, fromPage, { accent: "#c2410c", gap: "16", mode: "airy", note: "kept", old: "x" }),
    { accent: "#c2410c", gap: "16", mode: "airy", note: "kept" });
  assert.deepEqual(registeredTweaks(declared, fromPage, { gap: "17" }), { gap: "8" }, "A value its control does not step on gives way to the start.");
  // What the person set with a control of the page itself is taken when its control allows it; the rest stays.
  const all = [...declared, ...fromPage];
  assert.deepEqual(saidTweaks(all, { accent: "#2d72d2", gap: "8" }, { gap: "12", accent: "red", constructor: "x" }), { accent: "#2d72d2", gap: "12" });
  assert.deepEqual(saidTweaks(all, { gap: "8" }, { gap: "13" }), { gap: "8" }, "A value that is refused changes nothing, and the page is given what there is.");
  assert.equal(saidTweaks(all, { gap: "8" }, { unknown: "1" }), null, "Nothing of a control there is: nothing to give back.");
  // A control of the page is tried, and is nothing a save writes.
  assert.deepEqual(changedTweaks(declared, { accent: "#2d72d2", gap: "16" }), []);
  assert.deepEqual(givenTweaks([...declared, ...fromPage], { accent: "#2d72d2", gap: "16", mode: "nothing" }), { accent: "#2d72d2", gap: "16" });
});
