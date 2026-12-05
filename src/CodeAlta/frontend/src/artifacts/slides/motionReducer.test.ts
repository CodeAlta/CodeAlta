import assert from "node:assert/strict";
import test from "node:test";
import { createMotionState, reduceMotionState } from "./motionReducer";

test("reduceMotionState steps forward and backward deterministically across slides and click builds", () => {
  let state = createMotionState("rev-1", ["intro", "steps", "outro"], { intro: 0, steps: 2, outro: 1 });
  assert.equal(state.slideId, "intro");
  assert.equal(state.step, 0);
  assert.equal(state.maxStep, 0);

  // Advance intro -> steps (step 0) -> steps (step 1) -> steps (step 2) -> outro (step 0) -> outro (step 1) -> clamp
  state = reduceMotionState(state, { type: "next" });
  assert.deepEqual([state.slideId, state.step, state.maxStep], ["steps", 0, 2]);
  state = reduceMotionState(state, { type: "next" });
  assert.deepEqual([state.slideId, state.step], ["steps", 1]);
  state = reduceMotionState(state, { type: "next" });
  assert.deepEqual([state.slideId, state.step], ["steps", 2]);
  state = reduceMotionState(state, { type: "next" });
  assert.deepEqual([state.slideId, state.step, state.maxStep], ["outro", 0, 1]);
  state = reduceMotionState(state, { type: "next" });
  assert.deepEqual([state.slideId, state.step], ["outro", 1]);
  const atEnd = reduceMotionState(state, { type: "next" });
  assert.deepEqual(atEnd, state);

  // Retreat returns to previous slide at its maxStep!
  state = reduceMotionState(state, { type: "prev" });
  assert.deepEqual([state.slideId, state.step], ["outro", 0]);
  state = reduceMotionState(state, { type: "prev" });
  assert.deepEqual([state.slideId, state.step, state.maxStep], ["steps", 2, 2]);

  // Jump clamps step cleanly and ignores unknown slide IDs.
  const jumped = reduceMotionState(state, { type: "jump", slideId: "steps", step: 99 });
  assert.deepEqual([jumped.slideId, jumped.step], ["steps", 2]);
  assert.deepEqual(reduceMotionState(jumped, { type: "jump", slideId: "missing" }), jumped);

  // Blackout, motion pause, and exportStill mode toggle deterministically.
  const blacked = reduceMotionState(jumped, { type: "toggleBlackout" });
  assert.equal(blacked.blackout, true);
  const paused = reduceMotionState(blacked, { type: "toggleMotionPaused" });
  assert.equal(paused.motionPaused, true);
  const still = reduceMotionState(paused, { type: "setMode", mode: "exportStill", stillTimeMs: 2500 });
  assert.equal(still.mode, "exportStill");
  assert.equal(still.stillTimeMs, 2500);
});
