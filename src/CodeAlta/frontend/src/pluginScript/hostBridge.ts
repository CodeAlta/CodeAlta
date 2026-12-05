import { createContext } from "react";
import type { AltaPick } from "./alta";

/**
 * What only the shell of the window can do for the script of a plugin: open another canvas, show the changes of a project, open the user guide, and ask for a folder or a file.
 * The rest of `alta.host` is served by contexts the content already has (links, sessions, the commands of plugins, the toaster).
 * Null where the shell gives nothing (a fixture, a detached view): those requests do nothing.
 */
export type PluginHostBridge = Readonly<{
  openCanvas: (request: Readonly<{ pluginKey: string; canvasId: string; projectId: string | null; sessionId: string | null; key: string | null }>) => void;
  showChanges: (projectId: string | null) => void;
  /** Opens the Documentation tab: at a page of the guide and a heading of it, or where the reader was. */
  openDocumentation: (page: string | null, anchor: string | null) => void;
  /** Asks the user for a folder, or for one file of a kind, with the dialog of the operating system; absent where the window has none. */
  pickFolder?: (title: string | null) => Promise<AltaPick>;
  pickFile?: (request: Readonly<{ extension: string; kind: string | null; title: string | null }>) => Promise<AltaPick>;
}>;

/** Given by the shell. */
export const PluginHostBridgeContext = createContext<PluginHostBridge | null>(null);
