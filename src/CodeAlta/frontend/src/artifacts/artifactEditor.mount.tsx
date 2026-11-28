// Disposable page: the editor of a type of artifact beside a page, over a module the test defines and a tab that keeps
// what the editor asks of it. Driven by artifactEditor.browser.test.ts.
import { StrictMode, createElement, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { useAlta } from "../pluginScript/PluginScript";
import type { ScriptLoader } from "../pluginScript/scriptModule";
import { ArtifactEditor } from "./ArtifactEditor";
import { createArtifactEditorCalls, type ArtifactEditorState, type ArtifactOperated } from "./artifactEditorCalls";

type Operation = { operation: string; input: unknown; revision: string };
const fixture = {
  // What the tab knows of the artifact: the editor is told when it changes.
  state: { id: "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", type: "acme.board", folder: "/code/contoso/artifacts/roadmap", revision: "r1", page: "index.html", selection: [] as string[] } as ArtifactEditorState,
  operations: [] as Operation[],
  // What the host answers the next operation; "ok" gives the artifact its next revision.
  answer: "ok",
  selected: [] as string[][],
  closed: 0,
  /** How often what the script listens with was told, the listener a careless script never ends included. */
  heard: 0,
  left: 0,
  said: [] as string[],
  /** The person selects elements in the page. */
  select(ids: string[]) { fixture.state = { ...fixture.state, selection: ids }; calls.changed(); },
  /** The tab shows the artifact again after its files changed. */
  reread(revision: string) { fixture.state = { ...fixture.state, revision }; calls.changed(); },
  render(shown: boolean) { root.render(shown ? createElement(StrictMode, null, createElement(Shown)) : null); },
};
const calls = createArtifactEditorCalls({
  state: () => fixture.state,
  operate: async (operation, input, revision): Promise<ArtifactOperated> => {
    fixture.operations.push({ operation, input, revision });
    if (fixture.answer !== "ok") return { status: fixture.answer, code: "board.noCard", message: "The board has no such card." };
    // (As the tab does: it keeps the revision the operation gave, and what the editor is told says it.)
    const next = `r${fixture.operations.length + 1}`;
    fixture.state = { ...fixture.state, revision: next };
    return { status: "ok", revision: next, changed: ["board.json"], output: JSON.stringify({ cards: 2 }) };
  },
  select: ids => { fixture.selected.push([...ids]); fixture.state = { ...fixture.state, selection: [...ids] }; calls.changed(); },
});

// The script of the plugin of the type, as its author writes one: it reads the artifact, follows it, and runs the
// operations of its type.
const modules: Record<string, () => unknown> = {
  "/plugin/acme/1/editor.js": () => ({ default: function BoardEditor() {
    const alta = useAlta();
    const [state, setState] = useState<ArtifactEditorState | null>(null);
    const [told, setTold] = useState("");
    useEffect(() => {
      let stop: (() => void) | undefined, gone = false;
      void alta.rpc.invoke("artifact.state").then(value => { if (!gone) setState(value as ArtifactEditorState); });
      void alta.rpc.subscribe("artifact.state", value => { fixture.heard++; setState(value as ArtifactEditorState); }).then(end => { if (gone) end(); else stop = end; });
      // (A script that never ends what it listens with: the tab ends it when the panel goes.)
      void alta.rpc.subscribe("artifact.state", () => { fixture.left++; });
      return () => { gone = true; stop?.(); };
    }, [alta]);
    const run = (name: string, input?: unknown) => void alta.rpc.invoke(name, input).then(
      result => { fixture.said.push(`done ${JSON.stringify(result)}`); setTold("done"); },
      (error: { code?: string; message?: string }) => { fixture.said.push(`failed ${error.code}: ${error.message}`); setTold(`failed ${error.code}`); });
    const input = alta.context.input as { artifact?: { id?: string; type?: string } } | undefined;
    return createElement("div", { className: "board-editor", "data-artifact": `${input?.artifact?.type}:${input?.artifact?.id}`, "data-revision": state?.revision ?? "", "data-selection": (state?.selection ?? []).join(","), "data-told": told },
      createElement("button", { className: "board-rename", onClick: () => run("set-title", { id: state?.selection[0] ?? null, title: "Ship the release" }) }, "Rename the card"),
      createElement("button", { className: "board-pick", onClick: () => run("artifact.select", { ids: ["card-2", "card-2", 7, "card 3"] }) }, "Select the second card"),
      createElement("button", { className: "board-other", onClick: () => run("Remove Everything") }, "What is no operation"));
  } }),
};
const load: ScriptLoader = async path => {
  const make = modules[path];
  if (!make) throw new Error(`no module ${path}`);
  return make();
};

function Shown() {
  return createElement(ArtifactEditor, {
    path: "/plugin/acme/1/editor.js", pluginKey: "plugin:acme", rpc: calls.rpc, visible: true, artifactId: fixture.state.id, typeId: fixture.state.type, label: "Board",
    load, onClosed: () => { fixture.closed++; calls.forget(); },
  });
}

const root = createRoot(document.getElementById("root")!);
fixture.render(true);
Object.assign(window, { editorFixture: fixture });
