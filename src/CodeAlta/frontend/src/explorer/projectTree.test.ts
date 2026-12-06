import assert from "node:assert/strict";
import test from "node:test";
import { collapseAllCardExpanded, collapseAllScopes, emptyProjectTree, expandCardAncestors, expandScope, globalScope, isCardExpanded, isClaudeCodeOpen, isCollapsed, isExpanded, isFavorite, isGroupedByLabels, isLabelFolded, persistProjectTree, projectTreeLimit, restoreProjectTree, setCardExpanded, setClaudeCodeOpen,
  scopeKey, setCollapsed, setFavorite, setGroupedByLabels, setLabelFolded, toggleScope, type ProjectTree } from "./projectTree";

test("the sessions of a scope are listed under their labels once asked, and the choice is kept", () => {
  let tree = setGroupedByLabels(setGroupedByLabels(emptyProjectTree, "a", true), null, true);
  assert.deepEqual([isGroupedByLabels(tree, "a"), isGroupedByLabels(tree, null), isGroupedByLabels(tree, "b")], [true, true, false]);
  assert.equal(setGroupedByLabels(tree, "a", true), tree);
  let stored = "";
  assert.equal(persistProjectTree(value => { stored = value; }, tree), true);
  assert.deepEqual(restoreProjectTree(() => stored)?.sessionsByLabels, ["a", globalScope]);
  tree = setGroupedByLabels(tree, "a", false);
  assert.deepEqual(tree.sessionsByLabels, [globalScope]);
  assert.equal(persistProjectTree(value => { stored = value; }, setGroupedByLabels(tree, null, false)), true);
  assert.equal(restoreProjectTree(() => stored)?.sessionsByLabels, undefined, "Nothing is stored while no scope is grouped.");
});

test("scopes open and close one by one, and all close at once", () => {
  let tree = expandScope(expandScope(emptyProjectTree, "a"), null);
  assert.deepEqual(tree.expanded, ["a", globalScope]);
  assert.deepEqual([isExpanded(tree, "a"), isExpanded(tree, null), isExpanded(tree, "b")], [true, true, false]);
  // Opening what is open, or closing all of nothing, changes nothing: the same tree comes back.
  assert.equal(expandScope(tree, "a"), tree);
  assert.equal(collapseAllScopes(emptyProjectTree), emptyProjectTree);
  tree = toggleScope(tree, "b");
  tree = toggleScope(tree, "a");
  assert.deepEqual(tree.expanded, [globalScope, "b"]);
  tree = toggleScope(tree, null);
  assert.deepEqual(tree.expanded, ["b"]);
  assert.deepEqual(collapseAllScopes(setFavorite(tree, "b", true)), { expanded: [], favorites: ["b"], collapsed: [] });
  assert.equal(scopeKey(null), globalScope);
});

test("a project is made a favorite once, and no longer one", () => {
  let tree = setFavorite(setFavorite(emptyProjectTree, "a", true), "b", true);
  assert.deepEqual(tree.favorites, ["a", "b"]);
  assert.equal(setFavorite(tree, "a", true), tree);
  assert.equal(setFavorite(tree, "missing", false), tree);
  assert.equal(setFavorite(tree, "", true), tree);
  tree = setFavorite(tree, "a", false);
  assert.deepEqual([tree.favorites, isFavorite(tree, "a"), isFavorite(tree, "b")], [["b"], false, true]);
  // What is open is not touched by a favorite.
  assert.deepEqual(setFavorite(expandScope(tree, "a"), "a", true), { expanded: ["a"], favorites: ["b", "a"], collapsed: [] });
});

test("the sub-agents of a session are hidden once, and shown again", () => {
  let tree = setCollapsed(setCollapsed(expandScope(emptyProjectTree, "a"), "s1", true), "s2", true);
  assert.deepEqual(tree.collapsed, ["s1", "s2"]);
  assert.deepEqual([isCollapsed(tree, "s1"), isCollapsed(tree, "other")], [true, false]);
  assert.equal(setCollapsed(tree, "s1", true), tree);
  assert.equal(setCollapsed(tree, "other", false), tree);
  assert.equal(setCollapsed(tree, "", true), tree);
  tree = setCollapsed(tree, "s1", false);
  // Neither the open scopes nor closing them all touch the sessions.
  assert.deepEqual(collapseAllScopes(tree), { expanded: [], favorites: [], collapsed: ["s2"] });
  for (let index = 0; index < projectTreeLimit + 3; index++) tree = setCollapsed(tree, `s${index + 10}`, true);
  assert.deepEqual([tree.collapsed.length, tree.collapsed.at(-1)], [projectTreeLimit, `s${projectTreeLimit + 12}`]);
});

test("the newest ids are kept when a list is full", () => {
  let tree: ProjectTree = emptyProjectTree;
  for (let index = 0; index < projectTreeLimit + 3; index++) tree = setFavorite(expandScope(tree, `p${index}`), `p${index}`, true);
  assert.equal(tree.expanded.length, projectTreeLimit);
  assert.equal(tree.favorites.length, projectTreeLimit);
  assert.deepEqual([tree.expanded[0], tree.expanded.at(-1), tree.favorites[0]], ["p3", `p${projectTreeLimit + 2}`, "p3"]);
});

