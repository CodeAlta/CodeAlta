import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import test from "node:test";
import * as demo from "./demo-api";
import { boot, configuration, globalConfig, workspace } from "./demo-api";
import { listedSchemes } from "./colorSchemeLibrary";
import { createTierStore, noTiers } from "./modelTiers";

test("browser demo loads without a host or external data", async () => {
  const status = await boot.status();
  const snapshot = await workspace.snapshot();

  assert.equal(status.state, "demo");
  assert.equal(status.hostAvailable, false);
  assert.equal(snapshot.configured, true);
  assert.ok(snapshot.projects.length >= 2);
  assert.ok(snapshot.sessions.some(session => session.workspacePath === snapshot.projects[0].path));
  const inventory = await configuration.snapshot();
  assert.ok(inventory.providers.some(provider => provider.enabled));
  assert.ok(inventory.plugins.some(plugin => plugin.state === "Active"));
});

test("browser demo history follows the selected session and has no paging", async () => {
  const page = await workspace.history({ sessionId: "chosen-session", cursor: null });

  assert.equal(page.status, "ok");
  assert.equal(page.next, null);
  assert.ok(page.entries.length >= 2);
  assert.ok(page.entries.every(entry => entry.sessionId === "chosen-session"));
});

test("browser demo answers that it has no turn to list, no session to fork and none to rewind", async () => {
  const turns = await workspace.sessionTurns({ expectedHostEpoch: "demo", sessionId: "demo-active", beforeTurn: null });
  assert.deepEqual([turns.status, turns.sessionId, turns.turns.length, turns.total], ["unconfigured", "demo-active", 0, 0]);
  const fork = await workspace.forkSession({ expectedHostEpoch: "demo", scope: "global", projectId: null, projectPath: null, sessionId: "demo-active", beforeRunId: null, title: null, openAsChild: false });
  assert.deepEqual([fork.status, fork.forkSessionId], ["unconfigured", null]);
  const rewind = await workspace.rewindSession({ expectedHostEpoch: "demo", scope: "global", projectId: null, projectPath: null, sessionId: "demo-active", beforeRunId: "run", keepRemovedTurns: true });
  assert.deepEqual([rewind.status, rewind.removedTurnCount, rewind.rewindCount], ["unconfigured", 0, 0]);
});

