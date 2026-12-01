import { useEffect, useMemo, useRef } from "react";
import type { AltaRpc } from "../pluginScript/alta";
import type { ScriptLoader } from "../pluginScript/scriptModule";
import { PluginHtml } from "../PluginHtml";

/**
 * The editor of the type of an artifact, beside its page: a panel the plugin of the type fills with its own script.
 * The script is code of a plugin the user installed, as the script of a canvas is, and never code of the artifact.
 */
export function ArtifactEditor({ path, pluginKey, rpc, visible, artifactId, typeId, label, width, load, onClosed }: {
  /** The module of the script, on the origin of the application. */
  path: string;
  pluginKey: string;
  /** The calls of the editor (`createArtifactEditorCalls`). */
  rpc: AltaRpc;
  visible: boolean;
  artifactId: string | null;
  typeId: string | null;
  label: string;
  /** Optional width in pixels when resized by the user (`260`–`440`). */
  width?: number;
  /** What loads the module: the window's own (a dynamic import from its origin), unless a test gives another. */
  load?: ScriptLoader;
  /** The panel is gone, with whatever its script still listened to. Called when it goes, and not when it is drawn again. */
  onClosed?: () => void;
}) {
  const closed = useRef(onClosed); closed.current = onClosed;
  useEffect(() => () => closed.current?.(), []);
  const script = useMemo(() => ({ path, rpc, visible, load, context: { input: { artifact: { id: artifactId, type: typeId } } } }), [path, rpc, visible, load, artifactId, typeId]);
  return <aside className="artifact-comments artifact-editor" aria-label={label} style={width ? { width, maxWidth: "55%" } : undefined}>
    <PluginHtml className="artifact-editor-content" html="" pluginKey={pluginKey} script={script} />
  </aside>;
}
