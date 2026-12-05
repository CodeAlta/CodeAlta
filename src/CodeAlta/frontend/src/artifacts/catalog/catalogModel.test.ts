import assert from "node:assert/strict";
import test from "node:test";
import { pinRegionalFormat } from "../../testRegion";
import { artifactNameOf, artifactsOf, byProject, chosenProject, createdOf, creationProjects, formatRelativeTime, groupArtifacts, isArtifactName, isArtifactZip, isFullPath, isPartial, problemOf, projectsOf, recordsOf, repositoryOf, sortArtifacts, spacesOf, storesOf, typesOf, type CatalogAnswer } from "./catalogModel";

pinRegionalFormat("en-GB");

const answer = (records: unknown[], exitCode = 0): CatalogAnswer => ({ exitCode, records: records.map(record => typeof record === "string" ? record : JSON.stringify(record)).join("\n") });

test("the catalog reads the records a command wrote, and nothing else of its lines", () => {
  const read = answer([{ type: "alta.result", exitCode: 0 }, "not json", "[1,2]", "", { type: "alta.artifact.item", path: "/p/artifacts/report" }]);
  assert.equal(recordsOf(read).length, 2);
  assert.deepEqual(recordsOf(null), []);
});

test("the types, the artifacts and the projects are what the commands list", () => {
  assert.deepEqual(typesOf(answer([
    { type: "alta.result" },
    { type: "alta.artifact.type", id: "page", name: "Page", description: "An HTML page.", icon: "panel-top", color: "#2d72d2", command: "/page" },
    { type: "alta.artifact.type", id: "acme.board" },
    { type: "alta.artifact.type", name: "No id" },
  ])), [
    { id: "page", name: "Page", description: "An HTML page.", icon: "panel-top", color: "#2d72d2", command: "/page" },
    { id: "acme.board", name: "acme.board", description: "", icon: null, color: null, command: null },
  ]);

  const artifacts = artifactsOf(answer([
    { type: "alta.artifact.item", id: "a1", title: "Q4 report", description: "Numbers.", typeId: "page", state: "current", path: "/code/contoso/artifacts/q4", projectId: "p-q4", repositoryId: "contoso", scope: "repo", labels: ["finance", 4], store: "zip" },
    { type: "alta.artifact.item", path: "C:\\code\\fabrikam\\.alta\\artifacts\\deck\\", state: "needsUpgrade", scope: "installed", repositoryId: "fabrikam" },
    { type: "alta.artifact.item", title: "No folder" },
    { type: "alta.artifact.summary", count: 2 },
  ]));
  assert.equal(artifacts.length, 2);
  assert.deepEqual(artifacts[0].labels, ["finance"]);
  assert.deepEqual([artifacts[1].title, artifacts[1].state, artifacts[1].id], ["deck", "needsUpgrade", null], "An artifact without a title is named by its folder.");
  assert.deepEqual([artifacts[0].store, artifacts[1].store], ["zip", null], "The store that keeps an artifact, when one does.");
  // The spaces of `alta space list`, which a list is narrowed by.
  assert.deepEqual(spacesOf(answer([{ type: "alta.space.item", id: "default", name: "Default" }, { type: "alta.space.item", id: "work" }, { type: "alta.space.item", name: "No id" }, { type: "alta.space.summary" }])),
    [{ id: "default", name: "Default" }, { id: "work", name: "work" }]);

  // The records of `alta project list --detailed --all`, as the command writes them; the compact list (`alta.project.refs`) names no project the catalog can use.
  const listed = projectsOf(answer([
    { type: "alta.result", version: 1, exitCode: 0, recordCount: 4 },
    { type: "alta.project.item", version: 1, projectId: "fabrikam", slug: "fabrikam", name: "fabrikam", displayName: "fabrikam", projectPath: "/code/fabrikam", archived: false, tags: [], spaces: [], labels: [] },
    { type: "alta.project.item", version: 1, projectId: "contoso", slug: "contoso", name: "contoso", displayName: "Contoso", projectPath: "/code/contoso", archived: false },
    { type: "alta.project.item", version: 1, projectId: "billing", slug: "contoso-billing", name: "billing", displayName: "Billing", projectPath: "/code/contoso/services/billing", archived: false, parentId: "contoso", subPath: "services/billing", key: "billing" },
    { type: "alta.project.item", version: 1, projectId: "old", name: "old", projectPath: "/code/old", archived: true },
    { type: "alta.project.refs", version: 1, projects: [["loose", "/code/loose"]] },
  ]));
  assert.deepEqual(listed.map(project => project.name), ["Billing", "Contoso", "fabrikam"]);
  const projects = creationProjects(listed);
  assert.deepEqual(projects.map(project => project.name), ["Contoso", "fabrikam"], "An artifact is created in a project of its own, not in a folder a map declares.");
  // The project the window shows, as the project a new artifact goes in: itself, or the repository above it; never a guess.
  assert.equal(repositoryOf(listed, "contoso")?.id, "contoso");
  assert.equal(repositoryOf(listed, "billing")?.id, "contoso");
  assert.equal(repositoryOf(listed, "unknown"), null);
  assert.equal(repositoryOf(listed, null), null);
  assert.equal(repositoryOf([{ id: "orphan", name: "Orphan", path: "/x", parentId: "gone" }], "orphan"), null);

  const groups = byProject([...artifacts, { ...artifacts[0], path: "/tmp/loose", repositoryId: null }], projects);
  assert.deepEqual(groups.map(group => [group.project?.name ?? null, group.artifacts.length]), [["Contoso", 1], ["fabrikam", 1], [null, 1]]);
});

