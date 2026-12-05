import assert from "node:assert/strict";
import test from "node:test";
import {
  ArtifactActionRegistry,
  ArtifactViewActionError,
  closeLiveArtifactTab,
  dispatchLiveArtifactAction,
  registerLiveArtifactTab,
} from "./artifactActions";
import { createArtifactEditorCalls } from "./artifactEditorCalls";

test("ArtifactActionRegistry registers, waits for, invokes, and cleans up handlers safely", async () => {
  const registry = new ArtifactActionRegistry();
  let calledWith: unknown = null;

  const waitPromise = registry.waitFor("acme.highlight", 1000);
  const unregister = registry.register("acme.highlight", input => {
    calledWith = input;
    return { ok: true, echoed: input };
  });

  assert.equal(await waitPromise, true);
  assert.deepEqual(registry.list(), ["acme.highlight"]);

  const out = await registry.invoke("acme.highlight", { id: "node-1" });
  assert.deepEqual(calledWith, { id: "node-1" });
  assert.deepEqual(out, { ok: true, echoed: { id: "node-1" } });

  // Unregistering with a mismatched handler leaves the active handler intact.
  registry.unregister("acme.highlight", () => undefined);
  assert.equal(registry.has("acme.highlight"), true);

  unregister();
  assert.equal(registry.has("acme.highlight"), false);
  await assert.rejects(() => registry.invoke("acme.highlight", {}), (err: unknown) =>
    err instanceof ArtifactViewActionError && err.code === "view.unavailable");
});

test("dispatchLiveArtifactAction routes by token or folder, validates JSON, and propagates structured errors", async () => {
  let closed = false;
  const cleanup = registerLiveArtifactTab({
    token: "tok-live-1",
    folder: "C:\\proj\\artifacts\\deck",
    readState: () => ({ panel: "editor", presenting: false }),
    close: () => { closed = true; },
    invoke: async (action, input) => {
      if (action === "slides.goto") {
        return {
          status: "ok",
          outputJson: JSON.stringify({ navigated: input }),
          stateJson: JSON.stringify({ panel: "editor", activeSlide: "s2" }),
        };
      }
      throw new ArtifactViewActionError("view.unavailable", "Not presenting.");
    },
  });

  try {
    const ok = await dispatchLiveArtifactAction("tok-live-1", null, "slides.goto", JSON.stringify({ slide: 2 }));
    assert.equal(ok.status, "ok");
    assert.deepEqual(JSON.parse(ok.outputJson!), { navigated: { slide: 2 } });

    // Folder lookup works with normalized slashes & casing.
    const byFolder = await dispatchLiveArtifactAction(null, "c:/proj/artifacts/deck/", "slides.goto", '{"slide":"s2"}');
    assert.equal(byFolder.status, "ok");

    // Bad JSON is rejected cleanly as view.invalidInput.
    const badJson = await dispatchLiveArtifactAction("tok-live-1", null, "slides.goto", "{not-json");
    assert.equal(badJson.status, "error");
    assert.equal(badJson.errorCode, "view.invalidInput");

    // Structured error from handler propagates code + state snapshot.
    const err = await dispatchLiveArtifactAction("tok-live-1", null, "present.next", "{}");
    assert.equal(err.status, "error");
    assert.equal(err.errorCode, "view.unavailable");
    assert.deepEqual(JSON.parse(err.stateJson!), { panel: "editor", presenting: false });

    // Closing triggers the tab's close callback.
    const closedRes = closeLiveArtifactTab("tok-live-1", null);
    assert.equal(closedRes.status, "ok");
    assert.equal(closed, true);
  } finally {
    cleanup();
  }

  const missing = await dispatchLiveArtifactAction("tok-live-1", null, "view.state", null);
  assert.equal(missing.status, "error");
  assert.equal(missing.errorCode, "view.notOpen");
});

test("createArtifactEditorCalls bridges artifact.action.register and unregister to the tab registry", async () => {
  const registry = new ArtifactActionRegistry();
  const calls = createArtifactEditorCalls({
    state: () => ({ id: "deck", type: "slides", folder: "/deck", revision: "r1", page: null, selection: [] }),
    operate: async () => ({ status: "ok" }),
    select: () => undefined,
    registerAction: (name, handler) => registry.register(name, handler),
    unregisterAction: (name, handler) => registry.unregister(name, handler),
  });

  const fn = (input: unknown) => ({ tab: (input as { tab?: string }).tab });
  await calls.rpc.invoke("artifact.action.register", { name: "slides.inspector", handler: fn });
  assert.equal(registry.has("slides.inspector"), true);
  assert.deepEqual(await registry.invoke("slides.inspector", { tab: "motion" }), { tab: "motion" });

  await calls.rpc.invoke("artifact.action.unregister", { name: "slides.inspector", handler: fn });
  assert.equal(registry.has("slides.inspector"), false);
});
