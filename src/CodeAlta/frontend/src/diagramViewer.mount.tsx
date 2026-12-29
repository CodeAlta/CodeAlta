import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { DiagramViewer, type ExpandedDiagram } from "./DiagramViewer";

// Initialize dark theme explicitly so dark-to-light transitions exercise real theme styling.
document.documentElement.dataset.theme = "dark";
document.documentElement.classList.add("bp6-dark");
document.body.classList.add("bp6-dark");

// A diagram of known size in the expanded viewer, with enough source lines to scroll its source pane too.
const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 400 300" width="400" height="300">
  <rect width="400" height="300" fill="#2f343c"/>
  <rect x="20" y="20" width="360" height="60" rx="8" fill="#4f8cff"/>
  <rect x="20" y="220" width="360" height="60" rx="8" fill="#3dcc91"/>
</svg>`;
const source = ["flowchart TD", ...Array.from({ length: 80 }, (_, index) => `  step${index}[Step ${index}] --> step${index + 1}[Step ${index + 1}]`)].join("\n");
const diagram: ExpandedDiagram = {
  picture: `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`,
  source,
  background: "#2f343c",
};

Object.assign(window, { diagramViewerFixture: { ready: true } });

createRoot(document.getElementById("root")!).render(<StrictMode>
  <div className="ide-shell" style={{ height: "100%" }}>
    <DiagramViewer diagram={diagram} onClose={() => { }} />
  </div>
</StrictMode>);
