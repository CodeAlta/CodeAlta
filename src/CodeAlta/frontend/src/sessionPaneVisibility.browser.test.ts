import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

test("a hidden session unmounts, ignores late history and keeps its tab indicators", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", navigationFixture: "loading" }, async ({ command, evaluate, until, press, session, title, exceptions }) => {
    const reads = "settingsShellFixture.historyCalls.filter(request => request.sessionId === 'one').length";
    const tab = `${title("one - Project")}.closest('[role=tab]')`;
    await until(`${reads} > 0 && !!document.querySelector('.history')`, "the first transcript is waiting for history");
    await evaluate("window.firstHistory = document.querySelector('.history'); document.querySelector('.timeline-scroll').focus()");
    const modifiers = process.platform === "darwin" ? 4 : 2;
    for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "f", code: "KeyF", windowsVirtualKeyCode: 70, modifiers });
    await until("!!document.querySelector('.find-in-page input')", "in-pane search open");
    await press(session("two"), 2);
    await until("!firstHistory.isConnected && !!document.activeElement?.closest('#session-prompt')", "only the visible prompt has focus");
    const count = await evaluate(reads);
    await evaluate("localStorage.setItem('navigationFixture','tabs'); settingsShellFixture.releaseHistory()");
    await until("document.querySelector('.history')?.textContent.includes('persisted-User-two')", "the visible history settles");
    assert.equal(await evaluate("firstHistory.textContent.includes('persisted-User-one')"), false);
    await evaluate("spacesFixture.sessions = [{ sessionId: 'one', projectId: 'project', waiting: true, unread: true }]");
    await until(`${tab}.querySelector('.waiting-badge')`, "the hidden session waits");
    await evaluate("spacesFixture.sessions[0].waiting = false");
    await until(`${tab}.querySelector('.session-unread')`, "the hidden session is unread");
    assert.equal(await evaluate(reads), count, "indicator changes did not read the transcript");
    assert.equal(await evaluate("document.querySelectorAll('.history').length"), 1);

    await press(title("one - Project"));
    await until("document.querySelector('.history')?.textContent.includes('persisted-User-one') && !!document.activeElement?.closest('#session-prompt')", "fresh transcript and focus");
    assert.equal(await evaluate("firstHistory === document.querySelector('.history')"), false);
    assert.equal(await evaluate("!!document.querySelector('.find-in-page input')"), false, "in-pane search was reset");
    assert.deepEqual(exceptions, []);
  }, new URL("./spaces/spaces.neoastra.mount.ts", import.meta.url));
});

test("a hidden plugin draft persists, and switching tabs does not cancel its subsequent Send", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, press, session, title, exceptions }) => {
    await until(`!!${session("one")} && !!document.querySelector('#session-prompt')`, "first session ready");
    await evaluate("retentionPlugins.allowRuntime()");
    await press(session("two"), 2);
    await until(`!!${title("one - Project")} && ${session("two")}.getAttribute('aria-pressed') === 'true'`, "first tab hidden");
    await evaluate("retentionPlugins.emit({kind:'draft',sessionId:'one',text:'Send this once'})");
    await until("localStorage.getItem('codealta.desktop.prompt.one') === 'Send this once'", "plugin draft saved before headless composer leaves");
    assert.equal(await evaluate("document.querySelectorAll('.history').length"), 1);
    await press(title("one - Project"));
    await until("!!document.activeElement?.closest('#session-prompt') && document.querySelector('#session-prompt .view-lines')?.textContent.replaceAll('\\u00a0',' ').includes('Send this once')", "reopened draft");
    for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: "Enter", code: "Enter", windowsVirtualKeyCode: 13 });
    await until("retentionPlugins.sends.length === 1", "Send in flight");
    await press(title("two - Project"));
    await until(`${session("two")}.getAttribute('aria-pressed') === 'true'`, "switched before admission");
    assert.equal(await evaluate("retentionPlugins.sends[0].signal.aborted"), false);
    await evaluate("retentionPlugins.accept(0, true)");
    await until("!localStorage.getItem('codealta.desktop.prompt.one')", "accepted Send cleared its own hidden draft");
    await press(title("one - Project"));
    await until("!!document.activeElement?.closest('#session-prompt')", "composer available again");
    assert.equal(await evaluate("document.querySelector('#session-prompt .view-lines')?.textContent.includes('once')"), false);
    assert.deepEqual(exceptions, []);
  }, new URL("./sessionRetention.neoastra.mount.ts", import.meta.url));
});
