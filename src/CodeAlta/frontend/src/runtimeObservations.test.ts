import test from "node:test";
import assert from "node:assert/strict";
import type { SessionRuntimeScopedResponse } from "#neoastra";
import { createRuntimeObservations, maximumRuntimeRows, projectRunning, projectRuntimeObservation, runningCount, runtimePollOrder, sessionBackground, sessionRunning, type RuntimeTarget } from "./runtimeObservations";
import { tabKey } from "./sessionTabs";

const target = (id = "one"): RuntimeTarget => ({ tab: { sessionId: id, projectId: null, path: null },
  request: { expectedHostEpoch: "epoch", sessionId: id, createdAt: "2026-01-01T00:00:00Z", scope: "global", projectId: null, projectPath: null } });
const reply = (id = "one"): SessionRuntimeScopedResponse => ({ status: "ok", hostEpoch: "epoch", sessionId: id, scope: "global", projectId: null, projectPath: null,
  observation: { status: "ok", hostEpoch: "epoch", sessionId: id, runtimeInstanceId: "runtime", coordinatorTransitionInProgress: false,
    entry: { attachmentGeneration: "9", isTerminated: false, isRetiring: false, activeRunId: "run", backgroundTasks: [], queueDrainInProgress: false,
      providerId: "fake", providerKey: "fake", modelId: null, reasoningEffort: null, agentPromptId: null, pendingAgentPromptId: null, activity: null } } });

test("runtime observations distinguish active, absent, transition, retiring, termination and errors without idle inference", () => {
  assert.equal(projectRuntimeObservation(reply()).label, "Observed active run");
  assert.equal(projectRuntimeObservation(reply()).running, true);
  const absent = { ...reply(), observation: { ...reply().observation!, entry: null } };
  assert.equal(projectRuntimeObservation(absent).label, "Unknown · not attached");
  assert.equal(projectRuntimeObservation(absent).running, false);
  absent.observation!.coordinatorTransitionInProgress = true;
  assert.equal(projectRuntimeObservation(absent).label, "Observed transition");
  const retiring = { ...reply(), observation: { ...reply().observation!, entry: { ...reply().observation!.entry!, isRetiring: true } } };
  assert.equal(projectRuntimeObservation(retiring).label, "Observed retiring");
  assert.equal(projectRuntimeObservation(retiring).running, false);
  const ended = { ...reply(), observation: { ...reply().observation!, entry: { ...reply().observation!.entry!, isTerminated: true } } };
  assert.equal(projectRuntimeObservation(ended).label, "Observed terminated attachment");
  assert.equal(projectRuntimeObservation(ended).running, false);
  assert.equal(projectRuntimeObservation({ ...reply(), status: "closed", observation: null }).label, "Unknown · closed");
  assert.equal(projectRuntimeObservation({ ...reply(), status: "read_failed", observation: null }).label, "Error · read_failed");
});

test("explicit refresh bounds unique rows and response count; no implicit reads", async () => {
  const calls: string[] = [];
  const owner = createRuntimeObservations(async request => { calls.push(request.sessionId); return reply(request.sessionId); });
  assert.equal(calls.length, 0);
  await owner.refresh(Array.from({ length: 40 }, (_, index) => target(String(index))), 3);
  assert.equal(calls.length, 32); assert.equal(owner.getSnapshot().rows.size, 32);
  assert.match(owner.getSnapshot().summary, /11 omitted/u);
  owner.invalidate(); assert.equal(calls.length, 32);
  assert.equal(owner.getSnapshot().rows.get(tabKey(target("0").tab))?.stale, true);
});

test("late canceled request and host/scope ABA cannot publish or clear a newer batch", async () => {
  let release!: (value: SessionRuntimeScopedResponse) => void;
  let originalSignal!: AbortSignal;
  let calls = 0;
  const owner = createRuntimeObservations(async (_request, options) => {
    if (++calls === 1) { originalSignal = options.signal; return new Promise(resolve => { release = resolve; }); }
    return reply();
  });
  const old = owner.refresh([target()]);
  owner.invalidate(); owner.invalidate();
  assert.equal(originalSignal.aborted, true);
  await owner.refresh([target()]);
  const current = owner.getSnapshot();
  release({ ...reply(), hostEpoch: "old-host" }); await old;
  assert.equal(owner.getSnapshot(), current);
  assert.equal(current.rows.get(tabKey(target().tab))?.label, "Observed active run");
});

