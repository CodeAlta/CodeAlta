import assert from "node:assert/strict";
import test from "node:test";
import { projectGitStatus, projectRepositories } from "./projectGit";

test("git facts are shown only from a well-formed answer for the asked project", () => {
  const reply = { status: "ok", projectId: "p", branch: "main", detached: false, insertions: 12, deletions: 3, changedFiles: 2 };
  assert.deepEqual(projectGitStatus(reply, "p"), { branch: "main", detached: false, changes: { insertions: 12, deletions: 3, files: 2 } });
  assert.deepEqual(projectGitStatus({ ...reply, branch: "abc1234", detached: true, insertions: null, deletions: null, changedFiles: null }, "p"),
    { branch: "abc1234", detached: true, changes: null }, "git missing or timed out: the branch alone");
  for (const bad of [null, "ok", { ...reply, status: "not_repository" }, { ...reply, projectId: "other" }, { ...reply, branch: "" },
    { ...reply, branch: 7 }, { ...reply, detached: "no" }]) assert.equal(projectGitStatus(bad, "p"), null);
  assert.equal(projectGitStatus({ ...reply, insertions: -1 }, "p")?.changes, null);
});

test("a folder of repositories has totals without a branch; checkout roots and editor paths stay distinct", () => {
  const repositories = [{ root: "/code/a", path: "a", changedFiles: 0 }, { root: "/code/services/b", path: "services/b", changedFiles: 2 }];
  const reply = { status: "ok", projectId: "p", branch: null, detached: false, insertions: 7, deletions: 2, changedFiles: 2, repositories };
  assert.deepEqual(projectGitStatus(reply, "p"), { branch: null, detached: false, changes: { insertions: 7, deletions: 2, files: 2 } });
  assert.deepEqual(projectRepositories(reply, "p"), repositories);
  assert.equal(projectRepositories(reply, "q"), null);
  for (const path of ["../out", "/outside", "b/../c", "a\\..\\b", "a//b"])
    assert.equal(projectGitStatus({ ...reply, repositories: [{ ...repositories[0], path }] }, "p"), null);
});
