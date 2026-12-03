import { useEffect, useRef } from "react";
import { useAlta } from "../../pluginScript/PluginScript";
import { browserStore, type KeyValueStore } from "../api";
import type { Live, SessionPage } from "../contract";
import mobileCss from "../mobile.css?inline";
import type { FoldStore } from "../sessionTree";
import { createExplorerSessions, type ExplorerSessionsApi } from "./explorerSessions";

// The module of the view of the Explorer that the built-in Mobile plugin names with `PluginScript.App("mobile-sessions")`: the sessions as
// the phone page lists them, read from the plugin over `alta.rpc` (no server, no phone to set up), a card opening its session in the window.

/** The calls of the view to the Mobile plugin. */
export function createExplorerSessionsApi(rpc: ReturnType<typeof useAlta>["rpc"]): ExplorerSessionsApi {
  return {
    page: async (offset, limit) => await rpc.invoke("mobile.sessions.list", { offset, limit }) as SessionPage,
    live: async (onUpdate, signal) => {
      for await (const item of await rpc.stream("mobile.sessions.live", {}, { signal })) onUpdate(item as Live);
    },
  };
}

/** Where the view keeps the sub-agents shown or folded: beside the window's own keys, apart from the phone's. */
export const explorerStore = (store: KeyValueStore): FoldStore =>
  ({ get: key => store.get(`codealta.desktop.explorer.${key}`), set: (key, value) => store.set(`codealta.desktop.explorer.${key}`, value) });

/** The view of the Explorer, for the window to draw in place of the projects. */
export default function ExplorerSessions() {
  const alta = useAlta();
  const host = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!host.current) return;
    const view = createExplorerSessions({
      window, host: host.current, css: mobileCss, api: createExplorerSessionsApi(alta.rpc), open: id => alta.host.openSession(id),
      store: explorerStore(browserStore(() => window.localStorage)),
    });
    // A plugin that was reloaded is read again: what the view holds is stale.
    const stop = alta.rpc.generation.subscribe(() => void view.refresh());
    return () => { stop(); view.dispose(); };
  }, [alta]);
  // The view fills the Explorer and scrolls itself (its shadow root does).
  return <div ref={host} className="mobile-explorer-sessions" style={{ height: "100%" }} />;
}
