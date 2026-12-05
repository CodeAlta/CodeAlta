import { AltaError, type AltaRpc, type AltaSignal } from "../pluginScript/alta";
import { selectionOf, type ArtifactPreviewPatch } from "./artifactBridge";

/** What the editor of a type knows of the artifact its panel is beside. */
export type ArtifactEditorState = Readonly<{
  id: string | null; type: string | null; folder: string;
  /** The revision the tab shows: an operation runs when the artifact still has it. */
  revision: string;
  /** The document of the artifact that shows; null while none does. */
  page: string | null;
  /** The elements selected in that document, by the ids the type gives them (`data-alta-id`). */
  selection: readonly string[];
  /** Current stage view mode when the artifact supports multi-page boards (`board` | `focused` | `grid`). */
  viewMode?: "board" | "focused" | "grid";
  /** Active logical page id on a multi-page board. */
  activePage?: string | null;
  /** Whether host per-tab Undo / Redo entries are available. */
  canUndo?: boolean;
  canRedo?: boolean;
}>;

/** Optional inverse operation returned by a mutating operation for host per-tab Undo/Redo. */
export type ArtifactUndoPayload = Readonly<{ operation: string; input?: string | null; label?: string | null }>;

/** What an operation of a type did, as the host answers. */
export type ArtifactOperated = Readonly<{
  status: string;
  revision?: string | null;
  changed?: readonly string[] | null;
  output?: string | null;
  code?: string | null;
  message?: string | null;
  stamp?: string | null;
  hotApplied?: boolean;
  undo?: ArtifactUndoPayload | null;
}>;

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
  /** Sends a live 60fps visual preview patch to the active frame(s) without touching disk. */
  preview?(patch: ArtifactPreviewPatch): void;
  /** Triggers host per-tab Undo. */
  undo?(): Promise<ArtifactOperated | null>;
  /** Triggers host per-tab Redo. */
  redo?(): Promise<ArtifactOperated | null>;
  /** Updates host stage view mode, active page, or opens inline Markdown editing on an artboard. */
  setStage?(next: Readonly<{ viewMode?: "board" | "focused" | "grid"; activePage?: string | null; editBoardId?: string | null }>): void;
  /** Registers a type-specific live view action handler exposed to agents via `alta artifact view do`. */
  registerAction?(name: string, handler: (input: unknown) => unknown | Promise<unknown>): () => void;
  /** Unregisters a previously registered live view action handler. */
  unregisterAction?(name: string, handler?: (input: unknown) => unknown | Promise<unknown>): void;
  /** Shared host font catalog, preview, remote installer, and local font-file importer available to every artifact type editor. */
  fonts?: Readonly<{
    catalog(request?: Readonly<{ query?: string; category?: string; limit?: number; curatedOnly?: boolean }>): Promise<unknown>;
    preview(fontId: string): Promise<unknown>;
    install(fontId: string, options?: Readonly<{ weights?: readonly number[]; styles?: readonly string[]; subsets?: readonly string[] }>): Promise<unknown>;
    importFile?(): Promise<unknown>;
  }>;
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
  const runOperation = async (opName: string, rawInput: unknown, explicitRevision?: string) => {
    if (typeof opName !== "string" || !operationName.test(opName)) throw new AltaError("command_not_found", `'${String(opName).slice(0, 80)}' is not an operation of the type.`);
    // Honor an explicit gesture-start expectedRevision when provided so mid-drag concurrent edits return artifact.conflict!
    let expectedRevision = explicitRevision;
    let cleanInput = rawInput ?? null;
    if (!expectedRevision && rawInput && typeof rawInput === "object" && !Array.isArray(rawInput) && typeof (rawInput as Record<string, unknown>).__expectedRevision === "string") {
      const { __expectedRevision, ...rest } = rawInput as Record<string, unknown>;
      expectedRevision = __expectedRevision as string;
      cleanInput = rest;
    }
    const revision = expectedRevision || target.state().revision;
    if (!revision) throw new AltaError("artifact.conflict", "The artifact is being read again: nothing ran.", { retryable: true });
    const reply = await target.operate(opName, cleanInput, revision);
    switch (reply.status) {
      case "ok": {
        changed();
        let output: unknown = null;
        if (typeof reply.output === "string") { try { output = JSON.parse(reply.output); } catch { output = null; } }
        return { revision: reply.revision ?? null, changed: [...reply.changed ?? []], output, ...(reply.hotApplied ? { hotApplied: true } : {}) };
      }
      case "changed":
        changed();
        throw new AltaError("artifact.conflict", "The artifact changed since the editor read it: nothing ran.", { retryable: true });
      case "refused": throw new AltaError(reply.code || "operation.refused", reply.message || "The operation refused its input.");
      case "read_only": throw new AltaError("artifact.readOnly", reply.message || "The artifact is not changed here, or its type has no such operation.");
      case "invalid": throw new AltaError("invalid_request", "The operation or its input is not valid.");
      default: throw new AltaError("internal_error", `The operation did not run (${reply.status}).`, { retryable: reply.status === "unavailable" || reply.status === "closed" });
    }
  };
  const invoke: AltaRpc["invoke"] = async (name, input) => {
    if (name === "artifact.state") return target.state();
    if (name === "artifact.select") {
      const ids = selectionOf((input as { ids?: unknown } | null | undefined)?.ids);
      target.select(ids);
      return { ids };
    }
    if (name === "artifact.preview") {
      if (input && typeof input === "object") target.preview?.(input as ArtifactPreviewPatch);
      return { ok: true };
    }
    if (name === "artifact.operate") {
      const req = (input ?? {}) as { operation?: string; input?: unknown; expectedRevision?: string };
      return runOperation(req.operation ?? "", req.input ?? null, typeof req.expectedRevision === "string" ? req.expectedRevision : undefined);
    }
    if (name === "artifact.undo") {
      const reply = await target.undo?.();
      changed();
      return { undone: reply?.status === "ok", revision: reply?.revision ?? null };
    }
    if (name === "artifact.redo") {
      const reply = await target.redo?.();
      changed();
      return { redone: reply?.status === "ok", revision: reply?.revision ?? null };
    }
    if (name === "artifact.stage.set") {
      if (input && typeof input === "object") target.setStage?.(input as Readonly<{ viewMode?: "board" | "focused" | "grid"; activePage?: string | null; editBoardId?: string | null }>);
      changed();
      return target.state();
    }
    if (name === "artifact.action.register") {
      if (!target.registerAction) return false;
      const req = (input && typeof input === "object" ? input : {}) as { name?: unknown; handler?: unknown };
      if (typeof req.name !== "string" || !req.name || typeof req.handler !== "function") {
        throw new AltaError("invalid_request", "Action registration requires a name and handler function.");
      }
      target.registerAction(req.name, req.handler as (input: unknown) => unknown | Promise<unknown>);
      return true;
    }
    if (name === "artifact.action.unregister") {
      if (!target.unregisterAction) return false;
      const req = (input && typeof input === "object" ? input : {}) as { name?: unknown; handler?: unknown };
      if (typeof req.name === "string" && req.name) {
        target.unregisterAction(req.name, typeof req.handler === "function" ? req.handler as (input: unknown) => unknown | Promise<unknown> : undefined);
      }
      return true;
    }
    if (name === "artifact.fonts.catalog") {
      if (!target.fonts) return { status: "unavailable", fonts: [], totalCount: 0, source: "none", offline: true, localFonts: [] };
      const req = (input && typeof input === "object" ? input : undefined) as Readonly<{ query?: string; category?: string; limit?: number; curatedOnly?: boolean }> | undefined;
      return target.fonts.catalog(req);
    }
    if (name === "artifact.fonts.preview") {
      if (!target.fonts) return null;
      const fontId = input && typeof input === "object" ? (input as { fontId?: unknown }).fontId : undefined;
      return typeof fontId === "string" && fontId ? target.fonts.preview(fontId) : null;
    }
    if (name === "artifact.fonts.install") {
      if (!target.fonts) throw new AltaError("rpc_unavailable", "Font installation is not available in this host.");
      const req = (input && typeof input === "object" ? input : {}) as { fontId?: unknown; weights?: readonly number[]; styles?: readonly string[]; subsets?: readonly string[] };
      if (typeof req.fontId !== "string" || !req.fontId.trim()) throw new AltaError("invalid_request", "A fontId is required.");
      const result = await target.fonts.install(req.fontId.trim(), { weights: req.weights, styles: req.styles, subsets: req.subsets });
      changed();
      return result;
    }
    if (name === "artifact.fonts.importFile") {
      if (!target.fonts?.importFile) return { status: "unavailable" };
      const result = await target.fonts.importFile();
      changed();
      return result;
    }
    return runOperation(name, input);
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
