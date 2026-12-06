import assert from "node:assert/strict";
import test from "node:test";
import { explorerViewModes, persistExplorerViewMode, toggleExplorerViewMode } from "./explorerViewMode";

test("explorer view mode toggles between tree and cards and persists safely", () => {
  assert.deepEqual(explorerViewModes, ["tree", "cards"]);
  assert.equal(toggleExplorerViewMode("tree"), "cards");
  assert.equal(toggleExplorerViewMode("cards"), "tree");

  let saved = "";
  assert.equal(persistExplorerViewMode(value => { saved = value; }, "cards"), true);
  assert.equal(saved, "cards");
  assert.equal(persistExplorerViewMode(() => { throw new Error("quota"); }, "tree"), false);
});