test("wrong scope and older attachment facts are refused, with fences retained across errors", async () => {
  let value = reply(); const owner = createRuntimeObservations(async () => value);
  const row = () => owner.getSnapshot().rows.get(tabKey(target().tab));
  await owner.refresh([target()]);
  value = { ...reply(), projectId: "wrong" }; await owner.refresh([target()]);
  assert.equal(row()?.label, "Error · identity mismatch");
  assert.equal(row()?.running, undefined);
  value = { ...reply(), observation: { ...reply().observation!, entry: { ...reply().observation!.entry!, attachmentGeneration: "8" } } };
  await owner.refresh([target()]); assert.equal(row()?.label, "Stale attachment");
  await owner.refresh([target()]); assert.equal(row()?.label, "Stale attachment");
  value = { ...reply(), observation: { ...reply().observation!, runtimeInstanceId: "wrong" } };
  await owner.refresh([target()]); assert.equal(row()?.label, "Error · runtime identity changed");
});

test("a row keeps its activity while it reloads, and an open panel's report wins over the polled one", async () => {
  let value = reply();
  let release: (() => void) | undefined;
  const owner = createRuntimeObservations(async () => { if (release === undefined) return value; await new Promise<void>(resolve => { release = resolve; }); return value; });
  const tab = target().tab, running = () => sessionRunning(owner.getSnapshot(), tab);
  assert.equal(running(), false);
  await owner.refresh([target()]);
  assert.equal(running(), true); assert.equal(projectRunning(owner.getSnapshot(), null), true);
  assert.equal(projectRunning(owner.getSnapshot(), "other"), false);

  value = { ...reply(), observation: { ...reply().observation!, entry: { ...reply().observation!.entry!, activeRunId: null } } };
  release = () => { };
  const reloading = owner.refresh([target()]);
  assert.equal(owner.getSnapshot().rows.get(tabKey(tab))?.label, "Loading observation…");
  assert.equal(running(), true, "still shown as running until the new answer arrives");
  release(); await reloading;
  assert.equal(running(), false);

  owner.setLive(tab, true);
  assert.equal(running(), true); assert.equal(projectRunning(owner.getSnapshot(), null), true);
  let notified = 0;
  owner.subscribe(() => { notified++; });
  owner.setLive(tab, true); assert.equal(notified, 0, "an unchanged report publishes nothing");
  owner.setLive(tab, false); assert.equal(running(), false); assert.equal(notified, 1);
  owner.setLive(tab, null);
  release = undefined; value = reply();
  await owner.refresh([target()]);
  assert.equal(running(), true, "without a panel the polled observation decides");
  owner.setLive(tab, false);
  assert.equal(running(), false); assert.equal(projectRunning(owner.getSnapshot(), null), false);
});

test("an invalidated row does not carry its activity into the next refresh", async () => {
  let release: (() => void) | undefined;
  const owner = createRuntimeObservations(async () => { if (release !== undefined) await new Promise<void>(resolve => { release = resolve; }); return reply(); });
  const tab = target().tab, running = () => sessionRunning(owner.getSnapshot(), tab);
  await owner.refresh([target()]);
  assert.equal(running(), true);
  // A new host runs none of the sessions of the old one: what it said is not shown while the new one is asked.
  owner.invalidate();
  assert.equal(running(), false);
  release = () => { };
  const reloading = owner.refresh([target()]);
  assert.equal(running(), false, "nothing known of the new host yet");
  release(); await reloading;
  assert.equal(running(), true);
});

test("a refresh that changes no running session keeps the running set, and never shows it stale on the way", async () => {
  const owner = createRuntimeObservations(async request => reply(request.sessionId));
  await owner.refresh([target("one"), target("two")]);
  const running = owner.getRunning();
  assert.deepEqual([...running].sort(), [tabKey(target("one").tab), tabKey(target("two").tab)].sort());
  // What follows the set (App) is rendered again only when the set is another one: each publication is looked at.
  const seen = new Set<ReadonlySet<string>>();
  let publications = 0;
  const unsubscribe = owner.subscribe(() => { publications++; seen.add(owner.getRunning()); });
  await owner.refresh([target("one"), target("two")]);
  assert.ok(publications >= 3);
  assert.deepEqual([...seen], [running]);
  owner.setLive(target("one").tab, false);
  unsubscribe();
  assert.notEqual(owner.getRunning(), running);
  assert.deepEqual([...owner.getRunning()], [tabKey(target("two").tab)]);
  assert.equal(sessionRunning(owner.getSnapshot(), target("one").tab), false);
});

