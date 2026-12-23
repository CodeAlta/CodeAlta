import assert from "node:assert/strict";
import test from "node:test";
import type { FleetBudgetHoldView, FleetServerView } from "#neoastra";
import { continueHeldRun, fleetCanvasOf, heldRunToastKey, watchApprovals } from "./approvals";

test("the Fleet watch and timer share one slow budget read and a single fresh follow-up", async context => {
  context.mock.timers.enable({ apis: ["setInterval"] });
  let release!: () => void, change!: () => void;
  let revision = 0;
  const started: number[] = [], shown: number[] = [];
  const watch = async () => (async function* () {
    for (;;) {
      await new Promise<void>(resolve => { change = resolve; });
      yield { kind: "changed" };
    }
  })();
  const stop = watchApprovals({ watch }, "epoch", async signal => {
    const snapshot = revision;
    started.push(snapshot);
    await new Promise<void>(resolve => { release = resolve; });
    if (!signal.aborted) shown.push(snapshot);
  });
  const settle = () => new Promise<void>(resolve => setImmediate(resolve));
  await settle();
  for (let i = 0; i < 4; i++) {
    revision++;
    change();
    await settle();
  }
  revision++;
  context.mock.timers.tick(60_000);
  assert.deepEqual(started, [0], "no overlap, even after several poll intervals");
  release();
  await settle();
  assert.deepEqual(started, [0, 5], "the one trailing read sees the newest revision");
  release();
  await settle();
  assert.deepEqual(shown, [0, 5]);
  assert.deepEqual(started, [0, 5]);

  revision++;
  context.mock.timers.tick(20_000);
  change();
  await settle();
  stop();
  release();
  await settle();
  context.mock.timers.tick(60_000);
  assert.deepEqual(started, [0, 5, 6], "cleanup retires both the queued read and interval");
  assert.deepEqual(shown, [0, 5], "a late answer from the old host is ignored");
});

const server = (id: string, controller: boolean): FleetServerView => ({ id, url: `https://${id}.example`, organization: id, link: "approved", connection: "online",
  problem: null, controller, spaces: [], recoveryKey: true, shareUrl: null, stop: null }) as FleetServerView;
const hold = (id: string, runId: string, status = "waiting"): FleetBudgetHoldView => ({ id, budgetId: "b1", budgetName: "Home", machine: "Mac mini", runId, title: null,
  status, requestedAt: "2026-11-04T09:00:00Z" });

function api(holds: Record<string, FleetBudgetHoldView[]>, continued = "ok") {
  const calls: string[] = [];
  return {
    calls,
    api: {
      status: async () => ({ status: "ok", servers: [server("joined", false), server("home", true)], deviceId: "desktop", words: "" }),
      budgets: async (request: { linkId: string }) => {
        calls.push(`budgets:${request.linkId}`);
        return { status: "ok", message: null, timeZone: "UTC", budgets: [], holds: holds[request.linkId] ?? [], notifications: [], machines: [], spaces: [], projects: [] };
      },
      continueRun: async (request: { linkId: string; id: string }) => { calls.push(`continue:${request.linkId}:${request.id}`); return { status: continued, message: null }; },
    } as never,
  };
}

test("Continue anyway for a session started on a machine finds its hold by the session on the servers this computer owns", async () => {
  const fake = api({ home: [hold("h0", "s1", "continued"), hold("h1", "s2"), hold("h2", "s1")] });
  assert.equal(await continueHeldRun(fake.api, "epoch", "s1"), "continued");
  // Only the server this computer owns is asked, and only the hold that still waits is continued.
  assert.deepEqual(fake.calls, ["budgets:home", "continue:home:h2"]);
});

test("A hold the server does not list yet, or a Continue anyway refused, is said as such", async () => {
  assert.equal(await continueHeldRun(api({ home: [hold("h1", "other")] }).api, "epoch", "s1"), "not_found");
  assert.equal(await continueHeldRun(api({ home: [hold("h1", "s1")] }, "refused").api, "epoch", "s1"), "failed");
  assert.equal(heldRunToastKey("s1"), "fleet-held-run:s1");
});

test("The Fleet button finds the Fleet canvas as the host declares it: the key of a plugin of the application", () => {
  const catalog = [{ pluginKey: "builtin:statistics", id: "statistics" }, { pluginKey: "builtin:fleet", id: "models" }, { pluginKey: "builtin:fleet", id: "fleet" }];
  assert.deepEqual(fleetCanvasOf(catalog), { pluginKey: "builtin:fleet", id: "fleet" });
  assert.equal(fleetCanvasOf([{ pluginKey: "fleet", id: "fleet" }]), null, "a plugin named fleet that is not the application's");
  assert.equal(fleetCanvasOf([]), null, "while its plugin does not run");
});
