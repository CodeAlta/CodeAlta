import assert from "node:assert/strict";
import test from "node:test";
import { pushAction } from "./gitCommands";
import { actionRequest, badgesByCommit, defaultGitPreferences, emptyTrail, filterNames, gitStatusText, nameTree, noSearch, parseSearch, pushTrail, restoreGitPreferences, searchField, splitRemoteBranch, stepTrail, type GitOverview } from "./gitModel";

test("a search is words, an author and a path", () => {
  assert.deepEqual(parseSearch("  "), noSearch);
  assert.deepEqual(parseSearch("fix parser"), { words: ["fix", "parser"], author: null, path: null });
  assert.deepEqual(parseSearch('"exact words" author:ada path:src/a.ts'), { words: ["exact words"], author: "ada", path: "src/a.ts" });
  assert.deepEqual(parseSearch('Author:"Ada Example" path:"a b/c"'), { words: [], author: "Ada Example", path: "a b/c" });
  // A field without a value yet, and quotes that are not closed yet.
  assert.deepEqual(parseSearch("fix author:"), { words: ["fix"], author: null, path: null });
  assert.deepEqual(parseSearch('fix "two wor'), { words: ["fix", "two wor"], author: null, path: null });
  // Any other prefix is a word, as `feat:` in a message.
  assert.deepEqual(parseSearch("feat: --all"), { words: ["feat:", "--all"], author: null, path: null });
  assert.equal(parseSearch(Array(40).fill("w").join(" ")).words.length, 12);
  assert.deepEqual(parseSearch(searchField("author", 'Ada "The" Example')).author, "Ada The Example");
  assert.equal(searchField("path", "src/a.ts"), "path:src/a.ts");
});

const overview = (value: Partial<GitOverview>): GitOverview => ({ status: "ok", projectId: "p", revision: "r", tipsRevision: "t", root: "/r", branch: "main", head: "1", detached: false, busy: false,
  defaultBranch: null, branches: [], remoteBranches: [], tags: [], remotes: [], stashes: [], operation: null, conflicts: [], lastFetchedAt: null, truncated: false, repositories: null, ...value });
const branch = (name: string, commit: string, more = {}) => ({ name, commit, current: false, upstream: null, ahead: null, behind: null, gone: false, worktree: null, time: null, ...more });

test("the badges of a commit join a branch with the same one of its remotes", () => {
  const badges = badgesByCommit(overview({ remotes: [{ name: "origin", url: "", pushUrl: null }, { name: "team/fork", url: "", pushUrl: null }],
    branches: [branch("a", "1", { worktree: "/trees/a" }), branch("main", "1", { current: true, worktree: "/r" })],
    remoteBranches: [{ name: "origin/main", commit: "1", time: null }, { name: "team/fork/main", commit: "1", time: null }, { name: "origin/a", commit: "2", time: null }],
    tags: [{ name: "v1", commit: "2", annotated: true, time: null }] }));
  assert.deepEqual(badges.get("1"), [{ kind: "branch", name: "main", current: true, remotes: ["origin", "team/fork"] }, { kind: "branch", name: "a", worktree: "/trees/a" }]);
  assert.deepEqual(badges.get("2"), [{ kind: "remote", name: "origin/a" }, { kind: "tag", name: "v1" }]);
  assert.deepEqual(badgesByCommit(overview({ detached: true })).get("1"), [{ kind: "head", name: "HEAD", current: true }]);
  assert.deepEqual(splitRemoteBranch("team/fork/feature/a", ["team", "team/fork"]), { remote: "team/fork", branch: "feature/a" });
});

