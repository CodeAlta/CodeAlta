import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host, in a short window. The composer grows upwards over the timeline
// and never scrolls as a whole: its editor gives room back, so the toolbar of the prompt stays in the window, also
// when the splitter is dragged to the bottom. The entries of the timeline are centered like the prompt, and the button
// that jumps to the latest entry does not push the timeline under the divider (#174).
test("the prompt keeps its toolbar in a short window, and the timeline is centered above it", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, session, exceptions }) => {
    const workspace = `[...document.querySelectorAll('.session-dock .session-workspace')].find(view => view.querySelector('.session-timeline-area')?.offsetParent && !view.closest('.flexlayout__tab[style*="display: none"]'))`;
    const part = (selector: string) => `${workspace}?.querySelector(${JSON.stringify(selector)})`;
    await until(`${session("one")}?.getAttribute('aria-pressed')==='true' && !!${part(".prompt-surface #session-prompt")}`, "the session that is shown, with its prompt");
    await command("Emulation.setDeviceMetricsOverride", { width: 1500, height: 520, deviceScaleFactor: 1, mobile: false });
    const frames = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(() => resolve(true), 50))))");
    type Box = { top: number; bottom: number; left: number; right: number };
    type Layout = { window: number; region: Box & { scroll: number; client: number; resized: boolean }; surface: Box; editor: Box; toolbar: Box; area: Box; splitter: Box;
      minimum: number; value: number };
    const layout = async () => {
      await frames();
      return await evaluate(`(() => {
        const box = element => { const value = element.getBoundingClientRect(); return { top: value.top, bottom: value.bottom, left: value.left, right: value.right }; };
        const region = ${part(".composer-region")}, splitter = ${part(".composer-splitter")};
        return { window: innerHeight, region: { ...box(region), scroll: region.scrollHeight, client: region.clientHeight, resized: region.classList.contains("resized") },
          surface: box(${part(".prompt-surface")}), editor: box(${part(".prompt-surface > .prompt-editor")}), toolbar: box(${part(".prompt-surface > .composer-toolbar")}),
          area: box(${part(".session-timeline-area")}), splitter: box(splitter),
          minimum: Number(splitter.getAttribute("aria-valuemin")), value: Number(splitter.getAttribute("aria-valuenow")) };
      })()`) as Layout;
    };
    const fits = (shown: Layout, what: string) => {
      assert.ok(shown.region.scroll <= shown.region.client + 1, `${what}: the composer does not scroll as a whole (${shown.region.scroll} > ${shown.region.client})`);
      assert.ok(shown.toolbar.bottom <= shown.surface.bottom && shown.surface.bottom <= shown.region.bottom + .5, `${what}: the toolbar is in the prompt, the prompt in its region`);
      assert.ok(shown.region.bottom <= shown.window + .5, `${what}: the composer is in the window`);
      assert.ok(shown.area.bottom <= shown.splitter.top + .5, `${what}: the timeline ends above the divider`);
    };

    // A prompt of many lines: the editor is at its largest, and the window has no room for it.
    await evaluate("document.querySelector('#session-prompt').focus()");
    await until("!!document.activeElement?.closest('#session-prompt')", "the editor has the keyboard");
    await command("Input.insertText", { text: Array.from({ length: 40 }, (_, line) => "line " + line).join("\n") });
    await until(`${part(".prompt-surface > .prompt-editor")}.offsetHeight > 200`, "the editor grows with its text");
    const tall = await layout();
    fits(tall, "a long prompt");
    assert.ok(tall.area.bottom - tall.area.top >= 28, "the timeline keeps some room above the prompt");

    // The splitter dragged to the bottom: the composer stops at its smallest layout, the editor two lines high.
    const x = (tall.splitter.left + tall.splitter.right) / 2, y = (tall.splitter.top + tall.splitter.bottom) / 2;
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y, button: "none", buttons: 0 });
    await command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 });
    for (let step = 1; step <= 10; step++) await command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y: y + step * 60, button: "left", buttons: 1 });
    await command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y: y + 600, button: "left", buttons: 0, clickCount: 1 });
    const low = await layout();
    assert.equal(low.region.resized, true, "the splitter gave the composer a height");
    fits(low, "a composer dragged to the bottom");
    assert.ok(Math.abs(low.value - low.minimum) <= 1, `the composer is at its least height (${low.value}, least ${low.minimum})`);
    assert.ok(Math.abs(low.editor.bottom - low.editor.top - 64) <= 1, "the editor gives room back down to two lines");

    // A timeline that does not follow its end any more, after a turn of the wheel: the button to the latest entry
    // shows over it, and the timeline still ends above the divider.
    await evaluate(`(() => { const spacer = document.createElement("div"); spacer.style.height = "3000px"; ${part(".timeline-scroll")}.append(spacer); })()`);
    const area = await layout();
    const wheel = { x: (area.area.left + area.area.right) / 2, y: (area.area.top + area.area.bottom) / 2 };
    for (let turn = 0; turn < 3; turn++) {
      await command("Input.dispatchMouseEvent", { type: "mouseWheel", ...wheel, deltaX: 0, deltaY: -400, button: "none", buttons: 0 });
      await frames();
    }
    await until(`!!${part(".timeline-bottom-button")}`, "the button to the latest entry");
    const away = await layout();
    fits(away, "a timeline with its button to the latest entry");
    const button = await evaluate(`(() => { const value = ${part(".timeline-bottom-button")}.getBoundingClientRect(); return { left: value.left, right: value.right, bottom: value.bottom }; })()`) as Box;
    assert.ok(button.bottom <= away.area.bottom, "the button is in the timeline");
    assert.ok(Math.abs((button.left + button.right) / 2 - (away.surface.left + away.surface.right) / 2) <= 1, "the button is centered like the prompt");

    // The entries are centered like the prompt, with the gutter of the scrollbar on the right: an entry as the
    // history shows it (the timeline of the isolated host has none).
    const entry = await evaluate(`(() => {
      const conversation = document.createElement("section"), messages = document.createElement("div"), message = document.createElement("article");
      conversation.className = "conversation history"; messages.className = "messages"; message.className = "message timeline-message message-assistant";
      message.textContent = "An entry"; messages.append(message); conversation.append(messages); ${part(".timeline-scroll")}.prepend(conversation);
      const view = ${part(".timeline-scroll")}; view.scrollTop = 0;
      const value = message.getBoundingClientRect();
      return { left: value.left, right: value.right, gutter: view.offsetWidth - view.clientWidth };
    })()`) as Box & { gutter: number };
    assert.ok(entry.gutter > 0, "the scrollbar has its gutter");
    assert.ok(Math.abs((entry.left - away.surface.left) - (away.surface.right - entry.right)) <= 1,
      `an entry is as far from both edges of the prompt (${entry.left - away.surface.left}, ${away.surface.right - entry.right})`);
    assert.deepEqual(exceptions, []);
  });
});

