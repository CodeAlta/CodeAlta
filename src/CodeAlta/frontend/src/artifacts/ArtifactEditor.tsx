import { useEffect, useMemo } from "react";
import type { AltaRpc } from "../pluginScript/alta";
import { PluginHtml } from "../PluginHtml";

/**
 * The editor of the type of an artifact, beside its page: a panel the plugin of the type fills with its own script.
 * The script is code of a plugin the user installed, as the script of a canvas is, and never code of the artifact.
 */
export function ArtifactEditor({ path, pluginKey, rpc, visible, artifactId, typeId, label, onClosed }: {
  /** The module of the script, on the origin of the application. */
  path: string;
  pluginKey: string;
  /** The calls of the editor (`createArtifactEditorCalls`). */
  rpc: AltaRpc;
  visible: boolean;
  artifactId: string | null;
  typeId: string | null;
  label: string;
  /** The panel is gone, with whatever its script still listened to. */
  onClosed?: () => void;
}) {
  useEffect(() => onClosed, [onClosed]);
  const script = useMemo(() => ({ path, rpc, visible, context: { input: { artifact: { id: artifactId, type: typeId } } } }), [path, rpc, visible, artifactId, typeId]);
  return <aside className="artifact-comments artifact-editor" aria-label={label}>
    <PluginHtml className="artifact-editor-content" html="" pluginKey={pluginKey} script={script} />
  </aside>;
}
