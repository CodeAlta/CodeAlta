import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { computeApcaLc, computeWcagRatio, evaluateNumericExpression, parseCssColor, rgbaToHex, shouldStackSegmentedOptions, shouldUseSelectForSegmented } from "./index";

test("evaluateNumericExpression evaluates safe arithmetic with optional CSS units and rejects unsafe input", () => {
  assert.equal(evaluateNumericExpression("16"), 16);
  assert.equal(evaluateNumericExpression("1500/2"), 750);
  assert.equal(evaluateNumericExpression("(1200 - 48) / 2"), 576);
  assert.equal(evaluateNumericExpression("16*1.5px"), 24);
  assert.equal(evaluateNumericExpression("-8 + 20rem"), 12);
  assert.equal(evaluateNumericExpression("10 / 0"), null);
  assert.equal(evaluateNumericExpression("alert(1)"), null);
  assert.equal(evaluateNumericExpression(""), null);
});

test("WCAG 2.2 AA contrast and advisory APCA Lc compute unrounded ratios and respect translucent backdrops", () => {
  assert.equal(rgbaToHex(parseCssColor("#0f766e")!), "#0f766e");
  assert.equal(parseCssColor("rgb(255, 0, 128)")?.r, 1);
  assert.equal(parseCssColor("not-a-color"), null);

  // Pure black on white = 21:1
  const max = computeWcagRatio("#000000", "#ffffff")!;
  assert.ok(Math.abs(max - 21) < 0.01);

  // Borderline #767777 on #FFFFFF is ~4.499 -> strictly < 4.5 (must NOT round up to pass!)
  const borderline = computeWcagRatio("#767777", "#ffffff")!;
  assert.ok(borderline < 4.5, `Expected < 4.5, got ${borderline}`);

  // #767676 on #FFFFFF is ~4.54 -> passes 4.5
  const pass = computeWcagRatio("#767676", "#ffffff")!;
  assert.ok(pass >= 4.5, `Expected >= 4.5, got ${pass}`);

  // Translucent background without backdrop returns null (manual review) instead of assuming white.
  assert.equal(computeWcagRatio("#ffffff", "rgba(15, 23, 42, 0.5)"), null);

  // Translucent dark background WITH dark opaque backdrop computes accurately.
  const withDarkBackdrop = computeWcagRatio("#ffffff", "rgba(15, 23, 42, 0.5)", parseCssColor("#0b1120"))!;
  assert.ok(withDarkBackdrop > 15, `Expected high contrast on dark backdrop, got ${withDarkBackdrop}`);

  // Advisory APCA: dark text on light bg is positive; light text on dark bg is negative.
  assert.ok(computeApcaLc("#111827", "#ffffff")! > 80);
  assert.ok(computeApcaLc("#f8fafc", "#0f172a")! < -80);
});

test("SegmentedProperty stacks wide/multi-option rows, switches to select for 5+ options, and prevents mid-word wrapping in CSS", () => {
  assert.equal(shouldStackSegmentedOptions([{ label: "Light" }, { label: "Dark" }]), false);
  assert.equal(shouldStackSegmentedOptions([{ label: "Light" }, { label: "Dark" }, { label: "High-contrast" }]), true);
  assert.equal(shouldStackSegmentedOptions([{ label: "Text style" }, { label: "Font stack" }]), true);

  assert.equal(shouldUseSelectForSegmented([{ label: "Light" }, { label: "Dark" }, { label: "High-contrast" }, { label: "Sepia" }]), false);
  assert.equal(shouldUseSelectForSegmented([{ label: "A" }, { label: "B" }, { label: "C" }, { label: "D" }, { label: "E" }]), true);

  const css = readFileSync(new URL("./inspector.css", import.meta.url), "utf8");
  assert.ok(/\.ca-prop-row\[data-stacked\]\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)/u.test(css));
  assert.ok(/\.ca-segmented-prop\s+\.bp6-button-text\s*\{[^}]*white-space:\s*nowrap/u.test(css));
  assert.ok(/\.ca-segmented-prop\s+\.bp6-button-text\s*\{[^}]*text-overflow:\s*ellipsis/u.test(css));
});
