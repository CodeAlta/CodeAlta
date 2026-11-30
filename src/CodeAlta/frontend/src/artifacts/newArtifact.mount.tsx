import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { NewArtifactDialog } from "./NewArtifactDialog";
import type { SessionSettingsApi } from "../sessionSettings/sessionSettingsApi";

const types = [{ id: "page", name: "Page", description: "", command: "page", agentPrompt: "page-agent" },
  { id: "acme.board", name: "Board", description: "", command: "board" }];
const fixture = { scopes: [] as string[], result: null as unknown };
Object.assign(window, { artifactDraft: fixture });
const settings = (_projectId: string, kind: string): SessionSettingsApi => ({
  key: kind, models: async () => ({ models: [], order: null }), permissionModes: async () => null,
  reviewSetting: async () => null, sandbox: async () => null,
  prompts: async () => {
    fixture.scopes.push(kind);
    const ids = kind === "artifact/page" ? ["page-agent", "custom-page"] : ["board-author"];
    return { prompts: ids.map(id => ({ id, name: id })), defaultPromptId: ids[0] };
  },
});
createRoot(document.getElementById("root")!).render(<StrictMode><NewArtifactDialog epoch="test" spaceId={null}
  projects={[{ id: "repo", name: "Repository", path: "/repo", archived: false }]} favoriteProjectIds={new Set()}
  providers={[{ id: "test", name: "Test", isDefault: true, defaultModel: null, defaultReasoning: null }]}
  sessionSettings={settings} typesSource={async () => types} onCreated={value => { fixture.result = value; }} onClose={() => {}} /></StrictMode>);
