import assert from "node:assert/strict";
import test from "node:test";
import { matchSlides, moveInSlideGrid, slideOverviewMoveOf } from "./slideOverviewModel";

const titles = Array.from({ length: 38 }, (_, index) => index === 0 ? "Your agents. One fleet." : index === 29 ? "One Fleet, encrypted" : index === 11 ? "The 24 hours of a session" : `Topic ${index + 1}`);

test("the board keeps every slide and selects the one that shows when nothing is typed", () => {
  assert.deepEqual(matchSlides(titles, "", 11), { shown: titles.map((_, index) => index), selected: 11 });
  assert.deepEqual(matchSlides(titles, "   ", 11).selected, 11);
  // A slide that shows beyond the deck, as after a deck got shorter, selects the nearest one.
  assert.equal(matchSlides(titles, "", 99).selected, 37);
  assert.equal(matchSlides(titles, "", -3).selected, 0);
  assert.deepEqual(matchSlides([], "", 0), { shown: [], selected: -1 });
});

test("a number typed in the board selects the slide that has it, among the slides it could become", () => {
  // "2" is slide 2, and the start of 20 to 29; "Topic 2x" and "Topic 12"-like titles hold it too.
  const two = matchSlides(titles, "2", 0);
  assert.equal(two.selected, 1);
  for (const index of [1, 19, 20, 28]) assert.ok(two.shown.includes(index), `slide ${index + 1}`);
  assert.ok(!two.shown.includes(4), "slide 5 neither starts with 2 nor has it in its title");

  // The slide of that number is the one Enter goes to, though a title holds the number before it.
  const twentyFour = matchSlides(titles, " 24 ", 0);
  assert.deepEqual(twentyFour.shown, [11, 23]);
  assert.equal(twentyFour.selected, 23);

  assert.deepEqual(matchSlides(titles, "99", 5), { shown: [], selected: -1 });
});

test("a text typed in the board keeps the slides whose title holds it, whatever its case", () => {
  assert.deepEqual(matchSlides(titles, "FLEET", 20), { shown: [0, 29], selected: 0 });
  assert.deepEqual(matchSlides(titles, "encrypted", 0), { shown: [29], selected: 29 });
  assert.deepEqual(matchSlides(titles, "nothing like it", 0), { shown: [], selected: -1 });
});

test("the arrows of the board walk a grid of slides", () => {
  // 38 slides in 6 columns: 6 full rows and a last row of 2.
  const go = (at: number, move: Parameters<typeof moveInSlideGrid>[3]) => moveInSlideGrid(at, 38, 6, move, 24);
  assert.equal(go(0, "right"), 1);
  assert.equal(go(5, "right"), 6, "right at the end of a row goes to the next row");
  assert.equal(go(6, "left"), 5);
  assert.equal(go(0, "left"), 0);
  assert.equal(go(37, "right"), 37);
  assert.equal(go(7, "down"), 13);
  assert.equal(go(13, "up"), 7);
  assert.equal(go(3, "up"), 3, "up on the first row stays");
  assert.equal(go(34, "down"), 37, "down over a shorter last row goes to its last slide");
  assert.equal(go(36, "down"), 36, "down on the last row stays");
  assert.equal(go(2, "pageDown"), 26);
  assert.equal(go(30, "pageDown"), 37);
  assert.equal(go(30, "pageUp"), 6);
  assert.equal(go(3, "pageUp"), 0);
  assert.equal(go(20, "first"), 0);
  assert.equal(go(20, "last"), 37);
  // A page is never less than a row; a place out of the slides is brought back in; no slide, no place.
  assert.equal(moveInSlideGrid(0, 38, 6, "pageDown", 0), 6);
  assert.equal(moveInSlideGrid(-1, 5, 3, "right", 3), 1);
  assert.equal(moveInSlideGrid(0, 0, 6, "right", 6), -1);
  assert.equal(moveInSlideGrid(1, 3, 0, "down", 1), 2, "a grid that is not laid out yet counts as one column");
});

test("Home and End move in the board until something is typed, then in the box", () => {
  assert.equal(slideOverviewMoveOf("Home", false), "first");
  assert.equal(slideOverviewMoveOf("End", false), "last");
  assert.equal(slideOverviewMoveOf("Home", true), null);
  assert.equal(slideOverviewMoveOf("End", true), null);
  assert.equal(slideOverviewMoveOf("ArrowDown", true), "down");
  assert.equal(slideOverviewMoveOf("PageUp", false), "pageUp");
  assert.equal(slideOverviewMoveOf("a", false), null);
});
