import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ActivitySpinner } from "./ActivitySpinner";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The badge of a project or a label where sessions run, at the end of the row of that scope, with the classes
// RunningSessionBadge gives it (its store cannot be rendered on a server).
function badge(running: number) {
  const spinner = renderToStaticMarkup(createElement(ActivitySpinner, { size: 12, label: `${running} sessions running` }));
  return running > 1 ? `<span class="session-running" data-count="${running}">${spinner}<span class="session-running-count" aria-hidden="true">${running}</span></span>`
    : `<span class="session-running">${spinner}</span>`;
}

// In a row of a project of the Explorer, with the styles of the window: the count of the sessions that run is on the
// right of the spinner, on its line, as the counts of the other marks are, and the row keeps its height.
test("the count of the sessions that run is beside the spinner, and the row of its project keeps its height", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  await withSessionWindow({}, async ({ evaluate, until, exceptions }) => {
    const row = `document.querySelector('.project-list .project-action-row > button')`;
    await until(`!!${row}`, "the row of a project in the Explorer");
    const measure = (markup: string) => evaluate(`(() => {
      const button = ${row}, holder = document.createElement('span');
      holder.innerHTML = ${JSON.stringify(markup)};
      const mark = holder.firstElementChild;
      button.append(mark);
      const height = button.closest('.project-action-row').getBoundingClientRect().height, spinner = mark.querySelector('.activity-spinner').getBoundingClientRect();
      const count = mark.querySelector('.session-running-count')?.getBoundingClientRect();
      const result = { row: height, spinner: [spinner.left, spinner.top, spinner.right, spinner.bottom], count: count ? [count.left, count.top, count.right, count.bottom] : null };
      mark.remove();
      return result;
    })()`) as Promise<{ row: number; spinner: number[]; count: number[] | null }>;

    const one = await measure(badge(1));
    const two = await measure(badge(2));
    assert.equal(one.count, null, "one session running shows the spinner alone");
    assert.ok(two.count, "two sessions running show their count");
    const [spinnerLeft, spinnerTop, spinnerRight, spinnerBottom] = two.spinner, [countLeft, countTop, , countBottom] = two.count;
    assert.ok(countLeft >= spinnerRight - 0.5 && countLeft > spinnerLeft, `the count is on the right of the spinner: ${JSON.stringify(two)}`);
    assert.ok(countTop < spinnerBottom && countBottom > spinnerTop, `the count is on the line of the spinner: ${JSON.stringify(two)}`);
    assert.equal(two.row, one.row, "the row is no taller with the count");
    assert.deepEqual(exceptions, []);
  });
});

// The pane of a session says that it runs while it is shown; behind another tab it says nothing, and the host is asked
// from time to time. Here the host holds its answers: what the pane said last is all the window knows.
test("the spinner of a session that runs stays when its tab goes behind another one, until the host says the run ended", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, shown, press, session, title, exceptions }) => {
    const running = (id: string) => `!!${session(id)}.closest('.session-row').querySelector('.session-running')`;
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("one"), 2);
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two kept tabs");
    await press(title("one - Project"));
    await until(`${session("one")}.getAttribute('aria-pressed')==='true' && !!document.activeElement?.closest('#session-prompt')`, "session one in front, its prompt with the keyboard");

    // A prompt is sent: the host of the test never answers, so the session runs from here on.
    await command("Input.insertText", { text: "work for a while" });
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, text: "\r" });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    await until(`settingsShellFixture.sends.length === 1 && ${running("one")}`, "the prompt sent, the row of session one with its spinner");
    assert.equal(await evaluate(running("two")), false);

    await press(title("two - Project"));
    await shown(["one - Project", "two - Project*"], "session two in front");
    await evaluate(frames);
    assert.equal(await evaluate(running("one")), true, "the session still runs behind the other tab");
    assert.equal(await evaluate(`!!${title("one - Project")}.closest('.flexlayout__tab_button').querySelector('.session-running')`), true, "its tab says so too");

    // The host answers that no session runs: the spinner goes with its answer.
    await until(`(() => { settingsShellFixture.runtimeReads.forEach((_read, index) => settingsShellFixture.releaseRuntime(index, 'absent')); return !${running("one")}; })()`,
      "the answers of the host end the spinner");
    assert.deepEqual(exceptions, []);
  });
});
