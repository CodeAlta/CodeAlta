import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const mount = new URL("./artifactBanner.mount.tsx", import.meta.url);

test("artifact banner auto-capture gating and manual refresh", { skip: !browserExecutable, timeout: testLimit(120_000) }, async t => {
  const page = await openReviewPage(mount, `!!document.querySelector(".artifact-tab")`);
  const clickRefresh = async () => {
    await page.until(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Refresh preview banner"))`);
    await page.evaluate(`[...document.querySelectorAll(".bp6-menu-item")].find(el => el.textContent.includes("Refresh preview banner")).click()`);
  };
  const deferTabRefresh = async () => {
    await page.evaluate(`window.bannerFixture.deferRefresh = true; document.querySelector('.artifact-bar [aria-label="More actions"]').click()`);
    await clickRefresh();
    await page.until(`!!window.bannerFixture.resolveDeferredRefresh && !document.querySelector(".bp6-menu")`);
  };
  try {
    await t.test("skips auto-capture when a banner already exists, skips when an overlay is open, and supports manual refresh with fallback", async () => {
      // 1. Existing valid banner (`hasBanner: true`) must NOT trigger automatic captureBanner.
      await page.evaluate(`(() => {
        window.bannerFixture.captureCalls = [];
        window.bannerFixture.bridgeLoaded = 0;
        window.bannerFixture.remount({ mode: "tab", hasBanner: true, hasCustomBanner: false });
      })()`);
      await page.until(`window.bannerFixture.bridgeLoaded >= 1`);
      await new Promise(resolve => setTimeout(resolve, 1600)); // not a limit
      assert.equal(await page.value<number>(`window.bannerFixture.captureCalls.length`), 0, "Existing valid banner must not be auto-overwritten");

      // 2. Manual Refresh preview banner from the More actions menu calls off-screen refreshBanner and invalidates preview.
      await page.evaluate(`document.querySelector('.artifact-bar [aria-label="More actions"]').click()`);
      await clickRefresh();
      await page.until(`window.bannerFixture.refreshCalls.length === 1 && document.querySelector(".artifact-strip")?.textContent.includes("Preview banner refreshed")`);
      assert.deepEqual(await page.value<string[]>(`window.bannerFixture.refreshCalls`), ["/code/contoso/artifacts/deck"]);
      assert.deepEqual(await page.value<string[]>(`window.bannerFixture.invalidated`), ["/code/contoso/artifacts/deck"]);

      // 3. When headless Chromium is unavailable, Refresh preview banner falls back to forced live capture (`force: true`).
      await page.evaluate(`(() => {
        window.bannerFixture.captureCalls = [];
        window.bannerFixture.refreshCalls = [];
        window.bannerFixture.bridgeLoaded = 0;
        window.bannerFixture.remount({ mode: "tab", hasBanner: true, refreshStatus: "chromium_unavailable" });
      })()`);
      await page.until(`window.bannerFixture.bridgeLoaded >= 1`);
      await page.until(`!document.querySelector(".bp6-menu")`);
      await page.evaluate(`document.querySelector('.artifact-bar [aria-label="More actions"]').click()`);
      await clickRefresh();
      await page.until(`window.bannerFixture.captureCalls.length === 1`);
      assert.deepEqual(await page.value<unknown[]>(`window.bannerFixture.captureCalls`), [{ force: true }]);

      // A late fallback must not capture another overlay that opened during the headless attempt.
      await page.until(`!document.querySelector(".bp6-menu")`);
      await deferTabRefresh();
      await page.evaluate(`(() => {
        const overlay = document.createElement("div");
        overlay.id = "test-overlay";
        overlay.className = "bp6-overlay-open";
        document.body.append(overlay);
        window.bannerFixture.deferRefresh = false;
        window.bannerFixture.resolveDeferredRefresh("chromium_unavailable");
      })()`);
      await page.until(`!!document.querySelector(".artifact-strip")`);
      assert.equal(await page.value<number>(`window.bannerFixture.captureCalls.length`), 1);
      await page.evaluate(`document.getElementById("test-overlay").remove()`);

      // Switching away while Chromium starts must not capture the newly visible tab.
      await deferTabRefresh();
      await page.evaluate(`window.bannerFixture.setVisible(false)`);
      await page.evaluate(`new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`);
      await page.evaluate(`window.bannerFixture.resolveDeferredRefresh("chromium_unavailable")`);
      assert.equal(await page.value<number>(`window.bannerFixture.captureCalls.length`), 1);
      await page.evaluate(`window.bannerFixture.deferRefresh = false; window.bannerFixture.setVisible(true)`);

      // 4. Custom banner artifacts hide the Refresh preview banner option.
      await page.evaluate(`window.bannerFixture.remount({ mode: "tab", hasBanner: true, hasCustomBanner: true })`);
      await page.until(`!!document.querySelector(".artifact-frame")`);
      await page.evaluate(`document.querySelector('.artifact-bar [aria-label="More actions"]').click()`);
      await page.until(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Rename"))`);
      assert.equal(await page.value<boolean>(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Refresh preview banner"))`), false);
      await page.evaluate(`document.body.dispatchEvent(new MouseEvent("mousedown", { bubbles: true }))`);
      await page.until(`!document.querySelector(".bp6-menu")`);

      // 5. Missing banner (`hasBanner: false`) with an open Blueprint overlay does NOT capture; once clear, captures automatically.
      await page.evaluate(`(() => {
        const blocker = document.createElement("div");
        blocker.id = "test-overlay";
        blocker.className = "bp6-overlay-open";
        document.body.append(blocker);
        window.bannerFixture.captureCalls = [];
        window.bannerFixture.bridgeLoaded = 0;
        window.bannerFixture.remount({ mode: "tab", hasBanner: false, hasCustomBanner: false });
      })()`);
      await page.until(`window.bannerFixture.bridgeLoaded >= 1`);
      await new Promise(resolve => setTimeout(resolve, 1600)); // not a limit
      assert.equal(await page.value<number>(`window.bannerFixture.captureCalls.length`), 0, "Auto-capture must skip while a Blueprint overlay covers the tab");

      await page.evaluate(`(() => {
        window.bannerFixture.captureStatus = "unavailable";
        document.getElementById("test-overlay")?.remove();
      })()`);
      await page.until(`window.bannerFixture.bridgeLoaded >= 1 && window.bannerFixture.captureCalls.length === 1`);
      assert.equal(await page.value<boolean>(`Boolean(window.bannerFixture.captureCalls[0]?.force)`), false);
      await page.until(`window.bannerFixture.captureCalls.length === 2`);
    });

    await t.test("a grid thumbnail is not a loaded primary frame; switching to Focus captures it", async () => {
      await page.evaluate(`(() => {
        window.bannerFixture.captureCalls = [];
        window.bannerFixture.grid = true;
        window.bannerFixture.remount({ mode: "tab", hasBanner: false, hasCustomBanner: false });
      })()`);
      await page.until(`!!document.querySelector(".stage-grid-card-thumb iframe")`);
      await new Promise(resolve => setTimeout(resolve, 1700)); // not a limit
      assert.equal(await page.value<number>(`window.bannerFixture.captureCalls.length`), 0);
      await page.evaluate(`[...document.querySelectorAll(".stage-header-mode button")].find(el => el.textContent === "Focus").click()`);
      await page.until(`!!document.querySelector(".stage-focused-frame") && window.bannerFixture.captureCalls.length === 1`);
      await page.evaluate(`window.bannerFixture.grid = false`);
    });

    await t.test("refreshes a card banner from the Artifacts catalog menu and hides the option for custom and outside artifacts", async () => {
      await page.evaluate(`(() => {
        window.bannerFixture.refreshCalls = [];
        window.bannerFixture.deferRefresh = true;
        window.bannerFixture.remount({ mode: "catalog", refreshStatus: "ok" });
      })()`);
      await page.until(`document.querySelectorAll(".artifact-gallery-card").length === 3`);
      await page.until(`!!document.querySelector(".artifact-gallery-banner")`);
      const initialSrc = await page.value<string>(`document.querySelector(".artifact-gallery-banner").getAttribute("src")`);

      // Project artifact with auto banner shows Refresh preview banner.
      await page.evaluate(`(() => {
        const card = [...document.querySelectorAll(".artifact-gallery-card")].find(el => el.querySelector("strong")?.textContent === "Quarterly Deck");
        card.querySelector(".artifact-card-menu-btn").click();
      })()`);
      await clickRefresh();

      // Live loading overlay appears while refreshing, then disappears with the updated banner image.
      await page.until(`!!document.querySelector(".artifact-gallery-refreshing")`);
      await page.evaluate(`window.bannerFixture.resolveDeferredRefresh("ok")`);
      await page.until(`!document.querySelector(".artifact-gallery-refreshing")`);
      await page.until(`document.querySelector(".artifact-gallery-banner")?.getAttribute("src") === window.bannerFixture.bannerByFolder["/code/contoso/artifacts/deck"]`);
      assert.notEqual(await page.value<string>(`document.querySelector(".artifact-gallery-banner").getAttribute("src")`), initialSrc);
      assert.deepEqual(await page.value<string[]>(`window.bannerFixture.refreshCalls`), ["/code/contoso/artifacts/deck"]);

      await page.until(`!document.querySelector(".bp6-menu")`);
      await page.evaluate(`document.querySelector('button[aria-label="List view"]').click()`);
      await page.until(`!!document.querySelector('.artifact-catalog-row-actions [aria-label="Actions for Quarterly Deck"]')`);
      await page.evaluate(`document.querySelector('.artifact-catalog-row-actions [aria-label="Actions for Quarterly Deck"]').click()`);
      await clickRefresh();
      await page.until(`!!window.bannerFixture.resolveDeferredRefresh && document.querySelector(".artifact-catalog-list")?.textContent.includes("Refreshing preview banner")`);
      await page.evaluate(`window.bannerFixture.resolveDeferredRefresh("failed")`);
      await page.until(`document.querySelector(".artifact-catalog-problem")?.textContent.includes("could not be refreshed")`);
      await page.evaluate(`document.querySelector('button[aria-label="Card view"]').click()`);
      await page.until(`document.querySelectorAll(".artifact-gallery-card").length === 3`);

      // Custom banner artifact hides Refresh preview banner.
      await page.until(`!document.querySelector(".bp6-menu")`);
      await page.evaluate(`(() => {
        const card = [...document.querySelectorAll(".artifact-gallery-card")].find(el => el.querySelector("strong")?.textContent === "Custom Banner Deck");
        card.querySelector(".artifact-card-menu-btn").click();
      })()`);
      await page.until(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Rename"))`);
      assert.equal(await page.value<boolean>(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Refresh preview banner"))`), false);
      await page.evaluate(`document.body.dispatchEvent(new MouseEvent("mousedown", { bubbles: true }))`);
      await page.until(`!document.querySelector(".bp6-menu")`);

      // Outside copy hides Refresh preview banner.
      await page.evaluate(`(() => {
        const card = [...document.querySelectorAll(".artifact-gallery-card")].find(el => el.querySelector("strong")?.textContent === "Outside Deck");
        card.querySelector(".artifact-card-menu-btn").click();
      })()`);
      await page.until(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Open"))`);
      assert.equal(await page.value<boolean>(`[...document.querySelectorAll(".bp6-menu-item")].some(el => el.textContent.includes("Refresh preview banner"))`), false);
    });
  } finally {
    await page.close();
  }
});
