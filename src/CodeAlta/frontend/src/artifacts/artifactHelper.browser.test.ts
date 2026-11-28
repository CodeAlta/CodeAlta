import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.helperFixture";
const inPage = `${fixture}.frame.contentWindow`;
const property = (id: string) => `${inPage}.getComputedStyle(${inPage}.document.documentElement).getPropertyValue("--tweak-${id}").trim()`;
// The helper the host serves with every document of an artifact: the real one.
const helper = readFileSync(new URL("../../../Desktop/Artifacts/artifactHelper.js", import.meta.url), "utf8");
// A page as an agent writes one: it declares a control of its own when it starts, shows what it is given, and has a
// control of its own for the same value.
const page = `<script>
  window.seen = [];
  addEventListener("codealta:tweaks", event => seen.push(event.detail.values));
  window.say = values => dispatchEvent(new CustomEvent("codealta:tweaks-change", { detail: { values } }));
  dispatchEvent(new CustomEvent("codealta:tweaks-register", { detail: { tweaks: [
    { id: "gap", label: "Gap", kind: "number", default: 8, min: 0, max: 48, step: 4 },
    { id: "accent", label: "The accent of the manifest, again", kind: "text", default: "x" },
  ] } }));
</script><p>Page</p>`;

test("a page declares a control of its own and sets its value: the window keeps what the control allows, and the page shows what the window has", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), `document.getElementById("root").dataset.ready === "true"`);
  try {
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(page)})`);
    // The control of the page joins those of the manifest, which the page does not declare again; the page is given
    // the values of both, as custom properties and as an event.
    await shown.until(`${fixture}.fromPage.length === 1 && ${property("gap")} === "8"`);
    assert.deepEqual(await shown.value(`${fixture}.fromPage.map(tweak => [tweak.id, tweak.kind, tweak.value, tweak.min, tweak.max, tweak.step, tweak.fromPage])`), [["gap", "number", "8", 0, 48, 4, true]]);
    assert.deepEqual(await shown.value(`${fixture}.values`), { accent: "#2d72d2", gap: "8" });
    assert.equal(await shown.value(property("accent")), "#2d72d2");
    assert.deepEqual(await shown.value(`${inPage}.seen.at(-1)`), { accent: "#2d72d2", gap: "8" });

    // The person moves the control of the page: the window has the value, and the page its custom property.
    await shown.evaluate(`${inPage}.say({ gap: 16 })`);
    await shown.until(`${fixture}.values.gap === "16" && ${property("gap")} === "16"`);
    // A value its control does not allow is not kept, and the page is given what the window has.
    const told = await shown.value<number>(`${inPage}.seen.length`);
    await new Promise(resolve => setTimeout(resolve, 150));
    await shown.evaluate(`${inPage}.say({ gap: 17, accent: "not a color" })`);
    await shown.until(`${inPage}.seen.length > ${told}`);
    assert.deepEqual(await shown.value(`[${fixture}.values, ${inPage}.seen.at(-1)]`), [{ accent: "#2d72d2", gap: "16" }, { accent: "#2d72d2", gap: "16" }]);
    // What cannot be sent (a function, a value that refers to itself) is not sent, and throws nothing in the page.
    await new Promise(resolve => setTimeout(resolve, 150));
    await shown.evaluate(`(() => { const loop = {}; loop.self = loop; ${inPage}.say({ gap: () => 20 }); ${inPage}.say(loop); })()`);
    // The person sets a value in the panel of the window: the page shows it.
    await shown.evaluate(`${fixture}.set("gap", "24")`);
    await shown.until(`${property("gap")} === "24"`);
    assert.equal(await shown.value(`${fixture}.values.gap`), "24");

    // The document that follows starts without the control, declares it again, and gets what the person set for it.
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(page)})`);
    await shown.until(`${fixture}.documents === 2 && ${fixture}.fromPage.length === 1 && ${property("gap")} === "24"`);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("the elements the open comments are about are marked on the page, each with how many, and the marks follow them", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), `document.getElementById("root").dataset.ready === "true"`);
  const marks = `[...${inPage}.document.querySelectorAll('div[aria-hidden="true"]')].filter(box => box.style.borderStyle === "dashed" && box.style.display !== "none")`;
  try {
    const body = `<h1 id="title">Report</h1><p>One</p><p style="margin-top:40px">Two</p>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    await shown.until(`${fixture}.documents === 1 && !!${inPage}.document.querySelector("#title")`);
    // Two elements with open threads, and one that is not on this page: what is not found is not drawn. What does not
    // name an element as the helper names one is not even sent.
    await shown.evaluate(`${fixture}.bridge.markThreads([{ selector: "#title", count: 2 }, { selector: "p:nth-of-type(2)", count: 1 }, { selector: "#gone", count: 1 }, { selector: "body *", count: 1 }, { selector: "#title", count: 0 }])`);
    await shown.until(`${marks}.length === 2`);
    const placed = await shown.value<{ count: string; same: boolean; pointer: string }[]>(`${marks}.map((box, index) => {
      const element = ${inPage}.document.querySelector(index === 0 ? "#title" : "p:nth-of-type(2)").getBoundingClientRect(), mark = box.getBoundingClientRect();
      return { count: box.textContent, same: Math.abs(mark.left - element.left) < 1 && Math.abs(mark.top - element.top) < 1 && Math.abs(mark.width - element.width) < 1, pointer: box.style.pointerEvents };
    })`);
    assert.deepEqual(placed, [{ count: "2", same: true, pointer: "none" }, { count: "1", same: true, pointer: "none" }]);
    // The page moves its element without scrolling: the mark is put back on it.
    await shown.evaluate(`${inPage}.document.querySelector("#title").style.marginTop = "60px"`);
    await shown.until(`Math.abs(${marks}[0].getBoundingClientRect().top - ${inPage}.document.querySelector("#title").getBoundingClientRect().top) < 1`);
    // An area a thread is about is marked where it is in the page.
    await shown.evaluate(`${fixture}.bridge.markThreads([{ rect: { x: 20, y: 30, width: 120, height: 50 }, count: 1 }])`);
    await shown.until(`${marks}.length === 1`);
    assert.deepEqual(await shown.value(`(() => { const box = ${marks}[0].getBoundingClientRect(); return [box.left, box.top, box.width, box.height]; })()`), [20, 30, 120, 50]);
    // The person stops commenting: nothing of the marks stays in the page.
    await shown.evaluate(`${fixture}.bridge.markThreads([])`);
    await shown.until(`${inPage}.document.querySelectorAll('div[aria-hidden="true"]').length === 0`);

    // The window asks the person to point: they press, drag and let go, and what they drew is the area they comment,
    // in the pixels of the page. The page gets none of it.
    await shown.evaluate(`${inPage}.clicks = 0; ${inPage}.document.addEventListener("click", () => { ${inPage}.clicks++; }); ${fixture}.bridge.pickMode(true)`);
    const at = await shown.value<{ x: number; y: number }>(`(() => { const box = ${fixture}.frame.getBoundingClientRect(); return { x: box.left + ${fixture}.frame.clientLeft, y: box.top + ${fixture}.frame.clientTop }; })()`);
    const mouse = (type: string, x: number, y: number, buttons: number) => shown.command("Input.dispatchMouseEvent", { type, x: at.x + x, y: at.y + y, button: type === "mouseMoved" ? "none" : "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
    await mouse("mouseMoved", 30, 20, 0);
    await mouse("mousePressed", 30, 20, 1);
    await mouse("mouseMoved", 80, 45, 1);
    await mouse("mouseMoved", 150, 70, 1);
    await mouse("mouseReleased", 150, 70, 0);
    await shown.until(`${fixture}.picks.length === 1`);
    assert.deepEqual(await shown.value(`${fixture}.picks[0]`), { page: "srcdoc", selector: "", tag: "", text: "", rect: { x: 30, y: 20, width: 120, height: 50 } });
    assert.equal(await shown.value(`${inPage}.clicks`), 0, "The page heard no click.");
    // What was drawn stays shown until the window ends the mode.
    assert.deepEqual(await shown.value(`(() => { const box = ${inPage}.document.querySelector('div[aria-hidden="true"]').getBoundingClientRect(); return [box.left, box.top, box.width, box.height]; })()`), [30, 20, 120, 50]);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await shown.until(`${inPage}.document.querySelectorAll('div[aria-hidden="true"]').length === 0`);
    // A click without a drag still chooses the element under the pointer.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    const title = await shown.value<{ x: number; y: number }>(`(() => { const box = ${inPage}.document.querySelector("#title").getBoundingClientRect(); return { x: box.left + 5, y: box.top + 5 }; })()`);
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await mouse("mouseReleased", title.x, title.y, 0);
    await shown.until(`${fixture}.picks.length === 2`);
    assert.deepEqual(await shown.value(`[${fixture}.picks[1].selector, ${fixture}.picks[1].tag]`), ["#title", "h1"]);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});
