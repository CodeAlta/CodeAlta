import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { openReviewPage } from "../review/reviewBrowserHarness";
import { testLimit } from "../testTime";

const fixture = "window.helperFixture";
const inPage = `${fixture}.frame.contentWindow`;
const property = (id: string) => `${inPage}.getComputedStyle(${inPage}.document.documentElement).getPropertyValue("--tweak-${id}").trim()`;
// What the helper draws over the page: in the shadow tree of an element of its own.
const overlay = `(${inPage}.document.querySelector("codealta-overlay")?.shadowRoot ?? null)`;
const drawn = `[...(${overlay}?.children ?? [])]`;
const boxOf = (element: string) => `(() => { const box = ${element}.getBoundingClientRect(); return [Math.round(box.left), Math.round(box.top), Math.round(box.width), Math.round(box.height)]; })()`;
// The helper the host serves with every document of an artifact: the real one.
const helper = readFileSync(new URL("../../../Desktop/Artifacts/artifactHelper.js", import.meta.url), "utf8");
const ready = `document.getElementById("root").dataset.ready === "true"`;
const pause = () => new Promise(resolve => setTimeout(resolve, 150));
// A page as an agent writes one: it declares a control of its own when it starts, shows what it is given, and has a
// control of its own for the same value.
const page = `<script>
  window.seen = [];
  addEventListener("codealta:tweaks", event => seen.push(event.detail.values));
  window.say = values => dispatchEvent(new CustomEvent("codealta:tweaks-change", { detail: { values } }));
  window.declare = tweaks => dispatchEvent(new CustomEvent("codealta:tweaks-register", { detail: { tweaks } }));
  declare([
    { id: "gap", label: "Gap", kind: "number", default: 8, min: 0, max: 48, step: 4 },
    { id: "accent", label: "The accent of the manifest, again", kind: "text", default: "x" },
  ]);
</script><p>Page</p>`;

