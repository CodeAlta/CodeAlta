import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdir, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, endBrowser, waitForBrowserPort } from "../browserTarget";
import type { Ask } from "./contract";
import { fixtureMachines, pageFiles, session, startFixtureServer, workItem } from "./fixtureServer";
import { devToolsAnswerLimit, pageWaitLimit, testLimit, testLimitRanOut } from "../testTime";

const edge = browserExecutable;
// Where the pictures of this test go, when a person wants to look at them.
const shots = process.env.CODEALTA_SHOTS ?? "";

const questions: Ask = {
  id: "ask1", revision: "1", state: "pending", review: null,
  questions: [
    {
      title: "Database", question: "Which database should the parser cache use?", description: "Both are supported by the build.",
      choices: [{ title: "Postgres", description: "Shared with the service" }, { title: "SQLite", description: "A file next to the cache" }],
      freeform: { title: "Notes", placeholder: "Anything to add" },
    },
    { title: "Name", question: "What should the cache be called?", description: null, choices: [], freeform: { title: null, placeholder: null } },
  ],
};

// What the live stream says of the ask of a session.
const mark = (ask: Ask) => ({ id: ask.id, revision: ask.revision, state: ask.state, immediate: !!ask.immediate });

// A question of a script, which waits while its turn runs.
const scripted: Ask = {
  id: "ask4", revision: "0", state: "pending", immediate: true, review: null,
  questions: [{ title: "Deploy", question: "Deploy the cache now?", description: null, choices: [{ title: "Yes", description: null }, { title: "Later", description: null }], freeform: null }],
};

const review: Ask = {
  id: "ask2", revision: "3", state: "pending", questions: [],
  review: { kind: "file", path: "docs/plan.md", title: null, message: "Here is the plan of the **cache**.", comments: 0 },
};

