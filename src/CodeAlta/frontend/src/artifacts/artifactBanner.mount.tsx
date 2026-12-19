// Disposable browser fixture verifying ArtifactTab auto-banner gating, explicit Refresh preview banner,
// and Artifacts catalog card banner refresh.
import { StrictMode, useMemo, useState } from "react";
import { createRoot } from "react-dom/client";
import "./artifacts.css";
import "../stage/stage.css";
import { ArtifactTab } from "./ArtifactTab";
import { ArtifactCatalog, type CatalogApi } from "./catalog/ArtifactCatalog";
import type { CatalogAnswer } from "./catalog/catalogModel";
import { ArtifactShellContext, type ArtifactCardPreview, type ArtifactShellApi } from "./artifactShell";
import type { ArtifactsApi, ArtifactViewOpened } from "./artifactHost";

document.documentElement.classList.add("bp6-dark");

const blueSvg = `data:image/svg+xml;base64,${btoa('<svg xmlns="http://www.w3.org/2000/svg" width="320" height="180"><rect width="320" height="180" fill="#1d4ed8"/></svg>')}`;
const greenSvg = `data:image/svg+xml;base64,${btoa('<svg xmlns="http://www.w3.org/2000/svg" width="320" height="180"><rect width="320" height="180" fill="#15803d"/></svg>')}`;
const pageUrl = `data:text/html;charset=utf-8,${encodeURIComponent(`<!doctype html><html><body style="margin:0;background:#1e293b;color:#fff;font:600 20px system-ui;padding:24px">Quarterly Deck<script>
let connected = false;
function handshake() {
  if (connected) return;
  const ch = new MessageChannel();
  ch.port1.onmessage = () => {
    if (connected) return;
    connected = true;
    clearInterval(retry);
    ch.port1.postMessage({ jsonrpc: "2.0", method: "artifact/loaded", params: {} });
    window.parent.postMessage({ type: "test.bridge.loaded" }, "*");
  };
  window.parent.postMessage({ jsonrpc: "2.0", id: 0, method: "artifact/initialize", params: { bridgeVersion: "1.0", path: "/index.html" } }, "*", [ch.port2]);
}
const retry = setInterval(handshake, 40);
setTimeout(handshake, 10);
</script></body></html>`)}`;

type Mode = "tab" | "catalog";

const fixture = {
  mode: "tab" as Mode,
  viewHasBanner: false,
  viewHasCustomBanner: false,
  refreshStatus: "ok",
  captureStatus: "ok",
  captureCalls: [] as Array<{ force?: boolean }>,
  refreshCalls: [] as string[],
  invalidated: [] as Array<string | undefined>,
  bannerByFolder: {
    "/code/contoso/artifacts/deck": blueSvg,
  } as Record<string, string | null>,
  setVisible: (_visible: boolean) => { },
  grid: false,
  deferRefresh: false,
  bridgeLoaded: 0,
  resolveDeferredRefresh: null as ((status?: string) => void) | null,
  remount: (_opts?: { mode?: Mode; hasBanner?: boolean; hasCustomBanner?: boolean; refreshStatus?: string; captureStatus?: string }) => { },
};
window.addEventListener("message", event => {
  if ((event.data as { type?: string } | null)?.type === "test.bridge.loaded") fixture.bridgeLoaded++;
});
Object.assign(window, { bannerFixture: fixture });

const answer = (records: Record<string, unknown>[]): CatalogAnswer => ({
  exitCode: 0,
  records: [{ type: "alta.result", exitCode: 0 }, ...records].map(r => JSON.stringify(r)).join("\n"),
});

