import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { ArtboardCanvas } from "./ArtboardCanvas";
import type { BoardManifest, StageViewMode } from "./boardModel";
import "./stage.css";

const board: BoardManifest = {
  schemaVersion: 1,
  kind: "artboards",
  defaultView: "board",
  coverArtboard: "overview",
  pages: [{ id: "design", name: "Design" }, { id: "components", name: "Components" }],
  sections: [],
  artboards: [
    { id: "overview", page: "design", title: "Overview", file: "Overview", x: 0, y: 0, width: 400, height: 300, sizing: "fixed", radius: 0 },
    { id: "specimen", page: "components", title: "Specimen", file: "Specimen", x: 0, y: 0, width: 400, height: 300, sizing: "fixed", radius: 0 },
    { id: "buttons", page: "components", title: "Buttons", file: "Buttons", x: 450, y: 0, width: 400, height: 300, sizing: "fixed", radius: 0 },
  ],
};

function Fixture() {
  const [viewMode, setViewMode] = useState<StageViewMode>("board");
  const [activePage, setActivePage] = useState("design");
  const [selection, setSelection] = useState<readonly string[]>([]);
  return (
    <>
      <button id="grid" onClick={() => setViewMode("grid")}>Grid</button>
      <button id="focus" onClick={() => setViewMode("focused")}>Focus</button>
      <div style={{ width: 1000, height: 800, display: "flex" }}>
        <ArtboardCanvas
          board={board}
          viewPrefix="data:text/html,"
          viewToken="fixture"
          viewUrl="about:blank"
          title="Design system"
          sandbox=""
          theme="light"
          activePage={activePage}
          viewMode={viewMode}
          tool="select"
          selection={selection}
          onToolChange={() => {}}
          onViewModeChange={setViewMode}
          onActivePageChange={setActivePage}
          onSelect={setSelection}
        />
      </div>
    </>
  );
}

const root = document.getElementById("root")!;
createRoot(root, {
  onUncaughtError(error) { root.dataset.renderError = String(error); },
}).render(<StrictMode><Fixture /></StrictMode>);
