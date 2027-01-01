import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "./browserTarget";
import { withSessionWindow } from "./sessionWindowHarness";
import { testLimit } from "./testTime";

// The window itself (main.tsx) over an isolated host, with the buttons of the title bar always shown. Marking the tab
// bars that are the title bar of the window reads the bounds of the dock first, which makes the browser finish the style
// and the layout of the whole page: it is done in the commit that inserts a pane, then only when something changed
// the room of the tab bars, never because the tab strip was rendered.
test("the tab bars are marked when a pane is inserted and when their room changes, not on each render of the tab strip", { skip: !browserExecutable, timeout: testLimit(120_000) }, async () => {
  await withSessionWindow({ settingsFixtureOwned: "true", "codealta.desktop.title-bar-buttons.v1": "always" }, async ({ command, evaluate, until, shown, press, session, title, exceptions }) => {
    const frames = `new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))))`;
    const bars = `[...document.querySelectorAll('.session-dock .flexlayout__tabset_tabbar_outer')]`;
    const crowded = `${bars}.map(bar => bar.hasAttribute('data-titlebar-crowded'))`;
    const more = `document.querySelector('.session-dock .session-tab-more')`;
    const key = async (name: string, code: number) => {
      for (const type of ["rawKeyDown", "keyUp"]) await command("Input.dispatchKeyEvent", { type, key: name, code: name, windowsVirtualKeyCode: code });
    };

    await until(`!!${session("two")} && ${session("one")}.getAttribute('aria-pressed')==='true'`, "the selected project with session one open");
    await press(session("two"), 2);
    await shown(["one - Project", "two - Project*"], "two kept tabs");

    // A pane that is new has its bar marked in the commit that inserts its buttons: what is read just after that commit,
    // before any frame, already finds the mark.
    await evaluate(`(() => { window.barsAtInsertion = [];
      new MutationObserver(records => { for (const record of records) for (const node of record.addedNodes) if (node instanceof Element)
        for (const button of node.matches('.session-tab-more') ? [node] : node.querySelectorAll('.session-tab-more'))
          window.barsAtInsertion.push(!!button.closest('.flexlayout__tabset_tabbar_outer')?.hasAttribute('data-neoastra-drag-region'));
      }).observe(document.querySelector('.session-dock'), { childList: true, subtree: true }); })()`);
    await press(title("two - Project"), 1, "right");
    await until(`document.querySelector('.session-tab-popup')`, "the menu of a tab");
    await press(`[...document.querySelectorAll('.session-tab-popup [role="menuitem"]')].find(item => item.textContent.trim() === 'Split right')`);
    await until(`${bars}.length === 2 && ${bars}.every(bar => bar.hasAttribute('data-neoastra-drag-region'))`, "two panes side by side, both bars in the title row");
    assert.deepEqual(await evaluate(`${bars}.map(bar => [bar.hasAttribute('data-titlebar-start'), bar.hasAttribute('data-titlebar-end')])`), [[true, false], [false, true]]);
    const inserted = await evaluate(`window.barsAtInsertion`) as boolean[];
    assert.ok(inserted.length > 0 && inserted.every(Boolean), `the bar of a new pane is marked when its buttons are inserted: ${JSON.stringify(inserted)}`);
    await evaluate(frames);

    // From here every measure of the dock is counted.
    await evaluate(`(() => { const read = Element.prototype.getBoundingClientRect; window.dockMeasures = 0;
      Element.prototype.getBoundingClientRect = function () { if (this.classList.contains('workspace-layout')) window.dockMeasures++; return read.call(this); }; })()`);
    // The menu of a pane, opened and closed with the keyboard, renders the tab strip each time and changes no pane.
    for (let round = 0; round < 3; round++) {
      await evaluate(`${more}.focus()`);
      await key("Enter", 13);
      await until(`document.querySelector('.session-tab-popup')`, "the menu of the pane");
      await key("Escape", 27);
      await until(`!document.querySelector('.session-tab-popup')`, "the menu of the pane closed");
    }
    await evaluate(frames);
    assert.equal(await evaluate(`window.dockMeasures`), 0, "renders of the tab strip that change no pane measure nothing");

    // A bar that goes below the title row is higher, and the panel under it is placed in the same frame: placed by the
    // resize observer of the dock instead, it resizes what the page observes in it, which the browser reports as an error.
    await evaluate(`(() => { window.pageErrors = []; addEventListener('error', event => window.pageErrors.push(event.message)); })()`);

    // The buttons of plugins give the window actions their width, as PluginButtons does: when they take most of the pane
    // under them, its tabs go below the title row, and come back when the buttons are gone. Neither resizes the dock.
    assert.deepEqual(await evaluate(crowded), [false, false]);
    const shell = `document.querySelector('.ide-shell')`;
    const paneWidth = await evaluate(`${bars}[1].closest('.flexlayout__tabset').getBoundingClientRect().width`) as number;
    await evaluate(`${shell}.style.setProperty('--plugin-buttons-width', '${Math.round(paneWidth - 250)}px')`);
    await until(`JSON.stringify(${crowded}) === '[false,true]'`, "the tabs of the pane under the wider window actions go below the title row");
    await evaluate(`${shell}.style.removeProperty('--plugin-buttons-width')`);
    await until(`JSON.stringify(${crowded}) === '[false,false]'`, "the tabs are back in the title row");
    await evaluate(frames);
    assert.deepEqual(await evaluate(`window.pageErrors`), []);
    assert.deepEqual(exceptions, []);
  });
});
