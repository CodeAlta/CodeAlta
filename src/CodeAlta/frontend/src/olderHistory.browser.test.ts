import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas, type Page } from "./statistics/browserHarness";
import { testLimit } from "./testTime";
import { scrollRestMilliseconds } from "./timelineScroll";

// The timeline of a session in headless Edge, under the production content security policy and React StrictMode:
// a reader who goes up gets the turns before the loaded ones, a chunk at a time, and stays on the rows in view.

const options = { entry: "../olderHistory.mount.tsx", fixture: "olderFixture", rpcFixture: "../demo-api.ts", width: 1100, height: 800 } as const;
const scroller = `document.querySelector('.timeline-scroll')`;
const ready = `document.querySelector('.history[data-window-ready="true"]') && document.querySelectorAll('.timeline-message').length > 0`;
const reads = `olderFixture.state.reads.length`;
/** Draws the rows that rest far from the view, for what reads the text of every row the window holds. */
const wakeRows = `document.querySelectorAll('.messages').forEach(rows => rows.dispatchEvent(new CustomEvent('codealta:wake-rows', { detail: { hold: 0 } })))`;
/** The first turn the window holds: the turns are numbered from the start of the journal. */
const firstTurn = `(${wakeRows}, Math.min(...[...document.querySelectorAll('.timeline-message')].map(row => Number(/turn (\\d+)/.exec(row.textContent)?.[1] ?? NaN)).filter(Number.isFinite)))`;
/** How far below the top of the view the prompt of a turn is drawn. */
const promptTop = (turn: number) => `(() => {
  ${wakeRows};
  const view = ${scroller}, row = [...view.querySelectorAll('.timeline-message')].find(candidate => candidate.textContent.includes('Prompt of turn ${turn}'));
  return Math.round(row.getBoundingClientRect().top - view.getBoundingClientRect().top);
})()`;
const atEnd = `Math.abs(${scroller}.scrollHeight - ${scroller}.clientHeight - ${scroller}.scrollTop) <= 1`;
/** Where the bar of the older messages and its button are, in the content of the timeline. */
const bar = `(() => {
  const view = ${scroller}, box = document.querySelector('.load-more-bar').getBoundingClientRect(), button = document.querySelector('.load-more').getBoundingClientRect();
  return { top: Math.round(box.top - view.getBoundingClientRect().top + view.scrollTop), height: box.height, button: Math.round(button.left), width: button.width };
})()`;
const pause = (milliseconds: number) => new Promise(resolve => setTimeout(resolve, milliseconds));
/** Waits until the timeline has stopped moving, and gives where it is. */
const still = (page: Page) => page.evaluate<number>(`new Promise(resolve => {
  const view = ${scroller}; let last = view.scrollTop, same = 0;
  (function check() { requestAnimationFrame(() => { if (view.scrollTop === last) same++; else { same = 0; last = view.scrollTop; } if (same >= 10) resolve(last); else check(); }); })();
})`);
/** Turns the wheel over the timeline: up with a negative distance. */
const wheel = (page: Page, deltaY: number) => page.command("Input.dispatchMouseEvent", { type: "mouseWheel", x: 500, y: 400, deltaX: 0, deltaY });
/** Presses the mouse in the timeline, on a place that is no control: the timeline takes the keyboard, and the keys then scroll it. */
async function press(page: Page, y = 400) {
  await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: 500, y });
  await page.command("Input.dispatchMouseEvent", { type: "mousePressed", x: 500, y, button: "left", clickCount: 1 });
  await page.command("Input.dispatchMouseEvent", { type: "mouseReleased", x: 500, y, button: "left", clickCount: 1 });
}
/** Waits for the window to start at a turn, drawn and still. */
async function turnsFrom(page: Page, turn: number, what: string) {
  await page.until(`${ready} && ${firstTurn} === ${turn}`, what);
  await still(page);
}

