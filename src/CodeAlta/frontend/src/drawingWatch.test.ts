import assert from "node:assert/strict";
import test from "node:test";
import { describeAction, drawingStall, lateFramesReport, watchDrawing, type DrawingTarget } from "./drawingWatch";

/** A page with a clock of its own. `frames` says whether the web view draws; `run` lets time pass, `block` keeps the page busy. */
function page() {
  let time = 0, frames = true, hidden = false, focused = true;
  let timers: { at: number; callback: () => void }[] = [], asked: (() => void)[] = [];
  const listeners = new Map<string, (event: Event) => void>(), reports: string[] = [];
  const target: DrawingTarget = {
    document: { addEventListener: (type: string, listener: unknown) => { listeners.set(type, listener as (event: Event) => void); },
      removeEventListener: (type: string) => { listeners.delete(type); },
      get hidden() { return hidden; }, hasFocus: () => focused } as DrawingTarget["document"],
    requestAnimationFrame: callback => asked.push(callback),
    setTimeout: (callback, milliseconds) => timers.push({ at: time + milliseconds, callback }),
    now: () => time,
  };
  const stop = watchDrawing((level, message) => reports.push(`${level}: ${message}`), target);
  const due = () => {
    const now = timers.filter(timer => timer.at <= time);
    timers = timers.filter(timer => timer.at > time);
    for (const timer of now) timer.callback();
    if (frames) { const callbacks = asked; asked = []; for (const callback of callbacks) callback(); }
  };
  return { reports, stop, listening: () => listeners.size, timers: () => timers.length, asked: () => asked.length,
    act: (type = "click", target: unknown = null) => listeners.get(type)!({ type, target } as Event),
    run: (milliseconds: number) => { for (const end = time + milliseconds; time < end;) { time += 10; due(); } },
    block: (milliseconds: number) => { time += milliseconds; due(); },
    draw: (value: boolean) => { frames = value; }, hide: (value: boolean) => { hidden = value; }, focus: (value: boolean) => { focused = value; } };
}

test("an idle page asks for no frame, and a frame on time is not reported", () => {
  const at = page();
  at.run(5_000);
  assert.equal(at.asked(), 0);
  at.act();
  at.act("keydown");
  assert.equal(at.asked(), 1, "one frame for what is done before it");
  at.run(lateFramesReport * 2);
  assert.deepEqual(at.reports, []);
});

test("late frames are reported together once a minute, with the worst one and whether the page was busy", () => {
  const at = page();
  at.act();
  at.block(400);
  at.act("wheel");
  at.draw(false);
  at.run(150);
  at.draw(true);
  at.run(10);
  assert.deepEqual(at.reports, []);
  at.run(lateFramesReport);
  assert.deepEqual(at.reports, ["warning: The window was drawn late 2 times in a minute, by up to 400 ms (after: click); the page was busy for 1 of them."]);
});

test("a page that runs and gets no frame is an error with what was done last, and its end is told", () => {
  const at = page();
  at.draw(false);
  at.act("click", { closest: () => ({ tagName: "BUTTON", classList: ["activity-settings"] }) });
  at.run(drawingStall - 100);
  assert.deepEqual(at.reports, []);
  at.run(200);
  assert.deepEqual(at.reports, ["error: The window stopped drawing: the page runs, and the web view has drawn nothing for 2.0 s (after: click on button.activity-settings)."]);
  at.act();
  at.run(5_000);
  assert.equal(at.reports.length, 1, "told once, whatever the user still tries");
  at.draw(true);
  at.run(10);
  assert.match(at.reports[1], /^information: The window draws again after 7\.1 s\.$/, "without a second number when all of it was in use");
});

test("a busy page, and a computer that slept, are not a web view that stopped drawing", () => {
  const at = page();
  at.draw(false);
  at.act();
  at.block(3_000);
  at.block(3_600_000);
  assert.deepEqual(at.reports, []);
});

test("repeatedly delayed timers do not establish that the web view stopped drawing", () => {
  const at = page();
  at.draw(false);
  at.act();
  for (let i = 0; i < 20; i++) at.block(500);
  assert.deepEqual(at.reports, []);
  at.run(drawingStall);
  assert.match(at.reports[0], /^error: The window stopped drawing/);
});

test("a web view that stopped drawing is told although the page is busy now and then", () => {
  const at = page();
  at.draw(false);
  at.act();
  for (let second = 0; second < 3; second++) { at.run(1_000); at.block(200); }
  assert.match(at.reports[0], /^error: The window stopped drawing/);
});

test("a window that is hidden or in the background is not waited for", () => {
  for (const leave of ["hide", "focus"] as const) {
    const at = page();
    at.draw(false);
    at.act();
    at[leave](leave === "hide");
    at.run(20_000);
    assert.equal(at.timers(), 0, `${leave}: nothing runs in a window the user left`);
    at.act("wheel");
    at.draw(true);
    at.run(lateFramesReport * 2);
    assert.deepEqual(at.reports, [], leave);
  }
});

test("the time in the background or asleep is no late frame, nor part of a stall", () => {
  for (const [name, total, leave] of [
    ["hidden", 603, (at: ReturnType<typeof page>) => { at.hide(true); at.run(600_000); at.hide(false); }],
    ["background", 603, (at: ReturnType<typeof page>) => { at.focus(false); at.run(600_000); at.focus(true); }],
    ["asleep", 3603, (at: ReturnType<typeof page>) => at.block(3_600_000)]] as const) {
    const at = page();
    at.draw(false);
    at.act();
    at.run(50);
    leave(at);
    at.draw(true);
    at.run(lateFramesReport * 2);
    assert.deepEqual(at.reports, [], name);

    at.draw(false);
    at.act();
    at.run(3_000);
    leave(at);
    at.draw(true);
    at.run(10);
    assert.match(at.reports[1], new RegExp(`after ${total}\\.0 s \\(3\\.\\d s of them in use\\)\\.$`), name);
  }
});

test("an action is the kind of control, never its text", () => {
  assert.equal(describeAction({ type: "keydown", target: null }), "keydown");
  const at = (found: Record<string, object>) => ({ closest: (selector: string) => found[selector.includes("button") ? "control" : "class"] ?? null }) as unknown as EventTarget;
  const element = { tagName: "DIV", classList: ["timeline", "wide"], textContent: "private" };
  const button = { tagName: "BUTTON", classList: ["bp6-button", "log-copy"], textContent: "private" };
  const icon = { tagName: "svg", classList: ["lucide"] };
  assert.equal(describeAction({ type: "wheel", target: at({ class: element }) }), "wheel on div.timeline");
  assert.equal(describeAction({ type: "click", target: at({ control: button, class: icon }) }), "click on button.log-copy");
  assert.equal(describeAction({ type: "click", target: at({ control: { ...button, classList: ["bp6-button"] } }) }), "click on button.bp6-button");
});

test("a watch that ends listens to nothing, and waits for no frame", () => {
  const at = page();
  at.draw(false);
  at.act();
  at.stop();
  at.run(5_000);
  assert.equal(at.listening(), 0);
  assert.deepEqual(at.reports, []);
});
