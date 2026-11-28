// Disposable page: a document with the helper CodeAlta adds to the pages of an artifact, in a frame, and the window's
// side of its bridge with the values of a tab. Driven by artifactHelper.browser.test.ts, which gives the helper.
import { ArtifactBridge } from "./artifactBridge";
import type { ArtifactViewTweak } from "./artifactHost";
import { givenTweaks, registeredTweaks, saidTweaks, type ArtifactTweakValues } from "./ArtifactTweaks";

// What the manifest of the artifact declares, and what the tab holds.
const declared: ArtifactViewTweak[] = [{ id: "accent", label: "Accent", kind: "color", value: "#2d72d2", options: [] }];
const fixture = {
  values: { accent: "#2d72d2" } as ArtifactTweakValues,
  fromPage: [] as readonly ArtifactViewTweak[],
  documents: 0,
  picks: [] as unknown[],
  frame: null as HTMLIFrameElement | null,
  bridge: null as ArtifactBridge | null,
  /** Shows a document: the helper first, as the host serves it, then the page. */
  show(helper: string, page: string) {
    fixture.frame?.remove();
    const frame = fixture.frame = document.createElement("iframe");
    frame.srcdoc = `<!doctype html><script>${helper}</script>${page}`;
    document.getElementById("root")!.append(frame);
  },
  /** The person sets a value in the panel of the window. */
  set(id: string, value: string) {
    fixture.values = { ...fixture.values, [id]: value };
    fixture.bridge!.applyTweaks(givenTweaks([...declared, ...fixture.fromPage], fixture.values));
  },
};
const bridge = fixture.bridge = new ArtifactBridge({
  theme: () => "dark", proposeLink: () => false, onDocument: () => { fixture.documents++; }, onError: () => undefined, onFocus: () => undefined, scrollOf: () => null, onScroll: () => undefined,
  tweaks: () => givenTweaks(declared, fixture.values),
  onPick: pick => { fixture.picks.push(pick); },
  // As the tab does.
  onTweaksRegistered: tweaks => {
    const fromPage = tweaks.filter(tweak => !declared.some(known => known.id === tweak.id));
    if (fromPage.length === 0) { fixture.fromPage = []; return null; }
    fixture.values = registeredTweaks(declared, fromPage, fixture.values);
    fixture.fromPage = fromPage;
    return givenTweaks([...declared, ...fromPage], fixture.values);
  },
  onTweaksChanged: said => {
    const all = [...declared, ...fixture.fromPage];
    const next = saidTweaks(all, fixture.values, said);
    if (!next) return null;
    fixture.values = next;
    return givenTweaks(all, next);
  },
});
window.addEventListener("message", event => { if (event.source === fixture.frame?.contentWindow) bridge.connect(event.data, event.ports[0]); });
Object.assign(window, { helperFixture: fixture });
document.getElementById("root")!.dataset.ready = "true";