// What shows in the prompt for a while and goes (the content a plugin puts above the prompt, such as the annotations of
// the browser): the prompt grows with it, and gives the room back once it is gone, instead of keeping the height it
// had as its least one: in the session shown when the window starts, and in one opened later from the Explorer.
test("the prompt gives back the room of what showed in it for a while", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ evaluate, until, press, session, exceptions }) => {
    const workspace = `[...document.querySelectorAll('.session-dock .session-workspace')].find(view => view.querySelector('.session-timeline-area')?.offsetParent && !view.closest('.flexlayout__tab[style*="display: none"]'))`;
    const part = (selector: string) => `${workspace}?.querySelector(${JSON.stringify(selector)})`;
    await until(`${session("one")}?.getAttribute('aria-pressed')==='true' && !!${part(".prompt-surface #session-prompt")}`, "the session that is shown, with its prompt");
    const frames = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(() => resolve(true), 50))))");
    // The room left in the prompt below its toolbar.
    const below = async () => {
      await frames();
      return await evaluate(`${part(".prompt-surface")}.getBoundingClientRect().bottom - ${part(".prompt-surface > .composer-toolbar")}.getBoundingClientRect().bottom`) as number;
    };
    const showForAWhile = async (what: string) => {
      const before = await below();
      await evaluate(`(() => { const block = document.createElement("div"); block.id = "shown-for-a-while"; block.style.height = "160px"; ${part(".prompt-surface")}.prepend(block); })()`);
      await until(`${part(".prompt-surface")}.offsetHeight > 200`, `${what}: the prompt grows with what shows in it`);
      await below();
      await evaluate(`document.getElementById("shown-for-a-while").remove()`);
      const after = await below();
      assert.ok(Math.abs(after - before) <= 1, `${what}: the prompt has no room left below its toolbar once the block is gone (${after} px, before ${before} px)`);
    };

    await showForAWhile("the session shown at the start");
    await press(session("two"));
    await until(`${session("two")}?.getAttribute('aria-pressed')==='true' && !!${part(".prompt-surface #session-prompt")}`, "the session opened from the Explorer, with its prompt");
    await showForAWhile("a session opened from the Explorer");
    assert.deepEqual(exceptions, []);
  });
});

