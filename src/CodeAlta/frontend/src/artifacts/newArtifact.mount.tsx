import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { NewArtifactDialog } from "./NewArtifactDialog";

const types = [{ id: "page", name: "Page", description: "A page artifact.", command: "page", agentPrompt: "page-agent" },
  { id: "acme.board", name: "Board", description: "A board artifact.", command: "board" }];
const fixture = { result: null as unknown };
Object.assign(window, { artifactDraft: fixture });

createRoot(document.getElementById("root")!).render(<StrictMode><NewArtifactDialog epoch="test"
  projects={[{ id: "repo", name: "Repository", path: "/repo", archived: false }]} favoriteProjectIds={new Set()}
  typesSource={async () => types} onCreated={value => { fixture.result = value; }} onClose={() => {}} /></StrictMode>);
