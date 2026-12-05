import assert from "node:assert/strict";
import test from "node:test";
import { AltaError } from "../pluginScript/alta";
import { createArtifactEditorCalls, type ArtifactEditorState, type ArtifactOperated } from "./artifactEditorCalls";

function harness(answer: (operation: string, input: unknown, revision: string) => ArtifactOperated = () => ({ status: "ok", revision: "r2", changed: ["slides.json"], output: '{"count":3}' })) {
  const calls: unknown[] = [];
  let state: ArtifactEditorState = { id: "a1", type: "acme.deck", folder: "/projects/contoso/deck", revision: "r1", page: "index.html", selection: [] };
  const editor = createArtifactEditorCalls({
    state: () => state,
    // The tab keeps the revision an operation gave.
    operate: async (operation, input, revision) => {
      calls.push({ operation, input, revision });
      const reply = answer(operation, input, revision);
      if (reply.status === "ok" && reply.revision) state = { ...state, revision: reply.revision };
      return reply;
    },
    select: ids => { calls.push({ select: ids }); state = { ...state, selection: ids }; },
  });
  return { editor, calls, set: (next: Partial<ArtifactEditorState>) => { state = { ...state, ...next }; } };
}
const code = async (call: Promise<unknown>) => { try { await call; return null; } catch (error) { return error instanceof AltaError ? error.code : String(error); } };

test("a call of the editor of a type runs an operation of the type at the revision the tab shows", async () => {
  const { editor, calls } = harness();

  assert.deepEqual(await editor.rpc.invoke("add-slide", { title: "Costs" }), { revision: "r2", changed: ["slides.json"], output: { count: 3 } });
  assert.deepEqual(calls, [{ operation: "add-slide", input: { title: "Costs" }, revision: "r1" }]);
  // The next one runs at the revision the first one gave: the editor does not wait for the page to be shown again.
  await editor.rpc.invoke("add-slide");
  assert.deepEqual(calls[1], { operation: "add-slide", input: null, revision: "r2" });
});

test("what the host refuses reaches the editor as an error with a code, and what is no operation is not asked", async () => {
  const refused = harness(operation => operation === "stale" ? { status: "changed", revision: "r9" } : operation === "bad" ? { status: "refused", code: "slide.notFound", message: "No slide 9." }
    : operation === "outside" ? { status: "read_only" } : { status: "closed" });
  assert.equal(await code(refused.editor.rpc.invoke("stale")), "artifact.conflict");
  assert.equal(await code(refused.editor.rpc.invoke("bad")), "slide.notFound");
  assert.equal(await code(refused.editor.rpc.invoke("outside")), "artifact.readOnly");
  assert.equal(await code(refused.editor.rpc.invoke("gone")), "internal_error");
  // A closed view during live reload is marked retryable so editors wait for the refreshed view without showing an error banner.
  await assert.rejects(refused.editor.rpc.invoke("gone"), (err: unknown) => err instanceof AltaError && err.code === "internal_error" && err.retryable === true);
  assert.equal(refused.calls.length, 5);
  for (const name of ["Add Slide", "artifact.delete", "../x", ""]) assert.equal(await code(refused.editor.rpc.invoke(name)), "command_not_found");
  assert.equal(refused.calls.length, 5, "A name that is no operation is not sent to the host.");
  assert.equal(await code(refused.editor.rpc.stream("add-slide")), "rpc_unavailable");
  assert.equal(await code(refused.editor.rpc.subscribe("slides", () => undefined)), "command_not_found");
});