test("going up in a timeline reads the turns before, a chunk at a time, and the rows in view stay where they are", { skip: !edge, timeout: testLimit(180_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "the latest turn");
    assert.equal(await page.evaluate(`document.querySelector('.load-more').textContent`), "Load all messages");
    assert.equal(await page.evaluate(`document.querySelectorAll('.load-more-bar button').length`), 1, "one button: none reads a single chunk");
    const first = await page.evaluate<number>(reads);

    // Nobody scrolls: nothing more is read.
    await pause(700);
    assert.equal(await page.evaluate(reads), first);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");

    // Going up far from the top of what is loaded reads nothing either.
    await wheel(page, -300);
    assert.ok(await still(page) > 2000, "the latest turn is longer than the view");
    assert.equal(await page.evaluate(reads), first);
    await pause(600);

    // The timeline shows a message near the top by itself, as for a bookmark: nothing is read.
    assert.equal(await page.evaluate(`olderFixture.showTurn(9)`), true);
    await still(page);
    await pause(400);
    assert.equal(await page.evaluate(promptTop(9)), 8);
    assert.equal(await page.evaluate(reads), first);
    const idle = await page.evaluate(bar);

    // The reader goes up there: the chunk before is read. While the read lasts, a line says so in the place of the button.
    await page.evaluate(`olderFixture.hold()`);
    await wheel(page, -120);
    await page.until(`${reads} === ${first + 1}`, "the read of the chunk before");
    await page.until(`document.querySelector('.load-more-reading') && getComputedStyle(document.querySelector('.load-more-reading')).visibility === 'visible'`, "the line of the read");
    assert.equal(await page.evaluate(`document.querySelector('.load-more-reading').textContent`), "Loading previous messages…");
    assert.equal(await page.evaluate(`getComputedStyle(document.querySelector('.load-more')).visibility`), "hidden", "the line takes the place of the button");
    assert.deepEqual(await page.evaluate(bar), idle, "nothing moves when the line appears");
    // One read at a time: going up again while it lasts asks for nothing.
    await wheel(page, -120);
    assert.equal(await still(page), 0, "the reader is at the top of what is loaded");
    assert.equal(await page.evaluate(reads), first + 1);
    const before = await page.evaluate<number>(promptTop(9));
    await page.evaluate(`olderFixture.release()`);
    // At least 300 records are read and the whole turns among them are kept: the two turns before. The reader is
    // on the same row, at the same place.
    await turnsFrom(page, 7, "the chunk before");
    assert.equal(await page.evaluate(promptTop(9)), before, "the rows in view stayed where they were");
    assert.ok(await page.evaluate<number>(`${scroller}.scrollTop`) > 2000, "the rows of the chunk are above the view");
    assert.equal(await page.evaluate(`document.querySelector('.load-more-reading')`), null, "the line is gone");
    assert.equal(await page.evaluate(`getComputedStyle(document.querySelector('.load-more')).visibility`), "visible");
    assert.deepEqual(await page.evaluate(bar), idle, "nothing moved when the line went");
    // It does not run away: the next chunk waits for the reader.
    const one = await page.evaluate<number>(reads);
    await pause(900);
    assert.equal(await page.evaluate(reads), one);
    assert.equal(await page.evaluate(firstTurn), 7);

    // A press in the timeline gives it the keyboard, not the panel of the tab around it: the keys scroll it.
    await press(page);
    assert.equal(await page.evaluate(`document.activeElement === ${scroller}`), true, "the press gives the timeline the keyboard");
    assert.equal(await page.evaluate(`getComputedStyle(${scroller}).outlineStyle`), "none", "without a ring");
    const pressed = await page.evaluate<number>(`${scroller}.scrollTop`);
    await page.key("ArrowDown", 40);
    await page.until(`${scroller}.scrollTop > ${pressed}`, "Arrow Down scrolls the timeline");
    await page.key("PageDown", 34);
    await still(page);
    const down = await page.evaluate<number>(`${scroller}.scrollTop`);
    assert.ok(down > pressed + 100, "Page Down scrolls the timeline by a page");
    await page.key("PageUp", 33);
    await page.until(`${scroller}.scrollTop < ${down} - 100`, "Page Up scrolls it back");
    await still(page);
    assert.equal(await page.evaluate(firstTurn), 7, "away from the top of what is loaded, the keys read nothing");

    // Home: the view goes to the top of what is loaded, the chunk before is read, and the reader stays on the
    // first row that was loaded.
    await page.key("Home", 36);
    await turnsFrom(page, 5, "the chunk before, after Home");
    // The chunk may arrive while the view is still on its way: it ends where it was going, on that row.
    const home = await page.evaluate<number>(promptTop(7));
    assert.equal(home, before, "the first row that was loaded is where the top of the timeline was");
    assert.ok(await page.evaluate<number>(`${scroller}.scrollTop`) > 2000);
    const two = await page.evaluate<number>(reads);
    await pause(900);
    assert.equal(await page.evaluate(reads), two, "one chunk for one move up");
    assert.equal(await page.evaluate(promptTop(7)), home);

    // The scrollbar dragged to the top: nothing is read while it is held, the chunk before when it is let go.
    const thumb = await page.evaluate<{ x: number; y: number; top: number }>(`(() => {
      const view = ${scroller}, box = view.getBoundingClientRect();
      const size = Math.max(30, box.height * view.clientHeight / view.scrollHeight);
      return { x: box.left + view.clientWidth + 5, y: box.top + (box.height - size) * view.scrollTop / (view.scrollHeight - view.clientHeight) + size / 2, top: box.top };
    })()`);
    await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: thumb.x, y: thumb.y });
    await page.command("Input.dispatchMouseEvent", { type: "mousePressed", x: thumb.x, y: thumb.y, button: "left", clickCount: 1 });
    for (let y = thumb.y - 20; y > thumb.top - 60; y -= 20) await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: thumb.x, y, button: "left", buttons: 1 });
    await page.until(`${scroller}.scrollTop === 0`, "the scrollbar at the top");
    await pause(700);
    assert.equal(await page.evaluate(reads), two, "nothing is read under a held scrollbar");
    const held = await page.evaluate<number>(promptTop(5));
    await page.command("Input.dispatchMouseEvent", { type: "mouseReleased", x: thumb.x, y: thumb.top - 40, button: "left", clickCount: 1 });
    await turnsFrom(page, 3, "the chunk before, once the scrollbar is let go");
    assert.equal(await page.evaluate(promptTop(5)), held, "the rows in view stayed where they were");

    // Up to the start of the journal: the last chunk is the two turns that are left, and the bar goes with them.
    await press(page);
    await page.key("Home", 36);
    await turnsFrom(page, 1, "the start of the journal");
    assert.equal(await page.evaluate(`document.querySelector('.load-more-bar')`), null);
    assert.equal(await page.evaluate(promptTop(3)), before, "the reader stays on the first row that was loaded");
    // Every row of the journal is in the timeline: the ones near the view drawn, the others at rest at their height.
    assert.equal(await page.evaluate(`document.querySelector('.messages').children.length`), 9 * 120);
    // Nothing is left to read: going up reads nothing.
    const all = await page.evaluate<number>(reads);
    await page.key("Home", 36);
    await page.until(`${scroller}.scrollTop === 0`, "the first message of the session");
    await wheel(page, -120);
    await pause(500);
    assert.equal(await page.evaluate(reads), all);
  }, options);
});

