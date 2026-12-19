import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../../browserTarget";
import { openReviewPage, type ReviewPage } from "../../review/reviewBrowserHarness";
import { testLimit } from "../../testTime";

const fixture = "window.presenterFixture";
const counter = 'document.querySelector(".slides-present-counter")?.textContent';
const board = 'document.querySelector(".slides-overview")';
const selected = 'Number(document.querySelector(".slides-overview-cell[data-selected]")?.dataset.index ?? -1)';
const shownCount = 'document.querySelector(".slides-overview-count")?.textContent';
// What only the speaker may read is nowhere in the page: not in its text, not in an attribute, not in a picture of a slide.
const notesInPage = `document.documentElement.outerHTML.includes(${fixture}.notesMark)`;

const keyCodes: Readonly<Record<string, number>> = { Tab: 9, ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40, End: 35, Home: 36, g: 71 };
/** Presses a key of the keyboard, which goes to what has the focus: the page, or the slide in its frame. */
async function press(page: ReviewPage, key: string) {
  const code = keyCodes[key]!;
  const text = key.length === 1 ? key : undefined;
  await page.command("Input.dispatchKeyEvent", { type: text ? "keyDown" : "rawKeyDown", key, windowsVirtualKeyCode: code, nativeVirtualKeyCode: code, text, unmodifiedText: text });
  await page.command("Input.dispatchKeyEvent", { type: "keyUp", key, windowsVirtualKeyCode: code, nativeVirtualKeyCode: code });
}
const size = (page: ReviewPage, width: number, height: number) => page.command("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
const open = () => openReviewPage(new URL("./presenterView.mount.tsx", import.meta.url), `${counter} === "1/38"`);

test("the board of a show goes to a slide by its picture, its number or its title, and shows no notes", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await open();
  try {
    await size(page, 1000, 600);
    assert.equal(await page.value(notesInPage), false);

    // The position in the controls opens the board on the slide that shows, with the box ready to type in.
    await page.clickOn('document.querySelector(".slides-present-counter")');
    await page.until(`!!${board}`);
    assert.deepEqual(await page.value(`({
      cells: document.querySelectorAll(".slides-overview-cell").length,
      current: document.querySelector(".slides-overview-cell[data-current]")?.dataset.index,
      selected: ${selected},
      focus: document.activeElement?.className,
      count: ${shownCount},
      title: document.querySelector('.slides-overview-cell[data-index="23"] .slides-overview-title')?.textContent,
    })`), { cells: 38, current: "0", selected: 0, focus: "slides-overview-find", count: "38 slides", title: "What may the agent see and do?" });

    // Only the pictures near the visible part of the grid are loaded: the last slides wait until the grid shows them.
    const pictures = 'document.querySelectorAll(".slides-overview-cell iframe").length';
    const lastPicture = `document.querySelector('.slides-overview-cell[data-index="37"] iframe')`;
    await page.until(`${pictures} > 0`);
    assert.ok(await page.value<number>(pictures) < 38);
    assert.equal(await page.value(`!!${lastPicture}`), false);
    // A picture is the slide the audience sees, in a frame that runs no script.
    assert.deepEqual(await page.value(`(() => { const frame = document.querySelector('.slides-overview-cell[data-index="0"] iframe'); return { slide: frame.src.includes("s1"), sandbox: frame.getAttribute("sandbox") }; })()`),
      { slide: true, sandbox: "" });
    const look = await page.value<Record<string, string>>(`(() => { const style = name => getComputedStyle(document.querySelector(name)); return {
      back: style(".slides-overview").backgroundColor, title: style('.slides-overview-cell[data-index="5"] .slides-overview-title').color, box: style(".slides-overview-find").backgroundColor, text: style(".slides-overview-find").color }; })()`);

    // End selects the last slide and brings it, and its picture, into view.
    await press(page, "End");
    await page.until(`${selected} === 37 && !!${lastPicture}`);
    assert.equal(await page.value(`(() => { const grid = document.querySelector(".slides-overview-grid").getBoundingClientRect(), cell = document.querySelector('.slides-overview-cell[data-index="37"]').getBoundingClientRect();
      return cell.top >= grid.top && cell.bottom <= grid.bottom; })()`), true);
    await press(page, "Home");
    await page.until(`${selected} === 0`);

    // A number and Enter go to that slide and close the board; the show goes on.
    await page.type("24");
    await page.until(`${selected} === 23`);
    assert.equal(await page.value(shownCount), "1 of 38");
    await page.key("Enter");
    await page.until(`!${board} && ${counter} === "24/38"`);
    assert.equal(await page.value(`${fixture}.exits`), 0);

    // The keys are back in the slide: G there opens the board again, on the slide that shows now.
    await page.until('document.activeElement?.classList.contains("slides-present-frame")');
    await press(page, "g");
    await page.until(`!!${board} && ${selected} === 23`);

    // A part of a title keeps the slides that hold it; the arrows walk the slides kept.
    const kept = [9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
    await page.type("topic 1");
    await page.until(`${shownCount} === "10 of 38"`);
    assert.deepEqual(await page.value(`[...document.querySelectorAll(".slides-overview-cell")].map(cell => Number(cell.dataset.index))`), kept);
    assert.equal(await page.value(selected), 9);
    const columns = await page.value<number>(`(() => { const cells = [...document.querySelectorAll(".slides-overview-cell")]; return cells.filter(cell => cell.offsetTop === cells[0].offsetTop).length; })()`);
    assert.ok(columns >= 2 && columns < 9, `columns: ${columns}`);
    await press(page, "ArrowRight");
    await page.until(`${selected} === 10`);
    await press(page, "ArrowDown");
    await page.until(`${selected} === ${kept[1 + columns]}`);
    await press(page, "ArrowUp");
    await press(page, "ArrowLeft");
    await page.until(`${selected} === 9`);
    await page.evaluate('document.querySelector(".slides-overview-find").select()');
    await page.type("no such slide");
    await page.until('!!document.querySelector(".slides-overview-none")');
    assert.equal(await page.value(selected), -1);

    // Escape closes the board only: the show stays on its slide.
    await page.key("Escape");
    await page.until(`!${board}`);
    assert.deepEqual(await page.value(`({ overlay: !!document.querySelector(".slides-present-overlay"), counter: ${counter}, exits: ${fixture}.exits })`), { overlay: true, counter: "24/38", exits: 0 });

    // The controls leave the slide alone after a while, and stay for as long as the board is open.
    const controlsShown = 'document.querySelector(".slides-present-hud").dataset.visible === "true"';
    await page.until(`!(${controlsShown})`);
    await press(page, "g");
    await page.until(`!!${board}`);
    assert.equal(await page.value(controlsShown), true);
    assert.equal(await page.value('document.querySelector(".slides-present-counter").getAttribute("aria-expanded")'), "true");

    // A click on a picture goes to its slide. The board looks the same over a light application.
    await page.evaluate(`${fixture}.theme("light")`);
    await page.frames();
    assert.deepEqual(await page.value(`(() => { const style = name => getComputedStyle(document.querySelector(name)); return {
      back: style(".slides-overview").backgroundColor, title: style('.slides-overview-cell[data-index="5"] .slides-overview-title').color, box: style(".slides-overview-find").backgroundColor, text: style(".slides-overview-find").color }; })()`), look);
    const third = `document.querySelector('.slides-overview-cell[data-index="2"] .slides-overview-thumb')`;
    await page.evaluate(`${third}.scrollIntoView({ block: "center" })`);
    await page.clickOn(third);
    await page.until(`!${board} && ${counter} === "3/38"`);
    await page.evaluate(`${fixture}.theme("dark")`);

    // Nothing of the notes reached the page, and the second Escape ends the show.
    assert.equal(await page.value(notesInPage), false);
    assert.equal(await page.value('document.querySelector(".slides-speaker")'), null);
    await page.until('document.activeElement?.classList.contains("slides-present-frame")');
    await page.key("Escape");
    await page.until(`${fixture}.exits === 1`);
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});

test("a replacement show never inherits notes, a pending speaker window or a draft preview", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await open();
  try {
    await page.evaluate(`${fixture}.delayOpening(); void ${fixture}.controller.current.openSpeaker()`);
    await page.clickOn('document.querySelector(".slides-present-counter")');
    await page.until(`!!${board}`);
    await page.type("topic");
    await page.evaluate(`${fixture}.mount(5)`);
    await page.until(`!${board} && ${counter} === "1/5"`);
    await page.evaluate(`${fixture}.finishOpening()`);
    await page.frames();
    assert.equal(await page.value(notesInPage), false);
    assert.equal(await page.value(`${fixture}.controller.current.getState().speaker`), false);
    await page.evaluate(`${fixture}.changeDraft(5)`);
    await page.until('!!document.querySelector(\'.slides-present-hud [aria-label*="restart"]\')');
    await page.clickOn('document.querySelector(".slides-present-counter")');
    await page.until(`!!${board}`);
    assert.equal(await page.value(shownCount), "5 slides");
    await page.until('document.querySelectorAll(".slides-overview-thumb iframe").length === 4');
    assert.equal(await page.value('document.querySelectorAll(".slides-overview-thumb-empty").length'), 1);
    await page.type("private-notes");
    await page.until(`${shownCount} === "0 of 5"`);
    await page.key("Enter");
    assert.equal(await page.value(`!!${board}`), true);
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});

test("board owns focus, respects composition, modifiers and repeats, and reveals selection on resize", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await open();
  try {
    const input = 'document.querySelector(".slides-overview-find")';
    await page.clickOn('document.querySelector(".slides-present-counter")');
    await page.until(`!!${board}`);
    await page.evaluate(`for (const options of [{key:"Escape",isComposing:true},{key:"Enter",repeat:true},{key:"ArrowDown",shiftKey:true},{key:"Escape",ctrlKey:true}])
      document.activeElement.dispatchEvent(new KeyboardEvent("keydown", {...options,bubbles:true}))`);
    await page.frames();
    assert.equal(await page.value(selected), 0);
    await press(page, "Tab");
    await press(page, "Tab");
    assert.equal(await page.value(`document.activeElement === ${input}`), true);
    await press(page, "End");
    await page.until(`${selected} === 37`);
    await size(page, 850, 600);
    await page.until('document.querySelector(".slides-overview-cell[data-selected]").getBoundingClientRect().bottom <= document.querySelector(".slides-present-hud").getBoundingClientRect().top');
    await page.key("Escape");
    await page.until(`!${board}`);
    await page.evaluate(`for (const options of [{key:"Escape",repeat:true},{key:"g",isComposing:true},{key:"g",metaKey:true},{key:"g",altKey:true}])
      window.dispatchEvent(new KeyboardEvent("keydown", options))`);
    await page.frames();
    assert.equal(await page.value(`${fixture}.exits`), 0);
    assert.equal(await page.value(`!!${board}`), false);
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});

test("the editor hides private notes while presenting; only the player can request the localized board", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await open();
  try {
    await page.evaluate(`${fixture}.drawer(false)`);
    await page.until(notesInPage);
    await page.evaluate(`${fixture}.drawer(true)`);
    await page.until(`!${notesInPage}`);
    await page.evaluate(`${fixture}.drawer(false)`);
    await page.until(notesInPage);
    await page.evaluate(`${fixture}.french()`);
    await page.until(`${counter} === "1/38"`);
    const send = `${fixture}.controller.current.sendCommand`;
    await page.evaluate(`window.dispatchEvent(new MessageEvent('message', { source: window, origin: 'null', data: {type: 'codealta.slides.present.overview'} }));
      window.dispatchEvent(new MessageEvent('message', { source: document.querySelector('.slides-present-frame').contentWindow, origin: 'https://other.invalid', data: {type: 'codealta.slides.present.overview'} }))`);
    await page.frames();
    assert.equal(await page.value(`!!${board}`), false);
    await page.clickOn('document.querySelector(".slides-present-counter")');
    await page.until(`!!${board}`);
    assert.equal(await page.value(shownCount), "38 diapositives");
    assert.equal(await page.value(`${board}.getAttribute("aria-label")`), "Toutes les diapositives");
    await page.evaluate(`void ${send}({ cmd:"jump", index:7 })`);
    await page.until(`!${board} && ${counter} === "8/38"`);
    await press(page, "g");
    await page.until(`!!${board} && ${selected} === 7`);
    await page.evaluate(`void ${send}({ cmd:"blackout", on:true })`);
    await page.until(`!${board} && document.querySelector(".slides-present-counter").disabled`);
    await page.evaluate(`void ${send}({ cmd:"pauseMotion", paused:true })`);
    await page.until(`${fixture}.controller.current.getState().paused`);
    assert.equal(await page.value(notesInPage), false);
    await page.evaluate(`void ${fixture}.controller.current.openSpeaker()`);
    await page.until('!!document.querySelector(".slides-speaker")');
    assert.equal(await page.value(`${fixture}.audienceHash`), "#index=7&step=0&blackout=true&paused=true");
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});

test("the speaker view shows the slides of the deck in a row of pictures and opens the board", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const page = await open();
  try {
    await size(page, 1600, 1000);
    await page.evaluate(`void ${fixture}.controller.current.openSpeaker()`);
    await page.until('!!document.querySelector(".slides-speaker")');
    const active = 'Number(document.querySelector(".slides-speaker-strip-item[data-active]")?.dataset.index ?? -1)';
    const notes = 'document.querySelector(".slides-speaker-notes-text")?.textContent';
    const row = 'document.querySelector(".slides-speaker-strip-row")';
    // The slide that shows is whole in the row, and near its middle unless the row ends there.
    const activeInRow = `(() => { const row = ${row}.getBoundingClientRect(), item = document.querySelector(".slides-speaker-strip-item[data-active]").getBoundingClientRect();
      return item.left >= row.left - 1 && item.right <= row.right + 1; })()`;

    // Every slide has its place in the row, with its number and title; only the pictures near the visible part are loaded.
    await page.until(`${active} === 0 && document.querySelectorAll(".slides-speaker-strip-item iframe").length > 0`);
    assert.deepEqual(await page.value(`({
      items: document.querySelectorAll(".slides-speaker-strip-item").length,
      loaded: document.querySelectorAll(".slides-speaker-strip-item iframe").length < 38,
      label: document.querySelector('.slides-speaker-strip-item[data-index="3"]').getAttribute("aria-label"),
      caption: document.querySelector('.slides-speaker-strip-item[data-index="3"] .slides-speaker-strip-caption').textContent,
      notes: ${notes},
      before: !!document.querySelector('.slides-speaker-strip-page[data-side="before"]'),
      after: !!document.querySelector('.slides-speaker-strip-page[data-side="after"]'),
    })`), { items: 38, loaded: true, label: "Slide 4: Where did we leave that change?", caption: "4Where did we leave that change?", notes: "PRIVATE-NOTES of slide 1", before: false, after: true });

    // A click on a picture sends the audience window to that slide.
    await page.clickOn('document.querySelector(\'.slides-speaker-strip-item[data-index="3"]\')');
    await page.until(`${active} === 3 && ${counter} === "4/38"`);
    assert.deepEqual(await page.value(`${fixture}.commands.at(-1)`), { cmd: "jump", slideId: "s4", step: 0 });
    assert.equal(await page.value(notes), "PRIVATE-NOTES of slide 4");

    // All slides opens the board over the console; a number and Enter go there, and the row follows.
    await page.clickOn('document.querySelector(".slides-speaker-strip-all")');
    await page.until(`!!${board} && ${selected} === 3`);
    await page.type("30");
    await page.until(`${selected} === 29`);
    await page.key("Enter");
    await page.until(`!${board} && ${active} === 29 && ${counter} === "30/38"`);
    assert.deepEqual(await page.value(`${fixture}.commands.at(-1)`), { cmd: "jump", slideId: "s30", step: 0 });
    await page.until(activeInRow);
    await page.until('!!document.querySelector(\'.slides-speaker-strip-item[data-index="29"] iframe\')');
    await page.until(`!!document.querySelector('.slides-speaker-strip-page[data-side="before"]')`);

    assert.equal(await page.value('document.activeElement?.classList.contains("slides-speaker-strip-all")'), true);
    // The wheel scrolls the row sideways, and the button at its end shows the slides before.
    const scrolled = `${row}.scrollLeft`;
    const start = await page.value<number>(scrolled);
    const box = await page.value<{ x: number; y: number }>(`(() => { const box = ${row}.getBoundingClientRect(); return { x: Math.round(box.left + box.width / 2), y: Math.round(box.top + box.height / 2) }; })()`);
    await page.command("Input.dispatchMouseEvent", { type: "mouseWheel", x: box.x, y: box.y, deltaX: 0, deltaY: -300 });
    await page.until(`${scrolled} < ${start}`);
    const wheeled = await page.value<number>(scrolled);
    await page.clickOn('document.querySelector(\'.slides-speaker-strip-page[data-side="before"]\')');
    await page.until(`${scrolled} < ${wheeled}`);
    assert.equal(await page.value(active), 29, "scrolling the row changes no slide");

    // G opens the board from the console too, and Escape closes it without ending the show.
    await page.evaluate("document.activeElement?.blur()");
    await press(page, "g");
    await page.until(`!!${board} && ${selected} === 29`);
    await page.key("Escape");
    await page.until(`!${board}`);
    assert.deepEqual(await page.value(`({ console: !!document.querySelector(".slides-speaker"), exits: ${fixture}.exits })`), { console: true, exits: 0 });

    // In a small window the console keeps all its parts in view, the row under them, and the slide that shows in the row.
    for (const [width, height] of [[1024, 700], [900, 650]] as const) {
      await size(page, width, height);
      await page.until(activeInRow);
      const parts = await page.value<Record<string, number[]>>(`Object.fromEntries([".slides-speaker-stage", ".slides-speaker-elapsed", ".slides-speaker-next", ".slides-speaker-notes", ".slides-speaker-strip", ".slides-present-hud"].map(name => {
        const box = document.querySelector(name).getBoundingClientRect(); return [name, [Math.round(box.left), Math.round(box.top), Math.round(box.right), Math.round(box.bottom)]]; }))`);
      for (const [name, [left, top, right, bottom]] of Object.entries(parts)) {
        assert.ok(left! >= 0 && top! >= 0 && right! <= width && bottom! <= height, `${name} at ${width}x${height}: ${left},${top} to ${right},${bottom}`);
        assert.ok(right! - left! >= 40 && bottom! - top! >= 20, `${name} at ${width}x${height} has room`);
      }
      assert.ok(parts[".slides-speaker-strip"]![1]! >= parts[".slides-speaker-stage"]![3]!, `the row is under the slide at ${width}x${height}`);
      assert.ok(parts[".slides-present-hud"]![1]! >= parts[".slides-speaker-strip"]![3]!, `the controls are under the row at ${width}x${height}`);
    }
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