test("browser demo stands in for every service of the generated client", t => {
  // The page imports its services by name: one that the demo lacks keeps the whole page from loading.
  const generated = new URL("../../obj/neoastra/neoastra.ts", import.meta.url);
  if (!existsSync(generated)) { t.skip("the generated client is written by the build"); return; }
  const services = [...readFileSync(generated, "utf8").matchAll(/^export const (\w+) = Object\.freeze\(/gm)].map(match => match[1]);
  assert.ok(services.length > 20);
  assert.deepEqual(services.filter(name => !(name in demo)), []);
});

test("browser demo rejects host-only calls and keeps explicit empty results", async () => {
  assert.ok(Object.isFrozen(demo.releaseNotes));
  assert.deepEqual(Object.keys(demo.releaseNotes), ["list", "read", "picture"]);
  for (const invoke of Object.values(demo.releaseNotes))
    await assert.rejects(invoke, { message: "This operation requires the packaged desktop host." });

  assert.deepEqual(await demo.labels.list(), { status: "unavailable", labels: [] });
});

test("browser demo keeps the user's color schemes in the browser", async () => {
  const stored = new Map<string, string>();
  const storage = { getItem: (key: string) => stored.get(key) ?? null, setItem: (key: string, value: string) => { stored.set(key, value); } };
  const before = Object.getOwnPropertyDescriptor(globalThis, "localStorage");
  Object.defineProperty(globalThis, "localStorage", { value: storage, configurable: true });
  try {
    const none = { background: null, text: null, muted: null, accent: null, success: null, warning: null, danger: null };
    assert.deepEqual(await demo.colorSchemes.list(), { status: "ok", directory: null, schemes: [], problems: [] });
    const saved = await demo.colorSchemes.save({ id: null, name: " Deep Sea ", base: "plum", light: null, dark: { ...none, background: "#0b1d2a" }, darker: null });
    assert.deepEqual(saved, { status: "ok", id: "deep-sea", message: null });
    assert.equal((await demo.colorSchemes.save({ id: null, name: "Deep sea", base: null, light: null, dark: null, darker: null })).id, "deep-sea-2");
    assert.equal((await demo.colorSchemes.save({ id: "deep-sea", name: "Deeper", base: "plum", light: null, dark: null, darker: null })).status, "ok");
    const listed = (await demo.colorSchemes.list()).schemes;
    assert.deepEqual(listed.map(scheme => [scheme.id, scheme.name, scheme.base]), [["deep-sea", "Deeper", "plum"], ["deep-sea-2", "Deep sea", "blueprint"]]);
    // The page reads them as it reads the host's.
    assert.deepEqual(listedSchemes(listed).map(scheme => scheme.id), ["deep-sea", "deep-sea-2"]);
    assert.equal((await demo.colorSchemes.save({ id: null, name: "  ", base: null, light: null, dark: null, darker: null })).status, "invalid");
    assert.equal((await demo.colorSchemes.delete({ id: "deep-sea" })).status, "ok");
    assert.equal((await demo.colorSchemes.delete({ id: "deep-sea" })).status, "not_found");
    assert.deepEqual((await demo.colorSchemes.list()).schemes.map(scheme => scheme.id), ["deep-sea-2"]);
  } finally {
    if (before) Object.defineProperty(globalThis, "localStorage", before); else delete (globalThis as { localStorage?: unknown }).localStorage;
  }
});

test("browser demo answers the model tiers as a host where none is set, and keeps what is saved", async () => {
  // The store of the window reads them: the pages over this backend, and the tests of the window, show tiers that are read.
  const store = createTierStore(request => globalConfig.modelTiers(request));
  await store.refresh("epoch");
  await store.refresh("epoch", { spaceId: "work" });
  await store.refresh("epoch", { sessionId: "one" });
  assert.equal(store.failed("epoch"), false);
  for (const scope of [null, { spaceId: "work" }, { sessionId: "one" }]) {
    const read = store.of("epoch", scope)!;
    assert.ok(noTiers(read), "no tier is set");
    assert.deepEqual([read.source, read.fallback.enabled, read.adaptive], ["global", false, null]);
  }

  // A space that saves tiers has its own, until it uses the global ones again; the fallback and Adaptive are kept too.
  const global = (await globalConfig.modelTiers({ expectedEpoch: "epoch", spaceId: null, sessionId: null })).fallback!;
  const tiers = [{ tier: "quick", builtIn: true, label: null, description: null, targets: [{ providerKey: "codex", modelId: "gpt-6.1", reasoning: ["Low"] }], choice: null }];
  const read = (spaceId: string | null) => globalConfig.modelTiers({ expectedEpoch: "epoch", spaceId, sessionId: null });
  const own = await globalConfig.saveModelTiers({ expectedEpoch: "epoch", spaceId: "work", useGlobal: false, tiers, fallback: global });
  assert.deepEqual([own.status, own.source, own.tiers[0].targets[0].modelId, own.fallback?.enabled], ["ok", "space", "gpt-6.1", false]);
  assert.equal((await read(null)).tiers.every(list => list.targets.length === 0), true, "the global tiers are not the space's");
  // As on the host, the space follows the global fallback until it saves one that differs, which is then its own.
  await globalConfig.saveModelTiers({ expectedEpoch: "epoch", spaceId: null, useGlobal: false, tiers: (await read(null)).tiers, fallback: { ...global, enabled: true } });
  assert.equal((await read("work")).fallback?.enabled, true, "the fallback of the space follows the global one");
  await globalConfig.saveModelTiers({ expectedEpoch: "epoch", spaceId: "work", useGlobal: false, tiers, fallback: { ...global, enabled: true, resume: true } });
  await globalConfig.saveModelTiers({ expectedEpoch: "epoch", spaceId: null, useGlobal: false, tiers: (await read(null)).tiers, fallback: global });
  assert.deepEqual([(await read("work")).fallback?.enabled, (await read("work")).fallback?.resume, (await read(null)).fallback?.enabled], [true, true, false]);
  assert.equal((await globalConfig.saveModelTiers({ expectedEpoch: "epoch", spaceId: "work", useGlobal: true, tiers: [], fallback: global })).source, "global");
  // Adaptive is ready once it has a level.
  const adaptive = { level: "medium", levels: [{ level: "medium", model: tiers[0].targets[0], critics: [], choice: null, criticNames: null }] };
  const set = await globalConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: null, adaptive });
  assert.deepEqual([set.adaptive, set.adaptiveReady], [adaptive, true]);
  assert.equal((await read("work")).adaptiveSource, "global");
  const custom = await globalConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: "work", adaptive: { level: "medium", levels: [] } });
  assert.deepEqual([custom.source, custom.adaptiveSource, custom.adaptiveReady], ["global", "space", false]);
  assert.deepEqual((await read(null)).adaptive, adaptive);
  assert.equal((await read("work")).adaptiveReady, false);
  const reset = await globalConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: "work", adaptive: null });
  assert.deepEqual([reset.adaptiveSource, reset.adaptive], ["global", adaptive]);
  assert.equal((await globalConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: null, adaptive: { level: "medium", levels: [] } })).adaptiveReady, false);
  const off = await globalConfig.saveAdaptive({ expectedEpoch: "epoch", spaceId: null, adaptive: null });
  assert.deepEqual([off.adaptive, off.adaptiveReady], [null, false]);
});

test("a listing keeps the entries that are color schemes", () => {
  assert.deepEqual(listedSchemes([{ id: "a", name: "A", base: "kiwi", dark: { accent: "#f80" } }, { id: "../b" }, null, "c"]),
    [{ id: "a", name: "A", base: "kiwi", light: {}, dark: { accent: "#ff8800" }, darker: {} }]);
});