// At fractional DPI scaling (150%, where 1px borders snap to 0.667px), dragging the splitter down and showing a
// sibling strip above the prompt clamps the composer to its minimum height without 1px oscillation or scrollbar
// flicker (#723).
test("the composer stays steady without a flickering scrollbar at 150% DPI when clamped at its minimum height", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, session, exceptions }) => {
    const workspace = `[...document.querySelectorAll('.session-dock .session-workspace')].find(view => view.querySelector('.session-timeline-area')?.offsetParent && !view.closest('.flexlayout__tab[style*="display: none"]'))`;
    const part = (selector: string) => `${workspace}?.querySelector(${JSON.stringify(selector)})`;
    await until(`${session("one")}?.getAttribute('aria-pressed')==='true' && !!${part(".prompt-surface #session-prompt")}`, "the session that is shown, with its prompt");
    const frames = () => evaluate("new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(() => resolve(true), 50))))");

    // Drag the splitter down so the composer carries a small preferred height before a queue strip appears.
    await frames();
    const splitter = await evaluate(`(() => { const box = ${part(".composer-splitter")}.getBoundingClientRect(); return { x: (box.left + box.right) / 2, y: (box.top + box.bottom) / 2 }; })()`) as { x: number; y: number };
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: splitter.x, y: splitter.y, button: "none", buttons: 0 });
    await command("Input.dispatchMouseEvent", { type: "mousePressed", x: splitter.x, y: splitter.y, button: "left", buttons: 1, clickCount: 1 });
    for (let step = 1; step <= 6; step++) await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: splitter.x, y: splitter.y + step * 40, button: "left", buttons: 1 });
    await command("Input.dispatchMouseEvent", { type: "mouseReleased", x: splitter.x, y: splitter.y + 240, button: "left", buttons: 0, clickCount: 1 });
    await frames();

    // Show a queued-prompt strip above the prompt so the preferred height is clamped up to the new minimum.
    await evaluate(`(() => {
      const region = ${part(".composer-region")};
      const strip = document.createElement("section");
      strip.className = "composer-queue-strip";
      strip.innerHTML = '<header class="composer-queue-header"><span class="composer-queue-summary"><span data-kind="Queue">1 queued</span></span><button class="bp6-button bp6-minimal bp6-small composer-queue-clear"><span class="bp6-button-text">Clear queue</span></button></header><ol class="composer-queue-list"><li class="composer-queue-row" data-kind="Queue" data-state="waiting"><span class="composer-queue-mark"><span class="composer-queue-position">1</span></span><span class="composer-queue-preview">queued prompt</span></li></ol>';
      region.insertBefore(strip, ${part(".prompt-surface")});
    })()`);
    await frames();

    type FrameSample = { height: string; surfaceMin: string; scrollbar: number; scroll: number; client: number };
    const samples = await evaluate(`new Promise(resolve => {
      const out = [];
      let count = 0;
      const tick = () => {
        const region = ${part(".composer-region")};
        out.push({
          height: region.style.height,
          surfaceMin: region.style.getPropertyValue("--prompt-surface-min"),
          scrollbar: region.offsetWidth - region.clientWidth,
          scroll: region.scrollHeight,
          client: region.clientHeight,
        });
        if (++count < 20) requestAnimationFrame(tick);
        else resolve(out);
      };
      requestAnimationFrame(tick);
    })`) as FrameSample[];

    assert.deepEqual([...new Set(samples.map(sample => sample.scrollbar))], [0], `the composer region never shows a vertical scrollbar (${JSON.stringify(samples.slice(0, 6))})`);
    assert.equal(new Set(samples.map(sample => sample.height)).size, 1, `the composer height stays constant (${JSON.stringify(samples.slice(0, 6))})`);
    assert.equal(new Set(samples.map(sample => sample.surfaceMin)).size, 1, `the prompt surface minimum stays constant (${JSON.stringify(samples.slice(0, 6))})`);
    assert.ok(samples.every(sample => sample.scroll <= sample.client), `the composer does not overflow (${JSON.stringify(samples.slice(0, 6))})`);
    assert.deepEqual(exceptions, []);
  }, undefined, { deviceScaleFactor: 1.5 });
});
