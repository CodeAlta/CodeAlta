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
const fixture = {
  pushes: [] as { choice: string; includeReview: boolean }[],
  decisions: [] as { exportId: string; allow: boolean }[],
  changed: 0,
  closed: 0,
  /** Answers the push that waits. */
  answer: null as ((result: ArtifactExportResult) => void) | null,
  render(shown: boolean) { root.render(shown ? createElement(StrictMode, null, createElement(Shown)) : null); },
};

function Shown() {
  return createElement(ArtifactExport, {
    leaving,
    onExport: async () => ({ status: "cancelled", findings: [], losses: [] }),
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
