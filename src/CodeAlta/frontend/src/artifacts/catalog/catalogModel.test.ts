import assert from "node:assert/strict";
import test from "node:test";
import { artifactNameOf, artifactsOf, byProject, isArtifactName, problemOf, projectsOf, recordsOf, typesOf, type CatalogAnswer } from "./catalogModel";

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
    { type: "alta.artifact.item", id: "a1", title: "Q4 report", description: "Numbers.", typeId: "page", state: "current", path: "/code/contoso/artifacts/q4", projectId: "p-q4", repositoryId: "contoso", scope: "repo", labels: ["finance", 4] },
    { type: "alta.artifact.item", path: "C:\\code\\fabrikam\\.alta\\artifacts\\deck\\", state: "needsUpgrade", scope: "installed", repositoryId: "fabrikam" },
    { type: "alta.artifact.item", title: "No folder" },
    { type: "alta.artifact.summary", count: 2 },
  ]));
  assert.equal(artifacts.length, 2);
  assert.deepEqual(artifacts[0].labels, ["finance"]);
  assert.deepEqual([artifacts[1].title, artifacts[1].state, artifacts[1].id], ["deck", "needsUpgrade", null], "An artifact without a title is named by its folder.");

  const projects = projectsOf(answer([
    { type: "alta.project", projectId: "fabrikam", name: "fabrikam", projectPath: "/code/fabrikam", archived: false },
    { type: "alta.project", projectId: "contoso", name: "contoso", displayName: "Contoso", projectPath: "/code/contoso", archived: false },
    { type: "alta.project", projectId: "billing", name: "billing", projectPath: "/code/contoso/services/billing", parentId: "contoso", archived: false },
    { type: "alta.project", projectId: "old", name: "old", projectPath: "/code/old", archived: true },
  ]));
  assert.deepEqual(projects.map(project => project.name), ["Contoso", "fabrikam"], "An artifact is created in a repository that is listed, not in a folder a map declares.");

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

test("the name of an artifact is made from its title", () => {
  assert.equal(artifactNameOf("Q4 — Résultats & coûts!"), "q4-resultats-couts");
  assert.equal(artifactNameOf("  --  "), "");
  assert.equal(artifactNameOf("x".repeat(63) + " y z"), "x".repeat(63));
  for (const name of ["q4", "q4-report", "a".repeat(64)]) assert.ok(isArtifactName(name), name);
  for (const name of ["", "-q4", "q4-", "q4--report", "Q4", "q4 report", "a".repeat(65)]) assert.ok(!isArtifactName(name), name);
});
