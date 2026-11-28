import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { exportProblem, findingLine, placeLabel, revisionLine } from "./ArtifactExport";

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

test("a place of a store is named by its store and its name, and a revision by when, by whom and its id", () => {
  const again = (store: string) => `New revision in ${store}`;
  assert.equal(placeLabel({ store: "zip", storeName: "Zip files", location: "/drive", name: "Shared", kept: false }, again), "Zip files — Shared");
  assert.equal(placeLabel({ store: "zip", storeName: "Zip files", location: null, name: "Shared", kept: true }, again), "New revision in Zip files — Shared");
  // A store that told no place for the artifact it keeps is named alone.
  assert.equal(placeLabel({ store: "microsoft-365", storeName: "Microsoft 365", location: null, name: "", kept: true }, again), "New revision in Microsoft 365");
  const day = (date: Date) => date.toISOString().slice(0, 10);
  assert.equal(revisionLine({ id: "r7", modifiedAt: "2026-11-27T10:00:00+00:00", author: "ada@example.com", pinned: false, current: true }, day), "2026-11-27 — ada@example.com — r7");
  assert.equal(revisionLine({ id: "r1", modifiedAt: null, author: null, pinned: true, current: false }, day), "r1");
  assert.equal(revisionLine({ id: "r2", modifiedAt: "not a date", pinned: false, current: false }, day), "r2");
});

test("a store that refuses a write, or a conflict, is said in words of its own", () => {
  assert.notEqual(exportProblem("conflict"), exportProblem("failed"));
  assert.notEqual(exportProblem("refused"), exportProblem("failed"));
});
