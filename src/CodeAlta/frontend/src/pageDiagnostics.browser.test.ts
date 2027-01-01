import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

const bridge = new URL("./pageDiagnostics.neoastra.mount.ts", import.meta.url);

// The window itself (main.tsx) over an isolated host: what fails in the page reaches the log, and marks Settings.
test("an error, and a window that stops drawing, mark Settings until the log is opened", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", settingsFixtureLogsOk: "true" }, async ({ command, evaluate, until, press, session }) => {
    const settings = `document.querySelector('button.activity-settings')`, dot = `document.querySelector('.activity-settings .log-error-dot')`;
    const reports = (level: string) => `pageDiagnostics.reports.filter(report => report.level === ${JSON.stringify(level)}).map(report => report.message)`;
    await until(`!!${session("one")}`, "the window");
    assert.equal(await evaluate(`!!${dot}`), false);

    // An error nothing catches.
    await evaluate(`void setTimeout(() => { throw new RangeError("fixture failure"); })`);
    await until(`${reports("error")}.some(text => text.startsWith("Uncaught error: RangeError: fixture failure | at "))`, "the error in the log");
    await until(`!!${dot} && ${settings}.getAttribute("aria-label").includes("New errors in the log")`, "the mark of Settings");
    await press(settings);
    await until(`!!document.querySelector('[data-settings-section="logs"] .log-error-dot')`, "the mark of the page of the log");
    await evaluate("Object.defineProperty(document, 'hasFocus', { configurable: true, value: () => false })");
    await press(`document.querySelector('[data-settings-section="logs"]')`);
    await until(`!!document.querySelector('.logs-view .log-line')`, "a background read");
    assert.equal(await evaluate(`!!${dot}`), true);
    await evaluate("delete document.hasFocus; window.dispatchEvent(new Event('focus'))");
    await until(`document.querySelector('.settings-dialog-content h1')?.textContent === "Application Logs" && !document.querySelector('.log-error-dot')`, "no mark once the log is open");
    await press(`document.querySelector('[data-settings-section="about"]')`);
    await until(`[...document.querySelectorAll('[data-system-fact] dd')].some(fact => fact.textContent === "webkitgtk 2.54.5")`, "the system on the About page");
    await press(`document.querySelector('button[aria-label="Close settings"]')`);
    await until(`!document.querySelector('.settings-dialog') && !${dot}`, "Settings closed");

    // The web view stops drawing, and the user presses something.
    await evaluate("pageDiagnostics.draw(false)");
    await command("Input.dispatchMouseEvent", { type: "mouseMoved", x: 700, y: 400 });
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: "Shift", code: "ShiftLeft", windowsVirtualKeyCode: 16 });
    await until(`${reports("error")}.some(text => text.startsWith("The window stopped drawing"))`, "the stall in the log");
    await evaluate("pageDiagnostics.draw(true)");
    await until(`${reports("information")}.some(text => text.startsWith("The window draws again"))`, "its end in the log");
    await until(`!!${dot}`, "the mark of Settings again");
  }, bridge);
});