test("a command that failed says why", () => {
  assert.equal(problemOf(answer([{ type: "alta.result", exitCode: 0 }])), null);
  assert.equal(problemOf(answer([{ type: "alta.error", code: "artifact.exists", message: "An artifact 'q4' is there already." }], 2)), "An artifact 'q4' is there already.");
  assert.equal(problemOf({ exitCode: 3, records: "", error: "The host is busy." }), "The host is busy.");
  assert.equal(problemOf({ exitCode: 3, records: "" }), "exit 3");
  assert.equal(problemOf(null), "unavailable");
});

test("the name of an artifact is made from its title, as the host makes and takes one", () => {
  assert.equal(artifactNameOf("Q4 — Résultats & coûts!"), "q4-resultats-couts");
  assert.equal(artifactNameOf("  --  "), "artifact", "A title that holds nothing of a name gives the name the host gives.");
  assert.equal(artifactNameOf("NUL"), "artifact-nul", "The name of a device keeps its word behind the default name.");
  assert.equal(artifactNameOf("x".repeat(63) + " y z"), "x".repeat(63));
  for (const name of ["q4", "q4-report", "a".repeat(64), "console", "com10"]) assert.ok(isArtifactName(name), name);
  for (const name of ["", "-q4", "q4-", "q4--report", "Q4", "q4 report", "a".repeat(65), "con", "nul", "com1", "lpt9"]) assert.ok(!isArtifactName(name), name);
});

test("what a creation made is read from its record, and a list that was cut says so", () => {
  const made = createdOf(answer([{ type: "alta.result", exitCode: 0 },
    { type: "alta.artifact.created", id: "a9", title: 'The "alta.artifact.created" page', typeId: "page", state: "current", path: "/code/contoso/artifacts/q4", repositoryId: "contoso", scope: "repo" }]));
  assert.deepEqual([made?.path, made?.title], ["/code/contoso/artifacts/q4", 'The "alta.artifact.created" page']);
  assert.equal(createdOf(answer([{ type: "alta.result", exitCode: 0 }])), null);

  assert.equal(isPartial(answer([{ type: "alta.artifact.item", path: "/a" }])), false);
  assert.equal(isPartial({ ...answer([{ type: "alta.artifact.item", path: "/a" }]), truncated: true }), true);
  assert.equal(isPartial(answer([{ type: "alta.artifact.summary", count: 500, truncated: true }])), true);
});

test("the stores are what the command lists, with the places a person connected and those a store has of itself", () => {
  assert.deepEqual(storesOf(answer([
    { type: "alta.result" },
    { type: "alta.artifact.store", id: "zip", name: "Folder of zips", description: "A zip per artifact.", plugin: null, ready: true, message: null, account: null,
      locations: [{ id: "/Users/me/Drive", name: "Drive", permanent: false }, { name: "No id" }, "text", null] },
    { type: "alta.artifact.store", id: "google-drive", plugin: "artifact-drives", ready: false, message: "Nobody is signed in.", locations: "none" },
    { type: "alta.artifact.store", id: "microsoft-365", name: "Microsoft 365", plugin: "artifact-drives", ready: true, account: "me@example.com", signedIn: true, canConnect: false, locations: [{ id: "approot", permanent: true }] },
    { type: "alta.artifact.store", name: "No id" },
    { type: "alta.artifact.stores.summary", count: 3 },
  ])), [
    { id: "zip", name: "Folder of zips", description: "A zip per artifact.", local: true, ready: true, message: null, account: null, signedIn: false, canConnect: true, places: [{ id: "/Users/me/Drive", name: "Drive", permanent: false }] },
    { id: "google-drive", name: "google-drive", description: "", local: false, ready: false, message: "Nobody is signed in.", account: null, signedIn: false, canConnect: true, places: [] },
    { id: "microsoft-365", name: "Microsoft 365", description: "", local: false, ready: true, message: null, account: "me@example.com", signedIn: true, canConnect: false, places: [{ id: "approot", name: "approot", permanent: true }] },
  ]);
  assert.deepEqual(storesOf(null), []);
});

test("a folder to connect is named by its full path, on any system", () => {
  for (const path of ["/Users/me/Drive", "/", "C:\\Users\\me\\Drive", "d:/drive", "\\\\server\\share\\artifacts"]) assert.equal(isFullPath(path), true, path);
  for (const path of ["", "Drive/Artifacts", "~/Drive", "C:", "C:drive", "\\\\server", "./here", "--all", "/Users/me\nelsewhere"]) assert.equal(isFullPath(path), false, path);
});

