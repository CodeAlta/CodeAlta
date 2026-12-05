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
const ready = `document.getElementById("root")?.dataset.ready === "true"`;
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
    // A page declares a control while it is read, and another set when it is first told its values: what it said
    // first is heard first, and its last declaration is the one that stays.
    const twice = `<script>
      const declare = tweaks => dispatchEvent(new CustomEvent("codealta:tweaks-register", { detail: { tweaks } }));
      declare([{ id: "first", label: "First" }]);
      addEventListener("codealta:tweaks", () => declare([{ id: "second", label: "Second" }]), { once: true });
    </script><p>Page</p>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(twice)})`);
    await shown.until(`${fixture}.documents === 3 && ${fixture}.page.controls.length === 1 && ${fixture}.page.controls[0].id === "second"`);
    await pause();
    assert.deepEqual(await shown.value(`${fixture}.page.controls.map(tweak => tweak.id)`), ["second"]);
    // A page that declares its controls again each time it is told its values comes to rest: a declaration that
    // changes nothing is answered nothing.
    const echoing = `<script>
      window.told = 0;
      const declare = () => dispatchEvent(new CustomEvent("codealta:tweaks-register", { detail: { tweaks: [{ id: "first", label: "First", default: "x" }] } }));
      addEventListener("codealta:tweaks", () => { told++; declare(); });
      declare();
    </script><p>Page</p>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(echoing)})`);
    await shown.until(`${fixture}.documents === 4 && ${fixture}.page.controls.length === 1 && ${inPage}.told >= 2`);
    await new Promise(resolve => setTimeout(resolve, 400));
    const toldThen = await shown.value<number>(`${inPage}.told`);
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await shown.value(`${inPage}.told`), toldThen, "Nothing more is said once nothing changes.");
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("a page asks the plugin its artifact carries, and is answered with what the handler gave or with why not", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  try {
    // A page that asks while it loads (before the window answered its first message) and when it is told to.
    const body = `<script>
      window.answers = [];
      addEventListener("codealta:invoked", event => answers.push(event.detail));
      window.ask = (id, handler, input) => dispatchEvent(new CustomEvent("codealta:invoke", { detail: { id, handler, input } }));
      ask("first", "echo", { rows: [1, 2] });
    </script><p>Page</p>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    await shown.until(`${fixture}.documents === 1 && ${inPage}.answers?.length === 1`);
    assert.deepEqual(await shown.value(`${inPage}.answers[0]`), { id: "first", handler: "echo", ok: true, result: { sent: { rows: [1, 2] } } });
    assert.deepEqual(await shown.value(`${fixture}.calls`), [{ handler: "echo", input: '{"rows":[1,2]}' }]);

    // Without an input; a handler the plugin does not have; a name that is none; and what is not data, which is no call.
    await shown.evaluate(`${inPage}.ask(2, "echo"); ${inPage}.ask(3, "nothing"); ${inPage}.ask(4, "Not A Name"); ${inPage}.ask(5, "echo", { self: ${inPage} })`);
    await shown.until(`${inPage}.answers.length === 5`);
    assert.deepEqual(await shown.value(`${inPage}.answers.slice(1).sort((left, right) => left.id - right.id)`), [
      { id: 2, handler: "echo", ok: true, result: { sent: null } }, { id: 3, handler: "nothing", ok: false, error: "unknown" },
      { id: 4, handler: "Not A Name", ok: false, error: "invalid" }, { id: 5, handler: "echo", ok: false, error: "invalid" },
    ]);
    assert.deepEqual(await shown.value(`${fixture}.calls.map(call => call.handler)`), ["echo", "echo", "nothing"]);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("a page saves a file it made only while the person acts on it, and is told what became of it", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  try {
    // A page with a button that saves, and that also tries by itself when it loads.
    const body = `<button id="save" style="position:absolute;left:20px;top:20px;width:120px;height:40px">Save</button><script>
      window.answers = [];
      addEventListener("codealta:downloaded", event => answers.push(event.detail));
      window.save = (id, name, text) => dispatchEvent(new CustomEvent("codealta:download", { detail: { id, name, text } }));
      save("alone", "rows.csv", "a,b");
      document.querySelector("#save").addEventListener("click", () => save("clicked", "rows.csv", "a,b"));
    </script>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    // By itself the page opens no dialog: nothing is asked of the window.
    await shown.until(`${fixture}.documents === 1 && ${inPage}.answers?.length === 1`);
    assert.deepEqual(await shown.value(`[${inPage}.answers[0], ${fixture}.saves.length]`), [{ id: "alone", saved: false, error: "invalid" }, 0]);

    // The person presses the button: the file is asked for, with the bytes of its text, and the page is told it was saved.
    const at = await shown.value<{ x: number; y: number }>(`(() => { const box = ${fixture}.frame.getBoundingClientRect(); return { x: box.left + ${fixture}.frame.clientLeft, y: box.top + ${fixture}.frame.clientTop }; })()`);
    const press = async () => {
      for (const [type, buttons] of [["mouseMoved", 0], ["mousePressed", 1], ["mouseReleased", 0]] as const)
        await shown.command("Input.dispatchMouseEvent", { type, x: at.x + 60, y: at.y + 40, button: type === "mouseMoved" ? "none" : "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
    };
    await press();
    await shown.until(`${inPage}.answers.length === 2`);
    assert.deepEqual(await shown.value(`[${inPage}.answers[1], ${fixture}.saves]`), [{ id: "clicked", saved: true }, [{ name: "rows.csv", content: "YSxi" }]]);
    // The person closes the dialog: the page is told that too.
    await shown.evaluate(`${fixture}.saved = "cancelled"`);
    await press();
    await shown.until(`${inPage}.answers.length === 3`);
    assert.deepEqual(await shown.value(`${inPage}.answers[2]`), { id: "clicked", saved: false, error: "cancelled" });
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("the elements and the areas the open comments are about are marked on the page, and nothing of the page finds or hides the marks", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  const marks = `${drawn}.filter(box => box.className === "mark" && box.style.display !== "none")`;
  try {
    // (A page whose styles reach everything beside its body: what the helper draws is not one of those.)
    const body = `<style>html > :not(body) { opacity: 0 !important; transform: translateX(10px); visibility: hidden; }</style>
      <h1 id="title">Report</h1><p>One</p><p style="margin-top:40px">Two</p><div id="only">The only div</div><span id="hidden" style="display:none">Not drawn</span>`;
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
    const host = `${inPage}.getComputedStyle(${inPage}.document.querySelector("codealta-overlay"))`;
    assert.deepEqual(await shown.value(`[${host}.opacity, ${host}.visibility, ${host}.transform]`), ["1", "visible", "none"], "The styles of the page do not hide what the helper draws.");
    // The page moves its element without scrolling: the mark is put back on it.
    await shown.evaluate(`${inPage}.document.querySelector("#title").style.marginTop = "60px"`);
    await shown.until(`Math.abs(${marks}[0].getBoundingClientRect().top - ${inPage}.document.querySelector("#title").getBoundingClientRect().top) < 1`);
    // The frame around what the person points at is above the marks, also when the marks are drawn again meanwhile.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    const at = await shown.value<{ x: number; y: number }>(`(() => { const box = ${fixture}.frame.getBoundingClientRect(), title = ${inPage}.document.querySelector("#title").getBoundingClientRect(); return { x: box.left + title.left + 5, y: box.top + title.top + 5 }; })()`);
    await shown.command("Input.dispatchMouseEvent", { type: "mouseMoved", x: at.x, y: at.y, button: "none", buttons: 0 });
    await shown.until(`${drawn}.some(box => box.className !== "mark")`);
    await shown.evaluate(`${fixture}.bridge.markThreads([{ selector: "#title", count: 2 }])`);
    await shown.until(`${drawn}.length === 2`);
    assert.deepEqual(await shown.value(`${drawn}.map(box => [box.className === "mark", box.style.zIndex])`), [[false, "1"], [true, "0"]]);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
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
    // Clicking the pin badge on a marked element reports the thread click to the window without leaking to the page,
    // both while pick mode is off and while pick mode is active.
    await shown.evaluate(`${inPage}.scrollTo(0, 0); ${inPage}.document.querySelector("#title").style.marginTop = "20px"; ${inPage}.window.pageClicks = 0; ${inPage}.document.addEventListener("click", () => { ${inPage}.window.pageClicks++; }); ${fixture}.bridge.markThreads([{ selector: "#title", count: 2 }])`);
    await shown.until(`${marks}.length === 1`);
    const badgePoint = await shown.value<{ x: number; y: number }>(`(() => { const f = ${fixture}.frame.getBoundingClientRect(), b = ${marks}[0].querySelector("span").getBoundingClientRect(); return { x: f.left + b.left + b.width / 2, y: f.top + b.top + b.height / 2 }; })()`);
    const clickBadge = async () => {
      for (const [type, buttons] of [["mouseMoved", 0], ["mousePressed", 1], ["mouseReleased", 0]] as const)
        await shown.command("Input.dispatchMouseEvent", { type, x: badgePoint.x, y: badgePoint.y, button: type === "mouseMoved" ? "none" : "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
    };
    await clickBadge();
    await shown.until(`${fixture}.threadClicks.length === 1`);
    assert.equal(await shown.value(`${fixture}.threadClicks[0].selector`), "#title");
    assert.equal(await shown.value(`${inPage}.window.pageClicks`), 0);
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await clickBadge();
    await shown.until(`${fixture}.threadClicks.length === 2`);
    assert.equal(await shown.value(`${fixture}.picks.length`), 0, "Clicking an existing comment pin while pointing must open its thread instead of starting a new pick.");
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    // The person stops commenting: nothing of the marks stays in the page.
    await shown.evaluate(`${fixture}.bridge.markThreads([])`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});

test("the person points at an element with a click, and at an area with a press and a drag, which the page gets nothing of", { skip: !browserExecutable, timeout: testLimit(120_000) }, async t => {
  const shown = await openReviewPage(new URL("./artifactHelper.mount.tsx", import.meta.url), ready);
  try {
    // A page that counts what it hears of the pointer (of its moves: those of a press), and scrolls one way by touch.
    const body = `<h1 id="title">Report</h1><p>One</p><div style="height:2000px"></div>
      <script>window.heard = { pointerdown: 0, pointerup: 0, mousedown: 0, mouseup: 0, click: 0, drag: 0 };
        for (const type of Object.keys(heard)) document.addEventListener(type, () => { heard[type]++; });
        for (const type of ["pointermove", "mousemove"]) document.addEventListener(type, event => { if (event.buttons & 1) heard.drag++; });
        document.documentElement.style.touchAction = "pan-y"; document.documentElement.style.setProperty("cursor", "grab", "important");</script>`;
    await shown.evaluate(`${fixture}.show(${JSON.stringify(helper)}, ${JSON.stringify(body)})`);
    await shown.until(`${fixture}.documents === 1 && !!${inPage}.document.querySelector("#title")`);
    const at = await shown.value<{ x: number; y: number }>(`(() => { const box = ${fixture}.frame.getBoundingClientRect(); return { x: box.left + ${fixture}.frame.clientLeft, y: box.top + ${fixture}.frame.clientTop }; })()`);
    const mouse = (type: string, x: number, y: number, buttons: number) => shown.command("Input.dispatchMouseEvent", { type, x: at.x + x, y: at.y + y, button: type === "mouseMoved" ? "none" : "left", buttons, clickCount: type === "mouseMoved" ? 0 : 1 });
    const frameBox = boxOf(`${drawn}[0]`);
    const heard = () => shown.value<Record<string, number>>(`${inPage}.heard`);
    const nothing = { pointerdown: 0, pointerup: 0, mousedown: 0, mouseup: 0, click: 0, drag: 0 };
    const touch = () => shown.value<string>(`${inPage}.document.documentElement.style.touchAction`);
    // (What the page set for its pointer, with how much it insists.)
    const cursor = () => shown.value<string>(`(style => style.getPropertyValue("cursor") + " " + style.getPropertyPriority("cursor"))(${inPage}.document.documentElement.style)`);
    const title = await shown.value<{ x: number; y: number }>(`(() => { const box = ${inPage}.document.querySelector("#title").getBoundingClientRect(); return { x: box.left + 5, y: box.top + 5 }; })()`);
    const click = async (x: number, y: number) => { await mouse("mouseMoved", x, y, 0); await mouse("mousePressed", x, y, 1); await mouse("mouseReleased", x, y, 0); };

    // A press, a drag and a release: what was drawn is the area, in the pixels of the page; the page hears nothing
    // of it, not the press, not its moves, not the release, not a click. While the person points, a finger draws
    // and does not scroll; what the page had for that comes back as soon as they chose.
    // (The end of a mode nobody started changes nothing of the page.)
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await pause();
    assert.deepEqual([await touch(), await cursor()], ["pan-y", "grab important"]);
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await shown.until(`${inPage}.document.documentElement.style.touchAction === "none"`);
    assert.equal(await cursor(), "crosshair ");
    await mouse("mouseMoved", 30, 20, 0);
    await mouse("mousePressed", 30, 20, 1);
    await mouse("mouseMoved", 80, 45, 1);
    // (Once it draws, the pointer is followed wherever it goes.)
    assert.equal(await shown.value(`${inPage}.document.documentElement.hasPointerCapture(1)`), true);
    await mouse("mouseMoved", 150, 70, 1);
    await mouse("mouseReleased", 150, 70, 0);
    await shown.until(`${fixture}.picks.length === 1`);
    assert.deepEqual(await shown.value(`${fixture}.picks[0]`), { page: "srcdoc", selector: "", tag: "", text: "", rect: { x: 30, y: 20, width: 120, height: 50 },
      seen: { x: 30, y: 20, width: 120, height: 50 } });
    assert.deepEqual([await heard(), await touch(), await cursor()], [nothing, "pan-y", "grab important"]);
    // What was drawn stays shown until the window ends the mode, and follows the page when it scrolls.
    assert.deepEqual(await shown.value(frameBox), [30, 20, 120, 50]);
    await shown.evaluate(`${inPage}.scrollTo(0, 10)`);
    await shown.until(`Math.round(${drawn}[0].getBoundingClientRect().top) === 10`);
    await shown.evaluate(`${inPage}.scrollTo(0, 0); ${fixture}.bridge.pickMode(false)`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    // The page has its clicks again at once: a click right after the area is the page's.
    await click(title.x, title.y);
    await shown.until(`${inPage}.heard.click === 1`);
    assert.deepEqual(await heard(), { pointerdown: 1, pointerup: 1, mousedown: 1, mouseup: 1, click: 1, drag: 0 });
    await shown.evaluate(`Object.assign(${inPage}.heard, ${JSON.stringify(nothing)})`);

    // The page scrolls while the person draws, and they let go without moving again: where they pressed stays where
    // it was in the page, and where they let go ends the area.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", 30, 20, 0);
    await mouse("mousePressed", 30, 20, 1);
    await mouse("mouseMoved", 90, 40, 1);
    await shown.evaluate(`${inPage}.scrollTo(0, 100)`);
    await shown.until(`${inPage}.scrollY === 100`);
    await mouse("mouseReleased", 90, 40, 0);
    await shown.until(`${fixture}.picks.length === 2`);
    assert.deepEqual(await shown.value(`${fixture}.picks[1].rect`), { x: 30, y: 20, width: 60, height: 120 });
    // (Where it is seen in the frame, which scrolled by a hundred pixels: what a picture of it is taken of.)
    assert.deepEqual(await shown.value(`${fixture}.picks[1].seen`), { x: 30, y: -80, width: 60, height: 120 });
    await shown.evaluate(`${inPage}.scrollTo(0, 0); ${fixture}.bridge.pickMode(false)`);

    // The window ends the mode while the button is down (the person pressed Escape, or the tab went away): the
    // release of that press, and the click that follows it, are not the page's either.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await mouse("mouseMoved", title.x + 60, title.y + 30, 1);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    await mouse("mouseReleased", title.x + 60, title.y + 30, 0);
    await pause();
    assert.deepEqual([await heard(), await shown.value(`${fixture}.picks.length`), await touch()], [nothing, 2, "pan-y"]);
    // The next press is the page's.
    await click(title.x, title.y);
    await shown.until(`${inPage}.heard.click === 1`);
    await shown.evaluate(`Object.assign(${inPage}.heard, ${JSON.stringify(nothing)})`);

    // A press that started before the window asked is the page's own, to its end: its release and the click that
    // follows it choose nothing, and the page hears them (a page that follows a drag is told that it ended).
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await shown.until(`${inPage}.document.documentElement.style.touchAction === "none"`);
    await mouse("mouseReleased", title.x, title.y, 0);
    await shown.until(`${inPage}.heard.click === 1`);
    assert.deepEqual([await shown.value(`${fixture}.picks.length`), await heard()], [2, { pointerdown: 1, pointerup: 1, mousedown: 1, mouseup: 1, click: 1, drag: 0 }]);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await shown.until(`${inPage}.document.documentElement.style.touchAction === "pan-y"`);
    await shown.evaluate(`Object.assign(${inPage}.heard, ${JSON.stringify(nothing)})`);

    // The person lets go outside the frame of the page. Where the release reaches the page, the area is what they
    // drew, up to where they let go. Where it does not (a browser that is driven may not deliver it), the press drew
    // nothing: once the pointer is back without a button, nothing of the area stays and the pointer is let go, and
    // the next press draws its own area. The test says which of the two it saw.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", 500, 300, 0);
    await mouse("mousePressed", 500, 300, 1);
    await mouse("mouseMoved", 560, 340, 1);
    await shown.until(`${drawn}.length === 1 && Math.round(${drawn}[0].getBoundingClientRect().width) === 60`);
    assert.equal(await shown.value(`${inPage}.document.documentElement.hasPointerCapture(1)`), true);
    const releases = await shown.value<number>(`${inPage}.releases`);
    await mouse("mouseMoved", 640, 380, 1);
    await mouse("mouseReleased", 640, 380, 0);
    await pause();
    // (Whether the release came is seen by what was put in the page before the helper, not by what the helper did.)
    const reached = await shown.value<boolean>(`${inPage}.releases > ${releases}`);
    t.diagnostic(reached ? "The release outside the frame reached the page." : "The release outside the frame did not reach the page.");
    if (reached) {
      assert.equal(await shown.value(`${fixture}.picks.length`), 3);
      assert.deepEqual(await shown.value(`${fixture}.picks[2].rect`), { x: 500, y: 300, width: 140, height: 80 });
    } else {
      await mouse("mouseMoved", 300, 200, 0);
      await mouse("mouseMoved", 302, 202, 0);
      // (What is drawn then is the frame around the element under the pointer, not the area.)
      await shown.until(`${drawn}.length === 0 || ![60, 140].includes(Math.round(${drawn}[0].getBoundingClientRect().width))`);
      assert.equal(await shown.value(`${inPage}.document.documentElement.hasPointerCapture(1)`), false, "The pointer is let go.");
      assert.equal(await shown.value(`${fixture}.picks.length`), 2, "Nothing was chosen.");
      // Nothing of that press is left: the next one draws its own area, from where it starts.
      await mouse("mousePressed", 302, 202, 1);
      await mouse("mouseMoved", 340, 230, 1);
      await mouse("mouseMoved", 362, 242, 1);
      await mouse("mouseReleased", 362, 242, 0);
      await shown.until(`${fixture}.picks.length === 3`);
      assert.deepEqual(await shown.value(`${fixture}.picks[2].rect`), { x: 302, y: 202, width: 60, height: 40 });
    }
    assert.deepEqual(await heard(), nothing);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    await shown.until(`!${inPage}.document.querySelector("codealta-overlay")`);
    const picked = await shown.value<number>(`${fixture}.picks.length`);

    // A press that comes back to where it started drew nothing: no area, and where it is let go chooses the element
    // under the pointer, as a press that never moved does.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await mouse("mouseMoved", title.x, title.y, 0);
    await mouse("mousePressed", title.x, title.y, 1);
    await mouse("mouseMoved", title.x + 60, title.y + 30, 1);
    await mouse("mouseMoved", title.x + 2, title.y + 1, 1);
    await mouse("mouseReleased", title.x + 2, title.y + 1, 0);
    await shown.until(`${fixture}.picks.length === ${picked + 1}`);
    assert.deepEqual(await shown.value(`[${fixture}.picks.at(-1).selector, ${fixture}.picks.at(-1).tag]`), ["#title", "h1"]);
    assert.deepEqual(await shown.value(`(pick => [pick.seen.x === pick.rect.x, pick.seen.y === pick.rect.y, pick.seen.width === pick.rect.width])(${fixture}.picks.at(-1))`), [true, true, true]);
    assert.deepEqual(await heard(), nothing);
    assert.equal(await touch(), "pan-y", "An element that is chosen ends the mode in the page too.");
    // The window asks again without having ended the mode: what was chosen before is no longer shown.
    await shown.evaluate(`${fixture}.bridge.pickMode(true)`);
    await shown.until(`${drawn}.length === 0`);
    await shown.evaluate(`${fixture}.bridge.pickMode(false)`);
    // Once the window ended the mode, the page has its clicks again.
    await click(title.x, title.y);
    await shown.until(`${inPage}.heard.click === 1`);
    assert.equal(await shown.value(`${fixture}.picks.length`), picked + 1, "No pick without the mode.");
    assert.deepEqual(shown.errors, [], "The page threw nothing and wrote no error.");
  } finally {
    await shown.close();
  }
});
