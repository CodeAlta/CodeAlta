import assert from "node:assert/strict";
import test from "node:test";
import { answerPreview, canAskSideQuestion, createSideQuestions, parseSideQuestion, sideQuestionAnswerLimit, type SideQuestionEvent, type SideQuestionPrior, type SideQuestions } from "./sideQuestions";

const first = (store: SideQuestions, session: string, thread = 0) => store.view(session).threads[thread]?.turns[0];

test("side questions are available on a local owned session even while a form replaces its composer", () => {
  assert.ok(canAskSideQuestion(true, { archived: false }, false));
  assert.ok(!canAskSideQuestion(true, { archived: true }, false));
  assert.ok(!canAskSideQuestion(true, { machineId: "remote" }, false));
  assert.ok(!canAskSideQuestion(true, {}, true));
  assert.ok(!canAskSideQuestion(false, {}, false));
});

test("restoring an archived session does not restore deleted threads or a late list response", async () => {
  let archived = false;
  const store = createSideQuestions(async () => { throw new Error("unexpected send"); }, 50, 20, async () => ({
    threads: archived ? [] : [{ forkId: "old", updatedAt: "2026-12-12T00:00:00Z", turns: [{ question: "before", answer: "restart" }] }],
  }));
  await store.load("one");
  const pending = store.load("two");
  assert.equal(first(store, "one")?.answer, "restart");
  archived = true;
  store.archived("one");
  store.archived("two");
  await Promise.all([pending, store.load("two")]);
  await store.load("one");
  assert.deepEqual(store.view("one").threads, []);
  assert.deepEqual(store.view("two").threads, []);
});

test("a quoted draft, follow-up, promotion and deletion use the right hidden fork", async () => {
  const calls: string[] = [];
  const store = createSideQuestions(async (_, question, prior, _signal, forkId) => {
    calls.push(`${forkId}:${question}:${prior.length}`);
    return (async function* () { yield { kind: "fork", value: forkId ?? "new" }; yield { kind: "done", value: "answer" }; })();
  }, 1, 20, async (_, action, forkId) => {
    calls.push(`${action}:${forkId}`);
    return { threads: [{ forkId: "old", updatedAt: "2026-12-12T00:00:00Z", turns: [{ question: "before", answer: "restart" }] }] };
  });
  const done = () => new Promise<void>(resolve => {
    const off = store.subscribe(() => {
      if (store.view("s").threads.at(-1)?.turns.at(-1)?.state === "done") { off(); resolve(); }
    });
  });
  await store.load("s");
  assert.equal(first(store, "s")?.answer, "restart");
  const old = store.view("s").threads[0].id;
  store.compose("s", "a\nb");
  assert.equal(store.view("s").quote, "> a\n> b");
  const fresh = store.ask("s", "why?")!;
  await done();
  store.followUp("s", fresh, "more");
  await done();
  store.close("s");
  store.show("s", fresh);
  await store.finish("s", fresh, "show");
  await store.finish("s", old, "delete");
  assert.deepEqual(store.view("s").threads, []);
  assert.deepEqual(calls, ["list:undefined", "undefined:> a\n> b\n\nwhy?:0", "new:more:0", "open:new", "show:new", "delete:old"]);
});

test("a pending thread action cannot run twice or accept a follow-up after the panel reopens", async () => {
  let deletes = 0;
  let release!: () => void;
  const held = new Promise<void>(resolve => { release = resolve; });
  const store = createSideQuestions(async () => { throw Error("unexpected send"); }, 50, 20, async (_, action) => {
    if (action === "delete") { deletes++; await held; }
    return { threads: [{ forkId: "old", updatedAt: "2026-12-12T00:00:00Z", turns: [{ question: "before", answer: "restart" }] }] };
  });
  await store.load("a");
  const id = store.view("a").threads[0].id;
  store.show("a", id);
  const deleting = store.finish("a", id, "delete");
  store.close("a");
  store.show("a", id);
  const second = store.finish("a", id, "delete");
  assert.equal(deletes, 1);
  assert.equal(store.canFollowUp("a", id), false);
  store.compose("a", "new quote");
  release();
  await Promise.all([deleting, second]);
  assert.equal(store.view("a").quote, "> new quote");
  assert.equal(store.view("a").threads.length, 0);
});

test("only /ask at the beginning is a side question, with or without a question", () => {
  assert.equal(parseSideQuestion("/ask"), "");
  assert.equal(parseSideQuestion("  /ASK  why? \n"), "why?");
  assert.equal(parseSideQuestion("/ask first\nsecond"), "first\nsecond");
  for (const text of ["ask", "/asking why", "text /ask why", "/ask?", "/ask-other"]) assert.equal(parseSideQuestion(text), null);
});

