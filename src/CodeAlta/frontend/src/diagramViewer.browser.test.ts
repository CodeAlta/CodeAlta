import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas, type Page } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

// The expanded diagram viewer in headless Edge, under the production content security policy and React StrictMode.

const options = {
  entry: "../diagramViewer.mount.tsx",
  fixture: "diagramViewerFixture",
  styles: ["../editor/editor.css"],
  width: 800,
  height: 600,
} as const;

type Geometry = {
  body: { left: number; top: number; right: number; bottom: number; width: number; height: number };
  viewer: { width: number; height: number };
  imageBox: { left: number; top: number; right: number; bottom: number; width: number; height: number };
  tools: { left: number; top: number; right: number; bottom: number; width: number; height: number };
  view: { clientWidth: number; clientHeight: number; scrollWidth: number; scrollHeight: number; scrollLeft: number; scrollTop: number };
  zoomText: string;
  fit: string;
  toolsHit: boolean;
  zoomInHit: boolean;
};

async function measure(page: Page): Promise<Geometry> {
  return page.evaluate<Geometry>(`(() => {
    const dialog = document.querySelector('dialog.diagram-viewer-dialog[open]');
    const bodyEl = dialog.querySelector('.app-window-body');
    const viewerEl = dialog.querySelector('.diagram-viewer');
    const imageBoxEl = dialog.querySelector('.editor-image');
    const viewEl = dialog.querySelector('.editor-image-view');
    const toolsEl = dialog.querySelector('.editor-image-tools');
    const zoomIn = toolsEl.querySelector('button[aria-label="Zoom in"]');
    const rect = el => { const r = el.getBoundingClientRect(); return { left: r.left, top: r.top, right: r.right, bottom: r.bottom, width: r.width, height: r.height }; };
    const tools = rect(toolsEl);
    const zoomInRect = zoomIn.getBoundingClientRect();
    const hitTools = document.elementFromPoint(tools.left + tools.width / 2, tools.top + tools.height / 2);
    const hitZoomIn = document.elementFromPoint(zoomInRect.left + zoomInRect.width / 2, zoomInRect.top + zoomInRect.height / 2);
    return {
      body: rect(bodyEl),
      viewer: { width: viewerEl.getBoundingClientRect().width, height: viewerEl.getBoundingClientRect().height },
      imageBox: rect(imageBoxEl),
      tools,
      view: {
        clientWidth: viewEl.clientWidth,
        clientHeight: viewEl.clientHeight,
        scrollWidth: viewEl.scrollWidth,
        scrollHeight: viewEl.scrollHeight,
        scrollLeft: viewEl.scrollLeft,
        scrollTop: viewEl.scrollTop,
      },
      zoomText: toolsEl.querySelector('.editor-image-zoom').textContent.trim(),
      fit: imageBoxEl.dataset.fit,
      toolsHit: !!hitTools && toolsEl.contains(hitTools),
      zoomInHit: !!hitZoomIn && (hitZoomIn === zoomIn || zoomIn.contains(hitZoomIn)),
    };
  })()`);
}

function assertToolbarVisible(geometry: Geometry, label: string) {
  assert.ok(Math.abs(geometry.viewer.height - geometry.body.height) <= 1,
    `${label}: viewer height (${geometry.viewer.height}) must match body height (${geometry.body.height})`);
  assert.ok(geometry.tools.left >= geometry.imageBox.left - 1 && geometry.tools.right <= geometry.imageBox.right + 1,
    `${label}: zoom toolbar must stay horizontally inside the image pane (${JSON.stringify(geometry.tools)} vs ${JSON.stringify(geometry.imageBox)})`);
  assert.ok(geometry.tools.top >= geometry.body.top - 1 && geometry.tools.bottom <= geometry.body.bottom + 1,
    `${label}: zoom toolbar must stay vertically inside the window body (${JSON.stringify(geometry.tools)} vs ${JSON.stringify(geometry.body)})`);
  assert.equal(geometry.toolsHit, true, `${label}: zoom toolbar must be hit-testable`);
  assert.equal(geometry.zoomInHit, true, `${label}: zoom-in button must be hit-testable`);
}