test("names with slashes are a tree, whose folders hold two names at least", () => {
  const items = ["main", "alta/b", "alta/a", "fix/one", "alta/deep/x", "alta/deep/y", "v10", "v9"].map(name => ({ name }));
  const show = (closed: string[] = []) => nameTree(items, new Set(closed), "b:").map(row => `${" ".repeat(row.depth)}${row.kind === "folder" ? `${row.name}/ ${row.count}` : row.name}`);
  assert.deepEqual(show(), ["fix/one", "main", "v9", "v10", "alta/ 4", " a", " b", " deep/ 2", "  x", "  y"]);
  assert.deepEqual(show(["b:alta/"]), ["fix/one", "main", "v9", "v10", "alta/ 4"]);
  assert.deepEqual(filterNames(items, "ALTA x").map(item => item.name), ["alta/deep/x"]);
});

test("an action names only what it needs, and a status without words still has some", () => {
  const request = actionRequest("e", "p", "/tree", { action: "push", name: "a", remote: "origin", setUpstream: true });
  assert.deepEqual([request.action, request.name, request.remote, request.setUpstream, request.force, request.target, request.worktree, request.expectedEpoch], ["push", "a", "origin", true, false, null, "/tree", "e"]);
  assert.equal(gitStatusText("diverged").startsWith("The branch and its upstream"), true);
  assert.equal(gitStatusText("toString"), "Git could not do it.");
});

test("a branch is pushed to the one it follows, by its full name, and replaces only the commit that is shown there", () => {
  const all = overview({ remotes: [{ name: "origin", url: "", pushUrl: null }], remoteBranches: [{ name: "origin/review/a", commit: "9", time: null }] });
  const follows = branch("a", "1", { upstream: "origin/review/a" });
  assert.deepEqual(pushAction(all, follows, false), { action: "push", name: "a", target: "refs/remotes/origin/review/a", force: false, expected: null });
  assert.deepEqual(pushAction(all, follows, true), { action: "push", name: "a", target: "refs/remotes/origin/review/a", force: true, expected: "9" });
  // What is not known to be there cannot be replaced, and what follows nothing has no place to go.
  assert.equal(pushAction(all, branch("a", "1", { upstream: "origin/other" }), true), null);
  assert.equal(pushAction(all, branch("a", "1", { upstream: "origin/review/a", gone: true }), false), null);
  assert.equal(pushAction(all, branch("a", "1", { current: true }), true), null);
});

test("preferences that were not stored whole read as the defaults", () => {
  assert.equal(restoreGitPreferences(() => null), defaultGitPreferences);
  assert.equal(restoreGitPreferences(() => "{"), defaultGitPreferences);
  assert.deepEqual(restoreGitPreferences(() => '{"mode":"history","refsWidth":9,"closed":["tags",4],"pull":"other"}'),
    { ...defaultGitPreferences, mode: "history", refsWidth: 170, closed: ["tags"] });
});

test("commit navigation trail steps back and forward, drops forward branch, and stays bounded", () => {
  let trail = pushTrail(pushTrail(pushTrail(emptyTrail, "a"), "b"), "c");
  assert.deepEqual(trail, { items: ["a", "b", "c"], index: 2 });
  assert.equal(pushTrail(trail, "c"), trail);
  const back1 = stepTrail(trail, -1);
  assert.equal(back1.id, "b");
  const back2 = stepTrail(back1.trail, -1);
  assert.equal(back2.id, "a");
  assert.equal(stepTrail(back2.trail, -1).id, null);
  const fwd = stepTrail(back2.trail, 1);
  assert.equal(fwd.id, "b");
  // Pushing from the middle truncates forward history.
  const branched = pushTrail(fwd.trail, "d");
  assert.deepEqual(branched, { items: ["a", "b", "d"], index: 2 });
  assert.equal(stepTrail(branched, 1).id, null);
  // Trail stays capped at 100 entries.
  trail = emptyTrail;
  for (let i = 0; i < 120; i++) trail = pushTrail(trail, `c${i}`);
  assert.equal(trail.items.length, 100);
  assert.equal(trail.items[0], "c20");
  assert.equal(trail.items[99], "c119");
});
