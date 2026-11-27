import { useMemo } from "react";
import { useAlta } from "../../pluginScript/PluginScript";
import { useVisible } from "../../pluginScript/codealta";
import { ArtifactCatalog, type CatalogApi } from "./ArtifactCatalog";
import type { CatalogAnswer } from "./catalogModel";

// The module of the catalog of artifacts, the one the built-in plugin `artifacts` names with `PluginScript.App("artifacts")`.
// Each call is a handler of the plugin (`artifacts.<name>`), which runs a command of `alta artifact` and gives its records.

/** The catalog of artifacts, for the window to draw in a tab. */
export default function Canvas() {
  const alta = useAlta();
  const visible = useVisible();
  const api = useMemo<CatalogApi>(() => {
    const call = (name: string, input?: unknown) => alta.rpc.invoke(`artifacts.${name}`, input ?? {}, { signal: alta.closed }) as Promise<CatalogAnswer>;
    return {
      context: () => call("context"), projects: () => call("projects"), types: projectId => call("types", { projectId }),
      list: request => call("list", request), create: request => call("create", request), open: folder => call("open", { folder }),
    };
  }, [alta]);
  return <ArtifactCatalog api={api} visible={visible} pluginKey={alta.context.pluginKey} />;
}
