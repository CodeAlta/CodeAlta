import assert from "node:assert/strict";
import test from "node:test";
import type { WorkspaceSnapshot } from "#neoastra";
import { artifactFolderLimit, artifactTab, editorTab, emptyFileTabs, fileTabKey, isArtifactTab, openFileTab, persistFileTabs, reconcileFileTabs, renameArtifactTab, restoreFileTabs,
  sameFileTab, type FileTabs } from "../fileTabs";
import { fileTabLook } from "../fileTabLook";
import { messages } from "../localization";
import { fileTabRef, readTransfer, spaceBound, tabRefKind, transferOf } from "../windows/tabRefs";
import { asksLines, keptAfterReload, openProblem, trustLook, trustProblem } from "./ArtifactTab";
import type { ArtifactViewOpened } from "./artifactHost";

const project = { id: "p", path: "/p" };
const report = artifactTab({ folder: "/p/artifacts/report", title: "Report", project });
const loose = artifactTab({ folder: "/elsewhere/deck" });
const catalog: WorkspaceSnapshot = { configured: true, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false,
  projects: [{ id: "p", name: "Project", path: "/p", archived: false }], sessions: [] };

test("the tab of an artifact is its folder: two folders are two tabs, and one folder is one tab whatever else the tab says", () => {
  assert.deepEqual(report, { projectId: "p", projectPath: "/p", view: "artifact", key: "/p/artifacts/report", name: "Report" });
  assert.deepEqual(loose, { projectId: "", projectPath: "", view: "artifact", key: "/elsewhere/deck" });
  assert.ok(isArtifactTab(report) && !isArtifactTab(editorTab(project)));
  assert.notEqual(fileTabKey(report), fileTabKey(loose));
  assert.notEqual(fileTabKey(report), fileTabKey(editorTab(project)));
  // The same folder, opened once with its project and its title and once without: the same tab.
  assert.ok(sameFileTab(report, artifactTab({ folder: "/p/artifacts/report" })));
  assert.equal(artifactTab({ folder: "/x", title: "t".repeat(300) }).name?.length, 200);
  assert.deepEqual(fileTabLook(report), { icon: "artifact", tone: "teal" });
});

test("a window names the tab of an artifact by its folder, and keeps one of a project in the space of that project", () => {
  assert.equal(fileTabRef(report), "artifact:/p/artifacts/report");
  assert.equal(tabRefKind(fileTabRef(report)), "artifact");
  assert.notEqual(fileTabRef(report), fileTabRef(loose));
  assert.equal(spaceBound({ file: report }), true);
  assert.equal(spaceBound({ file: loose }), false);
  assert.deepEqual(readTransfer(transferOf({ file: report })), { file: report });
  // The longest folder a tab names fits the reference the host keeps (1024 characters at most).
  assert.ok(fileTabRef(artifactTab({ folder: "/" + "a".repeat(artifactFolderLimit - 1) })).length <= 1024);
});

test("the tabs of artifacts are kept for the next start, and one that is not understood is left out", () => {
  let stored = "";
  const state: FileTabs = { open: [report, loose], active: loose, closed: [] };
  assert.equal(persistFileTabs(value => { stored = value; }, state), true);
  assert.deepEqual(restoreFileTabs(() => stored), state);
  const read = (tab: unknown) => restoreFileTabs(() => JSON.stringify({ version: 1, open: [tab], active: null }))?.open ?? [];
  for (const tab of [
    { ...report, key: "" }, { ...report, key: 4 }, { ...report, key: "/" + "a".repeat(artifactFolderLimit) }, { ...report, name: "" }, { ...report, name: "t".repeat(201) },
    // Half of a project.
    { ...report, projectPath: "" }, { ...report, projectId: "" }, { ...report, projectId: 4 }, { view: "artifact", key: "/x" },
  ]) assert.deepEqual(read(tab), [], JSON.stringify(tab));
  assert.deepEqual(read({ ...report, extra: true }), [report]);
});

test("an artifact of no project lasts, and one of a project lasts as long as its project is in the space", () => {
  const other = artifactTab({ folder: "/q/artifacts/deck", project: { id: "q", path: "/q" } });
  const state: FileTabs = { open: [report, loose, other], active: other, closed: [] };
  assert.deepEqual(reconcileFileTabs(state, catalog), { open: [report, loose], active: null, closed: [] });
  const kept: FileTabs = { open: [report, loose], active: report, closed: [] };
  assert.equal(reconcileFileTabs(kept, catalog), kept);
});

