import assert from "node:assert/strict";
import test from "node:test";
import { artifactTypeCall } from "./ArtifactTypeChoice";

test("choosing a type of artifact writes the call of its skill, or names the type in words", () => {
  assert.deepEqual(artifactTypeCall({ id: "page", name: "Page", description: "An HTML page.", command: "page", skill: "artifact-page" }), { skill: "/artifact-page" });
  assert.deepEqual(artifactTypeCall({ id: "acme.board", name: "Board", description: "A board.", command: "acme-board", skill: null }), { text: "Create an artifact of type `acme.board` (Board): " });
});