test("diagram viewer keeps zoom controls visible and supports scroll and drag-to-pan across zoom levels", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`document.querySelector('dialog.diagram-viewer-dialog[open] .editor-image-view img')?.naturalWidth === 400`, "the diagram picture");

    // 1. Fit zoom: toolbar stays inside the window body, and toggling source updates the fitted zoom percentage.
    const fitted = await measure(page);
    assert.equal(fitted.fit, "true");
    assertToolbarVisible(fitted, "fit");
    const fitZoomWithoutSource = Number.parseInt(fitted.zoomText, 10);
    await page.click("dialog.diagram-viewer-dialog .diagram-viewer-source-toggle");
    await page.until(`Number.parseInt(document.querySelector('dialog.diagram-viewer-dialog .editor-image-zoom').textContent, 10) < ${fitZoomWithoutSource}`,
      "fit zoom updates when opening source pane");
    await page.click("dialog.diagram-viewer-dialog .diagram-viewer-source-toggle");
    await page.until(`!document.querySelector('dialog.diagram-viewer-dialog .diagram-viewer-source') && Number.parseInt(document.querySelector('dialog.diagram-viewer-dialog .editor-image-zoom').textContent, 10) === ${fitZoomWithoutSource}`,
      "fit zoom restores when closing source pane");

    // 2. Step deterministically from 100% through 150%, 200%, 300%, 400%, and 600% using the zoom toolbar buttons.
    await page.click("dialog.diagram-viewer-dialog .editor-image-zoom");
    await page.until(`document.querySelector('dialog.diagram-viewer-dialog .editor-image-zoom').textContent.trim() === '100%'`, "100% zoom");

    for (const expected of ["150%", "200%", "300%", "400%", "600%"]) {
      await page.click('dialog.diagram-viewer-dialog .editor-image-tools button[aria-label="Zoom in"]');
      await page.until(`document.querySelector('dialog.diagram-viewer-dialog .editor-image-zoom').textContent.trim() === '${expected}'`, `${expected} zoom`);
      const state = await measure(page);
      assert.equal(state.fit, "false", `${expected}: fit is cleared`);
      assertToolbarVisible(state, expected);
      if (expected === "200%" || expected === "300%" || expected === "600%") {
        assert.ok(state.view.scrollHeight > state.view.clientHeight, `${expected}: overflows vertically (${state.view.scrollHeight} > ${state.view.clientHeight})`);
        assert.ok(state.view.scrollWidth > state.view.clientWidth, `${expected}: overflows horizontally (${state.view.scrollWidth} > ${state.view.clientWidth})`);
      }
    }

    // 3. Programmatic vertical and horizontal scrolling reaches the bottom-right of the zoomed diagram clear of the toolbar.
    const scrolled = await page.evaluate<{
      scrollLeft: number; scrollTop: number; maxLeft: number; maxTop: number;
      imgBottom: number; toolsTop: number; imgRight: number; viewRight: number; bottomRightHitsImage: boolean;
    }>(`(() => {
      const view = document.querySelector('dialog.diagram-viewer-dialog .editor-image-view');
      const img = view.querySelector('img');
      const tools = document.querySelector('dialog.diagram-viewer-dialog .editor-image-tools');
      view.scrollLeft = view.scrollWidth;
      view.scrollTop = view.scrollHeight;
      const v = view.getBoundingClientRect(), i = img.getBoundingClientRect(), t = tools.getBoundingClientRect();
      const hit = document.elementFromPoint(i.right - 8, i.bottom - 8);
      return {
        scrollLeft: view.scrollLeft,
        scrollTop: view.scrollTop,
        maxLeft: view.scrollWidth - view.clientWidth,
        maxTop: view.scrollHeight - view.clientHeight,
        imgBottom: i.bottom,
        toolsTop: t.top,
        imgRight: i.right,
        viewRight: v.right,
        bottomRightHitsImage: hit === img,
      };
    })()`);
    assert.ok(scrolled.maxTop > 500 && Math.abs(scrolled.scrollTop - scrolled.maxTop) <= 2, `reaches vertical bottom: ${JSON.stringify(scrolled)}`);
    assert.ok(scrolled.maxLeft > 500 && Math.abs(scrolled.scrollLeft - scrolled.maxLeft) <= 2, `reaches horizontal end: ${JSON.stringify(scrolled)}`);
    assert.ok(scrolled.imgBottom <= scrolled.toolsTop + 1, `bottom of image scrolls clear above zoom toolbar: ${JSON.stringify(scrolled)}`);
    assert.ok(scrolled.imgRight <= scrolled.viewRight + 2, `right of image is reachable: ${JSON.stringify(scrolled)}`);
    assert.equal(scrolled.bottomRightHitsImage, true, `bottom-right corner of zoomed image is not obscured by toolbar: ${JSON.stringify(scrolled)}`);
    assertToolbarVisible(await measure(page), "600% scrolled to bottom-right");

    // 4. Drag-to-pan moves both horizontally and vertically while keeping the toolbar visible.
    const start = await page.evaluate<{ x: number; y: number }>(`(() => {
      const view = document.querySelector('dialog.diagram-viewer-dialog .editor-image-view');
      view.scrollLeft = 0;
      view.scrollTop = 0;
      const box = view.getBoundingClientRect();
      return { x: Math.round(box.left + box.width / 2), y: Math.round(box.top + box.height / 2) };
    })()`);
    await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: start.x, y: start.y });
    await page.command("Input.dispatchMouseEvent", { type: "mousePressed", x: start.x, y: start.y, button: "left", buttons: 1, clickCount: 1 });
    await page.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: start.x - 120, y: start.y - 140, button: "left", buttons: 1 });
    await page.command("Input.dispatchMouseEvent", { type: "mouseReleased", x: start.x - 120, y: start.y - 140, button: "left", buttons: 0, clickCount: 1 });
    const panned = await page.evaluate<{ scrollLeft: number; scrollTop: number; dragging: boolean }>(`(() => {
      const view = document.querySelector('dialog.diagram-viewer-dialog .editor-image-view');
      return { scrollLeft: view.scrollLeft, scrollTop: view.scrollTop, dragging: view.hasAttribute('data-dragging') };
    })()`);
    assert.ok(panned.scrollLeft >= 100, `drag pans horizontally: ${JSON.stringify(panned)}`);
    assert.ok(panned.scrollTop >= 120, `drag pans vertically: ${JSON.stringify(panned)}`);
    assert.equal(panned.dragging, false, "drag state clears on pointer up");
    assertToolbarVisible(await measure(page), "600% after drag-to-pan");

    // 5. Opening and closing the side-by-side source pane at 600% zoom keeps toolbar inside the image pane and source scrollable.
    await page.click("dialog.diagram-viewer-dialog .diagram-viewer-source-toggle");
    await page.until(`!!document.querySelector('dialog.diagram-viewer-dialog .diagram-viewer-source pre')`, "the source pane");
    const withSource = await measure(page);
    assertToolbarVisible(withSource, "600% with source");
    const sourcePane = await page.evaluate<{ scrollHeight: number; clientHeight: number; left: number; imageRight: number }>(`(() => {
      const pre = document.querySelector('dialog.diagram-viewer-dialog .diagram-viewer-source pre');
      const imgPane = document.querySelector('dialog.diagram-viewer-dialog .editor-image');
      return {
        scrollHeight: pre.scrollHeight,
        clientHeight: pre.clientHeight,
        left: pre.parentElement.getBoundingClientRect().left,
        imageRight: imgPane.getBoundingClientRect().right,
      };
    })()`);
    assert.ok(sourcePane.scrollHeight > sourcePane.clientHeight, `source pane scrolls vertically: ${JSON.stringify(sourcePane)}`);
    assert.ok(withSource.tools.right <= sourcePane.left + 1, `zoom toolbar does not overlap source pane`);

    // 6. Switching from dark to light theme and shrinking the viewport keeps the toolbar visible and scrolling intact.
    const darkBg = await page.evaluate<string>(`getComputedStyle(document.querySelector('dialog.diagram-viewer-dialog .editor-image-view')).backgroundColor`);
    await page.evaluate(`document.documentElement.dataset.theme = 'light'; document.documentElement.classList.remove('bp6-dark'); document.body.classList.remove('bp6-dark')`);
    await page.resize(500, 380);
    await page.evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`);
    const lightBg = await page.evaluate<string>(`getComputedStyle(document.querySelector('dialog.diagram-viewer-dialog .editor-image-view')).backgroundColor`);
    assert.notEqual(lightBg, darkBg, `viewer background updates on dark-to-light theme switch (${darkBg} -> ${lightBg})`);
    const compact = await measure(page);
    assertToolbarVisible(compact, "600% light small viewport with source");
    assert.ok(compact.view.scrollHeight > compact.view.clientHeight && compact.view.scrollWidth > compact.view.clientWidth,
      `small viewport remains scrollable in both axes: ${JSON.stringify(compact.view)}`);

    // Close source pane again on the small viewport and verify layout recovers cleanly.
    await page.click("dialog.diagram-viewer-dialog .diagram-viewer-source-toggle");
    await page.until(`!document.querySelector('dialog.diagram-viewer-dialog .diagram-viewer-source')`, "source pane closed");
    assertToolbarVisible(await measure(page), "600% light small viewport without source");

    // 7. Zoom out and Fit buttons remain clickable and restore fit mode.
    await page.click('dialog.diagram-viewer-dialog .editor-image-tools button[aria-label="Zoom out"]');
    await page.until(`document.querySelector('dialog.diagram-viewer-dialog .editor-image-zoom').textContent.trim() === '400%'`, "zoom out to 400%");
    await page.click('dialog.diagram-viewer-dialog .editor-image-tools button[aria-label="Fit to the pane"]');
    await page.until(`document.querySelector('dialog.diagram-viewer-dialog .editor-image').dataset.fit === 'true'`, "fit restored");
    assertToolbarVisible(await measure(page), "fit restored");
  }, options);
});