test("the title its view read is the title of the tab, where the tab is", () => {
  const state = openFileTab(openFileTab(emptyFileTabs(), loose), report);
  const renamed = renameArtifactTab(state, loose, "Deck");
  assert.deepEqual(renamed.open.map(tab => tab.name), ["Deck", "Report"]);
  assert.deepEqual(renamed.open.map(tab => tab.key), state.open.map(tab => tab.key));
  assert.ok(sameFileTab(renamed.active, state.active));
  assert.equal(renameArtifactTab(renamed, loose, "Deck"), renamed, "the same state when nothing changes");
  assert.equal(renameArtifactTab(state, artifactTab({ folder: "/none" }), "None"), state);
});

test("the trust of an artifact and a view that did not open are told with messages the window has", () => {
  for (const trust of ["project", "trusted", "untrusted", "refused"]) {
    const look = trustLook(trust);
    assert.ok(look && look.label in messages && look.detail in messages, trust);
    assert.equal(look.warning, trust === "untrusted" || trust === "refused");
  }
  assert.equal(trustLook("notNeeded"), null);
  assert.equal(trustLook("something else"), null);
  for (const status of ["not_found", "outside_project", "invalid_artifact", "unavailable", "failed", "stale_epoch", "closed"]) assert.ok(openProblem(status) in messages, status);
  assert.notEqual(openProblem("not_found"), openProblem("failed"));
});

test("what a trust would cover is told thing by thing, and a trust that was not given says why when there is a why", () => {
  const asks = { hash: "h", canBeTrusted: true, pluginFiles: ["plugin/plugin.cs", "plugin/helper.cs"], packages: ["Markdig@0.37.0"],
    network: Array.from({ length: 8 }, (_, index) => `https://cdn${index}.example.com`), downloads: true, sessions: true, problems: [] };
  const lines = asksLines(asks);
  assert.deepEqual(lines.map(line => line.message), ["code that runs on this computer with your rights ({count} files): {list}", "packages its code brings in: {list}", "the network: {list}",
    "saving files on this computer", "starting sessions of an agent"]);
  for (const line of lines) assert.ok(line.message in messages, line.message);
  assert.deepEqual(lines[0].values, { count: 2, list: "plugin/plugin.cs, plugin/helper.cs" });
  // Everything is named, however long the list: a person trusts what they could read.
  assert.equal(String(lines[2].values?.list).split(", ").length, 8);
  assert.ok(String(lines[2].values?.list).endsWith("https://cdn7.example.com"));
  // A copy that only asks for the network has one line.
  assert.deepEqual(asksLines({ ...asks, pluginFiles: [], packages: [], downloads: false, sessions: false }).map(line => line.message), ["the network: {list}"]);

  assert.equal(trustProblem("trusted"), null);
  assert.equal(trustProblem("declined"), null, "A person who says no is told nothing more.");
  for (const answer of ["unavailable", "changed", "failed"] as const) assert.ok(trustProblem(answer)! in messages, answer);
  assert.ok("The trust could not be taken back." in messages, "A trust that stays is not said to be one that was not recorded.");
});

test("the page before stays shown while the page that follows a change of the files starts, when it was good", () => {
  const view = (token: string, trust = "project", network: string[] = []): ArtifactViewOpened => ({
    token, url: `artifact://o/v/${token}/index.html`, prefix: `artifact://o/v/${token}/`, folder: "/p/report", revision: "r", trust, hasCode: false, network, stamp: token,
  });
  const a = view("a"), b = view("b"), c = view("c");
  // The files changed: the good page stays until the new one is.
  assert.deepEqual(keptAfterReload(null, a, b, true, false), { token: "a", url: a.url });
  // They changed again before the new one was good: the last good page is still the one kept.
  assert.deepEqual(keptAfterReload({ token: "a", url: a.url }, b, c, false, false), { token: "a", url: a.url });
  // A page that had a problem, or had not started, is not worth keeping.
  assert.equal(keptAfterReload(null, a, b, false, false), null);
  // The person asked for the reload: they get the new page.
  assert.equal(keptAfterReload({ token: "a", url: a.url }, b, c, true, true), null);
  // What the artifact is trusted with changed: no page stays with what it was opened with.
  assert.equal(keptAfterReload(null, view("a", "trusted", ["https://api.example.com"]), view("b", "untrusted"), true, false), null);
  assert.equal(keptAfterReload({ token: "a", url: a.url }, view("b", "trusted", ["https://api.example.com"]), view("c", "trusted", []), true, false), null);
});
