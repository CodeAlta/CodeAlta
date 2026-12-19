import assert from "node:assert/strict";
import test from "node:test";
import {
  maximumRecentModelReferences,
  persistRecentModelReferences,
  recordRecentModelReference,
  restoreRecentModelReferences,
} from "./recentModelReferences";

test("restoreRecentModelReferences drops malformed entries and deduplicates case-insensitively", () => {
  assert.deepEqual(restoreRecentModelReferences(() => null), []);
  assert.deepEqual(restoreRecentModelReferences(() => "{bad json"), []);
  assert.deepEqual(restoreRecentModelReferences(() => "[]"), []);
  assert.deepEqual(restoreRecentModelReferences(() => { throw new Error("blocked"); }), []);

  const raw = JSON.stringify({
    recent: [
      { kind: "model", provider: "claude-code", model: "opus", effort: "High", at: 20 },
      { kind: "model", provider: "CLAUDE-CODE", model: "OPUS", effort: "high", at: 10 },
      { kind: "model", provider: "", model: "broken", effort: null, at: 5 },
      { kind: "agent", id: "plan", at: 15 },
      { kind: "agent", id: "PLAN", at: 12 },
      { kind: "model", provider: "p", model: "m", effort: {} },
      { kind: "model", provider: "p", model: "m", effort: "x".repeat(300) },
      { kind: "unknown", id: "nope" },
      null,
    ],
  });
  assert.deepEqual(restoreRecentModelReferences(() => raw), [
    { kind: "model", ref: "claude-code:opus@high", provider: "claude-code", model: "opus", effort: "high", at: 20 },
    { kind: "agent", ref: "agent:plan", id: "plan", at: 15 },
  ]);
});

test("recordRecentModelReference promotes duplicates to the front and bounds list length", () => {
  let list = restoreRecentModelReferences(() => null);
  for (let i = 0; i < maximumRecentModelReferences + 4; i++) {
    list = recordRecentModelReference(list, {
      kind: "model",
      ref: `p:m-${i}@low`,
      provider: "p",
      model: `m-${i}`,
      effort: "low",
      at: i,
    });
  }
  assert.equal(list.length, maximumRecentModelReferences);
  assert.equal(list[0].ref, `p:m-${maximumRecentModelReferences + 3}@low`);

  // Promoting an existing ref moves it to index 0 without duplicating.
  list = recordRecentModelReference(list, {
    kind: "model",
    ref: `p:m-${maximumRecentModelReferences}@low`,
    provider: "p",
    model: `m-${maximumRecentModelReferences}`,
    effort: "low",
    at: 999,
  });
  assert.equal(list.length, maximumRecentModelReferences);
  assert.equal(list[0].ref, `p:m-${maximumRecentModelReferences}@low`);

  let saved = "";
  assert.equal(persistRecentModelReferences(value => { saved = value; }, list), true);
  assert.deepEqual(restoreRecentModelReferences(() => saved), list);
  assert.equal(persistRecentModelReferences(() => { throw new Error("quota"); }, list), false);
});
