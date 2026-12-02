import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "./statistics/browserHarness";
import { testLimit } from "./testTime";

const options = { entry: "../appToaster.mount.tsx", fixture: "toasterFixture" };
const f = "window.toasterFixture";
const pause = (milliseconds: number) => new Promise(resolve => setTimeout(resolve, milliseconds));

test("A keyed toast said again before the first one is on screen replaces it", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // A session cleanup reports "running" and, a few microtasks later, its outcome: both reach the toaster before it has
    // rendered the first. The second must replace the first, not stand beside it: a "running" notice never expires.
    await page.evaluate(`${f}.show({ message: "running", timeout: 0 }, "job"); ${f}.show({ message: "running 55 of 55", timeout: 0 }, "job"); ${f}.show({ message: "done", timeout: 0 }, "job")`);
    await page.until(`${f}.messages().includes("done")`, "the last message");
    await pause(600);
    assert.deepEqual(await page.evaluate<string[]>(`${f}.messages()`), ["done"]);
  }, options);
});

test("A keyed toast replaced by its outcome expires with it", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`${f}.show({ message: "running", timeout: 0 }, "job"); ${f}.show({ message: "done", timeout: 300 }, "job")`); // not a limit: the time of the toast
    await page.until(`${f}.messages().length === 0`, "the outcome to expire and nothing else of the key to stay");
  }, options);
});

test("Keyed toasts replace in place, stay apart by key, and a dismissed key shows again", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`${f}.show({ message: "a 1", timeout: 0 }, "a"); ${f}.show({ message: "b 1", timeout: 0 }, "b")`);
    await page.until(`${f}.messages().length === 2`, "both toasts");
    // The toast is in the toaster now: the next message takes its place without waiting for anything.
    await page.evaluate(`${f}.show({ message: "a 2", timeout: 0 }, "a")`);
    await page.until(`${f}.messages().includes("a 2")`, "the message of a to be replaced");
    assert.deepEqual([...await page.evaluate<string[]>(`${f}.messages()`)].sort(), ["a 2", "b 1"]);

    await page.evaluate(`${f}.dismiss("a")`);
    await page.until(`!${f}.messages().includes("a 2") && ${f}.messages().includes("b 1")`, "a to go and b to stay");
    await page.evaluate(`${f}.show({ message: "a 3", timeout: 0 }, "a"); ${f}.show({ message: "a 4", timeout: 0 }, "a")`);
    await page.until(`${f}.messages().includes("a 4")`, "the key to show again");
    await pause(300);
    assert.deepEqual([...await page.evaluate<string[]>(`${f}.messages()`)].sort(), ["a 4", "b 1"]);
  }, options);
});

test("A toast is above a window of the app and can be clicked there, and goes back to the page once it closes", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // A window of the app is a modal <dialog>: above any z-index, and the rest of the page is inert under it.
    await page.evaluate(`(() => { const d = document.createElement("dialog"); d.id = "window"; d.style.cssText = "width: 100vw; height: 100vh; max-width: none; max-height: none; margin: 0; padding: 0; border: 0";
      d.innerHTML = '<header class="app-window-titlebar" style="display: flex; justify-content: flex-end; height: 44px; margin-top: 30px"><button id="close-window">Close</button></header>';
      document.body.append(d); d.showModal(); window.acted = 0; })()`);
    await page.evaluate(`${f}.show({ message: "pc-ai asks to join", timeout: 0, action: { text: "Approve", onClick: () => { window.acted++; } } }, "join")`);
    await page.until(`${f}.messages().includes("pc-ai asks to join")`, "the toast");
    const hit = `(() => { const button = [...document.querySelectorAll(".app-toaster .bp6-toast .bp6-button")].find(b => b.textContent === "Approve");
      const r = button.getBoundingClientRect(); const top = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2); return !!top && button.contains(top); })()`;
    await page.until(hit, "the button of the toast to be what a press there reaches, not the window");
    // At the top right of the window, as wide as a toast is.
    const box = await page.evaluate<{ left: number; right: number; width: number; viewport: number }>(`(() => { const r = document.querySelector(".app-toaster .bp6-toast").getBoundingClientRect();
      return { left: r.left, right: r.right, width: r.width, viewport: innerWidth }; })()`);
    assert.ok(box.width > 200 && box.right > box.viewport - 40 && box.left > box.viewport / 3, JSON.stringify(box));
    // The title bar of the window keeps its buttons: the toasts start below it.
    assert.equal(await page.evaluate<boolean>(`(() => { const close = document.getElementById("close-window").getBoundingClientRect();
      return document.elementFromPoint(close.left + close.width / 2, close.top + close.height / 2)?.id === "close-window"; })()`), true);
    // The layer over the window lets a press beside the toasts reach the window.
    assert.equal(await page.evaluate<string>(`document.elementFromPoint(20, innerHeight - 20)?.id ?? ""`), "window");
    await page.evaluate(`document.elementFromPoint(...(() => { const r = document.querySelector(".app-toaster .bp6-toast .bp6-button").getBoundingClientRect(); return [r.left + 4, r.top + 4]; })()).click()`);
    assert.equal(await page.evaluate<number>("window.acted"), 1);

    await page.evaluate(`${f}.show({ message: "still here", timeout: 0 }, "kept")`);
    // On screen before the window closes: the layer goes back to the page at once, and React renders a toast later.
    await page.until(`${f}.messages().includes("still here")`, "the toast kept over the window");
    await page.evaluate(`document.getElementById("window").close()`);
    await page.until(`document.querySelector(".app-toaster-layer")?.parentElement === document.body && document.querySelector(".app-toaster-layer").matches(":popover-open")`,
      "the toasts to go back to the page with the window closed");
    assert.ok(await page.evaluate<boolean>(`${f}.messages().includes("still here")`));
  }, options);
});

