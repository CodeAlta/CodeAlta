import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import { ctrl, openReviewPage, shift, type Point } from "./reviewBrowserHarness";
import { testLimit } from "../testTime";

const edge = browserExecutable;

// The review of a Markdown file as the window shows it (FileReview, rendered, over a reviews hub whose host is in
// memory), commented block by block with the mouse and the keys; then a review request of an agent in the ask panel
// of its session, answered with a verdict.
test("a Markdown file is reviewed block by block, and a review request is answered with a verdict", { skip: !edge, timeout: testLimit(180_000) }, async t => {
  const page = await openReviewPage(new URL("./fileReview.mount.tsx", import.meta.url), `window.fileReviewFixture && !!document.querySelector("#file .markdown-content [data-source-lines]")`,
    new URL("./fileReview.neoastra.mount.ts", import.meta.url));
  const { evaluate, value, until, frames, mouse, click, clickOn, key, type } = page;
  const f = "fileReviewFixture";
  try {
    const add = `document.querySelector("#file .review-block-gutter .review-block-add")`;
    const composer = `document.querySelector("#file .review-block-host .review-editor textarea")`;
    const added = () => value<Record<string, unknown>[]>(`${f}.fileServer.asked.filter(entry => entry.call === "add")`);
    // The middle of a block, a little to the right of its start, where the pointer hovers it.
    const inside = (element: string) => value<Point>(`(box => ({ x: Math.round(box.left + 20), y: Math.round(box.top + Math.min(box.height / 2, 8)) }))((${element}).getBoundingClientRect())`);
    const block = (lines: string) => `${f}.block("${lines}")`;
    const away = () => mouse("mouseMoved", { x: 1150, y: 1080 });
    // Hovers a block and waits for its + at its top.
    const hover = async (lines: string) => {
      await away();
      await until(`!${add}`);
      await mouse("mouseMoved", await inside(block(lines)));
      await until(`!!${add} && Math.abs(${add}.getBoundingClientRect().top - ${block(lines)}.getBoundingClientRect().top) <= 1`,
        `[${add}?.getBoundingClientRect().top, ${block(lines)}.getBoundingClientRect().top]`);
    };
    const blocks = await value<string[]>(`[...document.querySelectorAll("#file .markdown-content [data-source-lines]")].map(node => node.tagName + " " + node.getAttribute("data-source-lines"))`);
    assert.deepEqual(blocks, ["TABLE 1-3", "H1 5-5", "P 7-7", "LI 9-9", "LI 10-10", "TR 12-12", "TR 14-14", "PRE 16-18", "P 22-22"]);

    await t.test("hovering a block shows its + at its top; a click opens the composer, and Ctrl+Enter writes a thread on the block's lines", async () => {
      await hover("7-7");
      await click(await inside(add));
      await until(`document.activeElement === ${composer} && !!${composer}`);
      assert.equal(await value(`${composer}.getAttribute("aria-label")`), "Comment on line 7 of plan.md");
      // The composer is right after the block, which is marked as the one being commented.
      assert.equal(await value(`${block("7-7")}.nextElementSibling.querySelector(".review-editor") !== null`), true);
      assert.equal(await value(`${block("7-7")}.hasAttribute("data-review-range")`), true);
      await type("Say why");
      await key("Enter", ctrl);
      await until(`!!document.querySelector('#file [data-thread-id="c1"]')`);
      assert.deepEqual(await added(), [{ call: "add", path: "plan.md", startLine: 7, endLine: 7, body: "Say why", suggestion: null }]);
      await until(`!${composer}`);
      assert.equal(await value(`${f}.before("c1")`), "P 7-7");
      assert.equal(await value(`${block("7-7")}.hasAttribute("data-review-range")`), false);
      // A bar along the commented block, in the gutter.
      await until(`[...document.querySelectorAll("#file .review-block-bar[data-kind=draft]")].some(bar => Math.abs(bar.getBoundingClientRect().top - ${block("7-7")}.getBoundingClientRect().top) <= 1)`);
    });

    await t.test("a Shift-click on another block's + makes a range that covers both, and its card follows the table of its last line", async () => {
      await hover("9-9");
      await click(await inside(add));
      await until(`${composer}?.getAttribute("aria-label") === "Comment on line 9 of plan.md" && document.activeElement === ${composer}`);
      await type("The list");
      await hover("14-14");
      await click(await inside(add), shift);
      await until(`${composer}?.getAttribute("aria-label") === "Comment on lines 9 to 14 of plan.md"`, `${composer}?.getAttribute("aria-label")`);
      // Every block of the range is marked; the composer goes after the table.
      assert.deepEqual(await value(`[...document.querySelectorAll("#file [data-review-range]")].map(node => node.getAttribute("data-source-lines"))`), ["9-9", "10-10", "12-12", "14-14"]);
      assert.equal(await value(`${composer}.closest(".review-block-host").previousElementSibling.tagName`), "TABLE");
      // The comment extended to the range keeps the keyboard and what was written.
      await until(`document.activeElement === ${composer}`);
      assert.equal(await value(`${composer}.value`), "The list");
      await type(" and the table");
      await key("Enter", ctrl);
      await until(`!!document.querySelector('#file [data-thread-id="c2"]')`);
      assert.deepEqual((await added()).at(-1), { call: "add", path: "plan.md", startLine: 9, endLine: 14, body: "The list and the table", suggestion: null });
      assert.equal(await value(`${f}.before("c2")`), "TABLE");
    });

    await t.test("Delete block writes a suggestion with no text in one click", async () => {
      await hover("5-5");
      await click(await inside(add));
      await until(`!!${composer}`);
      await clickOn(`[...document.querySelectorAll("#file .review-block-host .review-editor button")].find(button => button.textContent === "Delete block")`);
      await until(`!!document.querySelector('#file [data-thread-id="c3"]')`);
      assert.deepEqual((await added()).at(-1), { call: "add", path: "plan.md", startLine: 5, endLine: 5, body: "", suggestion: "" });
      assert.equal(await value(`${f}.before("c3")`), "H1 5-5");
      assert.equal(await value(`document.querySelector('#file [data-thread-id="c3"] .review-suggestion')?.getAttribute("aria-label")`), "Suggestion: delete these lines");
      assert.deepEqual(await value(`[...document.querySelectorAll('#file [data-thread-id="c3"] .review-suggestion-line')].map(line => line.dataset.kind)`), ["removed"]);
    });

    await t.test("the cards stay after their blocks when the document is rendered again", async () => {
      // Text added at the end: the threads keep their lines, the document is drawn again around them.
      await evaluate(`${f}.setFile(${f}.plan + "\\n\\nAppended paragraph.")`);
      await clickOn(`document.querySelector('#file button[aria-label="Reload"]')`);
      await until(`!!${block("24-24")}`);
      await frames();
      assert.deepEqual(await value(`["c1", "c2", "c3"].map(${f}.before)`), ["P 7-7", "TABLE", "H1 5-5"]);
      // A paragraph inserted above them: the host moves the threads two lines down, and the cards follow their blocks.
      await evaluate(`${f}.setFile(${f}.plan.replace("# Plan\\n", "Intro paragraph.\\n\\n# Plan\\n"))`);
      await clickOn(`document.querySelector('#file button[aria-label="Reload"]')`);
      await until(`!!${block("5-5")} && ${block("5-5")}.textContent === "Intro paragraph."`);
      await until(`${f}.fileServer.threads.map(thread => thread.startLine).join() === "9,11,7"`, `${f}.fileServer.threads.map(thread => thread.startLine)`);
      await until(`["c1", "c2", "c3"].map(${f}.before).join() === "P 9-9,TABLE,H1 7-7"`, `["c1", "c2", "c3"].map(${f}.before)`);
      assert.equal(await value(`document.querySelectorAll("#file .review-block-host").length`), 3);
    });

    await t.test("raw HTML that forges a source line attribute is not a block of the document", async () => {
      // The paragraph the text writes in HTML.
      const spoof = `[...document.querySelectorAll("#file .markdown-content p")].find(node => node.textContent === "spoof")`;
      assert.equal(await value(`${spoof}?.hasAttribute("data-source-lines")`), false);
      await away();
      await until(`!${add}`);
      await mouse("mouseMoved", await inside(spoof));
      await frames();
      assert.equal(await value(`!!${add}`), false);
      // From a block to it, the + stays with the block.
      await hover("24-24");
      const top = await value<number>(`${add}.getBoundingClientRect().top`);
      await mouse("mouseMoved", await inside(spoof));
      await frames();
      assert.equal(await value(`${add}?.getBoundingClientRect().top`), top);
    });

    // Several cards past the last block were each moved to the end of the document in turn: a move is a change of
    // the document, which placed them again, without end.
    await t.test("the cards of a text cut above them go to the end of the document, in order, and the page goes on", async () => {
      await evaluate(`${f}.setFile("# Plan")`);
      await clickOn(`document.querySelector('#file button[aria-label="Reload"]')`);
      await until(`document.querySelectorAll("#file .markdown-content [data-source-lines]").length === 1 && ${block("1-1")}?.textContent === "Plan"`);
      await frames();
      // The three threads, in the order of their lines, after the one block that is left.
      assert.deepEqual(await value(`[...document.querySelector("#file .markdown-content").children].map(node => node.classList.contains("review-block-host")
        ? node.querySelector("[data-thread-id]")?.dataset.threadId ?? null : node.tagName)`), ["H1", "c3", "c1", "c2"]);
    });

    await t.test("a review request accepts a text-only answer to a choice alongside the verdict and overall comment", async () => {
      await away();
      await evaluate(`${f}.state.show("ask")`);
      await until(`!!document.querySelector("#ask-form .ask-form") && !!document.querySelector('#ask-file [data-thread-id="c1"]')`,
        `[document.querySelector("#ask-form")?.innerHTML.slice(0, 200), document.querySelector("#ask-file")?.innerHTML.slice(0, 200)]`, 10_000);
      await clickOn(`document.querySelector("#ask-form .composer-side-questions")`);
      assert.equal(await value(`${f}.state.sideQuestions`), 1);
      assert.equal(await value(`document.querySelector("#ask-form .ask-review-what").textContent`), "The plan");
      assert.equal(await value(`document.querySelector("#ask-form .ask-review-message").textContent.trim()`), "Please review the plan.");
      assert.deepEqual(await value(`[...document.querySelectorAll("#ask-form .review-verdict strong")].map(node => node.textContent)`), ["Approve", "Request changes", "Comment"]);
      // A draft waits: changes are asked by default.
      assert.equal(await value(`document.querySelector("#ask-form .review-verdict input:checked").value`), "changes_requested");
      assert.match(await value<string>(`document.querySelector("#ask-form .ask-review-counts").textContent`), /1 comment to send/);
      assert.equal(await value(`document.querySelector("#ask-file .file-review strong").textContent`), "plan.md");

      const choice = 'document.querySelector("#ask-form .ask-choice input")';
      const disabled = 'document.querySelector("#ask-form .ask-answer").disabled';
      assert.equal(await value(`${choice}.checked`), false);
      assert.equal(await value(disabled), true);
      await evaluate(`${choice}.focus()`);
      await key("Enter");
      assert.equal(await value(`${f}.host.answers.length`), 0);
      await clickOn('document.querySelector("#ask-form .ask-choice")');
      await until(`${choice}.checked && !${disabled}`);
      await clickOn('document.querySelector("#ask-form .ask-choice")');
      await until(`!${choice}.checked && ${disabled}`);
      for (const checked of [true, false]) {
        await evaluate(`${choice}.dispatchEvent(new KeyboardEvent("keydown", { key: "1", bubbles: true }))`);
        await until(`${choice}.checked === ${checked}`);
      }
      await clickOn(`document.querySelector('#ask-form textarea[aria-label="Other answer"]')`);
      await type("Tomorrow");
      await until(`!${disabled}`);

      // The switch of the card sets the review aside for the conversation; the file and what was answered wait for it.
      const mode = `document.querySelector("#ask-file").dataset.mode`;
      const view = (label: string) => `[...document.querySelectorAll("#ask-form .ask-view button")].find(button => button.textContent === "${label}")`;
      const shownFile = `document.querySelector("#ask-file .file-review")`;
      assert.equal(await value(mode), "file");
      assert.deepEqual(await value(`[...document.querySelectorAll("#ask-form .ask-view button")].map(button => button.textContent)`), ["File", "Conversation"]);
      await evaluate(`${shownFile}.dataset.kept = "yes"`);
      await clickOn(view("Conversation"));
      await until(`${mode} === "conversation"`);
      // Only the bar is left, and Escape there does not cancel the request.
      assert.equal(await value(`!!document.querySelector("#ask-form .ask-answer, #ask-form .ask-question, #ask-form .review-verdict")`), false);
      await evaluate(`${view("Conversation")}.focus()`);
      await key("Escape");
      assert.equal(await value(`!!document.querySelector(".ask-confirmation")`), false);
      await clickOn(view("File"));
      await until(`${mode} === "file"`);
      assert.equal(await value(`${shownFile}.dataset.kept`), "yes");
      assert.equal(await value(`document.querySelector('#ask-form textarea[aria-label="Other answer"]').value`), "Tomorrow");
      // "Go to Ask File" brings the file back too, with the keyboard.
      const fileFocused = `!!document.activeElement?.closest("#ask-file .file-review")`;
      await clickOn(view("Conversation"));
      await until(`${mode} === "conversation"`);
      await evaluate(`document.querySelector("#ask-form .ask-form[data-file]").dispatchEvent(new CustomEvent("codealta-ask-file-focus"))`);
      await until(`${mode} === "file" && ${fileFocused}`);

      // While the agent works nothing is submitted; the file it changed is read again once it stops.
      await evaluate(`${f}.state.setIdle(false)`);
      await until(`${disabled} && !!document.querySelector("#ask-form .ask-busy")`);
      await evaluate(`${f}.host.files.set("plan.md", ${f}.plan + "\\n\\nRevised by the agent.")`);
      await evaluate(`${f}.state.setIdle(true)`);
      await until(`!${disabled} && !document.querySelector("#ask-form .ask-busy")`);
      await until(`document.querySelector("#ask-file .markdown-content").textContent.includes("Revised by the agent.")`);

      const approved = `document.querySelector('#ask-form .review-verdict[data-verdict="approved"]')`;
      const verdict = `document.querySelector("#ask-form .review-verdict input:checked")?.value`;
      const overall = `document.querySelector('#ask-form textarea[aria-label="Overall comment (optional)"]')`;
      await clickOn(approved);
      await until(`${verdict} === "approved"`);
      await clickOn(overall);
      await type("Looks good, go on.");
      await until(`${overall}.value === "Looks good, go on."`);

      // The agent asks again for the same file while the review is set aside: the new request opens on the file, with
      // the overall comment and without the verdict of the version before, whose answer stays readable.
      await clickOn(view("Conversation"));
      await until(`${mode} === "conversation"`);
      await evaluate(`${f}.host.page = { ...${f}.host.page, head: { ...${f}.host.page.head,
        handle: { ...${f}.host.page.head.handle, askId: "55555555-5555-4555-8555-555555555555" } } }`);
      await until(`${mode} === "file" && ${overall}?.value === "Looks good, go on."`, mode, 10_000);
      assert.equal(await value(`${verdict} ?? null`), null);
      assert.match(await value<string>(`document.querySelector("#ask-form .ask-review-verdict").textContent`), /The agent asked again: choose your verdict\./);
      assert.match(await value<string>(`document.querySelector(".ask-draft-recovery").textContent`), /Tomorrow/);
      await clickOn(`document.querySelector('#ask-form textarea[aria-label="Other answer"]')`);
      await type("Tomorrow");
      assert.equal(await value(disabled), true, "the answer waits for a verdict");
      await clickOn(approved);
      await until(`${verdict} === "approved" && !${disabled}`);
      // A question of a script goes before the review, which comes back as it was.
      await evaluate(`${f}.waiting = ${f}.host.page; ${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, immediate: true,
        handle: { ...${f}.waiting.head.handle, askId: "66666666-6666-4666-8666-666666666666" }, request: { questions: ${f}.waiting.head.request.questions, review: null } } }`);
      await until(`!document.querySelector("#ask-form .review-verdict") && !!document.querySelector("#ask-form .ask-question")`, undefined, 10_000);
      await evaluate(`${f}.host.page = ${f}.waiting`);
      await until(`${verdict} === "approved" && !${disabled}`, undefined, 10_000);
      assert.equal(await value(`document.querySelector("#ask-form .ask-answer").textContent`), "Submit review");
      assert.equal(await value(disabled), false);
      await clickOn(`document.querySelector("#ask-form .ask-answer")`);
      await until(`${f}.host.answers.length === 1`, `${f}.host.answers`);
      const answer = await value<{ expectedHostEpoch: string; action: { answers: unknown[]; review: unknown; handle: { askId: string } } }>(`${f}.host.answers[0]`);
      assert.deepEqual(answer.action.review, { verdict: "approved", overall: "Looks good, go on." });
      assert.deepEqual(answer.action.answers, [{ questionIndex: 0, selectedChoiceIndexes: [], freeformText: "Tomorrow" }]);
      assert.equal(answer.action.handle.askId, "55555555-5555-4555-8555-555555555555");
      assert.equal(answer.expectedHostEpoch, "11111111-1111-4111-8111-111111111111");
      assert.deepEqual(await value(`${f}.host.cancels.length`), 0);
    });

    await t.test("requests that replace each other leave no card of a verdict alone, and never lock the form", async () => {
      const chosen = `document.querySelector("#ask-form .review-verdict input:checked")?.value ?? null`;
      for (let round = 1; round <= 9; round++) {
        const askId = `77777777-7777-4777-8777-77777777777${round}`;
        await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askId}" } } }`);
        await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askId}-verdict"
          && (${chosen}) === ${round === 1 ? '"changes_requested"' : "null"}`, chosen, 10_000);
        assert.equal(await value(`document.querySelector("#ask-form .ask-form-fields").disabled`), false, `round ${round}`);
        await clickOn(`document.querySelector('#ask-form .review-verdict[data-verdict="approved"]')`);
        await until(`(${chosen}) === "approved"`);
      }
      // The answer to the first request is all there is to recover.
      assert.deepEqual(await value(`[...document.querySelectorAll(".ask-draft-recovery")].map(card => /Tomorrow/.test(card.textContent))`), [true]);
    });

    await t.test("unsaved file edits and unfinished inline comment drafts survive review replacement and intervening script questions", async () => {
      const askBlock = (lines: string) => `document.querySelector('#ask-file .markdown-content [data-source-lines="${lines}"]')`;
      const askAdd = `document.querySelector("#ask-file .review-block-gutter .review-block-add")`;
      const askComposer = `document.querySelector("#ask-file .review-block-host .review-editor textarea")`;
      // First: an unfinished inline comment draft survives replacement and an intervening script question while clean content reloads.
      await away();
      await mouse("mouseMoved", await inside(askBlock("5-5")));
      await until(`!!${askAdd}`);
      await click(await inside(askAdd));
      await until(`document.activeElement === ${askComposer} && !!${askComposer}`);
      await type("Keep this inline draft");
      await until(`${askComposer}.value === "Keep this inline draft"`);

      // In-place replacement reloads a clean file and keeps the inline comment draft.
      await evaluate(`${f}.host.files.set("plan.md", ${f}.plan + "\\n\\nClean replacement revision.")`);
      const askClean = "88888888-8888-4888-8888-888888888881";
      await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askClean}" } } }`);
      await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askClean}-verdict"`, undefined, 10_000);
      await until(`document.querySelector("#ask-file .markdown-content").textContent.includes("Clean replacement revision.")`);
      await until(`${askComposer}?.value === "Keep this inline draft"`);

      // Now switch to Source and make an unsaved edit in Monaco (click line 1 so the click doesn't land on the open comment zone).
      await clickOn(`[...document.querySelectorAll("#ask-file .ask-file-view button")].find(button => button.textContent === "Source")`);
      await until(`!!document.querySelector("#ask-file .ask-file-surface:not([hidden]) .monaco-editor .view-line")`);
      await clickOn(`document.querySelector("#ask-file .ask-file-surface .monaco-editor .view-line")`);
      await until(`!!document.activeElement?.closest("#ask-file .ask-file-surface .monaco-editor") && !document.activeElement?.closest(".review-zone")`);
      await type("UNSAVED_EDIT ");
      await until(`document.querySelector("#ask-file .ask-file-header strong")?.textContent === "plan.md *"`);
      const monacoHasUnsaved = `document.querySelector("#ask-file .ask-file-surface .monaco-editor .view-lines")?.textContent.includes("UNSAVED_EDIT")`;
      await until(monacoHasUnsaved);

      // Change the file on disk and replace the review in place: unsaved edits must survive (not be overwritten).
      await evaluate(`${f}.host.files.set("plan.md", "# Disk replacement\\n\\nMust not overwrite dirty editor.")`);
      const askDirtyInPlace = "88888888-8888-4888-8888-888888888882";
      await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askDirtyInPlace}" } } }`);
      await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askDirtyInPlace}-verdict"`, undefined, 10_000);
      await frames();
      assert.equal(await value(`document.querySelector("#ask-file .ask-file-header strong")?.textContent`), "plan.md *");
      assert.equal(await value(monacoHasUnsaved), true);

      // Replacement arriving while the session is busy (unmounting FileReview transiently until idle): unsaved edits survive.
      await evaluate(`${f}.state.setIdle(false)`);
      const askDirtyMidTurn = "88888888-8888-4888-8888-888888888883";
      await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askDirtyMidTurn}" } } }`);
      await until(`!document.querySelector("#ask-file .file-review")`, undefined, 10_000);
      await evaluate(`${f}.state.setIdle(true)`);
      await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askDirtyMidTurn}-verdict" && !!document.querySelector("#ask-file .file-review")`, undefined, 10_000);
      await until(`document.querySelector("#ask-file .ask-file-header strong")?.textContent === "plan.md *" && ${monacoHasUnsaved}`);

      // Intervening immediate script question (unmounts FileReview, then returns to the waiting review): unsaved edits survive.
      await evaluate(`${f}.dirtyWaiting = ${f}.host.page; ${f}.host.page = { ...${f}.dirtyWaiting, head: { ...${f}.dirtyWaiting.head, immediate: true,
        handle: { ...${f}.dirtyWaiting.head.handle, askId: "88888888-8888-4888-8888-888888888884" }, request: { questions: ${f}.dirtyWaiting.head.request.questions, review: null } } }`);
      await until(`!document.querySelector("#ask-file .file-review") && !!document.querySelector("#ask-form .ask-question")`, undefined, 10_000);
      await evaluate(`${f}.host.page = ${f}.dirtyWaiting`);
      await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askDirtyMidTurn}-verdict" && !!document.querySelector("#ask-file .file-review")`, undefined, 10_000);
      await until(`document.querySelector("#ask-file .ask-file-header strong")?.textContent === "plan.md *" && ${monacoHasUnsaved}`);

      // Save the edit and switch back to Rendered: the unfinished inline comment draft survived too.
      await clickOn(`[...document.querySelectorAll("#ask-file .ask-file-header button")].find(button => button.textContent === "Save")`);
      await until(`document.querySelector("#ask-file .ask-file-header strong")?.textContent === "plan.md"`);
      await clickOn(`[...document.querySelectorAll("#ask-file .ask-file-view button")].find(button => button.textContent === "Rendered")`);
      await until(`${askComposer}?.value === "Keep this inline draft"`);
    });

    await t.test("repeated replacements with question answers hitting the 8-draft cap keep recovery controls and Conversation switch reachable", async () => {
      // Discard the earlier recovery draft so we start from 0 retained drafts.
      while (await value<number>(`document.querySelectorAll(".ask-draft-recovery").length`) > 0) {
        await clickOn(`document.querySelector('.ask-draft-recovery button[aria-label="Discard"]')`);
        await until(`!![...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await clickOn(`[...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await frames();
      }
      assert.equal(await value(`document.querySelectorAll(".ask-draft-recovery").length`), 0);

      // Fill 8 consecutive rounds with actual question answers (each replacement detaches a recovery draft).
      for (let round = 1; round <= 8; round++) {
        const askId = `99999999-9999-4999-8999-99999999999${round}`;
        await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askId}" } } }`);
        await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askId}-verdict"`, undefined, 10_000);
        assert.equal(await value(`document.querySelector("#ask-form .ask-form-fields").disabled`), false, `round ${round}`);
        await clickOn(`document.querySelector('#ask-form textarea[aria-label="Other answer"]')`);
        await type(`Answer ${round}`);
        await until(`document.querySelector('#ask-form textarea[aria-label="Other answer"]').value === "Answer ${round}"`);
      }

      // 9th replacement arrives at the 8-draft cap with no active draft: fieldset is blocked, timeline is hidden,
      // yet BOTH the Conversation switch AND recovery Discard controls remain visible and enabled.
      const askCap = "99999999-9999-4999-8999-999999999999";
      await evaluate(`${f}.host.page = { ...${f}.waiting, head: { ...${f}.waiting.head, handle: { ...${f}.waiting.head.handle, askId: "${askCap}" } } }`);
      await until(`document.querySelector("#ask-form .review-verdict input")?.name === "ask-${askCap}-verdict" && document.querySelector("#ask-form .ask-form-fields").disabled`, undefined, 10_000);
      assert.equal(await value(`getComputedStyle(document.getElementById("ask-timeline")).display`), "none");
      const convButton = `[...document.querySelectorAll("#ask-form .ask-view button")].find(button => button.textContent === "Conversation")`;
      const fileButton = `[...document.querySelectorAll("#ask-form .ask-view button")].find(button => button.textContent === "File")`;
      assert.equal(await value(`${convButton}.disabled`), false, "Conversation switch stays enabled at draft cap");
      assert.equal(await value(`document.querySelectorAll("#ask-form .ask-draft-recovery").length`), 8);
      assert.equal(await value(`document.querySelector("#ask-form .ask-draft-recovery").getBoundingClientRect().height > 0`), true, "recovery cards are visible in file mode");
      assert.equal(await value(`document.querySelector('#ask-form .ask-draft-recovery button[aria-label="Discard"]').disabled`), false);

      // Switching to Conversation and back works even at capacity.
      await clickOn(convButton);
      await until(`document.querySelector("#ask-file").dataset.mode === "conversation" && getComputedStyle(document.getElementById("ask-timeline")).display !== "none"`);
      assert.equal(await value(`document.querySelectorAll("#ask-timeline .ask-draft-recovery").length`), 8);
      await clickOn(fileButton);
      await until(`document.querySelector("#ask-file").dataset.mode === "file"`);

      // Discarding one recovery card directly inside the file review card immediately unlocks the form.
      await clickOn(`document.querySelector('#ask-form .ask-draft-recovery button[aria-label="Discard"]')`);
      await until(`!![...document.querySelectorAll("#ask-form .ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
      await clickOn(`[...document.querySelectorAll("#ask-form .ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
      await until(`!document.querySelector("#ask-form .ask-form-fields").disabled && document.querySelectorAll("#ask-form .ask-draft-recovery").length === 7`);
      await clickOn(`document.querySelector('#ask-form textarea[aria-label="Other answer"]')`);
      await type("Unlocked");
      await until(`document.querySelector('#ask-form textarea[aria-label="Other answer"]').value === "Unlocked"`);
    });

    await t.test("plain ask while busy queues answers, not_admitted restores draft with reason, and unconfirmed rows clear or dismiss", async () => {
      // Discard leftover recovery drafts from the draft-cap subtest above so the form is unlocked.
      while (await value<number>(`document.querySelectorAll(".ask-draft-recovery").length`) > 0) {
        await clickOn(`document.querySelector('.ask-draft-recovery button[aria-label="Discard"]')`);
        await until(`!![...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await clickOn(`[...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await frames();
      }
      const plainAskId = "77777777-7777-4777-8777-777777777777";
      await evaluate(`${f}.state.setIdle(true);
        const baseHandle = { ...${f}.waiting.head.handle, askId: "${plainAskId}", responseGeneration: "0" };
        const plainQuestions = [{ title: "Deploy", question: "Where should it run?", description: null, allowMultiSelect: false, isOptional: false,
          choices: [{ title: "Staging", description: null }, { title: "Production", description: null }], freeform: { title: "Notes", placeholder: "Details" } }];
        ${f}.host.page = { status: "ok", hostEpoch: ${f}.host.page.hostEpoch, sessionId: ${f}.host.page.sessionId, hasMore: false, latest: null,
          head: { handle: baseHandle, state: "pending", immediate: false, request: { questions: plainQuestions, review: null } } };
        let attempts = 0;
        ${f}.host.answerHandler = async (req) => {
          attempts++;
          if (attempts === 1) {
            const disp = { actionId: req.action.actionId, handle: req.action.handle, status: "not_admitted", runId: null, reason: "busy" };
            ${f}.host.page = { ...${f}.host.page, latest: disp, head: { ...${f}.host.page.head, handle: { ...req.action.handle, responseGeneration: "1" } } };
            return { status: "ok", hostEpoch: req.expectedHostEpoch, disposition: disp };
          }
          if (attempts === 2) {
            const disp = { actionId: req.action.actionId, handle: req.action.handle, status: "not_admitted", runId: null, reason: "capacity" };
            ${f}.host.page = { ...${f}.host.page, latest: disp, head: { ...${f}.host.page.head, handle: { ...req.action.handle, responseGeneration: "2" } } };
            return { status: "ok", hostEpoch: req.expectedHostEpoch, disposition: disp };
          }
          const disp = { actionId: req.action.actionId, handle: req.action.handle, status: "admitted", runId: "queue-1" };
          ${f}.host.page = { ...${f}.host.page, latest: disp, head: null };
          return { status: "ok", hostEpoch: req.expectedHostEpoch, disposition: disp };
        };`);
      await until(`document.querySelector("#ask-form .ask-question h4")?.textContent === "Where should it run?"`, undefined, 10_000);
      // Discard the single recovery card created when the previous subtest's active draft was replaced.
      while (await value<number>(`document.querySelectorAll(".ask-draft-recovery").length`) > 0) {
        await clickOn(`document.querySelector('.ask-draft-recovery button[aria-label="Discard"]')`);
        await until(`!![...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await clickOn(`[...document.querySelectorAll(".ask-draft-recovery button")].find(button => button.textContent === "Discard")`);
        await frames();
      }
      await until(`!document.querySelector("#ask-form .ask-form-fields").disabled`);

      // Select a choice and type freeform text while the session becomes busy: plain ask stays submittable as "Queue answer".
      await clickOn(`document.querySelector('#ask-form .ask-choice input[value="1"]')`);
      await clickOn(`document.querySelector('#ask-form textarea[aria-label="Notes"]')`);
      await type("Keep canary first");
      await until(`document.querySelector('#ask-form textarea[aria-label="Notes"]').value === "Keep canary first"`);
      await evaluate(`${f}.state.setIdle(false)`);
      await until(`document.querySelector("#ask-form .ask-answer")?.textContent?.includes("Queue answer") && !document.querySelector("#ask-form .ask-answer")?.disabled`);

      // First submit returns not_admitted (reason: busy) and rotates responseGeneration 0 -> 1 while STILL busy:
      // the form stays visible, selected choice AND typed text survive in-place, the reason is shown, and Dismiss removes the row.
      await clickOn(`document.querySelector("#ask-form .ask-answer")`);
      await until(`document.querySelector("#ask-timeline .ask-unsettled")?.textContent?.includes("the session is busy")`, undefined, 10_000);
      await until(`!!document.querySelector("#ask-form .ask-form-fields") && !document.querySelector("#ask-form .ask-form-fields").disabled`, undefined, 10_000);
      assert.equal(await value(`document.querySelector('#ask-form .ask-choice input[value="1"]')?.checked`), true, "choice preserved after not_admitted");
      assert.equal(await value(`document.querySelector('#ask-form textarea[aria-label="Notes"]')?.value`), "Keep canary first", "freeform text preserved after not_admitted");
      assert.equal(await value(`!!document.querySelector('#ask-timeline .ask-unsettled button[aria-label="Dismiss"]')`), true, "dismiss button rendered");
      assert.equal(await value(`!![...document.querySelectorAll('#ask-timeline .ask-unsettled button')].find(b => b.textContent === "Check")`), false, "observed refusal hides redundant Check button");
      await clickOn(`document.querySelector('#ask-timeline .ask-unsettled button[aria-label="Dismiss"]')`);
      await until(`!document.querySelector("#ask-timeline .ask-unsettled")`, undefined, 10_000);

      // Second submit returns not_admitted (reason: capacity) -> shows reason, preserves draft; third submit admits and auto-clears the row.
      await clickOn(`document.querySelector("#ask-form .ask-answer")`);
      await until(`document.querySelector("#ask-timeline .ask-unsettled")?.textContent?.includes("too many pending commands")`, undefined, 10_000);
      await until(`!!document.querySelector("#ask-form .ask-form-fields") && !document.querySelector("#ask-form .ask-form-fields").disabled`, undefined, 10_000);
      assert.equal(await value(`document.querySelector('#ask-form textarea[aria-label="Notes"]')?.value`), "Keep canary first", "freeform text preserved across second not_admitted");

      await clickOn(`document.querySelector("#ask-form .ask-answer")`);
      await until(`!document.querySelector("#ask-form .ask-form") && !document.querySelector("#ask-timeline .ask-unsettled")`, undefined, 10_000);
      await evaluate(`${f}.host.answerHandler = undefined; ${f}.state.setIdle(true)`);
    });

    await t.test("a worktree-only ignored plan is read from the request's checkout, without asking git for a diff", async () => {
      await evaluate(`${f}.state.show("worktree")`);
      await until(`!!document.querySelector("#worktree-file .markdown-content h1") || !!document.querySelector("#worktree-file .bp6-non-ideal-state")`);
      assert.equal(await value(`document.querySelector("#worktree-file .markdown-content h1")?.textContent`), "Worktree-only ignored plan");
      assert.deepEqual(await value(`${f}.worktreeReads.map(request => ({ projectId: request.projectId, worktree: request.worktree, path: request.path }))`),
        [{ projectId: "p", worktree: "C:/worktrees/outside-project", path: ".alta/plans/worktree-only.md" }]);
      assert.equal(await value(`[...document.querySelectorAll("#worktree-file button")].some(button => button.textContent === "Save")`), false);
    });

    assert.deepEqual(page.errors, []);
  } finally {
    await page.close();
  }
});
