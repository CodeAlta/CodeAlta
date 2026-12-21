import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { ctrl, openReviewPage, shift, type Point } from "./reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;

type Box = { top: number; height: number } | null;

// The review of the changes as the Changes tab draws it: real Monaco diffs with their comment layers, the view of all
// files and the whole tab, over a reviews hub whose host is in memory, driven with the mouse and the keys of the page.
test("the review of the changes is written and shown in the diffs of the Changes tab", { skip: !edge, timeout: testLimit(240_000) }, async t => {
  const page = await openReviewPage(new URL("./diffReview.mount.tsx", import.meta.url), "!!window.diffReviewFixture", new URL("../demo-api.ts", import.meta.url));
  const { command, evaluate, value, until, frames, click, clickOn, key, type } = page;
  const f = "diffReviewFixture";
  // A key of the review (a letter), typed as the keyboard does.
  const press = async (letter: string) => {
    const code = letter.toUpperCase().charCodeAt(0);
    await command("Input.dispatchKeyEvent", { type: "keyDown", key: letter, code: `Key${letter.toUpperCase()}`, text: letter, unmodifiedText: letter, windowsVirtualKeyCode: code, nativeVirtualKeyCode: code });
    await command("Input.dispatchKeyEvent", { type: "keyUp", key: letter, code: `Key${letter.toUpperCase()}`, windowsVirtualKeyCode: code, nativeVirtualKeyCode: code });
  };
  try {
    const glyph = (side: "old" | "new", line: number) => value<Point>(`${f}.glyph("${side}", ${line})`);
    const tops = (side: "old" | "new", ...lines: number[]) => value<(number | null)[]>(`[${lines.join(",")}].map(line => ${f}.lineTop("${side}", line))`);
    const zone = (side: "old" | "new", id: string | null) => value<Box>(`${f}.zone("${side}", ${JSON.stringify(id)})`);
    const composer = `document.querySelector("#diff .review-zone .review-editor textarea")`;
    const composerFocused = `!!${composer} && document.activeElement === ${composer}`;
    const focusShown = `[document.activeElement?.tagName, document.activeElement?.className, ${composer}?.getAttribute("aria-label")]`;
    const threadOf = (id: string) => value<Record<string, unknown> | null>(`${f}.server.threads.find(thread => thread.id === ${JSON.stringify(id)}) ?? null`);
    // A zone is under its line: its top is the bottom of the line (20 pixels high).
    const under = (side: "old" | "new", id: string | null, line: number) =>
      until(`${f}.zone("${side}", ${JSON.stringify(id)})?.top === ${f}.lineTop("${side}", ${line}) + 20`, `[${f}.zone("${side}", ${JSON.stringify(id)}), ${f}.lineTop("${side}", ${line})]`);
    // Writes a comment in the composer that has the keyboard, and waits for its thread on the host.
    const write = async (text: string, id: string) => {
      await type(text);
      await key("Enter", ctrl);
      await until(`${f}.server.threads.some(thread => thread.id === "${id}") && ${f}.state.threads.some(thread => thread.id === "${id}")`);
    };

    await t.test("a click on the glyph margin of either side opens a composer there, Ctrl+Enter writes a thread of that side, and both sides stay in line", async () => {
      await evaluate(`${f}.show("diff")`);
      await until(`${f}.state.editors && ${f}.state.editors.diff.getLineChanges()?.length === 3`, "null", testLimit(10_000));
      await frames();
      // Registered with the review (twice: StrictMode mounts the effects again).
      assert.deepEqual(await value(`[...new Set(${f}.state.calls)]`), ["register:src/file.txt"]);
      assert.equal(await value(`${f}.state.inline.at(-1)`), false);

      await click(await glyph("old", 51));
      await until(composerFocused, focusShown);
      await under("old", null, 51);
      assert.equal(await value(`${composer}.getAttribute("aria-label")`), "Comment on line 51 of file.txt");
      await write("On the old side", "c1");
      assert.deepEqual(await threadOf("c1").then(thread => thread && [thread.target, thread.path, thread.side, thread.startLine, thread.endLine, thread.body]),
        ["changes", "src/file.txt", "old", 51, 51, "On the old side"]);
      // The host was asked for a comment on the file of the diff.
      assert.deepEqual(await value(`${f}.server.asked.filter(entry => entry.call === "add")`),
        [{ call: "add", path: "src/file.txt", startLine: 51, endLine: 51, body: "On the old side", suggestion: null }]);
      await until(`!${composer}`);
      await under("old", "c1", 51);
      // The old side's card says it is on the old side.
      assert.match(await value<string>(`document.querySelector('#diff [data-thread-id="c1"] .review-card-head span').textContent`), /line 51 \(old\)/);

      await click(await glyph("new", 51));
      await until(composerFocused, focusShown);
      await under("new", null, 51);
      await write("On the new side", "c2");
      assert.deepEqual(await threadOf("c2").then(thread => thread && [thread.path, thread.side, thread.startLine, thread.endLine]), ["src/file.txt", "new", 51, 51]);
      await until(`!${composer}`);
      await under("new", "c2", 51);
      await under("old", "c1", 51);
      // Each card is in the editor of its side only.
      assert.deepEqual(await value(`[...document.querySelectorAll("#diff [data-thread-id]")].map(card => [card.dataset.threadId, !!card.closest(".editor.original"), !!card.closest(".editor.modified")])`),
        [["c1", true, false], ["c2", false, true]]);
      // Below the two cards, both sides are in line again, and so are their contents.
      await frames();
      assert.deepEqual(await tops("old", 52, 53, 55), await tops("new", 52, 53, 55));
      assert.equal(await value(`${f}.state.editors.original.getContentHeight() === ${f}.state.editors.modified.getContentHeight()`), true);
      // The lines of each thread are marked in the glyph margin of their side.
      assert.equal(await value(`[...document.querySelectorAll("#diff .editor.original .review-glyph-thread")].some(node => Math.round(node.getBoundingClientRect().top) === ${f}.lineTop("old", 51))`), true);
      assert.equal(await value(`[...document.querySelectorAll("#diff .editor.modified .review-glyph-thread")].some(node => Math.round(node.getBoundingClientRect().top) === ${f}.lineTop("new", 51))`), true);
    });

    await t.test("a click and then a Shift-click on the glyph margin of a side comment the range of lines between them", async () => {
      await click(await glyph("new", 47));
      await until(composerFocused, focusShown);
      await click(await glyph("new", 49), shift);
      await until(`${composer}?.getAttribute("aria-label") === "Comment on lines 47 to 49 of file.txt"`, `${composer}?.getAttribute("aria-label")`);
      await until(composerFocused, focusShown);
      await under("new", null, 49);
      await write("A range", "c3");
      assert.deepEqual(await threadOf("c3").then(thread => thread && [thread.side, thread.startLine, thread.endLine]), ["new", 47, 49]);
      await under("new", "c3", 49);
      // Its editor is closed and the diff drawn again before the old side is clicked: a click made meanwhile misses its line.
      await until(`!${composer}`);
      await frames();

      // The same on the old side, upwards.
      await click(await glyph("old", 49));
      await until(composerFocused, focusShown);
      await click(await glyph("old", 48), shift);
      await until(`${composer}?.getAttribute("aria-label") === "Comment on lines 48 to 49 of file.txt"`, `${composer}?.getAttribute("aria-label")`);
      await write("An old range", "c4");
      assert.deepEqual(await threadOf("c4").then(thread => thread && [thread.side, thread.startLine, thread.endLine]), ["old", 48, 49]);
      await under("old", "c4", 49);
      await frames();
      assert.deepEqual(await tops("old", 50, 53), await tops("new", 50, 53));
    });

    await t.test("in one column, the threads of the old side are listed above the diff, and Show side by side draws them again", async () => {
      await evaluate(`${f}.state.set({ sideBySide: false })`);
      await until(`${f}.state.inline.at(-1) === true`);
      await frames();
      // The new side's threads are still drawn under their lines.
      await under("new", "c2", 51);
      await under("new", "c3", 49);
      // The old side's are not in the diff, but in the notes, with their cards.
      assert.deepEqual(await value(`[...document.querySelectorAll("#diff [data-thread-id]")].map(card => card.dataset.threadId).sort()`), ["c2", "c3"]);
      // In line order: c4 (lines 48-49) before c1 (line 51).
      assert.deepEqual(await value(`[...document.querySelectorAll("#notes .review-notes-old [data-thread-id]")].map(card => card.dataset.threadId)`), ["c4", "c1"]);
      assert.equal(await value(`document.querySelector("#notes .review-notes-old header span").textContent`), "2 comments on the old side, not drawn in one column");
      assert.equal(await value(`document.querySelectorAll("#notes [data-thread-id]").length`), 2);

      await clickOn(`[...document.querySelectorAll("#notes .review-notes-old button")].find(button => button.textContent === "Show side by side")`);
      await until(`${f}.state.inline.at(-1) === false`);
      assert.equal(await value(`${f}.state.calls.includes("sideBySide")`), true);
      await until(`!document.querySelector("#notes .review-notes-old")`);
      // The cards are back in the old side's editor (where exactly: see the next test).
      await until(`["c1", "c4"].every(id => !!document.querySelector(\`#diff .editor.original [data-thread-id="\${id}"]\`)?.offsetParent)`);
      assert.deepEqual(await value(`[...document.querySelectorAll("#diff .editor.modified [data-thread-id]")].map(card => card.dataset.threadId).sort()`), ["c2", "c3"]);
    });

    // A layer whose editor goes (the old side in one column) leaves its zones in Monaco: `useLineCommentLayer` clears its
    // own map of zones but never removes them from the editor. The strip of old line numbers keeps an empty zone per
    // thread, which pushes the old numbers away from their rows, and side by side again the layer adds a second zone for
    // each thread on the same node: the card is drawn under the empty zones, away from its line.
    await t.test("after one column, the old side's cards are under their lines again, with no empty zone left", async () => {
      await frames();
      // Back side by side (the previous test): what Monaco draws between line 51 and line 52 of the old side.
      const card = (await zone("old", "c1"))!, [line51] = await tops("old", 51);
      const back = { cardTop: card.top - line51!, between: await value<number>(`${f}.span("old", 51, 52)`) - card.height };
      // In one column, the old side shows no zone of a comment.
      await evaluate(`${f}.state.set({ sideBySide: false })`);
      await until(`${f}.state.inline.at(-1) === true`);
      await frames();
      const inline = await value<{ height: number; filled: boolean }[]>(`${f}.commentZones("old")`);
      await evaluate(`${f}.state.set({ sideBySide: true })`);
      await until(`${f}.state.inline.at(-1) === false && !!${f}.zone("old", "c1")`);
      await frames();
      assert.deepEqual({ ...back, inline }, { cardTop: 20, between: 20, inline: [] });
    });

    await t.test("a thread asked for in a folded region unfolds it, and its card takes the keyboard", async () => {
      await evaluate(`${f}.put({ side: "new", startLine: 200, endLine: 200, body: "Far below" }); ${f}.put({ side: "old", startLine: 150, endLine: 150, body: "Far on the old side" })`);
      await until(`${f}.state.threads.some(thread => thread.id === "c5") && ${f}.state.threads.some(thread => thread.id === "c6")`);
      await frames();
      // Folded away: nothing of them shows.
      assert.deepEqual([await zone("new", "c5"), await zone("old", "c6"), (await tops("new", 200))[0]], [null, null, null]);

      await evaluate(`${f}.want("c5")`);
      await until(`document.activeElement?.dataset?.threadId === "c5"`, `[document.activeElement?.tagName, document.activeElement?.className, ${f}.state.calls]`);
      assert.equal(await value(`${f}.state.calls.includes("shown:c5")`), true);
      await under("new", "c5", 200);
      assert.equal(await value(`!!document.activeElement.closest("#diff .editor.modified .review-zone")`), true);
      // The old side unfolded with it, and the lines under the card are in line (old line = new line + 5 below the removal).
      await frames();
      assert.deepEqual(await tops("old", 205, 206), await tops("new", 200, 201));

      await evaluate(`${f}.want("c6")`);
      await until(`document.activeElement?.dataset?.threadId === "c6"`, `[document.activeElement?.tagName, ${f}.state.calls]`);
      assert.equal(await value(`${f}.state.calls.includes("shown:c6")`), true);
      await under("old", "c6", 150);
      await frames();
      assert.deepEqual(await tops("old", 151), await tops("new", 146));
    });

    await t.test("in the view of all files, a file with a thread is given the room of its card before its diff is read, and has it once drawn", async () => {
      // Without StrictMode: its second mount of each diff disposes the first one while Monaco compares its texts, and
      // Monaco then logs "no diff result available" (a development-only double mount, not one of the application).
      await evaluate(`${f}.show("all", false)`);
      const id = await value<string>(`${f}.put({ path: "a.txt", side: "new", startLine: 201, endLine: 201, body: "On a" })`);
      await until(`${f}.state.threads.length === 1 && document.querySelectorAll(".changes-all > .changes-section").length === 2`);
      await frames();
      const bodies = `Object.fromEntries([...document.querySelectorAll(".changes-all > .changes-section")].map(section => {
        const body = section.querySelector(".changes-section-body");
        return [section.dataset.path, { pending: body.dataset.pending === "true", height: body.offsetHeight, editor: !!body.querySelector(".monaco-editor .view-line") }];
      }))`;
      type Bodies = Record<"a.txt" | "b.txt", { pending: boolean; height: number; editor: boolean }>;
      // Not read yet: the two files are alike, but the one with a thread waits with the room of a card more.
      const waiting = await value<Bodies>(bodies);
      assert.equal(await value(`${f}.reads.count`), 0);
      assert.deepEqual([waiting["a.txt"].pending, waiting["b.txt"].pending], [true, true], JSON.stringify(waiting));
      assert.equal(waiting["a.txt"].height - waiting["b.txt"].height, 96, JSON.stringify(waiting));

      await evaluate(`${f}.release()`);
      const card = `document.querySelector('.changes-section[data-path="a.txt"] .editor.modified .review-zone [data-thread-id="${id}"]')`;
      await until(`(b => b["a.txt"].editor && b["b.txt"].editor)(${bodies}) && !!${card}?.offsetParent`, bodies, testLimit(10_000));
      // Drawn: the body of the file with a thread is taller by the zone of its card, both sides of its diff in line under it.
      await until(`(b => b["a.txt"].height - b["b.txt"].height)(${bodies}) === ${card}.closest(".review-zone").offsetHeight`,
        `[${bodies}, ${card}.closest(".review-zone").offsetHeight]`);
      assert.ok(await value<number>(`${card}.closest(".review-zone").offsetHeight`) > 40);
      assert.equal(await value(`${card}.closest(".review-zone").getBoundingClientRect().top - [...document.querySelectorAll('.changes-section[data-path="a.txt"] .editor.modified .view-line')]
        .find(line => line.textContent.replace(/\u00a0/g, " ") === "a.txt changed 201").getBoundingClientRect().bottom`), 0);
      assert.equal(await value(`[...document.querySelectorAll('.changes-section[data-path="b.txt"] .review-zone')].length`), 0);
    });

    await t.test("the Changes tab: Review turns the review on, a comment of the list is shown in its file, n goes from thread to thread across files, v marks the file viewed", async () => {
      await evaluate(`${f}.show("panel")`);
      const panel = `document.querySelector(".changes-panel")`;
      // The diff of a file is shown, its texts compared.
      const diffOf = (path: string) => `${panel}.querySelector(".changes-diff")?.getAttribute("aria-label") === "${path}" && ${f}.compared("${path}")`;
      await until(`!!${panel}?.querySelector('.changes-file[data-path="b.txt"]') && ${diffOf("a.txt")}`, `${panel}?.textContent`, testLimit(10_000));
      const toggle = `${panel}.querySelector(".changes-review-toggle")`;
      // Without a comment, the tab is not in review mode; the toggle turns it on and off.
      assert.deepEqual(await value(`[${panel}.dataset.review ?? null, ${toggle}.getAttribute("aria-pressed"), ${panel}.querySelectorAll(".changes-side-view").length]`), [null, "false", 0]);
      await clickOn(toggle);
      await until(`${panel}.dataset.review === "true" && ${toggle}.getAttribute("aria-pressed") === "true"`);
      assert.deepEqual(await value(`[...${panel}.querySelectorAll(".changes-side-view")].map(tab => tab.textContent)`), ["Files", "Comments0"]);
      assert.equal(await value(`!!${panel}.querySelector(".changes-diff-header .review-viewed")`), true);
      await clickOn(toggle);
      await until(`!${panel}.dataset.review && !${panel}.querySelector(".changes-side-view") && !${panel}.querySelector(".review-viewed")`);
      await clickOn(toggle);
      await until(`${panel}.dataset.review === "true"`);

      const [c1, c2, c3] = await value<string[]>(`[${f}.put({ path: "a.txt", side: "new", startLine: 51, endLine: 51, body: "On a" }),
        ${f}.put({ path: "b.txt", side: "new", startLine: 51, endLine: 51, body: "On b" }), ${f}.put({ path: "b.txt", side: "new", startLine: 250, endLine: 250, body: "Far in b" })]`);
      const count = (path: string) => `${panel}.querySelector('.changes-file[data-path="${path}"] .changes-row-threads')?.textContent`;
      await until(`${count("a.txt")} === "1" && ${count("b.txt")} === "2"`, `[${count("a.txt")}, ${count("b.txt")}]`);
      // The card of a.txt is drawn in its diff.
      await until(`!!${panel}.querySelector('.changes-diff .editor.modified .review-zone [data-thread-id="${c1}"]')?.offsetParent`);

      await clickOn(`[...${panel}.querySelectorAll(".changes-side-view")].find(tab => tab.textContent.startsWith("Comments"))`);
      await until(`${panel}.querySelectorAll(".changes-comments [data-thread-row]").length === 3`);
      assert.deepEqual(await value(`[...${panel}.querySelectorAll(".changes-comments .review-list-file")].map(group => [group.getAttribute("aria-label"),
        [...group.querySelectorAll("[data-thread-row]")].map(row => row.dataset.threadRow)])`), [["a.txt", [c1]], ["b.txt", [c2, c3]]]);
      const focused = (id: string) => `document.activeElement?.dataset?.threadId === "${id}" && !!document.activeElement.closest(".changes-diff .review-zone")`;
      const focusShown = `[document.activeElement?.tagName, document.activeElement?.className, ${panel}.querySelector(".changes-diff")?.getAttribute("aria-label")]`;
      await clickOn(`${panel}.querySelector('.changes-comments [data-thread-row="${c2}"]')`);
      await until(`${diffOf("b.txt")} && ${focused(c2)}`, focusShown);
      assert.equal(await value(`${panel}.querySelector('.changes-comments [data-thread-row="${c2}"]').getAttribute("aria-current")`), null, "shown: the list no longer marks it as asked for");

      // n: the next thread of the file, in a folded region, and then the first one of the review, in the other file.
      await press("n");
      await until(focused(c3), focusShown);
      assert.equal(await value(`${panel}.querySelector(".changes-diff").getAttribute("aria-label")`), "b.txt");
      await press("n");
      await until(`${diffOf("a.txt")} && ${focused(c1)}`, focusShown);
      await press("p");
      await until(`${diffOf("b.txt")} && ${focused(c3)}`, focusShown);
      await press("n");
      await until(`${diffOf("a.txt")} && ${focused(c1)}`, focusShown);

      // v: the selected file is viewed at its revision, and v again takes the mark away.
      await press("v");
      await until(`${f}.viewedAsked.length === 1 && ${panel}.querySelector(".changes-diff-header .review-viewed input")?.checked`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked`), [{ target: "changes", path: "a.txt", revision: "rev-a.txt" }]);
      assert.match(await value<string>(`${panel}.querySelector(".review-bar")?.textContent ?? ""`), /1\/2 files viewed/);
      await clickOn(`[...${panel}.querySelectorAll(".changes-side-view")].find(tab => tab.textContent === "Files")`);
      await until(`${panel}.querySelector('.changes-file[data-path="a.txt"]').dataset.viewed === "true" && !${panel}.querySelector('.changes-file[data-path="b.txt"]').dataset.viewed`);
      await evaluate(`${panel}.querySelector('.changes-diff [data-thread-id="${c1}"]').focus()`);
      await press("v");
      await until(`${f}.viewedAsked.length === 2 && !${panel}.querySelector(".changes-diff-header .review-viewed input").checked`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked[1]`), { target: "changes", path: "a.txt", revision: null });
    });

    // What the tests of the comments being written share: the Changes tab in review mode over the played git host.
    const panel = `document.querySelector(".changes-panel")`;
    const diffOf = (path: string) => `${panel}.querySelector(".changes-diff")?.getAttribute("aria-label") === "${path}" && ${f}.shownText("new")?.first === "${path} line 1"`;
    const row = (path: string) => `${panel}.querySelector('.changes-file[data-path="${path}"]')`;
    // The old side of a diff still being read was taken for a column that is not drawn: its thread was shown as a note
    // that went away with the read, and the request was done before the thread was there.
    await t.test("in the view of all files, a thread of the old side asked for before its diff is read waits for it, and takes the keyboard there", async () => {
      // Without StrictMode, as above.
      await evaluate(`${f}.show("all", false)`);
      const id = await value<string>(`${f}.put({ path: "b.txt", side: "old", startLine: 150, endLine: 150, body: "Far on the old side of b" })`);
      await until(`${f}.state.threads.length === 1 && document.querySelectorAll(".changes-all > .changes-section").length === 2`);
      await evaluate(`${f}.want("${id}")`);
      await frames();
      await frames();
      // Not read yet: no note says that the old side is not drawn, and the request is still to do.
      assert.deepEqual(await value(`[${f}.reads.count, document.querySelectorAll(".changes-all .review-notes").length, ${f}.state.calls.filter(call => call.startsWith("shown:"))]`), [0, 0, []]);

      await evaluate(`${f}.release()`);
      await until(`document.activeElement?.dataset?.threadId === "${id}"`, `[document.activeElement?.tagName, document.activeElement?.className, ${f}.state.calls]`, testLimit(10_000));
      assert.equal(await value(`!!document.activeElement.closest('.changes-section[data-path="b.txt"] .editor.original .review-zone')`), true);
      assert.deepEqual(await value(`[${f}.state.calls.filter(call => call.startsWith("shown:")), document.querySelectorAll(".changes-all .review-notes").length]`), [[`shown:${id}`], 0]);
    });

    // Whether the rows of a.txt and b.txt say that a comment is being written there.
    const writing = `JSON.stringify(["a.txt", "b.txt"].map(path => !!${panel}.querySelector(\`.changes-file[data-path="\${path}"] .changes-row-writing\`)))`;
    // The editors of new comments in the diff, as the name and the text of each, in the order of their names.
    const boxes = `[...${panel}.querySelectorAll(".changes-diff .review-zone .review-editor textarea")]`;
    const box = (label: string) => `${boxes}.find(box => box.getAttribute("aria-label") === "${label}")`;
    const drawn = `JSON.stringify(${boxes}.map(box => [box.getAttribute("aria-label"), box.value]).sort())`;
    const are = (...editors: [string, string][]) => until(`${drawn} === ${JSON.stringify(JSON.stringify(editors))}`, drawn);
    const active = `[document.activeElement?.tagName, document.activeElement?.getAttribute("aria-label")]`;
    const reviewPanel = async (strict = true, play: { nested?: boolean; added?: string[] } = {}) => {
      await evaluate(`${f}.show("panel", ${strict}, ${JSON.stringify(play)})`);
      const first = play.nested ? `${f}.compared("/repo/api/a.txt")` : diffOf("a.txt");
      await until(`!!${row("b.txt")} && ${first}`, `${panel}?.textContent`, testLimit(10_000));
      await clickOn(`${panel}.querySelector(".changes-review-toggle")`);
      await until(`${panel}.dataset.review === "true"`);
      await frames();
    };
    const select = async (path: string) => {
      await clickOn(row(path));
      await until(diffOf(path), `[${panel}.querySelector(".changes-diff")?.getAttribute("aria-label"), ${f}.shownText("new")]`, testLimit(10_000));
      await frames();
    };
    const begin = async (line: number, label: string, text: string) => {
      // The first comparison folds unchanged lines and moves the margin. Click the + drawn for this line.
      const add = `${panel}.querySelector(".changes-diff .editor.modified .review-glyph-add")`;
      await until(`${f}.lineChanges() !== null && ${f}.lineTop("new", ${line}) !== null`, `${f}.lineChanges()`);
      await page.mouse("mouseMoved", await glyph("new", line));
      await until(`Math.round(${add}?.getBoundingClientRect().top) === ${f}.lineTop("new", ${line})`);
      await clickOn(add);
      await until(`!!${box(label)} && document.activeElement === ${box(label)}`, `[${drawn}, ${active}]`);
      if (text) await type(text);
    };
    const threadWith = (body: string) => `${f}.server.threads.find(thread => thread.body === "${body}")`;
    const placeOf = (body: string) => value<unknown[] | null>(`(thread => thread ? [thread.path, thread.side, thread.startLine, thread.endLine] : null)(${threadWith(body)})`);

    await t.test("a review opens its nested repository and a line comment belongs only to that checkout", async () => {
      await reviewPanel(true, { nested: true });
      const picker = `${panel}.querySelector(".changes-repository select")`;
      assert.deepEqual(await value(`[...${picker}.options].map(option => option.textContent)`), ["api · 2", "ui · 2"]);
      assert.equal(await value(`${picker}.value`), "/repo/api");
      await clickOn(`${panel}.querySelector('.changes-diff-header button[aria-label="Open file"]')`);
      assert.equal(await value(`${f}.state.calls.includes("open:null:api/a.txt")`), true);
      await begin(51, "Comment on line 51 of a.txt", "API draft");
      await evaluate(`${f}.review("changes", "/repo/ui")`);
      await until(`${picker}?.value === "/repo/ui" && ${f}.compared("/repo/ui/a.txt")`, `[${f}.shownText("new"), ${f}.state.calls]`);
      await are();
      await begin(51, "Comment on line 51 of a.txt", "UI only");
      await key("Enter", ctrl);
      await until(`${f}.state.calls.includes("add:/repo/ui:a.txt")`);
      await evaluate(`${picker}.value = "/repo/api"; ${picker}.dispatchEvent(new Event("change", { bubbles: true }))`);
      await until(`${picker}?.value === "/repo/api" && ${f}.compared("/repo/api/a.txt")`);
      await are(["Comment on line 51 of a.txt", "API draft"]);
      for (const dark of [false, true]) {
        await evaluate(`document.documentElement.classList.toggle("bp6-dark", ${dark}); ${panel}.parentElement.style.width = "520px"`);
        await frames();
        assert.equal(await value(`${picker}.offsetWidth > 0 && ${picker}.getBoundingClientRect().right <= ${panel}.getBoundingClientRect().right`), true);
      }
    });

    // #499: a viewed file had a small check on its row, and was marked only from the header of its diff.
    await t.test("the Changes tab: the row of a file has the Viewed check, which marks it without selecting it, and a viewed row is muted", async () => {
      await reviewPanel();
      const toggle = `${panel}.querySelector(".changes-review-toggle")`;
      const box = (path: string) => `${row(path)}.querySelector(".changes-row-viewed .bp6-control-indicator")`;
      const checked = (path: string) => `${row(path)}.querySelector(".changes-row-viewed input").checked`;
      const headerCheck = `${panel}.querySelector(".changes-diff-header .review-viewed input")`;
      // What the rows of a.txt and b.txt look like: whether the check shows and takes the pointer, and whether the name, the
      // counts and the status have the color of secondary text.
      const looks = `(muted => JSON.stringify(["a.txt", "b.txt"].map(path => {
        const row = ${panel}.querySelector(\`.changes-file[data-path="\${path}"]\`), check = getComputedStyle(row.querySelector(".changes-row-viewed"));
        return [check.opacity === "1" && check.pointerEvents !== "none", [".changes-row-name strong", ".changes-counts b", ".changes-counts em", ".changes-status"].every(part => getComputedStyle(row.querySelector(part)).color === muted)];
      })))((probe => { probe.style.color = "var(--muted)"; ${panel}.append(probe); const color = getComputedStyle(probe).color; probe.remove(); return color; })(document.createElement("span")))`;
      const look = (...rows: [boolean, boolean][]) => until(`${looks} === '${JSON.stringify(rows)}'`, looks);
      const away = () => page.mouse("mouseMoved", { x: 1150, y: 1080 });
      // Nothing viewed, the keyboard outside the list: no row shows its check, and a check that is not shown takes no click.
      await away();
      await look([false, false], [false, false]);
      assert.deepEqual(await value(`["a.txt", "b.txt"].map(path => getComputedStyle(${panel}.querySelector(\`.changes-file[data-path="\${path}"] .changes-row-viewed\`)).pointerEvents)`), ["none", "none"]);
      // The pointer on a row shows the check of that row.
      await page.mouse("mouseMoved", await value<Point>(`(box => ({ x: Math.round(box.left + 60), y: Math.round(box.top + box.height / 2) }))(${row("b.txt")}.getBoundingClientRect())`));
      await look([false, false], [true, false]);

      // A click on the check marks the file viewed at its revision; the selected file and its diff stay, and the keyboard is in
      // the list, not on the check: its keys act on the selected file.
      await clickOn(box("b.txt"));
      await until(`${f}.viewedAsked.length === 1 && ${checked("b.txt")} && ${row("b.txt")}.dataset.viewed === "true"`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked`), [{ target: "changes", path: "b.txt", revision: "rev-b.txt" }]);
      assert.deepEqual(await value(`[${row("a.txt")}.getAttribute("aria-selected"), ${row("b.txt")}.getAttribute("aria-selected"), ${panel}.querySelector(".changes-diff").getAttribute("aria-label"),
        document.activeElement === ${panel}.querySelector(".changes-rows")]`), ["true", "false", "a.txt", true]);
      assert.match(await value<string>(`${panel}.querySelector(".review-bar")?.textContent ?? ""`), /1\/2 files viewed/);
      // The viewed row is muted, says so, and keeps its check with the pointer away; the selected row shows its own while
      // the keyboard is in the list.
      await away();
      await look([true, false], [true, true]);
      assert.deepEqual(await value(`[${row("a.txt")}.title.split("\\n").includes("Viewed"), ${row("b.txt")}.title.split("\\n").includes("Viewed")]`), [false, true]);

      // v marks the selected file, and the header of its diff says so.
      await press("v");
      await until(`${f}.viewedAsked.length === 2 && ${checked("a.txt")} && ${headerCheck}.checked`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked[1]`), { target: "changes", path: "a.txt", revision: "rev-a.txt" });
      // A check box takes no key of the review: after a click on the one of the header, v still marks the file.
      await clickOn(`${panel}.querySelector(".changes-diff-header .review-viewed .bp6-control-indicator")`);
      await until(`${f}.viewedAsked.length === 3 && !${headerCheck}.checked && document.activeElement === ${headerCheck}`, `${f}.viewedAsked`);
      await press("v");
      await until(`${f}.viewedAsked.length === 4 && ${headerCheck}.checked && ${checked("a.txt")}`, `${f}.viewedAsked`);
      // The check of the header and the one of the row are the same mark: taken away from the row, it is gone from the header.
      await clickOn(box("a.txt"));
      await until(`${f}.viewedAsked.length === 5 && !${checked("a.txt")} && !${headerCheck}.checked && !${row("a.txt")}.dataset.viewed`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked[4]`), { target: "changes", path: "a.txt", revision: null });
      // With the keyboard out of the list and the pointer away, the row that is not viewed hides its check again.
      await evaluate(`${toggle}.focus()`);
      await away();
      await look([false, false], [true, true]);
    });

    // #498: the editor of a new comment was state of the view of one file, dropped with what it held when the diff was
    // given another file.
    await t.test("the Changes tab: a comment being written stays with its file while another file is shown, and the row of its file says so", async () => {
      await reviewPanel();
      await begin(51, "Comment on line 51 of a.txt", "Half a thought");
      await until(`${writing} === "[true,false]"`, writing);

      // Another file: its diff has no editor, and the row of the first one still says a comment is being written there.
      await select("b.txt");
      await are();
      assert.equal(await value(writing), "[true,false]");
      // A comment on the same line of this one starts empty.
      await begin(51, "Comment on line 51 of b.txt", "");
      await are(["Comment on line 51 of b.txt", ""]);
      await type("On b too");
      await until(`${writing} === "[true,true]"`, writing);

      // Back: the comment is under its line with what was written, and leaves the keyboard where it is.
      await select("a.txt");
      await are(["Comment on line 51 of a.txt", "Half a thought"]);
      await under("new", null, 51);
      assert.equal(await value(`document.activeElement === ${box("Comment on line 51 of a.txt")}`), false, await value<string>(`JSON.stringify(${active})`));

      // A Shift-click extends the comment that has the keyboard, with its text; a click on another line starts a second one.
      await clickOn(box("Comment on line 51 of a.txt"));
      await until(`document.activeElement === ${box("Comment on line 51 of a.txt")}`, active);
      await click(await glyph("new", 52), shift);
      await are(["Comment on lines 51 to 52 of a.txt", "Half a thought"]);
      await until(`document.activeElement === ${box("Comment on lines 51 to 52 of a.txt")}`, active);
      await begin(47, "Comment on line 47 of a.txt", "Another");
      await are(["Comment on line 47 of a.txt", "Another"], ["Comment on lines 51 to 52 of a.txt", "Half a thought"]);
      // Each is written on its own lines, and the other stays.
      await key("Enter", ctrl);
      await until(`!!${threadWith("Another")}`);
      assert.deepEqual(await placeOf("Another"), ["a.txt", "new", 47, 47]);
      await are(["Comment on lines 51 to 52 of a.txt", "Half a thought"]);
      assert.equal(await value(writing), "[true,true]");
      await clickOn(box("Comment on lines 51 to 52 of a.txt"));
      await until(`document.activeElement === ${box("Comment on lines 51 to 52 of a.txt")}`, active);
      await key("Enter", ctrl);
      await until(`!!${threadWith("Half a thought")}`);
      assert.deepEqual(await placeOf("Half a thought"), ["a.txt", "new", 51, 52]);
      await are();
      await until(`${writing} === "[false,true]"`, writing);
    });

    await t.test("the Changes tab: a comment on the whole file, the edit of a comment and a reply stay with their file too", async () => {
      await reviewPanel();
      const note = `${panel}.querySelector(".changes-diff > .review-notes .review-editor textarea")`;
      const whole = `${panel}.querySelector('.changes-diff-header button[aria-label="Comment on the whole file"]')`;
      await clickOn(whole);
      await until(`!!${note} && document.activeElement === ${note}`, active);
      await type("About the file");
      await until(`${writing} === "[true,false]"`, writing);
      // The comment on the whole file is of its file: the next one has none.
      await select("b.txt");
      assert.equal(await value(`!!${panel}.querySelector(".review-notes")`), false);
      await select("a.txt");
      await until(`${note}?.value === "About the file" && ${note}.getAttribute("aria-label") === "Comment on a.txt"`, `${note}?.value`);
      assert.equal(await value(`document.activeElement === ${note}`), false, await value<string>(`JSON.stringify(${active})`));
      // The button gives it the keyboard: there is one comment on the whole file at a time.
      await clickOn(whole);
      await until(`document.activeElement === ${note}`, active);
      assert.equal(await value(`${panel}.querySelectorAll(".review-notes .review-editor").length`), 1);
      await key("Enter", ctrl);
      await until(`!!${threadWith("About the file")} && !${note}`);
      assert.deepEqual(await placeOf("About the file"), ["a.txt", "new", 0, 0]);
      await until(`${writing} === "[false,false]"`, writing);

      // A draft being edited, and a comment sent to the agent being answered, both on a.txt.
      const [edited, answered] = await value<string[]>(`[${f}.put({ path: "a.txt", side: "new", startLine: 51, endLine: 51, body: "First words" }),
        ${f}.put({ path: "a.txt", side: "new", startLine: 53, endLine: 53, body: "Why?", state: "open" })]`);
      const card = (id: string) => `${panel}.querySelector('.changes-diff .review-zone [data-thread-id="${id}"]')`;
      const button = (id: string, text: string) => `[...${card(id)}.querySelectorAll("button")].find(button => button.textContent === "${text}")`;
      await until(`!!${card(edited)}?.offsetParent && !!${card(answered)}?.offsetParent`);
      await clickOn(button(edited, "Edit"));
      await until(`document.activeElement === ${card(edited)}.querySelector("textarea") && document.activeElement.value === "First words"`, active);
      await evaluate(`document.activeElement.select()`);
      await type("First words, and more");
      await until(`${writing} === "[true,false]"`, writing);
      // The card being edited grew with its text, and pushed the one below: it is clicked once the diff is drawn again.
      await frames();
      await clickOn(button(answered, "Reply"));
      await until(`document.activeElement === ${card(answered)}.querySelector(".review-reply textarea")`, active);
      await type("Because of the caller");

      await select("b.txt");
      assert.equal(await value(writing), "[true,false]");
      await select("a.txt");
      await until(`${card(edited)}?.querySelector(".review-editor textarea")?.value === "First words, and more" && ${card(answered)}?.querySelector(".review-reply textarea")?.value === "Because of the caller"`,
        `[${card(edited)}?.textContent, ${card(answered)}?.textContent]`);
      assert.equal(await value(`!!document.activeElement.closest(".review-thread")`), false, await value<string>(`JSON.stringify(${active})`));
      // Saved or cancelled, they are no longer being written.
      await clickOn(`${card(edited)}.querySelector(".review-editor textarea")`);
      await key("Enter", ctrl);
      await until(`${f}.server.threads.find(thread => thread.id === "${edited}").body === "First words, and more" && !${card(edited)}.querySelector("textarea")`);
      assert.equal(await value(writing), "[true,false]", "the reply is still being written");
      await clickOn(button(answered, "Cancel"));
      await until(`!${card(answered)}.querySelector("textarea") && ${writing} === "[false,false]"`, writing);
    });

    await t.test("the Changes tab: a comment being written is not lost when its lines, or its file, leave the changes", async () => {
      await reviewPanel();
      await select("b.txt");
      await begin(51, "Comment on line 51 of b.txt", "On a line that goes");
      // The file is cut to twenty lines: the comment is drawn on the last one, and is written there.
      await evaluate(`${f}.play({ cut: { "b.txt": 20 } })`);
      await clickOn(`${panel}.querySelector(".changes-refresh")`);
      // Wait for both the shorter text and Monaco's new diff comparison (which removes the collapsed 1..46 region at the top).
      await until(`${f}.shownText("new")?.lines === 21 && JSON.stringify(${f}.lineChanges()) === "[3]"`, `[${f}.shownText("new"), ${f}.lineChanges()]`, testLimit(10_000));
      await are(["Comment on line 20 of b.txt", "On a line that goes"]);
      await under("new", null, 20);
      assert.equal(await value(writing), "[false,true]");
      await clickOn(box("Comment on line 20 of b.txt"));
      await until(`document.activeElement === ${box("Comment on line 20 of b.txt")}`, active);
      await key("Enter", ctrl);
      await until(`!!${threadWith("On a line that goes")} && !!${panel}.querySelector('.changes-diff .review-zone [data-thread-id="' + ${threadWith("On a line that goes")}.id + '"]')`);
      assert.deepEqual(await placeOf("On a line that goes"), ["b.txt", "new", 20, 20]);
      await are();
      // Let Monaco redraw after closing the composer and inserting the saved card before measuring line 5.
      await frames();

      // The file has no changes any more: the comment being written on it is with the comments on files without changes.
      await begin(5, "Comment on line 5 of b.txt", "On a file that goes");
      await evaluate(`${f}.play({ files: ["a.txt"] })`);
      await clickOn(`${panel}.querySelector(".changes-refresh")`);
      await until(`!${row("b.txt")} && ${diffOf("a.txt")}`, `${panel}.querySelector(".changes-rows")?.textContent`, testLimit(10_000));
      await clickOn(`[...${panel}.querySelectorAll(".changes-side-view")].find(tab => tab.textContent.startsWith("Comments"))`);
      const kept = `${panel}.querySelector(".changes-comments-elsewhere .review-editor textarea")`;
      await until(`${kept}?.value === "On a file that goes"`, `${panel}.querySelector(".changes-comments")?.textContent`);
      assert.equal(await value(`${kept}.getAttribute("aria-label")`), "Comment on line 5 of b.txt");
      // No file has changes any more: there is no list of files, and the comments are still within reach, where it is written.
      await evaluate(`${f}.play({ files: [] })`);
      await clickOn(`${panel}.querySelector(".changes-refresh")`);
      await until(`!${panel}.querySelector(".changes-file") && ${panel}.querySelector(".changes-empty")?.textContent.includes("No changes")`, `${panel}.textContent`, testLimit(10_000));
      await until(`${kept}?.value === "On a file that goes" && !!${kept}.offsetParent`, `${panel}.querySelector(".changes-files")?.textContent`);
      await clickOn(kept);
      await until(`document.activeElement === ${kept}`, active);
      await key("Enter", ctrl);
      await until(`!!${threadWith("On a file that goes")} && !${kept}`);
      assert.deepEqual(await placeOf("On a file that goes"), ["b.txt", "new", 5, 5]);
      await until(`!!${panel}.querySelector('.changes-comments-elsewhere [data-thread-id="' + ${threadWith("On a file that goes")}.id + '"]')`);
    });

    await t.test("the Changes tab: a file with no text to compare any more keeps the comment being written on its lines, above it", async () => {
      await reviewPanel();
      await begin(51, "Comment on line 51 of a.txt", "Before it was binary");
      await evaluate(`${f}.play({ binary: ["a.txt"] })`);
      await clickOn(`${panel}.querySelector(".changes-refresh")`);
      const note = `${panel}.querySelector(".changes-diff > .review-notes .review-editor textarea")`;
      await until(`${note}?.value === "Before it was binary"`, `${panel}.querySelector(".changes-diff")?.textContent`, testLimit(10_000));
      assert.equal(await value(`${note}.getAttribute("aria-label")`), "Comment on line 51 of a.txt");
      assert.equal(await value(writing), "[true,false]");
    });

    // The comments on the lines of such a file were drawn nowhere: only the Comments list had them.
    await t.test("the Changes tab: a file with no text to compare any more shows the comments on its lines above it", async () => {
      await reviewPanel();
      const [onNew, onOld, whole] = await value<string[]>(`[${f}.put({ path: "a.txt", side: "new", startLine: 51, endLine: 51, body: "On a new line" }),
        ${f}.put({ path: "a.txt", side: "old", startLine: 60, endLine: 61, body: "On old lines" }), ${f}.put({ path: "a.txt", side: "new", startLine: 0, endLine: 0, body: "On the file" })]`);
      await until(`!!${panel}.querySelector('.changes-diff .review-zone [data-thread-id="${onNew}"]')?.offsetParent`);
      await evaluate(`${f}.play({ binary: ["a.txt"] })`);
      await clickOn(`${panel}.querySelector(".changes-refresh")`);
      const notes = `[...${panel}.querySelectorAll(".changes-diff > .review-notes [data-thread-id]")].map(card => [card.dataset.threadId, card.querySelector(".review-card-head span").textContent])`;
      // The whole file first, then by line; the old lines are named as such, with no column to go and see them in.
      await until(`JSON.stringify(${notes}) === ${JSON.stringify(JSON.stringify([[whole, "whole file"], [onNew, "line 51"], [onOld, "lines 60–61 (old)"]]))}`, `[${notes}, ${panel}.querySelector(".changes-diff")?.textContent]`, testLimit(10_000));
      assert.equal(await value(`!!${panel}.querySelector(".review-notes-old")`), false);
      assert.match(await value<string>(`${panel}.querySelector(".changes-diff .changes-empty")?.textContent ?? ""`), /Binary file/);
      // A comment of the list is shown there.
      await clickOn(`[...${panel}.querySelectorAll(".changes-side-view")].find(tab => tab.textContent.startsWith("Comments"))`);
      await clickOn(`${panel}.querySelector('.changes-comments [data-thread-row="${onOld}"]')`);
      await until(`document.activeElement?.dataset?.threadId === "${onOld}" && !!document.activeElement.closest(".changes-diff > .review-notes")`, active);
    });

    await t.test("the Changes tab: a comment being written in a region the diff folds away shows when its file is shown again", async () => {
      await reviewPanel();
      // Line 200 of a.txt is folded away: a comment of the list unfolds it, and another one is started on the line after.
      const far = await value<string>(`${f}.put({ path: "a.txt", side: "new", startLine: 200, endLine: 200, body: "Far" })`);
      const tab = (name: string) => `[...${panel}.querySelectorAll(".changes-side-view")].find(tab => tab.textContent.startsWith("${name}"))`;
      await clickOn(tab("Comments"));
      await until(`!!${panel}.querySelector('.changes-comments [data-thread-row="${far}"]')`);
      await clickOn(`${panel}.querySelector('.changes-comments [data-thread-row="${far}"]')`);
      await until(`document.activeElement?.dataset?.threadId === "${far}" && ${f}.lineTop("new", 201) !== null`, active);
      await clickOn(tab("Files"));
      await until(`!!${row("b.txt")}`);
      await frames();
      await begin(201, "Comment on line 201 of a.txt", "In a folded region");
      await select("b.txt");
      await select("a.txt");
      await are(["Comment on line 201 of a.txt", "In a folded region"]);
      await until(`!!${box("Comment on line 201 of a.txt")}.offsetParent`, `${f}.lineTop("new", 201)`, testLimit(10_000));
      await under("new", null, 201);
    });

    await t.test("the Changes tab: the comments being written for the uncommitted changes and for the branch are apart", async () => {
      await reviewPanel();
      const note = `${panel}.querySelector(".changes-diff > .review-notes .review-editor textarea")`;
      const whole = `${panel}.querySelector('.changes-diff-header button[aria-label="Comment on the whole file"]')`;
      const branch = `!!${panel}.querySelector(".changes-scope")`;
      await clickOn(whole);
      await until(`!!${note} && document.activeElement === ${note}`, active);
      await type("For the changes");
      // The review of the branch shows the same file: it has no comment being written, and gets its own.
      await evaluate(`${f}.review("branch")`);
      await until(`${branch} && !${note} && ${diffOf("a.txt")}`, `[${branch}, ${note}?.value]`, testLimit(10_000));
      await frames();
      await clickOn(whole);
      await until(`!!${note} && document.activeElement === ${note}`, active);
      assert.equal(await value(`${note}.value`), "");
      await type("For the branch");
      // Back: each review has what was written for it, and writes it in its own review.
      await evaluate(`${f}.review("changes")`);
      await until(`!${branch} && ${note}?.value === "For the changes"`, `[${branch}, ${note}?.value]`, testLimit(10_000));
      await clickOn(note);
      await until(`document.activeElement === ${note}`, active);
      await key("Enter", ctrl);
      await until(`!!${threadWith("For the changes")}`);
      assert.equal(await value(`${threadWith("For the changes")}.target`), "changes");
      await evaluate(`${f}.review("branch")`);
      await until(`${branch} && ${note}?.value === "For the branch"`, `[${branch}, ${note}?.value]`, testLimit(10_000));
    });

    await t.test("the Changes tab: a comment being saved waits for the host when its file is shown again, and is written once", async () => {
      await reviewPanel();
      await begin(51, "Comment on line 51 of a.txt", "Sent once");
      await evaluate(`${f}.holdAdds(true)`);
      await key("Enter", ctrl);
      await until(`${box("Comment on line 51 of a.txt")}.disabled`);
      // Shown again while the host has not answered: the comment is there, and takes no text and no second Comment.
      await select("b.txt");
      await select("a.txt");
      await are(["Comment on line 51 of a.txt", "Sent once"]);
      assert.deepEqual(await value(`[${box("Comment on line 51 of a.txt")}.disabled, [...${box("Comment on line 51 of a.txt")}.closest(".review-editor").querySelectorAll("button")].every(button => button.disabled)]`), [true, true]);
      await evaluate(`${f}.holdAdds(false)`);
      await until(`!!${threadWith("Sent once")}`);
      await are();
      assert.equal(await value(`${f}.server.asked.filter(entry => entry.call === "add").length`), 1);
      await until(`${writing} === "[false,false]"`, writing);
    });

    // What the issue reported: files that are new are shown whole, each in an editor of its own, and the comment being
    // written went to the next file, emptied, on the same lines.
    await t.test("the Changes tab: a comment being written on a new file stays there when another new file is shown", async () => {
      await reviewPanel(true, { added: ["a.txt", "b.txt"] });
      assert.equal(await value(`!!${panel}.querySelector(".changes-one-sided")`), true);
      const single = `[...${panel}.querySelectorAll(".changes-one-sided .review-zone .review-editor textarea")].map(box => [box.getAttribute("aria-label"), box.value])`;
      await click(await glyph("new", 5));
      await until(`JSON.stringify(${single}) === '[["Comment on line 5 of a.txt",""]]' && document.activeElement?.tagName === "TEXTAREA"`, `[${single}, ${active}]`);
      await type("On a new file");
      await select("b.txt");
      await until(`${single}.length === 0`, single);
      assert.equal(await value(writing), "[true,false]");
      await select("a.txt");
      await until(`JSON.stringify(${single}) === '[["Comment on line 5 of a.txt","On a new file"]]'`, single);
      await under("new", null, 5);
    });

    await t.test("the Changes tab, all files in one view: Comment on the whole file writes on the file of its header, and the comment is the same one file at a time", async () => {
      // Without StrictMode, as the view of all files above: its second mount of each diff makes Monaco log a comparison it lost.
      await reviewPanel(false);
      const view = (label: string) => `${panel}.querySelector('.changes-mode button[aria-label="${label}"]')`;
      await clickOn(view("All files in one view"));
      const section = (path: string) => `${panel}.querySelector('.changes-section[data-path="${path}"]')`;
      await until(`["a.txt", "b.txt"].every(path => !!${panel}.querySelector(\`.changes-section[data-path="\${path}"] .monaco-diff-editor .view-line\`))`, "null", testLimit(10_000));
      await frames();
      // The first file is the selected one of the list.
      assert.equal(await value(`${row("a.txt")}.getAttribute("aria-selected")`), "true");
      const note = (path: string) => `${section(path)}.querySelector(".review-notes .review-editor textarea")`;
      await clickOn(`${section("a.txt")}.querySelector('button[aria-label="Comment on the whole file"]')`);
      await until(`!!${note("a.txt")} && document.activeElement === ${note("a.txt")}`, active);
      assert.equal(await value(`${note("a.txt")}.getAttribute("aria-label")`), "Comment on a.txt");
      await type("Seen in all files");
      assert.equal(await value(`!!${note("b.txt")}`), false);
      await until(`${writing} === "[true,false]"`, writing);
      // So does the one of a file selected since: the panel asks the diff of that file, not one it does not show.
      await clickOn(row("b.txt"));
      await until(`${row("b.txt")}.getAttribute("aria-selected") === "true"`);
      await frames();
      await clickOn(`${section("b.txt")}.querySelector('button[aria-label="Comment on the whole file"]')`);
      await until(`!!${note("b.txt")} && document.activeElement === ${note("b.txt")}`, active);
      await clickOn(`[...${section("b.txt")}.querySelectorAll(".review-notes .review-editor button")].find(button => button.textContent === "Cancel")`);
      await until(`!${note("b.txt")}`);
      await clickOn(row("a.txt"));
      await until(`${row("a.txt")}.getAttribute("aria-selected") === "true"`);
      await clickOn(view("One file at a time"));
      await until(`${panel}.querySelector(".changes-diff > .review-notes .review-editor textarea")?.value === "Seen in all files"`, `${panel}.querySelector(".changes-diff")?.textContent`, testLimit(10_000));
    });

    // Every header of the view of all files said "Viewed (v)", though v marks the selected file only.
    await t.test("the Changes tab: the Viewed check of a header names v only on the file the key marks", async () => {
      // Without StrictMode, as the view of all files above.
      await reviewPanel(false);
      // What the pointer on the check of a header is told: the title of what is under it, or of what holds that.
      const hint = (header: string) => `(box => {
        let node = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
        if (!node || !${header}.contains(node)) return "not under the pointer";
        while (node && !node.title) node = node.parentElement;
        return node?.title ?? null;
      })(${header}.querySelector(".review-viewed .bp6-control-indicator").getBoundingClientRect())`;
      // One file at a time: the header is the one of the selected file.
      assert.equal(await value(hint(`${panel}.querySelector(".changes-diff-header")`)), "Viewed (v)");

      await clickOn(`${panel}.querySelector('.changes-mode button[aria-label="All files in one view"]')`);
      const header = (path: string) => `${panel}.querySelector('.changes-section[data-path="${path}"] .changes-section-header')`;
      await until(`["a.txt", "b.txt"].every(path => !!${panel}.querySelector(\`.changes-section[data-path="\${path}"] .monaco-diff-editor .view-line\`))`, "null", testLimit(10_000));
      await frames();
      const hints = `JSON.stringify([${hint(header("a.txt"))}, ${hint(header("b.txt"))}])`;
      // a.txt is selected: v marks it, and only its header says so.
      await until(`${row("a.txt")}.getAttribute("aria-selected") === "true" && ${hints} === '["Viewed (v)",null]'`, hints);
      // The keyboard in the view (the button that chose it went with the header of the one file).
      await evaluate(`${panel}.querySelector(".changes-all").focus()`);
      await press("v");
      await until(`${f}.viewedAsked.length === 1`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked`), [{ target: "changes", path: "a.txt", revision: "rev-a.txt" }]);
      // b.txt selected: the hint goes with the key.
      await clickOn(row("b.txt"));
      await until(`${row("b.txt")}.getAttribute("aria-selected") === "true" && ${hints} === '[null,"Viewed (v)"]'`, hints);
      // A screen reader is told the key on the check it reaches with Tab, which the title of the label does not describe.
      assert.deepEqual(await value(`["a.txt", "b.txt"].map(path => ${panel}.querySelector(\`.changes-section[data-path="\${path}"] .changes-section-header .review-viewed input\`).getAttribute("aria-keyshortcuts"))`), [null, "v"]);
      await press("v");
      await until(`${f}.viewedAsked.length === 2`, `${f}.viewedAsked`);
      assert.deepEqual(await value(`${f}.viewedAsked[1]`), { target: "changes", path: "b.txt", revision: "rev-b.txt" });
    });

    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