test("Toasts stay in the part of the window a native view leaves free", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`${f}.show({ message: "beside the view", timeout: 0 }, "beside")`);
    await page.until(`${f}.messages().includes("beside the view")`, "the toast");
    // Set on the toaster, as the native views do: on the root element it would style the whole document again.
    await page.evaluate(`(() => { const toaster = document.querySelector(".app-toaster.bp6-toast-container"); toaster.style.setProperty("--native-view-toast-left", "0px"); toaster.style.setProperty("--native-view-toast-right", Math.round(innerWidth / 2) + "px"); })()`);
    await page.until(`document.querySelector(".app-toaster .bp6-toast").getBoundingClientRect().right <= innerWidth / 2 + 1`, "the toast to end where the native view starts");
  }, options);
});

test("Toasts that pass give way to the next ones; toasts kept until closed are never taken away and wait for room", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    // Notices that came while the user was away stay; a burst of passing toasts keeps the four newest of them.
    await page.evaluate(`${f}.show({ message: "kept 1", timeout: 0 }, "k1"); ${f}.show({ message: "kept 2", timeout: 0 });
      for (let n = 1; n <= 6; n++) ${f}.show({ message: "pass " + n, timeout: 60000 })`); // not a limit: the time of the toasts
    await page.until(`${f}.messages().includes("pass 6") && !${f}.messages().includes("pass 2")`, "the newest passing toasts");
    await pause(300);
    assert.deepEqual([...await page.evaluate<string[]>(`${f}.messages()`)].sort(), ["kept 1", "kept 2", "pass 3", "pass 4", "pass 5", "pass 6"]);

    // Past the limit of the kept toasts, the next ones wait: one that is closed shows the oldest that waits.
    await page.evaluate(`for (let n = 3; n <= 12; n++) ${f}.show({ message: "kept " + n, timeout: 0 })`);
    await page.until(`${f}.messages().filter(m => m.startsWith("kept")).length === 10`, "ten kept toasts");
    await pause(300);
    const kept = async () => (await page.evaluate<string[]>(`${f}.messages()`)).filter(m => m.startsWith("kept"));
    assert.deepEqual((await kept()).length, 10);
    assert.ok(!(await kept()).includes("kept 11"), "kept 11 waits");
    await page.evaluate(`${f}.dismiss("k1")`);
    await page.until(`${f}.messages().includes("kept 11") && !${f}.messages().includes("kept 1")`, "the oldest kept toast that waits to show");
    assert.ok(!(await kept()).includes("kept 12"), "kept 12 still waits");
  }, options);
});

test("A toast without a key is a toast of its own", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  await withCanvas(async page => {
    await page.evaluate(`${f}.show({ message: "one", timeout: 0 }); ${f}.show({ message: "one", timeout: 0 })`);
    await page.until(`${f}.messages().length === 2`, "two toasts");
  }, options);
});
