import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host that says which .NET it runs on, the second time it is asked: the
// About page of Settings shows the runtime, its folder, the .NET installation and the program, and its copy button
// copies the details of the page.
test("About shows which .NET the application runs with, and copies the details", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, session, exceptions }) => {
    const key = async (name: string, code: string, virtual: number, modifiers = 0) => {
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: name, code, windowsVirtualKeyCode: virtual, modifiers });
    };
    const rows = `[...document.querySelectorAll('.about-settings-facts > div[data-runtime-fact]')].map(row => [row.querySelector('dt').textContent, row.querySelector('dd').textContent])`;
    const executable = `/Users/me/.dotnet/tools/${"a-folder-with-a-long-name/".repeat(24)}alta`;

    await until(`!!${session("one")} && aboutRuntimeFixture.asked === 1`, "the window with its sessions, the host asked once and without an answer");
    // What is copied is read here: the page of the test has no clipboard of the system to write to.
    await evaluate(`Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: text => { window.copiedDetails = text; return Promise.resolve(); } } })`);
    // Ctrl+G Ctrl+A opens About, which asks the host again: its first question got no answer.
    await key("g", "KeyG", 71, 2);
    await key("a", "KeyA", 65, 2);
    await until(`!!document.querySelector('.about-settings-facts')`, "the About page");
    await until(`${rows}.length === 4`, "the rows of the .NET, once the host answered");
    assert.equal(await evaluate(`aboutRuntimeFixture.asked`), 2);
    // The version is the one of the preview, not the three numbers it shares with the release.
    assert.deepEqual(await evaluate(rows), [[".NET runtime", "11.0.0-rc.1.25451.107"], ["Runtime folder", "/Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107"],
      [".NET installation", "/Users/me/.dotnet"], ["Executable", executable]]);
    // The path of the program is longer than the page is wide: it is shown whole, on several lines, within the list.
    const layout = await evaluate(`(() => { const list = document.querySelector('.about-settings-facts'), facts = [...list.querySelectorAll('div[data-runtime-fact] dd')];
      // The lines of a text are the boxes of its range, one for each line it takes.
      const lines = fact => { const range = document.createRange(); range.selectNodeContents(fact); return new Set([...range.getClientRects()].map(box => Math.round(box.top))).size; };
      const box = list.getBoundingClientRect(), text = document.createRange(); text.selectNodeContents(facts[3]);
      return { fits: list.scrollWidth <= list.clientWidth + 1, inside: [...text.getClientRects()].every(line => line.right <= box.right + 1), short: lines(facts[2]), long: lines(facts[3]) }; })()`) as
      { fits: boolean; inside: boolean; short: number; long: number };
    assert.deepEqual({ ...layout, long: layout.long > 1 }, { fits: true, inside: true, short: 1, long: true }, JSON.stringify(layout));

    await evaluate(`document.querySelector('.about-settings-card .tool-copy').click()`);
    await until(`typeof window.copiedDetails === 'string'`, "the details copied");
    const copied = (await evaluate(`window.copiedDetails`) as string).split("\n");
    assert.deepEqual(copied.slice(-4), [".NET runtime: 11.0.0-rc.1.25451.107", "Runtime folder: /Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.0-rc.1.25451.107",
      ".NET installation: /Users/me/.dotnet", `Executable: ${executable}`]);
    assert.ok(copied.some(line => line.startsWith("Version: ")) && copied.some(line => line.startsWith("Mode: ")), copied.join(" | "));
    assert.deepEqual(exceptions, []);
  }, new URL("./aboutRuntime.neoastra.mount.ts", import.meta.url));
});