test("the zip of an artifact to install is named by its full path, and what a command installed is the artifact to show", () => {
  for (const zip of ["/Users/me/Downloads/vendor-deck.alta-artifact.zip", "C:\\Users\\me\\Downloads\\vendor-deck.alta-artifact.zip", "/tmp/a b/deck2.alta-artifact.zip", "/Users/me/Vendor Deck (2).ALTA-ARTIFACT.ZIP"]) assert.equal(isArtifactZip(zip), true, zip);
  for (const zip of ["vendor-deck.alta-artifact.zip", "/Users/me/vendor-deck.zip", "/Users/me/.alta-artifact.zip", "", "/Users/me/deck.alta-artifact.zip/"])
    assert.equal(isArtifactZip(zip), false, zip);
  const installed = createdOf({ exitCode: 0, records: JSON.stringify({ type: "alta.artifact.unpacked", id: "a9", title: "Vendor deck", typeId: "page", path: "/code/contoso/.alta/artifacts/vendor-deck", repositoryId: "contoso", scope: "installed" }) });
  assert.equal(installed?.path, "/code/contoso/.alta/artifacts/vendor-deck");
});

test("the project of a form is one of those that are listed, or none", () => {
  const holders = [{ id: "contoso" }, { id: "fabrikam" }];
  assert.equal(chosenProject("fabrikam", holders), "fabrikam");
  // A project that left the list since it was chosen is not written in.
  assert.equal(chosenProject("northwind", holders), "");
  assert.equal(chosenProject("", holders), "");
  assert.equal(chosenProject("contoso", []), "");
});

test("enriched catalog fields, sorting, grouping, and relative timestamps behave predictably", () => {
  const types = typesOf(answer([
    { type: "alta.artifact.type", id: "page", name: "Page", description: "HTML page.", icon: "panel-top", color: "#2d72d2", command: "/page", agentPrompt: "artifact-page" },
    { type: "alta.artifact.type", id: "slides", name: "Slides", description: "Deck." },
  ]));
  assert.equal(types[0].agentPrompt, "artifact-page");
  assert.equal(types[1].agentPrompt, undefined);

  const items = artifactsOf(answer([
    { type: "alta.artifact.item", id: "a1", title: "Beta", typeId: "slides", state: "current", path: "/p/a/beta", repositoryId: "contoso", updatedAt: "2026-11-30T10:00:00Z", icon: "layers", color: "#8f3f71", banner: "card/banner.png", entry: "index.html" },
    { type: "alta.artifact.item", id: "a2", title: "Alpha", typeId: "page", state: "current", path: "/p/a/alpha", repositoryId: "fabrikam", updatedAt: "2026-11-30T12:00:00Z" },
    { type: "alta.artifact.item", id: "a3", title: "Gamma", typeId: "page", state: "current", path: "/p/a/gamma", repositoryId: "contoso" },
  ]));
  assert.equal(items[0].banner, "card/banner.png");
  assert.equal(items[0].entry, "index.html");
  assert.deepEqual(sortArtifacts(items, "recent").map(a => a.title), ["Alpha", "Beta", "Gamma"]);
  assert.deepEqual(sortArtifacts(items, "title").map(a => a.title), ["Alpha", "Beta", "Gamma"]);
  assert.deepEqual(sortArtifacts(items, "type").map(a => a.title), ["Alpha", "Gamma", "Beta"]);

  const projects = [{ id: "contoso", name: "Contoso", path: "/code/contoso" }, { id: "fabrikam", name: "Fabrikam", path: "/code/fabrikam" }];
  assert.deepEqual(groupArtifacts(items, "none", projects, types, { noProject: "No project", unknownType: "Other" }).map(g => [g.heading, g.artifacts.length]), [[null, 3]]);
  assert.deepEqual(groupArtifacts(items, "project", projects, types, { noProject: "No project", unknownType: "Other" }).map(g => [g.heading, g.artifacts.length]), [["Contoso", 2], ["Fabrikam", 1]]);
  assert.deepEqual(groupArtifacts(items, "type", projects, types, { noProject: "No project", unknownType: "Other" }).map(g => [g.heading, g.artifacts.length]), [["Page", 2], ["Slides", 1]]);

  const now = Date.parse("2026-11-30T12:30:00Z");
  assert.equal(formatRelativeTime("2026-11-30T12:29:45Z", "en-US", now), "just now");
  assert.equal(formatRelativeTime("2026-11-30T12:15:00Z", "en-US", now), "15m ago");
  assert.equal(formatRelativeTime("2026-11-30T10:30:00Z", "en-US", now), "2h ago");
  assert.equal(formatRelativeTime("2026-11-27T12:30:00Z", "en-US", now), "3d ago");
  assert.equal(formatRelativeTime(null, "en-US", now), null);
});

test("older artifacts use the regional calendar date of the UI language", () => {
  const now = new Date(2026, 10, 30, 12).getTime();
  assert.equal(formatRelativeTime(new Date(2026, 10, 20, 12).toISOString(), "en", now), "20 Nov");
  assert.equal(formatRelativeTime(new Date(2025, 10, 20, 12).toISOString(), "en", now), "20 Nov 2025");
});
