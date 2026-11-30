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
      list: request => call("list", request), spaces: () => call("spaces"), create: request => call("create", request), install: request => call("install", request), open: folder => call("open", { folder }),
      rename: request => call("rename", request), delete: request => call("delete", request),
      // The dialogs of the system: what the person chooses there is a path, which the commands then take.
      pickZip: title => alta.host.pickFile({ extension: "zip", kind: "Artifact", title }), pickFolder: title => alta.host.pickFolder({ title }),
      stores: () => call("stores"), storeDisconnect: request => call("store-disconnect", request), storeSignOut: store => call("store-signout", { store }),
      // A drive waits for the person in a web browser, longer than a call may last: the answer is the one item of a stream.
      storeConnect: async (request, signal) => {
        const answers = await alta.rpc.stream("artifacts.store-connect", request, { signal: AbortSignal.any([alta.closed, signal]) });
        for await (const answer of answers) return answer as CatalogAnswer;
        throw new Error("The store gave no answer.");
      },
    };
  }, [alta]);
  return <ArtifactCatalog api={api} visible={visible} pluginKey={alta.context.pluginKey} />;
}
