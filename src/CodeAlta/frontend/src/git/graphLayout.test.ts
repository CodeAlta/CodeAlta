import assert from "node:assert/strict";
import test from "node:test";
import { GraphLayout, graphColors, laneCount, linkPath, type GraphCommit, type GraphRow } from "./graphLayout";

const commit = (id: string, ...parents: string[]): GraphCommit => ({ id, parents });
const lanes = (rows: readonly GraphRow[]) => rows.map(row => row.lane);
const links = (row: GraphRow) => row.links.map(link => `${link.from}>${link.to}${link.soft ? "~" : ""}`).sort();
const layout = (commits: readonly GraphCommit[], head: string | null = null, uncommitted = false, firstParent = false) => new GraphLayout(head, uncommitted, firstParent).add(commits);

test("a straight history is one line that ends with its first commit", () => {
  const rows = layout([commit("c", "b"), commit("b", "a"), commit("a")]);
  assert.deepEqual(lanes(rows), [0, 0, 0]);
  assert.deepEqual(rows.map(links), [["0>0"], ["0>0"], []]);
  assert.equal(laneCount(rows), 1);
});

test("a merge opens a lane that closes where the branch started", () => {
  const rows = layout([commit("m", "b", "t"), commit("t", "a"), commit("b", "a"), commit("a")]);
  assert.deepEqual(lanes(rows), [0, 1, 0, 0]);
  assert.deepEqual(rows.map(links), [["0>0", "0>1"], ["0>0", "1>1"], ["0>0", "1>0"], []]);
  assert.equal(rows[0].merge, true);
  // The line of the merged branch has the color of its commits.
  assert.equal(rows[0].links.find(link => link.to === 1)!.color, rows[1].color);
});

test("branches that go to the same commit share one line", () => {
  const rows = layout([commit("x", "a"), commit("y", "a"), commit("z", "a"), commit("a", "0"), commit("0")]);
  assert.deepEqual(lanes(rows), [0, 1, 1, 0, 0]);
  assert.deepEqual(rows.map(links), [["0>0"], ["0>0", "1>0"], ["0>0", "1>0"], ["0>0"], []]);
});

test("the head keeps the first lane, under the changes that are not committed", () => {
  const rows = layout([commit("new", "base"), commit("head", "base"), commit("base")], "head", true);
  assert.deepEqual(lanes(rows), [0, 1, 0, 0]);
  assert.deepEqual(rows.map(links), [["0>0~"], ["0>0~", "1>1"], ["0>0", "1>0"], []]);
  // Without such changes the lane is kept, and nothing is drawn in it until its commit.
  const clean = layout([commit("new", "base"), commit("head", "base"), commit("base")], "head");
  assert.deepEqual(lanes(clean), [1, 0, 0]);
  assert.deepEqual(links(clean[0]), ["1>1"]);
  // A newer commit on top of the head leads to it with a line of its own.
  const ahead = layout([commit("new", "head"), commit("head")], "head", true);
  assert.deepEqual(links(ahead[1]), ["0>0~", "1>0"]);
});

test("pages lay out as one history does", () => {
  const commits = Array.from({ length: 60 }, (_, index) => commit(`${60 - index}`, ...index % 7 === 0 && index < 50 ? [`${59 - index}`, `${55 - index}`] : index === 59 ? [] : [`${59 - index}`]));
  const whole = layout(commits, "58", true);
  const paged = new GraphLayout("58", true, false);
  for (let index = 0; index < 60; index += 11) paged.add(commits.slice(index, index + 11));
  assert.deepEqual(paged.rows, whole);
});

test("only first parents, commits out of order and repeated parents draw no line without an end", () => {
  assert.deepEqual(layout([commit("m", "b", "t"), commit("b", "a"), commit("a")], null, false, true).map(links), [["0>0"], ["0>0"], []]);
  // A clock that was wrong: the parent comes before the child, whose line would never end.
  assert.deepEqual(layout([commit("p"), commit("c", "p")]).map(links), [[], []]);
  assert.deepEqual(layout([commit("m", "a", "a"), commit("a")]).map(links), [["0>0"], []]);
});

test("every line goes on where the one before arrived", () => {
  // A history that a generator makes: each commit has parents further on.
  let seed = 7;
  const random = (limit: number) => { seed = seed * 48271 % 2147483647; return seed % limit; };
  const count = 400;
  const commits = Array.from({ length: count }, (_, index) => {
    const parents = index === count - 1 ? [] : [index + 1 + random(Math.min(6, count - index - 1))];
    if (parents.length && random(5) === 0) parents.push(Math.min(count - 1, parents[0] + 1 + random(20)));
    return commit(`${index}`, ...parents.map(String));
  });
  const rows = layout(commits, "3", true);
  for (let index = 1; index < rows.length; index++) {
    const arrived = new Set(rows[index - 1].links.map(link => link.to));
    for (const link of rows[index].links) assert.ok(arrived.has(link.from) || link.from === rows[index].lane, `row ${index}: ${links(rows[index])}`);
    for (const lane of arrived) assert.ok(lane === rows[index].lane || rows[index].links.some(link => link.from === lane), `row ${index}: a line stops in lane ${lane}`);
    assert.ok(rows[index].color < graphColors);
  }
  assert.deepEqual(rows[rows.length - 1].links, []);
});

test("each commit whose parent is not there keeps a lane of its own", () => {
  // Commits whose parents are not there, as a search finds them: each one keeps a lane.
  const sparse = Array.from({ length: 1200 }, (_, index) => commit(`${index}`, `missing${index}`));
  const rows = layout(sparse);
  assert.deepEqual([rows[1199].lane, rows[1199].links.length], [1199, 1200]);
  // The lines go on in the lane they are in, and one more leaves the commit.
  assert.ok(rows.every((row, index) => row.links.every((link, lane) => link.from === lane && link.to === lane) && row.links.length === index + 1));
});

test("a line bends between lanes and is straight in one", () => {
  const x = (lane: number) => 10 + lane * 10;
  assert.equal(linkPath({ from: 1, to: 1, color: 0 }, x, 14, 28), "M20 14V42");
  assert.match(linkPath({ from: 0, to: 2, color: 0 }, x, 14, 28), /^M10 14C10 .* 30 42$/u);
});
