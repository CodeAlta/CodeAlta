import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host that says which .NET it runs on: the About page of Settings shows
// the runtime, its folder, the .NET installation and the program, and its copy button copies the details of the page.
test("About shows which .NET the application runs with, and copies the details", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true" }, async ({ command, evaluate, until, session, exceptions }) => {
    const key = async (name: string, code: string, virtual: number, modifiers = 0) => {
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: name, code, windowsVirtualKeyCode: virtual, modifiers });
    };
    const rows = `[...document.querySelectorAll('.about-settings-facts > div')].map(row => [row.querySelector('dt').textContent, row.querySelector('dd').textContent])`;

    await until(`!!${session("one")}`, "the window with its sessions");
    // What is copied is read here: the page of the test has no clipboard of the system to write to.
    await evaluate(`Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: text => { window.copiedDetails = text; return Promise.resolve(); } } })`);
    // Ctrl+G Ctrl+A opens About.
    await key("g", "KeyG", 71, 2);
    await key("a", "KeyA", 65, 2);
    await until(`document.querySelectorAll('.about-settings-facts [data-runtime-fact]').length === 4`, "the About page with the rows of the .NET");
    const shown = await evaluate(rows) as string[][];
    assert.deepEqual(shown.slice(shown.findIndex(row => row[0] === ".NET runtime"), shown.findIndex(row => row[0] === ".NET runtime") + 4), [
      [".NET runtime", "11.0.2"], ["Runtime folder", "/Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.2"],
      [".NET installation", "/Users/me/.dotnet"], ["Executable", "/Users/me/.dotnet/tools/alta"]]);
    // A long path wraps in its row: the list stays within the page.
    assert.equal(await evaluate(`(() => { const list = document.querySelector('.about-settings-facts'); return list.scrollWidth <= list.clientWidth + 1; })()`), true);

    await evaluate(`document.querySelector('.about-settings-card .tool-copy').click()`);
    await until(`typeof window.copiedDetails === 'string'`, "the details copied");
    const copied = (await evaluate(`window.copiedDetails`) as string).split("\n");
    assert.deepEqual(copied.slice(-4), [".NET runtime: 11.0.2", "Runtime folder: /Users/me/.dotnet/shared/Microsoft.NETCore.App/11.0.2",
      ".NET installation: /Users/me/.dotnet", "Executable: /Users/me/.dotnet/tools/alta"]);
    assert.ok(copied.some(line => line.startsWith("Version: ")) && copied.some(line => line.startsWith("Mode: ")), copied.join(" | "));
    assert.deepEqual(exceptions, []);
  }, new URL("./aboutRuntime.neoastra.mount.ts", import.meta.url));
});
