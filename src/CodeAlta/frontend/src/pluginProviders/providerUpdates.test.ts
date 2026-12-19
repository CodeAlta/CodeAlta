import assert from "node:assert/strict";
import test from "node:test";
import { createProviderUpdateStore, providerUpdateProgressText, type ProviderUpdateApi, type ProviderUpdateState } from "./providerUpdates";

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

test("deduplicates checks, caches per epoch/provider, and respects force and backoff", async () => {
  let time = 1_000;
  let detailCalls = 0;
  const pending = deferred<{ status: string; summary: null; detail: null; update: string | null; signInMethods: [] }>();
  const api: ProviderUpdateApi = {
    details: () => { detailCalls++; return pending.promise as never; },
    update: async () => { throw new Error("unexpected"); },
    revalidate: async () => { throw new Error("unexpected"); },
  };
  const store = createProviderUpdateStore(api, () => time);

  const first = store.check("ep-1", "Antigravity");
  const second = store.check("ep-1", "antigravity");
  assert.equal(detailCalls, 1, "concurrent checks for the same key share one request");
  pending.resolve({ status: "ok", summary: null, detail: null, update: "1.2.0", signInMethods: [] });
  await Promise.all([first, second]);
  assert.equal(store.get("ep-1", "antigravity").version, "1.2.0");

  // Cached within TTL.
  time += 60_000;
  await store.check("ep-1", "antigravity");
  assert.equal(detailCalls, 1);

  // Forced check refreshes; backoff skips immediate retries after failure.
  let store2Calls = 0;
  const store2 = createProviderUpdateStore({
    ...api,
    details: async () => {
      store2Calls++;
      if (store2Calls === 1) throw new Error("offline");
      return { status: "ok", summary: null, detail: null, update: "1.3.0", signInMethods: [] } as never;
    },
  }, () => time);
  await store2.check("ep-1", "agy");
  assert.equal(store2.get("ep-1", "agy").version, null);
  assert.equal(store2Calls, 1);

  await store2.check("ep-1", "agy");
  assert.equal(store2Calls, 1, "backoff skips immediate retry");

  time += 5 * 60_000 + 1;
  await store2.check("ep-1", "agy");
  assert.equal(store2Calls, 2, "retries after backoff expires");
  assert.equal(store2.get("ep-1", "agy").version, "1.3.0");

  // The host can return not_found while its configuration is unreadable, or before a provider is added back.
  let store3Calls = 0;
  const store3 = createProviderUpdateStore({
    ...api,
    details: async () => ++store3Calls === 1
      ? { status: "not_found", summary: null, detail: null, update: null, signInMethods: [] }
      : { status: "ok", summary: null, detail: null, update: "1.4.0", signInMethods: [] },
  }, () => time);
  await store3.check("ep-1", "openai");
  assert.equal(store3Calls, 1);
  await store3.check("ep-1", "openai");
  assert.equal(store3Calls, 1, "not_found backs off");
  time += 5 * 60_000 + 1;
  await store3.check("ep-1", "openai");
  assert.equal(store3.get("ep-1", "openai").version, "1.4.0", "recovers within the same epoch");
});

test("startUpdate streams progress, probes with maxAgeSeconds=0, awaits onProbed, and clears version", async () => {
  const seen: ProviderUpdateState[] = [];
  const progressGate = deferred<void>();
  const doneGate = deferred<void>();
  const revalidateGate = deferred<void>();
  const onProbedGate = deferred<void>();
  const events: string[] = [];
  let detailsCalls = 0;

  const store = createProviderUpdateStore({
    details: async () => {
      detailsCalls++;
      return { status: "ok", summary: null, detail: null, update: detailsCalls === 1 ? "2.0.0" : null, signInMethods: [] } as never;
    },
    update: async () => (async function* () {
      events.push("update-start");
      yield { state: "progress", message: "Downloading", received: 512 * 1024, total: 1024 * 1024 };
      await progressGate.promise;
      yield { state: "progress", message: "Extracting", received: null, total: null };
      await doneGate.promise;
      yield { state: "done", message: null, received: null, total: null, key: "agy", status: "ok" };
    })() as never,
    revalidate: async request => {
      assert.equal(request.expectedEpoch, "ep-1");
      assert.equal(request.providerId, "agy");
      assert.equal(request.maxAgeSeconds, 0);
      events.push("revalidate-start");
      await revalidateGate.promise;
      events.push("revalidate-done");
      return { status: "ok", epoch: "ep-1", providerId: "agy", availability: "Ready", current: true } as never;
    },
  });

  await store.check("ep-1", "agy");
  assert.equal(store.get("ep-1", "agy").version, "2.0.0");

  store.subscribe(() => seen.push(store.get("ep-1", "agy")));
  store.onProbed("ep-1", "AGY", async () => {
    events.push("onProbed-start");
    await onProbedGate.promise;
    events.push("onProbed-done");
  });
  const work = store.startUpdate("ep-1", "agy");

  await new Promise(resolve => setImmediate(resolve));
  assert.equal(store.get("ep-1", "agy").phase, "updating");
  assert.equal(store.get("ep-1", "agy").received, 512 * 1024);
  assert.equal(store.get("ep-1", "agy").total, 1024 * 1024);

  progressGate.resolve();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(store.get("ep-1", "agy").message, "Extracting");

  doneGate.resolve();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(store.get("ep-1", "agy").phase, "probing");
  assert.equal(store.get("ep-1", "agy").version, null);
  assert.deepEqual(events, ["update-start", "revalidate-start"]);

  revalidateGate.resolve();
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(store.get("ep-1", "agy").phase, "probing", "stays probing while caller fetches the updated models");

  onProbedGate.resolve();
  await work;
  assert.equal(store.get("ep-1", "agy").phase, "idle");
  assert.equal(store.get("ep-1", "agy").probeRevision, 1);
  assert.equal(store.get("ep-1", "agy").version, null);
  assert.deepEqual(events, ["update-start", "revalidate-start", "revalidate-done", "onProbed-start", "onProbed-done"]);
  assert.ok(seen.some(state => state.phase === "updating"));
  assert.ok(seen.some(state => state.phase === "probing"));
});

