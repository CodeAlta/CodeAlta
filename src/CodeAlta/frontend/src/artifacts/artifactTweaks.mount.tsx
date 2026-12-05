// Disposable page: the Tweaks panels of two artifacts in one window, each with a tweak of the same id, as two tabs
// have them. Driven by artifactTweaks.browser.test.ts.
import { StrictMode, createElement } from "react";
import { createRoot } from "react-dom/client";
import type { ArtifactViewTweak } from "./artifactHost";
import { ArtifactTweaks } from "./ArtifactTweaks";

const tweaks: ArtifactViewTweak[] = [
  { id: "compact", label: "Compact", kind: "boolean", value: "false", options: [] },
  { id: "mode", label: "Mode", kind: "select", options: ["dense", "airy"] },
  // (A list one of whose choices is the empty text.)
  { id: "suffix", label: "Suffix", kind: "select", value: "px", options: ["px", ""] },
];
const fixture = { changes: [] as { panel: string; id: string; value: string }[] };
const panel = (name: string) => createElement("div", { "data-panel": name },
  createElement(ArtifactTweaks, { tweaks, values: { compact: "false", suffix: "px" }, problem: null, busy: false, onChange: (id, value) => { fixture.changes.push({ panel: name, id, value }); }, onReset: () => undefined, onSave: () => undefined }));

createRoot(document.getElementById("root")!).render(createElement(StrictMode, null, panel("first"), panel("second")));
Object.assign(window, { tweaksFixture: fixture });
