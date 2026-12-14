// Disposable page: the strip an artifact leaves from, over a host whose answers the test gives when it wants.
// Driven by artifactExport.browser.test.ts.
import { StrictMode, createElement } from "react";
import { createRoot } from "react-dom/client";
import { ArtifactExport } from "./ArtifactExport";
import type { ArtifactExportResult, ArtifactLeaving } from "./artifactHost";

const leaving: ArtifactLeaving = {
  formats: [{ id: "artifact", name: "CodeAlta artifact", extension: ".alta-artifact.zip" }],
  places: [{ store: "acme.drive", storeName: "Acme Drive", location: "root", name: "My Drive", kept: false, choice: "c1", account: "ada@example.com" }],
  kept: null,
};
// A format with options, whose losses the strip checks before it exports.
const withOptions: ArtifactLeaving = {
  formats: [{ id: "html", name: "Offline HTML deck", extension: ".html", optionsSchema: '{"type":"object","properties":{"navigation":{"type":"object","title":"Navigation","properties":{"buttons":{"type":"boolean","title":"Buttons","default":false},"swipe":{"type":"boolean","title":"Swipe","default":false}}}}}' }],
  places: [],
  kept: null,
};
const fixture = {
  pushes: [] as { choice: string; includeReview: boolean }[],
  /** The checks of what a format keeps: its id and its options. */
  previews: [] as string[],
  decisions: [] as { exportId: string; allow: boolean }[],
  changed: 0,
  closed: 0,
  /** Answers the push that waits. */
  answer: null as ((result: ArtifactExportResult) => void) | null,
  /** Draws the strip again, as its host does at each of its renders: with new functions. */
  render(shown: boolean, options = false) { root.render(shown ? createElement(StrictMode, null, createElement(Shown, { options })) : null); },
};

function Shown({ options }: { options: boolean }) {
  return createElement(ArtifactExport, {
    leaving: options ? withOptions : leaving,
    onExport: async () => ({ status: "cancelled", findings: [], losses: [] }),
    onPreviewExport: options ? async (format: string, _includeReview: boolean, values?: string | null) => { fixture.previews.push(`${format} ${values ?? ""}`); return { status: "ok", losses: [], totalLossCount: 0 }; } : undefined,
    onPush: (place, includeReview) => new Promise<ArtifactExportResult>(resolve => { fixture.pushes.push({ choice: place.choice, includeReview }); fixture.answer = resolve; }),
    onDecide: async (exportId, allow) => { fixture.decisions.push({ exportId, allow }); return { status: "cancelled", findings: [], losses: [] }; },
    onRevisions: async () => ({ status: "not_kept", revisions: [] }),
    onChanged: () => { fixture.changed++; },
    onClose: () => { fixture.closed++; },
  });
}

const root = createRoot(document.getElementById("root")!);
fixture.render(true);
Object.assign(window, { exportFixture: fixture });
