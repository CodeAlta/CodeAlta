// Disposable page: a document with the helper CodeAlta adds to the pages of an artifact, in a frame, and the window's
// side of its bridge with the values of a tab. Driven by artifactHelper.browser.test.ts, which gives the helper.
import { ArtifactBridge } from "./artifactBridge";
import type { ArtifactViewTweak } from "./artifactHost";
import { noPageTweaks, pageDeclared, pageDocumentStarted, pageEdited, pageSaid, pageTweakValues, type ArtifactPageTweaks } from "./artifactPageTweaks";
import { givenTweaks, type ArtifactTweakValues } from "./ArtifactTweaks";

// What the manifest of the artifact declares, and what the tab holds: the values of the manifest's tweaks, and the
// controls of the page with what was set for them, in the model the tab uses.
const declared: ArtifactViewTweak[] = [{ id: "accent", label: "Accent", kind: "color", value: "#2d72d2", options: [] }];
const fixture = {
  values: { accent: "#2d72d2" } as ArtifactTweakValues,
  page: noPageTweaks as ArtifactPageTweaks,
  /** What the page said of its values, as the bridge heard it. */
  heard: [] as Record<string, string>[],
  documents: 0,
  picks: [] as unknown[],
  threadClicks: [] as unknown[],
  /** What the page asked of the plugin of its artifact, as the bridge passed it on. */
  calls: [] as { handler: string; input: string | null }[],
  /** The files the page asked to save, as the bridge passed them on, and what the person answers the dialog. */
  saves: [] as { name: string; content: string }[],
  saved: "ok",
  frame: null as HTMLIFrameElement | null,
  bridge: null as ArtifactBridge | null,
  /** The values the page is given. */
  given: () => ({ ...givenTweaks(declared, fixture.values), ...pageTweakValues(fixture.page) }),
  /** Shows a document: the helper first, as the host serves it, then the page. */
  show(helper: string, page: string) {
    fixture.frame?.remove();
    const frame = fixture.frame = document.createElement("iframe");
    frame.style.cssText = "width:600px;height:400px;border:0";
    // (Before the helper, what tells the test which releases of the pointer reached the document, whatever the helper
    // does with them.)
    frame.srcdoc = `<!doctype html><script>window.releases = 0; addEventListener("pointerup", () => { releases++; }, true);</script><script>${helper}</script>${page}`;
    document.getElementById("root")!.append(frame);
  },
  /** The person sets a value in the panel of the window. */
  set(id: string, value: string) {
    if (fixture.page.controls.some(tweak => tweak.id === id)) fixture.page = pageEdited(fixture.page, id, value);
    else fixture.values = { ...fixture.values, [id]: value };
    fixture.bridge!.applyTweaks(fixture.given());
  },
};
const bridge = fixture.bridge = new ArtifactBridge({
  theme: () => "dark", proposeLink: () => false, onError: () => undefined, onFocus: () => undefined, scrollOf: () => null, onScroll: () => undefined,
  onDocument: path => { fixture.documents++; fixture.page = pageDocumentStarted(fixture.page, path); },
  tweaks: () => givenTweaks(declared, fixture.values),
  onPick: pick => { fixture.picks.push(pick); },
  onThreadClick: hit => { fixture.threadClicks.push(hit); },
  download: async (name, content) => { fixture.saves.push({ name, content }); return fixture.saved; },
  // A plugin that knows one handler, which gives back what it was sent.
  invokePlugin: async (handler, input) => {
    fixture.calls.push({ handler, input });
    return handler === "echo" ? { status: "ok", output: JSON.stringify({ sent: input === null ? null : JSON.parse(input) }) } : { status: "unknown" };
  },
  // As the tab does.
  onTweaksRegistered: tweaks => {
    const before = fixture.page;
    fixture.page = pageDeclared(before, declared, tweaks, false);
    return fixture.page === before ? null : fixture.given();
  },
  onTweaksChanged: said => {
    fixture.heard.push({ ...said });
    const next = pageSaid(fixture.page, said);
    fixture.page = next.state;
    return next.answer ? fixture.given() : null;
  },
});
window.addEventListener("message", event => { if (event.source === fixture.frame?.contentWindow) bridge.connect(event.data, event.ports[0]); });
Object.assign(window, { helperFixture: fixture });
document.getElementById("root")!.dataset.ready = "true";