test("a chunk that arrives while the reader scrolls joins the timeline once the scroll is at rest", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "the latest turn");
    const rows = `document.querySelector('.messages').children.length`;
    assert.equal(await page.evaluate(`olderFixture.showTurn(9)`), true);
    await still(page);
    await page.evaluate(`olderFixture.hold()`);
    const first = await page.evaluate<number>(reads), before = await page.evaluate<number>(rows);
    await wheel(page, -120);
    await page.until(`${reads} === ${first + 1}`, "the read of the chunk before");
    // The view keeps moving while the page arrives.
    await page.evaluate(`window.sway = setInterval(() => { ${scroller}.scrollTop = ${scroller}.scrollTop === 200 ? 201 : 200; }, 20)`);
    await page.evaluate(`olderFixture.release()`);
    await pause(600);
    assert.equal(await page.evaluate(rows), before, "no row joins a timeline that scrolls");
    assert.equal(await page.evaluate(reads), first + 1, "the next page waits too");
    await page.evaluate(`(() => {
      const messages = document.querySelector('.messages'); let count = messages.children.length; window.joined = [];
      new MutationObserver(() => { if (messages.children.length > count) { count = messages.children.length; window.joined.push(performance.now()); } }).observe(messages, { childList: true });
      clearInterval(window.sway);
    })()`);
    const place = await page.evaluate<number>(promptTop(9));
    await turnsFrom(page, 7, "the chunk before, once the scroll is at rest");
    assert.equal(await page.evaluate(promptTop(9)), place, "the rows in view stayed where they were");
    // The pages of the chunk do not follow each other at once: a scroll that starts while one is drawn is seen before the next.
    const joined = await page.evaluate<number[]>(`window.joined`);
    assert.ok(joined.length > 1, `the chunk is ${joined.length} pages`);
    const gaps = joined.slice(1).map((time, index) => Math.round(time - joined[index]));
    assert.ok(Math.min(...gaps) >= scrollRestMilliseconds - 20, `the pages joined ${gaps.join(", ")} ms apart`);
  }, options);
});

