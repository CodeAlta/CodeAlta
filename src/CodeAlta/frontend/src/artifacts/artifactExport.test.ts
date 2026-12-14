import assert from "node:assert/strict";
import test from "node:test";
import { messages } from "../localization";
import { exportOptionsJson, exportProblem, findingLine, isOpenableExportPath, parseExportOptionsSchema, placeKey, placeLabel, revisionLine } from "./ArtifactExport";

test("an option that is an object of options is a section of its own, and its options go back in an object", () => {
  const fields = parseExportOptionsSchema(JSON.stringify({ type: "object", properties: {
    profile: { type: "string", enum: ["editable", "strict"], default: "strict" },
    navigation: { type: "object", title: "Navigation", description: "Besides the keys.", properties: {
      buttons: { type: "boolean", title: "Buttons", default: true },
      swipe: { type: "boolean" },
      deeper: { type: "object", properties: { lost: { type: "boolean" } } },
      mode: { type: "string", enum: ["a", "b"] },
    } },
    "page.size": { type: "boolean", default: true },
  } }));
  // A section holds checkboxes, one level deep: a deeper object and a list of choices in it are left out.
  assert.deepEqual(fields.map(field => [field.key, field.label, field.defaultValue, field.section?.label ?? null]), [
    ["profile", "Profile", "strict", null],
    ["navigation.buttons", "Buttons", true, "Navigation"],
    ["navigation.swipe", "Swipe", false, "Navigation"],
    ["page.size", "Page.size", true, null],
  ]);
  assert.equal(fields[1]!.section?.description, "Besides the keys.");
  // An option whose name has a dot stays an option of its own.
  assert.equal(exportOptionsJson(fields, { profile: "strict", "navigation.buttons": true, "navigation.swipe": false, "page.size": true }),
    '{"profile":"strict","navigation":{"buttons":true,"swipe":false},"page.size":true}');
});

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
  // Who the store is signed in as is said with it: the same place of another account is another place.
  assert.equal(placeLabel({ store: "google-drive", storeName: "Google Drive", location: "root", name: "My Drive", kept: false, account: "ada@example.com" }, again), "Google Drive (ada@example.com) — My Drive");
  assert.equal(placeLabel({ store: "google-drive", storeName: "Google Drive", location: null, name: "", kept: true, account: "ada@example.com" }, again), "New revision in Google Drive (ada@example.com)");
  const day = (date: Date) => date.toISOString().slice(0, 10);
  assert.equal(revisionLine({ id: "r7", modifiedAt: "2026-11-27T10:00:00+00:00", author: "ada@example.com", pinned: false, current: true }, day), "2026-11-27 — ada@example.com — r7");
  assert.equal(revisionLine({ id: "r1", modifiedAt: null, author: null, pinned: true, current: false }, day), "r1");
  assert.equal(revisionLine({ id: "r2", modifiedAt: "not a date", pinned: false, current: false }, day), "r2");
  // A commit of git: what its writer said of it, and its id as git shortens it.
  assert.equal(revisionLine({ id: "0123456789abcdef0123456789abcdef01234567", modifiedAt: "2026-11-27T10:00:00+00:00", author: "Ada", summary: "Add the chart", pinned: false, current: false }, day),
    "2026-11-27 — Ada — Add the chart — 0123456789");
});

test("a store that refuses a write, or a conflict, is said in words of its own", () => {
  assert.notEqual(exportProblem("conflict"), exportProblem("failed"));
  assert.notEqual(exportProblem("refused"), exportProblem("failed"));
  assert.notEqual(exportProblem("changed"), exportProblem("failed"));
  // What failed in a push is not said as an export that failed.
  assert.notEqual(exportProblem("failed", true), exportProblem("failed"));
  assert.equal(exportProblem("invalid", true), exportProblem("failed", true));
  assert.equal(exportProblem("cancelled", true), null);
});

test("a place is named by its store and its id, whatever the order of the list", () => {
  const shared = { store: "zip", storeName: "Zip files", location: "/drive", name: "Shared", kept: false, choice: "c1" };
  // (Also when the list that is read again names it another way for the host: what was chosen stays chosen.)
  assert.equal(placeKey(shared), placeKey({ ...shared, name: "Renamed", storeName: "Zips", choice: "c2" }));
  assert.notEqual(placeKey(shared), placeKey({ ...shared, location: "/drive2" }));
  assert.notEqual(placeKey(shared), placeKey({ ...shared, store: "folder" }));
  // Where the artifact is kept names no place: it is not the place of the same store that has an id.
  assert.notEqual(placeKey({ ...shared, location: null, kept: true }), placeKey(shared));
  assert.equal(placeKey({ ...shared, location: null, kept: true }), placeKey({ ...shared, location: undefined, kept: true }));
});

test("isOpenableExportPath allows safe document formats and refuses executable/script extensions", () => {
  for (const ok of ["C:\\out\\deck.pptx", "/tmp/report.pdf", "index.html", "chart.svg", "notes.md", "bundle.zip"]) {
    assert.equal(isOpenableExportPath(ok), true, ok);
  }
  for (const bad of ["C:\\out\\run.exe", "script.ps1", "install.bat", "launch.cmd", "payload.sh", "app.msi", "", null]) {
    assert.equal(isOpenableExportPath(bad), false, String(bad));
  }
});