test("a scope counts the sessions that run in its projects: one project, or the projects of a label", () => {
  const owner = createRuntimeObservations(async request => reply(request.sessionId));
  const tab = (sessionId: string, projectId: string | null) => ({ sessionId, projectId, path: projectId ? `/work/${projectId}` : null });
  owner.setLive(tab("one", "alpha"), true);
  owner.setLive(tab("two", "alpha"), true);
  owner.setLive(tab("three", "beta"), true);
  owner.setLive(tab("four", "beta"), false);
  owner.setLive(tab("five", null), true);
  const state = owner.getSnapshot();
  assert.equal(runningCount(state, id => id === "alpha"), 2);
  assert.equal(runningCount(state, id => id === "beta"), 1, "a session that stopped is not counted");
  assert.equal(runningCount(state, id => id === null), 1, "the chats are a scope of their own");
  const label = new Set(["alpha", "beta"]);
  assert.equal(runningCount(state, id => id !== null && label.has(id)), 3);
  assert.equal(projectRunning(state, "gamma"), false);
});

const idle = (id = "one"): SessionRuntimeScopedResponse => ({ ...reply(id), observation: { ...reply(id).observation!, entry: { ...reply(id).observation!.entry!, activeRunId: null } } });

test("what a panel said last stays when it stops watching, until a refresh reads the host", async () => {
  let value = idle();
  const owner = createRuntimeObservations(async () => value);
  const tab = target().tab, running = () => sessionRunning(owner.getSnapshot(), tab);
  // The poll saw the session before its run: its tab goes behind another one while it runs.
  await owner.refresh([target()]);
  owner.setLive(tab, true, 2);
  owner.setLive(tab, null);
  assert.equal(running(), true, "the run goes on behind another tab");
  assert.equal(projectRunning(owner.getSnapshot(), null), true);
  assert.equal(runningCount(owner.getSnapshot(), id => id === null), 1);
  assert.deepEqual([...owner.getRunning()], [tabKey(tab)]);
  assert.equal(sessionBackground(owner.getSnapshot(), tab), 2);
  // The host is asked while the run goes on, then once it has ended.
  value = reply();
  await owner.refresh([target()]);
  assert.equal(running(), true);
  value = idle();
  await owner.refresh([target()]);
  assert.equal(running(), false, "the poll says what the host knows");
  // A report that the session is idle stays as well: a poll that saw the run does not bring its spinner back.
  value = reply();
  await owner.refresh([target()]);
  owner.setLive(tab, false);
  owner.setLive(tab, null);
  assert.equal(running(), false);
  // A session that never had a row keeps the report too, and a poll that leaves it out ends it.
  const other = target("other").tab;
  owner.setLive(other, true);
  owner.setLive(other, null);
  assert.equal(sessionRunning(owner.getSnapshot(), other), true);
  await owner.refresh([target()]);
  assert.equal(sessionRunning(owner.getSnapshot(), other), false);
});