test("a short latest turn, a read that fails, a timeline behind another tab, and all the messages at once", { skip: !edge, timeout: testLimit(180_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`olderFixture.show({ sessionId: 'short' })`);
    await turnsFrom(page, 7, "the latest turn, two messages");
    assert.equal(await page.evaluate(`document.querySelectorAll('.timeline-message').length`), 2);
    assert.equal(await page.evaluate(`${scroller}.scrollHeight <= ${scroller}.clientHeight`), true, "nothing to scroll");
    const first = await page.evaluate<number>(reads);
    await pause(700);
    assert.equal(await page.evaluate(reads), first, "a view that is not full reads nothing by itself");

    // The wheel going up, with nothing to scroll, reads the turns before. The reader stays at the end, and follows it.
    await wheel(page, -120);
    await turnsFrom(page, 5, "the chunk before the short turn");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    assert.equal(await page.evaluate(atEnd), true, "the short turn is still at the end of the view");
    const one = await page.evaluate<number>(reads);
    await pause(900);
    assert.equal(await page.evaluate(reads), one);

    // A key going up does the same, with the keyboard on what holds the timeline after a press in it: the panel
    // of the tab has it when something gave it back to the panel since.
    const shortAgain = async () => {
      await page.evaluate(`olderFixture.show({ sessionId: 'long' })`);
      await turnsFrom(page, 9, "another session");
      await page.evaluate(`olderFixture.show({ sessionId: 'short' })`);
      await page.until(`${ready} && document.querySelectorAll('.timeline-message').length === 2`, "the short turn again");
      await still(page);
    };
    await shortAgain();
    await press(page);
    await page.evaluate(`document.querySelector('.ide-shell').focus()`);
    assert.equal(await page.evaluate(`document.activeElement === document.querySelector('.ide-shell')`), true);
    await page.key("PageUp", 33);
    await turnsFrom(page, 5, "the chunk before, after Page Up on the panel");
    assert.equal(await page.evaluate(atEnd), true);

    // And with the keyboard in the timeline, where the press puts it.
    await shortAgain();
    const again = await page.evaluate<number>(reads);
    await press(page);
    await pause(300);
    assert.equal(await page.evaluate(`document.activeElement === ${scroller}`), true, "the press gives the timeline the keyboard");
    assert.equal(await page.evaluate(reads), again, "a press reads nothing");
    await page.key("PageUp", 33);
    await turnsFrom(page, 5, "the chunk before, after Page Up");
    assert.equal(await page.evaluate(atEnd), true);

    // A read that fails is shown as it was, and is not tried again by itself.
    await page.evaluate(`olderFixture.state.failures.push('history_changed')`);
    await page.key("Home", 36);
    await page.until(`document.querySelector('.history > .error-text')`, "the failed read");
    assert.match(await page.evaluate<string>(`document.querySelector('.history > .error-text').textContent`), /journal changed/i);
    assert.equal(await page.evaluate(firstTurn), 5, "what was loaded stays");
    const failed = await page.evaluate<number>(reads);
    await wheel(page, -120);
    await pause(700);
    assert.equal(await page.evaluate(reads), failed, "no loop, and no retry in the same move up");
    assert.equal(await page.evaluate(`!!document.querySelector('.history > .error-text')`), true, "the failure stays shown");
    // Going up again later reads the newest history again, which keeps the window; the next move up reads on.
    await pause(500);
    await wheel(page, -120);
    await page.until(`!document.querySelector('.history > .error-text') && ${ready}`, "the read tried again");
    assert.equal(await page.evaluate(`olderFixture.state.reads.at(-1)`), null, "the newest history was read again");
    assert.equal(await page.evaluate(firstTurn), 5);
    const retried = await page.evaluate<number>(reads);
    await pause(700);
    assert.equal(await page.evaluate(reads), retried, "the new read brings no older turns by itself");
    await wheel(page, -120);
    await turnsFrom(page, 3, "the chunk before, after the retry");

    // Pausing observation (for example while Settings is open) does not advance the page chain.
    await page.evaluate(`olderFixture.show({ observing: false })`);
    const hidden = await page.evaluate<number>(reads);
    await page.key("Home", 36);
    await page.until(`${scroller}.scrollTop === 0`, "the top of what is loaded");
    await wheel(page, -120);
    await pause(700);
    assert.equal(await page.evaluate(reads), hidden);
    await page.evaluate(`olderFixture.show({ observing: true })`);
    await pause(700);
    assert.equal(await page.evaluate(reads), hidden);
    assert.equal(await page.evaluate(firstTurn), 3);

    // Going to the first loaded message reads the turns before it.
    assert.equal(await page.evaluate(`olderFixture.navigate('messageFirst').status`), "moved");
    await turnsFrom(page, 1, "the start of the journal, after going to the first message");
    assert.equal(await page.evaluate(`document.querySelector('.load-more-bar')`), null);

    // All the messages at once, for a reader at the end of the latest turn: a counter and Stop while it reads,
    // then the whole session, and the reader is still at its end.
    await page.evaluate(`olderFixture.show({ sessionId: 'long' })`);
    await turnsFrom(page, 9, "the latest turn of the other session");
    await page.evaluate(`olderFixture.hold()`);
    await page.evaluate(`document.querySelector('.load-more').click()`);
    await page.until(`document.querySelector('.load-more-bar > .load-more-progress')`, "the counter of the read");
    assert.match(await page.evaluate<string>(`document.querySelector('.load-more-bar > .load-more-progress').textContent`), /^Loading previous messages… \d+ loaded$/);
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.load-more-bar button')].map(button => button.textContent).join()`), "Stop");
    await page.evaluate(`olderFixture.release()`);
    await page.until(`${ready} && ${firstTurn} === 1 && !document.querySelector('.load-more-bar')`, "the whole session");
    await still(page);
    // Every row of the journal is in the timeline: the ones near the view drawn, the others at rest at their height.
    assert.equal(await page.evaluate(`document.querySelector('.messages').children.length`), 9 * 120);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    assert.equal(await page.evaluate(atEnd), true);

    // A view that grows at the end of a timeline brings its content down: that is not the reader going up.
    await page.evaluate(`olderFixture.show({ sessionId: 'medium' })`);
    await turnsFrom(page, 7, "a latest turn a little longer than the view");
    const small = await page.evaluate<number>(`${scroller}.scrollTop`);
    assert.ok(small > 0 && small < 600, `the end of the turn is near its top: ${small}`);
    const grown = await page.evaluate<number>(reads);
    await page.resize(1100, 950);
    await page.until(`${scroller}.scrollTop < ${small}`, "the larger view");
    await still(page);
    await pause(600);
    assert.equal(await page.evaluate(reads), grown);
    assert.equal(await page.evaluate(firstTurn), 7);
  }, options);
});

