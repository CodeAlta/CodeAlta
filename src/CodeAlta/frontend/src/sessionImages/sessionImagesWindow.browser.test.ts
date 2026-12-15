import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

// The images window of a session in headless Edge, under the production content security policy and React StrictMode.

const options = { entry: "../sessionImages/sessionImagesWindow.mount.tsx", fixture: "sessionImagesFixture", width: 1200, height: 800 } as const;
const titles = `[...document.querySelectorAll('.session-image-tile .session-image-title')].map(title => title.textContent)`;

test("the images of a session are shown newest first by day, narrowed, opened and followed to their message", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelectorAll('.session-image-tile img').length === 4`, "the four thumbnails");
    assert.deepEqual(await page.evaluate(titles), ["Blender study", "Boss wave", "Error dialog", "Login page"]);
    assert.equal(await page.evaluate(`document.querySelectorAll('.session-images-day').length`), 2, "two days");
    // The thumbnails are small copies, not the images: the largest one is drawn at most 320 pixels wide.
    assert.equal(await page.evaluate(`Math.max(...[...document.querySelectorAll('.session-image-tile img')].map(image => image.naturalWidth))`), 320);

    await page.clickText(".session-images-toolbar .bp6-segmented-control button", "Pasted 2");
    await page.until(`document.querySelectorAll('.session-image-tile').length === 2`, "the pasted images");
    assert.deepEqual(await page.evaluate(titles), ["Error dialog", "Login page"]);
    await page.clickText(".session-images-toolbar .bp6-segmented-control button", "From tools 2");
    await page.until(`document.querySelectorAll('.session-image-tile').length === 2 && document.querySelector('.session-image-title').textContent === 'Blender study'`, "the images of tools");
    await page.clickText(".session-images-toolbar .bp6-segmented-control button", "All 4");
    await page.click(".session-images-search input");
    await page.type("screenshot");
    await page.until(`document.querySelectorAll('.session-image-tile').length === 1`, "the image of the searched tool");
    assert.deepEqual(await page.evaluate(titles), ["Boss wave"]);
    await page.evaluate(`(() => { const input = document.querySelector('.session-images-search input'); input.select(); })()`);
    await page.key("Backspace", 8);
    await page.until(`document.querySelectorAll('.session-image-tile').length === 4`, "every image again");

    // An image opens the viewer, which goes on to the images of other messages.
    await page.click(".session-image-tile", 1);
    await page.until(`document.querySelector('dialog.timeline-image-dialog[open] .timeline-image-view img')`, "the viewer");
    assert.equal(await page.evaluate(`document.querySelector('.timeline-image-position').textContent`), "2 / 4");
    await page.key("ArrowRight", 39);
    await page.until(`document.querySelector('.timeline-image-position').textContent === '3 / 4'`, "the next image");
    assert.equal(await page.evaluate(`document.querySelector('dialog.timeline-image-dialog').getAttribute('aria-label')`), "Error dialog");
    assert.equal(await page.evaluate(`document.querySelector('.timeline-image-view img').naturalWidth`), 300, "the viewer shows the image itself");

    // Go to message closes both windows and names the record of the image.
    await page.click(".timeline-image-reveal");
    await page.until(`sessionImagesFixture.state.revealed.length === 1`, "the way to the message");
    assert.deepEqual(await page.evaluate(`sessionImagesFixture.state.revealed`), ["100"]);
    await page.until(`!document.querySelector('dialog[open]')`, "both windows closed");
    assert.equal(await page.evaluate(`sessionImagesFixture.state.closed`), 1);
  }, options);
});