test("a refresh that is being read keeps the last report of a panel over an answer asked before it", async () => {
  const waiting = new Map<string, (value: SessionRuntimeScopedResponse) => void>();
  const asked = new Map<string, () => void>();
  const owner = createRuntimeObservations(request => new Promise(resolve => { waiting.set(request.sessionId, resolve); asked.get(request.sessionId)?.(); }));
  const untilAsked = (id: string) => waiting.has(id) ? Promise.resolve() : new Promise<void>(resolve => asked.set(id, resolve));
  const one = target("one").tab, two = target("two").tab, three = target("three").tab;
  const running = (tab: typeof one) => sessionRunning(owner.getSnapshot(), tab);
  const reading = owner.refresh([target("one"), target("two"), target("three")]);
  await untilAsked("one"); waiting.get("one")!(idle("one"));
  await untilAsked("two");
  // The three sessions start a run and go behind another tab: after the answer for the first, while the host is asked
  // about the second, and before it is asked about the third.
  for (const tab of [one, two, three]) { owner.setLive(tab, true); owner.setLive(tab, null); }
  assert.deepEqual([one, two, three].map(running), [true, true, true]);
  waiting.get("two")!(idle("two"));
  await untilAsked("three");
  assert.equal(running(one), true, "the answer read before the report does not hide it");
  assert.equal(running(two), true, "nor does the answer that was asked for before the report: the host may have answered before the run");
  waiting.get("three")!(idle("three")); await reading;
  assert.equal(running(three), false, "the answer asked for after the report replaces it");
  assert.deepEqual([one, two].map(running), [true, true]);
  // The next refresh asks after both reports.
  waiting.clear();
  const next = owner.refresh([target("one"), target("two")]);
  await untilAsked("one"); waiting.get("one")!(idle("one"));
  await untilAsked("two"); waiting.get("two")!(idle("two")); await next;
  assert.deepEqual([one, two].map(running), [false, false]);
});

test("the answer of the host is the row behind a panel that reported while the host was asked and still watches", async () => {
  let release!: (value: SessionRuntimeScopedResponse) => void;
  const owner = createRuntimeObservations(() => new Promise(resolve => { release = resolve; }));
  const tab = target().tab;
  // The panel reports while the host is asked, and goes on watching: its report wins while it does, and the answer is the row behind it.
  const reading = owner.refresh([target()]);
  owner.setLive(tab, false);
  release(reply()); await reading;
  assert.equal(sessionRunning(owner.getSnapshot(), tab), false);
  assert.equal(owner.getSnapshot().rows.get(tabKey(tab))?.label, "Observed active run");
});

test("the last report of a panel says nothing of another host", async () => {
  const owner = createRuntimeObservations(async () => reply());
  const tab = target().tab, other = target("other").tab;
  await owner.refresh([target()]);
  owner.setLive(tab, true);
  // A session the host was never asked about has no row to say that it is of the host of before.
  owner.setLive(other, true);
  owner.invalidate();
  owner.setLive(tab, null); owner.setLive(other, null);
  for (const value of [tab, other]) {
    assert.equal(sessionRunning(owner.getSnapshot(), value), false);
    assert.equal(owner.getSnapshot().rows.get(tabKey(value))?.stale, true);
  }
  assert.deepEqual([...owner.getRunning()], []);
  // A report made with the new host is one of that host.
  owner.setLive(other, true); owner.setLive(other, null);
  assert.equal(sessionRunning(owner.getSnapshot(), other), true);
});

test("a refresh reads the sessions that run first, then its groups in their order, each session once", async () => {
  const owner = createRuntimeObservations(async request => reply(request.sessionId));
  const tabs = (from: number, count: number) => Array.from({ length: count }, (_, index) => target(String(from + index)).tab);
  const ids = (order: readonly { sessionId: string }[]) => order.map(tab => tab.sessionId);
  // As the window polls: the sessions listed in the selected scope, the open tabs, then every session.
  const listed = tabs(0, 2), open = [...tabs(100, 3), listed[1]], all = [...tabs(0, 40), ...open];
  assert.deepEqual(ids(runtimePollOrder(owner.getSnapshot(), [listed, open, all])).slice(0, 7), ["0", "1", "100", "101", "102", "2", "3"]);
  assert.equal(runtimePollOrder(owner.getSnapshot(), [listed, open, all]).length, 43);
  // A session without a tab runs, far down the list, and so does an open one behind another tab.
  owner.setLive(all[39], true); owner.setLive(all[39], null);
  owner.setLive(open[2], true); owner.setLive(open[2], null);
  const order = runtimePollOrder(owner.getSnapshot(), [listed, open, all]);
  assert.deepEqual(ids(order).slice(0, 6), ["102", "39", "0", "1", "100", "101"]);
  assert.equal(order.length, 43);
  // Within the rows of a refresh they keep their spinner, which a refresh that left them out would end.
  await owner.refresh(order.map(tab => target(tab.sessionId)));
  assert.equal(sessionRunning(owner.getSnapshot(), all[39]), true);
  assert.equal(owner.getSnapshot().rows.size, maximumRuntimeRows);
});
