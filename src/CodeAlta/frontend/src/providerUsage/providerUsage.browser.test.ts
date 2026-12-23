import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../providerUsage/providerUsage.mount.tsx", fixture: "usageFixture", rpcFixture: "../demo-api.ts" };
const f = "window.usageFixture";
const trigger = ".provider-usage-trigger";
const panel = ".provider-usage-quick-view";
const refresh = `${panel} button[aria-label="Refresh usage"]`;
const entries = `[...document.querySelectorAll('.provider-usage-entry')].map(e=>e.getAttribute('aria-label'))`;

test("the selected gauge waits for completion, pauses while hidden and stops with its session", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.querySelector('#usage-status').textContent==='ok'", "initial gauge");
    // Capture only the long meter timer. Leave the browser's rendering and the harness's deadlines alone.
    await page.evaluate(`
      const schedule = window.setTimeout.bind(window), cancel = window.clearTimeout.bind(window);
      window.meterTick = null;
      window.setTimeout = (fn, delay, ...args) => {
        if (delay !== 150000) return schedule(fn, delay, ...args);
        window.meterTick = () => { window.meterTick = null; fn(); };
        return -1;
      };
      window.clearTimeout = id => { if (id === -1) window.meterTick = null; else cancel(id); };
      window.visible = value => {
        Object.defineProperty(document, 'visibilityState', { configurable: true, value: value ? 'visible' : 'hidden' });
        document.dispatchEvent(new Event('visibilitychange'));
      };
      ${f}.clear(); ${f}.select('slow');`);
    await page.until(`${f}.calls.length === 1`, "slow read");
    assert.equal(await page.evaluate("!!window.meterTick"), false, "no timer until the reading returns");
    await page.evaluate(`${f}.finish()`);
    await page.until("document.querySelector('#usage-status').textContent==='ok'", "slow reading arrived");
    assert.equal(await page.evaluate("!!window.meterTick"), true, "one refresh after two and a half minutes");
    await page.evaluate("window.visible(false); window.meterTick()");
    assert.equal(await page.evaluate(`${f}.calls.length`), 1);
    await page.evaluate("window.visible(true)");
    await page.until(`${f}.calls.length === 2`, "overdue refresh when visible");
    assert.equal(await page.evaluate("!!window.meterTick"), false);
    await page.evaluate(`${f}.finish()`);
    await page.until("!!window.meterTick", "rescheduled after completion");
    await page.evaluate(`${f}.enable(false)`);
    await page.until("!window.meterTick", "inactive session canceled the timer");
  }, options);
});

test("provider quick view defaults to favorites, refreshes only visible providers and shares selected usage", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.querySelectorAll('.provider-usage-gauge').length===2", "both selected windows");
    await page.click(trigger);
    await page.until(`${entries}.length===1 && !document.querySelector('${refresh}').disabled`, "favorite usage loaded");
    assert.deepEqual(await page.evaluate(entries), ["Codex"]);
    assert.equal(await page.evaluate(`${f}.calls.every(c=>c.key==='codex')`), true, "unshown providers are not queried");
    await page.evaluate(`${f}.clear(); ${f}.percent(35)`);
    await page.click(refresh);
    await page.until("document.querySelector('.provider-usage-percent')?.textContent==='35%'", "the selected gauge to update too");
    assert.deepEqual(await page.evaluate(`${f}.calls.map(c=>[c.key,c.refresh])`), [["codex", true]]);
    await page.click(`${panel} .bp6-switch`);
    await page.until(`${entries}.length===3 && !document.querySelector('${refresh}').disabled`, "all enabled metered providers");
    assert.deepEqual(await page.evaluate(entries), ["Codex", "Claude", "Signed out"]);
    assert.equal(await page.evaluate(`${f}.calls.some(c=>c.key==='disabled')`), false);
    assert.equal(await page.evaluate(`document.querySelector('${panel}').textContent.includes('Sign in to see the usage.')`), true);
    await page.evaluate(`${f}.clear()`);
    await page.click(refresh);
    await page.until(`${f}.calls.length===3 && !document.querySelector('${refresh}').disabled`, "the providers in view refreshed");
    assert.deepEqual(await page.evaluate(`${f}.calls.filter(c=>c.refresh).map(c=>c.key).sort()`), ["claude", "codex", "signed-out"]);
    await page.key("Escape", 27);
    await page.until(`!document.querySelector('${panel}')`, "Escape to dismiss");
    await page.until(`document.activeElement?.matches('${trigger}')`, "focus restored to the gauge");
    assert.equal(await page.evaluate("document.querySelector('textarea').value"), "Keep my draft");
  }, options);
});

test("provider usage ignores late and foreign answers and recovers after failure", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.querySelectorAll('.provider-usage-gauge').length===2", "the first provider");
    await page.evaluate(`${f}.select('slow')`);
    assert.equal(await page.evaluate("document.querySelectorAll('.provider-usage-gauge').length"), 0, "no previous provider's limits, even before effects run");
    await page.until(`${f}.calls.some(c=>c.key==='slow')`, "the delayed read");
    await page.evaluate(`${f}.select('claude')`);
    await page.until(`document.querySelector('${trigger}').getAttribute('aria-label').includes('claude') && document.querySelectorAll('.provider-usage-gauge').length===2`, "the new provider");
    await page.evaluate(`${f}.finish()`);
    assert.equal(await page.evaluate(`${f}.calls.filter(c=>c.key==='slow').every(c=>c.signal.aborted)`), true);
    await page.evaluate(`${f}.foreign(true); ${f}.select('foreign')`);
    await page.until("document.querySelector('#usage-status').textContent==='failed'", "foreign limits refused");
    assert.equal(await page.evaluate("document.querySelectorAll('.provider-usage-gauge').length"), 0);
    await page.evaluate(`${f}.foreign(false); ${f}.fail(true); ${f}.select('codex')`);
    await page.click(trigger);
    await page.until(`document.querySelector('${panel}').textContent.includes('The usage could not be read.')`, "the failure status");
    await page.evaluate(`${f}.fail(false)`);
    await page.click(refresh);
    await page.until("document.querySelectorAll('.provider-usage-gauge').length===2", "explicit refresh recovery");
    await page.evaluate(`${f}.enable(false); ${f}.clear()`);
    await page.until(`!document.querySelector('${panel}') && document.querySelector('${trigger}').disabled`, "an inactive session closes the view");
    await page.evaluate(`${f}.select('inactive')`);
    assert.equal(await page.evaluate(`${f}.calls.length`), 0, "hidden sessions start no usage reads");
  }, options);
});