test("the editor reads the artifact and its selection, sets the selection, and is told when either changes", async () => {
  const { editor, calls, set } = harness();
  const heard: ArtifactEditorState[] = [];
  const stop = await editor.rpc.subscribe("artifact.state", value => { heard.push(value as ArtifactEditorState); });

  assert.equal((await editor.rpc.invoke("artifact.state") as ArtifactEditorState).revision, "r1");
  assert.deepEqual(await editor.rpc.invoke("artifact.select", { ids: ["slide-2", "<b>", "slide-2"] }), { ids: ["slide-2"] });
  assert.deepEqual(calls, [{ select: ["slide-2"] }]);

  editor.changed();
  editor.changed();
  assert.equal(heard.length, 1, "Told once for one change.");
  assert.deepEqual(heard[0].selection, ["slide-2"]);
  set({ page: "pages/two.html", selection: [] });
  editor.changed();
  assert.equal(heard.at(-1)!.page, "pages/two.html");
  stop();
  set({ selection: ["slide-3"] });
  editor.changed();
  assert.equal(heard.length, 2);

  // A panel that closed without ending its listening hears nothing more, and without a revision nothing is asked of the host.
  await editor.rpc.subscribe("artifact.state", value => { heard.push(value as ArtifactEditorState); });
  editor.forget();
  set({ selection: [], revision: "" });
  editor.changed();
  assert.equal(heard.length, 2);
  assert.equal(await code(editor.rpc.invoke("add-slide")), "artifact.conflict");
  assert.deepEqual(calls, [{ select: ["slide-2"] }]);
});

test("studio editing supports explicit gesture-start expectedRevision, live preview, undo/redo, and stage view switches", async () => {
  const events: unknown[] = [];
  let state: ArtifactEditorState = { id: "a1", type: "design-system", folder: "/p/ds", revision: "r5", page: "index.html", selection: [], viewMode: "board", activePage: "foundations" };
  const editor = createArtifactEditorCalls({
    state: () => state,
    operate: async (operation, input, revision) => {
      events.push({ operation, input, revision });
      if (revision !== state.revision) return { status: "changed", revision: state.revision };
      state = { ...state, revision: "r6" };
      return { status: "ok", revision: "r6", changed: ["tokens/core.tokens.json"], output: '{"ok":true}', hotApplied: true };
    },
    select: ids => { state = { ...state, selection: ids }; },
    preview: patch => { events.push({ preview: patch }); },
    undo: async () => { state = { ...state, revision: "r7" }; return { status: "ok", revision: "r7" }; },
    redo: async () => { state = { ...state, revision: "r8" }; return { status: "ok", revision: "r8" }; },
    setStage: next => { state = { ...state, ...next }; },
  });

  // 60fps preview forwards without hitting operate.
  await editor.rpc.invoke("artifact.preview", { cssVars: { "--color-accent": "#2563eb" } });
  assert.deepEqual(events[0], { preview: { cssVars: { "--color-accent": "#2563eb" } } });

  // Stale gesture-start expectedRevision conflicts even though current state.revision is r5!
  assert.equal(await code(editor.rpc.invoke("artifact.operate", { operation: "set-token", input: { path: "color.accent", value: "#2563eb" }, expectedRevision: "r4" })), "artifact.conflict");
  assert.equal(await code(editor.rpc.invoke("set-token", { path: "color.accent", value: "#2563eb", __expectedRevision: "r4" })), "artifact.conflict");

  // Matching gesture-start revision commits cleanly and reports hotApplied: true.
  const committed = await editor.rpc.invoke("artifact.operate", { operation: "set-token", input: { path: "color.accent", value: "#2563eb" }, expectedRevision: "r5" });
  assert.deepEqual(committed, { revision: "r6", changed: ["tokens/core.tokens.json"], output: { ok: true }, hotApplied: true });

  // Undo / Redo & stage switch.
  assert.deepEqual(await editor.rpc.invoke("artifact.undo"), { undone: true, revision: "r7" });
  assert.deepEqual(await editor.rpc.invoke("artifact.redo"), { redone: true, revision: "r8" });
  const nextStage = await editor.rpc.invoke("artifact.stage.set", { viewMode: "focused", activePage: "components" }) as ArtifactEditorState;
  assert.equal(nextStage.viewMode, "focused");
  assert.equal(nextStage.activePage, "components");
});