test("remount restores the turn being read while keeping the newest turn live", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    await page.evaluate("document.querySelector('.load-more').click()");
    await turnsFrom(page, 1, "all turns loaded");
    await page.evaluate("olderFixture.showTurn(4)");
    await still(page);
    const top = await page.evaluate<number>(promptTop(4));
    await page.evaluate("olderFixture.show({sessionId:'short'})");
    await turnsFrom(page, 7, "the other session");
    await page.evaluate("olderFixture.append(true); olderFixture.state.failTail = true; olderFixture.state.live = true; olderFixture.show({sessionId:'long'})");
    await page.until("document.querySelector('.history [role=alert]')", "first read failed");
    await page.evaluate("olderFixture.state.failTail = false");
    await turnsFrom(page, 4, "the saved turn and everything newer up to the live tail");
    assert.equal(await page.evaluate(promptTop(4)), top);
    assert.equal(await page.evaluate("document.querySelector('.history .messages').children.length"), 6 * 120 + 1, "turns 4 through 10 stay loaded with no omitted tail");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
    assert.equal(await page.evaluate("document.querySelector('.timeline-bottom-button')?.textContent"), "Jump to latest visible");
    // Clicking the bottom button jumps directly to the latest turn and follows the tail.
    await page.evaluate("document.querySelector('.timeline-bottom-button').click()");
    await still(page);
    assert.equal(await page.evaluate(atEnd), true);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    // Scrolling back to turn 4 and sending also follows the new turn.
    await page.evaluate("olderFixture.showTurn(4)");
    await still(page);
    await page.evaluate("olderFixture.send()");
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 11'))`, "sending shows turn 11");
    await still(page);
    assert.equal(await page.evaluate(atEnd), true);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
  }, options);
});

