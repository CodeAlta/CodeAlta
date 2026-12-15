import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

// The attachments window of a session in headless Edge, under the production content security policy and React StrictMode.

const options = { entry: "../sessionAttachments/sessionAttachmentsWindow.mount.tsx", fixture: "sessionAttachmentsFixture", width: 1200, height: 800 } as const;
const titles = `[...document.querySelectorAll('.session-attachment-tile .session-attachment-title')].map(title => title.textContent)`;
const filter = ".session-attachments-toolbar .bp6-segmented-control button";

test("the attachments of a session are shown newest first by day, narrowed, opened and followed to their message", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`[...document.querySelectorAll('.session-attachment-tile[data-kind="image"] img')].filter(image => image.naturalWidth > 0).length === 4`, "the four thumbnails");
    assert.equal(await page.evaluate("sessionAttachmentsFixture.state.lists"), 1, "StrictMode replay does not scan the journal twice");
    assert.deepEqual(await page.evaluate(titles), ["Blender study", "Boss wave", "report.pdf", "Error dialog", "Login page"]);
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-attachments-day').length`), 2, "two days");
    // The thumbnails are small copies, not the images: the largest one is drawn at most 320 pixels wide.
    assert.equal(await page.evaluate(`Math.max(...[...document.querySelectorAll('.session-attachment-tile img')].map(image => image.naturalWidth))`), 320);
    await page.until(`document.querySelector('.session-attachment-tile img').naturalHeight === 320`, "portrait thumbnails are bounded in height");
    assert.equal(await page.evaluate(`document.querySelector('.session-attachment-tile[data-kind="file"] .session-attachment-type').textContent`), "PDF");

    await page.clickText(filter, "Pasted 2");
    await page.until(`document.querySelectorAll('.session-attachment-tile').length === 2`, "the pasted images");
    assert.deepEqual(await page.evaluate(titles), ["Error dialog", "Login page"]);
    await page.clickText(filter, "From tools 2");
    await page.until(`document.querySelectorAll('.session-attachment-tile').length === 2 && document.querySelector('.session-attachment-title').textContent === 'Blender study'`, "the images of tools");
    await page.clickText(filter, "Files 1");
    await page.until(`document.querySelectorAll('.session-attachment-tile').length === 1`, "the files");
    assert.deepEqual(await page.evaluate(titles), ["report.pdf"]);
    await page.clickText(filter, "All 5");
    await page.click(".session-attachments-search input");
    await page.type("screenshot");
    await page.until(`document.querySelectorAll('.session-attachment-tile').length === 1`, "the image of the searched tool");
    assert.deepEqual(await page.evaluate(titles), ["Boss wave"]);
    await page.evaluate(`(() => { const input = document.querySelector('.session-attachments-search input'); input.select(); })()`);
    await page.key("Backspace", 8);
    await page.until(`document.querySelectorAll('.session-attachment-tile').length === 5`, "every attachment again");

    // A file opens its menu: it is shown in the file manager, or its message is gone to.
    await page.click('.session-attachment-tile[data-kind="file"]');
    await page.until(`document.querySelectorAll('.session-tab-popup [role="menuitem"]').length === 2`, "the menu of the file");
    assert.deepEqual(await page.evaluate(`[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].map(item => item.textContent.trim())`), ["Go to message", "Reveal in Finder"]);
    await page.clickText('.session-tab-popup [role="menuitem"]', "Reveal in Finder");
    await page.until(`sessionAttachmentsFixture.state.files.length === 1`, "the file shown");
    assert.deepEqual(await page.evaluate(`sessionAttachmentsFixture.state.files`), ["100/0"]);
    assert.equal(await page.evaluate(`!!document.querySelector('dialog.session-attachments-dialog[open]')`), true, "the window stays open");

    // Ctrl with + makes the tiles larger, and their small copies sharper; the size is kept for the next window.
    const tileWidth = `Math.round(document.querySelector('.session-attachment-tile').getBoundingClientRect().width)`;
    const before = await page.evaluate<number>(tileWidth);
    const ctrl = async (key: string, code: string, keyCode: number) => {
      await page.command("Input.dispatchKeyEvent", { type: "keyDown", key, code, windowsVirtualKeyCode: keyCode, modifiers: 2 });
      await page.command("Input.dispatchKeyEvent", { type: "keyUp", key, code, windowsVirtualKeyCode: keyCode, modifiers: 2 });
    };
    await ctrl("=", "Equal", 187);
    await ctrl("=", "Equal", 187);
    await page.until(`localStorage.getItem('codealta.desktop.session-attachments.tile-size.v1') === '200'`, "the larger size kept");
    assert.ok(await page.evaluate<number>(tileWidth) > before, "the tiles are wider");
    await page.until(`Math.max(...[...document.querySelectorAll('.session-attachment-tile img')].map(image => image.naturalWidth)) === 400`, "sharper small copies");
    assert.equal(await page.evaluate(`document.querySelector('.session-attachments-size [role="slider"]').getAttribute('aria-valuenow')`), "200");
    await ctrl("0", "Digit0", 48);
    await page.until(`localStorage.getItem('codealta.desktop.session-attachments.tile-size.v1') === '160'`, "the first size again");
    assert.equal(await page.evaluate(`(() => { const room = document.querySelector('.session-attachments-slider');
      return room.querySelector('.bp6-slider').offsetWidth <= room.clientWidth; })()`), true, "the track fits the measured slider");
    // A press on the track sets the size where it is, not at one end of the track.
    const { x, y } = await page.evaluate<{ x: number; y: number }>(`(() => { const track = document.querySelector('.session-attachments-slider .bp6-slider').getBoundingClientRect();
      return { x: track.left + track.width * 0.75, y: track.top + track.height / 2 }; })()`);
    await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
    await page.command("Input.dispatchMouseEvent", { type: "mousePressed", x, y, button: "left", buttons: 1, clickCount: 1 });
    await page.command("Input.dispatchMouseEvent", { type: "mouseReleased", x, y, button: "left", buttons: 0, clickCount: 1 });
    await page.until(`['280', '300'].includes(localStorage.getItem('codealta.desktop.session-attachments.tile-size.v1'))`, "the size under the pointer");
    await ctrl("0", "Digit0", 48);
    await page.until(`localStorage.getItem('codealta.desktop.session-attachments.tile-size.v1') === '160'`, "the first size once more");

    // An image opens the viewer, which goes on to the images of other messages and passes the file.
    await page.click('.session-attachment-tile[data-kind="image"]', 1);
    await page.until(`document.querySelector('dialog.timeline-image-dialog[open] .timeline-image-view img')`, "the viewer");
    assert.equal(await page.evaluate(`document.querySelector('.timeline-image-position').textContent`), "2 / 4");
    await page.key("ArrowRight", 39);
    await page.until(`document.querySelector('.timeline-image-position').textContent === '3 / 4'`, "the next image");
    assert.equal(await page.evaluate(`document.querySelector('dialog.timeline-image-dialog').getAttribute('aria-label')`), "Error dialog");
    assert.equal(await page.evaluate(`document.querySelector('.timeline-image-view img').naturalWidth`), 300, "the viewer shows the image itself");

    await page.key("Escape", 27);
    await page.until(`!document.querySelector('.timeline-image-dialog') && document.activeElement?.dataset.imageAt === "2"`, "focus on the image just viewed");
    await page.key("Enter", 13, "\r");
    assert.equal(await page.evaluate(`!!document.querySelector('.timeline-image-dialog[open] .timeline-image-reveal')`), true, "the viewer stays open after Enter is released");

    // Go to message closes both windows and names the record of the image.
    await page.click(".timeline-image-reveal");
    await page.until(`sessionAttachmentsFixture.state.revealed.length === 1`, "the way to the message");
    assert.deepEqual(await page.evaluate(`sessionAttachmentsFixture.state.revealed`), ["100"]);
    await page.until(`!document.querySelector('dialog[open]')`, "both windows closed");
    assert.equal(await page.evaluate(`sessionAttachmentsFixture.state.closed`), 1);
  }, options);
});