test("startUpdate keeps version on failure or apply_failed and finishes probing even if revalidate fails", async () => {
  let revalidateCalled = 0;
  const failedStore = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "1.5.0", signInMethods: [] } as never),
    update: async () => (async function* () {
      yield { state: "failed", message: "network reset", received: null, total: null, status: "install_failed" };
    })() as never,
    revalidate: async () => { revalidateCalled++; return {} as never; },
  });
  await failedStore.check("ep-1", "agy");
  await failedStore.startUpdate("ep-1", "agy");
  assert.equal(failedStore.get("ep-1", "agy").phase, "idle");
  assert.equal(failedStore.get("ep-1", "agy").version, "1.5.0");
  assert.equal(failedStore.get("ep-1", "agy").error, "network reset");
  assert.equal(revalidateCalled, 0);
  failedStore.observeDetails("ep-1", "agy", { status: "ok", update: null });
  assert.equal(failedStore.get("ep-1", "agy").error, null, "an update no longer offered has no retry error");

  let applyFailedRevalidate = 0;
  const applyFailedStore = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "1.5.0", signInMethods: [] } as never),
    update: async () => (async function* () {
      yield { state: "done", message: null, received: null, total: null, key: "agy", status: "apply_failed" };
    })() as never,
    revalidate: async () => { applyFailedRevalidate++; return {} as never; },
  });
  await applyFailedStore.check("ep-1", "agy");
  await applyFailedStore.startUpdate("ep-1", "agy");
  assert.equal(applyFailedStore.get("ep-1", "agy").error, "apply_failed");
  assert.equal(applyFailedRevalidate, 0);

  let refreshed = 0;
  const probeFailStore = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "1.5.0", signInMethods: [] } as never),
    update: async () => (async function* () {
      yield { state: "done", message: null, received: null, total: null, key: "agy", status: "ok" };
    })() as never,
    revalidate: async () => { throw new Error("probe timed out"); },
  });
  await probeFailStore.check("ep-1", "agy");
  probeFailStore.onProbed("ep-1", "agy", () => { refreshed++; });
  await probeFailStore.startUpdate("ep-1", "agy");
  assert.equal(probeFailStore.get("ep-1", "agy").phase, "idle");
  assert.equal(probeFailStore.get("ep-1", "agy").probeRevision, 1);
  assert.equal(refreshed, 1);
});

test("markUpdated clears pending version and progress text formats message and size", async () => {
  const store = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: "3.0.0", signInMethods: [] } as never),
    update: async () => { throw new Error("unexpected"); },
    revalidate: async () => { throw new Error("unexpected"); },
  });
  await store.check("ep-1", "agy");
  assert.equal(store.get("ep-1", "agy").version, "3.0.0");
  store.markUpdated("ep-1", "agy");
  assert.equal(store.get("ep-1", "agy").version, null);
  assert.equal(store.get("ep-1", "agy").error, null);

  const t = (key: string, params?: Readonly<Record<string, string>>) =>
    key.replace(/\{(\w+)\}/g, (_, name: string) => params?.[name] ?? `{${name}}`);
  assert.equal(providerUpdateProgressText({ message: "Downloading", received: 512 * 1024, total: 2 * 1024 * 1024 }, t as never), "Downloading — 512 KB of 2.0 MB");
  assert.equal(providerUpdateProgressText({ message: "Extracting", received: null, total: null }, t as never), "Extracting");
  assert.equal(providerUpdateProgressText({ message: null, received: null, total: null }, t as never), "Updating…");
});