test("reopening a growing session follows the live tail or restores a position within the same turn", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    await page.evaluate("olderFixture.show({sessionId:'short'}); olderFixture.append(false)");
    await turnsFrom(page, 7, "other session");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await turnsFrom(page, 9, "grown turn");
    assert.equal(await page.evaluate(atEnd), true);
    await wheel(page, -400);
    const top = await still(page);
    await page.evaluate("olderFixture.show({sessionId:'short'}); olderFixture.append(false)");
    await turnsFrom(page, 7, "other session again");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await turnsFrom(page, 9, "the same turn remains live");
    assert.equal(await page.evaluate(`${scroller}.scrollTop`), top);
    assert.equal(await page.evaluate("document.querySelector('.history .messages').children.length"), 122);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
  }, options);
});

test("a reader of the latest turn who comes back after a new turn started sees it below, where they were", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    // Up a little in the latest turn: no turn starts below the view, and the reader no longer follows the end.
    await wheel(page, -400);
    const top = await still(page);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
    await page.evaluate("olderFixture.show({sessionId:'short'}); olderFixture.append(true)");
    await turnsFrom(page, 7, "other session");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await turnsFrom(page, 9, "the turn being read");
    assert.equal(await page.evaluate("document.querySelector('.history .messages').children.length"), 121, "the turn being read and the new one");
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 10'))`), true);
    assert.equal(await page.evaluate(`${scroller}.scrollTop`), top, "the reader is where they were");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");

    // Switching away and back again without scrolling keeps the latest window live.
    await page.evaluate("olderFixture.show({sessionId:'short'}); olderFixture.append(false)");
    await turnsFrom(page, 7, "other session again");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await turnsFrom(page, 9, "the turn being read on second return");
    assert.equal(await page.evaluate("document.querySelector('.history .messages').children.length"), 122, "the turn being read and the growing new turn");
    assert.equal(await page.evaluate(`${scroller}.scrollTop`), top, "the reader is still where they were");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");

    // Scrolling slightly inside turn 9 while turn 10 sits below the viewport keeps the live window across tab switches.
    await wheel(page, -120);
    const scrolledTop = await still(page);
    assert.ok(scrolledTop < top, "scrolled further up inside turn 9");
    await page.evaluate("olderFixture.show({sessionId:'short'}); olderFixture.append(false)");
    await turnsFrom(page, 7, "other session after scrolling up");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await turnsFrom(page, 9, "still includes turn 9 and turn 10 after scrolling up");
    assert.equal(await page.evaluate("document.querySelector('.history .messages').children.length"), 123, "turn 9 and all messages of turn 10 remain visible");
    assert.equal(await page.evaluate(`${scroller}.scrollTop`), scrolledTop, "exact scroll position inside turn 9 preserved");
    assert.equal(await page.evaluate("document.querySelector('.timeline-bottom-button')?.textContent"), "Jump to latest visible");
    await page.evaluate("document.querySelector('.timeline-bottom-button').click()");
    await still(page);
    assert.equal(await page.evaluate(atEnd), true, "clicking Jump to latest visible reaches turn 10");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
  }, options);
});

