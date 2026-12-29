import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import { regionChurnScript } from "../regionChurn";
import { withSessionWindow } from "../sessionWindowHarness";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

test("title bar fold handles touch, pinned-button hover, keyboard order, Escape, narrow plugin attention, and crowded tabs",
  { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-titlebar-fold-"));
  let browser: ReturnType<typeof spawn> | undefined;
  let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./titleBarFold.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"), bundle: true, platform: "browser", format: "iife" });
    await writeFile(join(root, "style.css"),
      await readFile(new URL("../../node_modules/@blueprintjs/core/lib/css/blueprint.css", import.meta.url), "utf8")
      + await readFile(new URL("../../node_modules/flexlayout-react/style/dark.css", import.meta.url), "utf8")
      + await readFile(new URL("../style.css", import.meta.url), "utf8")
      + await readFile(new URL("../pluginButtons/pluginButtons.css", import.meta.url), "utf8")
      + await readFile(new URL("./titleBar.css", import.meta.url), "utf8"));
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="style.css"></head><body class="bp6-dark"><div id="root"></div><script src="fixture.js"></script></body></html>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, "--window-size=1200,500",
      `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(10_000)) })).json();
    socket = new WebSocket(pages.find(value => value.type === "page")!.webSocketDebuggerUrl!);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("Browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<any>((resolve, reject) => {
      const id = ++sequence;
      const timer = setTimeout(() => reject(Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))), devToolsAnswerLimit);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data));
        if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error) reject(Error(JSON.stringify(message.error))); else resolve(message.result);
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const result = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(result.exceptionDetails, undefined, JSON.stringify(result.exceptionDetails));
      return result.result?.value as T;
    };
    const wait = (expression: string, milliseconds = pageWaitLimit) => evaluate<boolean>(
      `new Promise(resolve=>{const end=Date.now()+${milliseconds};const tick=()=>{let ok=false;try{ok=!!(${expression})}catch{}ok?resolve(true):Date.now()>end?resolve(false):setTimeout(tick,25)};tick()})`);
    const foldState = () => evaluate<string | null>(`document.querySelector('.window-actions')?.getAttribute('data-fold') ?? null`);
    const rendered = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))`;

    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await wait(`window.titleBarFixture && document.querySelectorAll('.window-actions .plugin-button').length === 2`), true);

    // Fold immediately via Escape on a button in the title bar: window Escape must NOT run and focus moves to the handle.
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    assert.equal(await evaluate(`document.activeElement?.classList.contains('window-actions-handle')`), true, "focus stays on handle after Escape");
    assert.equal(await evaluate(`window.titleBarFixture.getWindowEscapes()`), 0, "window Escape listener did not double-handle Escape");

    // Pressing Space/Enter on the focused handle opens peek, and Tab moves forward into the revealed actions.
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'peek'`), true);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    const afterTab = await evaluate<string>(`document.activeElement?.getAttribute('aria-label') ?? ''`);
    assert.ok(afterTab.startsWith("Alerts"), `Tab from handle moves forward into first revealed action, got ${JSON.stringify(afterTab)}`);

    // Escape from a revealed button folds and refocuses handle without invoking window Escape.
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    assert.equal(await evaluate(`document.activeElement?.classList.contains('window-actions-handle')`), true);
    assert.equal(await evaluate(`window.titleBarFixture.getWindowEscapes()`), 0);
    await evaluate(`document.activeElement.blur()`);

    // Touch tap on the handle (pointerenter with pointerType='touch' + click) opens peek instead of opening and immediately closing.
    await evaluate(`(() => {
      const handle = document.querySelector('.window-actions-handle');
      handle.dispatchEvent(new PointerEvent('pointerenter', { bubbles: false, pointerType: 'touch' }));
      handle.dispatchEvent(new PointerEvent('pointerleave', { bubbles: false, pointerType: 'touch' }));
      handle.click();
    })()`);
    assert.equal(await foldState(), "peek", "single touch tap opens peek");
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "folded", "second tap folds back");

    // Hovering a pinned zoomed button does NOT reveal the other buttons or shift the zoom button's coordinates.
    await evaluate(`window.titleBarFixture.setZoom(125)`);
    assert.equal(await wait(`document.querySelector('.window-zoom')?.getAttribute('data-zoomed') === 'true'`), true);
    const zoomRectBefore = await evaluate<{ left: number; top: number; width: number; height: number }>(
      `(() => { const r = document.querySelector('.window-zoom').getBoundingClientRect(); return { left: r.left, top: r.top, width: r.width, height: r.height }; })()`);
    assert.ok(zoomRectBefore.width > 0, "zoomed button is visible while folded");
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: zoomRectBefore.left + zoomRectBefore.width / 2, y: zoomRectBefore.top + zoomRectBefore.height / 2 });
    await evaluate(rendered);
    assert.equal(await foldState(), "folded", "hovering pinned zoom button does not open peek");
    const zoomRectAfter = await evaluate<{ left: number }>(`({ left: document.querySelector('.window-zoom').getBoundingClientRect().left })`);
    assert.equal(Math.round(zoomRectAfter.left), Math.round(zoomRectBefore.left), "pinned zoom button did not move under cursor");

    // Hovering the handle with mouse reveals peek.
    const handleRect = await evaluate<{ left: number; top: number; width: number; height: number }>(
      `(() => { const r = document.querySelector('.window-actions-handle').getBoundingClientRect(); return { left: r.left, top: r.top, width: r.width, height: r.height }; })()`);
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: handleRect.left + handleRect.width / 2, y: handleRect.top + handleRect.height / 2 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'peek'`), true);

    // Move mouse away, open plugin context menu while peeking: data-menu-open holds the toolbar open and Escape closes the menu first.
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: 10, y: 200 });
    await evaluate(`document.querySelector('.window-actions .plugin-button[data-button="stats"]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 800, clientY: 20 }))`);
    assert.equal(await wait(`document.querySelector('.plugin-buttons')?.getAttribute('data-menu-open') === 'true' && !!document.querySelector('.session-tab-popup')`), true, "plugin context menu marks data-menu-open");
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await evaluate(rendered);
    assert.equal(await foldState(), "peek", "Escape while plugin context menu is open does not fold the toolbar");
    assert.equal(await wait(`!document.querySelector('.plugin-buttons')?.hasAttribute('data-menu-open')`), true, "Escape closed the plugin context menu");
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "folded");

    // Narrow window (<1100px): plugin buttons fold into More with aggregate attention badge, visible even when title bar is folded.
    await command("Emulation.setDeviceMetricsOverride", { width: 960, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    assert.equal(await wait(`!!document.querySelector('.plugin-buttons-more[data-attention="true"]')`), true, "More trigger carries aggregate attention");
    const moreWidth = await evaluate<number>(`document.querySelector('.plugin-buttons-more').getBoundingClientRect().width`);
    assert.ok(moreWidth > 0, "More trigger stays visible while title bar is folded because a folded plugin has attention");
    const moreLabel = await evaluate<string>(`document.querySelector('.plugin-buttons-more').getAttribute('aria-label')`);
    assert.equal(moreLabel, "More plugin buttons: 3");

    // Dock crowding: at a width where shown actions crowd the right pane (<200px remaining) but folded actions leave >=200px,
    // switching between always (shown) and auto (folded) recalculates crowding, and peeking does NOT flip crowding.
    await evaluate(`window.titleBarFixture.setZoom(100)`);
    await command("Emulation.setDeviceMetricsOverride", { width: 1050, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    // Find a viewport width where right pane is crowded when always shown, and uncrowded when folded.
    await evaluate(`window.titleBarFixture.setMode('always')`);
    await evaluate(rendered);
    let splitWidth = 0;
    for (const candidate of [1200, 1100, 1000, 960, 920, 880, 840]) {
      await command("Emulation.setDeviceMetricsOverride", { width: candidate, height: 500, deviceScaleFactor: 1, mobile: false });
      await evaluate(rendered);
      const isCrowded = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
      if (isCrowded) { splitWidth = candidate; break; }
    }
    assert.ok(splitWidth > 0, "found width where shown actions crowd the right pane");
    // Now switch back to auto and fold via Escape without resizing the window: right pane must uncrowd immediately.
    await evaluate(`window.titleBarFixture.setMode('auto')`);
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    await evaluate(rendered);
    const crowdedWhenFolded = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
    assert.equal(crowdedWhenFolded, false, "folding uncrowds the right pane without requiring a window resize");

    // Peeking must NOT change crowding state.
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "peek");
    await evaluate(rendered);
    const crowdedWhenPeek = await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`);
    assert.equal(crowdedWhenPeek, false, "peeking keeps the right pane uncrowded");

    // Non-draggable exclusion region: DOM order, styles, coverage across modes/dynamic width changes, hover, and zero churn during peek.
    await command("Emulation.setDeviceMetricsOverride", { width: 1200, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(`window.titleBarFixture.setMode('always')`);
    await evaluate(rendered);

    type RegionState = {
      exists: boolean;
      appRegion: string;
      pointerEvents: string;
      animationName: string;
      childCount: number;
      ariaHidden: string | null;
      actionsAppRegionCount: number;
      actionsBeforeDrag: boolean;
      regionAfterAllDrag: boolean;
      dragRegionCount: number;
      region: { left: number; right: number; top: number; bottom: number; width: number; height: number };
      actions: { left: number; right: number; width: number };
      minVisibleLeft: number;
      maxVisibleRight: number;
      visibleCount: number;
      clientWidth: number;
      titlebarHeight: number;
    };
    const readRegion = () => evaluate<RegionState>(`(() => {
      const actions = document.querySelector('.window-actions');
      const region = document.querySelector('.window-actions-region');
      const drags = [...document.querySelectorAll('[data-neoastra-drag-region]')];
      const visible = [...actions.querySelectorAll('button')].map(button => button.getBoundingClientRect()).filter(rect => rect.width > 0);
      const r = region?.getBoundingClientRect();
      const a = actions.getBoundingClientRect();
      const style = region ? getComputedStyle(region) : null;
      const actionsRegions = [actions, ...actions.querySelectorAll('*')].filter(el => ['drag', 'no-drag'].includes(getComputedStyle(el).getPropertyValue('app-region'))).length;
      return {
        exists: !!region,
        appRegion: style?.getPropertyValue('app-region') ?? '',
        pointerEvents: style?.pointerEvents ?? '',
        animationName: style?.animationName ?? '',
        childCount: region?.childElementCount ?? -1,
        ariaHidden: region?.getAttribute('aria-hidden') ?? null,
        actionsAppRegionCount: actionsRegions,
        actionsBeforeDrag: drags.every(drag => Boolean(actions.compareDocumentPosition(drag) & Node.DOCUMENT_POSITION_FOLLOWING)),
        regionAfterAllDrag: !!region && drags.every(drag => Boolean(drag.compareDocumentPosition(region) & Node.DOCUMENT_POSITION_FOLLOWING)),
        dragRegionCount: drags.length,
        region: r ? { left: r.left, right: r.right, top: r.top, bottom: r.bottom, width: r.width, height: r.height } : { left: 0, right: 0, top: 0, bottom: 0, width: 0, height: 0 },
        actions: { left: a.left, right: a.right, width: a.width },
        minVisibleLeft: Math.min(...visible.map(rect => rect.left)),
        maxVisibleRight: Math.max(...visible.map(rect => rect.right)),
        visibleCount: visible.length,
        clientWidth: document.documentElement.clientWidth,
        titlebarHeight: parseFloat(getComputedStyle(actions).height),
      };
    })()`);

    const assertCovered = (state: RegionState, context: string) => {
      assert.equal(state.exists, true, `${context}: exclusion region exists`);
      assert.equal(state.appRegion, "no-drag", `${context}: exclusion region has app-region: no-drag`);
      assert.equal(state.pointerEvents, "none", `${context}: exclusion region has pointer-events: none`);
      assert.equal(state.animationName, "none", `${context}: exclusion region is not animated`);
      assert.equal(state.childCount, 0, `${context}: exclusion region is one empty box`);
      assert.equal(state.ariaHidden, "true", `${context}: exclusion region is aria-hidden`);
      assert.equal(state.actionsAppRegionCount, 0, `${context}: .window-actions and its buttons carry no app-region`);
      assert.ok(state.dragRegionCount >= 1, `${context}: tab strip drag regions exist`);
      assert.equal(state.actionsBeforeDrag, true, `${context}: .window-actions stays before drag regions in DOM order`);
      assert.equal(state.regionAfterAllDrag, true, `${context}: .window-actions-region follows every drag region in DOM order`);
      assert.ok(state.visibleCount >= 1, `${context}: at least one button is visible`);
      assert.ok(state.region.left <= state.minVisibleLeft + 0.5, `${context}: region left (${state.region.left}) covers leftmost button (${state.minVisibleLeft})`);
      assert.ok(state.region.right >= state.maxVisibleRight - 0.5, `${context}: region right (${state.region.right}) covers rightmost button (${state.maxVisibleRight})`);
      assert.equal(Math.round(state.region.right), state.clientWidth - 138, `${context}: region aligns to --titlebar-inset-end`);
      assert.equal(Math.round(state.region.top), 0, `${context}: region starts at top of title bar`);
      assert.ok(Math.round(state.region.height) >= Math.round(state.titlebarHeight), `${context}: region covers title bar height`);
    };

    const alwaysState = await readRegion();
    assertCovered(alwaysState, "always mode");

    // Hover feedback and hit-testing: pointer over Home button hits the button (not the exclusion region) and brightens its color.
    const hoverCheck = await evaluate<{ mutedColor: string; x: number; y: number }>(`(() => {
      const button = document.querySelector('.window-actions .home-open');
      const rect = button.getBoundingClientRect();
      return { mutedColor: getComputedStyle(button).color, x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
    })()`);
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: hoverCheck.x, y: hoverCheck.y });
    await evaluate(rendered);
    const hovered = await evaluate<{ matchesHover: boolean; color: string; hitsButton: boolean }>(`(() => {
      const button = document.querySelector('.window-actions .home-open');
      const hit = document.elementFromPoint(${hoverCheck.x}, ${hoverCheck.y});
      return { matchesHover: button.matches(':hover'), color: getComputedStyle(button).color, hitsButton: !!hit && (hit === button || button.contains(hit)) };
    })()`);
    assert.equal(hovered.hitsButton, true, "exclusion region with pointer-events: none lets hit-testing reach the button");
    assert.equal(hovered.matchesHover, true, "hovered title bar button matches :hover");
    assert.notEqual(hovered.color, hoverCheck.mutedColor, "hovered title bar button brightens from muted color");
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: 10, y: 200 });

    // Dynamic width changes in always mode: removing/restoring zoom and adding/removing a left-overflowing button (like FleetApprovals).
    await evaluate(`window.titleBarFixture.setShowZoom(false)`);
    await evaluate(rendered);
    const withoutZoom = await readRegion();
    assertCovered(withoutZoom, "always without zoom");
    assert.ok(withoutZoom.region.width < alwaysState.region.width, `region shrinks when zoom button is removed: ${withoutZoom.region.width} < ${alwaysState.region.width}`);

    await evaluate(`window.titleBarFixture.setShowZoom(true)`);
    await evaluate(rendered);
    const withZoomAgain = await readRegion();
    assertCovered(withZoomAgain, "always with zoom restored");
    assert.equal(Math.round(withZoomAgain.region.width), Math.round(alwaysState.region.width));

    await evaluate(`window.titleBarFixture.setShowOverflowButton(true)`);
    await evaluate(rendered);
    const withOverflow = await readRegion();
    assertCovered(withOverflow, "always with left-overflowing Fleet button");
    assert.ok(withOverflow.region.width > withZoomAgain.region.width, `region expands for left-overflowing child: ${withOverflow.region.width} > ${withZoomAgain.region.width}`);

    await evaluate(`window.titleBarFixture.setShowOverflowButton(false)`);
    await evaluate(rendered);
    const overflowRemoved = await readRegion();
    assertCovered(overflowRemoved, "always after removing left-overflowing button");
    assert.equal(Math.round(overflowRemoved.region.width), Math.round(alwaysState.region.width));

    // Narrow resize (<1100px folds plugin buttons into More): region stays right-aligned and covers visible buttons.
    await command("Emulation.setDeviceMetricsOverride", { width: 940, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    assertCovered(await readRegion(), "always narrow viewport");
    await command("Emulation.setDeviceMetricsOverride", { width: 1200, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);

    // Folded mode: region shrinks to handle + pinned attention items, freeing drag space to the left.
    await evaluate(`window.titleBarFixture.setMode('auto')`);
    await evaluate(`document.querySelector('.window-actions .home-open').focus()`);
    await command("Input.dispatchKeyEvent", { type: "rawKeyDown", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: "Escape", code: "Escape", windowsVirtualKeyCode: 27 });
    assert.equal(await wait(`document.querySelector('.window-actions')?.getAttribute('data-fold') === 'folded'`), true);
    await evaluate(rendered);
    const foldedState = await readRegion();
    assertCovered(foldedState, "folded mode");
    assert.ok(foldedState.region.width < alwaysState.region.width - 60, `folded region shrinks to free drag space: ${foldedState.region.width} vs ${alwaysState.region.width}`);

    // Dynamic zoom badge while folded: region widens when zoom != 100% and shrinks back at 100%.
    await evaluate(`window.titleBarFixture.setZoom(125)`);
    assert.equal(await wait(`document.querySelector('.window-zoom')?.getAttribute('data-zoomed') === 'true'`), true);
    await evaluate(rendered);
    const foldedZoomed = await readRegion();
    assertCovered(foldedZoomed, "folded mode with pinned zoom");
    assert.ok(foldedZoomed.region.width > foldedState.region.width + 20, `folded region widens for pinned zoom: ${foldedZoomed.region.width} > ${foldedState.region.width}`);
    await evaluate(`window.titleBarFixture.setZoom(100)`);
    await evaluate(rendered);
    assert.equal(Math.round((await readRegion()).region.width), Math.round(foldedState.region.width), "folded region shrinks back when zoom returns to 100%");

    // Peek transition: opening peek runs the 120ms window-actions-peek animation on .window-actions while the no-drag region box
    // is already sized before paint and moves on ZERO frames (no region churn on Windows).
    // Explicitly emulate no-preference so hosts with OS reduced-motion enabled still exercise the peek animation.
    await command("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "no-preference" }] });
    const peekChurn = await evaluate<{ moved: number; frames: number; regions: number; changes: unknown[]; animated: boolean; widthAtCommit: number }>(`(async () => {
      const actions = document.querySelector('.window-actions');
      const region = document.querySelector('.window-actions-region');
      const committed = new Promise(resolve => {
        const observer = new MutationObserver(() => {
          if (actions.getAttribute('data-fold') === 'peek') { observer.disconnect(); resolve(true); }
        });
        observer.observe(actions, { attributes: true, attributeFilter: ['data-fold'] });
      });
      document.querySelector('.window-actions-handle').click();
      await committed;
      const widthAtCommit = region.getBoundingClientRect().width;
      const animated = actions.getAnimations().some(animation => animation.animationName === 'window-actions-peek');
      const churn = await ${regionChurnScript(400, 15)};
      return { ...churn, animated, widthAtCommit };
    })()`);
    assert.equal(await foldState(), "peek");
    assert.equal(peekChurn.animated, true, "window-actions-peek animation ran on .window-actions");
    assert.ok(peekChurn.widthAtCommit > foldedState.region.width + 60, `exclusion region resized before frame 1: ${peekChurn.widthAtCommit} vs ${foldedState.region.width}`);
    assert.ok(peekChurn.frames >= 15 && peekChurn.regions >= 1, `regions were measured during peek: ${JSON.stringify(peekChurn)}`);
    assert.equal(peekChurn.moved, 0, `window-actions-peek animation must not move any app-region box: ${JSON.stringify(peekChurn)}`);
    const peekState = await readRegion();
    assertCovered(peekState, "peek mode");
    assert.ok(peekState.region.width > foldedState.region.width + 60, `peek region expands to cover all revealed buttons: ${peekState.region.width} > ${foldedState.region.width}`);

    // Near-threshold crowding during peek animation: a right pane 1-2px below the 200px crowded threshold while folded
    // must stay crowded during the 6px peek slide-in (because crowding anchors to the non-animated region's right edge).
    await evaluate(`document.querySelector('.window-actions-handle').click()`);
    assert.equal(await foldState(), "folded");
    // Start in the narrow (<1100px) breakpoint so plugin-button folding does not alter --window-actions-room after computing width.
    await command("Emulation.setDeviceMetricsOverride", { width: 900, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    const thresholdWidth = await evaluate<number>(`(() => {
      const pane = document.querySelectorAll('.flexlayout__tabset')[1].getBoundingClientRect();
      const region = document.querySelector('.window-actions-region').getBoundingClientRect();
      const room = parseFloat(document.querySelector('.ide-shell').style.getPropertyValue('--window-actions-room'));
      const covered = pane.right - (region.right - room);
      const ratio = pane.width / document.documentElement.clientWidth;
      // Target pane.width - covered = 198px (2px under the 200px crowded threshold, within the 6px peek slide-in range).
      return Math.round((198 + covered) / ratio);
    })()`);
    await command("Emulation.setDeviceMetricsOverride", { width: thresholdWidth, height: 500, deviceScaleFactor: 1, mobile: false });
    await evaluate(rendered);
    assert.equal(await evaluate<boolean>(`!!document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1]?.hasAttribute('data-titlebar-crowded')`), true, "pane just under 200px threshold is crowded while folded");
    const crowdedDuringPeek = await evaluate<{ flipped: boolean; afterPeek: boolean }>(`(async () => {
      const bar = document.querySelectorAll('.flexlayout__tabset_tabbar_outer')[1];
      let flipped = false;
      const crowdObserver = new MutationObserver(() => {
        if (!bar.hasAttribute('data-titlebar-crowded')) flipped = true;
      });
      crowdObserver.observe(bar, { attributes: true, attributeFilter: ['data-titlebar-crowded'] });
      document.querySelector('.window-actions-handle').click();
      // Force crowding recomputation mid-animation via the titleBarRoomChangedEvent while translateX is active.
      for (let i = 0; i < 6; i++) {
        window.dispatchEvent(new Event('codealta:titlebar-room-changed'));
        await new Promise(resolve => requestAnimationFrame(resolve));
      }
      crowdObserver.disconnect();
      return { flipped, afterPeek: bar.hasAttribute('data-titlebar-crowded') };
    })()`);
    assert.deepEqual(crowdedDuringPeek, { flipped: false, afterPeek: true }, "6px peek slide-in never flips crowding near the 200px threshold");
  } finally {
    socket?.close();
    await endBrowser(browser);
    await rm(root, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
});

test("main window places title bar no-drag region after split tab strips without moving TitleBarActions", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", "codealta.desktop.title-bar-buttons.v1": "always" }, async ({ evaluate, until, press, session, title, exceptions }) => {
    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("two"), 2);
    await until(`document.querySelectorAll('.session-dock [data-neoastra-drag-region]').length === 1`, "the top tab strip is a drag region");

    // Split right so a second top tab strip with data-neoastra-drag-region mounts dynamically.
    await press(title("two - Project"), 1, "right");
    await until(`document.querySelector('.session-tab-popup')`, "the menu of a tab");
    await press(`[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].find(item => item.textContent.trim() === 'Split right')`);
    await until(`document.querySelectorAll('.session-dock [data-neoastra-drag-region]').length === 2`, "two split tab strips in the title row");

    const check = await evaluate(`(() => {
      const actions = document.querySelector('.workspace-shell > .window-actions');
      const region = document.querySelector('.workspace-shell > .window-actions-region');
      const drags = [...document.querySelectorAll('.session-dock [data-neoastra-drag-region]')];
      const r = region.getBoundingClientRect();
      const visible = [...actions.querySelectorAll('button')].map(button => button.getBoundingClientRect()).filter(rect => rect.width > 0);
      const style = getComputedStyle(region);
      return {
        actionsBeforeAllDrag: drags.every(drag => Boolean(actions.compareDocumentPosition(drag) & Node.DOCUMENT_POSITION_FOLLOWING)),
        regionAfterAllDrag: drags.every(drag => Boolean(drag.compareDocumentPosition(region) & Node.DOCUMENT_POSITION_FOLLOWING)),
        appRegion: style.getPropertyValue('app-region'),
        pointerEvents: style.pointerEvents,
        coversVisible: visible.length > 0 && visible.every(rect => r.left <= rect.left + 0.5 && r.right >= rect.right - 0.5 && r.top <= rect.top + 0.5 && r.bottom >= rect.bottom - 0.5),
      };
    })()`);

    assert.deepEqual(check, {
      actionsBeforeAllDrag: true,
      regionAfterAllDrag: true,
      appRegion: "no-drag",
      pointerEvents: "none",
      coversVisible: true,
    });
    assert.deepEqual(exceptions, []);
  });
});