test("a page declares a control of its own and sets its value: the window keeps what the control allows, and the page shows what the window has", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  try {
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(page)})`);
    // The control of the page joins those of the manifest, which the page does not declare again; the page is given
    // the values of both, as custom properties and as an event.
    await shown.until(`${fixture}.page.controls.length === 1 && ${property("gap")} === "8"`);
    assert.deepEqual(await shown.value(`${fixture}.page.controls.map(tweak => [tweak.id, tweak.kind, tweak.value, tweak.min, tweak.max, tweak.step, tweak.fromPage])`), [["gap", "number", "8", 0, 48, 4, true]]);
    assert.equal(await shown.value(property("accent")), "#2d72d2");
    assert.deepEqual(await shown.value(`${inPage}.seen.at(-1)`), { accent: "#2d72d2", gap: "8" });

    // The person moves the control of the page: the window has the value, and the page its custom property.
    await pause();
    await shown.evaluate(`${inPage}.say({ gap: 16 })`);
    await shown.until(`${fixture}.given().gap === "16" && ${property("gap")} === "16"`);
    // What a page says of a tweak of the manifest changes nothing in the window: a save writes what the person set
    // in the panel, never what a page said. A value its own control does not allow is not kept either, and the page
    // is given what the window has.
    const told = await shown.value<number>(`${inPage}.seen.length`);
    await pause();
    await shown.evaluate(`${inPage}.say({ gap: 17, accent: "#ff0000" })`);
    await shown.until(`${inPage}.seen.length > ${told}`);
    assert.deepEqual(await shown.value(`[${fixture}.values, ${fixture}.page.edits, ${inPage}.seen.at(-1)]`), [{ accent: "#2d72d2" }, { gap: "16" }, { accent: "#2d72d2", gap: "16" }]);
    // A page that says what the window has already is answered nothing: nothing more is told to it.
    await pause();
    const settled = await shown.value<number>(`${inPage}.seen.length`);
    await shown.evaluate(`${inPage}.say({ gap: 16 })`);
    // What cannot be sent (a function, a value that refers to itself) is not sent: the window hears no value of it.
    await pause();
    const heard = await shown.value<number>(`${fixture}.heard.length`);
    await shown.evaluate(`(() => { const loop = {}; loop.self = loop; ${inPage}.say({ gap: () => 20 }); ${inPage}.say(loop); })()`);
    await pause();
    assert.deepEqual(await shown.value(`[${inPage}.seen.length, ${fixture}.heard.slice(${heard}), ${fixture}.page.edits]`), [settled, [], { gap: "16" }]);
    // The person sets a value in the panel of the window: the page shows it.
    await shown.evaluate(`${fixture}.set("gap", "24")`);
    await shown.until(`${property("gap")} === "24"`);

    // The document read again starts without the control, declares it again, and gets what the person set for it.
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(page)})`);
    await shown.until(`${fixture}.documents === 2 && ${fixture}.page.controls.length === 1 && ${property("gap")} === "24"`);
    // The page takes its controls back: nothing of them stays, in the window and in the page.
    await pause();
    await shown.evaluate(`${inPage}.declare([])`);
    await shown.until(`${fixture}.page.controls.length === 0 && ${property("gap")} === ""`);
    assert.deepEqual(await shown.value(`[${fixture}.page.edits, ${property("accent")}]`), [{}, "#2d72d2"]);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("the elements and the areas the open comments are about are marked on the page, and nothing of the page finds the marks", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  const marks = `${drawn}.filter(box => box.className === "mark" && box.style.display !== "none")`;
  try {
    const body = `<h1 id="title">Report</h1><p>One</p><p style="margin-top:40px">Two</p><div id="only">The only div</div><span id="hidden" style="display:none">Not drawn</span>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    await shown.until(`${fixture}.documents === 1 && !!${inPage}.document.querySelector("#title")`);
    // Two elements with open threads, one that is not on this page and one the page does not draw: what has no place
    // is not marked. What does not name an element as the helper names one is not even sent.
    await shown.evaluate(`${fixture}.bridge.markThreads([{ selector: "#title", count: 2 }, { selector: "p:nth-of-type(2)", count: 1 }, { selector: "#gone", count: 1 }, { selector: "#hidden", count: 1 },
      { selector: "body *", count: 1 }, { selector: "#title", count: 0 }])`);
    await shown.until(`${marks}.length === 2`);
    const placed = await shown.value<{ count: string; same: boolean; pointer: string }[]>(`${marks}.map((box, index) => {
      const element = ${inPage}.document.querySelector(index === 0 ? "#title" : "p:nth-of-type(2)").getBoundingClientRect(), mark = box.getBoundingClientRect();
      return { count: box.textContent, same: Math.abs(mark.left - element.left) < 1 && Math.abs(mark.top - element.top) < 1 && Math.abs(mark.width - element.width) < 1, pointer: box.style.pointerEvents };
    })`);
    assert.deepEqual(placed, [{ count: "2", same: true, pointer: "none" }, { count: "1", same: true, pointer: "none" }]);
    // The page moves its element without scrolling: the mark is put back on it.
    await shown.evaluate(`${inPage}.document.querySelector("#title").style.marginTop = "60px"`);
    await shown.until(`Math.abs(${marks}[0].getBoundingClientRect().top - ${inPage}.document.querySelector("#title").getBoundingClientRect().top) < 1`);
    // The marks are no elements of the page: a thread about the only div, then about a span the page no longer has,
    // marks the div, and nothing once the div is gone. No selector of the page finds what the helper draws.
    await shown.evaluate(`${fixture}.bridge.markThreads([{ selector: "div", count: 1 }, { selector: "span", count: 1 }])`);
    await shown.until(`${marks}.length === 1`);
    assert.deepEqual(await shown.value(`[${inPage}.document.querySelectorAll("div, span").length, ${inPage}.document.querySelectorAll(".mark").length]`), [2, 0]);
    await shown.evaluate(`${inPage}.document.querySelector("#only").remove()`);
    await shown.until(`${marks}.length === 0`);
    // An area a thread is about is marked where it is in the page, and follows the page when it scrolls.
    await shown.evaluate(`${inPage}.document.body.style.height = "2000px"; ${fixture}.bridge.markThreads([{ rect: { x: 20, y: 130, width: 120, height: 50 }, count: 1 }])`);
    await shown.until(`${marks}.length === 1`);
    assert.deepEqual(await shown.value(boxOf(`${marks}[0]`)), [20, 130, 120, 50]);
    await shown.evaluate(`${inPage}.scrollTo(0, 100)`);
    await shown.until(`Math.round(${marks}[0].getBoundingClientRect().top) === 30`);
    // The person stops commenting: nothing of the marks stays in the page.
    await shown.evaluate(`${fixture}.bridge.markThreads([])`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("the person points at an element with a click, and at an area with a press and a drag, which the page gets nothing of", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  try {
    const body = `<h1 id="title">Report</h1><p>One</p><div style="height:2000px"></div>
      <script>window.clicks = 0; document.addEventListener("click", () => { clicks++; });</script>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    await shown.until(`${fixture}.documents === 1 && !!${inPage}.document.querySelector("#title")`);
    const at = await shown.value<{ x: number; y: number }>(`(() => { const box = ${fixture}.frame.getBoundingClientRect(); return { x: box.left + ${fixture}.frame.clientLeft, y: box.top + ${fixture}.frame.clientTop }; })()`);
    const mouse = (type: string, x: number, y: number, buttons: number) => shown.command("Input.dispatchMouseEvent", { type, x: at.x + x, y: at.y + y, button: type === "mouseMoved" ? "none" : "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
    const frameBox = boxOf(`${drawn}[0]`);

    // A press, a drag and a release: what was drawn is the area, in the pixels of the page; the page hears no click.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", 30, 20, 0);
    await mouse("mousePressed", 30, 20, 1);
    await mouse("mouseMoved", 80, 45, 1);
    await mouse("mouseMoved", 150, 70, 1);
    await mouse("mouseReleased", 150, 70, 0);
    await shown.until(`${fixture}.picks.length === 1`);
    assert.deepEqual(await shown.value(`${fixture}.picks[0]`), { page: "srcdoc", selector: "", tag: "", text: "", rect: { x: 30, y: 20, width: 120, height: 50 } });
    assert.equal(await shown.value(`${inPage}.clicks`), 0, "The page heard no click.");
    // What was drawn stays shown until the window ends the mode, and follows the page when it scrolls.
    assert.deepEqual(await shown.value(frameBox), [30, 20, 120, 50]);
    await shown.evaluate(`${inPage}.scrollTo(0, 10)`);
    await shown.until(`Math.round(${drawn}[0].getBoundingClientRect().top) === 10`);
    await shown.evaluate(`${inPage}.scrollTo(0, 0); ${fixture}.bridge.pickMode(false)`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);

    // The page scrolls while the person draws: where they pressed stays where it was in the page.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", 30, 20, 0);
    await mouse("mousePressed", 30, 20, 1);
    await mouse("mouseMoved", 90, 40, 1);
    await shown.evaluate(`${inPage}.scrollTo(0, 100)`);
    await shown.until(`${inPage}.scrollY === 100`);
    await mouse("mouseMoved", 150, 70, 1);
    await mouse("mouseReleased", 150, 70, 0);
    await shown.until(`${fixture}.picks.length === 2`);
    assert.deepEqual(await shown.value(`${fixture}.picks[1].rect`), { x: 30, y: 20, width: 120, height: 150 });
    await shown.evaluate(`${inPage}.scrollTo(0, 0); ${fixture}.bridge.pickMode(false)`);

    // The person lets go outside the frame of the page. Where the release reaches the page (the pointer is followed
    // once it draws), the area is what they drew; where it does not, as in a browser that is driven, the press drew
    // nothing: once the pointer is back without a button, nothing stays drawn. Either way the page heard no click.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", 500, 300, 0);
    await mouse("mousePressed", 500, 300, 1);
    await mouse("mouseMoved", 560, 340, 1);
    await shown.until(`${drawn}.length === 1`);
    await mouse("mouseMoved", 640, 380, 1);
    await mouse("mouseReleased", 640, 380, 0);
    await mouse("mouseMoved", 300, 200, 0);
    await mouse("mouseMoved", 302, 202, 0);
    // (What is drawn then is no longer the area: nothing, or the frame around the element under the pointer.)
    await shown.until(`${fixture}.picks.length === 3 || ${drawn}.length === 0 || ![60, 140].includes(Math.round(${drawn}[0].getBoundingClientRect().width))`);
    const outside = await shown.value<{ rect: object } | null>(`${fixture}.picks[2] ?? null`);
    if (outside) assert.deepEqual(outside.rect, { x: 500, y: 300, width: 140, height: 80 });
    assert.equal(await shown.value(`${inPage}.clicks`), 0);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    const picked = await shown.value<number>(`${fixture}.picks.length`);

    // A press that comes back to where it started drew nothing: no area, and the click that follows chooses the
    // element under the pointer, as any click does.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    const title = await shown.value<{ x: number; y: number }>(`(() => { const box = ${inPage}.document.querySelector("#title").getBoundingClientRect(); return { x: box.left + 5, y: box.top + 5 }; })()`);
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await mouse("mouseMoved", title.x + 60, title.y + 30, 1);
    await mouse("mouseMoved", title.x + 2, title.y + 1, 1);
    await mouse("mouseReleased", title.x + 2, title.y + 1, 0);
    await shown.until(`${fixture}.picks.length === ${picked + 1}`);
    assert.deepEqual(await shown.value(`[${fixture}.picks.at(-1).selector, ${fixture}.picks.at(-1).tag, ${inPage}.clicks]`), ["#title", "h1", 0]);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    // Once the window ended the mode, the page has its clicks again.
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await mouse("mouseReleased", title.x, title.y, 0);
    await shown.until(`${inPage}.clicks === 1`);
    assert.equal(await shown.value(`${fixture}.picks.length`), picked + 1, "No pick without the mode.");
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});
