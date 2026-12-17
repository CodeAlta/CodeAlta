import assert from "node:assert/strict";
import test from "node:test";
import { locales, translate } from "./localization";
import { stopSessionSubAgents, stopSubAgentsFailureMessage, stopSubAgentsSuccessNotice } from "./stopSubAgents";

test("stopSessionSubAgents validates epoch, response identity, and error statuses", async () => {
  assert.deepEqual(
    await stopSessionSubAgents(async () => assert.fail("should not invoke without epoch"), null, "parent-1", false),
    { kind: "error", code: "unconfigured" },
  );

  const calls: unknown[] = [];
  const ok = await stopSessionSubAgents(async request => {
    calls.push(request);
    return { status: "ok", epoch: "ep-1", sessionId: "parent-1", stoppedCount: 3, clearedQueuedPrompts: 2, rootStopped: true };
  }, "ep-1", "parent-1", true);
  assert.deepEqual(calls, [{ expectedEpoch: "ep-1", sessionId: "parent-1", includeRoot: true }]);
  assert.deepEqual(ok, { kind: "stopped", stoppedCount: 3, clearedQueuedPrompts: 2, rootStopped: true });

  const stale = await stopSessionSubAgents(
    async () => ({ status: "stale_epoch", epoch: "ep-2", sessionId: "parent-1", stoppedCount: 0, clearedQueuedPrompts: 0, rootStopped: false }),
    "ep-1", "parent-1", false,
  );
  assert.deepEqual(stale, { kind: "error", code: "stale_epoch" });

  const mismatched = await stopSessionSubAgents(
    async () => ({ status: "ok", epoch: "ep-1", sessionId: "other-session", stoppedCount: 1, clearedQueuedPrompts: 0, rootStopped: false }),
    "ep-1", "parent-1", false,
  );
  assert.deepEqual(mismatched, { kind: "error", code: "failed" });

  const thrown = await stopSessionSubAgents(async () => { throw new Error("transport error"); }, "ep-1", "parent-1", false);
  assert.deepEqual(thrown, { kind: "error", code: "failed" });
});

test("a parent finishing before the stop does not take a child out of the reported count", async () => {
  const result = await stopSessionSubAgents(async () => ({
    status: "ok", epoch: "ep", sessionId: "parent", stoppedCount: 1, rootStopped: false, clearedQueuedPrompts: 0,
  }), "ep", "parent", true);
  assert.equal(result.kind, "stopped");
  assert.equal(stopSubAgentsSuccessNotice(result).key, "Stopped 1 sub-agent.");
});

test("stopSubAgentsSuccessNotice and stopSubAgentsFailureMessage map every count and status", () => {
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 0, clearedQueuedPrompts: 0, rootStopped: false }),
    { key: "No active sub-agents to stop.", tone: "info" });
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 1, clearedQueuedPrompts: 0, rootStopped: false }),
    { key: "Stopped 1 sub-agent.", tone: "success" });
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 4, clearedQueuedPrompts: 2, rootStopped: false }),
    { key: "Stopped {count} sub-agents.", parameters: { count: 4 }, tone: "success" });
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 1, clearedQueuedPrompts: 0, rootStopped: true }),
    { key: "Stopped this session.", tone: "success" });
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 2, clearedQueuedPrompts: 0, rootStopped: true }),
    { key: "Stopped this session and 1 sub-agent.", tone: "success" });
  assert.deepEqual(stopSubAgentsSuccessNotice({ kind: "stopped", stoppedCount: 4, clearedQueuedPrompts: 0, rootStopped: true }),
    { key: "Stopped this session and {count} sub-agents.", parameters: { count: 3 }, tone: "success" });

  assert.equal(stopSubAgentsFailureMessage("stale_epoch"), "The host changed. Reload before stopping sub-agents.");
  assert.equal(stopSubAgentsFailureMessage("unavailable"), "Sub-agents of this session cannot be stopped from here.");
  assert.equal(stopSubAgentsFailureMessage("failed"), "Sub-agents could not be stopped.");
});

test("stop sub-agent labels translate in every locale", () => {
  const keys = [
    "Stop sub-agent…",
    "Stop all sub-agents…",
    "Stop 1 sub-agent?",
    "Stop {count} sub-agents?",
    "Stops this active sub-agent and clears its queued prompts.",
    "Stops all active sub-agents and clears their queued prompts.",
    "Also stop this session",
    "Stop all",
    "Stopped this session.",
    "Stopped 1 sub-agent.",
    "Stopped {count} sub-agents.",
    "Stopped this session and 1 sub-agent.",
    "Stopped this session and {count} sub-agents.",
    "No active sub-agents to stop.",
    "Sub-agents could not be stopped.",
    "The host changed. Reload before stopping sub-agents.",
    "Sub-agents of this session cannot be stopped from here.",
  ] as const;
  for (const locale of locales) {
    for (const key of keys) {
      const value = translate(locale, key, { count: 3 });
      assert.ok(value.length > 0, `${locale}: ${key}`);
      if (locale !== "en") assert.notEqual(value, key, `${locale}: ${key}`);
    }
  }
});