test("a reader whose saved prompt aged past the initial window follows the live tail", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    await wheel(page, -400);
    await still(page);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
    // Append more than the 1,000-entry initial window while hidden so turn 9 is no longer in the newest window.
    await page.evaluate("olderFixture.show({sessionId:'short'}); for (let index = 0; index < 1050; index++) olderFixture.append(index === 0)");
    await turnsFrom(page, 7, "other session");
    await page.evaluate("olderFixture.show({sessionId:'long'})");
    await page.until(`${ready} && ${firstTurn} === 10`, "the newest window past the initial entry limit");
    await still(page);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true", "follows the live tail instead of a stale pixel offset");
    assert.equal(await page.evaluate(atEnd), true);
  }, options);
});

test("a reader leaves the end of a timeline that grows with small turns of the wheel, and comes back to it", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "the latest turn");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    await page.evaluate(`olderFixture.stream()`);
    try {
      await page.until(`document.querySelectorAll('#fixture-stream p').length > 3 && ${atEnd}`, "the answer streams in, followed");
      // Each turn of the wheel moves the view less than the distance at which the end is followed: the growing
      // answer must not take the reader back to the end between them.
      for (let notch = 0; notch < 6; notch++) {
        await wheel(page, -25);
        await pause(60);
      }
      await pause(300);
      const distance = `(${scroller}.scrollHeight - ${scroller}.clientHeight - ${scroller}.scrollTop)`;
      assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false", "going up leaves the end");
      assert.ok(await page.evaluate<number>(distance) > 120, "the view stays where the reader took it");
      const reading = await page.evaluate<number>(`${scroller}.scrollTop`);
      await pause(400);
      assert.equal(await page.evaluate(`${scroller}.scrollTop`), reading, "the answer grows below the reader");

      // Going down to the end follows the answer again.
      await wheel(page, 4000);
      await page.until(`${scroller}.dataset.following === 'true'`, "the end followed again");
      // The answer grows by about ten lines meanwhile. A line can land between two frames, before the view follows
      // it: the end is read once the stream stopped and the view is still, which a view left behind never reaches.
      await pause(400);
      await page.evaluate(`olderFixture.stopStream()`);
      await still(page);
      assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true", "the reader stays at the end");
      assert.equal(await page.evaluate(atEnd), true, "the growing answer is followed");
    } finally {
      await page.evaluate(`olderFixture.stopStream()`);
    }
  }, options);
});

test("a mounted timeline recovers persisted turns when live disconnects, stalls, or hits transient history_changed retries (#633)", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    // 1. Live stream drops to null before the 500 ms tick and the run finishes: persisted turn still appears without remounting.
    await page.evaluate(`olderFixture.show({ live: true, liveRevision: 1, running: true })`);
    await pause(150);
    await page.evaluate(`olderFixture.append(true); olderFixture.append(false); olderFixture.show({ live: false, running: false })`);
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 10'))`, "turn 10 appears after live disconnects and run ends");
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('New answer in turn 10'))`), true);

    // 2. Live stream stays connected with a frozen revision while running: stamp fallback picks up new persisted messages.
    await page.evaluate(`olderFixture.show({ live: true, liveRevision: 5, running: true })`);
    await pause(650);
    await page.evaluate(`olderFixture.append(true)`);
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 11'))`, "turn 11 appears via stamp fallback despite frozen live revision");

    // 3. More than two consecutive transient history_changed failures recover automatically without needing another revision.
    await page.evaluate(`olderFixture.state.tailFailures.push('history_changed', 'history_changed', 'history_changed'); olderFixture.append(true); olderFixture.show({ liveRevision: 6, running: false })`);
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 12'))`, "turn 12 recovers after >2 consecutive history_changed failures");
    assert.equal(await page.evaluate(`document.querySelector('.history > .error-text')`), null, "transient error clears once recovered");
  }, options);
});

