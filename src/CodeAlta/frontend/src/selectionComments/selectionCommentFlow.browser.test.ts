import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;
const entry = new URL("./selectionComments.mount.tsx", import.meta.url);

test("end-to-end quote reply flow: drag pill, copy markdown, immediate quote & focus, multi-quote, context menu, split panes, and read-only gating", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  const page = await openReviewPage(entry, "!!window.selectionCommentsFixture");
  try {
    type Snap = {
      sessionId: string;
      composerText: string;
      secondComposerText: string;
      caretA: [number, number] | null;
      caretB: [number, number] | null;
      focusedId: string | null;
      pillVisible: boolean;
      pillHasQuote: boolean;
      pillHasCopy: boolean;
      windowEscapes: number;
      copied: string[];
    };
    const snap = () => page.value<Snap>("window.selectionCommentsFixture.snapshot()");

    // 1. Real pointer drag across text inside assistant message: pill must NOT appear mid-drag, then appears on release.
    const dragCoords = await page.value<{ start: { x: number; y: number }; end: { x: number; y: number } }>(`(() => {
      const p = document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')[0];
      const strong = p.querySelector("strong");
      const r1 = document.createRange(); r1.setStart(p.firstChild, 25); r1.setEnd(p.firstChild, 26);
      const r2 = document.createRange(); r2.setStart(strong.firstChild, strong.firstChild.length); r2.setEnd(strong.firstChild, strong.firstChild.length);
      const b1 = r1.getBoundingClientRect(), b2 = r2.getBoundingClientRect();
      return { start: { x: b1.left, y: b1.top + b1.height / 2 }, end: { x: b2.right, y: b2.top + b2.height / 2 } };
    })()`);

    await page.mouse("mouseMoved", dragCoords.start);
    await page.mouse("mousePressed", dragCoords.start);
    await page.mouse("mouseMoved", dragCoords.end, 0, true);
    await page.frames();
    assert.equal((await snap()).pillVisible, false, "pill must not appear while dragging");

    await page.mouse("mouseReleased", dragCoords.end);
    await page.until("!!document.querySelector('.selection-comment-pill')", "window.selectionCommentsFixture.snapshot()");

    // 2. Clicking Copy Markdown copies the recovered Markdown (with **both sides**) and keeps selection intact.
    await page.clickOn("document.querySelector('.selection-comment-pill-copy')");
    await page.until("window.selectionCommentsFixture.snapshot().copied.length === 1", "window.selectionCommentsFixture.snapshot()");
    const afterCopy = await snap();
    assert.ok(afterCopy.copied[0].includes("**both sides**"), `expected recovered bold markdown, got: ${afterCopy.copied[0]}`);
    assert.equal(afterCopy.pillVisible, true, "pill stays visible after Copy Markdown");
    assert.equal(await page.evaluate("document.querySelector('.selection-comment-pill-copy').title"), "Copied");

    // 3. Clicking Quote immediately inserts the blockquote with a blank line below, clears selection, hides pill, and focuses composer.
    await page.clickOn("document.querySelector('.selection-comment-pill-primary')");
    await page.until("!document.querySelector('.selection-comment-pill') && window.selectionCommentsFixture.snapshot().composerText.length > 0", "window.selectionCommentsFixture.snapshot()");
    const afterFirstQuote = await snap();
    assert.equal(afterFirstQuote.pillVisible, false);
    assert.equal(afterFirstQuote.focusedId, "fixture-composer");
    assert.ok(afterFirstQuote.composerText.startsWith("> "), afterFirstQuote.composerText);
    assert.ok(afterFirstQuote.composerText.includes("**both sides**"), afterFirstQuote.composerText);
    assert.ok(afterFirstQuote.composerText.endsWith("\n\n"), afterFirstQuote.composerText);
    assert.deepEqual(afterFirstQuote.caretA, [afterFirstQuote.composerText.length, afterFirstQuote.composerText.length]);
    assert.equal(await page.evaluate("window.getSelection()?.isCollapsed"), true, "timeline selection is cleared");

    // Typing right after Quote lands on the blank line below the quote.
    await page.type("Only on generator side.");
    await page.frames();
    const afterReply = await snap();
    assert.ok(afterReply.composerText.endsWith("\n\nOnly on generator side."), afterReply.composerText);

    // 4. Multi-quote via real EditMenu "Quote selection" appends cleanly with blank-line separation and focuses composer.
    await page.evaluate(`(() => {
      const scroll = document.querySelector('#pane-a .timeline-scroll');
      scroll.scrollTop = 0;
      const strong = document.querySelector('article[data-row-offset="5"] .markdown-content strong');
      const r = document.createRange(); r.selectNodeContents(strong);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      strong.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, button: 2, clientX: 80, clientY: 60 }));
    })()`);
    await page.until("!!document.querySelector('.edit-menu [role=menuitem]')", "document.body.innerText");
    await page.clickOn("[...document.querySelectorAll('.edit-menu [role=menuitem]')].find(item => item.textContent.includes('Quote selection'))");
    await page.until("window.selectionCommentsFixture.snapshot().composerText.includes('> **option A**')", "window.selectionCommentsFixture.snapshot()");
    const afterSecondQuote = await snap();
    assert.equal(afterSecondQuote.focusedId, "fixture-composer");
    assert.ok(afterSecondQuote.composerText.endsWith("Only on generator side.\n\n> **option A**\n\n"), afterSecondQuote.composerText);
    assert.deepEqual(afterSecondQuote.caretA, [afterSecondQuote.composerText.length, afterSecondQuote.composerText.length]);

    // 5. Quoting again immediately without typing produces no triple blank line.
    await page.evaluate(`(() => {
      const strong = document.querySelectorAll('article[data-row-offset="5"] .markdown-content strong')[1];
      const r = document.createRange(); r.selectNodeContents(strong);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      window.selectionCommentsFixture.triggerContextMenuQuote("a");
    })()`);
    await page.until("window.selectionCommentsFixture.snapshot().composerText.includes('> **option B**')", "window.selectionCommentsFixture.snapshot()");
    assert.ok((await snap()).composerText.endsWith("> **option A**\n\n> **option B**\n\n"));

    // 6. Keyboard selection shows pill; Escape hides pill without cancelling default / blocking window listeners.
    const escapesBefore = (await snap()).windowEscapes;
    await page.evaluate(`(() => {
      const scroll = document.querySelector('#pane-a .timeline-scroll');
      scroll.focus();
      const p = document.querySelector('.message-user .markdown-content p');
      getSelection().setBaseAndExtent(p.firstChild, 0, p.firstChild, 3);
      scroll.dispatchEvent(new KeyboardEvent("keyup", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    })()`);
    await page.until("!!document.querySelector('.selection-comment-pill')", "window.selectionCommentsFixture.snapshot()");
    assert.equal(await page.evaluate("document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))"), true);
    await page.frames();
    const afterEsc = await snap();
    assert.equal(afterEsc.pillVisible, false);
    assert.ok(afterEsc.windowEscapes > escapesBefore, "Escape bubbles normally after hiding pill");

    // A keyboard selection can have the page, not the scroller, as its key target.
    await page.evaluate(`(() => {
      document.activeElement.blur();
      const p = document.querySelector('.message-user .markdown-content p');
      getSelection().setBaseAndExtent(p.firstChild, 3, p.firstChild, 0);
      document.body.dispatchEvent(new KeyboardEvent("keyup", { key: "ArrowLeft", shiftKey: true, bubbles: true }));
    })()`);
    await page.frames();
    assert.equal((await snap()).pillVisible, true, "backward keyboard selection");
    await page.evaluate("document.querySelector('#pane-a .timeline-scroll').scrollTop = 10000");
    await page.frames();
    assert.equal((await snap()).pillVisible, false, "scrolled out of view");

    // 7. Split-pane isolation: dragging in unfocused pane B activates pane B and quotes ONLY into its composer.
    await page.evaluate("window.selectionCommentsFixture.setSplit(true); window.selectionCommentsFixture.setActivePane('a');");
    await page.frames();
    const composerABeforeSplit = (await snap()).composerText;
    const paneBDrag = await page.value<{ start: { x: number; y: number }; end: { x: number; y: number } }>(`(() => {
      const strong = document.querySelector('#pane-b article[data-row-offset="20"] .markdown-content strong');
      const r1 = document.createRange(); r1.setStart(strong.firstChild, 0); r1.setEnd(strong.firstChild, 1);
      const r2 = document.createRange(); r2.setStart(strong.firstChild, strong.firstChild.length - 1); r2.setEnd(strong.firstChild, strong.firstChild.length);
      const b1 = r1.getBoundingClientRect(), b2 = r2.getBoundingClientRect();
      return { start: { x: b1.left, y: b1.top + b1.height / 2 }, end: { x: b2.right, y: b2.top + b2.height / 2 } };
    })()`);
    await page.mouse("mouseMoved", paneBDrag.start);
    await page.mouse("mousePressed", paneBDrag.start);
    await page.mouse("mouseMoved", paneBDrag.end, 0, true);
    await page.mouse("mouseReleased", paneBDrag.end);
    await page.until("!!document.querySelector('#pane-b .selection-comment-pill-primary')", "window.selectionCommentsFixture.snapshot()");
    await page.clickOn("document.querySelector('#pane-b .selection-comment-pill-primary')");
    await page.until("window.selectionCommentsFixture.snapshot().secondComposerText.length > 0", "window.selectionCommentsFixture.snapshot()");
    const afterPaneB = await snap();
    assert.equal(afterPaneB.composerText, composerABeforeSplit, "pane A composer stays untouched");
    assert.equal(afterPaneB.focusedId, "fixture-composer-b", "pane B composer receives focus");
    assert.ok(afterPaneB.secondComposerText.startsWith("> **") && afterPaneB.secondComposerText.endsWith("\n\n"), afterPaneB.secondComposerText);

    // The same session in both panes: a right-click in the inactive pane still targets its own composer.
    await page.evaluate(`window.selectionCommentsFixture.setSession("session-b");
      document.querySelector('#pane-a .timeline-scroll').scrollTop = 0;`);
    await page.frames();
    const point = await page.value<{ x: number; y: number }>(`(() => {
      const strong = document.querySelector('#pane-a .message-user .markdown-content strong');
      getSelection().selectAllChildren(strong);
      const box = strong.getBoundingClientRect();
      return { x: box.left + box.width / 2, y: box.top + box.height / 2 };
    })()`);
    for (const type of ["mousePressed", "mouseReleased"]) {
      await page.command("Input.dispatchMouseEvent", { type, ...point, button: "right", buttons: type === "mousePressed" ? 2 : 0, clickCount: 1 });
    }
    await page.until("!!document.querySelector('.edit-menu [role=menuitem]')", "document.body.innerText");
    await page.clickOn("[...document.querySelectorAll('.edit-menu [role=menuitem]')].find(item => item.textContent.includes('Quote selection'))");
    const sameSession = await snap();
    assert.equal(sameSession.secondComposerText, afterPaneB.secondComposerText);
    assert.equal(sameSession.composerText, composerABeforeSplit + "> **option A**\n\n");
    assert.equal(sameSession.focusedId, "fixture-composer");

    // 8. Read-only / archived gating: Copy Markdown stays available, Quote button & context-menu entry are hidden.
    await page.evaluate("window.selectionCommentsFixture.setSplit(false); window.selectionCommentsFixture.setActivePane('a'); window.selectionCommentsFixture.setReadOnly(true);");
    await page.frames();
    await page.evaluate(`(() => {
      const scroll = document.querySelector('#pane-a .timeline-scroll');
      scroll.focus();
      const strong = document.querySelector('article[data-row-offset="5"] .markdown-content strong');
      const r = document.createRange(); r.selectNodeContents(strong);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      scroll.dispatchEvent(new KeyboardEvent("keyup", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    })()`);
    await page.until("!!document.querySelector('#pane-a .selection-comment-pill')", "window.selectionCommentsFixture.snapshot()");
    const readOnlySnap = await snap();
    assert.equal(readOnlySnap.pillVisible, true);
    assert.equal(readOnlySnap.pillHasQuote, false, "Quote button hidden on read-only sessions");
    assert.equal(readOnlySnap.pillHasCopy, true, "Copy Markdown stays available on read-only sessions");
    await page.evaluate("document.querySelector('article[data-row-offset=\"5\"] .markdown-content strong').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, button: 2, clientX: 80, clientY: 60 }))");
    await page.until("!!document.querySelector('.edit-menu [role=menuitem]')", "document.body.innerText");
    const readOnlyMenu = await page.value<string[]>("[...document.querySelectorAll('.edit-menu [role=menuitem]')].map(item => item.textContent.trim())");
    assert.ok(!readOnlyMenu.some(text => text.includes("Quote selection")), `unexpected Quote selection in read-only menu: ${readOnlyMenu.join(", ")}`);
    await page.key("Escape");

    // 9. Changing sessions also clears a visible pill.
    await page.evaluate(`document.querySelector('#pane-a .timeline-scroll').dispatchEvent(new KeyboardEvent("keyup", { key: "ArrowRight", shiftKey: true, bubbles: true }))`);
    await page.frames();
    assert.equal((await snap()).pillVisible, true);
    await page.evaluate("window.selectionCommentsFixture.setSession('session-2')");
    assert.equal((await snap()).pillVisible, false);

    // Blocked & inert panes hide the pill and ignore quote commands.
    await page.evaluate("window.selectionCommentsFixture.setReadOnly(false); window.selectionCommentsFixture.setBlocked(true);");
    await page.frames();
    assert.equal((await snap()).pillVisible, false);
    const beforeBlocked = (await snap()).composerText;
    await page.evaluate("window.selectionCommentsFixture.triggerContextMenuQuote('a')");
    await page.frames();
    assert.equal((await snap()).composerText, beforeBlocked);

    await page.evaluate("window.selectionCommentsFixture.setBlocked(false); document.querySelector('#pane-a').inert = true; window.selectionCommentsFixture.triggerContextMenuQuote('a')");
    await page.frames();
    assert.equal((await snap()).composerText, beforeBlocked);

    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
