import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage, shift } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;
const entry = new URL("./selectionComments.mount.tsx", import.meta.url);

test("end-to-end selection comment flow: drag pill, copy markdown, anchored editor, highlights, edit/jump/wake, session isolation, and prompt send", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  const page = await openReviewPage(entry, "!!window.selectionCommentsFixture");
  try {
    type Snap = {
      sessionId: string;
      composed: string;
      commentCount: number;
      pillVisible: boolean;
      popoverVisible: boolean;
      stripVisible: boolean;
      sendDisabled: boolean;
      savedHighlightCount: number;
      draftHighlightCount: number;
      windowEscapes: number;
      copied: string[];
      sent: string[];
      wakeRequests: string[];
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

    // 3. Clicking Comment opens anchored inline editor, clears native selection, and shows draft highlight.
    await page.clickOn("document.querySelector('.selection-comment-pill-primary')");
    await page.until("!!document.querySelector('.selection-comment-popover textarea')", "window.selectionCommentsFixture.snapshot()");
    const editorOpen = await snap();
    assert.equal(editorOpen.pillVisible, false);
    assert.equal(editorOpen.popoverVisible, true);
    assert.equal(editorOpen.draftHighlightCount, 1, "draft highlight marks the selected passage while typing");
    assert.equal(await page.evaluate("window.getSelection()?.isCollapsed"), true, "native selection is cleared");

    // 4. Escape cancels the editor WITHOUT bubbling to window Escape listeners.
    const escapesBefore = editorOpen.windowEscapes;
    await page.evaluate(`for (const key of ["Enter", "Escape"]) document.activeElement.dispatchEvent(new KeyboardEvent("keydown", { key, isComposing: true, bubbles: true }))`);
    assert.equal((await snap()).popoverVisible, true);
    await page.key("Escape");
    await page.until("!document.querySelector('.selection-comment-popover')", "window.selectionCommentsFixture.snapshot()");
    const afterEsc = await snap();
    assert.equal(afterEsc.windowEscapes, escapesBefore, "Escape in comment editor must not bubble to window");
    assert.equal(afterEsc.commentCount, 0);
    assert.equal(afterEsc.draftHighlightCount, 0);

    // 5. Open editor via context-menu command event, type a multiline comment with Shift+Enter, and save with Enter.
    await page.evaluate(`(() => {
      const p = document.querySelectorAll('article[data-row-offset="10"] .markdown-content > p')[0];
      const r = document.createRange(); r.selectNodeContents(p.querySelector("strong"));
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      window.selectionCommentsFixture.triggerContextMenuComment();
    })()`);
    await page.until("!!document.querySelector('.selection-comment-popover textarea')", "window.selectionCommentsFixture.snapshot()");
    await page.type("Only on generator side");
    // Shift+Enter must NOT submit the editor.
    await page.key("Enter", shift);
    await page.frames();
    assert.equal((await snap()).popoverVisible, true, "Shift+Enter keeps editor open for multiline input");
    await page.type("\nsecond line");
    await page.key("Enter");
    await page.until("window.selectionCommentsFixture.snapshot().commentCount === 1", "window.selectionCommentsFixture.snapshot()");

    const afterFirst = await snap();
    assert.equal(afterFirst.popoverVisible, false);
    assert.equal(afterFirst.stripVisible, true);
    assert.equal(afterFirst.sendDisabled, false, "Send is enabled with pending comments even when composer text is empty");
    assert.equal(afterFirst.savedHighlightCount, 1, "CSS Custom Highlight marks the saved comment");
    assert.equal(afterFirst.composed, "> **both sides**\n\nOnly on generator side\nsecond line");

    // 6. Add a second comment on the user message, and verify click-outside auto-saves non-empty body.
    await page.evaluate(`(() => {
      const strong = document.querySelector('article[data-row-offset="5"] .markdown-content strong');
      const r = document.createRange(); r.selectNodeContents(strong);
      const s = window.getSelection(); s.removeAllRanges(); s.addRange(r);
      window.selectionCommentsFixture.triggerContextMenuComment();
    })()`);
    await page.until("!!document.querySelector('.selection-comment-popover textarea')", "window.selectionCommentsFixture.snapshot()");
    await page.type("Focus on option A first");
    // Click outside on the composer area to trigger auto-save.
    await page.clickOn("document.querySelector('#fixture-composer')");
    await page.until("window.selectionCommentsFixture.snapshot().commentCount === 2", "window.selectionCommentsFixture.snapshot()");
    assert.equal((await snap()).savedHighlightCount, 2);

    await page.frames();
    assert.equal(await page.evaluate("document.activeElement.id"), "fixture-composer", "outside click keeps its own focus");

    // 7. Re-rendering Markdown preserves both CSS Custom Highlights cleanly.
    await page.evaluate("window.selectionCommentsFixture.rerenderMarkdown()");
    await page.frames();
    assert.equal((await snap()).savedHighlightCount, 2, "highlights survive Markdown re-render");

    // 8. Edit the first comment inline in the strip.
    await page.clickOn("document.querySelectorAll('.selection-comment-strip-row')[0].querySelector('button[aria-label=\"Edit comment\"]')");
    await page.until("!!document.querySelector('.selection-comment-strip-edit textarea')", "window.selectionCommentsFixture.snapshot()");
    await page.evaluate(`(() => {
      const ta = document.querySelector('.selection-comment-strip-edit textarea');
      ta.select();
    })()`);
    await page.type("Generator side only (edited)");
    await page.key("Enter");
    await page.until("!document.querySelector('.selection-comment-strip-edit')", "window.selectionCommentsFixture.snapshot()");
    assert.ok((await snap()).composed.includes("Generator side only (edited)"));

    assert.equal(await page.evaluate("document.activeElement.getAttribute('aria-label')"), "Edit comment");
    await page.command("Input.dispatchKeyEvent", { type: "keyDown", key: "Enter", code: "Enter", text: "\r", windowsVirtualKeyCode: 13 });
    await page.command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    await page.until("!!document.querySelector('.selection-comment-strip-edit textarea')", "window.selectionCommentsFixture.snapshot()");
    await page.type(" do not save");
    for (const type of ["rawKeyDown", "keyUp"]) await page.command("Input.dispatchKeyEvent", { type, key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    assert.equal(await page.evaluate("document.activeElement.textContent"), "Cancel");
    await page.key("Enter");
    await page.frames();
    assert.ok(!(await snap()).composed.includes("do not save"), "Enter on Cancel cancels");

    // 9. Jump to a comment whose row is rested wakes the row via codealta:wake-rows.
    await page.evaluate('window.selectionCommentsFixture.setRestedOffset("5")');
    await page.frames();
    await page.clickOn("document.querySelectorAll('.selection-comment-strip-row')[1].querySelector('button[aria-label=\"Jump to the text\"]')");
    await page.until('window.selectionCommentsFixture.snapshot().wakeRequests.length >= 1 && !!document.querySelector(\'article[data-row-offset="5"]\')', "window.selectionCommentsFixture.snapshot()");

    // 10. Session switching isolates comments and clears highlights for empty sessions.
    await page.evaluate('window.selectionCommentsFixture.setSession("session-2")');
    await page.frames();
    const s2 = await snap();
    assert.equal(s2.commentCount, 0);
    assert.equal(s2.stripVisible, false);
    assert.equal(s2.savedHighlightCount, 0);

    await page.evaluate('window.selectionCommentsFixture.setSession("session-1")');
    await page.frames();
    assert.equal((await snap()).commentCount, 2);
    assert.equal((await snap()).savedHighlightCount, 2);

    // 11. Over 32,768 characters disables Send and displays warning alert.
    await page.evaluate(`window.selectionCommentsFixture.setComposerText("x".repeat(32750))`);
    await page.until("!!document.querySelector('.selection-comment-strip-error')", "window.selectionCommentsFixture.snapshot()");
    assert.equal((await snap()).sendDisabled, true, "Send is disabled above 32768 chars");

    // 12. Sending with normal composer text emits formatted prompt and clears pending comments + highlights.
    await page.evaluate(`window.selectionCommentsFixture.setComposerText("Please revise accordingly.")`);
    await page.until("!document.querySelector('.selection-comment-strip-error') && !document.querySelector('#fixture-send').disabled", "window.selectionCommentsFixture.snapshot()");
    await page.clickOn("document.querySelector('#fixture-send')");
    await page.until("window.selectionCommentsFixture.snapshot().sent.length === 1", "window.selectionCommentsFixture.snapshot()");

    const afterSend = await snap();
    assert.equal(afterSend.commentCount, 0, "comments cleared after send");
    assert.equal(afterSend.stripVisible, false);
    assert.equal(afterSend.savedHighlightCount, 0);
    assert.equal(
      afterSend.sent[0],
      [
        "> **both sides**",
        "",
        "Generator side only (edited)",
        "",
        "From my earlier message:",
        "",
        "> **option A**",
        "",
        "Focus on option A first",
        "",
        "---",
        "",
        "Please revise accordingly.",
      ].join("\n"),
    );

    // Keyboard selection, a real EditMenu entry, and an editor that grows as the pane shrinks.
    await page.evaluate(`(() => {
      const scroll = document.querySelector('.timeline-scroll');
      scroll.scrollTop = 0;
      scroll.focus();
      const p = document.querySelector('.message-user .markdown-content p');
      getSelection().setBaseAndExtent(p.firstChild, 0, p.firstChild, 3);
      scroll.dispatchEvent(new KeyboardEvent("keyup", { key: "ArrowRight", shiftKey: true, bubbles: true }));
    })()`);
    await page.until("!!document.querySelector('.selection-comment-pill')", "window.selectionCommentsFixture.snapshot()");
    assert.equal(await page.evaluate("document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))"), true);
    await page.frames();
    assert.equal((await snap()).pillVisible, false);
    await page.evaluate("document.querySelector('.message-user .markdown-content p').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, button: 2, clientX: 80, clientY: 60 }))");
    await page.until("!!document.querySelector('.edit-menu [role=menuitem]')", "document.body.innerText");
    await page.clickOn("[...document.querySelectorAll('.edit-menu [role=menuitem]')].find(item => item.textContent.includes('Comment on selection'))");
    await page.until("!!document.querySelector('.selection-comment-popover textarea')", "window.selectionCommentsFixture.snapshot()");
    await page.type("line\n".repeat(12));
    await page.evaluate("Object.assign(document.querySelector('.session-workspace').style, { width: '300px', height: '300px' })");
    await page.frames();
    assert.equal(await page.evaluate(`(() => {
      const area = document.querySelector('.session-timeline-area').getBoundingClientRect();
      const box = document.querySelector('.selection-comment-popover').getBoundingClientRect();
      return box.right <= area.right && box.bottom <= area.bottom;
    })()`), true);
    await page.evaluate("window.selectionCommentsFixture.setSession('other')");
    await page.frames();
    assert.equal((await snap()).popoverVisible, false);
    // A drag starting in a visible, unfocused split activates it on the very same pointerdown.
    await page.evaluate(`(() => {
      Object.assign(document.querySelector('.session-workspace').style, { width: '100vw', height: '100vh' });
      window.selectionCommentsFixture.setActive(false);
      document.querySelector('.timeline-scroll').scrollTop = 0;
    })()`);
    await page.frames();
    const word = await page.value<{ x: number; y: number }>(`(() => {
      const r = document.createRange();
      r.selectNodeContents(document.querySelector('.message-user .markdown-content strong'));
      const b = r.getBoundingClientRect();
      return { x: b.left + 10, y: b.top + b.height / 2 };
    })()`);
    for (const type of ["mousePressed", "mouseReleased"]) {
      await page.command("Input.dispatchMouseEvent", { type, ...word, button: "left", clickCount: 2 });
    }
    await page.frames();
    assert.equal((await snap()).pillVisible, true, "double-click in an unfocused split");
    await page.evaluate("window.selectionCommentsFixture.setBlocked(true)");
    assert.equal((await snap()).pillVisible, false);
    await page.evaluate("window.selectionCommentsFixture.triggerContextMenuComment()");
    await page.frames();
    assert.equal((await snap()).popoverVisible, false);
    await page.evaluate("window.selectionCommentsFixture.setBlocked(false); document.querySelector('.session-workspace').inert = true; window.selectionCommentsFixture.triggerContextMenuComment()");
    await page.frames();
    assert.equal((await snap()).popoverVisible, false);
    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