test("stale in-flight checks cannot overwrite markUpdated, observeDetails, or a completed update", async () => {
  const firstCheck = deferred<{ status: string; summary: null; detail: null; update: string | null; signInMethods: [] }>();
  const postUpdateCheck = deferred<{ status: string; summary: null; detail: null; update: string | null; signInMethods: [] }>();
  let detailsCalls = 0;
  const store = createProviderUpdateStore({
    details: () => {
      detailsCalls++;
      return (detailsCalls === 1 ? firstCheck.promise : postUpdateCheck.promise) as never;
    },
    update: async () => (async function* () {
      yield { state: "done", message: null, received: null, total: null, key: "agy", status: "ok" };
    })() as never,
    revalidate: async () => ({ status: "ok", epoch: "ep-1", providerId: "agy", availability: "Ready", current: true }) as never,
  });

  // In-flight check must not resurrect version after markUpdated.
  const stale = store.check("ep-1", "agy");
  store.markUpdated("ep-1", "agy");
  firstCheck.resolve({ status: "ok", summary: null, detail: null, update: "1.4.0", signInMethods: [] });
  await stale;
  assert.equal(store.get("ep-1", "agy").version, null);

  // observeDetails populates state directly and lets startUpdate run; concurrent startUpdate is skipped.
  store.observeDetails("ep-1", "agy", { status: "ok", update: "1.4.0" });
  assert.equal(store.get("ep-1", "agy").version, "1.4.0");
  const run1 = store.startUpdate("ep-1", "agy");
  const run2 = store.startUpdate("ep-1", "agy");
  assert.deepEqual(await run2, { status: "skipped" });
  assert.deepEqual(await run1, { status: "ok" });
  // Post-update forced check ran a fresh details call instead of reusing the earlier one.
  assert.equal(detailsCalls, 2);
  postUpdateCheck.resolve({ status: "ok", summary: null, detail: null, update: null, signInMethods: [] });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(store.get("ep-1", "agy").version, null);
});

test("read_failed without update and unavailable use error backoff instead of long or permanent caching", async () => {
  let time = 10_000;
  let calls = 0;
  const store = createProviderUpdateStore({
    details: async () => {
      calls++;
      if (calls === 1) return { status: "read_failed", summary: null, detail: "offline", update: null, signInMethods: [] } as never;
      if (calls === 2) return { status: "unavailable", summary: null, detail: null, update: null, signInMethods: [] } as never;
      return { status: "ok", summary: null, detail: null, update: "2.1.0", signInMethods: [] } as never;
    },
    update: async () => { throw new Error("unexpected"); },
    revalidate: async () => { throw new Error("unexpected"); },
  }, () => time);

  await store.check("ep-1", "agy");
  assert.equal(calls, 1);
  assert.equal(store.get("ep-1", "agy").version, null);

  // Within backoff: skipped.
  await store.check("ep-1", "agy");
  assert.equal(calls, 1);

  // After 5m backoff: retries (returns unavailable -> another 5m backoff, not Infinity).
  time += 5 * 60_000 + 1;
  await store.check("ep-1", "agy");
  assert.equal(calls, 2);

  time += 5 * 60_000 + 1;
  await store.check("ep-1", "agy");
  assert.equal(calls, 3);
  assert.equal(store.get("ep-1", "agy").version, "2.1.0");
});

test("updates of different providers cannot overlap in the same epoch, even during probing", async () => {
  const probing = deferred<void>();
  const finish = deferred<void>();
  const store = createProviderUpdateStore({
    details: async () => ({ status: "ok", update: null } as never),
    update: async () => (async function* () { yield { state: "done", status: "ok" }; })() as never,
    revalidate: async () => { probing.resolve(); await finish.promise; return {} as never; },
  });
  for (const key of ["a", "b"]) store.observeDetails("ep", key, { status: "ok", update: "2" });
  const first = store.startUpdate("ep", "a");
  await probing.promise;
  const second = store.startUpdate("ep", "b");
  finish.resolve();
  assert.equal((await second).status, "skipped");
  await first;
  assert.equal((await store.startUpdate("ep", "b")).status, "ok");
});

test("getRevision increments only when observed provider update state changes", () => {
  const store = createProviderUpdateStore({
    details: async () => ({ status: "ok", summary: null, detail: null, update: null, signInMethods: [] } as never),
    update: async () => { throw new Error("unexpected"); },
    revalidate: async () => { throw new Error("unexpected"); },
  });
  const initial = store.getRevision();
  store.observeDetails("ep-1", "agy", { status: "ok", update: null });
  assert.equal(store.getRevision(), initial, "no-op observation does not bump revision");
  store.observeDetails("ep-1", "agy", { status: "ok", update: "1.4.0" });
  const afterUpdate = store.getRevision();
  assert.ok(afterUpdate > initial, "new version bumps revision");
  store.observeDetails("ep-1", "agy", { status: "ok", update: "1.4.0" });
  assert.equal(store.getRevision(), afterUpdate, "identical version does not bump revision");
  store.markUpdated("ep-1", "agy");
  assert.ok(store.getRevision() > afterUpdate, "clearing version bumps revision");
});