test("provider quick view fits a narrow pane and retries a failed provider list", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    await page.until("document.querySelectorAll('.provider-usage-gauge').length===2", "the gauges");
    await page.resize(360, 400);
    await page.evaluate(`document.querySelector('.prompt-surface').dataset.density='tiny'; ${f}.catalogFail(true)`);
    await page.click(trigger);
    await page.until(`document.querySelector('${panel}').textContent.includes('The provider list could not be read.')`, "the list failure");
    await page.evaluate(`${f}.catalogFail(false)`);
    await page.click(refresh);
    await page.until(`${entries}.length===1 && !document.querySelector('${refresh}').disabled`, "the list retry");
    assert.equal(await page.evaluate(`(() => { const r=document.querySelector('${panel}').getBoundingClientRect();
      const button=document.querySelector('${trigger}').getBoundingClientRect();
      return r.left>=0 && r.right<=innerWidth && r.top>=0 && r.bottom<=button.top
        && document.documentElement.scrollWidth<=innerWidth; })()`), true, "the panel leaves its trigger accessible");
    assert.deepEqual(await page.evaluate("[...document.querySelectorAll('.provider-usage-period')].map(e=>e.textContent)"), ["5 h", "1 wk"]);
    await page.click(`${panel} button[aria-label="Close"]`);
    await page.until(`!document.querySelector('${panel}')`, "Close to dismiss");
    await page.resize(960, 680);
    await page.click(trigger);
    await page.until(`!!document.querySelector('${panel}')`, "the view reopened");
    await page.click("textarea");
    await page.until(`!document.querySelector('${panel}')`, "an outside click to dismiss");
  }, options);
});

test("provider quick view shows every limit in balanced columns when there is room, and stays beside its button", { skip: !edge, timeout: testLimit(60_000) }, async () => {
  await withCanvas(async page => {
    // `below` lifts the prompt, as a pane under it does.
    for (const { width, height, providers, columns, scrolls = false, below = 0 } of [
      { width: 1600, height: 1000, providers: 5, columns: 2 },
      { width: 900, height: 650, providers: 5, columns: 2 },
      { width: 1600, height: 1000, providers: 10, columns: 3 },
      { width: 1600, height: 1000, providers: 1, columns: 1 },
      { width: 560, height: 650, providers: 5, columns: 1, scrolls: true },
      { width: 900, height: 650, providers: 5, columns: 2, scrolls: true, below: 250 },
    ]) {
      const view = `${providers} providers at ${width}x${height}${below ? `, ${below} px below` : ""}`;
      await page.resize(width, height);
      await page.evaluate(`${f}.crowd(${providers}); document.querySelector('.ide-shell').style.paddingBottom='${below + 8}px'`);
      await page.click(trigger);
      await page.until(`${entries}.length===${providers} && !document.querySelector('${refresh}').disabled`, `${view} loaded`);
      // The panel takes its place a frame after its content changed.
      await page.until(`(() => { const r=document.querySelector('${panel}').getBoundingClientRect(), button=document.querySelector('${trigger}').getBoundingClientRect();
        return r.left>=0 && r.right<=innerWidth && r.top>=0 && r.bottom<=button.top; })()`, `${view} between the edges of the window and the button`);
      const layout = await page.evaluate<{ lefts: number[]; bottoms: number[]; limits: number; resets: number; scrolls: boolean; sideways: boolean }>(`(() => {
        const list=document.querySelector('.provider-usage-entries'), blocks=[...list.querySelectorAll('.provider-usage-entry')].map(e=>e.getBoundingClientRect());
        const lefts=[...new Set(blocks.map(b=>Math.round(b.left)))];
        return { lefts, bottoms: lefts.map(left=>Math.max(...blocks.filter(b=>Math.round(b.left)===left).map(b=>b.bottom))),
          limits: list.querySelectorAll('.subscription-limit').length, resets: list.querySelectorAll('.subscription-limit-foot small').length,
          scrolls: list.scrollHeight>list.clientHeight, sideways: list.scrollWidth>list.clientWidth }; })()`);
      assert.equal(layout.lefts.length, columns, `${view}: columns`);
      assert.deepEqual(layout.lefts, [...layout.lefts].sort((a, b) => a - b), `${view}: the providers read down each column, then to the right`);
      assert.ok(Math.max(...layout.bottoms) - Math.min(...layout.bottoms) < 60, `${view}: columns end near each other (${layout.bottoms})`);
      assert.equal(layout.scrolls, scrolls, `${view}: scrolling`);
      assert.equal(layout.sideways, false, `${view}: nothing beside the view`);
      if (providers === 5) assert.deepEqual([layout.limits, layout.resets], [13, 9], `${view}: every limit and reset time`);
      await page.click(`${panel} button[aria-label="Close"]`);
      await page.until(`!document.querySelector('${panel}')`, "Close to dismiss");
    }
  }, options);
});
