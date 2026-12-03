import assert from "node:assert/strict";
import test from "node:test";
import { readExplorerView } from "./explorerView";

test("the kept view of the Explorer names a canvas, else the projects are shown", () => {
  assert.equal(readExplorerView("builtin:mobile/mobile-sessions"), "builtin:mobile/mobile-sessions");
  assert.equal(readExplorerView("plugin:global:board/view"), "plugin:global:board/view");
  for (const value of [null, "", "projects", "no-canvas", "/view", "plugin/", "plugin/bad id", "plugin/view\n", "a".repeat(601) + "/view"])
    assert.equal(readExplorerView(value), "projects", JSON.stringify(value));
});
