import { AltaError, type AltaRpc, type AltaSignal } from "../pluginScript/alta";
import { selectionOf } from "./artifactBridge";

/** What the editor of a type knows of the artifact its panel is beside. */
export type ArtifactEditorState = Readonly<{
  id: string | null; type: string | null; folder: string;
  /** The revision the tab shows: an operation runs when the artifact still has it. */
  revision: string;
  /** The document of the artifact that shows; null while none does. */
  page: string | null;
  /** The elements selected in that document, by the ids the type gives them (`data-alta-id`). */
  selection: readonly string[];
}>;

/** What an operation of a type did, as the host answers. */
export type ArtifactOperated = Readonly<{ status: string; revision?: string | null; changed?: readonly string[] | null; output?: string | null; code?: string | null; message?: string | null }>;

/** What the tab does for the editor of a type. */
export type ArtifactEditorTarget = Readonly<{
  state(): ArtifactEditorState;
  /**
   * Runs an operation of the type on the artifact, when it still has the revision given. The tab keeps the revision
   * the operation gave: `state()` says it from then on.
   */
  operate(operation: string, input: unknown, revision: string): Promise<ArtifactOperated>;
  /** Sets what is selected in the page. */
  select(ids: readonly string[]): void;
}>;

/** The calls of the editor of a type, and how the tab tells it that the artifact or its selection changed. */
export type ArtifactEditorCalls = Readonly<{
  rpc: AltaRpc;
  changed(): void;
  /** The panel is gone: what its script listened to is heard by nobody. */
  forget(): void;
}>;

/** The name of an operation of a type: lowercase letters, digits and hyphens. */
const operationName = /^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$/u;
const still = <T>(value: T): AltaSignal<T> => Object.freeze({ value, subscribe: () => () => { } });

/**
 * Makes `alta.rpc` of the editor of a type. A call names an operation of the type and runs it on the artifact, at the
 * revision the tab shows: the operation an agent runs with `alta artifact op`, so that the editor changes nothing an
 * agent could not. Two names are the tab's own: `artifact.state` gives the artifact and its selection, and
 * `artifact.select` (`{ ids }`) sets the selection. `subscribe("artifact.state", …)` follows both.
 */
export function createArtifactEditorCalls(target: ArtifactEditorTarget): ArtifactEditorCalls {
  const listeners = new Set<(value: unknown) => void>();
  let told = "";
  const changed = () => {
    const state = target.state(), text = JSON.stringify(state);
    if (text === told) return;
    told = text;
    for (const listener of [...listeners]) { try { listener(state); } catch { /* A listener that throws does not keep the others from hearing. */ } }
  };
  const invoke: AltaRpc["invoke"] = async (name, input) => {
    if (name === "artifact.state") return target.state();
    if (name === "artifact.select") {
      const ids = selectionOf((input as { ids?: unknown } | null | undefined)?.ids);
      target.select(ids);
      return { ids };
    }
    if (typeof name !== "string" || !operationName.test(name)) throw new AltaError("command_not_found", `'${String(name).slice(0, 80)}' is not an operation of the type.`);
    // An operation always runs at a revision: without one, nothing says that the artifact is the one the editor shows.
    const revision = target.state().revision;
    if (!revision) throw new AltaError("artifact.conflict", "The artifact is being read again: nothing ran.", { retryable: true });
    const reply = await target.operate(name, input ?? null, revision);
    switch (reply.status) {
      case "ok": {
        changed();
        let output: unknown = null;
        if (typeof reply.output === "string") { try { output = JSON.parse(reply.output); } catch { output = null; } }
        return { revision: reply.revision ?? null, changed: [...reply.changed ?? []], output };
      }
      case "changed": throw new AltaError("artifact.conflict", "The artifact changed since the editor read it: nothing ran.", { retryable: true });
      case "refused": throw new AltaError(reply.code || "operation.refused", reply.message || "The operation refused its input.");
      case "read_only": throw new AltaError("artifact.readOnly", reply.message || "The artifact is not changed here, or its type has no such operation.");
      case "invalid": throw new AltaError("invalid_request", "The operation or its input is not valid.");
      default: throw new AltaError("internal_error", `The operation did not run (${reply.status}).`, { retryable: reply.status === "unavailable" });
    }
  };
  const rpc: AltaRpc = Object.freeze({
    invoke,
    stream: () => Promise.reject(new AltaError("rpc_unavailable", "The editor of a type runs operations: it has no stream.")),
    subscribe: async (name: string, handler: (value: unknown) => void, options?: Readonly<{ signal?: AbortSignal }>) => {
      if (name !== "artifact.state") throw new AltaError("command_not_found", `'${String(name).slice(0, 80)}' is not an event of the editor.`);
      listeners.add(handler);
      const stop = () => { listeners.delete(handler); };
      options?.signal?.addEventListener("abort", stop, { once: true });
      return stop;
    },
    generation: still(0), connected: still(true),
  });
  return { rpc, changed, forget: () => listeners.clear() };
}