test("the phone page answers the questions and the review requests of agents as the desktop does", { skip: !edge, timeout: testLimit(120_000) }, async () => {
  const directory = await mkdtemp(join(tmpdir(), "codealta-mobile-ask-"));
  let browser: ReturnType<typeof spawn> | undefined, socket: WebSocket | undefined;
  const bundle = await build({ entryPoints: [fileURLToPath(new URL("./main.ts", import.meta.url))], bundle: true, format: "esm", platform: "browser",
    write: false, outdir: join(directory, "out"), external: ["pele/lazy"], loader: { ".woff2": "file", ".woff": "file", ".ttf": "file" }, define: { "process.env.NODE_ENV": '"production"' }, logLevel: "silent" });
  const script = bundle.outputFiles.find(file => file.path.endsWith(".js"))!.text, style = bundle.outputFiles.find(file => file.path.endsWith(".css"))!.text;
  const server = await startFixtureServer(await pageFiles(script, style));
  server.state.sessions = [
    session("s1", "Cache the parser", "p1", 2, { kind: "assistant", line: "Two questions first.", asking: mark(questions) }),
    session("s2", "Plan the cache", "p1", 5, { kind: "assistant", line: "The plan is ready.", asking: mark(review) }),
    session("s3", "Write the docs", "p2", 30),
    session("s4", "Deploy the cache", "p2", 40, { live: "running", kind: "assistant", line: "The script asks.", asking: mark(scripted) }),
  ];
  server.state.asks.set("s1", questions);
  server.state.asks.set("s2", review);
  server.state.asks.set("s4", scripted);
  server.state.askFiles.set("s2", "# Cache plan\n\nSee [the cache notes](notes.md).\n\n" + Array.from({ length: 80 }, (_, index) => `- Step ${index + 1} of the plan.`).join("\n"));
  // The project of the review keeps its plans in `docs`.
  server.state.machines = fixtureMachines().slice(0, 1);
  server.state.work = [workItem("earlier", "An earlier plan", "p1", { kind: "plan", file: "docs/earlier.md" })];
  const failures: string[] = [];
  try {
    browser = spawn(edge!, [...browserBaseArgs, `--user-data-dir=${join(directory, "profile")}`, "--remote-debugging-port=0", "about:blank"],
      { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(directory, "profile"), browser);
    const pages = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(testLimit(5000)) })).json() as { type: string; url: string; webSocketDebuggerUrl: string }[];
    socket = new WebSocket(pages.find(p => p.type === "page")!.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", reject, { once: true }); });
    let sequence = 0;
    type Reply = { result?: { value?: unknown }; exceptionDetails?: unknown };
    const pending = new Map<number, (reply: { result?: Reply; error?: unknown }) => void>();
    socket.addEventListener("message", message => {
      const m = JSON.parse(String(message.data));
      if (pending.has(m.id)) { pending.get(m.id)!(m); pending.delete(m.id); }
      if (m.method === "Runtime.exceptionThrown") failures.push(JSON.stringify(m.params.exceptionDetails));
      if (m.method === "Log.entryAdded" && (m.params.entry.source === "security" || m.params.entry.level === "error")
        && !/status of 40[14]|favicon/.test(m.params.entry.text)) failures.push(`${m.params.entry.source}: ${m.params.entry.text}`);
    });
    const command = (method: string, params: object = {}) => new Promise<Reply>((resolve, reject) => {
      const id = ++sequence;
      const timer = setTimeout(() => { pending.delete(id); reject(new Error(testLimitRanOut(devToolsAnswerLimit, `the answer to ${method}`))); }, devToolsAnswerLimit);
      pending.set(id, reply => { clearTimeout(timer); reply.error ? reject(new Error(JSON.stringify(reply.error))) : resolve(reply.result ?? {}); });
      socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async <T,>(expression: string): Promise<T> => {
      const reply = await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
      assert.equal(reply.exceptionDetails, undefined, JSON.stringify(reply.exceptionDetails));
      return reply.result?.value as T;
    };
    const waitFor = async (expression: string, what: string, timeout = pageWaitLimit) => {
      const deadline = Date.now() + timeout;
      while (Date.now() < deadline) {
        if (await evaluate<boolean>(`!!(${expression})`)) return;
        await new Promise(resolve => setTimeout(resolve, 50));
      }
      assert.fail(`${what}: not seen within ${timeout} ms (${expression})`);
    };
    const typeInto = (selector: string, text: string) => evaluate(`(() => { const box = document.querySelector(${JSON.stringify(selector)}); box.focus(); box.value = ${JSON.stringify(text)}; box.dispatchEvent(new Event("input", { bubbles: true })); })()`);
    const click = (selector: string) => evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
    const text = (selector: string) => evaluate<string | null>(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? null`);
    const texts = (selector: string) => evaluate<string[]>(`[...document.querySelectorAll(${JSON.stringify(selector)})].map(e => e.textContent)`);
    const shown = (selector: string) => `(() => { const e = document.querySelector(${JSON.stringify(selector)}); return !!e && !e.closest("[hidden]") && e.getClientRects().length > 0; })()`;
    const posts = (path: string) => server.requests.filter(r => r.method === "POST" && r.path === path);
    const fits = () => evaluate<boolean>("document.documentElement.scrollWidth <= innerWidth && (() => { const bar = document.getElementById('ask'); return bar.scrollWidth <= bar.clientWidth; })()");
    const shot = async (name: string) => {
      if (!shots) return;
      await mkdir(shots, { recursive: true });
      await writeFile(join(shots, name), Buffer.from(((await command("Page.captureScreenshot", { format: "png" })) as { data: string }).data, "base64"));
    };

    await command("Runtime.enable"); await command("Log.enable"); await command("Page.enable");
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: shots ? 3 : 2, mobile: true });
    await command("Page.navigate", { url: `${server.origin}/#k=${server.state.token}` });
    await waitFor(`document.querySelectorAll("#sessions .row").length === 4`, "the list of sessions");
    if (await evaluate<boolean>(shown("#install-bar"))) await click("#install-later");

    // The list says which sessions wait for an answer, as the tabs of the desktop do.
    assert.equal(await text('.row[data-id="s1"] .waiting-badge'), "Waits for your answer");
    assert.equal(await text('.row[data-id="s3"] .waiting-badge'), null);
    assert.equal(await text('.row[data-id="s4"] .waiting-badge'), "Waits for your answer", "a question of a script, while its turn runs");
    await shot("01-list-asking.png");

    // The questions take the place of the composer: the badge, the steps, the question, its choices as numbered cards.
    await evaluate(`location.hash = "#/session/s1"`);
    await waitFor(shown("#ask .ask-card"), "the questions of the agent");
    assert.equal(await evaluate("document.getElementById('composer').hidden"), true, "no composer while the agent asks");
    assert.equal(await evaluate("!!document.querySelector('#ask #foot')"), true, "the footer goes with the bar");
    assert.equal((await text("#ask .ask-badge"))?.trim(), "Questions for you");
    assert.deepEqual(await texts("#ask .ask-step-title"), ["Database", "Name"]);
    assert.equal(await text("#ask .ask-question h4"), "Which database should the parser cache use?");
    assert.equal(await text("#ask .ask-question .detail"), "Both are supported by the build.");
    assert.deepEqual(await texts("#ask .ask-choice-number"), ["1", "2"]);
    assert.deepEqual(await evaluate("[...document.querySelectorAll('#ask .ask-choice')].map(c => c.hasAttribute('data-selected'))"), [false, false], "nothing is preselected");
    assert.equal(await text("#ask .ask-freeform > span"), "Notes");
    assert.equal(await text("#ask .ask-answer"), "Next");
    assert.equal(await evaluate("document.querySelector('#ask .ask-back').disabled"), true);
    assert.equal(await fits(), true, "nothing wider than the phone");
    await shot("02-question.png");

    // A choice, a note, then the next question; Back keeps what was answered.
    await click("#ask .ask-choice:nth-child(2) input");
    await waitFor(`document.querySelector('#ask .ask-choice:nth-child(2)').hasAttribute('data-selected')`, "the second choice picked");
    await typeInto('#ask textarea[data-field="text"]', "Keep it small");
    await click("#ask .ask-answer");
    await waitFor(`document.querySelector('#ask .ask-question h4')?.textContent === "What should the cache be called?"`, "the second question");
    assert.equal(await evaluate("document.activeElement?.dataset.field"), "text", "the focus in its field");
    assert.deepEqual(await evaluate("[...document.querySelectorAll('#ask [data-step]')].map(b => b.dataset.state)"), ["seen", "current"]);
    assert.equal(await text("#ask .ask-freeform > span"), "Answer");
    assert.equal(await evaluate(`document.querySelector('#ask textarea[data-field="text"]').maxLength`), 8192 - "Keep it small".length, "the answers share one limit");
    assert.equal(await text("#ask .ask-answer"), "Submit");
    await typeInto('#ask textarea[data-field="text"]', "parser-cache");
    await click("#ask .ask-back");
    await waitFor(`document.querySelector('#ask .ask-choice:nth-child(2)')?.hasAttribute('data-selected')`, "the first question as it was answered");
    assert.equal(await evaluate(`document.querySelector('#ask textarea[data-field="text"]').value`), "Keep it small");
    await click('#ask [data-step="1"]');
    await waitFor(`document.querySelector('#ask .ask-answer')?.textContent === "Submit"`, "the last question again");

    // Submit sends every answer, as the desktop does, and the composer comes back.
    await click("#ask .ask-answer");
    await waitFor(`document.getElementById('ask').hidden && !document.getElementById('composer').hidden`, "the composer after the answer");
    const answer = posts("/api/sessions/s1/ask/answer");
    assert.equal(answer.length, 1);
    const sent = answer[0].body as { actionId: string; askId: string; revision: string; answers: unknown[]; review?: unknown };
    assert.match(sent.actionId, /^[0-9a-f-]{36}$/);
    assert.deepEqual({ ...sent, actionId: "" }, {
      actionId: "", askId: "ask1", revision: "1",
      answers: [{ question: 0, choices: [1], text: "Keep it small" }, { question: 1, choices: [], text: "parser-cache" }],
    });
    assert.equal(await evaluate("!!document.querySelector('#composer #foot')"), true);

    // A new question while a turn runs waits for the turn to end, then takes the place of the composer.
    const next: Ask = { ...questions, id: "ask3", questions: [questions.questions[0]] };
    server.state.asks.set("s1", next);
    server.push({ ...server.state.sessions[0].live!, live: "running", asking: mark(next) });
    await new Promise(resolve => setTimeout(resolve, 400));
    assert.equal(await evaluate("document.getElementById('ask').hidden"), true, "not while the turn runs");
    server.push({ ...server.state.sessions[0].live!, live: "idle", asking: mark(next) });
    await waitFor(shown("#ask .ask-card"), "the new question once the turn ended");
    assert.equal((await text("#ask .ask-badge"))?.trim(), "A question for you");
    assert.equal(await evaluate("document.querySelectorAll('#ask .ask-steps').length"), 0, "one question has no steps");
    assert.equal(await text("#ask .ask-answer"), "Submit");

    // A question of a script is answered while its turn runs. An answer the computer still sends shows read-only; the session
    // does not take it, the ask waits again in a new revision, and the draft is still there to answer it again.
    await evaluate(`location.hash = "#/session/s4"`);
    await waitFor(shown("#ask .ask-card"), "the question of the script while the turn runs");
    assert.equal(await evaluate("document.getElementById('composer').hidden"), true);
    const disabled = "document.querySelector('#ask .ask-answer').disabled";
    assert.equal(await evaluate(disabled), true);
    assert.equal(await text("#ask .ask-freeform > span"), "Other answer");
    await click("#ask .ask-choice:nth-child(2) input");
    assert.equal(await evaluate(disabled), false);
    await click("#ask .ask-choice:nth-child(2) input");
    assert.equal(await evaluate(disabled), true);
    await typeInto('#ask textarea[data-field="text"]', "After the release");
    assert.equal(await evaluate(disabled), false);
    server.state.askResult = { ok: true, status: "submitting", pending: true, error: null };
    server.state.askAfter = { ...scripted, state: "submitting" };
    await click("#ask .ask-answer");
    await waitFor(shown('#ask .ask-notice[data-mode="sending"]'), "the answer on its way, read-only");
    assert.match(await text("#ask .ask-notice") ?? "", /Sending your answer/);
    assert.equal(await evaluate("document.getElementById('composer').hidden"), true, "no composer while the answer goes");
    const { actionId: first, answers } = posts("/api/sessions/s4/ask/answer")[0].body as { actionId: string; answers: unknown[] };
    assert.deepEqual(answers, [{ question: 0, choices: [], text: "After the release" }]);
    const again: Ask = { ...scripted, revision: "1" };
    server.state.asks.set("s4", again);
    server.push({ ...server.state.sessions[3].live!, asking: mark(again) });
    await waitFor(shown("#ask .ask-answer"), "the question again, in its new revision");
    assert.equal(await text("#ask .ask-note"), "The session did not take the answer. Try again.");
    assert.equal(await evaluate(`document.querySelector('#ask textarea[data-field="text"]').value`), "After the release", "the draft is kept");
    assert.equal(await evaluate("document.querySelector('#ask .ask-choice input:checked')"), null);
    await click("#ask .ask-answer");
    await waitFor(`document.getElementById('ask').hidden && !document.getElementById('composer').hidden`, "the composer once the session took it");
    const retried = posts("/api/sessions/s4/ask/answer")[1].body as { actionId: string; revision: string };
    assert.equal(retried.revision, "1");
    assert.notEqual(retried.actionId, first, "a new answer for the new revision");

    // An answer whose outcome the computer cannot tell: the card says to check on the computer.
    const unknown: Ask = { ...scripted, id: "ask5", state: "indeterminate" };
    server.state.asks.set("s4", unknown);
    server.push({ ...server.state.sessions[3].live!, asking: mark(unknown) });
    await waitFor(shown('#ask .ask-notice[data-mode="unknown"]'), "the outcome to check on the computer");
    assert.match(await text("#ask .ask-notice") ?? "", /Check the session on the computer/);
    assert.equal(await fits(), true, "nothing wider than the phone");

    // A review request of a file: the file above a short card, headed by the message and where comments are written.
    await evaluate(`location.hash = "#/session/s2"`);
    await waitFor(shown("#ask .ask-review-verdict"), "the review request");
    assert.equal((await text("#ask .ask-badge"))?.trim(), "Review requestedplan.md");
    await waitFor(`document.querySelector('#ask .ask-file-content h1')?.textContent === "Cache plan"`, "the file under review");
    assert.equal(await text("#ask .ask-file .ask-review-message strong"), "cache");
    assert.match(await text("#ask .ask-file .ask-review-where") ?? "", /on the computer/);
    assert.equal(await evaluate("document.querySelector('#ask .ask-card .ask-review-message, #ask .ask-card .ask-review-where')"), null);
    assert.deepEqual(await texts("#ask .ask-view button"), ["Plan", "Conversation"]);
    const cardHeight = await evaluate<number>("document.querySelector('#ask .ask-card').offsetHeight");
    const fileHeight = await evaluate<number>("document.querySelector('#ask .ask-file').clientHeight");
    assert.ok(cardHeight < 300 && fileHeight - cardHeight > 350, `a short card (${cardHeight}) over the file (${fileHeight})`);
    assert.equal(await evaluate(shown("#ask .ask-review-counts")), false, "no count without a comment");
    await shot("03-review-file.png");

    // Reading on folds the card, without moving the file.
    const folded = "document.querySelector('#ask .ask-card').hasAttribute('data-folded')";
    const scrollFile = (top: number | string) => evaluate(`(() => { const pane = document.querySelector('#ask .ask-file'); pane.scrollTop = ${top}; })()`);
    await scrollFile(300);
    await waitFor(folded, "the card folded");
    assert.equal(await evaluate("document.querySelector('#ask .ask-file').clientHeight"), fileHeight);
    assert.equal(await evaluate(shown("#ask .ask-answer")), false);
    assert.ok(await evaluate<number>("document.querySelector('#ask .ask-card').offsetHeight") < 80, "one line");
    assert.equal(await text("#ask .ask-unfold"), "Review", "no question to count");
    await shot("04-review-folded.png");

    // The conversation: the card is a bar above the composer, which sends a prompt while the review waits.
    await click('#ask .ask-view button[data-view="conversation"]');
    await waitFor(`${shown("#composer")} && ${shown("#prompt")}`, "the composer of the conversation");
    assert.equal(await evaluate("document.querySelector('#ask .ask-answer, #ask .ask-review-verdict')"), null, "the bar only");
    assert.equal(await evaluate(shown("#ask .ask-file")), false);
    assert.equal(await evaluate("document.getElementById('ask').getBoundingClientRect().bottom <= document.getElementById('composer').getBoundingClientRect().top + 1"), true, "the bar above the composer");
    assert.equal(await fits(), true, "nothing wider than the phone");
    await shot("05-review-conversation.png");
    // While the session runs on that prompt, the review stays, and cannot be submitted.
    server.push({ ...server.state.sessions[1].live!, live: "running", asking: mark(review) });
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(shown("#ask .ask-card")), true, "the review stays while the session runs");
    server.state.askFiles.set("s2", server.state.askFiles.get("s2")! + "\n- Revised by the agent.");
    await click('#ask .ask-view button[data-view="file"]');
    await waitFor(`document.querySelector('#ask .ask-answer')?.disabled && ${shown("#ask .ask-busy")}`, "no answer while the session runs");
    assert.equal(await evaluate("document.querySelector('#ask .ask-file').scrollTop"), 300, "the place in the file is kept");
    server.push({ ...server.state.sessions[1].live!, live: "idle", asking: mark(review) });
    await waitFor(`!document.querySelector('#ask .ask-answer').disabled && document.querySelector('#ask .ask-file-content').textContent.includes("Revised by the agent.")`, "the file read again once the run ended");
    assert.equal(await evaluate("document.getElementById('composer').hidden"), true);
    assert.deepEqual(await texts("#ask .review-verdict strong"), ["Approve", "Request changes", "Comment"]);
    assert.equal(await evaluate("document.querySelector('#ask .review-verdict[data-selected]')?.dataset.verdict"), "approved", "no comment: approval");
    assert.equal(await text("#ask .ask-answer"), "Submit review");
    await click('#ask input[data-verdict="commented"]');
    await waitFor(`document.querySelector('#ask .ask-answer').disabled`, "a comment-only review with nothing to say");
    assert.equal(await evaluate(shown("#ask .ask-review-hint")), true);
    await typeInto('#ask textarea[data-field="overall"]', "Fine, but name the tables.");
    await waitFor(`!document.querySelector('#ask .ask-answer').disabled`, "something to say");
    assert.equal(await fits(), true, "nothing wider than the phone");

    // A question of a script goes before the review, which comes back as it was.
    server.state.asks.set("s2", scripted);
    server.push({ ...server.state.sessions[1].live!, asking: mark(scripted) });
    await waitFor(`document.querySelector('#ask .ask-question h4')?.textContent === "Deploy the cache now?"`, "the question of the script");
    server.state.asks.set("s2", review);
    server.push({ ...server.state.sessions[1].live!, asking: mark(review) });
    await waitFor(`document.querySelector('#ask .review-verdict[data-selected]')?.dataset.verdict === "commented"`, "the review with its verdict");

    // The agent asks again for the same file: the overall comment stays, the verdict is chosen again.
    const revised: Ask = { ...review, id: "ask6", revision: "0" };
    server.state.asks.set("s2", revised);
    server.push({ ...server.state.sessions[1].live!, asking: mark(revised) });
    await waitFor("document.querySelector('#ask .review-verdict') && !document.querySelector('#ask .review-verdict[data-selected], #ask .review-verdict input:checked')", "the new request, without a verdict");
    assert.equal(await evaluate(disabled), true);
    assert.equal(await text("#ask .ask-review-hint"), "The agent asked again: choose your verdict.");
    assert.equal(await evaluate(`document.querySelector('#ask textarea[data-field="overall"]').value`), "Fine, but name the tables.");
    await click('#ask input[data-verdict="commented"]');
    await waitFor(`!(${disabled})`, "ready to submit once the file finished loading");
    await shot("06-review.png");

    // Out-of-order file reads do not overwrite newer content, and submission stays disabled while post-turn refresh is in flight.
    const deferred = <T,>() => {
      let resolve!: (value: T) => void;
      const promise = new Promise<T>(r => { resolve = r; });
      return { promise, resolve };
    };
    const staleRead = deferred<{ text: string; truncated: boolean; error: null }>();
    const freshRead = deferred<{ text: string; truncated: boolean; error: null }>();
    let fileReads = 0;
    server.state.askFileRead = (id, askId) => {
      if (id !== "s2" || askId !== revised.id) return Promise.resolve(undefined);
      fileReads++;
      return fileReads === 1 ? staleRead.promise : freshRead.promise;
    };
    server.push({ ...server.state.sessions[1].live!, live: "running", asking: mark(revised) });
    await waitFor(`${disabled} && ${shown("#ask .ask-busy")}`, "busy during turn before refresh");
    server.push({ ...server.state.sessions[1].live!, live: "idle", asking: mark(revised) });
    await waitFor(`!(${shown("#ask .ask-busy")})`, "session idle while post-turn file refresh is in flight");
    assert.equal(fileReads, 1, "post-turn refresh started");
    assert.equal(await evaluate(disabled), true, "submission stays disabled while post-turn file refresh is in flight");
    // Switch to Conversation and back to trigger a second read while the first is still pending.
    await click('#ask .ask-view button[data-view="conversation"]');
    await waitFor(shown("#composer"), "switched to conversation during slow read");
    await click('#ask .ask-view button[data-view="file"]');
    await waitFor(`document.querySelector('#ask .ask-file') && !document.querySelector('#ask .ask-file').hidden`, "switched back to file");
    assert.equal(fileReads, 2, "second read started");
    assert.equal(await evaluate(disabled), true, "still disabled while second read is in flight");
    // Complete the newer read FIRST, then resolve the older slower read: newer content must remain.
    freshRead.resolve({ text: "# Fresh plan\n\nNewest revision from second read.", truncated: false, error: null });
    await waitFor(`document.querySelector('#ask .ask-file-content')?.textContent.includes("Newest revision from second read.") && !(${disabled})`, "newer content shown and submit enabled");
    staleRead.resolve({ text: "# Stale plan\n\nOlder slower response.", truncated: false, error: null });
    await new Promise(resolve => setTimeout(resolve, 150));
    assert.equal(await evaluate(`document.querySelector('#ask .ask-file-content')?.textContent.includes("Newest revision from second read.")`), true, "stale out-of-order response ignored");
    assert.equal(await evaluate(`document.querySelector('#ask .ask-file-content')?.textContent.includes("Older slower response.")`), false);
    server.state.askFileRead = null;

    // A pending prompt submission from Conversation keeps the review busy until it settles, even before live SSE flips to running.
    const promptWait = deferred<void>();
    server.state.promptHeld.set("s2", promptWait.promise);
    await click('#ask .ask-view button[data-view="conversation"]');
    await waitFor(shown("#prompt"), "composer shown for in-flight prompt test");
    await typeInto("#prompt", "Tighten step 2");
    await click("#send");
    await click('#ask .ask-view button[data-view="file"]');
    await waitFor(`${disabled} && ${shown("#ask .ask-busy")}`, "busy while prompt submission is in flight");
    promptWait.resolve();
    server.state.promptHeld.delete("s2");
    await waitFor(`!(${shown("#ask .ask-busy")}) && !(${disabled})`, "idle and refreshed after prompt submission finishes");

    // An answer the session did not take says why, and the review stays to be answered.
    server.state.askResult = { ok: false, status: "rejected", error: "This question was answered or changed meanwhile." };
    await click("#ask .ask-answer");
    await waitFor(`document.querySelector('#ask .ask-note')?.textContent === "This question was answered or changed meanwhile."`, "why the answer did not go");
    assert.deepEqual((posts("/api/sessions/s2/ask/answer")[0].body as { review: unknown }).review, { verdict: "commented", overall: "Fine, but name the tables." });
    assert.equal(await evaluate(shown("#ask .ask-card")), true);

    // A review that also asks questions: its card takes half the screen at most, with its buttons in reach.
    const asking: Ask = { ...review, id: "ask7", revision: "0", questions: questions.questions, review: { ...review.review!, title: "Cache" } };
    server.state.asks.set("s2", asking);
    server.push({ ...server.state.sessions[1].live!, asking: mark(asking) });
    await waitFor(`document.querySelector('#ask .ask-question h4') && document.querySelector('#ask .ask-file-content h1') && !(${folded})`, "the review with questions");
    await click('#ask input[data-verdict="commented"]');
    const measure = () => evaluate<{ bar: number; card: number; answerInside: boolean }>(`(() => {
      const box = selector => document.querySelector(selector).getBoundingClientRect();
      const card = box('#ask .ask-card'), answer = box('#ask .ask-answer');
      return { bar: box('#ask').height, card: card.height, answerInside: answer.top >= card.top && answer.bottom <= card.bottom + 1 };
    })()`);
    const tall = await measure();
    assert.ok(tall.card <= tall.bar * 0.56 && tall.answerInside, JSON.stringify(tall));
    assert.equal(await fits(), true, "nothing wider than the phone");
    await shot("07-review-questions.png");
    // A short screen, as over a keyboard or on a phone held sideways: the card takes most of it.
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: 460, deviceScaleFactor: shots ? 3 : 2, mobile: true });
    await waitFor("(() => { const bar = document.getElementById('ask'); return bar.offsetHeight < 460 && document.querySelector('#ask .ask-card').offsetHeight > bar.offsetHeight * 0.8; })()", "a taller card on a short screen");
    const short = await measure();
    assert.ok(short.card <= short.bar * 0.86 && short.answerInside, JSON.stringify(short));
    await shot("07-review-questions-short.png");
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: shots ? 3 : 2, mobile: true });
    await waitFor("document.querySelector('#ask .ask-card').offsetHeight < document.getElementById('ask').offsetHeight * 0.56", "half the screen again");

    // Over a keyboard, which covers the window and may move the top bar out of sight: the card has the height it needs from
    // the top of what is seen, and the file what is left.
    const keyboard = (height: number, offsetTop: number) => evaluate(`(() => {
      for (const [name, value] of [["height", ${height}], ["offsetTop", ${offsetTop}]]) if (${height}) Object.defineProperty(visualViewport, name, { configurable: true, value }); else delete visualViewport[name];
      visualViewport.dispatchEvent(new Event("resize"));
    })()`);
    const typing = () => evaluate<{ top: number; bottom: number; file: number; above: boolean; card: number; scrolls: boolean; answerInside: boolean }>(`(() => {
      const box = selector => document.querySelector(selector).getBoundingClientRect();
      const bar = box('#ask'), file = box('#ask .ask-file'), card = box('#ask .ask-card'), answer = box('#ask .ask-answer'), element = document.querySelector('#ask .ask-card');
      return { top: bar.top, bottom: bar.bottom, file: file.height, above: file.bottom <= card.top + 1, card: card.height,
        scrolls: element.scrollHeight > element.clientHeight + 1, answerInside: answer.top >= card.top && answer.bottom <= card.bottom + 1 };
    })()`);
    // The fonts of the system decide what the card needs: the keyboard of a tall phone leaves that and some room for the file.
    const roomy = await evaluate<number>("document.querySelector('#ask .ask-card').scrollHeight") + 60;
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: roomy + 300, deviceScaleFactor: shots ? 3 : 2, mobile: true });
    await waitFor(`innerHeight === ${roomy + 300}`, "a tall phone");
    await keyboard(roomy, 100);
    await waitFor("document.querySelector('#ask .ask-file').getBoundingClientRect().bottom <= document.querySelector('#ask .ask-card').getBoundingClientRect().top + 1", "the file above the card");
    const fitting = await typing();
    assert.ok(fitting.top === 100 && fitting.bottom === 100 + roomy, `nothing of the conversation above: ${JSON.stringify(fitting)}`);
    assert.ok(!fitting.scrolls && fitting.file > 8 && fitting.above && fitting.answerInside, JSON.stringify(fitting));
    assert.equal(await evaluate(shown("#ask #foot")), false);
    await shot("07-review-keyboard.png");
    await keyboard(360, 100);
    await waitFor("document.querySelector('#ask .ask-card').offsetHeight < 360", "a smaller keyboard window");
    const cramped = await typing();
    assert.ok(cramped.top === 100 && cramped.card > 330 && cramped.file < 8 && cramped.scrolls && cramped.answerInside, JSON.stringify(cramped));
    await shot("07-review-keyboard-cramped.png");
    await command("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: shots ? 3 : 2, mobile: true });
    await waitFor("innerHeight === 844", "the phone as before");
    await keyboard(0, 0);
    await waitFor(`document.querySelector('#ask .ask-card').offsetHeight < document.getElementById('ask').offsetHeight * 0.56
      && document.querySelector('#ask .ask-card').getBoundingClientRect().top < document.querySelector('#ask .ask-file').getBoundingClientRect().bottom - 100`, "over the end of the file again");
    assert.equal(await evaluate(shown("#ask #foot")), true);

    // Any scroll folds it, up too: a tap anywhere on the folded bar brings it back, and the bar says what waits.
    await scrollFile(300);
    await waitFor(folded, "folded again");
    assert.equal(await text("#ask .ask-unfold"), "Review · 2 questions");
    await shot("07-review-questions-folded.png");
    await scrollFile(200);
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(folded), true, "a scroll up leaves it folded");
    await click("#ask .ask-head");
    assert.equal(await evaluate(folded), false, "a tap on the bar");
    await scrollFile(150);
    await waitFor(folded, "a scroll up folds an open card");
    await click("#ask .ask-unfold");
    assert.equal(await evaluate(folded), false);
    // A tap on the text of the file folds it, not one on a link there.
    await click("#ask .ask-file-content a");
    assert.equal(await evaluate(folded), false, "a link keeps what it does");
    await click("#ask .ask-file-content li");
    assert.equal(await evaluate(folded), true, "a tap on the text");
    await click('#ask .ask-view button[data-view="file"]');
    assert.equal(await evaluate(folded), false, "the view already shown, on a folded card");
    await click("#ask .ask-file-content li");
    // A comment written on the computer draws the card again, folded as it was.
    server.state.asks.set("s2", { ...asking, review: { ...asking.review!, comments: 3 } });
    // Another mark makes the page read the ask again.
    server.push({ ...server.state.sessions[1].live!, asking: { ...mark(server.state.asks.get("s2")!), immediate: true } });
    await waitFor(`document.querySelector('#ask .ask-review-counts')?.textContent.includes("3 comments")`, "the comments written meanwhile");
    assert.equal(await evaluate(folded), true);
    await click("#ask .ask-unfold");
    // It stays while the reader writes in it, over a keyboard. Once that closed, the focus left in the field does not count.
    await evaluate(`document.querySelector('#ask textarea[data-field="overall"]').focus({ preventScroll: true }); document.getElementById('ask').setAttribute("data-keyboard", "")`);
    await scrollFile(600);
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(folded), false, "over a keyboard");
    await evaluate(`document.getElementById('ask').removeAttribute("data-keyboard")`);
    await new Promise(resolve => setTimeout(resolve, 300));
    await scrollFile(500);
    await waitFor(folded, "the keyboard closed, the field still focused");
    await click("#ask .ask-unfold");
    // At the end of the file it is back, under the last line.
    await scrollFile(700);
    await waitFor(folded, "folded before the end");
    await scrollFile("pane.scrollHeight");
    await waitFor(`!(${folded})`, "back at the end");
    assert.equal(await evaluate("[...document.querySelectorAll('#ask .ask-file-content li')].at(-1).getBoundingClientRect().bottom <= document.querySelector('#ask .ask-card').getBoundingClientRect().top + 1"), true, "the last line above the card");
    // A tap folds it there too, and it stays folded.
    await click("#ask .ask-file-content li:last-child");
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(folded), true, "a tap at the end");
    await click("#ask .ask-unfold");
    await shot("08-review-end.png");

    // Cancel asks first, as the desktop does: keep answering, or leave without a response.
    await click("#ask .ask-cancel");
    await waitFor(shown("#ask-cancel-sheet"), "the confirmation of the cancel");
    assert.equal(await text("#ask-cancel-title"), "Cancel Ask");
    assert.equal(await evaluate("document.activeElement?.id"), "ask-cancel-keep", "the safe choice has the focus");
    await shot("09-cancel.png");
    await click("#ask-cancel-keep");
    await waitFor(`!(${shown("#ask-cancel-sheet")})`, "the confirmation closed");
    assert.equal(posts("/api/sessions/s2/ask/cancel").length, 0);
    await click("#ask .ask-cancel");
    await waitFor(shown("#ask-cancel-sheet"), "the confirmation again");
    // Replacing the review while the cancel confirmation sheet is open invalidates and closes it without cancelling the replacement.
    const replaced: Ask = { ...asking, id: "ask8", revision: "0" };
    server.state.asks.set("s2", replaced);
    server.push({ ...server.state.sessions[1].live!, asking: mark(replaced) });
    await waitFor(`!(${shown("#ask-cancel-sheet")})`, "cancel sheet closed on replacement");
    assert.equal(posts("/api/sessions/s2/ask/cancel").length, 0, "replacement review was not cancelled");
    // Even clicking the exit button after invalidation does not cancel the replacement.
    await click("#ask-cancel-exit");
    await new Promise(resolve => setTimeout(resolve, 150));
    assert.equal(posts("/api/sessions/s2/ask/cancel").length, 0);

    // Confirming cancel on the replacement cancels ask8.
    await click("#ask .ask-cancel");
    await waitFor(shown("#ask-cancel-sheet"), "the confirmation for the replacement");
    await click("#ask-cancel-exit");
    await waitFor(`document.getElementById('ask').hidden && !document.getElementById('composer').hidden`, "the composer after the cancel");
    const cancel = posts("/api/sessions/s2/ask/cancel");
    assert.equal(cancel.length, 1);
    assert.deepEqual({ ...(cancel[0].body as object), actionId: "" }, { actionId: "", askId: "ask8", revision: "0" });

    assert.deepEqual(failures, [], "no error, no policy violation");
  } finally {
    try { socket?.close(); } catch { /* already closed */ }
    await endBrowser(browser);
    await server.close();
    await rm(directory, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }).catch(() => { });
  }
});