test("sub-pixel wheel jitter with no scroll displacement does not unfollow the live tail (#633)", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    // Sub-pixel negative wheel delta (as on macOS trackpad bounce) must not pause following.
    await page.evaluate(`${scroller}.dispatchEvent(new WheelEvent('wheel', { deltaY: -0.01, bubbles: true, cancelable: true }))`);
    await pause(100);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true", "sub-pixel wheel jitter keeps following");
    // Switching away and back after new content still lands at the bottom.
    await page.evaluate(`olderFixture.show({ sessionId: 'short' }); olderFixture.append(true)`);
    await turnsFrom(page, 7, "other session");
    await page.evaluate(`olderFixture.show({ sessionId: 'long' })`);
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 10'))`, "turn 10 shown");
    await still(page);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "true");
    assert.equal(await page.evaluate(atEnd), true);
  }, options);
});

test("initial and remount transient read failures auto-retry even when idle with no live stream", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await turnsFrom(page, 9, "latest turn");
    // Switch away, inject a transient history_changed failure on the second page of the remount read,
    // and return with live=false and running=undefined (idle tab remount).
    await page.evaluate(`olderFixture.show({ sessionId: 'short', live: false, running: undefined })`);
    await turnsFrom(page, 7, "other session");
    await page.evaluate(`olderFixture.state.failures.push('history_changed'); olderFixture.show({ sessionId: 'long', live: false, running: undefined })`);
    await page.until(`${ready} && ${firstTurn} === 9 && !document.querySelector('.history > .error-text')`,
      "remount auto-recovers from transient history_changed without live stream");
    assert.equal(await page.evaluate(`document.querySelector('.history .messages').children.length`), 120);
  }, options);
});

test("folded background-job prompts expose a prompt anchor and preserve reading position across tab switches", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`olderFixture.show({ sessionId: 'job', live: false, running: undefined })`);
    await page.until(`${ready} && document.querySelector('.timeline-activity[data-prompt-offset="9000"]')`,
      "collapsed background-job activity exposes its folded prompt offset");
    // Initial load includes both human turn 1 and the following background-job turn 2.
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 1'))`), true);
    assert.equal(await page.evaluate(`[...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Answer 39'))`), true);
    // Scroll up inside the long job-turn answer so the folded activity is the anchor above the viewport.
    await wheel(page, -400);
    await still(page);
    const jobTop = `(() => {
      const view = ${scroller}, row = view.querySelector('.timeline-activity[data-prompt-offset="9000"]');
      return Math.round(row.getBoundingClientRect().top - view.getBoundingClientRect().top);
    })()`;
    const savedJobTop = await page.evaluate<number>(jobTop);
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
    // Switch away while a new human turn arrives, then switch back: position inside the job turn is preserved AND turn 3 is loaded below.
    await page.evaluate(`olderFixture.show({ sessionId: 'short' }); olderFixture.append(true, 'job'); olderFixture.append(false, 'job')`);
    await turnsFrom(page, 7, "other session");
    await page.evaluate(`olderFixture.show({ sessionId: 'job' })`);
    await page.until(`${ready} && [...document.querySelectorAll('.timeline-message')].some(row => row.textContent.includes('Prompt of turn 3'))`,
      "remount keeps both the saved folded-job turn and the newest turn");
    await still(page);
    assert.equal(await page.evaluate<number>(jobTop), savedJobTop, "exact reading position relative to the folded job prompt is preserved");
    assert.equal(await page.evaluate(`${scroller}.dataset.following`), "false");
  }, options);
});
