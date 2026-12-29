import assert from "node:assert/strict";
import test from "node:test";
import { createTitleBarFold, launchMilliseconds, leaveMilliseconds, titleBarActionsRegionWidth, type TitleBarFold } from "./titleBarFold";

/** A fold over timers the test runs by hand, and a hold it sets. */
function fixture() {
  let now = 0;
  const pending = new Map<number, { at: number; run: () => void }>();
  let next = 0;
  const changes: TitleBarFold[] = [];
  const state = { held: false };
  const fold = createTitleBarFold({
    held: () => state.held, changed: value => changes.push(value),
    timers: { set: (run, milliseconds) => { pending.set(++next, { at: now + milliseconds, run }); return next; }, clear: timer => { pending.delete(timer as number); } },
  });
  const advance = (milliseconds: number) => {
    const end = now + milliseconds;
    for (;;) {
      const due = [...pending].filter(([, timer]) => timer.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
      if (!due) break;
      pending.delete(due[0]);
      now = due[1].at;
      due[1].run();
    }
    now = end;
  };
  return { fold, state, changes, advance, pending };
}

test("the buttons show when the window opens and fold once they were seen", () => {
  const { fold, changes, advance } = fixture();
  fold.setMode("auto");
  advance(launchMilliseconds - 1);
  assert.equal(fold.get(), "shown");
  advance(1);
  assert.equal(fold.get(), "folded");
  assert.deepEqual(changes, ["folded"]);
});

test("a fold that is due waits for the pointer, the focus or a menu to leave the buttons", () => {
  const { fold, state, advance } = fixture();
  fold.setMode("auto");
  state.held = true;
  advance(launchMilliseconds + 5 * leaveMilliseconds);
  assert.equal(fold.get(), "shown");
  state.held = false;
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "folded");
});

test("coming to the folded buttons shows them, and they fold again a moment after they are left", () => {
  const { fold, advance } = fixture();
  fold.setMode("auto");
  advance(launchMilliseconds);
  fold.enter();
  assert.equal(fold.get(), "peek");
  advance(10 * leaveMilliseconds);
  assert.equal(fold.get(), "peek", "they stay while the pointer is on them");
  fold.leave();
  advance(leaveMilliseconds / 2);
  fold.enter();
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "peek", "coming back before the fold keeps them");
  fold.leave();
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "folded");
});

test("keep cancels a pending fold while peeking without opening from folded", () => {
  const { fold, advance } = fixture();
  fold.setMode("auto");
  advance(launchMilliseconds);
  assert.equal(fold.get(), "folded");
  fold.keep();
  assert.equal(fold.get(), "folded", "hovering a pinned button while folded does not expand");
  fold.enter();
  assert.equal(fold.get(), "peek");
  fold.leave();
  advance(leaveMilliseconds / 2);
  fold.keep();
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "peek", "staying inside the peeking box cancels the leave timer");
});

test("the handle and Escape fold at once, even while the buttons are held", () => {
  const { fold, state, advance } = fixture();
  fold.setMode("auto");
  state.held = true;
  fold.escape();
  assert.equal(fold.get(), "folded", "Escape folds before the end of the launch");
  fold.toggle();
  assert.equal(fold.get(), "peek");
  fold.toggle();
  assert.equal(fold.get(), "folded");
  advance(launchMilliseconds);
  assert.equal(fold.get(), "folded");
});

test("Always show shows them and stops every fold; Hide when unused folds them again once left", () => {
  const { fold, advance, pending } = fixture();
  fold.setMode("auto");
  advance(launchMilliseconds);
  fold.setMode("always");
  assert.equal(fold.get(), "shown");
  assert.equal(pending.size, 0);
  fold.enter(); fold.toggle(); fold.escape();
  assert.equal(fold.get(), "shown", "nothing folds them");
  fold.setMode("auto");
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "folded", "chosen after the start, they fold without the wait of the launch");
});

test("a fold stopped before the end of the launch starts it again from the beginning", () => {
  const { fold, advance, pending } = fixture();
  fold.setMode("auto");
  fold.dispose();
  assert.equal(pending.size, 0);
  fold.setMode("auto");
  advance(leaveMilliseconds);
  assert.equal(fold.get(), "shown", "the buttons are still shown for the launch");
  advance(launchMilliseconds);
  assert.equal(fold.get(), "folded");
});

test("titleBarActionsRegionWidth covers the actions box and left-overflowing visible children without transform jitter", () => {
  assert.equal(titleBarActionsRegionWidth({ left: 920, right: 1062, width: 142 }, [
    { left: 932, right: 960, width: 28 },
    { left: 1034, right: 1062, width: 28 },
  ]), 142);
  // A flex child overflowing to the left under justify-content: flex-end expands the exclusion width.
  assert.equal(titleBarActionsRegionWidth({ left: 920, right: 1062, width: 142 }, [
    { left: 902, right: 930, width: 28 },
    { left: 932, right: 960, width: 28 },
  ]), 160);
  // Hidden children (display: none -> width 0, left 0) must not stretch the region across the title bar.
  assert.equal(titleBarActionsRegionWidth({ left: 1040, right: 1062, width: 22 }, [
    { left: 0, right: 0, width: 0 },
    { left: 1040, right: 1062, width: 22 },
  ]), 22);
  // Horizontal CSS transforms (e.g. peek translateX) shift both edges identically and cancel out cleanly.
  const shift = 2.37123;
  assert.equal(titleBarActionsRegionWidth({ left: 920 + shift, right: 1062 + shift, width: 142 }, [
    { left: 902 + shift, right: 930 + shift, width: 28 },
  ]), 160);
  // Subpixel widths round up so no button edge sticks out of the no-drag region, while empty boxes stay 0.
  assert.equal(titleBarActionsRegionWidth({ left: 919.6, right: 1062, width: 142.4 }, []), 143);
  assert.equal(titleBarActionsRegionWidth({ left: 1062, right: 1062, width: 0 }, []), 0);
});
