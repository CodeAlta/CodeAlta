import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host that says what it runs on, the second time it is asked: the About page
// of Settings and its clipboard report show the same validated facts, even if an old answer arrives late.
test("About shows what the application runs on, and copies the details", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, session, exceptions }) => {
    const key = async (name: string, code: string, virtual: number, modifiers = 0) => {
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: name, code, windowsVirtualKeyCode: virtual, modifiers });
    };
    const rows = `[...document.querySelectorAll('.about-settings-facts > div[data-system-fact]')].map(row => [row.querySelector('dt').textContent, row.querySelector('dd').textContent])`;
    const executable = `~/.dotnet/tools/${"a-folder-with-a-long-name/".repeat(24)}alta`;

    await until(`!!${session("one")}`, "the window with its sessions");
    // What is copied is read here: the page of the test has no clipboard of the system to write to.
    await evaluate(`Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: text => { window.copiedDetails = text; return Promise.resolve(); } } })`);
    // Ctrl+G Ctrl+A opens About, which asks the host each time: the first question gets no answer.
    const open = async () => {
      await key("g", "KeyG", 71, 2);
      await key("a", "KeyA", 65, 2);
      await until(`!!document.querySelector('.about-settings-facts')`, "the About page");
    };
    await until("aboutRuntimeFixture.runtimeChecks === 1", "failed startup runtime check");
    await open();
    await until("aboutRuntimeFixture.runtimeChecks === 2", "runtime check retried");
    await until(`aboutRuntimeFixture.asked === 1`, "the host asked");
    assert.deepEqual(await evaluate(rows), []);
    await evaluate(`document.querySelector('button[aria-label="Close settings"]').click()`);
    await until(`!document.querySelector('.about-settings-facts')`, "Settings closed");
    await open();
    await until(`${rows}.length === 3`, "the rows, once the host answered");
    await evaluate("aboutRuntimeFixture.release()");
    assert.equal(await evaluate("aboutRuntimeFixture.runtimeChecks"), 2, "a successful check is not repeated");
    // The version is the one of the preview, not the three numbers it shares with the release.
    assert.deepEqual(await evaluate(rows), [[".NET runtime", ".NET 11.0.0-rc.1.25451.107"], [".NET installation", "~/.dotnet"], ["Executable", executable]]);
    // Each fact has a row as wide as the list, whatever the others hold. The path of the program is longer than the page is
    // wide: it is shown whole, on several lines, within the list.
    await until(`(() => { const list = document.querySelector('.about-settings-facts'), facts = [...list.querySelectorAll('div[data-system-fact] dd')];
      // The lines of a text are the boxes of its range, one for each line it takes.
      const lines = fact => { const range = document.createRange(); range.selectNodeContents(fact); return new Set([...range.getClientRects()].map(box => Math.round(box.top))).size; };
      const box = list.getBoundingClientRect(), text = document.createRange(); text.selectNodeContents(facts[2]);
      return new Set([...list.children].map(row => Math.round(row.getBoundingClientRect().width))).size === 1 && list.scrollWidth <= list.clientWidth + 1 && [...text.getClientRects()].every(line => line.right <= box.right + 1) && lines(facts[1]) === 1 && lines(facts[2]) > 1; })()`,
      "rows of one width, the long path on several lines within the list, and the short one on one line");

    await evaluate(`document.querySelector('.about-settings-card .tool-copy').click()`);
    await until(`typeof window.copiedDetails === 'string'`, "the details copied");
    assert.equal(await evaluate(`window.copiedDetails`), ["CodeAlta: 5.5.0", ".NET runtime: .NET 11.0.0-rc.1.25451.107", ".NET installation: ~/.dotnet", `Executable: ${executable}`].join("\n"));
    await evaluate(`document.querySelector('button[aria-label="Close settings"]').click()`);
    await until(`!document.querySelector('.about-settings-facts')`, "Settings closed");
    await open();
    await until("aboutRuntimeFixture.asked === 3", "refreshing");
    assert.deepEqual(await evaluate(rows), []);
    assert.equal(await evaluate("document.querySelector('.about-settings-card .tool-copy').disabled"), true);
    await evaluate("aboutRuntimeFixture.release()");
    await until("!document.querySelector('.about-settings-card .tool-copy').disabled", "refresh failed");
    assert.deepEqual(await evaluate(rows), []);
    assert.deepEqual(exceptions, []);
  }, new URL("./aboutRuntime.neoastra.mount.ts", import.meta.url));
});
