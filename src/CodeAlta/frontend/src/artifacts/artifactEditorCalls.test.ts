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
  assert.equal(refused.calls.length, 4);
  for (const name of ["Add Slide", "artifact.delete", "../x", ""]) assert.equal(await code(refused.editor.rpc.invoke(name)), "command_not_found");
  assert.equal(refused.calls.length, 4, "A name that is no operation is not sent to the host.");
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
