import assert from "node:assert/strict";
import test from "node:test";
import { findTokenDependents, formatApcaLc, formatWcagRatio, isContrastAttention, safePreviewColor } from "./auditModel";

test("audit formatting handles omitted/undefined wcagRatio and apcaLc (WhenWritingNull JSON) without throwing", () => {
  // Regression: deleting a referenced token leaves an unresolved alias whose audit entry omits wcagRatio/apcaLc.
  const missingEntry = {
    mode: "light",
    foregroundToken: "color.action",
    foregroundColor: "{color.accent}",
    backgroundToken: "color.surface",
    backgroundColor: "#FAF8F4",
    role: "ui",
    wcagRatio: undefined,
    requiredRatio: 3.0,
    wcagStatus: "manual-review",
    apcaLc: undefined,
  };

  assert.equal(formatWcagRatio(missingEntry.wcagRatio), "n/a");
  assert.equal(formatWcagRatio(null), "n/a");
  assert.equal(formatWcagRatio(5.341, "en-US"), "5.34:1");
  assert.equal(formatWcagRatio(5.341, "de-DE"), "5,34:1");

  assert.equal(formatApcaLc(missingEntry.apcaLc), null);
  assert.equal(formatApcaLc(null), null);
  assert.equal(formatApcaLc(72.4, "en-US"), "Lc +72");
  assert.equal(formatApcaLc(-83.2, "en-US"), "Lc -83");

  assert.equal(isContrastAttention(missingEntry), true);
  assert.equal(isContrastAttention({ ...missingEntry, wcagStatus: "pass-aa", wcagRatio: 3.2, requiredRatio: 3.0 }), true);
  assert.equal(isContrastAttention({ ...missingEntry, wcagStatus: "pass-aaa", wcagRatio: 16.1, requiredRatio: 4.5 }), false);

  assert.equal(safePreviewColor("(missing)", "#888"), "#888");
  assert.equal(safePreviewColor("{color.accent}", "#888"), "#888");
  assert.equal(safePreviewColor("#B83722", "#888"), "#B83722");
});

test("findTokenDependents reports all alias and contrast references across modes before token deletion", () => {
  const deps = findTokenDependents({
    light: [
      { path: "color.accent" },
      { path: "color.action", aliasTarget: "color.accent" },
      { path: "color.on-accent", contrastAgainst: "color.accent" },
      { path: "color.surface" },
    ],
    dark: [
      { path: "color.accent" },
      { path: "color.action", aliasTarget: "color.accent" },
      { path: "color.highlight", aliasTarget: "color.accent" },
    ],
  }, "color.accent");

  assert.deepEqual(deps, ["color.action", "color.highlight", "color.on-accent"]);
  assert.deepEqual(findTokenDependents(null, "color.accent"), []);
});