test("the tree is stored and read back; what cannot be read is no tree at all", () => {
  const tree = setCollapsed(setFavorite(expandScope(expandScope(emptyProjectTree, "a"), null), "b", true), "s1", true);
  let stored = "";
  assert.equal(persistProjectTree(value => { stored = value; }, tree), true);
  assert.deepEqual(restoreProjectTree(() => stored), tree);
  assert.equal(persistProjectTree(() => { throw Error("denied"); }, tree), false);

  assert.equal(restoreProjectTree(() => null), null);
  for (const value of ["", "{", "[]", "null", "3", '"text"']) assert.equal(restoreProjectTree(() => value), null, value);
  assert.equal(restoreProjectTree(() => { throw Error("unavailable"); }), null);
  // A stored object is a tree, whatever else it holds: lists that are not lists are empty.
  assert.deepEqual(restoreProjectTree(() => '{"expanded":"a","favorites":{"a":1},"collapsed":3}'), emptyProjectTree);
  // A tree stored before sessions could be collapsed has none collapsed.
  assert.deepEqual(restoreProjectTree(() => '{"expanded":["a"],"favorites":[]}'), { expanded: ["a"], favorites: [], collapsed: [] });
  assert.deepEqual(restoreProjectTree(() => "{}"), emptyProjectTree);
  // Only ids are kept, once each; the global sessions can be open but are no favorite.
  const long = "x".repeat(129);
  assert.deepEqual(restoreProjectTree(() => JSON.stringify({ expanded: ["a", 1, null, "a", "", long, ["b"]], favorites: ["", "b", "b", {}, long, "c"], collapsed: ["s", "", "s", long] })),
    { expanded: ["a", ""], favorites: ["b", "c"], collapsed: ["s"] });
  const many = Array.from({ length: projectTreeLimit + 20 }, (_, index) => `p${index}`);
  assert.equal(restoreProjectTree(() => JSON.stringify({ expanded: many, favorites: many }))!.favorites.length, projectTreeLimit);
});

test("the group of Claude Code sessions of a project is closed until it is opened, and stays as it was left", () => {
  assert.equal(isClaudeCodeOpen(emptyProjectTree, "a"), false);
  const opened = setClaudeCodeOpen(emptyProjectTree, "a", true);
  assert.equal(isClaudeCodeOpen(opened, "a"), true);
  assert.equal(isClaudeCodeOpen(opened, "b"), false, "each project has its own");
  assert.equal(setClaudeCodeOpen(opened, "a", true), opened);
  let stored = "";
  persistProjectTree(value => { stored = value; }, opened);
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [], claudeCode: ["a"] });
  const closed = setClaudeCodeOpen(opened, "a", false);
  assert.equal(isClaudeCodeOpen(closed, "a"), false);
  persistProjectTree(value => { stored = value; }, closed);
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [] }, "nothing is stored while every group is closed");
  assert.equal(setClaudeCodeOpen(emptyProjectTree, "", true), emptyProjectTree);
});

test("the projects of a label are shown until it is folded, and stay as they were left", () => {
  assert.equal(isLabelFolded(emptyProjectTree, "infra"), false);
  const folded = setLabelFolded(emptyProjectTree, "infra", true);
  assert.equal(isLabelFolded(folded, "infra"), true);
  assert.equal(setLabelFolded(folded, "infra", true), folded);
  let stored = "";
  persistProjectTree(value => { stored = value; }, folded);
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [], labelsFolded: ["infra"] });
  persistProjectTree(value => { stored = value; }, setLabelFolded(folded, "infra", false));
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [] });
});

test("in card view sub-sessions start collapsed and stay expanded once opened", () => {
  assert.equal(isCardExpanded(emptyProjectTree, "s1"), false);
  const opened = setCardExpanded(emptyProjectTree, "s1", true);
  assert.equal(isCardExpanded(opened, "s1"), true);
  assert.equal(isCardExpanded(opened, "s2"), false);
  assert.equal(setCardExpanded(opened, "s1", true), opened);
  let stored = "";
  persistProjectTree(value => { stored = value; }, opened);
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [], cardExpanded: ["s1"] });
  persistProjectTree(value => { stored = value; }, setCardExpanded(opened, "s1", false));
  assert.deepEqual(restoreProjectTree(() => stored), { expanded: [], favorites: [], collapsed: [] }, "nothing stored when none is expanded");
  const chain = expandCardAncestors(emptyProjectTree, ["root", "mid"]);
  assert.deepEqual(chain.cardExpanded, ["root", "mid"]);
  assert.equal(expandCardAncestors(chain, ["root", "mid"]), chain);
  assert.deepEqual(collapseAllCardExpanded(chain).cardExpanded, []);
  assert.equal(collapseAllCardExpanded(emptyProjectTree), emptyProjectTree);
});