test("the list shows the start of an answer as plain text", () => {
  assert.equal(answerPreview("It made 1 tool call: `read_file` for **readme.md**."), "It made 1 tool call: read_file for readme.md.");
  assert.equal(answerPreview("| Point | Area |\n|---|---|\n| One | Workspace |"), "Point · Area One · Workspace");
  assert.equal(answerPreview("### Details\n\n- one\n- two\n\n```ts\nconst n = 1;\n```\nDone"), "Details one two Done");
});

test("answers stream separately by session, can be reopened and never call the host again", async () => {
  const calls: string[] = [];
  const store = createSideQuestions(async (session, question) => {
    calls.push(`${session}:${question}`);
    return (async function* (): AsyncGenerator<SideQuestionEvent> {
      yield { kind: "text", value: "hello " };
      yield { kind: "text", value: "world" };
      yield { kind: "done", value: "hello world" };
    })();
  });
  const done = new Promise<void>(resolve => store.subscribe(() => { if (first(store, "a")?.state === "done") resolve(); }));
  const id = store.ask("a", " why? ")!;
  assert.ok(!Number.isNaN(Date.parse(first(store, "a").askedAt)), "when it was asked, for the list");
  await done;
  assert.equal(first(store, "a").answer, "hello world");
  assert.deepEqual(store.view("b").threads, []);
  store.close("a");
  store.list("a");
  store.show("a", id);
  assert.equal(store.view("a").shown, id);
  assert.deepEqual(calls, ["a:why?"]);
});

test("closing or replacing a running answer aborts it and keeps its partial answer", async () => {
  const signals: AbortSignal[] = [];
  const store = createSideQuestions(async (_session, _question, _thread, signal) => {
    signals.push(signal);
    return (async function* (): AsyncGenerator<SideQuestionEvent> {
      yield { kind: "text", value: "partial" };
      await new Promise<void>(resolve => signal.addEventListener("abort", () => resolve(), { once: true }));
      yield { kind: "done", value: "too late" };
    })();
  });
  const partial = new Promise<void>(resolve => store.subscribe(() => { if (first(store, "a")?.answer) resolve(); }));
  store.ask("a", "first");
  await partial;
  store.ask("a", "second");
  assert.equal(signals[0].aborted, true);
  assert.equal(first(store, "a").state, "stopped");
  store.close("a");
  assert.equal(signals[1].aborted, true);
  assert.equal(first(store, "a", 1).state, "stopped");
  await Promise.resolve();
  assert.equal(first(store, "a").answer, "partial");
});

test("closing from a change listener stops the request before it starts", () => {
  const signals: AbortSignal[] = [];
  const store = createSideQuestions(async (_session, _question, _thread, signal) => {
    signals.push(signal);
    return (async function* (): AsyncGenerator<SideQuestionEvent> {})();
  });
  store.subscribe(() => { if (store.view("a").shown !== null) store.close("a"); });
  store.ask("a", "hello");
  assert.equal(first(store, "a").state, "stopped");
  assert.ok(signals.length === 0 || signals[0].aborted);
});

test("the cache is bounded per session and errors stay visible", async () => {
  const store = createSideQuestions(async () => (async function* (): AsyncGenerator<SideQuestionEvent> {
    yield { kind: "error", status: "unsupported", value: "Provider cannot answer" };
  })(), 2);
  const failed = new Promise<void>(resolve => store.subscribe(() => { if (first(store, "a")?.state === "failed") resolve(); }));
  store.ask("a", "one");
  await failed;
  assert.equal(first(store, "a").failure?.status, "unsupported");
  store.ask("a", "two");
  store.ask("a", "three");
  assert.deepEqual(store.view("a").threads.map(thread => thread.turns[0].question), ["two", "three"]);
  store.dispose();
});

// A host that answers each question at once, or holds the answers of the questions it is told to, until they are stopped.
function threadHost(held: (question: string) => boolean = () => false) {
  const calls: { question: string; thread: readonly SideQuestionPrior[]; signal: AbortSignal }[] = [];
  const store = createSideQuestions(async (_session, question, thread, signal) => {
    calls.push({ question, thread, signal });
    return (async function* (): AsyncGenerator<SideQuestionEvent> {
      if (question === "fails") { yield { kind: "error", status: "failed", value: null }; return; }
      yield { kind: "text", value: "answer to " + question };
      if (held(question)) { await new Promise<void>(resolve => signal.addEventListener("abort", () => resolve(), { once: true })); return; }
      yield { kind: "done", value: "" };
    })();
  }, 50, 3);
  const settled = (threadId: number) => new Promise<void>(resolve => {
    const check = () => { if (store.view("a").threads.find(thread => thread.id === threadId)?.turns.at(-1)?.state !== "running") { stopListening(); resolve(); } };
    const stopListening = store.subscribe(check);
    check();
  });
  return { calls, store, settled };
}