function Harness() {
  const [seq, setSeq] = useState(0);
  const [visible, setVisible] = useState(true);
  fixture.setVisible = setVisible;
  const [mode, setMode] = useState<Mode>(fixture.mode);
  const [version, setVersion] = useState(0);

  fixture.remount = opts => {
    if (opts?.mode !== undefined) { fixture.mode = opts.mode; setMode(opts.mode); }
    if (opts?.hasBanner !== undefined) fixture.viewHasBanner = opts.hasBanner;
    if (opts?.hasCustomBanner !== undefined) fixture.viewHasCustomBanner = opts.hasCustomBanner;
    if (opts?.refreshStatus !== undefined) fixture.refreshStatus = opts.refreshStatus;
    if (opts?.captureStatus !== undefined) fixture.captureStatus = opts.captureStatus;
    setSeq(s => s + 1);
  };

  const tabApi = useMemo<ArtifactsApi>(() => ({
    open: async req => {
      const view: ArtifactViewOpened = {
        token: `tok-${seq}`,
        url: pageUrl,
        prefix: fixture.grid ? "data:text/html,Board#" : "null/v/test/",
        folder: req.folder,
        id: "art-1",
        title: "Quarterly Deck",
        description: "Test page",
        typeId: fixture.grid ? "design-system" : "page",
        revision: `rev-${seq}`,
        trust: "project",
        hasCode: false,
        scope: "repo",
        projectId: "contoso",
        network: [],
        stamp: `stamp-${seq}`,
        hasBanner: fixture.viewHasBanner ? true : null,
        hasCustomBanner: fixture.viewHasCustomBanner ? true : null,
      };
      return { status: "ok", view };
    },
    stamp: async () => ({ status: "ok", stamp: `stamp-${seq}` }),
    reload: async () => ({ status: "ok", view: {
      token: `tok-${seq}`, url: pageUrl, prefix: "null/v/test/", folder: "/code/contoso/artifacts/deck",
      id: "art-1", title: "Quarterly Deck", description: "Test page", typeId: "page", revision: `rev-${seq}`,
      trust: "project", hasCode: false, scope: "repo", projectId: "contoso", network: [], stamp: `stamp-${seq}`,
      hasBanner: fixture.viewHasBanner ? true : null, hasCustomBanner: fixture.viewHasCustomBanner ? true : null,
    } }),
    board: async () => ({ status: "ok", boardJson: JSON.stringify({
      schemaVersion: 1, defaultView: "grid",
      pages: [{ id: "main", name: "Main" }],
      artboards: [{ id: "first", page: "main", title: "First", file: "index.html", x: 0, y: 0, width: 640, height: 360 }],
    }) }),
    context: async () => ({ status: "ok" }),
    formats: async () => ({ status: "ok", formats: [], places: [], store: null }),
    close: async () => ({ status: "ok" }),
    browse: async () => ({ status: "ok", url: "http://127.0.0.1/" }),
    trust: async () => ({ status: "trusted" }),
    revoke: async () => ({ status: "ok" }),
    leaving: async () => ({ status: "ok", formats: [], places: [], store: null }),
    export: async () => ({ status: "ok" }),
    push: async () => ({ status: "ok" }),
    exportDecide: async () => ({ status: "ok" }),
    revisions: async () => ({ status: "ok", revisions: [] }),
    saveTweaks: async () => ({ status: "ok" }),
    operate: async () => ({ status: "ok" }),
    invoke: async () => ({ status: "ok" }),
    download: async () => ({ status: "ok" }),
    comments: async () => ({ status: "ok", threads: [] }),
    comment: async () => ({ status: "ok", threads: [] }),
    capture: async () => ({ status: "ok", id: "pic-1" }),
    captureBanner: async req => {
      fixture.captureCalls.push({ force: req.force });
      const status = fixture.captureStatus;
      fixture.captureStatus = "ok";
      return { status };
    },
    refreshBanner: async req => {
      fixture.refreshCalls.push(req.folder);
      if (fixture.deferRefresh) {
        return new Promise(resolve => {
          fixture.resolveDeferredRefresh = (status = "ok") => {
            fixture.resolveDeferredRefresh = null;
            resolve({ status });
          };
        });
      }
      return { status: fixture.refreshStatus };
    },
    picture: async () => ({ status: "not_found" }),
    reply: async () => ({ status: "ok", threads: [] }),
    editComment: async () => ({ status: "ok", threads: [] }),
    deleteComment: async () => ({ status: "ok", threads: [] }),
    resolve: async () => ({ status: "ok", threads: [] }),
    sendReview: async () => ({ status: "ok", threads: 0 }),
  }), [seq]);

  const shell = useMemo<ArtifactShellApi>(() => ({
    startNewArtifact: () => { },
    openArtifactMode: async () => true,
    openArtifactTab: () => { },
    renameArtifact: async () => ({ ok: true }),
    deleteArtifact: async () => ({ ok: true }),
    refreshBanner: async folder => {
      fixture.refreshCalls.push(folder);
      if (fixture.deferRefresh) {
        const status = await new Promise<string>(resolve => {
          fixture.resolveDeferredRefresh = (s = "ok") => {
            fixture.resolveDeferredRefresh = null;
            resolve(s);
          };
        });
        if (status === "ok") {
          fixture.bannerByFolder[folder] = greenSvg;
          setVersion(v => v + 1);
          return { ok: true, status: "ok" };
        }
        return { ok: false, status };
      }
      if (fixture.refreshStatus === "ok") {
        fixture.bannerByFolder[folder] = greenSvg;
        setVersion(v => v + 1);
        return { ok: true, status: "ok" };
      }
      return { ok: false, status: fixture.refreshStatus };
    },
    cardPreview: async (folder): Promise<ArtifactCardPreview | null> => ({
      bannerDataUrl: fixture.bannerByFolder[folder] ?? null,
      format: "html",
      heading: "Quarterly Deck",
      lines: ["Summary"],
    }),
    invalidatePreview: folder => {
      fixture.invalidated.push(folder);
      setVersion(v => v + 1);
    },
    typesFor: async () => [],
    version,
  }), [version]);

  const catalogApi = useMemo<CatalogApi>(() => ({
    context: async () => ({ ...answer([]), projectId: "contoso" }),
    projects: async () => answer([{ type: "alta.project.item", projectId: "contoso", slug: "contoso", name: "contoso", displayName: "Contoso", projectPath: "/code/contoso", archived: false }]),
    types: async () => answer([{ type: "alta.artifact.type", id: "slides", name: "Slides", description: "Deck", icon: "presentation", color: "#0284c7" }]),
    list: async () => answer([
      { type: "alta.artifact.item", id: "d1", title: "Quarterly Deck", typeId: "slides", state: "current", path: "/code/contoso/artifacts/deck", repositoryId: "contoso", scope: "repo", banner: " ./CARD\\Banner.JPG " },
      { type: "alta.artifact.item", id: "d2", title: "Custom Banner Deck", typeId: "slides", state: "current", path: "/code/contoso/artifacts/custom", repositoryId: "contoso", scope: "repo", banner: "card/custom.png" },
      { type: "alta.artifact.item", id: "d3", title: "Outside Deck", typeId: "slides", state: "current", path: "/code/contoso/.alta/artifacts/outside", repositoryId: "contoso", scope: "installed" },
      { type: "alta.artifact.summary", count: 3, truncated: false },
    ]),
    spaces: async () => answer([{ type: "alta.space.item", id: "default", name: "Default" }]),
    create: async () => answer([]),
    install: async () => answer([]),
    open: async () => answer([]),
    stores: async () => answer([]),
    storeConnect: async () => answer([]),
    storeDisconnect: async () => answer([]),
    storeSignOut: async () => answer([]),
  }), []);

  return (
    <ArtifactShellContext.Provider value={shell}>
      <div style={{ width: 1100, height: 760 }}>
        {mode === "tab" ? (
          <ArtifactTab
            key={seq}
            api={tabApi}
            epoch="ep-1"
            folder="/code/contoso/artifacts/deck"
            title="Quarterly Deck"
            visible={visible}
            onActivate={() => { }}
            onClose={() => { }}
          />
        ) : (
          <ArtifactCatalog key={seq} api={catalogApi} visible />
        )}
      </div>
    </ArtifactShellContext.Provider>
  );
}

createRoot(document.getElementById("root")!).render(<StrictMode><Harness /></StrictMode>);
