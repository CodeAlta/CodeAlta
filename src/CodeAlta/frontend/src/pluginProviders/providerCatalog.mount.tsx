// Disposable page: the catalog of the agents of the ACP registry over a host that answers at once, in a window whose
// links the host opens (recorded here). Driven by providerCatalog.browser.test.ts through `catalogFixture`.
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import type { GlobalConfigPluginCatalogResponse } from "#neoastra";
import { MarkdownLinksContext } from "../MarkdownContent";
import { ShellLanguageContext } from "../shellLanguage";
import { ProviderCatalogDialog, type ProviderCatalogApi } from "./ProviderCatalogDialog";

document.documentElement.classList.add("bp6-dark");

const catalog: GlobalConfigPluginCatalogResponse = { status: "ok", error: null, fetchedAt: "2026-10-27T10:00:00Z", title: "ACP registry", entries: [
  { id: "cursor", name: "Cursor", version: "2026.10.22", authors: "Anysphere", description: "The agent of Cursor.", distribution: "binary",
    iconData: null, installedKey: null, installedCount: 0, unavailable: null, website: "https://cursor.com/cli" },
  { id: "antigravity-acp", name: "Google Antigravity", version: "1.5.24", authors: "Google", description: "Google Antigravity ACP agent.", distribution: "binary",
    iconData: null, installedKey: "antigravity-acp", installedCount: 1, unavailable: null, website: null },
] };
let addedCount = 1;
const state = { opened: [] as string[], addedKeys: [] as string[], openedProviderKeys: [] as string[] };
const api = {
  pluginCatalog: async () => catalog,
  installPluginProvider: async (request: { entryId: string }) => (async function* () {
    addedCount++;
    const key = `${request.entryId}-${addedCount}`;
    yield { state: "done", message: null, received: null, total: null, key, status: "ok" };
  })(),
} as unknown as ProviderCatalogApi;
Object.assign(window, { catalogFixture: state });

createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => {} }}>
    <MarkdownLinksContext.Provider value={address => state.opened.push(address)}>
      <ProviderCatalogDialog epoch="epoch" type="acp" title="ACP agents" api={api}
        onAdded={key => state.addedKeys.push(key)} onOpen={key => state.openedProviderKeys.push(key)} onClose={() => {}} />
    </MarkdownLinksContext.Provider>
  </ShellLanguageContext.Provider>
</StrictMode>);
