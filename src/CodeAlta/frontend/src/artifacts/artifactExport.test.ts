import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { exportProblem, findingLine } from "./ArtifactExport";

test("an export that wrote nothing says why, in words, unless the person chose it", () => {
  for (const status of ["ok", "cancelled", "secrets"]) assert.equal(exportProblem(status), null, status);
  const told = ["declined", "too_many", "invalid_name", "failed"].map(status => exportProblem(status)!);
  for (const message of told) assert.ok(message in messages, message);
  assert.equal(new Set(told).size, told.length);
  assert.equal(exportProblem("unavailable"), exportProblem("failed"));
});

test("a secret is told by where it is", () => {
  assert.equal(findingLine({ path: "notes.md", line: 3, rule: "known-secret", preview: "corr… (28 characters)" }), "notes.md:3 — known-secret (corr… (28 characters))");
  assert.equal(findingLine({ path: "data/q4.json", line: 12, rule: "private-key" }), "data/q4.json:12 — private-key");
});