test("a follow-up joins its thread with only the earlier answered turns", async () => {
  const { calls, store, settled } = threadHost(question => question === "held");
  const id = store.ask("a", "first")!;
  await settled(id);
  store.followUp("a", id, "fails");
  await settled(id);
  store.followUp("a", id, "held");
  store.list("a");
  assert.equal(calls.at(-1)!.signal.aborted, true, "the list stops the question that runs in the thread shown");
  store.show("a", id);
  assert.equal(store.followUp("a", id, "third"), null, "a thread holds at most its turn limit");
  assert.equal(store.isFull("a", id), true);
  const view = store.view("a");
  assert.equal(view.threads.length, 1);
  assert.deepEqual(view.threads[0].turns.map(turn => [turn.question, turn.state]), [["first", "done"], ["fails", "failed"], ["held", "stopped"]]);
  assert.deepEqual(calls.map(call => [call.question, call.thread]), [
    ["first", []],
    ["fails", [{ question: "first", answer: "answer to first" }]],
    ["held", [{ question: "first", answer: "answer to first" }]],
  ]);
});

test("a follow-up takes the end of an earlier answer longer than the host takes", async () => {
  // Ten characters too many, with a character of two units where the cut falls.
  const long = "x".repeat(10) + "😀" + "y".repeat(sideQuestionAnswerLimit - 6) + "END!";
  const asked: (readonly SideQuestionPrior[])[] = [];
  const store = createSideQuestions(async (_session, _question, thread) => {
    asked.push(thread);
    return (async function* (): AsyncGenerator<SideQuestionEvent> { yield { kind: "done", value: long }; })();
  });
  const answered = new Promise<void>(resolve => store.subscribe(() => { if (first(store, "a")?.state === "done") resolve(); }));
  const id = store.ask("a", "long?")!;
  await answered;
  assert.equal(store.isFull("a", id), false);
  store.followUp("a", id, "and then?");
  assert.equal(first(store, "a").answer, long, "the answer shown stays whole");
  const sent = asked[1][0].answer;
  assert.ok(sent.length <= sideQuestionAnswerLimit, `length ${sent.length}`);
  assert.ok(sent.startsWith("…yyy") && sent.endsWith("END!"), "its end goes, from a whole character on");
  store.dispose();
});

test("a follow-up in a thread that is not shown stops the question of the one shown", async () => {
  const { calls, store, settled } = threadHost(question => question === "held");
  const one = store.ask("a", "one")!;
  await settled(one);
  const two = store.ask("a", "held")!;
  store.followUp("a", one, "more");
  assert.equal(calls[1].signal.aborted, true);
  assert.equal(store.view("a").threads.find(thread => thread.id === two)!.turns[0].state, "stopped");
  assert.equal(store.view("a").shown, one);
});

test("a follow-up waits for the latest answer of its thread", async () => {
  const { calls, store, settled } = threadHost(question => question === "held");
  const id = store.ask("a", "held")!;
  assert.equal(store.canFollowUp("a", id), false);
  assert.equal(store.followUp("a", id, "too soon"), null);
  assert.equal(calls.length, 1);
  store.close("a");
  assert.equal(calls[0].signal.aborted, true, "closing the panel stops the question that runs");
  await settled(id);
  assert.equal(store.canFollowUp("a", id), true, "a stopped answer no longer runs");
  assert.equal(store.view("a").shown, null);
});

test("the list holds threads, the latest asked last, and a new thread starts empty", async () => {
  const { store, settled } = threadHost();
  const one = store.ask("a", "one")!;
  await settled(one);
  const two = store.ask("a", "two")!;
  await settled(two);
  store.show("a", one);
  store.followUp("a", one, "one more");
  await settled(one);
  assert.deepEqual(store.view("a").threads.map(thread => [thread.turns[0].question, thread.turns.length]), [["two", 1], ["one", 2]]);
  store.compose("a");
  assert.equal(store.isOpen("a"), true);
  assert.deepEqual([store.view("a").shown, store.view("a").listing, store.view("a").composing], [null, false, true]);
  const three = store.ask("a", "three")!;
  assert.equal(store.view("a").shown, three);
  assert.equal(store.view("a").composing, false);
  assert.equal(store.view("a").threads.length, 3);
});

test("stop aborts the running answer in the shown thread without closing the panel", async () => {
  const { calls, store, settled } = threadHost(question => question === "held");
  const partial = new Promise<void>(resolve => {
    const off = store.subscribe(() => { if (store.view("a").threads[0]?.turns[0]?.answer) { off(); resolve(); } });
  });
  const id = store.ask("a", "held")!;
  await partial;
  assert.equal(store.isOpen("a"), true);
  assert.equal(store.canFollowUp("a", id), false);
  store.stop("a");
  assert.equal(calls[0].signal.aborted, true);
  await settled(id);
  assert.equal(store.isOpen("a"), true);
  assert.equal(store.view("a").shown, id);
  assert.equal(store.view("a").threads[0].turns[0].state, "stopped");
  assert.equal(store.view("a").threads[0].turns[0].answer, "answer to held");
  assert.equal(store.canFollowUp("a", id), true);
  assert.equal(store.followUp("a", id, "x".repeat(16_385)), null);
  assert.equal(calls.length, 1);
});
